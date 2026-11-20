using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwAgent.Host.Query;
using Xunit;
using static SwAgent.Host.Tests.Query.Queries;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// The JSON result walker (SPEC/01 §7.1, §8.2 'Run'; DESIGN.md §10.1, §11.1): what each kind of
/// value becomes, in a deterministic order; the limits (depth, cycles, size) and unsupported values
/// as clear errors naming where they are; cancellation; and that nothing it returns keeps a
/// query's collectible context alive.
/// </summary>
public sealed class QueryResultWalkerTests
{
    private static readonly CallerContext Ubuntu = CallerContext.Wsl("Ubuntu");

    [Theory]
    [InlineData(null, "null")]
    [InlineData(true, "true")]
    [InlineData(42, "42")]
    [InlineData(42L, "42")]
    [InlineData((byte)7, "7")]
    [InlineData(ulong.MaxValue, "18446744073709551615")]
    [InlineData(1.5, "1.5")]
    [InlineData(double.NaN, "\"NaN\"")]
    [InlineData(double.PositiveInfinity, "\"Infinity\"")]
    [InlineData(float.NegativeInfinity, "\"-Infinity\"")]
    [InlineData('x', "\"x\"")]
    [InlineData("plain text", "\"plain text\"")]
    [InlineData(DocType.Assembly, "\"Assembly\"")]
    public void Scalars_are_json_scalars(object? value, string json) => Assert.Equal(json, Json(value));

    [Fact]
    public void Text_with_quotes_round_trips()
    {
        const string text = "a \"quoted\" text\nwith a line";
        Assert.Equal(text, JsonNode.Parse(Json(text))!.GetValue<string>());
    }

    [Fact]
    public void Decimals_indices_and_ranges_keep_their_meaning()
    {
        Assert.Equal("12.50", Json(12.50m));
        Assert.Equal("\"^1\"", Json(^1));
        Assert.Equal("\"1..3\"", Json(1..3));
        Assert.Equal("170141183460469231731687303715884105727", Json(Int128.MaxValue));
    }

    [Fact]
    public void A_string_is_text_not_a_sequence_of_characters()
    {
        string[] words = ["ab", "cd"];
        Assert.Equal("[\"ab\",\"cd\"]", Json(words));
    }

    [Fact]
    public void A_path_is_rendered_for_the_caller()
    {
        SwPath path = @"C:\Work\a.sldprt";
        Assert.Equal("\"/mnt/c/Work/a.sldprt\"", Json(path, Ubuntu));
        Assert.Equal(@"C:\Work\a.sldprt", JsonNode.Parse(Json(path))!.GetValue<string>());
    }

    [Fact]
    public void Kit_records_are_objects_in_declaration_order_with_paths_for_the_caller()
    {
        SwPath path = @"C:\Work\a.sldasm";
        var doc = new DocInfo(path, "a", DocType.Assembly, Visible: true, Dirty: false, ActiveConfiguration: null, IsActive: true);

        Assert.Equal(
            """{"Path":"/mnt/c/Work/a.sldasm","Title":"a","Type":"Assembly","Visible":true,"Dirty":false,"ActiveConfiguration":null,"IsActive":true}""",
            Json(doc, Ubuntu));
        Assert.Equal("""{"Name":"Boss","Type":"Extrusion","Suppressed":false,"ErrorCode":0,"Depth":1}""", Json(new FeatureInfo("Boss", "Extrusion", false, 0, 1)));
    }

    [Fact]
    public void Whole_part_measurements_return_named_values_with_paths_for_the_caller()
    {
        SwPath path = @"C:\Work\part.sldprt";
        var mass = new MassPropertiesInfo(path, "Default", 0.25, 0.001, new PointMetres(0.1, 0.2, 0.3));
        var box = new BoundingBoxInfo(path, "Default", new PointMetres(0, 0, 0), new PointMetres(1, 2, 3), Approximate: true);

        var json = JsonNode.Parse(Json(new { mass, box }, Ubuntu))!;
        Assert.Equal("/mnt/c/Work/part.sldprt", json["mass"]!["Path"]!.GetValue<string>());
        Assert.Equal("Default", json["mass"]!["Configuration"]!.GetValue<string>());
        Assert.Equal(0.25, json["mass"]!["MassKg"]!.GetValue<double>());
        Assert.Equal(0.001, json["mass"]!["VolumeM3"]!.GetValue<double>());
        Assert.Equal(0.3, json["mass"]!["CenterOfMassMetres"]!["Z"]!.GetValue<double>());
        Assert.Equal(0, json["box"]!["MinMetres"]!["X"]!.GetValue<double>());
        Assert.Equal(2, json["box"]!["MaxMetres"]!["Y"]!.GetValue<double>());
        Assert.True(json["box"]!["Approximate"]!.GetValue<bool>());
    }

