using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    /// <summary>Marks entries as held by a scope that will restore them itself.</summary>
    internal static void Hold(WorkerJournal journal, IEnumerable<string> ids) => Journals.GetOrCreateValue(journal).Live.UnionWith(ids);

    internal static void Release(WorkerJournal journal, IEnumerable<string> ids) => Journals.GetOrCreateValue(journal).Live.ExceptWith(ids);

    /// <summary>Records that these entries' restores failed: the user is told, and the next idle tick tries without delay.</summary>
    internal static void Owe(WorkerJournal journal, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
            return;
        Journals.GetOrCreateValue(journal).ResetIdle();
        try
        {
            journal.MarkOwed(ids);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            journal.Log?.Event("journal.preferenceLeft", $"The entries could not be marked: {error.Message}");
        }
    }

    private static PreferenceEntry[] Outstanding(WorkerJournal journal)
    {
        var live = Journals.GetOrCreateValue(journal).Live;
        return [.. journal.Entries.OfType<PreferenceEntry>().Where(entry => !live.Contains(entry.Id))];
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
        var entries = Outstanding(journal);
        if (entries.Length == 0)
            return;
        var tracking = Journals.GetOrCreateValue(journal);
        if (idle is not null && idle.GetUtcNow() < tracking.IdleDueAt)
            return;
        using var phase = JobMeasurements.Phase(PhaseName);
        var solidWorks = settings(instance);
        var failed = new List<string>();
        foreach (var group in entries.GroupBy(entry => (entry.ValueType, entry.Preference)))
        {
            var oldest = group.OrderBy(entry => entry.At).First();
            try
            {
                solidWorks.SetPreference(oldest.ValueType, oldest.Preference, oldest.Old);
                if (PreferenceEntry.SameValue(oldest.ValueType, solidWorks.GetPreference(oldest.ValueType, oldest.Preference), oldest.Old))
                {
                    journal.Remove([.. group.Select(entry => entry.Id)]);
                    journal.Log?.Event("journal.preferenceRestored",
                        $"{oldest.ValueType} preference {oldest.Preference} set back to {oldest.Old.GetRawText()}");
                    continue;
                }
            }
            catch (Exception error) when (IsFailure(error)) { }
            failed.AddRange(group.Where(entry => !entry.Owed).Select(entry => entry.Id));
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
