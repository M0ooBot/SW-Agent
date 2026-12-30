using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Journal;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;

namespace SwAgent.Host.Journal;

/// <summary>
/// The preference entries no live scope holds are restores that did not take, or were never tried: they are retried at the
/// start and end of a job and while the worker is idle, with the back-off and short window of the CommandInProgress
/// give-back, until the value reads as it was. On the STA.
/// </summary>
internal static class PreferenceRestore
{
    private static readonly ConditionalWeakTable<WorkerJournal, Tracking> Journals = [];

    internal const string PhaseName = "optionRestore";

    // Entries that are finished and could not be removed: never set back, only removed, for as long as this worker lives. By
    // id and not by journal, so that a later attach in the same worker still knows them.
    private static readonly ConcurrentDictionary<string, byte> Settled = new(StringComparer.Ordinal);

    /// <summary>Whether this entry is finished and only waits to be removed.</summary>
    internal static bool IsSettled(string id) => Settled.ContainsKey(id);

    /// <summary>Records entries that are finished and could not be removed.</summary>
    internal static void Settle(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            Settled[id] = 0;
    }

    /// <summary>Tries again to remove the finished entries of a journal. Nothing is asked of SolidWorks.</summary>
    internal static void RemoveSettled(WorkerJournal journal)
    {
        string[] ids = [.. journal.Entries.Where(entry => IsSettled(entry.Id)).Select(entry => entry.Id)];
        if (ids.Length == 0)
            return;
        try
        {
            journal.Remove(ids);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return; // Tried again at the next job or idle tick.
        }
        Release(journal, ids);
        foreach (var id in ids)
            _ = Settled.TryRemove(id, out _);
    }

    /// <summary>Marks entries as held by a scope that will restore them itself.</summary>
    internal static void Hold(WorkerJournal journal, IEnumerable<string> ids) => Journals.GetOrCreateValue(journal).Live.UnionWith(ids);

    internal static void Release(WorkerJournal journal, IEnumerable<string> ids) => Journals.GetOrCreateValue(journal).Live.ExceptWith(ids);

    /// <summary>How one attempt to set an option back ended.</summary>
    internal enum Outcome
    {
        /// <summary>It already read its old value.</summary>
        AsBefore,

        /// <summary>Set back and read back.</summary>
        Restored,

        /// <summary>It reads neither its old value nor what SW-Agent left: someone has chosen since, and it is left.</summary>
        ChosenSince,

        /// <summary>The value did not take.</summary>
        Failed,
    }

    /// <summary>
    /// Sets one option back to the oldest entry's value, only while it still reads a value SW-Agent left, where the entries
    /// say what that was.
    /// </summary>
    internal static Outcome Restore(ISolidWorksSettings settings, IReadOnlyCollection<PreferenceEntry> entries)
    {
        var oldest = entries.OrderBy(entry => entry.At).First();
        var (type, id, old) = (oldest.ValueType, oldest.Preference, oldest.Old);
        var now = settings.GetPreference(type, id);
        var asBefore = PreferenceEntry.SameValue(type, now, old);
        var left = entries.Where(entry => entry.Left is not null).Select(entry => entry.Left!.Value).ToArray();
        if (!asBefore && left.Length != 0 && !left.Any(value => PreferenceEntry.SameValue(type, now, value)))
            return Outcome.ChosenSince;
        // Set also when it already reads so: that changes nothing, and replay sets the old value and reads it back (SPEC/02 §7.2).
        settings.SetPreference(type, id, old);
        if (!PreferenceEntry.SameValue(type, settings.GetPreference(type, id), old))
            return Outcome.Failed;
        return asBefore ? Outcome.AsBefore : Outcome.Restored;
    }

    /// <summary>Whether SolidWorks refused the call: it is busy, and further calls would wait too.</summary>
    internal static bool IsRejected(Exception error) => error is COMException com && ComErrors.IsRejected(com.HResult);

