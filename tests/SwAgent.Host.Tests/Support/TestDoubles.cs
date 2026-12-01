using System.Collections.Concurrent;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Win32.Windows;

namespace SwAgent.Host.Tests.Support;

/// <summary>A log that keeps its lines.</summary>
internal sealed class TestLog(Action<string>? beforeEvent = null) : IWorkerLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public void Event(string name, string detail = "")
    {
        beforeEvent?.Invoke(name);
        _lines.Enqueue((name + " " + detail).TrimEnd());
    }

    public bool Has(string name) => _lines.Any(l => l.StartsWith(name + " ", StringComparison.Ordinal) || l == name);
}

/// <summary>A finder that returns what the test queues, and records what it was asked.</summary>
internal sealed class FakeFinder : ISolidWorksFinder
{
    private readonly ConcurrentQueue<AttachedInstance?> _answers = new();

    public ConcurrentQueue<int?> Asked { get; } = new();

    public int Calls => Asked.Count;

    /// <summary>When set, every look waits for it first (a SolidWorks that does not answer).</summary>
    public ManualResetEventSlim? Block { get; set; }

    /// <summary>The next answers; when none is queued the answer is "none".</summary>
    public void Next(AttachedInstance? instance) => _answers.Enqueue(instance);

    /// <summary>The attached instance each look was given (null when not attached).</summary>
    public ConcurrentQueue<AttachedInstance?> Current { get; } = new();

    public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid, AttachedInstance? current = null)
    {
        Asked.Enqueue(pinnedPid);
        Current.Enqueue(current);
        Block?.Wait(TimeSpan.FromSeconds(30));
        return _answers.TryDequeue(out var next) && next is not null ? (next, "fake") : (null, "no SolidWorks (fake)");
    }

    public static AttachedInstance Instance(int pid = 4242) =>
        new(pid, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), "34.0.0", new object());
}

/// <summary>A dialog check the test sets: the dialog "up" now, or none.</summary>
internal sealed class FakeDialogs : IDialogDetector
{
    private volatile SolidWorksDialog? _up;
    private int _asked;

    /// <summary>How many times the check was asked.</summary>
    public int Asked => Volatile.Read(ref _asked);

    /// <summary>Puts a dialog up (a title), or takes it down (null).</summary>
    public void Show(string? title) => _up = title is null ? null : new SolidWorksDialog(1, "#32770", title);

    public SolidWorksDialog? FindModal(int swPid)
    {
        Interlocked.Increment(ref _asked);
        return _up;
    }

    public string Describe(int swPid) => _up is { } dialog ? $"'{dialog.Title}' (#32770)" : "no dialog (fake)";
}

/// <summary>A replayer the test scripts: whether there are entries, and what each pass returns (the last one repeats).</summary>
internal sealed class FakeReplayer(bool hasEntries, params ReplayOutcome[] passes) : IJournalReplayer
{
    private readonly ConcurrentQueue<ReplayOutcome> _passes = new(passes);
    private ReplayOutcome _last = passes.Length > 0 ? passes[^1] : ReplayOutcome.Done;
    private int _replays;

    /// <summary>How many passes ran.</summary>
    public int Replays => Volatile.Read(ref _replays);

    /// <summary>Called on each pass, on the STA thread, before it answers.</summary>
    public Action? OnReplay { get; set; }

    /// <summary>What each pass reports.</summary>
    public IReadOnlyList<string>? Report { get; set; }

    /// <summary>Whether there are entries now; a test may add some after the start.</summary>
    public bool Entries { get; set; } = hasEntries;

    /// <summary>A pass that ends <see cref="ReplayOutcome.Done"/> clears the entries (as the real replay does).</summary>
    public bool EntriesGoWhenDone { get; init; }

    /// <summary>Called on each entries check, on the STA thread, before it answers (a test may hold it there).</summary>
    public Action? OnHasEntries { get; set; }

    public bool HasEntries(AttachedInstance instance)
    {
        OnHasEntries?.Invoke();
        return Entries;
    }

    public ReplayPass Replay(AttachedInstance instance)
    {
        Interlocked.Increment(ref _replays);
        OnReplay?.Invoke();
        if (_passes.TryDequeue(out var next))
            _last = next;
        if (_last == ReplayOutcome.Done && EntriesGoWhenDone)
            Entries = false;
        return new ReplayPass(_last, "fake pass: " + _last, Report);
    }
}

/// <summary>A journal that records, in order, what was written, into a shared event list.</summary>
internal sealed class RecordingJournal(List<string> events) : IWorkerJournal
{
    public List<JournalEntry> Entries { get; } = [];

    public bool FailNextAppend { get; set; }

    /// <summary>Removing a hidden open's entry fails (a disk that stopped taking writes).</summary>
    public bool FailOpenEntryRemoval { get; set; }

    /// <summary>Removing visibility entries throws this (a guard against what a store might throw).</summary>
    public Exception? VisibleEntryRemovalThrows { get; set; }

    private readonly Dictionary<string, string[]> _hiddenExclusions = new(StringComparer.Ordinal);
    public bool FailReplacement { get; set; }

    public IReadOnlyList<string> HiddenOpenExclusions(string id) => _hiddenExclusions.GetValueOrDefault(id) ?? [];
    public void SaveHiddenOpenExclusions(string id, IEnumerable<string> paths) => _hiddenExclusions[id] = [.. paths];
    public void ClearHiddenOpenExclusions(string id) => _hiddenExclusions.Remove(id);

    public HiddenOpenEntry? FindHiddenOpen(string id) => Entries.OfType<HiddenOpenEntry>().FirstOrDefault(entry => entry.Id == id);

    public void Replace(JournalEntry entry)
    {
        if (FailReplacement)
            throw new IOException("Could not write the journal.");
        var index = Entries.FindIndex(e => e.Id == entry.Id);
        Entries[index] = entry;
        events.Add("journal.replace " + Describe(entry));
    }

    public void Append(IReadOnlyList<JournalEntry> entries)
    {
        if (entries.Count == 0)
            return;
        if (FailNextAppend)
        {
            FailNextAppend = false;
            events.Add("journal.append failed");
            throw new IOException("disk full (test)");
        }
        foreach (var entry in entries)
        {
            Entries.Add(entry);
            events.Add("journal.append " + Describe(entry));
        }
    }

    public void Remove(IReadOnlyCollection<string> entryIds)
    {
        if (VisibleEntryRemovalThrows is { } thrown && Entries.Any(e => e is DocumentVisibleEntry && entryIds.Contains(e.Id)))
        {
            events.Add("journal.remove failed");
            throw thrown;
        }
        if (FailOpenEntryRemoval && Entries.Any(e => e is HiddenOpenEntry && entryIds.Contains(e.Id)))
        {
            events.Add("journal.remove failed");
            throw new IOException("disk full (test)");
        }
        foreach (var entry in Entries.Where(e => entryIds.Contains(e.Id)).ToList())
        {
            Entries.Remove(entry);
            events.Add("journal.remove " + Describe(entry));
        }
    }

    private static string Describe(JournalEntry entry) => entry switch
    {
        DocumentVisibleEntry v => $"visible {v.Type} old={v.Old}",
        HiddenOpenEntry o => $"open {Path.GetFileName(o.Path)} before=[{string.Join(",", o.OpenBefore.Select(Path.GetFileName))}]",
        _ => entry.GetType().Name,
    };
}
