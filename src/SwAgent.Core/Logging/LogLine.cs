using System.Buffers;
using System.Globalization;

namespace SwAgent.Core.Logging;

/// <summary>
/// The line the worker's and the bridge's logs write for one event:
/// <c>&lt;UTC time&gt; [&lt;process id&gt;] &lt;name&gt; &lt;detail&gt;</c>, always one line. A detail that
/// spans lines (a query error lists its problems one per line) is joined with
/// <see cref="BreakMark"/>, its lines trimmed, so every line of a log starts with a time and a
/// process id and can be read, sorted and filtered line by line (first Smoke run against
/// SolidWorks 2026, 2026-11-18: refused queries broke the worker's log into lines without either).
/// </summary>
public static class LogLine
{
    /// <summary>What stands for a line break inside an event's detail.</summary>
    public const string BreakMark = " | ";

    // Every character .NET or a text viewer may take as the end of a line.
    private static readonly char[] BreakChars = ['\r', '\n', '\v', '\f', '\u0085', '\u2028', '\u2029'];

    private static readonly SearchValues<char> Breaks = SearchValues.Create(BreakChars);

    /// <summary>The log line for an event, ending with a line break.</summary>
    /// <param name="now">When it happened.</param>
    /// <param name="processId">The process writing it.</param>
    /// <param name="name">A dotted event name, for example <c>job.failed</c>.</param>
    /// <param name="detail">Free text; line breaks in it are joined with <see cref="BreakMark"/>.</param>
    /// <returns>The line.</returns>
    public static string Format(DateTimeOffset now, int processId, string name, string? detail)
    {
        ArgumentNullException.ThrowIfNull(name);
        var flat = detail is null || !detail.AsSpan().ContainsAny(Breaks)
            ? detail
            : string.Join(BreakMark, detail.Split(BreakChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return string.Create(CultureInfo.InvariantCulture, $"{now.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ} [{processId}] {name} {flat}").TrimEnd() + Environment.NewLine;
    }
}
