using System.Globalization;
using System.IO;
using System.Text;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Core.Processes;

namespace SwAgent.Bridge.Worker;

/// <summary>A quit report found at bridge start.</summary>
/// <param name="Text">The report.</param>
/// <param name="KeptAt">Where the report file stays when the log could not take it (the tray points there); null once it is in the log (the file is then removed, or left behind if it cannot be).</param>
internal sealed record QuitReportFound(string Text, string? KeptAt);

/// <summary>
/// What a Quit that had to kill a worker may have left in SolidWorks (SPEC/01 §6): the bridge reads
/// every slot's journal once the workers are gone and, when it holds entries for a SolidWorks that still runs
/// (<c>DocumentVisible</c> left off, documents opened hidden), writes
/// <c>&lt;data root&gt;\quit-report.txt</c>. The next bridge start writes it to the log in full and only then
/// removes the file; the tray says once where to read it: the log, or the file when the log could
/// not take it (the file then stays for the next start). The bridge never touches SolidWorks: the
/// next worker replays the entries if that SolidWorks still runs then.
/// </summary>
internal static class QuitReport
{
    /// <summary>The report's file name under the data root.</summary>
    public const string FileName = "quit-report.txt";

    /// <summary>The report's path.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <returns>The path.</returns>
    public static string PathIn(DataRoot dataRoot)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        return Path.Combine(dataRoot.Root, FileName);
    }

    /// <summary>After Quit killed the worker: writes the report when the journal holds entries for a SolidWorks that still runs (or may).</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    /// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell); null asks Windows.</param>
    /// <returns>The report written, or null when there was nothing to report.</returns>
    public static string? WriteIfNeeded(DataRoot dataRoot, IBridgeLog log, TimeProvider time, Func<int, DateTimeOffset, bool?>? isRunning = null)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(time);
        isRunning ??= ProcessIdentity.IsRunning;
        // Every slot's journal (SPEC/02 §7.1): journal\<slot>.json.
        var instances = new List<JournalInstance>();
        foreach (var path in JournalFiles(dataRoot))
        {
            try
            {
                instances.AddRange(new JournalStore(path).Load()?.Instances ?? []);
            }
            catch (IOException ex)
            {
                log.Event("quit.journalUnreadable", $"{path}: {ex.Message}");
            }
        }

        var lines = new List<string>();
        foreach (var instance in instances)
        {
            if (isRunning(instance.SwPid, instance.SwStart) == false)
                continue;
            var off = instance.Entries.OfType<DocumentVisibleEntry>().Select(e => TypeName(e.Type)).Distinct().ToList();
            var opens = instance.Entries.OfType<HiddenOpenEntry>().Select(e => Path.GetFileName(e.Path)).Distinct().ToList();
            var left = new List<string>(5);
            if (instance.Entries.OfType<CommandInProgressEntry>().Any())
                left.Add("CommandInProgress set");
            // An owed one is named by the options report every quit makes; a snippet's own entry is not a change of SW-Agent's.
            var preferences = instance.Entries.OfType<PreferenceEntry>().Where(e => !e.Owed && !e.Watch).Select(e => e.Preference.ToString(CultureInfo.InvariantCulture)).Distinct().ToList();
            if (preferences.Count > 0)
                left.Add($"user preference {string.Join(", ", preferences)} changed");
            var graphics = instance.Entries.OfType<GraphicsEntry>().Select(e => Path.GetFileName(e.Doc)).Distinct().ToList();
            if (graphics.Count > 0)
                left.Add($"graphics updates off in {string.Join(", ", graphics)}");
            if (off.Count > 0)
                left.Add($"DocumentVisible off for {string.Join(", ", off)} (documents opened there may open hidden)");
            if (opens.Count > 0)
                left.Add($"documents open hidden from opening {string.Join(", ", opens)}");
            if (left.Count > 0)
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"SolidWorks PID {instance.SwPid} (started {instance.SwStart.ToLocalTime():g}) may have been left with {string.Join(" and ", left)}"));
        }
        if (lines.Count == 0)
            return null;

        var report = string.Create(CultureInfo.InvariantCulture, $"When SW-Agent was quit at {time.GetLocalNow():g}, its worker did not stop when asked and was stopped by force during a SolidWorks call. ")
            + string.Join(". ", lines)
            + ". If that SolidWorks still runs, SW-Agent sets this back as soon as it attaches to it; otherwise nothing is left.";
        try
        {
            Directory.CreateDirectory(dataRoot.Root);
            File.WriteAllText(PathIn(dataRoot), report, Encoding.UTF8);
            log.Event("quit.reported", report);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("quit.reportFailed", $"{ex.Message}: {report}");
        }
        return report;
    }

    // The slots' journal files; none when the folder is not there yet.
    private static IEnumerable<string> JournalFiles(DataRoot dataRoot)
    {
        try
        {
            return Directory.Exists(dataRoot.JournalDir) ? [.. Directory.EnumerateFiles(dataRoot.JournalDir, "*.json").Order(StringComparer.OrdinalIgnoreCase)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>At bridge start: the report a forced Quit left, written to the log in full and removed only after that; null when there is none.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="log">The bridge log.</param>
    /// <returns>The report, with where it stays when the log could not take it; or null.</returns>
    public static QuitReportFound? Take(DataRoot dataRoot, IBridgeLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var path = PathIn(dataRoot);
        string report;
        try
        {
            if (!File.Exists(path))
                return null;
            report = File.ReadAllText(path, Encoding.UTF8).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("quit.reportUnreadable", ex.Message);
            return null;
        }
        if (report.Length == 0)
            return null;

        // In full first: the file goes only once the log has it.
        if (!log.TryEvent("quit.report", report))
            return new QuitReportFound(report, path);
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logged already: shown from the log; the file is shown again at the next start.
            log.Event("quit.reportNotRemoved", ex.Message);
        }
        return new QuitReportFound(report, null);
    }

    private static string TypeName(int type) => type switch
    {
        1 => "parts",
        2 => "assemblies",
        3 => "drawings",
        _ => string.Create(CultureInfo.InvariantCulture, $"document type {type}"),
    };
}
