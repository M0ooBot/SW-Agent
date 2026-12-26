using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Journal;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Journal;

/// <summary>
/// Holds <c>ISldWorks.CommandInProgress</c> true over a run of calls (#60, SPEC/12): SW-Agent's reads, and the snippet where
/// <see cref="JobCommandScope"/> says so. SolidWorks serves each call from another process on
/// its own thread and, while the flag is false, updates its interface around each one; the cost grows with the open documents.
/// On 2026 SP1.1 with 21 parts open, the open-session capture's walk of a 24-feature part took 630 to 750 ms with the flag
/// false and 115 to 130 ms with it true, reading the same features. The flag blocks no user input (DESIGN.md, spike 6) and
/// changes nothing a read returns, so it is only a speed hint here: a scope that cannot journal, set or read back the flag goes on
/// without it, and a restore that does not take never fails the work under it.
/// </summary>
/// <remarks>
/// <para>SolidWorks <b>counts</b> the flag (SPEC/12 "The flag is counted", confirmed on 2026 and 2024): every <c>true</c> set needs its own <c>false</c>, and it
/// reads true until the last one, also after the process that set it has ended. So the rule for everything SW-Agent does with it:
/// set <c>true</c> only while it reads false; give back exactly one <c>false</c> for that; never set <c>false</c> for anything
/// else. A <c>true</c> set over a <c>true</c> is one SW-Agent would never give back, and a second <c>false</c> takes away another
/// holder's.</para>
/// <para>The journal entry is the debt: written before the <c>true</c>, removed once the <c>false</c> is given or the flag reads
/// false. A call that fails leaves it, and it is paid later: at the next scope or part batch, at the start and end of a job, while
/// the worker is idle (backing off to <see cref="LongestIdleDelay"/>, until it is given), or by the next worker's replay, which knows the SolidWorks process and
/// start time it belongs to. A <c>false</c> that returns is paid, whatever the flag reads afterwards: if it still reads true,
/// someone else holds it.</para>
/// </remarks>
internal sealed class CommandInProgressScope : IDisposable
{
    // Per journal (one per attached instance): the live scope, and the entries whose `false` is still to be given.
    // Scopes run on the worker STA, one at a time.
    private static readonly ConditionalWeakTable<WorkerJournal, Tracking> Journals = [];

    internal const string PhaseName = "commandFlag";

    private static readonly TimeSpan RetryWithin = TimeSpan.FromSeconds(2);

    /// <summary>How long one idle try is retried while SolidWorks rejects calls.</summary>
    internal static readonly TimeSpan IdleTryWindow = TimeSpan.FromMilliseconds(300);

    /// <summary>The wait after the first idle try that fails; it doubles up to <see cref="LongestIdleDelay"/>.</summary>
    internal static readonly TimeSpan FirstIdleDelay = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two idle tries. They go on as long as a `false` is owed: a dialog may stay up for hours.</summary>
    internal static readonly TimeSpan LongestIdleDelay = TimeSpan.FromMinutes(1);

    private readonly ISolidWorksSettings _settings;
    private readonly WorkerJournal _journal;
    private readonly CommandInProgressEntry _entry;
    private bool _finished;

    private CommandInProgressScope(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        _settings = settings;
        _journal = journal;
        _entry = entry;
    }

    /// <summary>Sets the flag for the work that follows, or returns null when the work goes on without it.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal; null goes on with the flag as it is.</param>
    /// <returns>The scope to dispose after the work, or null.</returns>
    internal static CommandInProgressScope? Enter(ISolidWorksSettings settings, WorkerJournal? journal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (journal is null || Journals.GetOrCreateValue(journal).Live is not null)
            return null;
        using var phase = JobMeasurements.Phase(PhaseName); // what switching the flag costs, in the timing log (SPEC/12)
        if (!RecoverAbandoned(settings, journal))
            return null;
        CommandInProgressEntry entry;
        try
        {
            if (journal.Entries.OfType<CommandInProgressEntry>().Any() || settings.CommandInProgress)
                return null;
            entry = journal.BeforeCommandInProgress(false);
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            return null;
        }
        var scope = new CommandInProgressScope(settings, journal, entry);
        var started = Stopwatch.GetTimestamp();
        try
        {
            SetOn(settings, journal, entry);
            if (settings.CommandInProgress)
            {
                Journals.GetOrCreateValue(journal).Live = scope;
                return scope;
            }
        }
        catch (Exception error) when (IsFlagFailure(error)) { }
        // A rejected call has already been retried by the message filter for seconds: leave the rest to the next retry.
        if (Stopwatch.GetElapsedTime(started) < RetryWithin)
            scope.Restore();
        else
            Owe(journal, entry);
        return null;
    }

