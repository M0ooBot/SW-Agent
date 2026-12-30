using System.Text.Json;
using System.Text.RegularExpressions;
using SwAgent.Host.Query;
using Xunit;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// Every call that the server instructions, the sw_run_snippet and sw_query descriptions and the skill show compiles where the
/// text puts it: a bare <c>Health()</c> is a query's, and does not compile in a snippet.
/// </summary>
public sealed partial class AgentTextFragmentTests
{
    // Kit and ctx members, Kit.Read calls written short, and the SolidWorks members the rules name; then any argument list.
    [GeneratedRegex(@"(?<![\w.])(?<head>Kit(?:\.[A-Za-z]\w*)+|ctx\.[A-Z]\w*|Read\.[A-Z]\w*(?=\()|(?:Health|OpenDocuments|References|FeatureTree|Model|Properties|Configurations|MassProperties|BoundingBox|Faces)(?=\()|EditRebuild3|ForceRebuild3|ActivateDoc3)(?<args>\((?>[^()]+|\((?<d>)|\)(?<-d>))*(?(d)(?!))\))?")]
    private static partial Regex Fragment();

    // What the texts' argument names stand for.
    private const string QueryNames = "string path = \"\"; ModelParts parts = ModelParts.All; string? filter = null; " +
        "string? configuration = null; string part = \"\"; FaceQuery? query = null; ";

    private const string SnippetNames = QueryNames + "ModelDoc2 document = ctx.Document!; ";

    private static string Root
    {
        get
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src")))
                root = root.Parent;
            Assert.NotNull(root);
            return root.FullName;
        }
    }

    [Fact]
    public void The_server_instructions_show_snippets_that_compile() =>
        Check(File.ReadAllText(Path.Combine(Root, "src", "Shared", "mcp-instructions.md")), query: false, bareIsQuery: false,
            "Kit.Docs.ReadModel", "Kit.Batch(ctx.Document!)");

    [Fact]
    public void The_snippet_description_shows_snippets_that_compile() =>
        Check(Description("sw_run_snippet"), query: false, bareIsQuery: false, "Kit.Read.Health()", "Kit.Docs.ReadModel(document, parts)");

    [Fact]
    public void The_query_description_shows_queries_that_compile() =>
        Check(Description("sw_query"), query: true, bareIsQuery: true, "Health()", "Model(path, parts, filter)");

    [Fact]
    public void The_skill_shows_code_that_compiles()
    {
        var skill = File.ReadAllText(Path.Combine(Root, "plugin", "common", "sw-agent", "skills", "sw-agent", "SKILL.md"));
        var speed = skill.IndexOf("## Speed", StringComparison.Ordinal);
        var working = skill.IndexOf("## Working", StringComparison.Ordinal);
        Assert.True(speed >= 0 && working > speed);

        // The speed rules are for snippets; elsewhere a call written short is a query's.
        Check(skill[speed..working], query: false, bareIsQuery: false, "Kit.Read.Health()", "Kit.Docs.ReadModel(ctx.Document!)");
        Check(skill.Remove(speed, working - speed), query: false, bareIsQuery: true, "Health()", "Kit.Batch(ctx.Document!)");
    }

    private static string Description(string tool)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "src", "Shared", "mcp-tools.json")));
        var tools = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : json.RootElement.GetProperty("tools");
        return tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == tool).GetProperty("description").GetString()!;
    }

    private static void Check(string text, bool query, bool bareIsQuery, params string[] shown)
    {
        var found = Fragment().Matches(text)
            .Where(m => !m.Value.Contains(".X(", StringComparison.Ordinal) && !m.Value.StartsWith("Read.X", StringComparison.Ordinal))
            .DistinctBy(m => m.Value).ToArray();
        foreach (var fragment in shown)
            Assert.Contains(found, m => m.Value == fragment);

        using var cache = new QueryCache(Queries.Compiler);
        var cancel = TestContext.Current.CancellationToken;
        var failures = new List<string>();
        foreach (var match in found)
        {
            var head = match.Groups["head"].Value;
            var called = match.Groups["args"].Success;
            var bare = !head.StartsWith("Kit.", StringComparison.Ordinal) && !head.StartsWith("ctx.", StringComparison.Ordinal);
            var document = head is "EditRebuild3" or "ForceRebuild3";
            // A name alone only has to exist, which the script contract checks: a query may not even mention a type such as Kit.Read.
            var asQuery = called && (query || bareIsQuery && bare && !document);
            var statement = head switch
            {
                "ActivateDoc3" => "_ = nameof(ISldWorks.ActivateDoc3);",
                _ when document => called ? $"document.{match.Value};" : $"_ = nameof(ModelDoc2.{head});",
                _ when !called => $"_ = nameof({head});",
                _ when asQuery => $"_ = {match.Value};",
                _ => match.Value + ";",
            };
            using var compiled = asQuery
                ? cache.GetOrCompile(QueryNames + statement + " return 0;", cancel)
                : cache.GetOrCompileScript(SnippetNames + statement, cancel);
            if (!compiled.Succeeded)
                failures.Add($"{(asQuery ? "query" : "snippet")} '{match.Value}': {compiled.Error.Message}");
        }
        Assert.Empty(failures);
    }
}
