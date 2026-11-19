using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Core;

namespace SwAgent.Bridge.Timing;

/// <summary>One tool call in the timing log (SPEC/01 §12).</summary>
/// <param name="Time">When the call ended.</param>
/// <param name="Session">The session id.</param>
/// <param name="Tool">The tool called.</param>
/// <param name="Outcome"><c>ok</c>, <c>pending</c>, or the error code.</param>
/// <param name="TotalMs">The call's own time in the bridge, from request to answer.</param>
/// <param name="ResultCharacters">The answer's length in characters.</param>
/// <param name="JobId">The job the call ran or answered for, if any.</param>
/// <param name="JobTool">For <c>sw_change</c>: the tool of the job it answered for.</param>
/// <param name="Slot">The instance slot that ran the job (SPEC/02 §3.1), if any.</param>
/// <param name="QueueWaitMs">How long the job waited for the worker.</param>
/// <param name="CompileMs">Compiling the query, in the worker.</param>
/// <param name="SolidWorksMs">Running the job (SolidWorks calls included), in the worker.</param>
/// <param name="SerialiseMs">Converting the value to JSON, in the worker.</param>
/// <param name="WorkerMs">The whole job in the worker.</param>
internal sealed record TimingRecord(
    DateTimeOffset Time,
    string Session,
    string Tool,
    string Outcome,
    long TotalMs,
    int ResultCharacters,
    string? JobId = null,
    string? JobTool = null,
    string? Slot = null,
    long? QueueWaitMs = null,
    long? CompileMs = null,
    long? SolidWorksMs = null,
    long? SerialiseMs = null,
    long? WorkerMs = null);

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
    public void Write(TimingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var line = new JsonObject
        {
            ["time"] = record.Time.ToString("O", CultureInfo.InvariantCulture),
            ["session"] = record.Session,
            ["tool"] = record.Tool,
            ["jobId"] = record.JobId,
            ["jobTool"] = record.JobTool,
            ["slot"] = record.Slot,
            ["queueWaitMs"] = record.QueueWaitMs,
            ["compileMs"] = record.CompileMs,
            ["solidWorksMs"] = record.SolidWorksMs,
            ["serialiseMs"] = record.SerialiseMs,
            ["workerMs"] = record.WorkerMs,
            ["totalMs"] = record.TotalMs,
            ["resultChars"] = record.ResultCharacters,
            ["outcome"] = record.Outcome,
        };
        foreach (var empty in line.Where(p => p.Value is null).Select(p => p.Key).ToList())
            line.Remove(empty);
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(dataRoot.LogsDir);
                File.AppendAllText(dataRoot.TimingLogPath(DateOnly.FromDateTime(record.Time.LocalDateTime)), line.ToJsonString() + "\n", NoBom);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("timing.writeFailed", ex.Message);
        }
    }
}
