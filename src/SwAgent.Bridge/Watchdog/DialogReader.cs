using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace SwAgent.Bridge.Watchdog;

/// <summary>Reads the text of a SolidWorks dialog (SPEC/02 §5.2); runs on the dialog reader thread only.</summary>
internal interface IDialogTextReader
{
    /// <summary>The dialog's text, read now.</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>Its text; empty when it shows none yet; null when it could not be read.</returns>
    string? Read(nint hwnd);
}

/// <summary>
/// The dialog reader (SPEC/02 §5.2): one dedicated MTA thread of the bridge reads a dialog's text, one read at a time,
/// so a SolidWorks that does not answer stalls only the text, never detection or deadlines. The watchdog asks with
/// <see cref="TextFor"/>, which never waits: it answers what is known (null while pending) and queues a read when one
/// is due. A read still running after <see cref="Abandon"/> is abandoned for the poll that asked (its result is used if
/// it arrives while the handle lives); an empty or failed read is tried again while the handle lives (a box being created
/// shows no text yet): every <see cref="Retry"/> for the first <see cref="QuickRetries"/>, then backing off, doubling up
/// to <see cref="MaxRetry"/> (<see cref="RetryAfter"/>), since each try of a box with no static text is a UI Automation
/// walk through SolidWorks' UI thread, and a dialog of the user's may stay open, textless, for long. A handle the
/// watchdog no longer sees is forgotten, and a late result for it is dropped. Text is cut at <see cref="MaxText"/>
/// characters.
/// </summary>
internal sealed class DialogReader : IDisposable
{
    /// <summary>The longest text kept.</summary>
    public const int MaxText = 500;

    /// <summary>A read running longer than this is abandoned for the poll that asked.</summary>
    public static readonly TimeSpan Abandon = TimeSpan.FromSeconds(1);

    /// <summary>How soon an empty or failed read is tried again, for the first <see cref="QuickRetries"/> tries.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    /// <summary>How many empty or failed reads are tried again after <see cref="Retry"/> before the wait doubles.</summary>
    public const int QuickRetries = 3;

    /// <summary>The longest wait before an empty or failed read is tried again.</summary>
    public static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(8);

    private readonly Lock _gate = new();
    private readonly Dictionary<nint, Entry> _entries = [];
    private readonly BlockingCollection<(nint Hwnd, Entry Entry)> _queue = new();
    private readonly IDialogTextReader _reader;
    private readonly TimeProvider _time;
    private readonly IBridgeLog _log;
    private readonly Thread _thread;

    /// <summary>Starts the reader thread.</summary>
    /// <param name="reader">What reads a dialog's text.</param>
    /// <param name="time">The clock (when a read started, when one is due again).</param>
    /// <param name="log">The bridge log.</param>
    public DialogReader(IDialogTextReader reader, TimeProvider time, IBridgeLog log)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _thread = new Thread(Run) { IsBackground = true, Name = "SW-Agent dialog reader" };
        _thread.SetApartmentState(ApartmentState.MTA); // UI Automation's client side, never an STA (SPEC/02 §5.2)
        _thread.Start();
    }

    /// <summary>Raised on the reader thread when a dialog's text has been read.</summary>
    public event Action<nint>? TextRead;

    /// <summary>The dialog's text as far as it is known; never waits.</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>The text, or null while it is pending (a read queued or running, or the next one not due yet).</returns>
    public string? TextFor(nint hwnd)
    {
        var now = _time.GetUtcNow();
        var abandoned = false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(hwnd, out var entry))
            {
                entry = new Entry();
                _entries[hwnd] = entry;
            }
            if (entry.Text is { } text)
                return text;
            if (entry.ReadingSince is { } since)
            {
                if (now - since >= Abandon && !entry.Abandoned)
                    abandoned = entry.Abandoned = true;
            }
            else if (!entry.Queued && (entry.RetryAt is not { } due || now >= due))
            {
                entry.Queued = true;
                _queue.TryAdd((hwnd, entry));
            }
        }
        if (abandoned)
            _log.Event("dialog.readAbandoned", $"0x{hwnd:X}: the text read has run {Abandon.TotalSeconds:0} s; the dialog is reported without its text meanwhile");
        return null;
    }

    /// <summary>How many empty or failed reads in a row the dialog has had (tests).</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>The count; 0 for a handle not known.</returns>
    internal int EmptyReadsOf(nint hwnd)
    {
        lock (_gate)
            return _entries.TryGetValue(hwnd, out var entry) ? entry.EmptyReads : 0;
    }

    /// <summary>The watchdog no longer sees the dialog: its handle is forgotten (it may be reused by another window).</summary>
    /// <param name="hwnd">The dialog.</param>
    public void Forget(nint hwnd)
    {
        lock (_gate)
            _entries.Remove(hwnd);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _queue.CompleteAdding();
        // A read stuck in a SolidWorks that does not answer keeps the thread; it is a background thread.
        if (_thread.Join(TimeSpan.FromSeconds(2)))
            _queue.Dispose();
    }

    /// <summary>How long after its n-th empty or failed read in a row a dialog's text is tried again: 1, 1, 1, 2, 4, 8, 8… s.</summary>
    /// <param name="emptyReads">The empty or failed reads so far, from 1.</param>
    /// <returns>The wait.</returns>
    internal static TimeSpan RetryAfter(int emptyReads)
    {
        if (emptyReads <= QuickRetries)
            return Retry;
        var doublings = Math.Min(emptyReads - QuickRetries, 8); // past the cap long before: no overflow
        var wait = Retry * (1 << doublings);
        return wait < MaxRetry ? wait : MaxRetry;
    }

    /// <summary>Cuts a text to <see cref="MaxText"/> characters.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text, cut with an ellipsis when longer.</returns>
    internal static string Cut(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= MaxText ? trimmed : trimmed[..(MaxText - 1)] + "…";
    }

    private void Run()
    {
        foreach (var (hwnd, entry) in _queue.GetConsumingEnumerable())
        {
            lock (_gate)
            {
                entry.Queued = false;
                if (!_entries.TryGetValue(hwnd, out var live) || !ReferenceEquals(live, entry))
                    continue; // forgotten while queued
                entry.ReadingSince = _time.GetUtcNow();
            }
            string? text;
            try
            {
                text = _reader.Read(hwnd);
            }
#pragma warning disable CA1031 // A read that throws is a failed read: tried again in a second.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("dialog.readFailed", $"0x{hwnd:X}: {ex.GetType().Name}: {ex.Message}");
                text = null;
            }
            bool read;
            lock (_gate)
            {
                entry.ReadingSince = null;
                entry.Abandoned = false;
                read = !string.IsNullOrWhiteSpace(text) && _entries.TryGetValue(hwnd, out var live) && ReferenceEquals(live, entry);
                if (read)
                    entry.Text = Cut(text!);
                else
                    entry.RetryAt = _time.GetUtcNow() + RetryAfter(++entry.EmptyReads);
            }
            if (!read)
                continue;
            try
            {
                TextRead?.Invoke(hwnd);
            }
#pragma warning disable CA1031 // A listener must not end the reader thread.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("dialog.listenerFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    // Guarded by _gate.
    private sealed class Entry
    {
        public string? Text { get; set; }

        public bool Queued { get; set; }

        public DateTimeOffset? ReadingSince { get; set; }

        public bool Abandoned { get; set; }

        public DateTimeOffset? RetryAt { get; set; }

        public int EmptyReads { get; set; }
    }
}

