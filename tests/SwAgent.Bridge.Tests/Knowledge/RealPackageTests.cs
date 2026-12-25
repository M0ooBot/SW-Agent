using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// The real pinned SW-Macro-Database package (SPEC/03 §18.1): the release asset knowledge.pin names, downloaded by its
/// direct URL (no API, SPEC/03 §13.5) into <c>artifacts/knowledge/</c> once and reused while its SHA-256 is the pin's, then
/// verified and extracted with the bridge's own verifier (SPEC/03 §13.3 steps 3–6) and its index built. CI runs these;
/// a download that fails, or a file whose digest is not the pin's, fails them (it never skips them).
/// </summary>
public sealed class RealPackageFixture : IDisposable
{
    private static readonly Lock PinCache = new();
    private readonly TempFolder _temp = new();
    private readonly KnowledgeIndex _index;

    public RealPackageFixture()
    {
        var pin = KnowledgePin.Compiled;
        var zip = PinnedZip(pin);
        var dataRoot = new DataRoot(Path.Combine(_temp.Path, "data"));
        var verified = PackageVerifier.Verify(dataRoot, zip, pin.Version, BuiltKit.Version, VerifierLimits.Default);
        Folder = verified.Folder;
        Package = verified.Package;
        _index = KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(dataRoot, Package), Package);
        Tools = new KnowledgeTools(Package, _index);
    }

    internal string Folder { get; }

    internal KnowledgePackage Package { get; }

    internal KnowledgeTools Tools { get; }

    public void Dispose()
    {
        _index.Dispose();
        _temp.Dispose();
    }

    /// <summary>The package and its tools.</summary>
    internal (KnowledgePackage Package, KnowledgeTools Tools) RequirePackage() => (Package, Tools);

    /// <summary>
    /// The pinned asset in <c>artifacts/knowledge/</c>: the file there when its SHA-256 is the pin's, else downloaded from
    /// the release's direct URL and checked.
    /// </summary>
    internal static string PinnedZip(KnowledgePin pin)
    {
        lock (PinCache)
            return EnsurePinnedZip(pin);
    }

    private static string EnsurePinnedZip(KnowledgePin pin)
    {
        var folder = Path.Combine(TestPaths.RepoRoot, "artifacts", "knowledge");
        var path = Path.Combine(folder, pin.AssetName);
        if (File.Exists(path) && PackageVerifier.Sha256File(path) == pin.Sha256)
            return path;
        Directory.CreateDirectory(folder);
        var url = KnowledgeSource.GitHub(pin).PinnedUrl;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SW-Agent-tests/1.0");
                using var response = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"The pinned package {pin} could not be downloaded from {url}: HTTP {(int)response.StatusCode}. Is {pin.Tag} released?");
                using var input = response.Content.ReadAsStream();
                using var output = File.Create(temp);
                input.CopyTo(output);
            }
            var sha256 = PackageVerifier.Sha256File(temp);
            if (sha256 != pin.Sha256)
                throw new InvalidOperationException($"{url} has SHA-256 {sha256}, not the pin's {pin.Sha256}.");
            try { File.Move(temp, path, overwrite: true); }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException) &&
                File.Exists(path) && PackageVerifier.Sha256File(path) == pin.Sha256)
            {
                // Another test process published the same verified release while we downloaded it.
            }
            return path;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}

/// <summary>The database contract against a real package (SPEC/03 §18.1).</summary>
public sealed class RealPackageTests(RealPackageFixture fixture) : IClassFixture<RealPackageFixture>
{
    [Fact]
    public void Every_entry_gotcha_ledger_row_and_script_loads()
    {
        var (package, tools) = fixture.RequirePackage();
        Assert.True(package.Entries.Count >= 90, $"{package.Entries.Count} entries");
        Assert.True(package.Gotchas.Count >= 100, $"{package.Gotchas.Count} gotchas");
        Assert.True(package.Ledger.Count >= 400, $"{package.Ledger.Count} ledger rows");
        string[] expectedScriptIds = ["convert-step", "measure-part", "split-configurations", "upgrade-file-version"];
        Assert.Equal(expectedScriptIds, package.Scripts.Select(s => s.Id));
        Assert.All(package.Entries, e => Assert.StartsWith("---", e.Markdown, StringComparison.Ordinal));
        Assert.All(package.Gotchas, g => Assert.False(string.IsNullOrWhiteSpace(g.Body), $"gotcha {g.Number} is empty"));
        Assert.Equal(expectedScriptIds, tools.ScriptsList().ToJson()["rows"]!.AsArray().Select(row => (string?)row![0]));

        foreach (var entry in package.Entries)
        {
            Assert.True(tools.DbEntry(entry.Id, "recipe", CallerInfo.Windows).Ok, entry.Id);
            Assert.True(tools.DbEntry(entry.Id, "full", CallerInfo.Windows).Ok, entry.Id);
        }
    }

