using System.Text;
using System.Text.Json;

namespace SwAgent.Shim;

/// <summary>
/// <c>--deny-check</c> (SPEC/01 §10): Claude Code's PreToolUse hook for Read, Edit and Write on
/// Windows. Reads the hook's JSON on stdin and denies a <c>tool_input.file_path</c> or
/// <c>tool_input.path</c> that names a SolidWorks file (<c>.sldprt</c>, <c>.sldasm</c>,
/// <c>.slddrw</c>, any case), since generic tools must never open those binaries.
/// </summary>
internal static class DenyCheck
{
    /// <summary>The hook's answer for a SolidWorks file, printed on stdout.</summary>
    public const string DenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SolidWorks files are binary; use the sw_* tools"}}""";

    /// <summary>The most hook input read, in bytes.</summary>
    public const int MaxInputBytes = 4 * 1024 * 1024;

    private static readonly string[] SolidWorksExtensions = [".sldprt", ".sldasm", ".slddrw"];

    /// <summary>Runs the check.</summary>
    /// <param name="input">The hook input (stdin).</param>
    /// <param name="output">Where the decision goes (stdout).</param>
    /// <param name="log">Diagnostics (stderr).</param>
    /// <returns>
    /// 0, with the deny JSON on stdout for a SolidWorks file and nothing otherwise; 1 (a
    /// non-blocking hook error: the tool call goes ahead) when the input cannot be read.
    /// </returns>
    public static int Run(Stream input, Stream output, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(log);

        byte[] json;
        try
        {
            json = ReadAll(input);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            log.WriteLine($"SwAgent.Shim --deny-check: cannot read the hook input: {ex.Message}");
            return 1;
        }

        IReadOnlyList<string> paths;
        try
        {
            paths = PathsIn(json);
        }
        catch (JsonException ex)
        {
            log.WriteLine($"SwAgent.Shim --deny-check: the hook input is not JSON: {ex.Message}");
            return 1;
        }

        if (paths.Any(IsSolidWorksFile))
        {
            var bytes = Encoding.UTF8.GetBytes(DenyJson + "\n");
            output.Write(bytes);
            output.Flush();
        }
        return 0;
    }

    /// <summary>Whether a path names a SolidWorks file, by its extension, ignoring case.</summary>
    /// <param name="path">A path in any form.</param>
    /// <returns>True for <c>.sldprt</c>, <c>.sldasm</c> and <c>.slddrw</c>.</returns>
    /// <remarks>
    /// Trailing periods and spaces are dropped first, as Windows drops them when it opens a file
    /// (DESIGN.md §9), so <c>part.SLDPRT.</c> is caught too; so is the data stream suffix
    /// <c>::$DATA</c>, which names the same file's content.
    /// </remarks>
    public static bool IsSolidWorksFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path.AsSpan();
        while (true)
        {
            var before = name.Length;
            name = name.TrimEnd(". ");
            if (name.EndsWith("::$DATA", StringComparison.OrdinalIgnoreCase))
                name = name[..^"::$DATA".Length];
            if (name.Length == before)
                break;
        }
        foreach (var extension in SolidWorksExtensions)
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>The string values of <c>tool_input.file_path</c> and <c>tool_input.path</c>.</summary>
    /// <param name="json">The hook input.</param>
    /// <returns>The paths found (none, one or two).</returns>
    /// <exception cref="JsonException">The input is not JSON.</exception>
    internal static IReadOnlyList<string> PathsIn(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var paths = new List<string>(2);
        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("tool_input", out var toolInput)
            && toolInput.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in (ReadOnlySpan<string>)["file_path", "path"])
            {
                if (toolInput.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    paths.Add(value.GetString()!);
            }
        }
        return paths;
    }

    private static byte[] ReadAll(Stream input)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = input.Read(chunk)) > 0)
        {
            if (buffer.Length + read > MaxInputBytes)
                throw new InvalidDataException($"The hook input is longer than {MaxInputBytes} bytes.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
