using SwAgent.Bridge;
using SwAgent.Bridge.Watchdog;
using SwAgent.Win32.Windows;

namespace SwAgent.Smoke;

/// <summary>
/// The startup dialogs of a SolidWorks Smoke started (SPEC/11 §14), handled by the bridge's own rule and code: each look
/// finds the process's startup dialog (<see cref="DialogRule.FindStartupDialog"/>) and hands it to a
/// <see cref="DialogAcknowledger"/>, which presses OK on a known informational message (<see cref="KnownDialogs"/>: the
/// toolbar message, the second-session journal box) and leaves every other dialog alone. Smoke started the process, so
/// it counts as owned. A dialog left alone is kept (<see cref="Waiting"/>) so a start that times out says what holds it.
/// </summary>
internal sealed class SmokeStartupDialogs : IDisposable
{
    private readonly int _pid;
    private readonly DateTimeOffset _start;
    private readonly DialogAcknowledger _acknowledger;
    private volatile nint _shown; // read by the acknowledger's thread
    private volatile string? _waiting;

    /// <summary>Watches one SolidWorks Smoke started.</summary>
    /// <param name="pid">Its process id.</param>
    /// <param name="start">Its start time.</param>
    /// <param name="say">Progress lines: what was answered or left alone.</param>
    public SmokeStartupDialogs(int pid, DateTimeOffset start, Action<string> say)
    {
        ArgumentNullException.ThrowIfNull(say);
        _pid = pid;
        _start = start;
        _acknowledger = new DialogAcknowledger(new Win32DialogInspector(), TimeProvider.System, new SayLog(say));
        _acknowledger.Done += done =>
        {
            if (!done.Acknowledged && done.Hwnd == _shown)
                _waiting = $"it shows “{done.Title}”{(done.Text is { } text ? $" (“{text}”)" : "")}, which Smoke leaves alone: {done.Reason}";
        };
    }

    /// <summary>What holds the start, when a startup dialog is up that the rule left alone; null otherwise.</summary>
    public string? Waiting => _waiting;

    /// <summary>One look; never waits.</summary>
    public void Look()
    {
        var windows = WindowSnapshot.TopLevel();
        var box = DialogRule.FindStartupDialog(windows, _pid, WindowSnapshot.Caption);
        if (_shown != 0 && box?.Hwnd != _shown)
        {
            _acknowledger.Forget(_shown);
            _waiting = null;
        }
        _shown = box?.Hwnd ?? 0;
        if (box is not { } dialog)
            return;
        var caption = WindowSnapshot.Caption(dialog.Hwnd);
        _acknowledger.Consider(new SeenDialog(dialog.Hwnd, caption.Length > 0 ? caption : dialog.ClassName, null, DateTimeOffset.UtcNow), _pid, _start, owned: true, starting: true);
    }

    /// <inheritdoc/>
    public void Dispose() => _acknowledger.Dispose();

    private sealed class SayLog(Action<string> say) : IBridgeLog
    {
        public void Event(string name, string detail = "") => say($"{name}: {detail}");
    }
}
