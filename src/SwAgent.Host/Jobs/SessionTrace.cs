using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SwAgent.Host.Jobs;

/// <summary>
/// Debug-only timings of the open-session capture and the act stages around it (#60). When the worker's environment names a
/// file in <c>SWAGENT_SESSION_TRACE</c>, each record appends one JSON line (UTC time, stage, milliseconds, detail). Release
/// builds record nothing.
/// </summary>
internal static class SessionTrace
{
    private const string Variable = "SWAGENT_SESSION_TRACE";
    private static readonly object Gate = new();

    internal static bool Enabled
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable(Variable) is { Length: > 0 } path && Path.IsPathFullyQualified(path);
#else
            return false;
#endif
        }
    }

    [Conditional("DEBUG")]
    internal static void Record(string stage, double milliseconds, JsonObject? detail = null)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } path || !Path.IsPathFullyQualified(path))
            return;
        var line = new JsonObject
        {
            ["t"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["stage"] = stage,
            ["ms"] = Math.Round(milliseconds, 1),
            ["detail"] = detail,
        }.ToJsonString() + "\n";
        lock (Gate)
        {
#pragma warning disable CA1031 // Called from finally blocks: a trace failure must never replace the operation's own exception.
            try { File.AppendAllText(path, line, Encoding.UTF8); }
            catch (Exception) { }
#pragma warning restore CA1031
        }
    }

    internal static void Time(string stage, Action work) => Time(stage, () => { work(); return 0; });

    internal static T Time<T>(string stage, Func<T> work)
    {
        if (!Enabled)
            return work();
        var started = Stopwatch.GetTimestamp();
        try { return work(); }
        finally { Record(stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }
}
