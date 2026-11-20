namespace SwAgent.Bridge.Plugin;

/// <summary>
/// Fills a WSL script template (the deny hook, src/SwAgent.Shim/wsl/sw-agent-deny-check.sh) with the
/// data root's WSL path, by tools/lib/install.ps1's <c>Expand-WslTemplate</c> rules (SPEC/01 §11,
/// SPEC/03 §15): the template is UTF-8 without a byte-order mark and names <see cref="Placeholder"/>
/// exactly once, inside single quotes, so each <c>'</c> of the path is written <c>'\''</c>. The
/// caller writes the result with LF line ends (<see cref="PluginText.WriteFile"/>).
/// </summary>
internal static class WslTemplate
{
    /// <summary>The placeholder for the data root's WSL path.</summary>
    public const string Placeholder = "@DATA_ROOT_WSL@";

    /// <summary>The filled template.</summary>
    /// <param name="templatePath">The template file.</param>
    /// <param name="wslDataRoot">The data root as <c>wslpath -u</c> gives it.</param>
    /// <returns>The script's text.</returns>
    /// <exception cref="PluginGenerationException">The template has a byte-order mark, is not UTF-8, or names the placeholder other than once.</exception>
    public static string Expand(string templatePath, string wslDataRoot)
    {
        ArgumentNullException.ThrowIfNull(wslDataRoot);
        var text = PluginText.ReadFile(templatePath);
        var count = (text.Length - text.Replace(Placeholder, "", StringComparison.Ordinal).Length) / Placeholder.Length;
        if (count != 1)
            throw new PluginGenerationException($"{templatePath} names the data root placeholder {count} times, not once.");
        return text.Replace(Placeholder, wslDataRoot.Replace("'", @"'\''", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}
