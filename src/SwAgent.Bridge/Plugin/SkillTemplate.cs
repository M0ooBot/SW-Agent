using System.Globalization;
using System.Text.RegularExpressions;
using SwAgent.Bridge.Knowledge;

namespace SwAgent.Bridge.Plugin;

/// <summary>
/// SW-Agent's skill, plugin/common/sw-agent/skills/sw-agent/SKILL.md, is a template (SPEC/03 §15):
/// <c>{{ALWAYS}}</c> becomes the installed package's always-list, rendered as SPEC/03 §8.8 renders it
/// in the database's own skill ("<c>- **G&lt;n&gt;** [&lt;title&gt;](&lt;path&gt;)</c>", one line per gotcha in number
/// order), with each link rebased from the database's skill folder to this one's
/// (<c>../sw-macro-database/gotchas/…</c>); <c>{{PACKAGE}}</c> becomes the package version. Both are
/// filled in one pass, so substituted text is never read again. A template that lacks either, or
/// holds another <c>{{</c>, is refused.
/// </summary>
internal static partial class SkillTemplate
{
    /// <summary>The always-list placeholder.</summary>
    public const string Always = "{{ALWAYS}}";

    /// <summary>The package-version placeholder.</summary>
    public const string Package = "{{PACKAGE}}";

    /// <summary>What <c>{{PACKAGE}}</c> becomes when no package is installed.</summary>
    public const string NoPackage = "(none installed)";

    /// <summary>What <c>{{ALWAYS}}</c> becomes when no package is installed.</summary>
    public const string NoPackageAlways = "No knowledge package is installed yet, so there is no always-list.";

    /// <summary>What <c>{{ALWAYS}}</c> becomes when the package has no always gotcha (the database's own wording).</summary>
    public const string EmptyAlways = "No gotcha is on the always-list in this release.";

    /// <summary>The filled skill.</summary>
    /// <param name="template">The template's text.</param>
    /// <param name="package">The installed package, or null.</param>
    /// <param name="where">The template file, for messages.</param>
    /// <returns>The skill's text.</returns>
    /// <exception cref="PluginGenerationException">The template lacks a placeholder or holds another <c>{{</c>.</exception>
    public static string Fill(string template, KnowledgePackage? package, string where)
    {
        ArgumentNullException.ThrowIfNull(template);
        foreach (var placeholder in new[] { Always, Package })
        {
            if (!template.Contains(placeholder, StringComparison.Ordinal))
                throw new PluginGenerationException($"{where} lacks the placeholder {placeholder}.");
        }
        if (Placeholders().Replace(template, "").Contains("{{", StringComparison.Ordinal))
            throw new PluginGenerationException($"{where} holds a '{{{{' that is neither {Always} nor {Package}.");

        var always = RenderAlways(package);
        var version = package?.Version ?? NoPackage;
        return Placeholders().Replace(template, m => m.Value == Always ? always : version);
    }

    /// <summary>The always-list of <paramref name="package"/>, one line per <c>always: true</c> gotcha in number order.</summary>
    /// <param name="package">The installed package, or null.</param>
    /// <returns>The markdown lines, without a final newline.</returns>
    public static string RenderAlways(KnowledgePackage? package)
    {
        if (package is null)
            return NoPackageAlways;
        var lines = package.Gotchas.Where(g => g.Always).OrderBy(g => g.Number)
            .Select(g => $"- **G{g.Number.ToString(CultureInfo.InvariantCulture)}** [{g.Title}](../sw-macro-database/{g.Path})")
            .ToList();
        return lines.Count == 0 ? EmptyAlways : string.Join('\n', lines);
    }

    /// <summary>The two placeholders.</summary>
    [GeneratedRegex(@"\{\{(?:ALWAYS|PACKAGE)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholders();
}
