using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The header of a C# recipe sidecar (SPEC/03 §4.2): the lines at the top of the <c>.csx</c>, each
/// <c>// recipe-&lt;key&gt;: &lt;value&gt;</c>, before any code. Exactly one <c>recipe-effects</c>; zero or
/// more <c>recipe-param</c> lines, each a name, a type, <c>required</c> or <c>optional</c>, and the rest
/// of the line as the description.
/// </summary>
internal static partial class RecipeHeader
{
    /// <summary>The effects a recipe may declare (DESIGN.md §10.4).</summary>
    public static readonly IReadOnlyList<string> EffectsValues = ["read-only", "edits-open-document", "modifies-models", "writes-new-files"];

    /// <summary>The parameter types (the database's <c>script.json</c> params).</summary>
    public static readonly IReadOnlyList<string> ParamTypes = ["string", "bool", "int", "number", "file", "files", "folder"];

    /// <summary>The parameter names the host synthesises, which a recipe may not declare.</summary>
    public static readonly IReadOnlyList<string> RoleNames = ["targets", "output"];

    private const string Prefix = "// recipe-";

    [GeneratedRegex(@"^// recipe-(?<key>[a-z]+(?:-[a-z]+)*):(?<value>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^[a-z][A-Za-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ParamName();

    /// <summary>Reads a sidecar's header.</summary>
    /// <param name="code">The whole sidecar file.</param>
    /// <param name="where">The sidecar's name for messages.</param>
    /// <returns>Its effects and parameters.</returns>
    /// <exception cref="KnowledgePackageException">The header is missing or malformed.</exception>
    public static (string Effects, IReadOnlyList<RecipeParam> Params) Parse(string code, string where)
    {
        ArgumentNullException.ThrowIfNull(code);
        string? effects = null;
        var parameters = new List<RecipeParam>();
        var lines = Markdown.Lines(code);
        for (var i = 0; i < lines.Length && lines[i].StartsWith(Prefix, StringComparison.Ordinal); i++)
        {
            var at = $"{where} line {i + 1}";
            var match = HeaderLine().Match(lines[i]);
            if (!match.Success)
                throw new KnowledgePackageException($"{at}: a header line is '// recipe-<key>: <value>'.");
            var value = match.Groups["value"].Value.Trim();
            switch (match.Groups["key"].Value)
            {
                case "effects":
                    if (effects is not null)
                        throw new KnowledgePackageException($"{at}: recipe-effects appears twice.");
                    if (!EffectsValues.Contains(value, StringComparer.Ordinal))
                        throw new KnowledgePackageException($"{at}: recipe-effects '{value}' is not one of {string.Join(", ", EffectsValues)}.");
                    effects = value;
                    break;
                case "param":
                    var param = ParseParam(value, at);
                    if (parameters.Any(p => p.Name == param.Name))
                        throw new KnowledgePackageException($"{at}: recipe-param '{param.Name}' appears twice.");
                    parameters.Add(param);
                    break;
                default:
                    throw new KnowledgePackageException($"{at}: unknown header key 'recipe-{match.Groups["key"].Value}'; the keys are recipe-effects and recipe-param.");
            }
        }
        if (effects is null)
            throw new KnowledgePackageException($"{where}: the header has no recipe-effects line.");
        return (effects, parameters);
    }

    private static RecipeParam ParseParam(string value, string at)
    {
        var parts = value.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            throw new KnowledgePackageException($"{at}: recipe-param is '<name> <type> required|optional <description>'.");
        var (name, type, need) = (parts[0], parts[1], parts[2]);
        if (!ParamName().IsMatch(name))
            throw new KnowledgePackageException($"{at}: recipe-param name '{name}' is not camelCase.");
        if (RoleNames.Contains(name, StringComparer.Ordinal))
            throw new KnowledgePackageException($"{at}: recipe-param name '{name}' is a role the host synthesises.");
        if (!ParamTypes.Contains(type, StringComparer.Ordinal))
            throw new KnowledgePackageException($"{at}: recipe-param type '{type}' is not one of {string.Join(", ", ParamTypes)}.");
        if (need is not ("required" or "optional"))
            throw new KnowledgePackageException($"{at}: recipe-param '{name}' must be required or optional (got '{need}').");
        return new RecipeParam(name, type, need == "required", parts.Length > 3 ? parts[3].Trim() : "");
    }
}