    [Fact]
    public void Kit_entry_ids_exist_in_the_pinned_manifest_and_match_the_help_metadata()
    {
        // The normal CI build does not have SolidWorks interop. Validate the Kit source annotations
        // and the XML metadata used by the bridge against the hash-pinned release instead.
        var sources = Directory.EnumerateFiles(Path.Combine(TestPaths.RepoRoot, "src", "SwAgent.Kit"), "*.cs", SearchOption.AllDirectories);
        var attributes = new List<string>();
        foreach (var path in sources)
        {
            var source = File.ReadAllText(path);
            var ids = Regex.Matches(source, """\[Entry(?:Attribute)?\s*\(\s*"([^"]+)"\s*\)\s*\]""")
                .Select(match => match.Groups[1].Value).ToArray();
            var helpIds = Regex.Matches(source, """<entry id="([^"]+)"\s*/>""")
                .Select(match => match.Groups[1].Value);
            Assert.Equal(ids, helpIds);
            attributes.AddRange(ids);
        }

        Assert.NotEmpty(attributes);
        Assert.All(attributes, id => Assert.Contains(fixture.Package.Entries, entry => entry.Id == id));
    }

    [Fact]
    public void The_always_list_is_short_and_ignores_the_language()
    {
        var (package, tools) = fixture.RequirePackage();
        var always = package.Gotchas.Where(g => g.Always).Select(g => g.Number).ToList();
        Assert.InRange(always.Count, 1, 20);
        foreach (var language in new[] { "csharp", "pywin32", "late-bound", "any" })
            Assert.Equal(always, KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.GotchasFor(null, "always", language))).Select(r => (int)r[0]!));
    }

    [Fact]
    public void Api_status_follows_the_interface_rule_on_real_rows()
    {
        var (package, tools) = fixture.RequirePackage();

        // A member named by a row that carries an interface: with that interface, only rows carrying it.
        var (row, name) = package.Ledger
            .SelectMany(r => r.Names.Select(n => (Row: r, Name: n)))
            .First(x => x.Row.Interface is not null && x.Name.Interface is null);
        var bare = KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.ApiStatus(name.Member)));
        var narrowed = KnowledgeToolsTests.Ok(tools.ApiStatus(row.Interface + "." + name.Member));
        Assert.False(narrowed.ContainsKey("note"));
        var narrowedRows = KnowledgeToolsTests.Rows(narrowed);
        Assert.InRange(narrowedRows.Count, 1, bare.Count);
        Assert.Contains(narrowedRows, r => (string?)r[1] == row.Interface);

        // An interface no row names: every member-part match, with the note.
        var other = KnowledgeToolsTests.Ok(tools.ApiStatus("INoSuchInterface." + name.Member));
        Assert.Equal(bare.Count, KnowledgeToolsTests.Rows(other).Count);
        Assert.Equal($"no row names INoSuchInterface; rows for {name.Member} on other or unnamed interfaces", (string?)other["note"]);

        // SPEC/03 §6's example row.
        Assert.True(tools.ApiStatus("IModelDocExtension.SelectByID2").Ok);
    }

    [Fact]
    public void Gotchas_for_real_members_with_and_without_the_interface()
    {
        var (package, tools) = fixture.RequirePackage();
        var tagged = package.Gotchas.SelectMany(g => g.Members.Select(m => (Gotcha: g, Name: m))).First(x => x.Name.Interface is not null);

        var bare = KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.GotchasFor([tagged.Name.Member], null, "any")));
        var qualified = KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.GotchasFor([tagged.Name.ToString()], null, "any")));
        Assert.Contains(bare, r => (int)r[0]! == tagged.Gotcha.Number);
        Assert.Contains(qualified, r => (int)r[0]! == tagged.Gotcha.Number);
        Assert.InRange(qualified.Count, 1, bare.Count);

        Assert.NotEmpty(KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.GotchasFor(["OpenDoc6"], null, "any"))));
    }

    [Fact]
    public void The_longest_entry_is_cut_within_the_cap_and_points_at_its_file()
    {
        var (package, tools) = fixture.RequirePackage();
        var longest = package.Entries.MaxBy(e => e.Markdown.Length)!;
        Assert.True(longest.Markdown.Length > ResultText.MaxResultChars, $"{longest.Id} has {longest.Markdown.Length} characters");

        var result = tools.DbEntry(longest.Id, "full", CallerInfo.Windows);
        var json = result.ToJson();

        Assert.True(result.ToJsonString().Length <= ResultText.MaxResultChars);
        Assert.True((bool)json["truncated"]!);
        var path = (string)json["fullResultPath"]!;
        Assert.Equal(longest.Markdown, File.ReadAllText(path));
        Assert.StartsWith((string)json["markdown"]!, longest.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_match_vector_of_search_tests_json_is_reproduced()
    {
        var (package, _) = fixture.RequirePackage();
        var tests = SearchTestsFile.Read(package);
        Assert.True(tests.Match.Count >= 25, $"{tests.Match.Count} match vectors");
        Assert.Empty(SearchTestsFile.MatchMisses(tests));
    }

    [Fact]
    public void Every_question_of_search_tests_json_finds_its_entry_in_the_top_5()
    {
        var (package, tools) = fixture.RequirePackage();
        var tests = SearchTestsFile.Read(package);
        Assert.True(tests.Questions.Count >= 20, $"{tests.Questions.Count} questions");
        var misses = SearchTestsFile.QuestionMisses(package, tools, tests.Questions);
        Assert.True(misses.Count == 0, string.Join("\n", misses));
    }

    [Fact]
    public void Hard_questions_are_reported_as_a_metric()
    {
        var (package, tools) = fixture.RequirePackage();
        var hard = JsonNode.Parse(File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "tests", "knowledge-questions-hard.json")))!["questions"]!.AsArray()
            .Select(q => ((string)q!["question"]!, (string)q["expect"]!))
            .ToList();

        var misses = SearchTestsFile.QuestionMisses(package, tools, hard);
        var output = TestContext.Current.TestOutputHelper!;
        output.WriteLine($"Hard questions: {hard.Count - misses.Count} of {hard.Count} in the top 5.");
        foreach (var miss in misses)
            output.WriteLine(miss);
    }

    /// <summary>
    /// <c>lookup.py --json</c> and <c>db_search</c> rank the same ids in the same order (SPEC/03 §18.1),
    /// for every question and 30 more queries. Needs a Python with FTS5; skipped, saying so, without one.
    /// </summary>
    [Fact]
    public void Lookup_py_ranks_as_db_search_does()
    {
        var (package, tools) = fixture.RequirePackage();
        if (LookupPy.FindPython() is not { } python)
        {
            Assert.Skip("No Python with SQLite FTS5 was found (tried py -3, python, python3).");
            return;
        }
        var lookup = Path.Combine(fixture.Folder!, "skills", "sw-macro-database", "lookup.py");

        var queries = SearchTestsFile.Read(package).Questions.Select(q => q.Question)
            .Concat(package.Entries.Take(15).Select(e => e.Title))
            .Concat(package.Ledger.SelectMany(r => r.Names).Select(n => n.Member).Distinct(StringComparer.Ordinal).Take(15))
            .ToList();
        var ranked = LookupPy.Search(python, lookup, queries, 5);
        var differences = new List<string>();
        foreach (var (query, theirs) in queries.Zip(ranked))
        {
            var ours = KnowledgeToolsTests.Rows(KnowledgeToolsTests.Ok(tools.DbSearch(query, 5))).Select(r => (string)r[0]!).ToList();
            if (!ours.SequenceEqual(theirs))
                differences.Add($"'{query}': db_search {string.Join(", ", ours)}; lookup.py {string.Join(", ", theirs)}");
        }
        Assert.True(differences.Count == 0, string.Join("\n", differences));
    }
}

