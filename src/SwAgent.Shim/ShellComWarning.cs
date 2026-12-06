using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Core;

namespace SwAgent.Shim;

/// <summary>The parts of a shell tool's PreToolUse input the shell hooks read.</summary>
/// <param name="Tool">The tool name (<c>Bash</c>, <c>PowerShell</c>).</param>
/// <param name="Command">The command line.</param>
/// <param name="SessionId">The agent session, when the client sends one.</param>
/// <param name="Cwd">The session's working folder, when the client sends one.</param>
internal sealed record HookShellCall(string Tool, string Command, string? SessionId = null, string? Cwd = null);

/// <summary>Where the shell hooks keep state and how they reach the caller's files.</summary>
/// <param name="Client">The client: <c>claude-code</c> or <c>codex</c>.</param>
/// <param name="SessionsDirectory">The installed data root's <see cref="DataRoot.HookSessionsDir"/>, or null (an uninstalled build).</param>
/// <param name="WslRoot">The calling WSL distro's Windows path of <c>/</c>, or null.</param>
/// <param name="SafetyMode">The safety mode the bridge holds, as the installed data root's status.json records it (<c>auto</c>, …), or null.</param>
internal sealed record ShellHookContext(string Client, string? SessionsDirectory = null, string? WslRoot = null, string? SafetyMode = null);

/// <summary>What the shell hook found in a command and the scripts it runs.</summary>
/// <param name="ComAutomation">Whether the command (or a script it runs) binds to SolidWorks COM.</param>
/// <param name="WriteCalls">SolidWorks write calls found, each with where it was found.</param>
/// <param name="SettingsWrite">Whether the command may change a data root's settings.json, which holds the user's safety mode.</param>
internal sealed record ShellFindings(bool ComAutomation, IReadOnlyList<(string Member, string Source)> WriteCalls, bool SettingsWrite = false);

/// <summary>
/// The shell tools' PreToolUse advisory on direct SolidWorks COM (DESIGN.md §2). It never makes a
/// permission decision; it adds context for the agent in two tiers:
/// <list type="bullet">
/// <item>Raw-COM write calls (<c>EditSketch</c>, <c>AddDimension2</c>, feature edits, rebuilds, saves),
/// in the command or in a local script it runs: a specific warning every time. Editing a document an
/// open assembly references through raw COM can lock the assembly in rollback state and crash
/// SolidWorks (SW-Agent issue #12).</item>
/// <item>Any other direct COM: a generic reminder, at most once per agent session, and never in a
/// project whose folder (or a folder above it) holds <see cref="OptOutFileName"/>.</item>
/// </list>
/// Commands that only search or print text (<c>grep</c>, <c>sed -n</c>, <c>cat</c>, <c>git show</c>,
/// <c>Select-String</c>, …) are never automation, whatever COM names they mention.
/// A command that may change a data root's <c>settings.json</c>, which holds the user's safety mode (SPEC/11 §5.1 item 4),
/// gets a third advisory every time: only the user sets the mode, from the tray.
/// </summary>
/// <remarks>
/// The write warning is a warning, not a denial: a hook cannot know whether the document is one an
/// open assembly references, or which SolidWorks the script reaches, and the repository's hooks leave
/// legitimate native development (pywin32 in SW-Macro-Database, a disposable test session) to the
/// normal permission flow. The warning tells the agent to ask the user instead.
/// </remarks>
internal static partial class ShellComWarning
{
    /// <summary>The file that marks a project as authorized for native COM (it silences the generic reminder only).</summary>
    public const string OptOutFileName = ".sw-agent-native-com";

    /// <summary>The most session markers kept; older ones are pruned.</summary>
    internal const int MaxSessionMarkers = 256;

    /// <summary>The most script files read for one command.</summary>
    internal const int MaxScripts = 4;

