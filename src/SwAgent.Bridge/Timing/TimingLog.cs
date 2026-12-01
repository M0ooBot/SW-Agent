using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

/// <summary>
/// The timing log (SPEC/01 §12, DESIGN.md §13.1): one JSON line per tool call to
/// <c>&lt;data root&gt;\logs\timing-&lt;date&gt;.jsonl</c> (local date). A call that answers <c>pending</c>
/// is one line; the <c>sw_change</c> call that delivers the job's result is another, carrying the job's
/// worker times. <c>SwAgent.Smoke --timing-report</c> summarises the files. Writing never
/// throws: the log must not fail a call.
/// </summary>
/// <param name="dataRoot">The data root.</param>
/// <param name="log">The bridge log, for write failures.</param>
internal sealed class TimingLog(DataRoot dataRoot, IBridgeLog log)
{
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly Lock _gate = new();

    /// <summary>Appends one record.</summary>
    /// <param name="record">The record.</param>
    public void Write(MonitorCall record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var line = new JsonObject
        {
            ["time"] = record.Time.ToString("O", CultureInfo.InvariantCulture),
            ["session"] = record.Session,
            ["sessionLabel"] = record.SessionLabel,
            ["startedAt"] = record.StartedAt,
            ["tool"] = record.Tool,
            ["jobId"] = record.JobId,
            ["jobSessionId"] = record.JobSessionId,
            ["changeId"] = record.ChangeId,
            ["workerJobId"] = record.WorkerJobId,
            ["workerTool"] = record.WorkerTool,
            ["isWorkerObservation"] = record.IsWorkerObservation,
            ["jobTool"] = record.JobTool,
            ["slot"] = record.Slot,
            ["queueWaitMs"] = record.QueueWaitMs,
            ["compileMs"] = record.CompileMs,
            ["solidWorksMs"] = record.SolidWorksMs,
            ["serialiseMs"] = record.SerialiseMs,
            ["workerMs"] = record.WorkerMs,
            ["totalMs"] = record.TotalMs,
            ["resultChars"] = record.ResultCharacters,
            ["originalResultChars"] = record.OriginalResultCharacters,
            ["estimatedTokens"] = record.EstimatedTokens,
            ["turn"] = record.Turn,
            ["turnElapsedMs"] = record.TurnElapsedMs,
            ["estimatedIdleMs"] = record.EstimatedIdleMs,
            ["callId"] = record.CallId,
            ["slowMember"] = record.SlowMember,
            ["slowMemberMs"] = record.SlowMemberMs,
            ["flags"] = record.Flags is { } flags ? new JsonArray(flags.Select(code => (JsonNode?)code).ToArray()) : null,
            ["outcome"] = record.Outcome,
        };
        if (record.Service is { } service)
            line["service"] = new JsonObject
            {
                ["client"] = service.Client, ["studyId"] = service.StudyId,
                ["initiatingSessionId"] = service.InitiatingSessionId, ["jobId"] = service.JobId,
            };
        if (record.Service?.Extension is { } extension)
            line["service"]!["extension"] = extension;
        Append(record.Time, line);
    }

    public void WriteFlag(MonitorFlag flag) => Append(flag.Time, new JsonObject
    {
        ["kind"] = "flag",
        ["time"] = flag.Time,
        ["flag"] = flag.Code,
        ["session"] = flag.SessionId,
        ["tool"] = flag.Tool,
        ["jobId"] = flag.JobId,
        ["slot"] = flag.Slot,
        ["client"] = flag.Client,
        ["sourceId"] = flag.SourceId,
    });

    private void Append(DateTimeOffset time, JsonObject line)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(dataRoot.LogsDir);
                File.AppendAllText(dataRoot.TimingLogPath(DateOnly.FromDateTime(time.LocalDateTime)), line.ToJsonString() + "\n", NoBom);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("timing.writeFailed", ex.Message);
        }
    }
}