/// <summary>The standard test package's own <c>search-tests.json</c>, through the same checks as a real package's.</summary>
public sealed class SearchTestsFileTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_test_packages_vectors_and_questions_pass()
    {
        var package = KnowledgePackage.Load(TestPackageBuilder.Standard().WriteFolder(Path.Combine(_temp.Path, "package")));
        using var index = KnowledgeIndex.OpenOrBuild(Path.Combine(_temp.Path, "index.db"), package);
        var tools = new KnowledgeTools(package, index);
        var tests = SearchTestsFile.Read(package);

        Assert.Equal(4, tests.Match.Count);
        Assert.Empty(SearchTestsFile.MatchMisses(tests));
        Assert.Empty(SearchTestsFile.QuestionMisses(package, tools, tests.Questions));
    }

    [Fact]
    public void A_wrong_vector_and_a_missed_question_are_reported()
    {
        var builder = TestPackageBuilder.Standard();
        builder.SearchTests["match"]!.AsArray().Add(new JsonObject { ["query"] = "a b", ["text"] = "\"a\"* AND \"b\"*" });
        builder.SearchTests["match"]!.AsArray().Add(new JsonObject { ["query"] = "?!", ["text"] = "" });
        builder.SearchTests["questions"]!.AsArray().Add(new JsonObject { ["question"] = "fillet", ["expect"] = "connect-01-attach" });
        var package = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "package")));
        using var index = KnowledgeIndex.OpenOrBuild(Path.Combine(_temp.Path, "index.db"), package);
        var tests = SearchTestsFile.Read(package);

        Assert.Equal(["'a b': expected '\"a\"* AND \"b\"*', built '\"a\"* OR \"b\"*'", "'?!': expected '', built no query"], SearchTestsFile.MatchMisses(tests));
        Assert.Equal(["'fillet': expected connect-01-attach, got features-01-fillet"], SearchTestsFile.QuestionMisses(package, new KnowledgeTools(package, index), tests.Questions));
    }
}

