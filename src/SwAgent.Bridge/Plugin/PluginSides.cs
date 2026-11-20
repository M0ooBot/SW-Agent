using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json;
using SwAgent.Core;

namespace SwAgent.Bridge.Plugin;

/// <summary>
/// <c>&lt;data root&gt;\plugin\generate.json</c> (SPEC/03 §15), written by the dev install: which sides
/// the plugin is generated for, and the one value only the dev install can know, the data root's WSL
/// path (<c>wslpath -u</c>): <c>{"windows": true, "wsl": {"dataRoot": "/mnt/c/…"}}</c>, or
/// <c>"wsl": null</c> for no WSL side. The bridge never runs <c>wsl.exe</c> for this.
/// </summary>
/// <param name="Windows">Whether the Windows side, <c>plugin\windows\</c>, is generated.</param>
/// <param name="WslDataRoot">The data root's WSL path for the Claude Code WSL side; null for none.</param>
/// <param name="CodexWindows">Whether the Windows Codex marketplace is generated.</param>
/// <param name="CodexWsl">Whether the WSL Codex marketplace is generated. It uses the installed WSL launcher.</param>
internal sealed record PluginSides(bool Windows, string? WslDataRoot, bool CodexWindows = false, bool CodexWsl = false)
{
    /// <summary>The file's name in <c>plugin\</c>.</summary>
    public const string FileName = "generate.json";

    /// <summary>The Windows side's folder name in <c>plugin\</c>.</summary>
    public const string WindowsSide = "windows";

    /// <summary>The WSL side's folder name in <c>plugin\</c>.</summary>
    public const string WslSide = "wsl";

    /// <summary>The Windows Codex marketplace's side folder.</summary>
    public const string CodexWindowsSide = "codex-windows";

    /// <summary>The WSL Codex marketplace's side folder.</summary>
    public const string CodexWslSide = "codex-wsl";

    /// <summary>Whether the side names a Codex marketplace.</summary>
    public static bool IsCodex(string side) => side is CodexWindowsSide or CodexWslSide;

    /// <summary>The sides to generate, ordered by client and then platform.</summary>
    public IReadOnlyList<string> Names =>
        [.. new[]
        {
            Windows ? WindowsSide : null,
            WslDataRoot is null ? null : WslSide,
            CodexWindows ? CodexWindowsSide : null,
            CodexWsl ? CodexWslSide : null,
        }.OfType<string>()];

    /// <summary><c>&lt;data root&gt;\plugin\generate.json</c>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <returns>The file path.</returns>
    public static string PathFor(DataRoot dataRoot)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        return Path.Combine(dataRoot.PluginDir, FileName);
    }

    /// <summary>Reads the data root's <c>generate.json</c>.</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <returns>The sides, or null when the file is missing (no dev install has run).</returns>
    /// <exception cref="PluginGenerationException">The file is malformed.</exception>
    public static PluginSides? Read(DataRoot dataRoot)
    {
        var path = PathFor(dataRoot);
        if (!File.Exists(path))
            return null;
        JsonObject json;
        try
        {
            json = PluginJson.ReadObject(path);
        }
        catch (IOException ex)
        {
            throw new PluginGenerationException($"{path}: cannot be read ({ex.Message}).", ex);
        }
        return Parse(json, path);
    }

    /// <summary>The sides <paramref name="json"/> names.</summary>
    /// <param name="json">The parsed file.</param>
    /// <param name="where">The file, for messages.</param>
    /// <returns>The sides.</returns>
    /// <exception cref="PluginGenerationException">A value is missing or of the wrong kind.</exception>
    public static PluginSides Parse(JsonObject json, string where)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json["windows"] is not JsonValue windowsValue || windowsValue.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new PluginGenerationException($"{where}: 'windows' must be true or false.");
        if (!json.TryGetPropertyValue("wsl", out var wsl))
            throw new PluginGenerationException($"{where}: 'wsl' is missing (an object or null).");
        string? wslDataRoot = null;
        if (wsl is not null)
        {
            if (wsl is not JsonObject wslObject
                || wslObject["dataRoot"] is not JsonValue rootValue
                || rootValue.GetValueKind() != JsonValueKind.String)
                throw new PluginGenerationException($"{where}: 'wsl' must be null or an object with the string 'dataRoot'.");
            wslDataRoot = rootValue.GetValue<string>();
            if (!wslDataRoot.StartsWith('/') || wslDataRoot.Contains('\n', StringComparison.Ordinal) || wslDataRoot.Contains('\r', StringComparison.Ordinal))
                throw new PluginGenerationException($"{where}: 'wsl.dataRoot' must be an absolute WSL path on one line (got '{wslDataRoot}').");
        }
        return new PluginSides(windowsValue.GetValue<bool>(), wslDataRoot,
            ReadSwitch(json, "codexWindows", where), ReadSwitch(json, "codexWsl", where));
    }

    private static bool ReadSwitch(JsonObject json, string name, string where)
    {
        if (!json.TryGetPropertyValue(name, out var node))
            return false;
        if (node is not JsonValue value || value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new PluginGenerationException($"{where}: '{name}' must be true or false.");
        return value.GetValue<bool>();
    }
}
