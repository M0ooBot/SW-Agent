using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// <c>Kit.Read.Health()</c> (issue #12) over stand-ins: what each open document is left in, hidden ones included. The
/// SolidWorks calls are the API ledger's verified ones; the method itself still needs a live run (see its remarks).
/// </summary>
public sealed class KitHealthTests
{
    private const string AssemblyPath = @"C:\Work\frame.SLDASM";
    private const string PartPath = @"C:\Work\bracket.SLDPRT";
    private const string DrawingPath = @"C:\Work\frame.SLDDRW";

    [Fact]
    public void Every_open_document_is_read_and_a_part_left_in_sketch_edit_and_rolled_back_says_so()
    {
        var assembly = Document(AssemblyPath, 2, visible: true, Extension(0), sketch: null, Last(rolledBack: false));
        var part = Document(PartPath, 1, visible: false,
            Extension(1, ("Sketch3", "ProfileFeature", 2, false), ("Fillet1", "Fillet", 34, true)),
            sketch: StandIn.Create<Sketch>(), Last(rolledBack: true));

        var rows = Read("Health()", assembly, part).AsArray();

        Assert.Equal(2, rows.Count);
        var top = rows[0]!;
        Assert.Equal((AssemblyPath, "Assembly", true), (top["Path"]!.GetValue<string>(), top["Type"]!.GetValue<string>(), top["Visible"]!.GetValue<bool>()));
        Assert.Equal((false, false, false), (top["InSketchEdit"]!.GetValue<bool>(), top["RolledBack"]!.GetValue<bool>(), top["NeedsRebuild"]!.GetValue<bool>()));
        Assert.Empty(top["RebuildIssues"]!.AsArray());
        Assert.Empty(top["Problems"]!.AsArray());

        var hidden = rows[1]!;
        Assert.Equal((PartPath, false), (hidden["Path"]!.GetValue<string>(), hidden["Visible"]!.GetValue<bool>()));
        Assert.Equal((true, true, true), (hidden["InSketchEdit"]!.GetValue<bool>(), hidden["RolledBack"]!.GetValue<bool>(), hidden["NeedsRebuild"]!.GetValue<bool>()));
        var issues = hidden["RebuildIssues"]!.AsArray();
        Assert.Equal(("Sketch3", "ProfileFeature", 2, false),
            (issues[0]!["Feature"]!.GetValue<string>(), issues[0]!["Type"]!.GetValue<string>(), issues[0]!["ErrorCode"]!.GetValue<int>(), issues[0]!["Warning"]!.GetValue<bool>()));
        Assert.True(issues[1]!["Warning"]!.GetValue<bool>());
        Assert.Equal(["in sketch edit", "rolled back: the last feature is below the rollback bar", "1 rebuild error", "needs rebuild"],
            hidden["Problems"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    public void A_drawing_is_not_asked_about_sketches_or_rollback_and_a_featureless_document_has_no_rollback()
    {
        // The drawing's stand-in answers neither GetActiveSketch2 nor FeatureByPositionReverse: asking would throw.
        var drawing = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => DrawingPath), ("GetTitle", _ => "frame - Sheet1"), ("GetType", _ => 3), ("get_Visible", _ => true),
            ("get_Extension", _ => Extension(0)));
        var empty = Document(PartPath, 1, visible: true, Extension(0), sketch: null, last: null);

        var rows = Read("Health()", drawing, empty).AsArray();

        Assert.Equal("Drawing", rows[0]!["Type"]!.GetValue<string>());
        Assert.Null(rows[0]!["InSketchEdit"]);
        Assert.Null(rows[0]!["RolledBack"]);
        Assert.Null(rows[1]!["RolledBack"]);
        Assert.Empty(rows[1]!["Problems"]!.AsArray());
    }

    [Fact]
    public void A_query_can_keep_only_the_documents_something_is_wrong_with()
    {
        var clean = Document(AssemblyPath, 2, visible: true, Extension(0), sketch: null, Last(rolledBack: false));
        var stale = Document(PartPath, 1, visible: false, Extension(1), sketch: null, Last(rolledBack: false));
        var rows = Read("Health().Where(d => d.Problems.Count > 0).Select(d => new { d.Title, d.Problems })", clean, stale).AsArray();
        var row = Assert.Single(rows)!;
        Assert.Equal("bracket.SLDPRT", row["Title"]!.GetValue<string>());
        Assert.Equal("needs rebuild", Assert.Single(row["Problems"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public void Issues_solidworks_counts_but_does_not_list_are_a_problem_not_a_failed_read()
    {
        var extension = StandIn.Create<ModelDocExtension>(
            ("get_NeedsRebuild2", _ => 0),
            ("GetWhatsWrongCount", _ => 1),
            ("GetWhatsWrong", _ => false));
        var part = Document(PartPath, 1, visible: true, extension, sketch: null, Last(rolledBack: false));
        var row = Assert.Single(Read("Health()", part).AsArray())!;
        Assert.Empty(row["RebuildIssues"]!.AsArray());
        Assert.Equal("SolidWorks counts 1 rebuild error or warning but did not list them", Assert.Single(row["Problems"]!.AsArray())!.GetValue<string>());
    }

    private static JsonNode Read(string code, params ModelDoc2[] documents)
    {
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => documents.Cast<object>().ToArray()));
        var runtime = new StandInRuntime(app);
        using var compiled = Queries.Compile(code);
        Assert.True(compiled.Succeeded, compiled.Error?.Message);
        return compiled.Query.Execute(runtime, result =>
            QueryResultWalker.ToJson(result, runtime.Caller, TestContext.Current.CancellationToken))!;
    }

    private static ModelDoc2 Document(string path, int type, bool visible, ModelDocExtension extension, Sketch? sketch, Feature? last) =>
        StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => path),
            ("GetTitle", _ => Path.GetFileName(path)),
            ("GetType", _ => type),
            ("get_Visible", _ => visible),
            ("GetActiveSketch2", _ => sketch),
            ("get_Extension", _ => extension),
            ("FeatureByPositionReverse", args => (int)args[0]! == 0 ? last : throw new ArgumentOutOfRangeException(nameof(args))));

    private static Feature Last(bool rolledBack) => StandIn.Create<Feature>(("IsRolledBack", _ => rolledBack));

    private static ModelDocExtension Extension(int needsRebuild, params (string Name, string Type, int Code, bool Warning)[] issues) =>
        StandIn.Create<ModelDocExtension>(
            ("get_NeedsRebuild2", _ => needsRebuild),
            ("GetWhatsWrongCount", _ => issues.Length),
            ("GetWhatsWrong", args =>
            {
                args[0] = issues.Select(i => (object)StandIn.Create<Feature>(("get_Name", _ => i.Name), ("GetTypeName2", _ => i.Type))).ToArray();
                args[1] = issues.Select(i => i.Code).ToArray();
                args[2] = issues.Select(i => i.Warning).ToArray();
                return true;
            }));
}
