using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>
/// The unrestricted snippet's change (SPEC/11 §7): admitted only under a mode that runs it, preflighted for its declared scope,
/// acted with best-effort copies, and finished from the worker's receipt. It never waits in <c>needs_recovery</c>: an interrupted
/// unrestricted change ends <c>partial</c> with its copies listed (§7.5).
/// </summary>
internal sealed partial class WriteAdmission
{
    public Task<ToolResult> RunUnrestrictedAsync(AgentSession session, UnrestrictedArguments arguments, ChangeRequestBinding? binding,
        JsonElement original, TimeSpan inlineWindow, CancellationToken clientCancel) =>
        RunSubmissionAsync(session, new UnrestrictedSubmission(original, arguments, binding), inlineWindow, clientCancel);

    private sealed record UnrestrictedSubmission(JsonElement Original, UnrestrictedArguments Arguments, ChangeRequestBinding? Binding)
        : Submission(Original);

    /// <summary>The floor breaches sw_status shows each owning session once (SPEC/11 §7.4).</summary>
    internal FloorBreachNotices FloorBreaches { get; } = new();

    /// <summary>
    /// The refusal of an unrestricted snippet under a mode that neither runs it (Auto) nor asks about it (Ask), before any change is
    /// admitted (SPEC/11 §7.1), or null when the mode runs it or asks.
    /// </summary>
    internal static ToolResult? UnrestrictedModeRefusal(SafetyMode mode, string? revision, string[] targets, string? outputFolder)
    {
        if (SafetyPolicy.Decide(SafetyRules.Find(SafetyRules.ModeUnrestricted), mode) is SafetyDecision.Warn or SafetyDecision.Ask)
            return null;
        const string next = "Tell the user the refusal's ruleId (mode.unrestricted) and ask whether to switch the SW-Agent tray to Ask, which asks " +
            "before each unrestricted snippet, or Auto; or use a scoped route from sw_status.writeCapabilities. Do not fall back to raw COM.";
        return WriteDiagnostic(revision, UnrestrictedSnippetRequest.Route, targets, "mode",
            "Unrestricted snippets run only in Ask mode, after the user allows them, or in Auto mode, and the user's SW-Agent safety mode is " +
            SafetyModeText.Name(mode) + ".", next, outputFolder, ruleId: SafetyRules.ModeUnrestricted, ruleNextStep: next);
    }

    /// <summary>
    /// The refusal of an unrestricted snippet from an extension or a service client (SPEC/11 §5.2 item 6), in every mode: no mode
    /// change lets it through, so it is not overridable.
    /// </summary>
    internal static ToolResult UnrestrictedCallerRefusal(string? revision, string[] targets, string? outputFolder)
    {
        const string next = "Only an interactive agent session can run an unrestricted snippet. Use a scoped route from sw_status.writeCapabilities.";
        var refusal = WriteDiagnostic(revision, UnrestrictedSnippetRequest.Route, targets, "mode",
            "Extensions and service clients never run unrestricted snippets, in any safety mode.", next, outputFolder,
            ruleId: SafetyRules.ModeUnrestricted, ruleNextStep: next);
        return refusal.Edit(body =>
        {
            var error = (JsonObject)body["error"]!;
            error["ruleClass"] = SafetyRuleClass.Mode.ToWire();
            error["overridable"] = false;
            error["reason"] = SafetyRefusalReasons.Caller;
        });
    }

    // Auto records its mode.unrestricted waiver at admission; Ask records it once the user answered the override review (SPEC/11 §8.2).
    private static ChangePolicy UnrestrictedPolicy(SafetyMode mode, string[] targets) => mode != SafetyMode.Auto ? ChangePolicy.Admitted(mode) :
        ChangePolicy.Admitted(mode) with
        {
            Waivers = [ChangeWaiver.From(UnrestrictedWaiver(mode, targets), RuleDiscovery.Preflight, ChangeWaiver.DecisionAuto)],
        };

