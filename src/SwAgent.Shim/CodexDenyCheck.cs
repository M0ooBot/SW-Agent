using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>
/// Codex PreToolUse guard for explicit SolidWorks filenames and for patches to SW-Agent's settings.json, and the advisory for
/// direct COM commands and commands that may change settings.json.
/// </summary>
internal static partial class CodexDenyCheck
{
    /// <summary>The guard's answer for a shell command that names a SolidWorks file and does more than read its metadata.</summary>
    public const string ShellDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This command names a SolidWorks file (.sldprt, .sldasm, .slddrw). Those are opaque binaries, so SW-Agent denies shell commands that may open or change them. Metadata-only commands on their own are allowed: in WSL ls, stat, test and find without -exec or -delete; on Windows Test-Path, Get-Item, Get-ChildItem and dir. For a file's references use sw_references (or Kit.Read.References, whose rows say whether each file Exists); for its contents use the sw_* tools."}}""";

    /// <summary>The guard's answer for a patch that adds, deletes, updates or moves a SolidWorks file.</summary>
    public const string PatchDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This patch adds, deletes, updates or moves a SolidWorks file (.sldprt, .sldasm, .slddrw). Those are opaque binaries, so SW-Agent denies patching them. Change a model through the sw_* tools (see sw_status.writeCapabilities); read it with sw_feature_tree, sw_references or sw_query with Kit.Read."}}""";

    /// <summary>The guard's answer for a patch that adds, deletes, updates or moves SW-Agent's settings.json (SPEC/11 §5.1 item 4).</summary>
    public const string SettingsPatchDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This patch changes SW-Agent's settings.json, which holds the user's safety mode. Only the user sets the safety mode, from the SW-Agent tray, so SW-Agent denies patching this file. Read the mode in sw_status.safetyMode; if the task needs a different mode, ask the user."}}""";

    /// <summary>The guard's answer when it cannot read the hook input.</summary>
    public const string UnreadableDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SW-Agent's SolidWorks-file guard could not read this hook input, so it denied the call. Retry the call; if this keeps happening, the SW-Agent install needs checking."}}""";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "The guard always answers with JSON: a crash would let a protected command through, and the advisory must never fail a command.")]
    public static int Run(Stream input, TextWriter output, TextWriter log, ShellHookContext context, Action<string>? record = null)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            if (ShellComWarning.TryReadCall(document.RootElement, out var call) && call.Tool is "Bash" or "apply_patch")
            {
                if (call.Tool == "apply_patch")
                {
                    if (ProtectedPatchPath().IsMatch(call.Command))
                        output.WriteLine(PatchDenyJson);
                    else if (PatchesSettings(call, context))
                        output.WriteLine(SettingsPatchDenyJson);
                }
                else if (ProtectedCommand().IsMatch(call.Command) && !IsMetadataOnly(call.Command, context))
                {
                    output.WriteLine(ShellDenyJson);
                }
                else
                {
                    try
                    {
                        ShellComWarning.Warn(call, output, context, record);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // The advisory is best effort; the command goes ahead without it.
                    }
                }
                return DenyCheck.ExitDecided;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A malformed input, or a check that fails, is handled in the same way as a missing command.
        }

        log.WriteLine("SW-Agent could not parse the Codex hook input.");
        // JSON denial survives hook shells that normalize a native program's nonzero exit code.
        output.WriteLine(UnreadableDenyJson);
        return DenyCheck.ExitDecided;
    }

    // Every segment only reads file metadata (an existence check, a listing) with no redirection to a file.
    // The shell that runs the command decides what its program names mean: POSIX in WSL, PowerShell on
    // Windows. Without a WSL root the command is also read as bash, so a separator or quote only one of the
    // two shells sees cannot hide a second statement. Anything the reader cannot follow is not metadata-only.
    internal static bool IsMetadataOnly(string command, ShellHookContext context)
    {
        var shell = new HookPaths(context.WslRoot).HasWslRoot ? ShellDialect.Posix : ShellDialect.PowerShell;
        foreach (var dialect in ShellComWarning.Dialects(context, "Bash"))
        {
            if (ShellCommand.Parse(command, dialect) is not { Count: > 0 } segments ||
                !segments.All(segment => ShellPrograms.IsMetadataReader(segment, shell)))
                return false;
        }
        return true;
    }

    // Match explicit protected file paths in shell commands.
    // Shell indirection (variables, globs, scripts, and aliases) is outside the guard's coverage.
    [GeneratedRegex(@"\.(?:sldprt|sldasm|slddrw)(?:[^\p{L}\p{N}_-]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ProtectedCommand();

    // Patch contents can describe SolidWorks files. Inspect only file operation headers.
    [GeneratedRegex(@"^\*\*\* (?:(?:Add|Delete|Update) File|Move to): [^\r\n]*\.(?:sldprt|sldasm|slddrw)[. ]*\r?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Multiline)]
    private static partial Regex ProtectedPatchPath();

    // Whether a file operation header of the patch names a data root's settings.json, as Codex resolves it: relative to the
    // hook's working folder, through the WSL root for a WSL path. A path the guard cannot resolve is judged as written.
    internal static bool PatchesSettings(HookShellCall call, ShellHookContext context)
    {
        var paths = new HookPaths(context.WslRoot);
        var cwd = call.Cwd is { } folder ? paths.ToWindows(folder, null) : null;
        foreach (Match header in PatchPath().Matches(call.Command))
        {
            var path = header.Groups["path"].Value.TrimEnd();
            foreach (var candidate in new[] { paths.ToWindows(path, cwd), cwd is not null && !Path.IsPathRooted(path) ? Path.Combine(cwd, path) : null, path })
            {
                try
                {
                    if (candidate is not null && DenyCheck.IsSettingsFile(candidate))
                        return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // An unreadable spelling decides nothing; the others are still judged.
                }
            }
        }
        return false;
    }

    // The path of each file operation header.
    [GeneratedRegex(@"^\*\*\* (?:(?:Add|Delete|Update) File|Move to): (?<path>[^\r\n]+?)[. ]*\r?$",
        RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PatchPath();
}
