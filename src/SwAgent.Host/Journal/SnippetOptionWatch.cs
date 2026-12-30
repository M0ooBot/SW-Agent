using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Journal;

/// <summary>
/// Reads the <see cref="WatchedOptions"/> before a snippet and compares them after it. A change a snippet made with a raw
/// call is reported with both values and left as it is, since the user may have asked for exactly that; a snippet that threw
/// or was cancelled has it put back. The values are journaled first, so a worker that dies during the snippet leaves its
/// successor's replay to put them back. One watch belongs to one job on the STA; without one the snippet just runs.
/// </summary>
internal sealed class SnippetOptionWatch : IDisposable
{
    internal const string PhaseName = "snippetOptions";

    [ThreadStatic]
    private static SnippetOptionWatch? _current;

    private readonly Func<ISolidWorksSettings> _settings;
    private readonly Func<WorkerJournal> _journal;
    private readonly Action<JobFinding> _report;
    private readonly Func<IDisposable?> _brief;
    private readonly SnippetOptionWatch? _previous;

    private SnippetOptionWatch(Func<ISolidWorksSettings> settings, Func<WorkerJournal> journal, Action<JobFinding> report,
        Func<IDisposable?> brief)
    {
        (_settings, _journal, _report, _brief) = (settings, journal, report, brief);
        _previous = _current;
    }

    /// <summary>Makes this the watch of the current thread until disposed. Nothing is read until a snippet runs.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal.</param>
    /// <param name="report">Told what a snippet did to an option.</param>
    /// <param name="brief">Shortens how long a refused call is retried while the options are compared; null leaves it.</param>
    internal static SnippetOptionWatch Begin(Func<ISolidWorksSettings> settings, Func<WorkerJournal> journal, Action<JobFinding> report,
        Func<IDisposable?>? brief = null) =>
        _current = new SnippetOptionWatch(settings, journal, report, brief ?? (() => null));

    public void Dispose() => _current = _previous;

    /// <summary>Runs the snippet between the two readings.</summary>
    internal static void Around(Action snippet, CancellationToken cancel)
    {
        if (_current is not { } watch)
        {
            snippet();
            return;
        }
        var held = watch.Before();
        var completed = false;
        try
        {
            snippet();
            completed = !cancel.IsCancellationRequested;
        }
        finally
        {
            watch.After(held, completed);
        }
    }

    private PreferenceEntry[] Before()
    {
        using var phase = JobMeasurements.Phase(PhaseName);
        try
        {
            var settings = _settings();
            var journal = _journal();
            var entries = journal.BeforeSnippetOptions(
                [.. WatchedOptions.All.Select(option => (option.Type, option.Id, settings.GetPreference(option.Type, option.Id)))]);
            PreferenceRestore.Hold(journal, entries.Select(entry => entry.Id));
            return entries;
        }
#pragma warning disable CA1031 // Watching is a safeguard: whatever fails, the snippet still runs.
        catch (Exception error)
#pragma warning restore CA1031
        {
            Report($"SW-Agent could not read the SolidWorks options before the snippet, so changes to them are not reported: {error.Message}");
            return [];
        }
    }

    private void After(PreferenceEntry[] held, bool completed)
    {
        if (held.Length == 0)
            return;
        using var phase = JobMeasurements.Phase(PhaseName);
        WorkerJournal journal;
        try
        {
            journal = _journal();
        }
#pragma warning disable CA1031 // This runs in a finally: it must not replace the snippet's own failure.
        catch (Exception)
#pragma warning restore CA1031
        {
            return;
        }
        // After a snippet that succeeded nothing may ever be set back, so the entries go before anything else is asked: a
        // worker that dies here leaves none to replay. Entries that could not be removed stay held, so this worker never
        // retries them.
        if (completed)
            Forget(journal, [.. held.Select(entry => entry.Id)]);
        using var brief = _brief();
        var rejected = false;
        var done = new List<string>();
        var left = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var owed = new List<string>();
        foreach (var entry in held)
        {
            var option = WatchedOptions.Find(entry.ValueType, entry.Preference)!;
            var was = WatchedOptions.Value(entry.ValueType, entry.Preference, entry.Old);
            try
            {
                if (rejected)
                    throw new InvalidOperationException("SolidWorks refused an earlier call.");
                var settings = _settings();
                var now = settings.GetPreference(entry.ValueType, entry.Preference);
                // A Kit preference scope that could not restore it has its own entry, which is retried.
                if (PreferenceEntry.SameValue(entry.ValueType, now, entry.Old) || journal.Entries.OfType<PreferenceEntry>()
                        .Any(other => !other.Watch && other.ValueType == entry.ValueType && other.Preference == entry.Preference))
                {
                    done.Add(entry.Id);
                    continue;
                }
                var becomes = WatchedOptions.Value(entry.ValueType, entry.Preference, now);
                if (completed)
                {
                    Report($"The snippet changed the SolidWorks option '{option.Name}' from {was} to {becomes}. SW-Agent left it so, " +
                        $"since you may have asked for it. To set it back, {option.HowToChange}.");
                    continue;
                }
                left[entry.Id] = now;
                settings.SetPreference(entry.ValueType, entry.Preference, entry.Old);
                if (!PreferenceEntry.SameValue(entry.ValueType, settings.GetPreference(entry.ValueType, entry.Preference), entry.Old))
                    throw new InvalidOperationException("The value did not take.");
                Report($"The snippet failed or was stopped after changing the SolidWorks option '{option.Name}' from {was} to " +
                    $"{becomes}; SW-Agent put it back to {was}.");
                done.Add(entry.Id);
            }
#pragma warning disable CA1031 // As above: whatever fails is reported.
            catch (Exception error)
#pragma warning restore CA1031
            {
                rejected |= PreferenceRestore.IsRejected(error);
                if (completed)
                    Report($"Whether the snippet changed the SolidWorks option '{option.Name}' could not be checked. It was {was}; " +
                        $"to set it back, {option.HowToChange}.");
                else
                {
                    Report($"The snippet failed or was stopped, and the SolidWorks option '{option.Name}' could not be set back to " +
                        $"{was}. SW-Agent goes on trying; to set it yourself, {option.HowToChange}.");
                    owed.Add(entry.Id);
                }
            }
        }
        if (completed)
            return;
        Forget(journal, done);
        PreferenceRestore.Release(journal, owed);
        PreferenceRestore.Owe(journal, owed, left);
    }

    // Removes entries and lets them go; one that cannot be removed is settled: never set back, and removed when it can be.
    private static void Forget(WorkerJournal journal, IReadOnlyCollection<string> ids)
    {
        try
        {
            journal.Remove(ids);
            PreferenceRestore.Release(journal, ids);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PreferenceRestore.Settle(ids);
            journal.Log?.Event("journal.preferenceLeft", $"Snippet option entries could not be removed: {error.Message}");
        }
    }

    private void Report(string detail) => _report(new(JobFinding.UserOptionChanged, "", detail));
}
