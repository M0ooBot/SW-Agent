using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>Codex PreToolUse guard for explicit SolidWorks filenames and direct COM commands.</summary>
internal static partial class CodexDenyCheck
{
    public static int Run(Stream input, TextWriter output, TextWriter log)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("tool_name", out var toolName)
                && toolName.ValueKind == JsonValueKind.String
                && toolName.GetString() is "Bash" or "apply_patch"
                && root.TryGetProperty("tool_input", out var toolInput)
                && toolInput.ValueKind == JsonValueKind.Object
                && toolInput.TryGetProperty("command", out var command)
                && command.ValueKind == JsonValueKind.String)
            {
                var pattern = toolName.GetString() == "apply_patch" ? ProtectedPatchPath() : ProtectedCommand();
                if (pattern.IsMatch(command.GetString()!))
                    output.WriteLine(DenyCheck.DenyJson);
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

    // Match explicit paths in shell commands and the SolidWorks COM ProgID.
    // Shell indirection (variables, globs, scripts, and aliases) is outside the guard's coverage.
    [GeneratedRegex(@"\.(?:sldprt|sldasm|slddrw)(?:[^\p{L}\p{N}_-]|$)|\bSldWorks\.Application\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ProtectedCommand();

    // Patch contents can describe SolidWorks files. Inspect only file operation headers.
    [GeneratedRegex(@"^\*\*\* (?:(?:Add|Delete|Update) File|Move to): [^\r\n]*\.(?:sldprt|sldasm|slddrw)[. ]*\r?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Multiline)]
    private static partial Regex ProtectedPatchPath();
}
