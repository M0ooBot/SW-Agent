using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Watchdog;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Processes;

namespace SwAgent.Bridge.Jobs;

/// <summary>Turns what the worker answered, or how it ended, into the agent's result (DESIGN.md §10.1, §10.5).</summary>
internal static class JobResults
{
    /// <summary>
    /// <c>sw_modal_dialog {title, text}</c> (SPEC/02 §5.1 rows 4 and 10, §5.4): a SolidWorks dialog holds the running call or
    /// recovery, so the answer will not come within 5 s; the agent should tell the user. <c>text</c> may be null for a
    /// moment while the dialog reader works.
    /// </summary>
    /// <param name="dialog">The dialog.</param>
    /// <param name="recovery">It holds recovery after a stopped call (row 4), not a running call (row 10).</param>
    /// <param name="starting">It holds a starting SolidWorks while nothing is attached (row 8a, SPEC/11 §14).</param>
    /// <returns>The result.</returns>
    public static ToolResult ModalDialog(SeenDialog dialog, bool recovery, bool starting = false)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var why = starting
            ? "SolidWorks cannot finish starting, so SW-Agent cannot attach to it, until someone answers"
            : recovery
            ? "SW-Agent restores SolidWorks after a stopped call once it closes"
            : "SW-Agent's running call waits for the user's answer";
        return ToolResult.Failure(ErrorCode.SwModalDialog,
            $"SolidWorks is showing a dialog, “{dialog.Title}”{(dialog.Text is { } text ? $" (“{text}”)" : "")}, and {why}. Tell the user to answer it in SolidWorks (SW-Agent answers only known informational messages, never a question), then retry.",
            [("title", dialog.Title), ("text", dialog.Text)]);
    }

    /// <summary>The result of a job the worker answered.</summary>
    /// <param name="job">The job.</param>
    /// <param name="message">The worker's result.</param>
    /// <param name="drives">Mapped-drive answers for rendering <c>fullResultPath</c>; null treats every drive as fixed.</param>
    /// <param name="notRunningReason">Why SolidWorks cannot be reached, when the bridge knows (SPEC/02 §9.3): added to a <c>sw_not_running</c>.</param>
    /// <returns>The result (before the bridge's cap).</returns>
    public static ToolResult FromWorker(Job job, ResultMessage message, IPathSystem? drives, string? notRunningReason = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(message);
        var result = FromWorkerValue(job, message, drives, notRunningReason);
        if (IsPlainSnippet(job))
            result = ObservedReads.WithVerification(result, message.Ok ? message.Waivers : message.Error?.Waivers, job.RunsObserved);
        result = WithExtension(job, result);
        result = WithFindings(result, message.Findings ?? job.Findings, job.Request.Caller, drives);
        return message.OriginalResultCharacters is { } original ? result.WithOriginalCharacters(original) : result;
    }

    internal static JsonElement? Extension(Job job) => Extension(job.Request.Payload);

    // A read-only sw_run_snippet of an agent's own: not a packaged script, not an extension entry (SPEC/11 §6.1 item 5).
    private static bool IsPlainSnippet(Job job) =>
        job.Request.Kind == JobKind.Snippet && job.Request.Tool == SnippetRequest.Tool && Extension(job) is null;

    internal static JsonElement? Extension(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("extension", out var metadata) && metadata.ValueKind == JsonValueKind.Object
            ? metadata : null;

    internal static JsonObject DescribeExtension(JsonElement extension) => new()
    {
        ["id"] = extension.GetProperty("id").GetString(),
        ["version"] = extension.GetProperty("version").GetString(),
        ["digest"] = extension.TryGetProperty("digest", out var digest) ? digest.GetString() : null,
        ["entry"] = extension.GetProperty("entry").GetString(),
        ["development"] = extension.GetProperty("development").GetBoolean(),
    };

    internal static ToolResult WithExtension(Job job, ToolResult result)
    {
        if (Extension(job) is not { } extension)
            return result;
        return result.WithField("extension", DescribeExtension(extension))
            .WithField("jobHash", JsonValue.Create(extension.GetProperty("jobHash").GetString())!);
    }

    internal static ToolResult WithFindings(ToolResult result, IReadOnlyList<JobFinding> findings, CallerInfo caller, IPathSystem? drives)
    {
        if (findings.Count == 0)
            return result;
        var rows = new JsonArray();
        foreach (var finding in findings)
            rows.Add(new JsonObject
            {
                ["kind"] = finding.Kind,
                ["path"] = FindingIdentity(finding.Path, caller, drives),
                ["detail"] = finding.Detail,
            });
        return result.WithField("findings", rows);
    }

    private static string? FindingIdentity(string identity, CallerInfo caller, IPathSystem? drives)
    {
        if (identity.Length == 0)
            return null;
        try { return PathTranslator.ToCaller(identity, caller, drives); }
        catch (PathFormatException) { return identity; }
    }

    private static ToolResult FromWorkerValue(Job job, ResultMessage message, IPathSystem? drives, string? notRunningReason)
    {
        if (!message.Ok)
        {
            var error = message.Error!;
            if (error.Code == ErrorCode.Cancelled && job.CancelReason == CancelReason.Deadline)
                return DeadlineStopped(job);
            if (error.Code == ErrorCode.SwNotRunning && notRunningReason == ElevationClassifier.ElevationMismatch)
            {
                return ToolResult.Failure(ErrorCode.SwNotRunning,
                    Worker.ElevationNotes.NotRunning, [("reason", ElevationClassifier.ElevationMismatch)]);
            }
            var failed = SafetyRefusals.WithRule(ToolResult.Failure(error.Code, error.Message), error.RuleId,
                noRelaxedPath: error.NoRelaxedPath == true);
            // A plain snippet's waivers are its observed read's, which FromWorker reports (ObservedReads.WithVerification).
            if (error.Waivers is { Count: > 0 } waivers && !IsPlainSnippet(job))
                failed = failed.WithField(SafetyRefusals.WaiversField, SafetyRefusals.ToJson(waivers));
            return error.ExtensionResult is { } structured
                ? failed.Edit(body => body["extensionResult"] = JsonNode.Parse(structured.GetRawText()))
                : failed;
        }

        var value = message.Value!.Value;
        List<(string, JsonNode?)> fields = [];
        if (job.Request.Kind == JobKind.Query && job.Request.Payload.TryGetProperty("observeDocument", out _))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("result", out var queryValue) ||
                !value.TryGetProperty("observation", out var observation) || observation.ValueKind != JsonValueKind.Object ||
                !observation.TryGetProperty("stateToken", out var token) || token.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(token.GetString()))
                return ToolResult.Failure(ErrorCode.QueryFailed, "The worker did not return a complete document state observation.");
            var evidence = JsonNode.Parse(observation.GetRawText())!.AsObject();
            if (evidence["path"] is JsonValue pathValue && pathValue.TryGetValue<string>(out var documentPath) &&
                !string.IsNullOrEmpty(documentPath))
                evidence["path"] = FindingIdentity(documentPath, job.Request.Caller, drives);
            fields.Add(("observation", evidence));
            value = queryValue;
        }
        string summary;
        var toolSummary = job.Request.Kind == JobKind.Tool && value.ValueKind == JsonValueKind.Object
            ? ToolSummary(job.Request.Tool, value) : null;
        if (toolSummary is not null)
        {
            summary = OneLine(toolSummary);
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is not ("summary" or "ok" or "error" or "truncated" or "fullResultPath" or "findings" or QueueJobReceipt.Field))
                    fields.Add((property.Name, JsonNode.Parse(property.Value.GetRawText())));
            }
        }
        else
        {
            summary = Extension(job) is not null ? "The extension job finished and the read passed verification." :
                job.Request.Tool == VerifiedScriptRequest.PackageTool ? "The packaged script finished and the read passed verification."
                : job.Request.Kind == JobKind.Snippet
                    ? ObservedReads.RanObserved(message.Waivers) ? ObservedReads.ObservedSummary : "The snippet finished and the read passed verification."
                    : Describe(value, cut: message.FullResultPath is not null);
            fields.Add(("value", JsonNode.Parse(value.GetRawText())));
            if (job.Request.Kind == JobKind.Snippet && job.Request.Tool != VerifiedScriptRequest.PackageTool && Extension(job) is null)
                fields.Add(("contributable", true));
        }

        if (message.FullResultPath is { } path)
        {
            fields.Add(("truncated", true));
            fields.Add(("fullResultPath", PathTranslator.ToCaller(path, job.Request.Caller, drives)));
            summary += " Cut to the 20,000-character cap; the whole result is at fullResultPath.";
        }
        return ToolResult.Success(summary, fields);
    }

    private static string? ToolSummary(string tool, JsonElement value)
    {
        if (value.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String)
            return summary.GetString();
        // Private STEP operations can return raw receipts from workers that omit a summary.
        return tool switch
        {
            AgentWriteRequest.Tool => "Inspected the negotiated write scope.",
            AgentDiskRestoreRequest.Tool => "Inspected the disk backup restore.",
            AgentDiskRestoreActRequest.Tool => "Restored the saved file from its disk backup.",
            AgentWriteActRequest.Tool => "The negotiated write worker reported an outcome.",
            UnrestrictedSnippetRequest.Tool => "Inspected the unrestricted snippet scope.",
            UnrestrictedSnippetActRequest.Tool => "The unrestricted snippet worker reported an outcome.",
            AgentDocumentTools.Describe => "Observed the live document.",
            AgentDocumentTools.Checkpoint => "Captured a checked live document copy.",
            AgentDocumentTools.CleanupPreflight => "Inspected the owned artifact.",
            AgentDocumentTools.CleanupAct => "The artifact cleanup worker reported an outcome.",
            WriteActRequest.Tool => "Verified the STEP export.",
            WriteRestoreRequest.Tool => "Verified the STEP restore.",
            WriteRecoveryRequest.Tool => "Inspected the interrupted file change.",
            ConfigurationSplitRecovery.Tool => "Inspected the interrupted configuration split.",
            PackageDryRunActRequest.Tool => "Verified the packaged dry run.",
            StudyCapturePreflightRequest.Tool => "Inspected the native study capture scope.",
            StudyCaptureActRequest.Tool => "The study capture worker reported an outcome.",
            StudyCaptureRecoveryRequest.Tool => "Inspected the interrupted native study capture.",
            StudyVariantRequest.Tool => "The study variant worker reported an outcome.",
            StudyVariantRecoveryRequest.Tool => "Inspected the interrupted study variant.",
            _ => null,
        };
    }

    /// <summary>The result of a job whose worker ended before answering.</summary>
    /// <param name="job">The job.</param>
    /// <param name="end">How the worker ended.</param>
    /// <returns>The result.</returns>
    public static ToolResult FromWorkerEnd(Job job, WorkerEnd end)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(end);
        var result = end.SolidWorksExited && Extension(job) is not null
            ? ToolResult.Failure(ErrorCode.SwLost, "SolidWorks exited during the extension job. Check sw_status before retrying.")
            : WorkerEndResult(job, end);
        if (IsPlainSnippet(job))
            result = ObservedReads.WithVerification(result, null, job.RunsObserved);
        return job.Request.StopMode != TrayStopMode.Legacy &&
            (end.Kind is WorkerEndKind.StoppedFromTray or WorkerEndKind.DeadlineKill || end.Killed)
            ? result.WithField("workerTerminated", JsonValue.Create(true)!)
                .WithField("solidWorksExited", JsonValue.Create(end.SolidWorksExited)!)
                .WithField("inputHeldAtKill", JsonValue.Create(end.InputHeldAtKill)!)
            : result;
    }

    private static ToolResult WorkerEndResult(Job job, WorkerEnd end)
    {
        var expiredPriorPhase = job.ExpiredPriorSnippetPhase;
        if (job.IsVerifying && (end.Kind != WorkerEndKind.DeadlineKill || expiredPriorPhase is null))
        {
            if (job.CallbackError is { } error)
                return ToolResult.Failure(error.Code, error.Message);
            return ToolResult.Failure(ErrorCode.VerifyIncomplete,
                $"The script returned, but {(end.StillRunning ? "SW-Agent lost its worker" : "the worker ended")} during verification ({end.Reason}). Check sw_status before retrying.");
        }
        if (end.Quitting)
        {
            // A deadline or tray kill that the quit overtook keeps its own code.
            var cause = end.Kind switch
            {
                WorkerEndKind.DeadlineKill => ErrorCode.Timeout,
                WorkerEndKind.StoppedFromTray => ErrorCode.Cancelled,
                _ => ErrorCode.BridgeRestarted,
            };
            return ToolResult.Failure(cause,
                $"SW-Agent quit while this call was running ({end.Reason}), so its outcome is unknown. Check sw_status, sw_changes_list and the model before retrying.");
        }
        if (end.StillRunning)
        {
            return ToolResult.Failure(ErrorCode.QueryFailed,
                "SW-Agent lost the worker during the call and could not stop it, so the worker may still be running; a new one starts only once it has ended. " +
                "Check sw_status before retrying.");
        }
        if (end.Kind == WorkerEndKind.DeadlineKill)
        {
            return ToolResult.Failure(ErrorCode.Timeout,
                $"{Capitalised(expiredPriorPhase ?? job.DeadlineWhat ?? "the call ran past its deadline")}: SW-Agent stopped the worker and is starting a new one, " +
                "which restores SolidWorks first. Check sw_status before retrying." +
                (job.Request.OwnedStagePlan is null ? " A query that loops needs fixing." : ""));
        }
        if (end.Kind == WorkerEndKind.StoppedFromTray)
        {
            return ToolResult.Failure(ErrorCode.Cancelled,
                "The call was stopped from the tray: SW-Agent stopped the worker and is starting a new one, which restores SolidWorks first. Check sw_status before retrying.");
        }
        if (end.IsStackOverflow && Extension(job) is not null)
            return ToolResult.Failure(ErrorCode.ExtensionFailed,
                "The extension overflowed the worker's stack. SW-Agent is starting a new worker.");
        if (end.IsStackOverflow && job.Request.Kind == JobKind.Query)
        {
            return ToolResult.Failure(ErrorCode.QueryFailed,
                "The query probably overflowed the stack (unbounded recursion?): the worker ended with STATUS_STACK_OVERFLOW (0xC00000FD) " +
                "during it. SW-Agent is starting a new worker; fix the recursion before retrying.");
        }
        if (job.CancelReason == CancelReason.Owner)
            return ToolResult.Failure(ErrorCode.Cancelled, "The call was cancelled; the worker ended before confirming it. SW-Agent is starting a new worker.");
        var code = end.ExitCode is { } exit ? string.Create(CultureInfo.InvariantCulture, $"exit code 0x{exit:X8}") : "no exit code";
        return ToolResult.Failure(ErrorCode.QueryFailed,
            $"The worker ended during the call ({code}); SW-Agent is starting a new one. Check sw_status before retrying.");
    }

    /// <summary>The result of a job past its deadline that stopped when asked (the kill switched off, <see cref="Worker.KillGate"/>).</summary>
    /// <param name="job">The job.</param>
    /// <returns>A <c>timeout</c> result.</returns>
    public static ToolResult DeadlineStopped(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return ToolResult.Failure(ErrorCode.Timeout,
            $"{Capitalised(job.DeadlineWhat ?? "the call ran past its deadline")}; it was asked to stop and stopped.");
    }

    // A cut list holds the first items only: its length is not the query's.
    private static string Describe(JsonElement value, bool cut) => value.ValueKind switch
    {
        JsonValueKind.Array when cut => string.Create(CultureInfo.InvariantCulture, $"The query returned a list; its first {value.GetArrayLength()} items are shown."),
        JsonValueKind.Array => value.GetArrayLength() == 1 ? "The query returned a list of 1 item." : string.Create(CultureInfo.InvariantCulture, $"The query returned a list of {value.GetArrayLength()} items."),
        JsonValueKind.Object => "The query returned an object.",
        JsonValueKind.String => "The query returned a string.",
        JsonValueKind.Number => "The query returned a number.",
        JsonValueKind.True or JsonValueKind.False => "The query returned a Boolean.",
        _ => "The query returned null.",
    };

    private static string OneLine(string text)
    {
        var line = text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length == 0 ? "Done." : line;
    }

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
