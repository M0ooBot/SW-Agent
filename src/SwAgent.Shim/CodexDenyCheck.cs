using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>Codex PreToolUse guard for explicit SolidWorks filenames and advisory for direct COM commands.</summary>
internal static partial class CodexDenyCheck
{
    /// <summary>The guard's answer for a shell command that names a SolidWorks file and does more than read its metadata.</summary>
    public const string ShellDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This command names a SolidWorks file (.sldprt, .sldasm, .slddrw). Those are opaque binaries, so SW-Agent denies shell commands that may open or change them. Metadata-only commands on their own are allowed: ls, dir, stat, test, find without -exec or -delete, Test-Path, Get-Item, Get-ChildItem. For a file's references use sw_references (or Kit.Read.References, whose rows say whether each file Exists); for its contents use the sw_* tools."}}""";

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
                        output.WriteLine(DenyCheck.DenyJson);
                }
                else if (ProtectedCommand().IsMatch(call.Command) && !IsMetadataOnly(call.Command, context))
                {
                    output.WriteLine(ShellDenyJson);
                }
                else
                {
                    ShellComWarning.Warn(call, output, context, record);
                }
                return DenyCheck.ExitDecided;
            }
        }
        catch (JsonException)
        {
            // A malformed input is handled in the same way as a missing command.
        }

        log.WriteLine("SW-Agent could not parse the Codex hook input.");
        // JSON denial survives hook shells that normalize a native program's nonzero exit code.
        output.WriteLine(DenyCheck.DenyJson);
        return DenyCheck.ExitDecided;
    }

    // Every segment, read as each shell Codex may run, only reads file metadata (an existence check, a
    // listing) with no redirection to a file. Anything the reader cannot follow is not metadata-only.
    internal static bool IsMetadataOnly(string command, ShellHookContext context)
    {
        foreach (var dialect in ShellComWarning.Dialects(context.Client, "Bash"))
        {
            if (ShellCommand.Parse(command, dialect) is not { Count: > 0 } segments || !segments.All(ShellPrograms.IsMetadataReader))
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
}
