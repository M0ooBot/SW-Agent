using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary><c>Read.Model</c> and <c>Kit.Docs.ReadModel</c>: one bounded pass over a model (SPEC/12).</summary>
public sealed class KitModelTests : IDisposable
{
    private const string Part = @"C:\Work\gear.sldprt";
    private const string Assembly = @"C:\Work\box.sldasm";
    private static readonly bool[] NotSuppressed = [false];
    private readonly string _folder = Directory.CreateTempSubdirectory("SwAgentKitModel").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_part_is_read_with_the_active_configurations_values_and_each_dimension_once()
    {
        var read = Run($"Read.Model(@\"{Part}\")", PartModel(Part));

        Assert.Equal(["Sketch1", "Boss-Extrude1"], Names(read, "Features"));
        Assert.Equal(["D1@Sketch1@gear.Part", "D1@Boss-Extrude1@gear.Part"], Names(read, "Dimensions"));
        Assert.Equal(["Sketch1", "Boss-Extrude1"], Column<string>(read, "Dimensions", "Feature"));
        Assert.Equal([0.01, 0.03], Column<double>(read, "Dimensions", "Value"));
        Assert.Equal(["length", "length"], Column<string>(read, "Dimensions", "Kind"));
        Assert.Equal(2, read["TotalDimensions"]!.GetValue<int>());
        var body = Assert.Single(read["Bodies"]!.AsArray())!;
        Assert.Equal("Boss-Extrude1", body["Name"]!.GetValue<string>());
        Assert.True(body["Solid"]!.GetValue<bool>());
        Assert.Equal(6, body["FaceCount"]!.GetValue<int>());
        Assert.Equal(0.03, body["MaxMetres"]!["Z"]!.GetValue<double>());
        Assert.Empty(read["Components"]!.AsArray());
        Assert.False(read["Truncated"]!.GetValue<bool>());
        Assert.Empty(read["PartialTotals"]!.AsArray());
    }

    [Theory]
    [InlineData(0.0, 1, 0.0)]
    [InlineData(0.0, 2, null)]
    [InlineData(0.5, 2, 0.5)]
    [InlineData(double.NaN, 1, null)]
    public void A_value_that_cannot_be_trusted_is_unknown(double given, int configurations, double? expected)
    {
        var feature = Node("Boss", "Extrusion", null, [Shown("D1@Boss@gear.Part", given, swDimensionParamType_e.swDimensionParamTypeDoubleAngular)]);

        var row = Run($"Read.Model(@\"{Part}\", ModelParts.Dimensions)", Doc(Part, feature, configurations: configurations))["Dimensions"]![0]!;

        Assert.Equal(expected, row["Value"]?.GetValue<double>());
        Assert.Equal("angle", row["Kind"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("extrude", "D1@Boss-Extrude1@gear.Part")]
    [InlineData("D1@Sketch1", "D1@Sketch1@gear.Part")]
    [InlineData("gear", null)]
    public void A_filter_matches_a_dimension_without_its_document(string filter, string? expected)
    {
        // The stand-in answers no suppression, error or body member here, so a call to one would throw.
        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Dimensions, \"{filter}\")", PartModel(Part, details: false));

        Assert.Equal(expected is null ? [] : [expected], Names(read, "Dimensions"));
        Assert.Empty(read["Features"]!.AsArray());
        Assert.Empty(read["Bodies"]!.AsArray());
    }

    [Fact]
    public void Mate_dimensions_are_read_from_sub_features()
    {
        var distance = Shown("D1@Distance1@box.Assembly", 0.02);
        var angle = Shown("D1@Angle1@box.Assembly", 1.5, swDimensionParamType_e.swDimensionParamTypeDoubleAngular);
        var second = Node("Angle1", "MateAngle", null, [angle], sibling: true);
        var first = Node("Distance1", "MateDistanceDim", second, [distance], sibling: true);
        var mates = Node("Mates", "MateGroup", null, [distance], child: first);

        var read = Run($"Read.Model(@\"{Assembly}\", ModelParts.Dimensions)", Doc(Assembly, mates, type: 2));

        Assert.Equal(["D1@Distance1@box.Assembly", "D1@Angle1@box.Assembly"], Names(read, "Dimensions"));
        Assert.Equal(["Mates", "Angle1"], Column<string>(read, "Dimensions", "Feature"));
        Assert.Equal([0.02, 1.5], Column<double>(read, "Dimensions", "Value"));
    }

    [Theory]
    [InlineData("Extrusion", false)]
    [InlineData("Reference", true)]
    public void A_sub_feature_already_read_at_top_level_is_not_read_again_unless_it_is_a_components(string parentType, bool readAgain)
    {
        var sketch = Shown("D1@Sketch1@gear.Part", 0.01);
        var reads = 0;
        var again = StandIn.Create<Feature>(
            ("get_Name", _ => "Sketch1"),
            ("GetFirstDisplayDimension", _ =>
            {
                reads++;
                return readAgain ? Shown("D1@Sketch1@pin.Part", 0.5) : sketch;
            }),
            ("GetNextDisplayDimension", _ => null),
            ("GetFirstSubFeature", _ => null),
            ("GetNextSubFeature", _ => null));
        var consumer = Node("Boss", parentType, null, [sketch], child: again);
        var first = Node("Sketch1", "ProfileFeature", consumer, [sketch]);

        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Dimensions)", Doc(Part, first));

        Assert.Equal(readAgain ? 1 : 0, reads);
        Assert.Equal(readAgain ? ["Sketch1", "Sketch1"] : ["Sketch1"], Column<string>(read, "Dimensions", "Feature"));
    }

