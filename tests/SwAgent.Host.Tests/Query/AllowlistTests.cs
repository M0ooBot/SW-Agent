using Basic.Reference.Assemblies;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// The allowlist walk (SPEC/01 §8.2, §13): members judged by their declaring type, implicitly
/// bound members seen, lambdas and local functions walked.
/// </summary>
public sealed class AllowlistTests
{
    [Fact]
    public void Every_allowlist_entry_names_a_real_type_or_member()
    {
        var compilation = CSharpCompilation.Create(
            "allowlist",
            references: [.. Net100.References.All, MetadataReference.CreateFromFile(typeof(Kit).Assembly.Location)]);
        var unresolved = QueryAllowlist.Default.Entries
            .Where(id => DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation) is not { } symbol
                || id.StartsWith("T:", StringComparison.Ordinal) != symbol is INamedTypeSymbol)
            .ToList();
        Assert.Empty(unresolved);
        Assert.NotEmpty(QueryAllowlist.Default.Entries);
    }

    [Fact]
    public void Allowlist_lines_must_be_documentation_ids()
    {
        Assert.Throws<FormatException>(() => QueryAllowlist.Parse("System.String"));
        Assert.Throws<FormatException>(() => QueryAllowlist.Parse("X:System.String"));
        Assert.Equal(["T:System.String", "M:System.Math.Abs(System.Int32)"], QueryAllowlist.Parse("# comment\r\n\r\nT:System.String\r\n  M:System.Math.Abs(System.Int32)  \n").Entries);
    }

    [Fact]
    public void The_DESIGN_11_1_example_compiles()
    {
        AssertCompiles("""
            // "Which open assemblies reference a part that no longer exists?"
            Read.OpenDocuments()
                .Where(d => d.Type == DocType.Assembly)
                .Select(d => new { d.Path, Missing = Read.References(d.Path).Where(r => !r.Exists).Select(r => r.Path) })
                .Where(x => x.Missing.Any())
            """);
    }

    [Fact]
    public void GetType_on_a_string_is_object_GetType_and_rejected()
    {
        Assert.Equal(["System.Object.GetType()"], RejectedNames("\"x\".GetType()"));
    }

    [Theory]
    [InlineData("from d in OpenDocuments() where d.Visible orderby d.Title select d.Title")]
    [InlineData("from d in OpenDocuments() let n = d.Title.Length group d by d.Type into g select new { g.Key, Count = g.Count() }")]
    [InlineData("from d in OpenDocuments() join f in FeatureTree(@\"C:\\a.sldprt\") on d.Title equals f.Name select (d.Title, f.Type)")]
    [InlineData("from a in new[] { 1, 2 } from b in new List<int> { 3 } select a * b")]
    public void A_LINQ_query_clause_is_allowed(string code)
    {
        AssertCompiles(code);
    }

    [Fact]
    public void A_query_clause_is_judged_by_the_methods_it_binds_to()
    {
        // No member is named in the source: the walk sees Queryable.Select through the clause.
        var names = RejectedNames("from x in new[] { 1 }.AsQueryable() select x + 1");
        Assert.Contains(names, n => n.StartsWith("System.Linq.Queryable.AsQueryable", StringComparison.Ordinal));
        Assert.Contains(names, n => n.StartsWith("System.Linq.Queryable.Select", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("var sum = 0;\nforeach (var i in new List<int> { 1, 2, 3 }) sum += i;\nreturn sum;", "6")]
    [InlineData("var sum = 0;\nforeach (var i in new[] { 1, 2, 3 }) sum += i;\nreturn sum;", "6")]
    [InlineData("var n = 0;\nforeach (var c in \"abc\") n++;\nreturn n;", "3")]
    [InlineData("var d = new Dictionary<string, int> { [\"a\"] = 1, [\"b\"] = 2 };\nvar s = 0;\nforeach (var kv in d) s += kv.Value;\nforeach (var k in d.Keys) s += k.Length;\nforeach (var v in d.Values) s += v;\nreturn s;", "8")]
    [InlineData("var s = 0;\nforeach (var i in new HashSet<int> { 4, 5 }) s += i;\nreturn s;", "9")]
    [InlineData("var s = 0;\nforeach (var i in Enumerable.Range(1, 4).Where(i => i % 2 == 0)) s += i;\nreturn s;", "6")]
    [InlineData("var s = \"\";\nforeach (var (k, v) in new Dictionary<string, int> { [\"a\"] = 1 }) s += k + v;\nreturn s;", "a1")]
    public void Foreach_over_an_allowed_type_is_allowed(string code, string expected)
    {
        Assert.Equal(expected, Run(code));
    }

    [Fact]
    public void Foreach_over_a_Kit_Read_result_is_allowed()
    {
        AssertCompiles("""
            var names = new List<string>();
            foreach (var d in Read.OpenDocuments())
                names.Add(d.Title);
            foreach (var f in FeatureTree(@"C:\a.sldprt"))
                names.Add(f.Name);
            return names;
            """);
    }

    [Fact]
    public void Foreach_is_judged_by_its_enumerator_members()
    {
        // String.EnumerateRunes is allowed (String is), its enumerator type is not.
        var names = RejectedNames("var n = 0;\nforeach (var r in \"ab\".EnumerateRunes()) n++;\nreturn n;");
        Assert.Contains("System.Text.StringRuneEnumerator.GetEnumerator()", names);
    }

    [Fact]
    public void GroupBy_reading_Key_is_allowed()
    {
        AssertCompiles("OpenDocuments().GroupBy(d => d.Type).Select(g => new { g.Key, Count = g.Count(), First = g.First().Title })");
        Assert.Equal("[{ Key = True, N = 2 }, { Key = False, N = 1 }]", Run("new[] { 2, 3, 4 }.GroupBy(i => i % 2 == 0).Select(g => new { g.Key, N = g.Count() })"));
    }

    [Fact]
    public void A_lambda_calling_a_disallowed_member_is_rejected()
    {
        Assert.Equal(
            ["System.IO.File.Exists(System.String)"],
            RejectedNames("Enumerable.Range(0, 3).Select(i => System.IO.File.Exists(@\"C:\\x\" + i))"));
    }

    [Fact]
    public void A_local_function_is_walked()
    {
        Assert.Equal(
            ["System.Environment.GetEnvironmentVariable(System.String)"],
            RejectedNames("string? Get(string name) => Environment.GetEnvironmentVariable(name);\nreturn Get(\"PATH\");"));
    }

    [Fact]
    public void A_method_group_is_judged_where_it_is_converted()
    {
        Assert.Equal(["System.IO.File.Exists(System.String)"], RejectedNames("new[] { \"a\" }.Select(System.IO.File.Exists)"));
        Assert.Equal("[1, 2]", Run("new[] { \"1\", \"2\" }.Select(int.Parse)"));
    }

    [Fact]
    public void A_collection_initializers_Add_is_judged()
    {
        var names = RejectedNames("new System.Collections.Generic.SortedSet<int>\n{\n    1,\n}");
        Assert.Contains("new System.Collections.Generic.SortedSet<T>()", names);
        Assert.Contains("System.Collections.Generic.SortedSet<T>.Add(T)", names);
    }

    [Theory]
    // Excluded by name in DESIGN.md §11.1; each fails on the member it reaches.
    [InlineData("new[] { 1 }.AsParallel().Sum()", "System.Linq.ParallelEnumerable.AsParallel")]
    [InlineData("System.Threading.Tasks.Task.Run(() => 1).Result", "System.Threading.Tasks.Task.Run")]
    [InlineData("System.Threading.Thread.Sleep(1);\nreturn 0;", "System.Threading.Thread.Sleep")]
    [InlineData("new System.Threading.Thread(() => { })", "new System.Threading.Thread")]
    [InlineData("System.Diagnostics.Process.Start(\"notepad.exe\")", "System.Diagnostics.Process.Start")]
    [InlineData("System.IO.File.ReadAllText(@\"C:\\x.txt\")", "System.IO.File.ReadAllText")]
    [InlineData("System.IO.Directory.GetFiles(@\"C:\\\")", "System.IO.Directory.GetFiles")]
    [InlineData("Environment.Exit(1);\nreturn 0;", "System.Environment.Exit")]
    [InlineData("Activator.CreateInstance<List<int>>()", "System.Activator.CreateInstance")]
    [InlineData("\"x\".GetType().Assembly", "System.Object.GetType()")]
    [InlineData("AppDomain.CurrentDomain", "System.AppDomain.CurrentDomain")]
    [InlineData("System.Runtime.InteropServices.Marshal.AllocHGlobal(8)", "System.Runtime.InteropServices.Marshal.AllocHGlobal")]
    [InlineData("GC.Collect();\nreturn 0;", "System.GC.Collect()")]
    [InlineData("System.Text.RegularExpressions.Regex.CacheSize = 0;\nreturn 0;", "System.Text.RegularExpressions.Regex.CacheSize")]
    [InlineData("System.Text.RegularExpressions.Regex.IsMatch(\"a\", \"a\", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromHours(1))", "System.Text.RegularExpressions.Regex.IsMatch(System.String, System.String, System.Text.RegularExpressions.RegexOptions, System.TimeSpan)")]
    [InlineData("Action a = () => { };\nreturn a.DynamicInvoke();", "System.Delegate.DynamicInvoke")]
    [InlineData("Read.OpenDocuments().AsQueryable()", "System.Linq.Queryable.AsQueryable")]
    [InlineData("CallerContext.Windows", "SwAgent.CallerContext.Windows")]
    [InlineData("new System.Net.Http.HttpClient()", "new System.Net.Http.HttpClient()")]
    public void A_member_outside_the_allowlist_is_rejected_by_name(string code, string expectedName)
    {
        var names = RejectedNames(code);
        Assert.Contains(names, n => n.StartsWith(expectedName, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("((object)1).ToString()", "1")]
    [InlineData("$\"{1}:{\"a\"}:{2.5m}\"", "1:a:2.5")]
    [InlineData("Func<int, int> f = x => x + 1;\nreturn f(2);", "3")]
    [InlineData("var t = (Name: \"a\", N: 1);\nreturn t.Name + t.N + t.Item2;", "a11")]
    [InlineData("var (a, b) = (1, 2);\nreturn a + b;", "3")]
    [InlineData("new List<int> { 1, 2, 3 }[^1]", "3")]
    [InlineData("\"abcdef\"[1..3]", "bc")]
    [InlineData("\"a\" == \"b\"", "False")]
    [InlineData("1.5m + 2m", "3.5")]
    [InlineData("int? x = null;\nreturn (x ?? 3) + (x.HasValue ? 1 : 0);", "3")]
    [InlineData("object o = 4;\nreturn o is int i && i > 3;", "True")]
    [InlineData("new[] { 1, 2, 3 } is [1, .., 3]", "True")]
    [InlineData("new[] { \"A\", \"a\" }.Distinct(StringComparer.OrdinalIgnoreCase).Count()", "1")]
    [InlineData("new Dictionary<string, int> { [\"a\"] = 1 }.GetValueOrDefault(\"b\", 7)", "7")]
    [InlineData("Math.Max(2, Math.Abs(-3))", "3")]
    [InlineData("DocType.Assembly.ToString()", "Assembly")]
    [InlineData("new ConfigInfo(\"a\", true, null) with { Name = \"b\" }", "ConfigInfo { Name = b, IsActive = True, Parent =  }")]
    [InlineData("var d = new DocInfo(null, \"t\", DocType.Part, true, false, null, false);\nvar (_, title, type, _, _, _, _) = d;\nreturn title + type;", "tPart")]
    [InlineData("SwPath p = @\"C:\\Work\\bracket.SLDPRT\";\nreturn p.Name + \"|\" + (string)p;", @"bracket.SLDPRT|C:\Work\bracket.SLDPRT")]
    [InlineData("System.Text.RegularExpressions.Regex.Matches(\"a1b22\", @\"\\d+\").Select(m => m.Value)", "[1, 22]")]
    [InlineData("var s = 0;\nforeach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(\"a1b2\", @\"\\d\")) s += int.Parse(m.Value);\nreturn s;", "3")]
    [InlineData("new System.Text.RegularExpressions.Regex(\"(?<n>b+)\").Match(\"abbc\").Groups[\"n\"].Value", "bb")]
    [InlineData("new[] { 1, 2 }.ToLookup(i => i % 2)[0].Count()", "1")]
    [InlineData("new[] { 1, 2, 3 }.Contains(2)", "True")]
    [InlineData("var l = new List<string>();\ntry { l.Add(\"x\".Substring(5)); } catch (Exception e) { l.Add(e.Message.Length > 0 ? \"caught\" : \"\"); }\nreturn l;", "[caught]")]
    public void Ordinary_query_code_is_allowed(string code, string expected)
    {
        Assert.Equal(expected, Run(code));
    }
}