    internal const string SettingsText =
        "SW-Agent: this command may change SW-Agent's settings.json, which holds the user's safety mode. Only the user sets the " +
        "safety mode, from the SW-Agent tray: an edit while SW-Agent runs has no effect, and the tray announces the mode SW-Agent " +
        "starts in. Read the mode in sw_status.safetyMode; if the task needs a different mode, ask the user.";

    internal const string AutoText =
        "The user's SW-Agent safety mode is Auto: sw_run_snippet with effects \"unrestricted\" does the same job with full SolidWorks " +
        "access inside SW-Agent, with its queue, crash detection, copies of unsaved documents and a change record. Use it instead of raw COM.";

    internal const string ReminderText =
        "This command looks like direct SolidWorks COM automation. Use the SW-Agent tools for the user's SolidWorks session " +
        "(sw_status, sw_query with Kit.Read, sw_run_snippet): raw COM bypasses SW-Agent's queue, approvals, backups and checks. " +
        "SW-Agent shows this reminder once per session. If the user has authorized native COM for this project, an empty " +
        OptOutFileName + " file in the project folder turns the reminder off; raw-COM edits are still flagged.";

    // Members that change a document. The rollback-lock incidents of issue #12 used EditSketch,
    // AddDimension2, ChangeSketchPlane, InsertRefPlane, EditRebuild3 and Save3. The SW-Macro-Database
    // gotcha for them is not in the installed knowledge package yet (its draft PRs #11 and #13 both
    // used the number G118), so the warning cites no gotcha number.
    // Matched ignoring case: pywin32's late binding, VBScript and PowerShell all accept model.editsketch().
    private static readonly HashSet<string> WriteMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "EditSketch", "EditSketchOrSingleSketchFeature", "ChangeSketchPlane", "InsertRefPlane", "EditRebuild3",
        "ForceRebuild3", "Save3", "SaveAs3", "SaveAs4", "EditSuppress2", "EditUnsuppress2", "SetSuppression2",
        "EditRollback", "ReplaceReferencedDocument", "ReplaceComponents2", "SetSystemValue3",
        "SetEquationAndConfigurationOption", "DeleteSelection2", "EditDelete",

