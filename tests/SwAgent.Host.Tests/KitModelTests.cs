using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary><c>Read.Model</c> and <c>Kit.Docs.ReadModel</c>: one bounded pass over a model (SPEC/12).</summary>
public sealed class KitModelTests
{
    private const string Part = @"C:\Work\gear.sldprt";
    private const string Assembly = @"C:\Work\box.sldasm";
    private static readonly bool[] NotSuppressed = [false];

    [Fact]
    public void A_part_is_read_in_one_call_and_a_shared_dimension_belongs_to_the_first_feature_that_shows_it()
    {
        var read = Run($"Read.Model(@\"{Part}\")", PartModel(Part));

        Assert.Equal(["Sketch1", "Boss-Extrude1"], Names(read, "Features"));
        Assert.Equal(["D1@Sketch1@gear.Part", "D1@Boss-Extrude1@gear.Part"], Names(read, "Dimensions"));
        Assert.Equal("Sketch1", read["Dimensions"]![0]!["Feature"]!.GetValue<string>());
        Assert.Equal(2, read["TotalDimensions"]!.GetValue<int>());
        var body = Assert.Single(read["Bodies"]!.AsArray())!;
        Assert.True(body["Solid"]!.GetValue<bool>());
        Assert.Equal(6, body["FaceCount"]!.GetValue<int>());
        Assert.Equal(0.03, body["MaxMetres"]!["Z"]!.GetValue<double>());
        Assert.Empty(read["Components"]!.AsArray());
        Assert.False(read["Truncated"]!.GetValue<bool>());
    }

    [Fact]
    public void Asking_for_filtered_dimensions_reads_nothing_else()
    {
        // The stand-in answers no suppression, error or body member here, so a call to one would throw.
        var read = Run($"Read.Model(@\"{Part}\", ModelParts.Dimensions, \"extrude\")", PartModel(Part, details: false));

        Assert.Equal(["D1@Boss-Extrude1@gear.Part"], Names(read, "Dimensions"));
        Assert.Equal(1, read["TotalDimensions"]!.GetValue<int>());
        Assert.Empty(read["Features"]!.AsArray());
        Assert.Empty(read["Bodies"]!.AsArray());
    }

    [Theory]
    [InlineData(null, 501)]
    [InlineData("\"pin\"", 501)]
    [InlineData("\"pin-7>\"", 1)]
    public void Components_are_cut_at_the_limit_and_the_total_counts_every_match(string? filter, int total)
    {
        var components = Enumerable.Range(1, 501).Select(i => (object)StandIn.Create<Component2>(
            ("get_Name2", _ => $"pin-{i}>"),
            ("GetPathName", _ => @"C:\Work\pin.sldprt"),
            ("get_ReferencedConfiguration", _ => "Default"),
            ("GetSuppression2", _ => 0),
            ("IsFixed", _ => i == 1),
            ("IsHidden", _ => false))).ToArray();
        var doc = StandIn.Create<IAssemblyModel>(
            ("GetPathName", _ => Assembly),
            ("GetTitle", _ => "box.sldasm"),
            ("GetType", _ => 2),
            ("get_Visible", _ => true),
            ("get_ConfigurationManager", _ => null),
            ("GetComponents", _ => components));

        var read = Run($"Read.Model(@\"{Assembly}\", ModelParts.Components, {filter ?? "null"})", doc);

        Assert.Equal(total, read["TotalComponents"]!.GetValue<int>());
        Assert.Equal(Math.Min(total, 500), read["Components"]!.AsArray().Count);
        Assert.Equal(total > 500, read["Truncated"]!.GetValue<bool>());
        var first = read["Components"]![0]!;
        Assert.True(first["Suppressed"]!.GetValue<bool>());
    }

    [Fact]
    public void A_model_in_hand_is_read_though_it_was_never_saved()
    {
        var doc = PartModel("");
        var runtime = new StandInRuntime(StandIn.Create<ISldWorks>());
        using var compiled = Queries.Compile("0");
        Assert.True(compiled.Succeeded, compiled.Error?.Message);

        var read = compiled.Query.Execute(runtime, _ => Kit.Docs.ReadModel((ModelDoc2)doc));

        Assert.Null(read.Path);
        Assert.Equal(2, read.TotalFeatures);
        Assert.Equal(2, read.TotalDimensions);
    }

    private static JsonNode Run(string code, object doc)
    {
        var runtime = new StandInRuntime(StandIn.Create<ISldWorks>(("GetDocuments", _ => new[] { doc })));
        using var compiled = Queries.Compile(code);
        Assert.True(compiled.Succeeded, compiled.Error?.Message);
        return compiled.Query.Execute(runtime, result =>
            QueryResultWalker.ToJson(result, runtime.Caller, TestContext.Current.CancellationToken))!;
    }

    private static string[] Names(JsonNode read, string list) =>
        [.. read[list]!.AsArray().Select(row => row!["Name"]!.GetValue<string>())];

    private static IPartModel PartModel(string path, bool details = true)
    {
        var sketch = Shown("D1@Sketch1@gear.Part", 0.01);
        var depth = Shown("D1@Boss-Extrude1@gear.Part", 0.03);
        var extrude = Node("Boss-Extrude1", "Extrusion", details, null, sketch, depth);
        var first = Node("Sketch1", "ProfileFeature", details, extrude, sketch);
        var body = StandIn.Create<Body2>(
            ("get_Name", _ => "Boss-Extrude1"),
            ("GetType", _ => 0),
            ("get_Visible", _ => true),
            ("GetFaceCount", _ => 6),
            ("GetBodyBox", _ => new double[] { 0, 0, 0, 0.01, 0.01, 0.03 }));
        return StandIn.Create<IPartModel>(
            ("GetPathName", _ => path),
            ("GetTitle", _ => "gear"),
            ("GetType", _ => 1),
            ("get_Visible", _ => true),
            ("get_ConfigurationManager", _ => null),
            ("FirstFeature", _ => first),
            ("GetBodies2", _ => new object[] { body }));
    }

    private static DisplayDimension Shown(string name, double value)
    {
        var dimension = StandIn.Create<Dimension>(("get_FullName", _ => name), ("get_SystemValue", _ => value));
        return StandIn.Create<DisplayDimension>(("GetDimension2", _ => dimension));
    }

    private static Feature Node(string name, string type, bool details, Feature? next, params DisplayDimension[] shown)
    {
        List<(string, Func<object?[], object?>)> answers =
        [
            ("get_Name", _ => name),
            ("GetTypeName2", _ => type),
            ("GetNextFeature", _ => next),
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
