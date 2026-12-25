using System.Globalization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core;

/// <summary>
/// The layout of the data root, <c>%LOCALAPPDATA%\SwAgentData\</c> (DESIGN.md §5): everything the
/// bridge and worker write, and the shim. A test instance (<c>--instance &lt;name&gt;</c>, Debug
/// builds only) uses <c>SwAgentData-&lt;name&gt;</c> (SPEC/01 §2).
/// </summary>
public sealed class DataRoot
{
    /// <summary>The data root folder name for the default instance.</summary>
    public const string FolderName = "SwAgentData";

    /// <summary>Uses <paramref name="root"/> as the data root of the default instance.</summary>
    /// <param name="root">An absolute folder path.</param>
    public DataRoot(string root)
        : this(root, null)
    {
    }

    /// <summary>Uses <paramref name="root"/> as the data root of a test instance, or of the default one.</summary>
    /// <param name="root">An absolute folder path.</param>
    /// <param name="instance">The test instance name (<see cref="InstanceName"/>), or null for the default instance.</param>
    public DataRoot(string root, string? instance)
    {
        _ = InstanceName.Suffix(instance);
        Instance = instance;
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root))
            throw new ArgumentException($"The data root must be an absolute path (got '{root}').", nameof(root));
        Root = Path.TrimEndingDirectorySeparator(root);
    }

    /// <summary>The data root folder.</summary>
    public string Root { get; }

    /// <summary>The test instance this data root belongs to, or null for the default instance.</summary>
    public string? Instance { get; }

    /// <summary><c>bin\</c>: the shim and the monitor under fixed names (DESIGN.md §6.3).</summary>
    public string BinDir => Path.Combine(Root, "bin");

    /// <summary><c>bin\SwAgent.Shim.exe</c>.</summary>
    public string ShimPath => Path.Combine(BinDir, "SwAgent.Shim.exe");

    /// <summary>
    /// <c>journal.json</c>: Phase A's write-ahead journal, one file for the one worker. Phase B keeps one
    /// per slot (<see cref="JournalPath(SlotId)"/>); the bridge merges this file into
    /// <c>journal\user.json</c> at its first start (SPEC/02 §7.1), and nothing else reads it.
    /// </summary>
    public string LegacyJournalPath => Path.Combine(Root, "journal.json");

    /// <summary><c>journal\</c>: the write-ahead journals, one per instance slot (DESIGN.md §5, §7.5).</summary>
    public string JournalDir => Path.Combine(Root, "journal");

    /// <summary><c>inflight\</c>: the bridge's in-flight markers, one per slot with a job running (SPEC/02 §4.1).</summary>
    public string InflightDir => Path.Combine(Root, "inflight");

    /// <summary>The exact open-file scope published for the private SolidWorks generation.</summary>
    public string StudyPeerScopePath => Path.Combine(Root, Ipc.StudyPeerScope.FileName);

    /// <summary>The file name of <see cref="QuitByUserPath"/>.</summary>
    public const string QuitByUserFileName = "quit-by-user.json";

    /// <summary>The file name of <see cref="StartFailedPath"/>.</summary>
    public const string StartFailedFileName = "start-failed.json";

    /// <summary><c>quit-by-user.json</c>: written when the user quits from the tray; shims then never start the bridge (SPEC/02 §11.3).</summary>
    public string QuitByUserPath => Path.Combine(Root, QuitByUserFileName);

    /// <summary><c>start-failed.json</c>: why the last bridge start failed (SPEC/02 §11.6).</summary>
    public string StartFailedPath => Path.Combine(Root, StartFailedFileName);

    /// <summary><c>results\</c>: full results of truncated calls, pruned after 7 days.</summary>
    public string ResultsDir => Path.Combine(Root, "results");

    /// <summary><c>logs\</c>: timing logs.</summary>
    public string LogsDir => Path.Combine(Root, "logs");

    /// <summary>Metadata-only shell warnings from the installed shim.</summary>
    public string DirectComFlagsDir => Path.Combine(LogsDir, DirectComFlagsFolderName);

    /// <summary>The folder name used by the shell warning writer and timing report.</summary>
    public const string DirectComFlagsFolderName = "direct-com";

    /// <summary>
    /// <c>hook-sessions\</c>: one empty marker per agent session that has had the shell hook's generic
    /// direct-COM reminder, so it is shown once per session; the shim keeps the newest 256.
    /// </summary>
    public string HookSessionsDir => Path.Combine(Root, "hook-sessions");

    /// <summary><c>skills\</c>: installed knowledge packages.</summary>
    public string SkillsDir => Path.Combine(Root, "skills");

    /// <summary><c>skills\current.json</c>: which installed package is current, which is previous, which versions are skipped (SPEC/03 §13.1).</summary>
    public string CurrentJsonPath => Path.Combine(SkillsDir, "current.json");

    /// <summary><c>skills.pending\</c>: one verified package waiting for the user's review, and its release record (SPEC/03 §13.1).</summary>
    public string SkillsPendingDir => Path.Combine(Root, "skills.pending");

    /// <summary><c>skills.staging\</c>: downloads and extractions in progress; emptied at every start of a knowledge operation (SPEC/03 §13.1).</summary>
    public string SkillsStagingDir => Path.Combine(Root, "skills.staging");

    /// <summary><c>knowledge.lock</c>: the knowledge lock, a file held open with no sharing by whoever writes the knowledge folders (SPEC/03 §13.1).</summary>
    public string KnowledgeLockPath => Path.Combine(Root, "knowledge.lock");

    /// <summary><c>cache\knowledge-update.json</c>: the update check's ETag, last check and outcome, retry time and last refusal (SPEC/03 §13.1).</summary>
    public string KnowledgeUpdatePath => Path.Combine(CacheDir, "knowledge-update.json");

    /// <summary><c>index\</c>: search indexes built from packages.</summary>
    public string IndexDir => Path.Combine(Root, "index");

    /// <summary><c>plugin\</c>: the generated Claude Code marketplaces.</summary>
    public string PluginDir => Path.Combine(Root, "plugin");

    /// <summary><c>plugin\windows\</c>: the marketplace for Windows-native clients.</summary>
    public string PluginWindowsDir => Path.Combine(PluginDir, "windows");

    /// <summary><c>plugin\wsl\</c>: the marketplace for WSL clients.</summary>
    public string PluginWslDir => Path.Combine(PluginDir, "wsl");

    /// <summary><c>cache\</c>: working copies, such as the SW-Macro-Database clone the dev install keeps.</summary>
    public string CacheDir => Path.Combine(Root, "cache");

    /// <summary><c>backups\</c>: change backups (Phase E).</summary>
    public string BackupsDir => Path.Combine(Root, "backups");

    /// <summary>The publication authority and backups of the isolated study slot.</summary>
    public string StudyBackupsDir => Path.Combine(BackupsDir, "study");

    /// <summary><c>changes\</c>: change records (Phase E).</summary>
    public string ChangesDir => Path.Combine(Root, "changes");

    /// <summary>The separate change history for the isolated study slot.</summary>
    public string StudyChangesDir => Path.Combine(ChangesDir, "study");

    /// <summary>The persisted service client requests and outcomes.</summary>
    public string ClientJobsDir => Path.Combine(Root, "client-jobs");

    /// <summary><c>contrib\</c>: contribution captures (later phase).</summary>
    public string ContribDir => Path.Combine(Root, "contrib");

    /// <summary><c>tools.json</c>: the bridge's last initialize result and tool list.</summary>
    public string ToolsJsonPath => Path.Combine(Root, "tools.json");

    /// <summary><c>status.json</c>: live status for status bars (Phase B).</summary>
    public string StatusJsonPath => Path.Combine(Root, "status.json");

    /// <summary><c>settings.json</c>: pinned instance and deadline settings.</summary>
    public string SettingsJsonPath => Path.Combine(Root, "settings.json");

    /// <summary>
    /// <c>safety-mode.json</c>: the bridge's own record of the last safety mode the tray saved to settings.json, so a mode written
    /// to settings.json by anything else is recognised at the next start (SPEC/11 §5.1).
    /// </summary>
    public string SafetyModeRecordPath => Path.Combine(Root, "safety-mode.json");

    /// <summary>
    /// <c>script-call-timing.off</c>, a development switch: while this file exists, scripts run as compiled, without the timing of
    /// their SolidWorks and Kit calls (DESIGN.md §13.1). Read at each compile.
    /// </summary>
    public string ScriptCallTimingOffPath => Path.Combine(Root, "script-call-timing.off");

    /// <summary><c>monitor.json</c>: monitor flag thresholds.</summary>
    public string MonitorJsonPath => Path.Combine(Root, "monitor.json");

    /// <summary><c>observed-reads.json</c>: the recent observed reads (SPEC/11 §6.1 item 6).</summary>
    public string ObservedReadsPath => Path.Combine(Root, "observed-reads.json");

    /// <summary>The data root of the current user: <c>%LOCALAPPDATA%\SwAgentData</c>, or <c>SwAgentData-&lt;instance&gt;</c>.</summary>
    /// <param name="instance">A test instance name, or null for the default instance.</param>
    /// <returns>The data root.</returns>
    public static DataRoot ForCurrentUser(string? instance = null)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new DataRoot(Path.Combine(localAppData, FolderName + InstanceName.Suffix(instance)), instance);
    }

    /// <summary><c>journal\&lt;slot&gt;.json</c>: one slot's write-ahead journal, written only by that slot's attached worker (SPEC/02 §7.1).</summary>
    /// <param name="slot">The slot.</param>
    /// <returns>The file path.</returns>
    public string JournalPath(SlotId slot) => Path.Combine(JournalDir, CheckSlot(slot) + ".json");

    /// <summary><c>inflight\&lt;slot&gt;.json</c>: the job the bridge sent to that slot's attached worker and has no result for yet (SPEC/02 §4.1).</summary>
    /// <param name="slot">The slot.</param>
    /// <returns>The file path.</returns>
    public string InflightPath(SlotId slot) => Path.Combine(InflightDir, CheckSlot(slot) + ".json");

    /// <summary><c>results\&lt;jobId&gt;.json</c>: the full result of a truncated job.</summary>
    /// <param name="jobId">The job.</param>
    /// <returns>The file path.</returns>
    public string ResultPath(JobId jobId) => Path.Combine(ResultsDir, jobId.Value + ".json");

    /// <summary><c>logs\timing-&lt;yyyy-MM-dd&gt;.jsonl</c>.</summary>
    /// <param name="date">The local date of the log.</param>
    /// <returns>The file path.</returns>
    public string TimingLogPath(DateOnly date) =>
        Path.Combine(LogsDir, "timing-" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    /// <summary><c>skills\&lt;version&gt;\</c>: one installed package.</summary>
    /// <param name="version">The package version, for example <c>0.0.0+1a2b3c4</c>.</param>
    /// <returns>The folder path.</returns>
    public string SkillsVersionDir(string version) => Path.Combine(SkillsDir, CheckVersion(version));

    /// <summary><c>skills.pending\&lt;version&gt;\</c>: a package waiting for review.</summary>
    /// <param name="version">The package version.</param>
    /// <returns>The folder path.</returns>
    public string PendingVersionDir(string version) => Path.Combine(SkillsPendingDir, CheckVersion(version));

    /// <summary><c>skills.pending\&lt;version&gt;.release.json</c>: the release record of a package waiting for review.</summary>
    /// <param name="version">The package version.</param>
    /// <returns>The file path.</returns>
    public string PendingReleasePath(string version) => Path.Combine(SkillsPendingDir, CheckVersion(version) + ".release.json");

    /// <summary>
    /// <c>index\&lt;version&gt;-&lt;sha8&gt;.db</c>: the search index of one package, named by its version and
    /// the first 8 hex digits of its <c>package.json</c> SHA-256 (SPEC/03 §13.1), so a same-version
    /// package with other content gets its own file.
    /// </summary>
    /// <param name="version">The package version.</param>
    /// <param name="packageSha256">The SHA-256 of the package's <c>package.json</c>, in hex (at least its first 8 digits).</param>
    /// <returns>The file path.</returns>
    public string IndexPath(string version, string packageSha256)
    {
        ArgumentNullException.ThrowIfNull(packageSha256);
        if (packageSha256.Length < 8 || !packageSha256[..8].All(char.IsAsciiHexDigit))
            throw new ArgumentException($"'{packageSha256}' does not start with 8 hex digits.", nameof(packageSha256));
        return Path.Combine(IndexDir, $"{CheckVersion(version)}-{packageSha256[..8].ToLowerInvariant()}.db");
    }

    private static string CheckSlot(SlotId slot) =>
        slot.Value ?? throw new ArgumentException("The default SlotId is not a slot.", nameof(slot));

    private static string CheckVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (version.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || version is "." or "..")
            throw new ArgumentException($"'{version}' is not usable as a folder name.", nameof(version));
        return version;
    }
}