    private static SafetyWaiver UnrestrictedWaiver(SafetyMode mode, string[] targets) =>
        new(SafetyRules.ModeUnrestricted, [.. targets.Take(SafetyWaiver.MaxTargets)], mode == SafetyMode.Auto
            ? "The snippet runs with full SolidWorks access under Auto. SW-Agent keeps best-effort copies of unsaved documents, " +
              "refuses saves of other unsaved documents, and restores nothing automatically."
            : "The code can open, change, save and close any document through the SolidWorks API. SW-Agent copies unsaved documents " +
              "first, refuses saves of other unsaved documents, and reports every document the snippet saved, closed, opened or dirtied.");

    private static PreparedWrite PrepareUnrestricted(RunningWrite running, UnrestrictedSnippetRequest request, JsonObject observed)
    {
        if (observed[UnrestrictedSnippetPlan.Field] is not JsonObject node)
            throw Refused("Preflight did not provide the unrestricted snippet plan.", SafetyRules.PlumbingPlanBinding);
        var plan = UnrestrictedSnippetPlan.Parse(node);
        if (!JsonElement.DeepEquals(plan.Request.ToPayload(), request.ToPayload()) || plan.Revision != running.Revision)
            throw Refused("The observed unrestricted snippet plan does not match the submitted request and SolidWorks revision.",
                SafetyRules.PlumbingPlanBinding);
        var hash = plan.ComputeHash();
        var nonce = Guid.NewGuid();
        var act = new UnrestrictedSnippetActRequest(running.Id, running.Session.SessionId, nonce.ToString("N"), hash, plan);
        running.UnrestrictedPlan = plan;
        // Auto runs it without a question; Ask shows the code, purpose and targets in one override review (SPEC/11 §7.1).
        if (running.Mode == SafetyMode.Ask)
            running.AskWaivers = [new ModeWaiver(UnrestrictedWaiver(SafetyMode.Ask, request.Targets), null)];
        return new(UnrestrictedSnippetActRequest.Tool, act.ToPayload(), nonce, hash, Display: null);
    }

    private static bool IsUnrestricted(ChangeRecord record) => record.Tool == SnippetRequest.Tool &&
        record.Request.TryGetProperty("original", out var original) && ElementText(original, "effects") == UnrestrictedSnippetRequest.Effect;

    private ToolResult FinishUnrestricted(RunningWrite running, ChangeRecord durable, ToolResult result)
    {
        var stage = durable.Stage;
        if (stage == ChangeStage.Verifying && result.Ok)
        {
            var receipt = result.ToJson();
            if (ReceiptText(receipt, "changeId") == running.Id && ReceiptText(receipt, "planHash") == running.Boundary?.PlanSha256 &&
                ReceiptText(receipt, "route") == UnrestrictedSnippetRequest.Route &&
                ReceiptText(receipt, "stage") is ("verified" or "script-failed" or "after-check-failed") &&
                ReceiptText(receipt, "recoveryLevel") is UnrestrictedCopies.UnverifiedCopy or UnrestrictedCopies.DiskBackup or UnrestrictedCopies.NoRecovery &&
                receipt["copies"] is JsonObject && receipt["documents"] is JsonObject)
                return FinishUnrestrictedReceipt(running, stage, receipt);
            result = ToolResult.Failure(ErrorCode.VerifyIncomplete, "The worker did not return a receipt for the exact unrestricted snippet plan.")
                .WithField("observation", receipt);
        }
        return FinishInterruptedUnrestricted(running.Id, stage, result);
    }