/// <summary>
/// The real <see cref="IDialogTextReader"/> (SPEC/02 §5.2, DESIGN.md §7.3): the text of the dialog's static controls
/// (<c>WM_GETTEXT</c> with <c>SMTO_ABORTIFHUNG</c>, at most 100 ms each); when there is none (a task dialog: SolidWorks
/// 2026's <c>SendMsgToUser2</c> box is a <c>#32770</c> whose text a <c>DirectUIHWND</c> draws, spike 1), through UI
/// Automation, which asks the window's own provider (<c>WM_GETOBJECT</c>, the one message the bridge lets reach
/// SolidWorks' UI thread): the names of its text elements, else of every element but buttons. Hidden static controls
/// (a box's spare labels) are left out, as the user does not see them. Ported from
/// <c>spikes/Common/UiaText.cs</c>. Nothing is activated, focused or answered.
/// </summary>
internal sealed class Win32DialogTextReader : IDialogTextReader
{
    /// <inheritdoc/>
    public string? Read(nint hwnd)
    {
        var statics = StaticTexts(hwnd);
        return statics.Count > 0 ? string.Join("\n", statics) : AutomationText(hwnd);
    }

    /// <summary>The non-empty texts of the window's shown static controls, in order.</summary>
    /// <param name="hwnd">The dialog.</param>
    /// <returns>The texts.</returns>
    internal static unsafe List<string> StaticTexts(nint hwnd)
    {
        var children = new List<nint>();
        var handle = GCHandle.Alloc(children);
        try
        {
            WatchdogNative.EnumChildWindows(hwnd, &Collect, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        var texts = new List<string>();
        var className = new char[64];
        foreach (var child in children)
        {
            var length = WatchdogNative.GetClassName(child, className, className.Length);
            if (length <= 0 || !new string(className, 0, length).Equals("Static", StringComparison.OrdinalIgnoreCase) || !WatchdogNative.IsWindowVisible(child))
                continue;
            if (ControlText(child) is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text))
                texts.Add(text.Trim());
        }
        return texts;
    }

    private static unsafe string ControlText(nint hwnd)
    {
        const int Size = 2048;
        var buffer = new char[Size];
        fixed (char* p = buffer)
        {
            var ok = WatchdogNative.SendMessageTimeout(hwnd, WatchdogNative.WmGetText, Size, p,
                WatchdogNative.SmtoAbortIfHung | WatchdogNative.SmtoErrorOnExit, WatchdogNative.TextTimeoutMs, out var copied);
            return ok == 0 ? "" : new string(buffer, 0, (int)Math.Clamp(copied, 0, Size));
        }
    }

    private static string? AutomationText(nint hwnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var texts = DistinctNames(Names(root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))));
            if (texts.Count == 0)
            {
                var title = root.Current.Name?.Trim();
                texts = DistinctNames(Names(root.FindAll(TreeScope.Descendants, new NotCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))));
                if (title is not null)
                    texts.Remove(title);
            }
            return string.Join("\n", texts);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The names, trimmed, with blanks and repeats left out, in order (a repeat differing only by surrounding whitespace is one).</summary>
    /// <param name="names">The elements' names.</param>
    /// <returns>The distinct names.</returns>
    internal static List<string> DistinctNames(IEnumerable<string?> names)
    {
        var distinct = new List<string>();
        foreach (var name in names)
        {
            var trimmed = name?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !distinct.Contains(trimmed))
                distinct.Add(trimmed);
        }
        return distinct;
    }

    private static IEnumerable<string?> Names(AutomationElementCollection elements)
    {
        foreach (AutomationElement element in elements)
            yield return element.Current.Name;
    }

    [UnmanagedCallersOnly]
    private static int Collect(nint hwnd, nint state)
    {
        ((List<nint>)GCHandle.FromIntPtr(state).Target!).Add(hwnd);
        return 1;
    }
}
