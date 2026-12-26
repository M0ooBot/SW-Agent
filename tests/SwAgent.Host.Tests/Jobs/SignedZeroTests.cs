using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>A value a hair below zero prints "-0" where zero prints "0"; no comparison may tell them apart.</summary>
public sealed class SignedZeroTests
{
    private const string Sketch = "-0";
    private static readonly bool[] Unsuppressed = [false];

    // What SolidWorks can report for zero: exactly, and just below it, which rounds to -0 at the row's 12 decimals.
    public static TheoryData<double> Zeros => new(-0.0, -1e-17, -4e-13);

    public static TheoryData<double> RealChanges => new(-2e-12, 2e-12, -1e-9);

    // A plane entry, an end point coordinate and the sign of nothing else.
    private static ModelDoc2 Part(double plane = 0, double coordinate = 0)
    {
        var relations = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
        SketchPoint Point(double x, double y) =>
            StandIn.Create<SketchPoint>(("get_X", _ => x), ("get_Y", _ => y), ("get_Z", _ => 0d));
        ILineSegment Line(SketchPoint start, SketchPoint end) => StandIn.Create<ILineSegment>(
            ("get_ConstructionGeometry", _ => false), ("GetType", _ => (int)swSketchSegments_e.swSketchLINE),
            ("GetStartPoint2", _ => start), ("GetEndPoint2", _ => end));
        var sketch = StandIn.Create<Sketch>(
            ("get_RelationManager", _ => relations),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, plane, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => new object[] { Point(0.01, 0.02), Point(coordinate, 0.02) }),
            // Two lines whose text order changes with the sign of the first coordinate.
            ("GetSketchSegments", _ => new object[]
            {
                Line(Point(coordinate, 0.02), Point(0.01, 0.02)), Line(Point(-0.005, 0), Point(0.01, 0)),
            }),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        var feature = StandIn.Create<Feature>(("get_Name", _ => Sketch), ("GetTypeName2", _ => "ProfileFeature"),
            ("IsSuppressed2", _ => Unsuppressed.ToArray()), ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null), ("GetFirstDisplayDimension", _ => null));
        return StandIn.Create<ModelDoc2>(("FirstFeature", _ => feature), ("get_Extension", _ => extension));
    }

    public interface ILineSegment : SketchSegment, SketchLine;

    private static string ProtectedContent(ModelDoc2 model) => AgentDocuments.ReadAssemblyPartContent(model, "Default",
        "Box.sldprt", SplineRecord.Exact, CancellationToken.None);

    private static LivePartStructure Structure(ModelDoc2 model) => LivePartStructure.Capture(model, CancellationToken.None);

    [Theory]
    [MemberData(nameof(Zeros))]
    public void A_protected_part_with_a_negative_zero_reads_as_one_with_zero(double zero)
    {
        Assert.Equal(ProtectedContent(Part()), ProtectedContent(Part(plane: zero)));
        Assert.Equal(ProtectedContent(Part()), ProtectedContent(Part(coordinate: zero)));
        Assert.True(Structure(Part()).SameAs(Structure(Part(zero, zero))));
        // The captured rows keep the sign, as the content hash of a backup manifest does.
        Assert.Contains(Structure(Part(plane: zero)).Sketches, row => row.StartsWith("plane|1|-0|", StringComparison.Ordinal));
        Assert.Contains("sketch|-0", Structure(Part(zero, zero)).Unsigned().Sketches);
    }

    [Theory]
    [MemberData(nameof(RealChanges))]
    public void A_change_above_the_recorded_precision_is_still_a_change(double value)
    {
        Assert.NotEqual(ProtectedContent(Part()), ProtectedContent(Part(plane: value)));
        Assert.NotEqual(ProtectedContent(Part()), ProtectedContent(Part(coordinate: value)));
        Assert.False(Structure(Part()).SameAs(Structure(Part(plane: value))));
        Assert.False(Structure(Part()).SameAs(Structure(Part(coordinate: value))));
        Assert.Contains("sketch plane transform differs by", AgentDocuments.FirstContentDifference(
            ProtectedContent(Part()), ProtectedContent(Part(plane: value))), StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_whole_field_is_a_negative_zero()
    {
        string[] rows = ["sketch|-0", "plane|-0|-0.5|-1E-12|-0", "-0|1|-0", "spline|False|points|-0|0|0;-0|-0|1|handles|0"];
        Assert.Equal(["sketch|-0", "plane|0|-0.5|-1E-12|0", "0|1|0", "spline|False|points|0|0|0;0|0|1|handles|0"],
            LivePartStructure.Unsigned(rows));
    }

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    // One component whose transform holds the value in an entry that is otherwise zero.
    private static ModelDoc2 Assembly(double entry)
    {
        var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
        var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
        var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
        var transform = StandIn.Create<MathTransform>(("get_ArrayData",
            _ => new double[] { 1, entry, 0, 0, 1, 0, 0, 0, 1, 0.01, 0, 0, 1, 0, 0, 0 }));
        var component = StandIn.Create<Component2>(("GetModelDoc2", _ => null), ("get_Transform2", _ => transform),
            ("get_Name2", _ => "pin-1"), ("get_ReferencedConfiguration", _ => "Default"), ("GetPathName", _ => @"C:\parts\pin.SLDPRT"),
            ("GetSuppression2", _ => 2), ("get_IsVirtual", _ => false));
        var equations = StandIn.Create<EquationMgr>(("GetCount", _ => 0));
        return StandIn.Create<IAssemblyModel>(("GetType", _ => (int)swDocumentTypes_e.swDocASSEMBLY), ("GetUpdateStamp", _ => 1),
            ("GetSaveFlag", _ => false), ("get_ConfigurationManager", _ => manager), ("FirstFeature", _ => null),
            ("get_Extension", _ => extension), ("GetComponents", _ => new object[] { component }), ("GetComponentCount", _ => 1),
            ("GetEquationMgr", _ => equations));
    }

    // This content holds the values unrounded, so only the exact negative zero is the same number as zero.
    [Fact]
    public void Assembly_reference_content_reads_a_negative_zero_as_zero() =>
        Assert.Equal(AgentAssemblyReferences.Content(Assembly(0), CancellationToken.None),
            AgentAssemblyReferences.Content(Assembly(-0.0), CancellationToken.None));

    [Fact]
    public void Assembly_reference_content_still_reads_a_moved_component() =>
        Assert.NotEqual(AgentAssemblyReferences.Content(Assembly(0), CancellationToken.None),
            AgentAssemblyReferences.Content(Assembly(-1e-12), CancellationToken.None));

    private static LivePartState State(ModelDoc2 model, double dimension) => new(
        new ReadModelState(1, false, "Default", new ReadModelContent(["Sketch1"], [new("D1@Sketch1@Box.SLDPRT", dimension)], [])),
        "", 0.02, null, Structure(model), "");

    [Fact]
    public void A_recorded_content_hash_without_a_sign_matches_a_reading_that_has_one()
    {
        using var written = State(Part(), 0);
        using var rebuilt = State(Part(plane: -1e-17), -0.0);
        using var changed = State(Part(plane: -2e-12), 0);
        var recorded = written.NativeContentSha256();

        Assert.NotEqual(recorded, rebuilt.NativeContentSha256());
        Assert.True(rebuilt.MatchesNativeContent(recorded));
        // What an earlier version recorded with the sign still matches the same reading.
        Assert.True(rebuilt.MatchesNativeContent(rebuilt.NativeContentSha256()));
        Assert.False(changed.MatchesNativeContent(recorded));
        Assert.True(written.SameStructure(rebuilt));
        Assert.False(written.SameStructure(changed));
    }
}
