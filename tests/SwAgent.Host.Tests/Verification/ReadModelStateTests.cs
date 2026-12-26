using SolidWorks.Interop.sldworks;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class ReadModelStateTests
{
    [Fact]
    public void Different_live_dimension_values_invalidate_matching_clean_stamps()
    {
        var before = new ReadModelState(148, false, "Default", Content("Extrude", 0.025));
        var after = new ReadModelState(148, false, "Default", Content("Extrude", 0.020));

        Assert.False(before.SameAs(after));
    }

    [Fact]
    public void Feature_rename_is_detected_on_an_already_dirty_document()
    {
        var before = new ReadModelState(138, true, "Default", Content("Extrude", 0.020));
        var after = new ReadModelState(138, true, "Default", Content("Renamed", 0.020));

        Assert.False(before.SameAs(after));
    }

    [Fact]
    public void Equivalent_contents_compare_by_value_across_distinct_snapshots()
    {
        var before = new ReadModelState(138, false, "Default", Content("Extrude", 0.020));
        var after = new ReadModelState(138, false, "Default", Content("Extrude", 0.020));

        Assert.True(before.SameAs(after));
    }

    // SPEC/12: one FullName per dimension, and a consumed sketch's dimensions read once; the recorded names and values stay.
    [Fact]
    public void A_consumed_sketch_and_each_name_are_read_once_and_the_content_is_the_same()
    {
        var shared = new ConsumedSketch(sameObject: true);
        var distinct = new ConsumedSketch(sameObject: false);

        var once = ReadModelContent.Capture(shared.Model, null, CancellationToken.None);
        var twice = ReadModelContent.Capture(distinct.Model, null, CancellationToken.None);

        Assert.True(once.SameAs(twice));
        Assert.Equal(["Boss-Extrude1", "Sketch1", "Sketch1"], once.Features);
        var dimension = new ReadModelContent.ReadDimension("D1@Sketch1", 0.01);
        Assert.Equal([dimension, dimension], once.Dimensions);
        Assert.Equal((1, 1), (shared.Lookups, shared.Names));
        Assert.Equal((2, 2), (distinct.Lookups, distinct.Names));
    }

    // SPEC/12: the listed top level, with the sub-features still walked, records what the walk records: for a sketch the walk
    // meets at the top and under its feature, and for one it reaches only under its feature.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_listed_top_level_records_the_walks_content_without_walking_it(bool atTopLevel)
    {
        var walked = new ConsumedSketch(sameObject: true) { AtTopLevel = atTopLevel };
        var listed = new ConsumedSketch(sameObject: true) { AtTopLevel = atTopLevel };

        var before = ReadModelContent.Capture(walked.Model, null, CancellationToken.None);
        var after = ReadModelContent.Capture(listed.Model, null, CancellationToken.None, topLevelList: true);

        Assert.True(before.SameAs(after));
        Assert.Equal(atTopLevel ? 2 : 1, before.Features.Count(name => name == "Sketch1"));
        Assert.Equal(0, listed.Steps);
        Assert.NotEqual(0, walked.Steps);

        listed.Depth = 0.011;
        Assert.False(before.SameAs(ReadModelContent.Capture(listed.Model, null, CancellationToken.None, topLevelList: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_feature_list_without_an_answer_is_read_by_the_walk(bool answersNull)
    {
        var walked = new ConsumedSketch(sameObject: true);
        var unlisted = new ConsumedSketch(sameObject: true) { Listed = () => answersNull ? null : Array.Empty<object>() };

        var before = ReadModelContent.Capture(walked.Model, null, CancellationToken.None);
        var after = ReadModelContent.Capture(unlisted.Model, null, CancellationToken.None, topLevelList: true);

        Assert.True(before.SameAs(after));
        Assert.NotEmpty(after.Features);
        Assert.Equal(walked.Steps, unlisted.Steps);
    }

    // A drawing's sheet sketches are met by the walk only under other features, where the listed reading counted them again.
    [Fact]
    public void A_drawing_keeps_the_tree_walk_with_the_feature_list_on()
    {
        using var use = CheaperReads.Use(CheaperRead.FeatureList);
        var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
        var walks = 0;
        var drawing = StandIn.Create<ModelDoc2>(("GetType", _ => (int)SolidWorks.Interop.swconst.swDocumentTypes_e.swDocDRAWING),
            ("GetUpdateStamp", _ => 1), ("GetSaveFlag", _ => false), ("get_Extension", _ => extension), ("FirstFeature", _ =>
            {
                walks++;
                return null;
            }));

        _ = ReadModelState.Capture(drawing, full: true, CancellationToken.None);

        // The stand-in answers no feature manager, so a listed read would have thrown.
        Assert.Equal(1, walks);
    }

#if DEBUG
    // SPEC/12: the feature-list reading is off unless a test or the comparison job turns it on.
    [Fact]
    public void The_feature_list_reading_is_off_and_records_the_same_content_from_the_same_features()
    {
        var walked = new ConsumedSketch(sameObject: true);
        var listed = new ConsumedSketch(sameObject: true);
        Assert.False(ReadModelContent.FromFeatureList);
        var before = ReadModelContent.Capture(walked.Model, null, CancellationToken.None);

        ReadModelContent.FromFeatureList = true;
        try
        {
            var after = ReadModelContent.Capture(listed.Model, null, CancellationToken.None);

            Assert.True(before.SameAs(after));
            Assert.Equal(1, listed.Lookups);
        }
        finally { ReadModelContent.FromFeatureList = false; }
    }
#endif

    /// <summary>A sketch met at the top level before its feature, and again as that feature's sub-feature.</summary>
    private sealed class ConsumedSketch
    {
        internal ConsumedSketch(bool sameObject)
        {
            var dimension = StandIn.Create<Dimension>(("get_FullName", _ =>
            {
                Names++;
                return "D1@Sketch1";
            }), ("GetSystemValue3", _ => new[] { Depth }));
            var display = StandIn.Create<DisplayDimension>(("GetDimension", _ => dimension));
            Feature boss = null!;
            Feature Sketch() => StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetTypeName2", _ => "ProfileFeature"),
                ("GetFirstDisplayDimension", _ =>
                {
                    Lookups++;
                    return display;
                }),
                ("GetNextDisplayDimension", _ => null), ("GetFirstSubFeature", _ => null), ("GetNextSubFeature", _ => null),
                ("GetNextFeature", _ =>
                {
                    Steps++;
                    return boss;
                }));
            var consumed = Sketch();
            boss = StandIn.Create<Feature>(("get_Name", _ => "Boss-Extrude1"), ("GetFirstDisplayDimension", _ => null),
                ("GetFirstSubFeature", _ => sameObject ? consumed : Sketch()), ("GetTypeName2", _ => "Extrusion"),
                ("GetNextFeature", _ =>
                {
                    Steps++;
                    return null;
                }));
            var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
            var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => properties));
            var manager = StandIn.Create<FeatureManager>(("GetFeatures", args =>
                Listed is { } answer ? answer() :
                !(bool)args[0]! ? [consumed, boss, sameObject ? consumed : Sketch()]
                : AtTopLevel ? new object[] { boss, consumed } : new object[] { boss }));
            Model = StandIn.Create<ModelDoc2>(("FirstFeature", _ => AtTopLevel ? consumed : boss),
                ("get_Extension", _ => extension), ("get_FeatureManager", _ => manager));
        }

        internal ModelDoc2 Model { get; }
        internal int Lookups { get; private set; }
        internal int Names { get; private set; }
        internal int Steps { get; private set; }
        internal bool AtTopLevel { get; init; } = true;
        /// <summary>What the feature list answers instead of the tree.</summary>
        internal Func<object?>? Listed { get; init; }
        internal double Depth { get; set; } = 0.01;
    }

    private static ReadModelContent Content(string feature, double dimension) =>
        new([feature], [new("D1@" + feature, dimension)], [new("", "Description", "fixture", 30, false)]);
}