    private ToolResult FinishUnrestrictedReceipt(RunningWrite running, ChangeStage stage, JsonObject receipt)
    {
        var failed = ReceiptText(receipt, "stage") == "script-failed";
        var noAfterCheck = ReceiptText(receipt, "stage") == "after-check-failed";
        var documents = (JsonObject)receipt["documents"]!;
        var breached = receipt["floorBreached"] as JsonArray ?? [];
        var vetoed = receipt["vetoedSaves"] as JsonArray ?? [];
        var lost = Count("savedOrDiscarded") == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
            $", and {Count("savedOrDiscarded")} lost their unsaved state with no save notice (saved or discarded)");
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"{(failed ? "The unrestricted snippet failed" : "Ran the unrestricted snippet")}. It saved {Count("saved")}, closed {Count("closed")}, " +
            $"opened {Count("opened")} and dirtied {Count("dirtied")} documents{lost}; {vetoed.Count} save(s) were refused and " +
            $"{breached.Count} floor breach(es) were detected. Recovery: {ReceiptText(receipt, "recoveryLevel")}. Nothing is restored automatically.");
        // A failed snippet that already wrote, closed or dirtied documents changed the session: partial, not failed.
        var changed = Count("saved") + Count("savedOrDiscarded") + Count("closed") + Count("dirtied") + Count("wroteCopies") != 0 || breached.Count != 0;
        var report = noAfterCheck
            ? ToolResult.Failure(ErrorCode.VerifyIncomplete, "The unrestricted snippet ran, but SW-Agent could not read the session afterwards. " +
                "The saves, vetoed saves and closes listed come from SolidWorks notifications; dirtied and changed documents were not checked.")
            : failed
            ? ToolResult.Failure(ErrorCode.QueryFailed, $"The unrestricted snippet failed: {receipt["scriptError"]?["message"]?.GetValue<string>()} " +
                "What it changed before failing and the copies SW-Agent kept are listed.")
            : ToolResult.Success(summary);
        foreach (var field in receipt.Where(field => field.Value is not null && field.Key is not ("ok" or "summary" or "stage")))
            report = report.WithField(field.Key, field.Value!.DeepClone());
        if (failed || noAfterCheck)
            report = report.WithField("outcomeSummary", JsonValue.Create(summary)!);
        if (breached.Count != 0)
            FloorBreaches.Record(running.Session.SessionId, running.Id, breached, time.GetUtcNow());
        var level = ReceiptText(receipt, "recoveryLevel");
        var outcome = noAfterCheck ? "verify_incomplete" : !failed ? "ok" : changed ? "partial" : "failed";
        return changes.Finish(running.Id, stage, outcome, undoAvailable: false, report,
            policy => policy with { RecoveryLevel = level, VerificationLevel = noAfterCheck ? "notices-only" : "reduced" }).ToResult();

        int Count(string name) => documents[name] is JsonArray list ? list.Count : 0;
    }

    /// <summary>
    /// The session's floor-breach warnings for <c>sw_status</c>, each shown once (SPEC/11 §7.4); each change they name records when
    /// its breaches were shown.
    /// </summary>
    internal JsonArray? TakeFloorBreaches(string sessionId)
    {
        var breaches = FloorBreaches.Take(sessionId, time.GetUtcNow());
        if (breaches is null)
            return null;
        foreach (var id in breaches.OfType<JsonObject>().Select(item => item["changeId"]?.GetValue<string>()).OfType<string>().Distinct())
        {
            try { changes.RecordFloorBreachesShown(id, time.GetUtcNow()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                log.Event("unrestricted.breachShownUnrecorded", $"{id}: {error.Message}");
            }
        }
        return breaches;
    }

    // SPEC/11 §7.5: an unrestricted change interrupted after its copies were taken ends partial, with the copies listed and nothing
    // restored. One that ended before the act boundary ran nothing.
    private ToolResult FinishInterruptedUnrestricted(string id, ChangeStage stage, ToolResult cause)
    {
        var copies = ReadUnrestrictedCopies(id, out var copiesError);
        var ran = stage is ChangeStage.Acting or ChangeStage.Verifying;
        var report = ToolResult.Failure(cause.Error ?? (ran ? ErrorCode.VerifyIncomplete : ErrorCode.Cancelled),
            stage == ChangeStage.Acting
                ? "The unrestricted snippet was interrupted while it ran, so SW-Agent could not detect what it saved or closed. SW-Agent restored nothing: inspect the open documents, and recover unsaved work from the copies listed."
                : stage == ChangeStage.Verifying
                    ? "The unrestricted snippet ran, but its after-check did not finish, so SW-Agent could not detect what it saved or closed. SW-Agent restored nothing: inspect the open documents and the copies listed."
                    : "The unrestricted snippet did not run. " + (cause.ToJson()["error"]?["message"]?.GetValue<string>() ?? ""))
            .WithField("route", JsonValue.Create(UnrestrictedSnippetRequest.Route)!)
            .WithField("actDispatched", JsonValue.Create(ran)!)
            .WithField("interruption", cause.ToJson());
        if (copies is not null)
            report = report.WithField("copies", copies.ToJson()).WithField("recoveryLevel", JsonValue.Create(copies.RecoveryLevel)!);
        else if (copiesError is not null)
            report = report.WithField("copiesUnavailable", JsonValue.Create(copiesError)!);
        if (Directory.Exists(Path.Combine(backupsDirectory, id)))
            report = report.WithField("backupDir", JsonValue.Create(Path.Combine(backupsDirectory, id))!);
        var outcome = stage switch
        {
            ChangeStage.Acting => "partial",
            ChangeStage.Verifying => "verify_incomplete",
            _ => cause.Error == ErrorCode.Cancelled ? "cancelled" : "failed",
        };
        var level = copies?.RecoveryLevel ?? UnrestrictedCopies.NoRecovery;
        return changes.Finish(id, stage, outcome, undoAvailable: false, report,
            policy => ran ? policy with { RecoveryLevel = level, VerificationLevel = "reduced" } : policy).ToResult();
    }

    private UnrestrictedCopies? ReadUnrestrictedCopies(string id, out string? error)
    {
        error = null;
        var path = Path.Combine(backupsDirectory, id, UnrestrictedCopies.FileName);
        if (!File.Exists(path))
            return null;
        try
        {
            var copies = UnrestrictedCopies.Parse(File.ReadAllBytes(path));
            if (copies.ChangeId == id)
                return copies;
            error = "The copy manifest names another change.";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"The copy manifest could not be read: {failure.Message}";
        }
        return null;
    }
}

