using System.Collections.Concurrent;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;

namespace SwAgent.Host.Tests.Support;

/// <summary>A log that keeps its lines.</summary>
internal sealed class TestLog : IWorkerLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public void Event(string name, string detail = "") => _lines.Enqueue((name + " " + detail).TrimEnd());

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

    public (AttachedInstance? Instance, string Reason) Find(int? pinnedPid)
    {
        Asked.Enqueue(pinnedPid);
        Block?.Wait(TimeSpan.FromSeconds(30));
        return _answers.TryDequeue(out var next) && next is not null ? (next, "fake") : (null, "no SolidWorks (fake)");
    }

    public static AttachedInstance Instance(int pid = 4242) =>
        new(pid, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), "34.0.0", new object());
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
