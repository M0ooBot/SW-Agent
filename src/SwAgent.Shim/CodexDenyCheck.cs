using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>Codex PreToolUse guard for explicit SolidWorks filenames and advisory for direct COM commands.</summary>
internal static partial class CodexDenyCheck
{
    public static int Run(Stream input, TextWriter output, TextWriter log, Action<string>? record = null)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            if (ShellComWarning.TryReadCommand(document.RootElement, out var tool, out var command) &&
                tool is "Bash" or "apply_patch")
            {
                var pattern = tool == "apply_patch" ? ProtectedPatchPath() : ProtectedCommand();
                if (pattern.IsMatch(command!))
                    output.WriteLine(DenyCheck.DenyJson);
                else if (tool == "Bash")
                    ShellComWarning.Warn(tool!, command!, output, record);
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