/// <summary>
/// Floor breaches of finished unrestricted changes, held per owning session until that session's next <c>sw_status</c> (SPEC/11 §7.4).
/// In memory: a bridge restart drops them, and the change records keep every breach and when it was shown. A warning a session
/// never collects (it ended) is dropped after <see cref="Lifetime"/>.
/// </summary>
internal sealed class FloorBreachNotices
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private const int MaxPerSession = 16;
    private const int MaxSessions = 256;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<(DateTimeOffset At, JsonObject Notice)>> _pending = new(StringComparer.Ordinal);

    internal int Sessions { get { lock (_gate) return _pending.Count; } }

    internal void Record(string sessionId, string changeId, JsonArray breaches, DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            if (!_pending.TryGetValue(sessionId, out var list))
            {
                if (_pending.Count >= MaxSessions)
                    _pending.Remove(_pending.MinBy(item => item.Value[0].At).Key);
                _pending[sessionId] = list = [];
            }
            if (list.Count < MaxPerSession)
                list.Add((now, new JsonObject
                {
                    ["changeId"] = changeId,
                    ["message"] = "An unrestricted snippet broke the hard floor. Read the change with sw_change and tell the user which documents are affected and which copies hold their earlier state.",
                    ["floorBreached"] = breaches.DeepClone(),
                }));
        }
    }

    /// <summary>The session's pending warnings, removed: each is shown once.</summary>
    internal JsonArray? Take(string sessionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            if (!_pending.Remove(sessionId, out var list))
                return null;
            return new JsonArray([.. list.Select(item => (JsonNode?)item.Notice)]);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var session in _pending.Where(item => item.Value.All(entry => now - entry.At > Lifetime)).Select(item => item.Key).ToArray())
            _pending.Remove(session);
    }
}
