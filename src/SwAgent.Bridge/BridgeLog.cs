using System.Globalization;
using System.IO;
using System.Text;
using SwAgent.Core.Logging;

namespace SwAgent.Bridge;

/// <summary>Where the bridge writes what it did: one line per event.</summary>
internal interface IBridgeLog
{
    /// <summary>Records an event.</summary>
    /// <param name="name">A dotted event name, for example <c>worker.ready</c>.</param>
    /// <param name="detail">Free text: what happened, with the values that matter.</param>
    void Event(string name, string detail = "");

    /// <summary>Records an event and says whether it was written (for what must not be lost, such as the quit report).</summary>
    /// <param name="name">A dotted event name.</param>
    /// <param name="detail">Free text.</param>
    /// <returns>True when the event is recorded.</returns>
    bool TryEvent(string name, string detail)
    {
        Event(name, detail);
        return true;
    }
}

/// <summary>
/// The bridge's log file, <c>&lt;data root&gt;\logs\bridge-&lt;yyyy-MM-dd&gt;.log</c>: one line per event,
/// <c>&lt;UTC time&gt; [&lt;process id&gt;] &lt;name&gt; &lt;detail&gt;</c> (<see cref="LogLine"/>), the same form as the worker's log. The
/// bridge is a tray app without a console, so this is where a run is read afterwards. Writing never
/// throws: a log that cannot be written must not fail a call.
/// </summary>
internal sealed class FileBridgeLog : IBridgeLog
{
    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly int _pid = Environment.ProcessId;

    /// <summary>Writes into <paramref name="directory"/>.</summary>
    /// <param name="directory">The logs folder.</param>
    /// <param name="time">The clock; the system clock when null.</param>
    public FileBridgeLog(string directory, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    public void Event(string name, string detail = "") => TryEvent(name, detail);

    /// <inheritdoc/>
    public bool TryEvent(string name, string detail)
    {
        var now = _time.GetUtcNow();
        var line = LogLine.Format(now, _pid, name, detail);
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllText(Path.Combine(_directory, "bridge-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"), line, Encoding.UTF8);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"SwAgent.Bridge could not write its log: {ex.Message}. Line: {line}");
            return false;
        }
    }
}
