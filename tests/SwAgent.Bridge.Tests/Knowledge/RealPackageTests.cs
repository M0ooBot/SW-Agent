using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// The package built from knowledge.pin (SPEC/01 §9), found in the first of: the folder named by
/// SWAGENT_KNOWLEDGE_SKILLS, the dev install's data root (%LOCALAPPDATA%\SwAgentData\skills), or
/// the repository's artifacts/knowledge. Read-only; its index is built in a temporary folder.
/// </summary>
public sealed class RealPackageFixture : IDisposable
{
    /// <summary>The environment variable naming a skills folder that holds the pinned package.</summary>
    public const string SkillsVariable = "SWAGENT_KNOWLEDGE_SKILLS";

    private readonly TempFolder _temp = new();
    private readonly KnowledgeIndex? _index;

    public RealPackageFixture()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable(SkillsVariable) is { Length: > 0 } fromEnvironment)
            candidates.Add(fromEnvironment);
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwAgentData", "skills"));
        candidates.Add(Path.Combine(TestPaths.RepoRoot, "artifacts", "knowledge"));

        var version = KnowledgePin.PackageVersion;
        var dir = candidates.Select(c => Path.Combine(c, version)).FirstOrDefault(d => File.Exists(Path.Combine(d, "package.json")));
        if (dir is null)
        {
            Missing = $"The knowledge package {version} (knowledge.pin) is not built; looked in: {string.Join("; ", candidates)}. "
                + "Build it on Windows with tools\\build-knowledge-package.ps1 -Clone <a clone folder> -SkillsDir <one of those folders>, "
                + $"or point {SkillsVariable} at the skills folder that holds it.";
            return;
        }

        Package = KnowledgePackage.Load(dir);
        _index = KnowledgeIndex.OpenOrBuild(Path.Combine(_temp.Path, version + ".db"), Package);
        Tools = new KnowledgeTools(Package, _index);
    }

    internal KnowledgePackage? Package { get; }

    internal KnowledgeTools? Tools { get; }

    public string? Missing { get; }

    public void Dispose()
    {
        _index?.Dispose();
        _temp.Dispose();
    }

    /// <summary>The package and its tools, or the test is skipped saying how to build the package.</summary>
    internal (KnowledgePackage Package, KnowledgeTools Tools) RequirePackage()
    {
        if (Missing is not null)
            Assert.Skip(Missing);
        return (Package!, Tools!);
    }
}

/// <summary>Parsing and the tools against the real pinned package (SPEC/01 §13).</summary>
public sealed class RealPackageTests(RealPackageFixture fixture) : IClassFixture<RealPackageFixture>
{
    [Fact]
    public void The_package_is_the_pinned_one_and_reads_whole()
    {
        var (package, _) = fixture.RequirePackage();
        Assert.Equal(KnowledgePin.PackageVersion, package.Version);
        Assert.True(package.Entries.Count >= 90, $"{package.Entries.Count} entries");
        Assert.All(package.Entries, e => Assert.StartsWith("---", e.Markdown, StringComparison.Ordinal));
        Assert.Equal(["convert-step", "split-configurations", "upgrade-file-version"], package.Scripts.Select(s => s.Id));
    }

    [Fact]
    public void Gotchas_are_numbered_without_gaps()
    {
        var (package, _) = fixture.RequirePackage();
        Assert.True(package.Gotchas.Count >= 116, $"{package.Gotchas.Count} gotchas");
        Assert.Equal(Enumerable.Range(1, package.Gotchas.Count), package.Gotchas.Select(g => g.Number));
        Assert.All(package.Gotchas, g => Assert.False(string.IsNullOrWhiteSpace(g.Text), $"gotcha {g.Number} is empty"));
    }

