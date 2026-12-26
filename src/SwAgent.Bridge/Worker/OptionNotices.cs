using System.Globalization;
using System.IO;
using System.Text;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Core.Processes;

namespace SwAgent.Bridge.Worker;

/// <summary>
/// The per-user SolidWorks options SW-Agent changed and has not set back, read from the slots' journals (SPEC/01 §6): an
/// entry whose restore failed, or whose SolidWorks no longer runs. An entry a running job holds is neither, and a snippet's
/// entry counts only while its restore is owed to a running SolidWorks: for a closed one the option is never set. The worker
/// retries them and removes each one that goes back, which clears the notice; the bridge never touches SolidWorks.
/// </summary>
internal static class OptionNotices
{
    /// <summary>One sentence for each option and SolidWorks version.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell); null asks Windows.</param>
    /// <returns>The sentences; none when everything is set back.</returns>
    public static IReadOnlyList<string> Read(DataRoot dataRoot, Func<int, DateTimeOffset, bool?>? isRunning = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        isRunning ??= ProcessIdentity.IsRunning;
        var found = new List<(int? Major, PreferenceEntry Entry)>();
        foreach (var path in Files(dataRoot))
        {
            try
            {
                foreach (var instance in new JournalStore(path).Load()?.Instances ?? [])
                {
                    var preferences = instance.Entries.OfType<PreferenceEntry>().ToArray();
                    if (preferences.Length == 0)
                        continue;
                    var gone = isRunning(instance.SwPid, instance.SwStart) == false;
                    found.AddRange(preferences.Where(entry => entry.Watch ? entry.Owed && !gone && !entry.Orphaned : gone || entry.Owed)
                        .Select(entry => (instance.SwMajor, entry)));
                }
            }
            catch (IOException)
            {
                // An unreadable journal is reported by the worker that sets it aside.
            }
        }
        // The oldest value is the user's (SPEC/02 §7.2).
        return [.. found.GroupBy(item => (item.Major, item.Entry.ValueType, item.Entry.Preference))
            .Select(group => Sentence(group.Key.Major, group.OrderBy(item => item.Entry.At).First().Entry))];
    }

    private static string Sentence(int? major, PreferenceEntry entry)
    {
        // SolidWorks 2024 is major 32.
        var version = major is { } number ? "SOLIDWORKS " + (number + 1992).ToString(CultureInfo.InvariantCulture) : "SOLIDWORKS";
        return $"{version}: " + (entry.Says ?? string.Create(CultureInfo.InvariantCulture,
            $"user preference {entry.Preference} was {entry.Old.GetRawText()} before SW-Agent's work and has not been set back."));
    }

    /// <summary>At every quit: adds what is still not set back to the report the next start shows.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="isRunning">As for <see cref="Read"/>.</param>
    public static void ReportAtQuit(DataRoot dataRoot, IBridgeLog log, Func<int, DateTimeOffset, bool?>? isRunning = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var notices = Read(dataRoot, isRunning);
        if (notices.Count == 0)
            return;
        var report = "SW-Agent was quit with SolidWorks options it had not set back. " + string.Join(" ", notices);
        log.Event("quit.optionsNotRestored", report);
        try
        {
            var path = QuitReport.PathIn(dataRoot);
            var before = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() + Environment.NewLine : "";
            File.WriteAllText(path, before + report, Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.Event("quit.reportFailed", $"{error.Message}: {report}");
        }
    }

    private static IEnumerable<string> Files(DataRoot dataRoot)
    {
        try
        {
            return Directory.Exists(dataRoot.JournalDir) ? [.. Directory.EnumerateFiles(dataRoot.JournalDir, "*.json")] : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
