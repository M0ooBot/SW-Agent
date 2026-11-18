using System.Globalization;
using System.Text;

namespace SwAgent.Host.Logging;

/// <summary>Where the worker writes what it did: one line per event.</summary>
internal interface IWorkerLog
{
    /// <summary>Records an event.</summary>
    /// <param name="name">A dotted event name, for example <c>attach.chosen</c>.</param>
    /// <param name="detail">Free text: what happened, with the values that matter.</param>
    void Event(string name, string detail = "");
}

/// <summary>
/// The worker's log file, <c>&lt;data root&gt;\logs\worker-&lt;yyyy-MM-dd&gt;.log</c>: one line per event,
/// <c>&lt;UTC time&gt; [&lt;process id&gt;] &lt;name&gt; &lt;detail&gt;</c>. The worker has no window and no console,
/// so this is where the answers to "needs verification" questions are read after a run. Writing
/// never throws: a log that cannot be written must not fail a job.
/// </summary>
internal sealed class FileWorkerLog : IWorkerLog
{
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly int _pid = Environment.ProcessId;

    /// <summary>Writes into <paramref name="directory"/>.</summary>
    /// <param name="directory">The logs folder.</param>
    /// <param name="time">The clock; the system clock when null.</param>
    public FileWorkerLog(string directory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The file today's lines go to.</summary>
    public string CurrentPath => PathFor(_time.GetUtcNow());

    /// <inheritdoc/>
    public void Event(string name, string detail = "")
    {
        var now = _time.GetUtcNow();
        var line = string.Create(CultureInfo.InvariantCulture, $"{now.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ} [{_pid}] {name} {detail}").TrimEnd() + Environment.NewLine;
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllText(PathFor(now), line, Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"SwAgent.Host could not write its log: {ex.Message}. Line: {line}");
        }
    }

    private string PathFor(DateTimeOffset now) =>
        Path.Combine(_directory, "worker-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
}