/// <summary>A package's <c>search-tests.json</c> (SPEC/03 §8.5) and the checks SW-Agent runs on it.</summary>
internal static class SearchTestsFile
{
    /// <summary>Reads the file from the package's skill folder.</summary>
    public static (IReadOnlyList<(string Query, string? Text)> Match, IReadOnlyList<(string Question, string Expect)> Questions) Read(KnowledgePackage package)
    {
        var json = JsonNode.Parse(File.ReadAllText(package.SkillFilePath("search-tests.json")))!;
        Assert.Equal(1, (int)json["format"]!);
        var match = json["match"]!.AsArray().Select(v => ((string)v!["query"]!, (string?)v["text"])).ToList();
        var questions = json["questions"]!.AsArray().Select(q => ((string)q!["question"]!, (string)q["expect"]!)).ToList();
        return (match, questions);
    }

    /// <summary>The vectors <see cref="FtsQuery.Build"/> does not reproduce (a null text means no query, as <c>lookup.py</c> reads it).</summary>
    public static List<string> MatchMisses((IReadOnlyList<(string Query, string? Text)> Match, IReadOnlyList<(string Question, string Expect)> Questions) tests) =>
        [.. tests.Match
            .Select(v => (v.Query, Expected: v.Text, Built: FtsQuery.Build(v.Query)))
            .Where(v => v.Expected != v.Built)
            .Select(v => $"'{v.Query}': expected {Show(v.Expected)}, built {Show(v.Built)}")];

    private static string Show(string? text) => text is null ? "no query" : $"'{text}'";

    /// <summary>The questions whose expected entry is not in <c>db_search</c>'s top 5.</summary>
    public static List<string> QuestionMisses(KnowledgePackage package, KnowledgeTools tools, IEnumerable<(string Question, string Expect)> questions)
    {
        var misses = new List<string>();
        foreach (var (question, expected) in questions)
        {
            if (package.FindEntry(expected) is null)
            {
                misses.Add($"'{question}': expected entry {expected} is not in the package");
                continue;
            }
            var ids = tools.DbSearch(question, 5).ToJson()["rows"]!.AsArray().Select(r => (string)r![0]!).ToList();
            if (!ids.Contains(expected))
                misses.Add($"'{question}': expected {expected}, got {string.Join(", ", ids)}");
        }
        return misses;
    }
}

