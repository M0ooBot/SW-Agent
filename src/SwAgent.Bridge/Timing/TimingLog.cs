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
// Present only for writes, so lines of other calls are as before.
        if (record.Route is { } route)
            line["route"] = route;
        if (record.OpenDocuments is { } openDocuments)
            line["openDocuments"] = openDocuments;
        if (record.Phases is { } phases)
            line["phases"] = new JsonArray([.. phases.Select(phase => (JsonNode?)new JsonObject { ["name"] = phase.Name, ["ms"] = phase.Ms })]);
        if (record.Calls is { } calls)
            line["calls"] = new JsonArray([.. calls.Select(call => (JsonNode?)new JsonObject
            {
                ["member"] = call.Member, ["count"] = call.Count, ["ms"] = call.Ms,
            })]);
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

    /// <summary>
    /// Appends a SPEC/11 measure (§9 item 4): a change whose act ran with waived rules, or an observed read, with the rules by id.
    /// Metadata only, like every line here.
    /// </summary>
    /// <param name="time">When it finished.</param>
    /// <param name="kind"><see cref="SafetyTally.WaivedChange"/> or <see cref="SafetyTally.ObservedRead"/>.</param>
    /// <param name="id">The change or read id.</param>
    /// <param name="ruleIds">The rules it relaxed.</param>
    /// <param name="session">The session that asked, when known.</param>
    /// <param name="outcome">The outcome: <c>ok</c> or the error code.</param>
    public void WriteSafety(DateTimeOffset time, string kind, string id, IReadOnlyList<string> ruleIds, string? session, string? outcome) =>
        Append(time, new JsonObject
        {
            ["kind"] = SafetyTally.Kind,
            ["time"] = time,
            ["event"] = kind,
            ["id"] = id,
            ["ruleIds"] = new JsonArray([.. ruleIds.Select(rule => (JsonNode?)rule)]),
            ["session"] = session,
            ["outcome"] = outcome,
        });

    /// <summary>
    /// The lines of one day's log that pass <paramref name="keep"/>, read line by line beside the writer; none when the file is missing
    /// or unreadable. Only the kept lines are held in memory.
    /// </summary>
    /// <param name="day">The local day.</param>
    /// <param name="keep">Which lines to return.</param>
    /// <returns>The kept lines.</returns>
    public IReadOnlyList<string> ReadDay(DateOnly day, Func<string, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        var lines = new List<string>();
        try
        {
            lock (_gate)
            {
                var path = dataRoot.TimingLogPath(day);
                if (!File.Exists(path))
                    return lines;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (keep(line))
                        lines.Add(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("timing.readFailed", ex.Message);
        }
        return lines;
    }

    /// <summary>Records in the bridge log that a monitor measure could not be taken; the call it came from is unaffected.</summary>
    /// <param name="what">What failed.</param>
    public void Failed(string what) => log.Event("timing.measureFailed", what);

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
