using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace SwAgent.Spikes;

/// <summary>
/// Reads the text of a window whose text no control holds (a task dialog draws it in a <c>DirectUIHWND</c>) through
/// UI Automation, which asks the window's own provider: no COM call into SolidWorks' API, no input, no focus change.
/// Results are kept per window handle, because <see cref="Dialogs.Find"/> is polled several times a second and a
/// UI Automation read of a window whose thread has stopped answering takes seconds: a read that found the text is
/// kept for the window's life (a box's text does not change), one that could not read it is retried after
/// <see cref="RetryUnreadable"/>.
/// </summary>
public static class UiaText
{
    private static readonly TimeSpan RetryUnreadable = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<long, Reading> Readings = new();

    private sealed record Reading(IReadOnlyList<string>? Names, long AtTicks);

    /// <summary>Whether any element under <paramref name="hwnd"/> has <paramref name="text"/> in its name. False when
    /// the window cannot be read (it is then not taken to be the harness's).</summary>
    public static bool Carries(long hwnd, string text) =>
        NamesUnder(hwnd) is { } names && names.Any(n => n.Contains(text, StringComparison.Ordinal));

    /// <summary>The non-empty names of the window's element and its descendants, or null if UI Automation could not
    /// read them.</summary>
    public static IReadOnlyList<string>? NamesUnder(long hwnd)
    {
        long now = Stopwatch.GetTimestamp();
        if (Readings.TryGetValue(hwnd, out var kept) && Win32Windows.Exists(hwnd)
            && (kept.Names is not null || Stopwatch.GetElapsedTime(kept.AtTicks, now) < RetryUnreadable))
            return kept.Names;
        var names = Read(new IntPtr(hwnd));
        Readings[hwnd] = new Reading(names, now);
        return names;
    }

    private static List<string>? Read(IntPtr hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var names = new List<string>();
            if (root.Current.Name is { Length: > 0 } own) names.Add(own);
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                if (e.Current.Name is { Length: > 0 } name) names.Add(name);
            }
            return names;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or TimeoutException
                                       or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