    [Fact]
    public void A_component_below_another_feature_keeps_its_sub_features()
    {
        var own = Shown("D1@Sketch1@box.Assembly", 0.01);
        var theirs = Shown("D1@Sketch1@pin.Part", 0.5);
        var sketch = Node("Sketch1", "ProfileFeature", null, [theirs], sibling: true);
        var component = Node("pin-2", "Reference", null, [], child: sketch, sibling: true);
        var pattern = Node("LocalLPattern1", "LocalLPattern", null, [], child: component);
        var first = Node("Sketch1", "ProfileFeature", pattern, [own]);

        var read = Run($"Read.Model(@\"{Assembly}\", ModelParts.Dimensions)", Doc(Assembly, first, type: 2));

        Assert.Equal(["D1@Sketch1@box.Assembly", "D1@Sketch1@pin.Part"], Names(read, "Dimensions"));
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(501, true)]
    public void Features_are_cut_at_the_limit_and_the_walk_stops_there(int count, bool cut)
    {
        Feature? next = cut ? StandIn.Create<Feature>() : null; // any call on the 502nd would throw
        for (var i = count; i > 0; i--)
            next = Node($"F{i}", "Extrusion", next, [], details: i <= 500);

        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Features)", Doc(Part, next!));

        Assert.Equal(500, read["Features"]!.AsArray().Count);
        Assert.Equal("F500", read["Features"]![499]!["Name"]!.GetValue<string>());
        Assert.Equal(count, read["TotalFeatures"]!.GetValue<int>());
        Assert.Equal(cut, read["Truncated"]!.GetValue<bool>());
        Assert.Equal(cut ? ["Features"] : [], Strings(read, "PartialTotals"));
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(600, true)]
    public void Dimensions_are_cut_at_the_limit(int count, bool cut)
    {
        var shown = Enumerable.Range(1, count).Select(i => Shown($"D{i}@Sketch1@gear.Part", i)).ToArray();

        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Dimensions)", Doc(Part, Node("Sketch1", "ProfileFeature", null, shown)));

        Assert.Equal(500, read["Dimensions"]!.AsArray().Count);
        Assert.Equal(cut ? 501 : 500, read["TotalDimensions"]!.GetValue<int>());
        Assert.Equal(cut, read["Truncated"]!.GetValue<bool>());
        Assert.Equal(cut ? ["Dimensions"] : [], Strings(read, "PartialTotals"));
    }

    [Theory]
    [InlineData(null, 150, false)]
    [InlineData("body", 101, true)]
    public void Bodies_are_cut_at_the_limit(string? filter, int total, bool partial)
    {
        var bodies = Enumerable.Range(1, 150).Select(i => (object)(i <= 100 || (filter is not null && i == 101)
            ? Solid($"body{i}")
            : StandIn.Create<Body2>())).ToArray(); // a row that is only counted costs no call

        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Bodies, {(filter is null ? "null" : "\"body\"")})", Doc(Part, null, bodies: bodies));

        Assert.Equal(100, read["Bodies"]!.AsArray().Count);
        Assert.Equal(total, read["TotalBodies"]!.GetValue<int>());
        Assert.True(read["Truncated"]!.GetValue<bool>());
        Assert.Equal(partial ? ["Bodies"] : [], Strings(read, "PartialTotals"));
    }

    [Theory]
    [InlineData(null, 501, false)]
    [InlineData("\"pin\"", 501, true)]
    [InlineData("\"pin-7>\"", 1, false)]
    public void Components_are_cut_at_the_limit(string? filter, int total, bool partial)
    {
        var components = Enumerable.Range(1, 501).Select(i => (object)Component($"pin-{i}>")).ToArray();

        var read = Run($"Read.Model(@\"{Assembly}\", ModelParts.Components, {filter ?? "null"})", AssemblyDocument(components));

        Assert.Equal(total, read["TotalComponents"]!.GetValue<int>());
        Assert.Equal(Math.Min(total, 500), read["Components"]!.AsArray().Count);
        Assert.Equal(total > 500, read["Truncated"]!.GetValue<bool>());
        Assert.Equal(partial ? ["Components"] : [], Strings(read, "PartialTotals"));
    }

    [Fact]
    public void Components_keep_their_suppression_state_and_an_odd_path_fails_only_its_own_path()
    {
        object[] components =
        [
            Component("a-1", 0), Component("b-1", 1), Component("c-1", 2), Component("d-1", 3), Component("e-1", 4),
            Component("f-1", 3, "odd.sldprt"),
        ];

        var read = Run($"Read.Model(@\"{Assembly}\", ModelParts.Components)", AssemblyDocument(components));

        Assert.Equal(["suppressed", "lightweight", "fullyResolved", "resolved", "fullyLightweight", "resolved"],
            Column<string>(read, "Components", "Suppression"));
        var odd = read["Components"]![5]!;
        Assert.Null(odd["Path"]);
        Assert.Equal("odd.sldprt", odd["UnreadablePath"]!.GetValue<string>());
        Assert.Null(read["Components"]![0]!["UnreadablePath"]);
    }

    [Fact]
    public void A_model_in_hand_is_read_though_it_was_never_saved()
    {
        var read = InJob(new StandInRuntime(StandIn.Create<ISldWorks>()), () => Kit.Docs.ReadModel(PartModel("")));

        Assert.Null(read.Path);
        Assert.Equal(2, read.TotalFeatures);
        Assert.Equal(2, read.TotalDimensions);
    }

    [Fact]
    public void A_scoped_job_reads_a_model_in_its_scope_and_refuses_any_other()
    {
        var inside = PartModel(Part);
        var outside = PartModel(@"C:\Work\other.sldprt");
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { inside, outside }));
        var findings = new List<VerifiedReadFinding>();
        var ui = new UiDocumentScope(); // unused by these reads, and disposable only on an STA
        var models = new Dictionary<string, ModelDoc2>(StringComparer.OrdinalIgnoreCase) { [Part] = inside };
        using var runtime = new VerifiedScriptRuntime(app, 1, CallerContext.Windows,
            new VerifiedReadContext(models, models, new Dictionary<string, string>(), null!, findings.Add, ui, null!),
            findings.Add, TestContext.Current.CancellationToken);

        Assert.Equal(2, InJob(runtime, () => Kit.Docs.ReadModel(inside)).TotalFeatures);
        Assert.Throws<InvalidOperationException>(() => InJob(runtime, () => Kit.Docs.ReadModel(outside)));
        Assert.Throws<InvalidOperationException>(() => InJob(runtime, () => Kit.Docs.ReadModel(PartModel(""))));
        Assert.All(findings, finding => Assert.Equal("kitScopeRefused", finding.Kind));
        Assert.Single(findings);
    }

    [Fact]
    public void An_agent_v1_snippet_reads_its_document_and_open_targets_but_opening_a_file_fails_the_write()
    {
        var target = PartModel(Part);
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { target }));
        var runtime = new AgentWriteAct.Runtime(app, CallerContext.Windows, TestContext.Current.CancellationToken);
        var closed = Path.Combine(_folder, "closed.sldprt");
        File.WriteAllText(closed, "");

        Assert.Equal(2, InJob(runtime, () => Kit.Docs.ReadModel(target)).TotalFeatures);
        Assert.Equal(2, InJob(runtime, () => Kit.Read.Model(SwPath.From(Part, CallerContext.Windows))).TotalFeatures);
        Assert.False(runtime.Denied);
        Assert.Throws<IOException>(() => InJob(runtime, () => Kit.Read.Model(SwPath.From(closed, CallerContext.Windows))));
        Assert.True(runtime.Denied);
    }

    private static T InJob<T>(IKitRuntime runtime, Func<T> read)
    {
        using var compiled = Queries.Compile("0");
        Assert.True(compiled.Succeeded, compiled.Error?.Message);
        return compiled.Query.Execute(runtime, _ => read());
    }

    private static JsonNode Run(string code, object doc)
    {
        var runtime = new StandInRuntime(StandIn.Create<ISldWorks>(("GetDocuments", _ => new[] { doc })));
        using var compiled = Queries.Compile(code);
        Assert.True(compiled.Succeeded, compiled.Error?.Message);
        return compiled.Query.Execute(runtime, result =>
            QueryResultWalker.ToJson(result, runtime.Caller, TestContext.Current.CancellationToken))!;
    }

    private static string[] Names(JsonNode read, string list) => Column<string>(read, list, "Name");

    private static T[] Column<T>(JsonNode read, string list, string column) =>
        [.. read[list]!.AsArray().Select(row => row![column]!.GetValue<T>())];

    private static string[] Strings(JsonNode read, string list) => [.. read[list]!.AsArray().Select(item => item!.GetValue<string>())];

    private static IPartModel PartModel(string path, bool details = true)
    {
        var sketch = Shown("D1@Sketch1@gear.Part", 0.01);
        var depth = Shown("D1@Boss-Extrude1@gear.Part", 0.03);
        var extrude = Node("Boss-Extrude1", "Extrusion", null, [sketch, depth], details: details);
        var first = Node("Sketch1", "ProfileFeature", extrude, [sketch], details: details);
        return Doc(path, first, bodies: [Solid("Boss-Extrude1")]);
    }

    private static IPartModel Doc(string path, Feature? first, int type = 1, int configurations = 1, object[]? bodies = null)
    {
        (string, Func<object?[], object?>)[] answers =
        [
            ("GetPathName", _ => path),
            ("GetTitle", _ => "gear"),
            ("GetType", _ => type),
            ("get_Visible", _ => true),
            ("get_ConfigurationManager", _ => null),
            ("GetConfigurationCount", _ => configurations),
            ("FirstFeature", _ => first),
            ("GetBodies2", _ => bodies ?? []),
        ];
        return StandIn.Create<IPartModel>(answers);
    }

    private static IAssemblyModel AssemblyDocument(object[] components) => StandIn.Create<IAssemblyModel>(
        ("GetPathName", _ => Assembly),
        ("GetTitle", _ => "box.sldasm"),
        ("GetType", _ => 2),
        ("get_Visible", _ => true),
        ("get_ConfigurationManager", _ => null),
        ("GetComponents", _ => components));

    private static Component2 Component(string name, int suppression = 3, string path = @"C:\Work\pin.sldprt") => StandIn.Create<Component2>(
        ("get_Name2", _ => name),
        ("GetPathName", _ => path),
        ("get_ReferencedConfiguration", _ => "Default"),
        ("GetSuppression2", _ => suppression),
        ("IsFixed", _ => false),
        ("IsHidden", _ => false));

    private static Body2 Solid(string name) => StandIn.Create<Body2>(
        ("get_Name", _ => name),
        ("GetType", _ => 0),
        ("get_Visible", _ => true),
        ("GetFaceCount", _ => 6),
        ("GetBodyBox", _ => new double[] { 0, 0, 0, 0.01, 0.01, 0.03 }));

    // SystemValue answers another configuration's value (GOTCHAS §110), so a read of it shows.
    private static DisplayDimension Shown(string name, double value,
        swDimensionParamType_e type = swDimensionParamType_e.swDimensionParamTypeDoubleLinear)
    {
        var dimension = StandIn.Create<Dimension>(
            ("get_FullName", _ => name),
            ("get_SystemValue", _ => 999.0),
            ("GetType", _ => (int)type),
            // Only the active configuration's value is the right one.
            ("GetSystemValue3", args => new[] { args[0] is (int)swInConfigurationOpts_e.swThisConfiguration && args[1] is null ? value : 999.0 }));
        return StandIn.Create<DisplayDimension>(("GetDimension2", _ => dimension));
    }

    private static Feature Node(string name, string type, Feature? next, DisplayDimension[] shown, Feature? child = null,
        bool sibling = false, bool details = true)
    {
        List<(string, Func<object?[], object?>)> answers =
        [
            ("get_Name", _ => name),
            ("GetTypeName2", _ => type),
            (sibling ? "GetNextSubFeature" : "GetNextFeature", _ => next),
            ("GetFirstSubFeature", _ => child),
            ("GetFirstDisplayDimension", _ => shown.FirstOrDefault()),
            ("GetNextDisplayDimension", args => shown.SkipWhile(d => !ReferenceEquals(d, args[0])).Skip(1).FirstOrDefault()),
        ];
        if (details)
        {
            answers.Add(("IsSuppressed2", _ => NotSuppressed));
            answers.Add(("GetErrorCode2", args =>
            {
                args[0] = false;
                return 0;
            }));
        }
        return StandIn.Create<Feature>([.. answers]);
    }

    public interface IPartModel : ModelDoc2, PartDoc;

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;
}