    /// <summary>
    /// Sets `true` for an entry. A call SolidWorks refused (RPC_E_CALL_REJECTED, SERVERCALL_RETRYLATER) never ran, so the entry
    /// then owes nothing: a `false` for it would take another holder's.
    /// </summary>
    internal static void SetOn(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        try
        {
            settings.CommandInProgress = true;
        }
        catch (COMException error) when (ComErrors.IsRejected(error.HResult))
        {
            _ = Journals.GetOrCreateValue(journal).Paid.Add(entry.Id);
            throw;
        }
    }

    /// <summary>
    /// Whether the entry is the one of the scope open now, which a part batch may nest in: the flag it journaled is being held,
    /// not left behind.
    /// </summary>
    internal static bool Holds(WorkerJournal journal, string entryId) =>
        Journals.TryGetValue(journal, out var tracking) && tracking.Live?._entry.Id == entryId;

    /// <summary>
    /// A part batch inside an open scope: the batch leaves the flag alone, and a second one before this is disposed is refused.
    /// Null when no scope is open.
    /// </summary>
    /// <exception cref="IOException">A batch is already open in the scope.</exception>
    internal static IDisposable? BorrowForBatch(WorkerJournal journal)
    {
        if (!Journals.TryGetValue(journal, out var tracking) || tracking.Live is null)
            return null;
        if (tracking.BatchOpen)
            throw new IOException("A previous CommandInProgress change still needs to be restored before starting a part batch.");
        tracking.BatchOpen = true;
        return new Borrowed(tracking);
    }

    /// <summary>Whether a `false` is still to be given.</summary>
    internal static bool HasAbandoned(WorkerJournal journal) => Journals.TryGetValue(journal, out var tracking) && tracking.Owed.Count > 0;

    /// <summary>Whether a `false` is still to be given, not only a settled entry still to leave the journal.</summary>
    internal static bool OwesFalse(WorkerJournal journal) =>
        Journals.TryGetValue(journal, out var tracking) && tracking.Owed.Any(id => !tracking.Paid.Contains(id));

    /// <summary>Records that the entry's `false` is still to be given, by any of the retries.</summary>
    internal static void Owe(WorkerJournal journal, CommandInProgressEntry entry)
    {
        var tracking = Journals.GetOrCreateValue(journal);
        if (!tracking.Owed.Add(entry.Id))
            return;
        tracking.ResetIdle();
        journal.Log?.Event("journal.commandInProgressLeft",
            $"CommandInProgress is not yet given back: the call or the journal failed. Entry {entry.Id} is retried later.");
    }

    /// <summary>
    /// Retries a give-back that failed, at the start and end of a job and while the worker is idle. Nothing is asked of
    /// SolidWorks when there is none. On the STA.
    /// </summary>
    /// <param name="states">The journal of an attached instance.</param>
    /// <param name="instance">The attached instance.</param>
    /// <param name="settings">Its application settings.</param>
    /// <param name="idle">The clock of the idle tick, which tries only when the back-off is due; null tries now.</param>
    internal static void RetryAbandoned(Func<AttachedInstance, InstanceState> states, AttachedInstance instance,
        Func<AttachedInstance, ISolidWorksSettings> settings, TimeProvider? idle = null)
    {
        if (instance.App is not ISldWorks)
            return;
        var journal = states(instance).Journal;
        if (!HasAbandoned(journal))
            return;
        var tracking = Journals.GetOrCreateValue(journal);
        if (idle is not null && idle.GetUtcNow() < tracking.IdleDueAt)
            return;
        using var phase = JobMeasurements.Phase(PhaseName);
        if (RecoverAbandoned(settings(instance), journal))
        {
            tracking.ResetIdle();
        }
        else if (idle is not null)
        {
            var next = tracking.IdleDelay == TimeSpan.Zero ? FirstIdleDelay : tracking.IdleDelay * 2;
            tracking.IdleDelay = next < LongestIdleDelay ? next : LongestIdleDelay;
            tracking.IdleDueAt = idle.GetUtcNow() + tracking.IdleDelay;
        }
    }