/// <summary>Runs the package's <c>lookup.py</c> (SPEC/03 §8.6) with a Windows Python.</summary>
internal static class LookupPy
{
    /// <summary>The first of <c>py -3</c>, <c>python</c>, <c>python3</c> whose SQLite has FTS5, as (file, leading arguments); null when none.</summary>
    public static (string File, string[] Args)? FindPython()
    {
        foreach (var candidate in new (string, string[])[] { ("py", ["-3"]), ("python", []), ("python3", []) })
        {
            try
            {
                var (exit, _) = Run(candidate, ["-I", "-c", "import sqlite3; sqlite3.connect(':memory:').execute('CREATE VIRTUAL TABLE t USING fts5(x)')"]);
                if (exit == 0)
                    return candidate;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Not installed.
            }
        }
        return null;
    }

    /// <summary>
    /// Runs <c>lookup.py</c>'s own <c>main</c> once per query inside one Python process, so the test starts Python once
    /// rather than once per query. Reads the queries from stdin as JSON; writes each run's exit code and output as JSON.
    /// </summary>
    private const string Driver = """
        import contextlib, importlib.util, io, json, sys, traceback
        sys.dont_write_bytecode = True
        path, k = sys.argv[1], sys.argv[2]
        spec = importlib.util.spec_from_file_location("lookup", path)
        lookup = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(lookup)
        runs = []
        for query in json.loads(sys.stdin.buffer.read().decode("utf-8")):
            out, err = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                try:
                    code = lookup.main([query, "-k", k, "--json"])
                except SystemExit as exc:
                    code = exc.code
                except Exception:
                    traceback.print_exc()
                    code = 1
            runs.append({"exit": code, "stdout": out.getvalue(), "stderr": err.getvalue()})
        sys.stdout.write(json.dumps(runs))
        """;

    /// <summary>The ids <c>lookup.py --json -k &lt;k&gt;</c> ranks for each query, in the queries' order.</summary>
    public static List<List<string>> Search((string File, string[] Args) python, string lookup, IReadOnlyList<string> queries, int k)
    {
        var (exit, output) = Run(python, ["-u", "-I", "-c", Driver, lookup, k.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            System.Text.Json.JsonSerializer.Serialize(queries));
        Assert.True(exit == 0, $"Running lookup.py exited {exit}: {output}");
        var runs = JsonNode.Parse(output)!.AsArray();
        Assert.Equal(queries.Count, runs.Count);
        return [.. queries.Zip(runs, (query, run) =>
        {
            var code = (int?)run!["exit"];
            Assert.True(code == 0, $"lookup.py exited {code} for '{query}': {run["stdout"]}{run["stderr"]}");
            var json = JsonNode.Parse((string)run["stdout"]!)!;
            Assert.Equal(1, (int)json["format"]!);
            return json["results"]!.AsArray().Select(r => (string)r!["id"]!).ToList();
        })];
    }

    private static (int Exit, string Output) Run((string File, string[] Args) python, IEnumerable<string> args, string? input = null)
    {
        var start = new ProcessStartInfo(python.File)
        {
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = input is null ? null : new System.Text.UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONUTF8"] = "1";
        foreach (var arg in python.Args.Concat(args))
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        // Written off this thread: a Python that never reads would otherwise block here, before the timeout below.
        var writing = Task.Run(() =>
        {
            if (input is null)
                return;
            try
            {
                process.StandardInput.Write(input);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Python ended without reading its input; the exit code and stderr below say why.
            }
        });
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            // The kill closes the pipes; the bound covers a process that escaped it and still holds one.
            Task.WaitAll([stdout, stderr], 10_000);
            static string Printed(Task<string> read) => read.IsCompletedSuccessfully ? read.Result : "(could not be read)";
            throw new TimeoutException($"{python.File} did not finish in 60 s.\nstdout: {Printed(stdout)}\nstderr: {Printed(stderr)}");
        }
        writing.Wait();
        return (process.ExitCode, process.ExitCode == 0 ? stdout.Result : stdout.Result + stderr.Result);
    }
}