    [Fact]
    public void The_ledger_parses_every_edge()
    {
        var (package, _) = fixture.RequirePackage();
        var ledger = package.Ledger;
        Assert.True(ledger.Rows.Count >= 300, $"{ledger.Rows.Count} ledger rows");
        Assert.All(ledger.Rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Status), r.Member));
        // A Member cell with no backticked identifier (one prose row today) cannot be looked up.
        var unreachable = ledger.Rows.Count(r => r.Members.Count == 0);
        Assert.True(unreachable * 100 < ledger.Rows.Count, $"{unreachable} of {ledger.Rows.Count} ledger rows name no backticked member");

        // Escaped pipes stay in their cell.
        var history = Assert.Single(ledger.Find("VersionHistory"));
        Assert.Contains("11000[2018/134] | 14000[2021/85]", history.Purpose, StringComparison.Ordinal);
        Assert.StartsWith("Verified", history.Status, StringComparison.Ordinal);

        // Multi-member cells index every member; sections are not always interfaces; the On column.
        Assert.Contains(ledger.Find("QuitDoc"), r => r.Member.Contains("`CloseDoc(title)` / `QuitDoc(title)`", StringComparison.Ordinal));
        var point = Assert.Single(ledger.Find("GetPoint"));
        Assert.Equal("Geometry interrogation", point.Section);
        Assert.Equal("IVertex, IRefPoint", point.On);
        Assert.Contains(ledger.Rows, r => r.Section == "INote, IAnnotation and ICenterMark (drawing annotations)");
        Assert.Contains(ledger.Find("GetBox"), r => r.Member == "`IFace2.GetBox`");

        // CRLF, as a clone with core.autocrlf=true has it, parses the same.
        var text = File.ReadAllText(Path.Combine(package.Root, "skills", "sw-macro-database", "API-LEDGER.md"));
        var crlf = ApiLedger.Parse(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.Equal(ledger.Rows.Select(r => (r.Section, r.Member, r.Status, r.Purpose, r.On)), crlf.Rows.Select(r => (r.Section, r.Member, r.Status, r.Purpose, r.On)));
    }

    [Fact]
    public void Tools_answer_from_the_real_package()
    {
        var (_, tools) = fixture.RequirePackage();
        Assert.True(tools.ApiStatus("ISldWorks.RevisionNumber").Ok);
        Assert.True(tools.DbEntry("reading-01-dependencies-closed-file").Ok);
        Assert.Equal(3, tools.ScriptsList().ToJson()["rows"]!.AsArray().Count);

        var openDoc = tools.GotchasFor(["OpenDoc6"], null).ToJson()["rows"]!.AsArray();
        Assert.NotEmpty(openDoc);
        // A whole-identifier match: "Name" is not in every gotcha that says "name".
        var name = tools.GotchasFor(["Name"], null).ToJson()["rows"]!.AsArray();
        Assert.InRange(name.Count, 1, 15);
    }
}

/// <summary>tests/knowledge-questions.json against the real index: each expected entry in the top 5 (SPEC/01 §13, §14 item 9).</summary>
public sealed class KnowledgeQuestionsTests(RealPackageFixture fixture) : IClassFixture<RealPackageFixture>
{
    private static readonly JsonArray Questions = JsonNode.Parse(
        File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "tests", "knowledge-questions.json")))!["questions"]!.AsArray();

    [Fact]
    public void The_file_has_at_least_20_distinct_questions() =>
        Assert.True(Questions.Select(q => (string?)q!["question"]).Distinct().Count() >= 20);

    [Fact]
    public void Every_expected_entry_is_in_the_top_5()
    {
        var (package, tools) = fixture.RequirePackage();
        var failures = new List<string>();
        foreach (var item in Questions)
        {
            var question = (string)item!["question"]!;
            var expected = (string)item["expect"]!;
            if (package.FindEntry(expected) is null)
            {
                failures.Add($"'{question}': expected entry {expected} is not in the package");
                continue;
            }
            var result = tools.DbSearch(question, 5).ToJson();
            var ids = result["rows"]!.AsArray().Select(r => (string)r![0]!).ToList();
            if (!ids.Contains(expected))
                failures.Add($"'{question}': expected {expected}, got {string.Join(", ", ids)}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
