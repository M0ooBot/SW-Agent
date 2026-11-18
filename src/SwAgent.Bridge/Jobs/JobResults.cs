using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>Turns what the worker answered, or how it ended, into the agent's result (DESIGN.md §10.1, §10.5).</summary>
internal static class JobResults
{
    /// <summary>The result of a job the worker answered.</summary>
    /// <param name="job">The job.</param>
    /// <param name="message">The worker's result.</param>
    /// <param name="drives">Mapped-drive answers for rendering <c>fullResultPath</c>; null treats every drive as fixed.</param>
    /// <returns>The result (before the bridge's cap).</returns>
    public static ToolResult FromWorker(Job job, ResultMessage message, IPathSystem? drives)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(message);
        if (!message.Ok)
        {
            var error = message.Error!;
            if (error.Code == ErrorCode.Cancelled && job.CancelReason == CancelReason.Deadline)
                return DeadlineStopped(job);
            return ToolResult.Failure(error.Code, error.Message);
        }

        var value = message.Value!.Value;
        List<(string, JsonNode?)> fields = [];
        string summary;
        if (job.Request.Kind == JobKind.Tool && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("summary", out var toolSummary) && toolSummary.ValueKind == JsonValueKind.String)
        {
            summary = OneLine(toolSummary.GetString()!);
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is not ("summary" or "ok" or "error" or "truncated" or "fullResultPath"))
                    fields.Add((property.Name, JsonNode.Parse(property.Value.GetRawText())));
            }
        }
        else
        {
            summary = Describe(value, cut: message.FullResultPath is not null);
            fields.Add(("value", JsonNode.Parse(value.GetRawText())));
        }

        if (message.FullResultPath is { } path)
        {
            fields.Add(("truncated", true));
            fields.Add(("fullResultPath", PathTranslator.ToCaller(path, job.Request.Caller, drives)));
            summary += " Cut to the 20,000-character cap; the whole result is at fullResultPath.";
        }
        return ToolResult.Success(summary, fields);
    }

    /// <summary>The result of a job whose worker ended before answering.</summary>
    /// <param name="job">The job.</param>
    /// <param name="end">How the worker ended.</param>
    /// <returns>The result.</returns>
    public static ToolResult FromWorkerEnd(Job job, WorkerEnd end)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(end);
        if (end.Kind == WorkerEndKind.DeadlineKill)
        {
            return ToolResult.Failure(ErrorCode.Timeout,
                $"{Capitalised(job.DeadlineWhat ?? "the call ran past its deadline")}: SW-Agent stopped the worker and is starting a new one, " +
                "which restores SolidWorks first. Check sw_status before retrying; a query that loops needs fixing.");
        }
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
