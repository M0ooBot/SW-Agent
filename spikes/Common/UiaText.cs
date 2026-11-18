using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace SwAgent.Spikes;

/// <summary>
/// Reads the text of a window whose text no control holds (a task dialog draws it in a <c>DirectUIHWND</c>) through
/// UI Automation, which asks the window's own provider: no COM call into SolidWorks' API, no input, no focus change.
/// <see cref="Dialogs.Find"/> polls several times a second, and a UI Automation read of a window whose thread has
/// stopped answering takes seconds, so <see cref="Carries"/> remembers its answers: a window found to carry the text
/// is remembered for the window's life (a box's text does not change once it shows it); a window that did not carry
/// it, or could not be read, is read again once <see cref="Reread"/> has passed, since a box that is still being
/// created, or hidden, may not expose its text yet (SolidWorks 2026's hidden box exposed only its title bar).
/// </summary>
public static class UiaText
{
    private static readonly TimeSpan Reread = TimeSpan.FromSeconds(1);
    private static readonly ConcurrentDictionary<(long Hwnd, string Text), bool> Carrying = new();
    private static readonly ConcurrentDictionary<(long Hwnd, string Text), long> LastMiss = new();

    /// <summary>Whether any element under <paramref name="hwnd"/> has <paramref name="text"/> in its name. False when
    /// the window cannot be read (it is then not taken to be the harness's).</summary>
    public static bool Carries(long hwnd, string text)
    {
        var key = (hwnd, text);
        if (Carrying.ContainsKey(key))
        {
            if (Win32Windows.Exists(hwnd)) return true;
            Carrying.TryRemove(key, out _); // gone: its handle may be reused by another window
        }
        long now = Stopwatch.GetTimestamp();
        if (LastMiss.TryGetValue(key, out long at) && Stopwatch.GetElapsedTime(at, now) < Reread) return false;

        bool carries = NamesUnder(hwnd) is { } names && names.Any(n => n.Contains(text, StringComparison.Ordinal));
        if (carries)
        {
            Carrying[key] = true;
            LastMiss.TryRemove(key, out _);
        }
        else
        {
            LastMiss[key] = now;
        }
        return carries;
    }

    /// <summary>The non-empty names of the window's element and its descendants, read now, or null if UI Automation
    /// could not read them.</summary>
    public static IReadOnlyList<string>? NamesUnder(long hwnd) => Read(new IntPtr(hwnd));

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