    /// <summary>Records that these entries' restores failed: the user is told, and the next idle tick tries without delay.</summary>
    internal static void Owe(WorkerJournal journal, IReadOnlyCollection<string> ids, IReadOnlyDictionary<string, JsonElement>? left = null)
    {
        if (ids.Count == 0)
            return;
        Journals.GetOrCreateValue(journal).ResetIdle();
        try
        {
            journal.MarkOwed(ids, left);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            journal.Log?.Event("journal.preferenceLeft", $"The entries could not be marked: {error.Message}");
        }
    }

    private static PreferenceEntry[] Outstanding(WorkerJournal journal)
    {
        var live = Journals.GetOrCreateValue(journal).Live;
        // A closed SolidWorks' snippet entry is never set: the replay reads it, reports it and drops it.
        return [.. journal.Entries.OfType<PreferenceEntry>()
            .Where(entry => !entry.Orphaned && !live.Contains(entry.Id) && !IsSettled(entry.Id))];
    }

    /// <summary>Tries to set every outstanding option back to its oldest recorded value. Nothing is asked when there is none.</summary>
    /// <param name="states">The journal of an attached instance.</param>
    /// <param name="instance">The attached instance.</param>
    /// <param name="settings">Its application settings.</param>
    /// <param name="idle">The clock of the idle tick, which tries only when the back-off is due; null tries now.</param>
    internal static void Retry(Func<AttachedInstance, InstanceState> states, AttachedInstance instance,
        Func<AttachedInstance, ISolidWorksSettings> settings, TimeProvider? idle = null)
    {
        if (instance.App is not ISldWorks)
            return;
        var journal = states(instance).Journal;
        RemoveSettled(journal); // at each job's start and end and on the idle tick, whatever the back-off says
        var entries = Outstanding(journal);
        if (entries.Length == 0)
            return;
        var tracking = Journals.GetOrCreateValue(journal);
        if (idle is not null && idle.GetUtcNow() < tracking.IdleDueAt)
            return;
        using var phase = JobMeasurements.Phase(PhaseName);
        var solidWorks = settings(instance);
        var failed = new List<string>();
        var rejected = false;
        foreach (var group in entries.GroupBy(entry => (entry.ValueType, entry.Preference)))
        {
            PreferenceEntry[] same = [.. group];
            if (!rejected)
            {
                try
                {
                    var outcome = Restore(solidWorks, same);
                    if (outcome != Outcome.Failed)
                    {
                        journal.Remove([.. same.Select(entry => entry.Id)]);
                        journal.Log?.Event("journal.preferenceRestored", $"{group.Key.ValueType} preference {group.Key.Preference}: {outcome}");
                        continue;
                    }
                }
                catch (Exception error) when (IsFailure(error))
                {
                    rejected = IsRejected(error);
                }
            }
            failed.AddRange(same.Where(entry => !entry.Owed).Select(entry => entry.Id));
        }
        if (failed.Count != 0)
            Owe(journal, failed);
        if (Outstanding(journal).Length == 0)
            tracking.ResetIdle();
        else if (idle is not null)
        {
            var next = tracking.IdleDelay == TimeSpan.Zero ? CommandInProgressScope.FirstIdleDelay : tracking.IdleDelay * 2;
            tracking.IdleDelay = next < CommandInProgressScope.LongestIdleDelay ? next : CommandInProgressScope.LongestIdleDelay;
            tracking.IdleDueAt = idle.GetUtcNow() + tracking.IdleDelay;
        }
    }

    internal static bool IsFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or COMException or InvalidComObjectException or InvalidCastException
            or InvalidOperationException;

    private sealed class Tracking
    {
        internal HashSet<string> Live { get; } = new(StringComparer.Ordinal);
        internal TimeSpan IdleDelay { get; set; }
        internal DateTimeOffset IdleDueAt { get; set; }

        internal void ResetIdle() => (IdleDelay, IdleDueAt) = (TimeSpan.Zero, default);
    }
}