    /// <summary>
    /// Gives the `false` of every entry this worker could not give earlier. Kit batches call it too, so such an entry never
    /// refuses a batch that could run.
    /// </summary>
    /// <returns>True when none is left.</returns>
    internal static bool RecoverAbandoned(ISolidWorksSettings settings, WorkerJournal journal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(journal);
        var tracking = Journals.GetOrCreateValue(journal);
        var owed = tracking.Owed;
        if (owed.Count == 0 || tracking.Live is not null)
            return true;
        foreach (var entry in journal.Entries.OfType<CommandInProgressEntry>().Where(entry => owed.Contains(entry.Id)).ToArray())
        {
            if (!TryGiveBack(settings, journal, entry))
                return false;
            owed.Remove(entry.Id);
            journal.Log?.Event("journal.commandInProgressRecovered", $"The leftover CommandInProgress entry {entry.Id} was paid.");
        }
        _ = owed.RemoveWhere(id => journal.Entries.All(entry => entry.Id != id));
        return true;
    }

    /// <summary>
    /// Gives the one `false` an entry owes and removes the entry, or only removes it when nothing is owed: the flag reads false,
    /// or this worker already gave the `false` and only the journal write failed. Within one worker a `false` that returned is
    /// therefore not given again. A flag that still reads true afterwards is held by someone else.
    /// <para>Two windows are accepted, each of which can give a second `false` and so take another holder's count: a `false` that
    /// SolidWorks ran but that still reported a failure is given again; and a worker that dies, or cannot write its journal,
    /// between the `false` and the removal leaves an entry the next worker's replay gives once more.</para>
    /// </summary>
    /// <returns>True when a `false` was given by this call.</returns>
    /// <exception cref="Exception">A call or the journal failed; the entry may stay.</exception>
    internal static bool GiveBack(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        var paid = Journals.GetOrCreateValue(journal).Paid;
        var given = false;
        if (!paid.Contains(entry.Id) && settings.CommandInProgress)
        {
            settings.CommandInProgress = false;
            _ = paid.Add(entry.Id);
            given = true;
        }
        journal.Restored(entry);
        _ = paid.Remove(entry.Id);
        if (given && settings.CommandInProgress)
            journal.Log?.Event("journal.commandInProgressStillOn",
                $"CommandInProgress still reads true after SW-Agent gave back its own (entry {entry.Id}): another holder has it.");
        return given;
    }

    /// <summary><see cref="GiveBack"/> where the caller reports the failure itself: it is owed to the retries and thrown on.</summary>
    internal static void GiveBackOrOwe(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        try
        {
            _ = GiveBack(settings, journal, entry);
        }
        catch (Exception error) when (IsFlagFailure(error) && journal.Entries.Any(left => left.Id == entry.Id))
        {
            Owe(journal, entry);
            throw;
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            // The entry is gone: nothing is left to give.
        }
    }

    /// <summary><see cref="GiveBack"/> where a failure is retried later.</summary>
    /// <returns>False when a call or the journal failed and the entry stays.</returns>
    internal static bool TryGiveBack(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressEntry entry)
    {
        try
        {
            _ = GiveBack(settings, journal, entry);
            return true;
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            return journal.Entries.All(left => left.Id != entry.Id);
        }
    }

    /// <summary>Gives the flag back; a give-back that fails is left for the retries and the replay.</summary>
    public void Dispose()
    {
        if (_finished)
            return;
        _finished = true;
        using var phase = JobMeasurements.Phase(PhaseName);
        var tracking = Journals.GetOrCreateValue(_journal);
        if (ReferenceEquals(tracking.Live, this))
            tracking.Live = null;
        Restore();
    }

    private void Restore()
    {
        var started = Stopwatch.GetTimestamp();
        if (TryGiveBack(_settings, _journal, _entry))
            return;
        // Retried at once only when the failure was quick, so a SolidWorks that rejects calls costs one such wait here.
        if (Stopwatch.GetElapsedTime(started) < RetryWithin && TryGiveBack(_settings, _journal, _entry))
            return;
        Owe(_journal, _entry);
    }

    private sealed class Tracking
    {
        // The entries whose give-back failed.
        internal HashSet<string> Owed { get; } = new(StringComparer.Ordinal);

        // The idle retry's back-off.
        internal TimeSpan IdleDelay { get; set; }
        internal DateTimeOffset IdleDueAt { get; set; }

        internal void ResetIdle() => (IdleDelay, IdleDueAt) = (TimeSpan.Zero, default);
        internal CommandInProgressScope? Live { get; set; }

        // Entries whose `false` was given, or was never owed, and that only have to leave the journal.
        internal HashSet<string> Paid { get; } = new(StringComparer.Ordinal);

        // Whether a part batch is open inside a hold. Kept here, not on the scope: a Kit write lifts the hold and takes a new one
        // while the batch stays open.
        internal bool BatchOpen { get; set; }
    }

    private sealed class Borrowed(Tracking tracking) : IDisposable
    {
        public void Dispose() => tracking.BatchOpen = false;
    }

    private static bool IsFlagFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or COMException or InvalidComObjectException or InvalidCastException;
}