    [Fact]
    public void Anonymous_objects_keep_their_property_order_and_nest()
    {
        var value = new { Zeta = 1, Alpha = new { B = "b", A = new[] { 1, 2 } }, Middle = (string?)null };
        Assert.Equal("""{"Zeta":1,"Alpha":{"B":"b","A":[1,2]},"Middle":null}""", Json(value));
    }

    [Fact]
    public void Tuples_are_arrays_in_element_order_even_past_seven_elements()
    {
        Assert.Equal("""[1,"two",true]""", Json((1, "two", true)));
        Assert.Equal("[1,2,3,4,5,6,7,8,9]", Json((1, 2, 3, 4, 5, 6, 7, 8, 9)));
        Assert.Equal("""[[1,"a"],[2,"b"]]""", Json(new List<(int, string)> { (1, "a"), (2, "b") }));
    }

    [Fact]
    public void Dictionaries_with_scalar_keys_are_objects_in_their_own_order()
    {
        Assert.Equal("""{"b":2,"a":1}""", Json(new Dictionary<string, int> { ["b"] = 2, ["a"] = 1 }));
        Assert.Equal("""{"3":"x","1":"y"}""", Json(new Dictionary<int, string> { [3] = "x", [1] = "y" }));
        Assert.Equal("""{"Part":1,"Drawing":0}""", Json(new Dictionary<DocType, int> { [DocType.Part] = 1, [DocType.Drawing] = 0 }));
        SwPath key = @"C:\Work\a.sldprt";
        Assert.Equal("""{"/mnt/c/Work/a.sldprt":true}""", Json(new Dictionary<SwPath, bool> { [key] = true }, Ubuntu));
    }

    [Fact]
    public void Dictionaries_whose_keys_are_not_names_are_lists_of_pairs()
    {
        Assert.Equal("""[{"Key":[1,"a"],"Value":true}]""", Json(new Dictionary<(int, string), bool> { [(1, "a")] = true }));
        // Two keys that read the same as text: a list of pairs, so neither is lost.
        Assert.Equal("""[{"Key":1,"Value":"number"},{"Key":"1","Value":"text"}]""", Json(new Dictionary<object, string> { [1] = "number", ["1"] = "text" }));
    }

    [Fact]
    public void Groupings_keep_their_key_and_pairs_are_objects()
    {
        string[] words = ["ab", "ac", "b"];
        Assert.Equal("""[{"Key":"a","Items":["ab","ac"]},{"Key":"b","Items":["b"]}]""", Json(words.GroupBy(s => s[0])));
        Assert.Equal("""[{"Key":1,"Items":["b"]},{"Key":2,"Items":["ab","ac"]}]""", Json(words.OrderBy(s => s.Length).ToLookup(s => s.Length)));
        Assert.Equal("""{"Key":"k","Value":3}""", Json(new KeyValuePair<string, int>("k", 3)));
    }

    [Fact]
    public void Regex_matches_are_their_text()
    {
        Assert.Equal("""["1","22"]""", Json(Regex.Matches("a1 b22", @"\d+")));
        Assert.Equal("\"b22\"", Json(Regex.Match("a1 b22", @"b\d+")));
    }

    [Fact]
    public void A_lazy_sequence_is_enumerated_once_and_disposed()
    {
        var log = new List<string>();
        Assert.Equal("[0,1,2]", Json(Counted(3, log)));
        Assert.Equal(["start", "end"], log);
    }

    [Fact]
    public void The_same_value_gives_the_same_json() =>
        Assert.Equal(Json(Sample()), Json(Sample()));

    [Fact]
    public void A_value_that_contains_itself_is_refused_naming_where()
    {
        var list = new List<object> { 1 };
        list.Add(new { Inner = list });

        var ex = Assert.Throws<QueryValueException>(() => Walk(list));

        Assert.Equal("The query's value cannot be returned: value[1].Inner contains itself (it is one of the values it is inside); return a value without the cycle.", ex.Message);
    }

    [Fact]
    public void A_value_seen_twice_but_not_inside_itself_is_written_twice()
    {
        var shared = new[] { 1 };
        Assert.Equal("[[1],[1]]", Json(new[] { shared, shared }));
    }