        // Common IFeatureManager and ISketchManager builders, so their lower-case late-bound spellings match too.
        "FeatureExtrusion2", "FeatureExtrusion3", "FeatureCut3", "FeatureCut4", "FeatureRevolve2", "FeatureFillet3",
        "FeatureChamfer", "InsertSketch",
    };

    // Feature* members that only read.
    private static readonly HashSet<string> FeatureReads = new(StringComparer.Ordinal)
    {
        "FeatureByName", "FeatureById", "FeatureByPositionReverse", "FeatureManager", "FeatureStatistics",
    };

    // Insert* members of .NET collections and XML, not SolidWorks.
    private static readonly HashSet<string> InsertNonSolidWorks = new(StringComparer.Ordinal)
    {
        "InsertRange", "InsertBefore", "InsertAfter", "InsertAt", "InsertItem",
    };

    private static readonly string[] SketchCreators =
    [
        "Line", "Circle", "Arc", "CenterLine", "CornerRectangle", "CenterRectangle", "3PointArc", "TangentArc", "Spline",
        "Polygon", "Ellipse", "Point",
    ];

    internal static bool IsShell(string? tool) => tool is "Bash" or "PowerShell";

    /// <summary>
    /// The dialects a client's shell tool may use. Codex names its shell Bash on Windows too, where it
    /// runs PowerShell; a Codex hook with a WSL root comes from WSL, where it runs a POSIX shell.
    /// </summary>
    internal static IReadOnlyList<ShellDialect> Dialects(ShellHookContext context, string tool) =>
        tool == "PowerShell" ? [ShellDialect.PowerShell] :
        context.Client == "codex" && !new HookPaths(context.WslRoot).HasWslRoot ? [ShellDialect.Posix, ShellDialect.PowerShell] :
        [ShellDialect.Posix];

    internal static bool TryReadCall(JsonElement root, [NotNullWhen(true)] out HookShellCall? call)
    {
        call = null;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("tool_name", out var name) || name.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("tool_input", out var input) || input.ValueKind != JsonValueKind.Object ||
            !input.TryGetProperty("command", out var text) || text.ValueKind != JsonValueKind.String)
            return false;
        call = new HookShellCall(name.GetString()!, text.GetString()!, OptionalString(root, "session_id"), OptionalString(root, "cwd"));
        return true;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "An advisory hook must never fail the shell command: a crash would surface as a hook error on every call.")]
    internal static int Run(Stream input, TextWriter output, ShellHookContext context, Action<string>? record = null)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            if (TryReadCall(document.RootElement, out var call) && IsShell(call.Tool))
                Warn(call, output, context, record);
        }
        catch (Exception)
        {
            // Malformed input, or any other failure, has no effect on the shell command.
        }
        return 0;
    }

    /// <summary>Writes the advisory for a shell call, if any, and records its metadata.</summary>
    internal static void Warn(HookShellCall call, TextWriter output, ShellHookContext context, Action<string>? record)
    {
        var findings = Inspect(call, context);
        string? com = null;
        if (findings.WriteCalls.Count > 0)
            com = WriteWarning(findings.WriteCalls);
        else if (findings.ComAutomation && !OptedOut(call, context) && FirstInSession(context, call.SessionId))
            com = ReminderText;
        // SPEC/11 §10 item 3: the raw-COM warning stays in every mode; in Auto it names the SW-Agent route that replaces raw COM.
        if (com is not null && context.SafetyMode == "auto")
            com += " " + AutoText;
        // The settings advisory (SPEC/11 §5.1 item 4) is shown every time, beside any COM text; only COM text is a direct-COM flag.
        var text = string.Join(" ", new[] { com, findings.SettingsWrite ? SettingsText : null }.OfType<string>());
        if (text.Length == 0)
            return;

        var advisory = new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PreToolUse", ["additionalContext"] = text },
        };
        output.WriteLine(advisory.ToJsonString());
        if (com is not null)
            record?.Invoke(call.Tool);
    }

    /// <summary>Reads the command, and the local scripts it runs, for direct COM and SolidWorks write calls.</summary>
    internal static ShellFindings Inspect(HookShellCall call, ShellHookContext context)
    {
        var paths = new HookPaths(context.WslRoot);
        var cwd = call.Cwd is { } folder ? paths.ToWindows(folder, null) : null;
        var code = new StringBuilder();
        List<string> scripts = [];
        var settings = false;
        foreach (var dialect in Dialects(context, call.Tool))
            settings |= Collect(call.Command, dialect, cwd, paths, code, scripts);

        var codeText = code.ToString();
        var com = ComBinding().IsMatch(codeText) || (ScriptHost().IsMatch(codeText) && SolidWorksScript().IsMatch(codeText));
        List<(string Member, string Source)> writes = [];
        AddWriteCalls(codeText, "the command", writes);
        foreach (var script in scripts)
        {
            if (paths.ReadText(script) is not { } content)
                continue;
            com |= ComBinding().IsMatch(content);
            AddWriteCalls(content, Path.GetFileName(script), writes);
        }
        return new ShellFindings(com || writes.Count > 0, writes, settings);
    }

    // Appends the text of each pipeline that does more than read text, and the scripts it runs. Returns whether the command
    // may change a data root's settings.json.
    private static bool Collect(string command, ShellDialect dialect, string? cwd, HookPaths paths, StringBuilder code, List<string> scripts)
    {
        var segments = ShellCommand.Parse(command, dialect);
        if (segments is null)
        {
            code.AppendLine(command);
            return SettingsPath().IsMatch(command);
        }
        var settings = segments.Any(WritesSettings);
        var automation = segments.Where(segment => !ShellPrograms.IsTextReader(segment)).Select(segment => segment.Pipeline).ToHashSet();
        var folder = cwd;
        foreach (var segment in segments)
        {
            if (automation.Contains(segment.Pipeline))
                code.AppendLine(command[segment.Start..segment.End]);
            var target = ShellPrograms.FolderChange(segment, out var changes);
            if (changes)
            {
                folder = target is null ? null : paths.ToWindows(target, folder);
                continue;
            }
            if (scripts.Count < MaxScripts && ShellPrograms.ScriptFile(segment) is { } script &&
                paths.ToWindows(script, folder) is { } full && !scripts.Contains(full, StringComparer.OrdinalIgnoreCase))
                scripts.Add(full);
        }
        return settings;
    }

    // A segment that may change settings.json: one that redirects output into it, an in-place edit (sed -i, perl -i) naming
    // it, or any program other than a text reader that names it (python -c, Set-Content, Copy-Item, a script).
    private static bool WritesSettings(ShellSegment segment)
    {
        if (segment.OutputTargets.Exists(target => SettingsPath().IsMatch(target)))
            return true;
        if (!segment.Words.Exists(word => SettingsPath().IsMatch(word)))
            return false;
        return !ShellPrograms.IsTextReader(segment) ||
            (segment.Words.Count > 0 && segment.Words[0] is "sed" or "perl" &&
                segment.Words.Exists(word => word.StartsWith("-i", StringComparison.Ordinal) || word.StartsWith("--in-place", StringComparison.Ordinal)));
    }

    private static void AddWriteCalls(string text, string source, List<(string Member, string Source)> writes)
    {
        bool? solidWorks = null;
        foreach (Match match in MemberAccess().Matches(text))
        {
            var member = match.Groups["member"].Value;
            var kind = WriteKind(member);
            if (kind == Kind.None)
                continue;
            if (kind == Kind.Generic && !(solidWorks ??= SolidWorksContext().IsMatch(text)))
                continue;
            if (!writes.Exists(write => write.Member == member))
                writes.Add((member, source));
        }
        if (SystemValueAssignment().IsMatch(text) && (solidWorks ??= SolidWorksContext().IsMatch(text)) && !writes.Exists(write => write.Member == "SystemValue"))
            writes.Add(("SystemValue", source));
    }

    private enum Kind
    {
        None,

        // A SolidWorks member name that is a write on its own.
        Specific,

        // A name other libraries use too; a write only in text that also names SolidWorks.
        Generic,
    }

    private static Kind WriteKind(string member)
    {
        if (WriteMembers.Contains(member))
            return Kind.Specific;
        // FeatureExtrusion3, FeatureCut4: IFeatureManager's feature builders (other libraries have Feature* names too).
        if (member.Length > 7 && member.StartsWith("Feature", StringComparison.Ordinal) && char.IsAsciiLetterUpper(member[7]))
            return FeatureReads.Contains(member) ? Kind.None : Kind.Generic;
        if (member.StartsWith("Add", StringComparison.OrdinalIgnoreCase) && member.Contains("Dimension", StringComparison.OrdinalIgnoreCase) &&
            !member.Contains('_', StringComparison.Ordinal))
            return Kind.Specific;
        var unversioned = TrimVersion(member);
        if (unversioned.Equals("AddMate", StringComparison.OrdinalIgnoreCase) || unversioned.Equals("AddComponent", StringComparison.OrdinalIgnoreCase) ||
            unversioned.Equals("AddConfiguration", StringComparison.OrdinalIgnoreCase))
            return member.Length > unversioned.Length ? Kind.Specific : Kind.Generic;
        if (member.Length > 6 && member.StartsWith("Insert", StringComparison.Ordinal) && char.IsAsciiLetterUpper(member[6]))
            return InsertNonSolidWorks.Contains(member) ? Kind.None : Kind.Generic;
        if (member is "SaveAs" or "Rebuild")
            return Kind.Generic;
        if (member.StartsWith("Create", StringComparison.Ordinal) && Array.Exists(SketchCreators, shape => member.AsSpan(6).StartsWith(shape, StringComparison.Ordinal)))
            return Kind.Generic;
        return Kind.None;
    }

    private static string TrimVersion(string member) => member.TrimEnd("0123456789".ToCharArray());

    private static string WriteWarning(IReadOnlyList<(string Member, string Source)> writes)
    {
        var members = string.Join(", ", writes.Take(6).Select(write => write.Member)) + (writes.Count > 6 ? ", …" : string.Empty);
        var sources = writes.Select(write => write.Source).Distinct(StringComparer.Ordinal).ToList();
        var where = sources.Count == 1 ? sources[0] : string.Join(", ", sources.Take(sources.Count - 1)) + " and " + sources[^1];
        return string.Create(CultureInfo.InvariantCulture,
            $"SW-Agent warning: this command makes SolidWorks write calls through raw COM ({members}; in {where}). ") +
            "Editing a document through raw COM while an open assembly references it can lock that assembly in rollback state " +
            "(\"One of the components of this assembly is in rollback state. The assembly is inaccessible now.\") and crash SolidWorks, " +
            "losing the user's unsaved work; SW-Agent cannot see, check or undo such edits. Do not run raw-COM edits against the " +
            "user's SolidWorks: read sw_status.writeCapabilities and make the change through sw_run_snippet (writeContract " +
            "\"agent-v1\") or a checked Kit write when a route covers this document. If no SW-Agent route covers it, ask the user, " +
            "who can make the change in SolidWorks or authorize closing the assembly first. If this command already ran against " +
            "the user's session, tell the user and ask them to check SolidWorks for that dialog before you go on.";
    }

    private static bool OptedOut(HookShellCall call, ShellHookContext context)
    {
        var paths = new HookPaths(context.WslRoot);
        return call.Cwd is { } cwd && paths.ToWindows(cwd, null) is { } folder && paths.ExistsAbove(folder, OptOutFileName);
    }

    // True the first time a session asks (an empty marker file, created atomically). Without a session id
    // or a state folder every call counts as the first, so the reminder is never lost.
    internal static bool FirstInSession(ShellHookContext context, string? sessionId)
    {
        if (context.SessionsDirectory is not { } directory || string.IsNullOrEmpty(sessionId))
            return true;
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(context.Client + "\n" + sessionId)))[..32];
        var marker = Path.Combine(directory, name);
        try
        {
            Directory.CreateDirectory(directory);
            using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
        }
        catch (IOException) when (File.Exists(marker))
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
        PruneSessions(directory);
        return true;
    }

    private static void PruneSessions(string directory)
    {
        try
        {
            var markers = new DirectoryInfo(directory).GetFiles();
            if (markers.Length <= MaxSessionMarkers)
                return;
            foreach (var old in markers.OrderByDescending(marker => marker.LastWriteTimeUtc).Skip(MaxSessionMarkers))
            {
                try
                {
                    old.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Another hook may have pruned it first.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Pruning is housekeeping; the next new session tries again.
        }
    }

    /// <summary>How old a status file may be and still describe a running bridge: three of its 9-second heartbeats (DESIGN.md §13.2).</summary>
    internal static readonly TimeSpan StatusFreshness = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The safety mode a running bridge holds, from the data root's <c>status.json</c> (<c>safetyMode.mode</c>, DESIGN.md §13.2), for the
    /// advisory's wording only. Not settings.json: the bridge can hold another mode than the file asks for (Auto that this build's
    /// tray has not confirmed applies as Guarded, and the file keeps "auto"), and an agent told to use an unrestricted snippet in
    /// Guarded is refused. A stopped bridge's last file (<c>solidWorks.state</c> "stopped") or a stale one (a crash, or a bridge that
    /// has not started since an update) says nothing about the mode the next bridge will hold, so it gives null too, as does a
    /// missing data root, file or mode.
    /// </summary>
    /// <param name="dataRoot">The installed shim's data root, or null.</param>
    /// <param name="now">The time to judge the file's <c>asOf</c> against; the current time when null.</param>
    internal static string? ReadSafetyMode(DataRoot? dataRoot, DateTimeOffset? now = null)
    {
        if (dataRoot is null)
            return null;
        try
        {
            // The bridge replaces the file atomically and retries while a reader holds it, so a shared read never blocks it.
            using var stream = new FileStream(dataRoot.StatusJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                OptionalString(root, "asOf") is not { } stamp ||
                !DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var asOf) ||
                (now ?? DateTimeOffset.UtcNow) - asOf > StatusFreshness ||
                root.TryGetProperty("solidWorks", out var solidWorks) && solidWorks.ValueKind == JsonValueKind.Object &&
                OptionalString(solidWorks, "state") == "stopped")
                return null;
            return root.TryGetProperty("safetyMode", out var mode) && mode.ValueKind == JsonValueKind.Object ? OptionalString(mode, "mode") : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The data root of an installed shim (its folder is the data root's <c>bin</c>), or null for any other build.</summary>
    internal static DataRoot? InstalledDataRoot(string applicationDirectory)
    {
        var directory = new DirectoryInfo(applicationDirectory);
        return string.Equals(directory.Name, "bin", StringComparison.OrdinalIgnoreCase) && directory.Parent is { } parent
            ? new DataRoot(parent.FullName)
            : null;
    }

    // One metadata record per advisory the agent was shown, for the monitor and the timing report.
    // An uninstalled build may warn but has no local monitor destination.
    internal static void Record(string client, string tool, DataRoot? dataRoot)
    {
        if (dataRoot is null)
            return;
        var flags = dataRoot.DirectComFlagsDir;
        try
        {
            Directory.CreateDirectory(flags);
            var now = DateTimeOffset.UtcNow;
            var entry = new JsonObject
            {
                ["flag"] = "direct_com",
                ["time"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["client"] = client,
                ["tool"] = tool,
            };
            AtomicFile.Write(Path.Combine(flags, $"{now.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.json"),
                Encoding.UTF8.GetBytes(entry.ToJsonString()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A monitor write failure must not affect the advisory or the caller's shell workflow.
        }
    }

    private static string? OptionalString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // A data root's settings.json (SwAgentData or SwAgentData-<instance>), as a command names it.
    [GeneratedRegex(@"SwAgentData(?:-[a-z0-9-]+)?[\\/]+settings\.json", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SettingsPath();

    [GeneratedRegex(@"\b(?:SldWorks\.Application|win32com|GetActiveObject)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ComBinding();

    [GeneratedRegex(@"\b[cw]script(?:\.exe)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ScriptHost();

    [GeneratedRegex(@"\b(?:solidworks|sldworks|sw[-_]?macro)[^\r\n\""'<>|;&]*\.(?:vbs|js)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SolidWorksScript();

    // A member access: model.EditSketch, swModel.FeatureManager.FeatureExtrusion3, $doc.Save3, m.editsketch.
    [GeneratedRegex(@"\.\s*(?<member>[A-Za-z][A-Za-z0-9_]*)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MemberAccess();

    // dimension.SystemValue = 0.01 (not ==).
    [GeneratedRegex(@"\.SystemValue\s*=[^=]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SystemValueAssignment();

    // Names that tie a generic member (SaveAs, Insert…, CreateLine) to SolidWorks.
    [GeneratedRegex(@"\b(?:sldworks|solidworks|swconst|i?modeldoc2|i?featuremanager|i?sketchmanager|swapp|swmodel|swdoc|swpart|swassy|win32com|getactiveobject)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SolidWorksContext();
}
