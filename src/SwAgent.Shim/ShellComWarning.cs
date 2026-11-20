using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Core;

namespace SwAgent.Shim;

/// <summary>Advises on plausible direct SolidWorks automation without making a permission decision.</summary>
internal static partial class ShellComWarning
{
    private const string Advisory =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","additionalContext":"This command looks like direct SolidWorks COM automation. Use the SW-Agent tools for the user's SolidWorks session."}}""";

    internal static bool IsShell(string? tool) => tool is "Bash" or "PowerShell";

    internal static bool TryReadCommand(JsonElement root, out string? tool, out string? command)
    {
        tool = null;
        command = null;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("tool_name", out var name) || name.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("tool_input", out var input) || input.ValueKind != JsonValueKind.Object ||
            !input.TryGetProperty("command", out var text) || text.ValueKind != JsonValueKind.String)
            return false;
        tool = name.GetString();
        command = text.GetString();
        return command is not null;
    }

    internal static int Run(Stream input, TextWriter output, Action<string>? record = null)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            if (TryReadCommand(document.RootElement, out var tool, out var command) && IsShell(tool))
                Warn(tool!, command!, output, record);
        }
        catch (JsonException)
        {
            // Malformed advisory input has no effect on the shell command.
        }
        return 0;
    }

    internal static void Warn(string tool, string command, TextWriter output, Action<string>? record)
    {
        if (!ComBinding().IsMatch(command) && !(ScriptHost().IsMatch(command) && SolidWorksScript().IsMatch(command)))
            return;
        output.WriteLine(Advisory);
        record?.Invoke(tool);
    }

    // The hook uses the data root of the installed shim, including an isolated plugin's shim.
    // An uninstalled build may warn but has no local monitor destination.
    internal static void Record(string client, string tool, string applicationDirectory)
    {
        var directory = new DirectoryInfo(applicationDirectory);
        if (!string.Equals(directory.Name, "bin", StringComparison.OrdinalIgnoreCase) || directory.Parent is not { } parent)
            return;
        var flags = new DataRoot(parent.FullName).DirectComFlagsDir;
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

    [GeneratedRegex(@"\b(?:SldWorks\.Application|win32com|GetActiveObject)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ComBinding();

    [GeneratedRegex(@"\bcscript(?:\.exe)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ScriptHost();

    [GeneratedRegex(@"\b(?:solidworks|sldworks|sw[-_]?macro)[^\r\n\""'<>|;&]*\.(?:vbs|js)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SolidWorksScript();
}