    [Fact]
    public void A_value_nested_past_the_depth_limit_is_refused()
    {
        object value = 1;
        for (var i = 0; i < 40; i++)
            value = new[] { value };

        var ex = Assert.Throws<QueryValueException>(() => Walk(value));

        Assert.Contains("nested more than 32 levels deep", ex.Message, StringComparison.Ordinal);
        Assert.StartsWith("The query's value cannot be returned: value[0][0]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_past_the_size_limit_is_refused_even_when_endless()
    {
        var ex = Assert.Throws<QueryValueException>(() => Walk(Enumerable.Repeat("text", int.MaxValue), limits: new QueryResultLimits(MaxCharacters: 10_000)));
        Assert.Contains("larger than about 10,000 characters of JSON", ex.Message, StringComparison.Ordinal);

        var exponential = new List<object> { 1 };
        for (var i = 0; i < 40; i++)
            exponential = [exponential, exponential]; // 2^40 leaves, not a cycle
        Assert.Throws<QueryValueException>(() => Walk(exponential, limits: new QueryResultLimits(MaxDepth: 64)));
    }

    [Theory]
    [InlineData("function", "is a function")]
    [InlineData("exception", "return its Message instead")]
    [InlineData("regex", "is a System.Text.RegularExpressions.Regex, which cannot be returned as JSON")]
    [InlineData("object", "is a System.Object, which cannot be returned as JSON")]
    public void Values_that_are_not_data_are_refused_with_what_to_return_instead(string kind, string expected)
    {
        object value = kind switch
        {
            "function" => new Func<int>(() => 1),
            "exception" => new InvalidOperationException("x"),
            "regex" => new Regex("x"),
            _ => new object(),
        };

        var ex = Assert.Throws<QueryValueException>(() => Walk(new { Item = value }));

        Assert.StartsWith("The query's value cannot be returned: value.Item is", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Kit_types_other_than_the_read_records_are_refused()
    {
        var ex = Assert.Throws<QueryValueException>(() => Walk(new { Caller = CallerContext.Windows }));
        Assert.Contains("value.Caller is a SwAgent.CallerContext", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Cancellation_is_seen_at_the_first_value()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => Walk(1, cancel: cancel.Token));
    }

    [Fact]
    public void Cancellation_stops_the_walk()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => Walk(Enumerable.Range(0, 10_000), cancel: cancel.Token));
    }

    [Fact]
    public void A_compiled_querys_value_walks_and_its_context_still_unloads()
    {
        var reference = WalkCompiledQuery();
        Assert.True(IsCollected(reference), "the query's load context was not collected: something the walker returned refers to it");
    }

    [Fact]
    public void The_design_example_walks_from_a_compiled_query()
    {
        // DESIGN.md §11.1's example, over constants in place of Kit.Read.
        using var result = Compile("""
            var docs = new[] { new DocInfo((SwPath)@"C:\Work\a.SLDASM", "a", DocType.Assembly, true, false, "Default", true) };
            return docs
                .Where(d => d.Type == DocType.Assembly)
                .Select(d => new { d.Path, Missing = new[] { new RefInfo((SwPath)@"C:\Work\gone.SLDPRT", DocType.Part, false) }.Where(r => !r.Exists).Select(r => r.Path) })
                .Where(x => x.Missing.Any());
            """);
        Assert.True(result.Succeeded, result.Error?.Message);
        var runtime = new FakeKitRuntime(caller: Ubuntu);

        var json = result.Query.Execute(runtime, value => QueryResultWalker.ToJson(value, runtime.Caller, runtime.Cancel)!.ToJsonString());

        Assert.Equal("""[{"Path":"/mnt/c/Work/a.SLDASM","Missing":["/mnt/c/Work/gone.SLDPRT"]}]""", json);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Context, JsonNode? Node) WalkCompiledQueryInner()
    {
        var result = Compile("""Enumerable.Range(0, 3).Select(i => new { I = i, Pair = (i, "x"), Map = new Dictionary<string, int> { ["k"] = i } }).GroupBy(x => x.I % 2)""");
        Assert.True(result.Succeeded, result.Error?.Message);
        var reference = result.Query.ContextReference();
        var runtime = new FakeKitRuntime();
        var node = result.Query.Execute(runtime, value => QueryResultWalker.ToJson(value, runtime.Caller, runtime.Cancel));
        result.Dispose();
        return (reference, node);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference WalkCompiledQuery()
    {
        var (reference, node) = WalkCompiledQueryInner();
        Assert.Equal("""[{"Key":0,"Items":[{"I":0,"Pair":[0,"x"],"Map":{"k":0}},{"I":2,"Pair":[2,"x"],"Map":{"k":2}}]},{"Key":1,"Items":[{"I":1,"Pair":[1,"x"],"Map":{"k":1}}]}]""", node!.ToJsonString());
        Kept = node; // held past the unload: it must not hold the context
        return reference;
    }

    private static JsonNode? Kept { get; set; }

    private static object Sample() => new
    {
        Docs = new[] { new ConfigInfo("Default", true, null), new ConfigInfo("Short", false, "Default") },
        Counts = new Dictionary<string, int> { ["z"] = 1, ["a"] = 2 },
        Pair = (1, "x"),
    };

    private static IEnumerable<int> Counted(int count, List<string> log)
    {
        log.Add("start");
        try
        {
            for (var i = 0; i < count; i++)
                yield return i;
        }
        finally
        {
            log.Add("end");
        }
    }

    private static JsonNode? Walk(object? value, CallerContext? caller = null, QueryResultLimits? limits = null, CancellationToken? cancel = null) =>
        QueryResultWalker.ToJson(value, caller ?? CallerContext.Windows, cancel ?? TestContext.Current.CancellationToken, limits);

    private static string Json(object? value, CallerContext? caller = null) => Walk(value, caller)?.ToJsonString() ?? "null";
}
