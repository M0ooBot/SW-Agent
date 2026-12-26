using SolidWorks.Interop.sldworks;
using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;
using Environment = System.Environment;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: one read section per protected pass, comparison and part binding, and no effect inside one.</summary>
public sealed partial class CheckedActRecheckTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task An_assembly_edit_reads_a_part_that_was_already_unsaved_object_by_object(bool unsaved) => OnSta(() =>
    {
        using var use = CheaperReads.Use(CheaperRead.SketchArrays);
        using var act = new ActHarness("empty-assembly", component: true, unsavedComponent: unsaved);
        var arrayReads = 0;
        act.Component!.Part.Tree = SketchOnly(() => arrayReads++);

        Assert.Null(act.RunThrough());

        Assert.Equal(unsaved, arrayReads == 0);
    });

#if DEBUG
    // A walk that gives way to the two walks still returns their content, so the comparison has to count it.
    [Fact]
    public Task The_comparison_fails_one_walk_that_gave_way_where_the_two_walks_read() => OnSta(() =>
    {
        var calls = 0;
        var part = new Part
        {
            Title = "Compared", Path = @"C:\fixture\compared.sldprt",
            Tree = SketchOnly(() => { }, () =>
            {
                if (CheaperReads.Uses(CheaperRead.OneWalk) && ++calls % 2 == 1)
                    throw new IOException("Only the one walk meets this.");
            }),
        };

        // Off outside the job's own reads, so only its one-walk reads meet the failure.
        using var off = CheaperReads.Use(CheaperRead.None);
        var row = CheapReadsJob.Compare(part.Model, CancellationToken.None);

        Assert.Equal(2, (int)row["oneWalk"]!["fellBack"]!);
        Assert.False((bool)row["oneWalk"]!["same"]!, row["oneWalk"]!.ToJsonString());
    });

    // A list that answers nothing is read by the walk, so both readings are the walk's: that shows nothing for the list.
    [Fact]
    public Task The_comparison_fails_a_feature_list_that_answered_nothing() => OnSta(() =>
    {
        // The part stand-in lists no features.
        var part = new Part { Title = "Compared", Path = @"C:\fixture\compared.sldprt" };

        var row = CheapReadsJob.Compare(part.Model, CancellationToken.None);

        Assert.Equal(2, (int)row["featureList"]!["fellBack"]!);
        Assert.False((bool)row["featureList"]!["same"]!, row["featureList"]!.ToJsonString());
    });

    [Fact]
    public Task The_comparison_job_reports_each_reader_of_a_part() => OnSta(() =>
    {
        var part = new Part { Title = "Compared", Path = @"C:\fixture\compared.sldprt" };

        part.Tree = SketchOnly(() => { });
        var row = CheapReadsJob.Compare(part.Model, CancellationToken.None);

        foreach (var reader in PartReaders)
            Assert.True((bool)row[reader]!["same"]!, row[reader]!.ToJsonString());
    });
#endif

    // One empty sketch.
    private static Feature SketchOnly(Action counted, Action? typed = null)
    {
        var manager = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var sketch = StandIn.Create<Sketch>(("get_RelationManager", _ => manager),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(("get_ArrayData", _ => SketchFrame))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => null), ("GetSketchBlockInstances", _ => null),
            ("GetSketchTextSegments", _ => null), ("GetLineCount2", _ => 0), ("GetArcCount", _ => 0), ("GetUserPointsCount", _ => 0),
            ("GetLines2", _ => null), ("GetArcs2", _ => null), ("GetUserPoints2", _ => null), ("GetSketchPointsCount2", _ =>
            {
                counted();
                return 0;
            }));
        return StandIn.Create<Feature>(("get_Name", _ => "Sketch1"), ("GetTypeName2", _ =>
            {
                typed?.Invoke();
                return "ProfileFeature";
            }), ("IsSuppressed2", _ => NotSuppressedState), ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => null),
            ("GetNextFeature", _ => null), ("GetNextSubFeature", _ => null), ("GetFirstDisplayDimension", _ => null));
    }

    private static readonly bool[] NotSuppressedState = [false];
    private static readonly double[] SketchFrame = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
    private static readonly string[] PartReaders = ["featureList", "oneWalk", "sketchArrays"];
    private static readonly string[] SectionEffects = ["open", "show", "close", "save", "snippet"];

    [Fact]
    public Task A_protected_part_is_read_in_one_read_section_and_no_effect_runs_inside_one() => OnSta(() =>
    {
        using var act = new ActHarness("empty-assembly", component: true, withInput: true);
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var journal = WorkerJournal.Open(new JournalStore(Path.Combine(root, "journal.json")), Environment.ProcessId,
                DateTimeOffset.UnixEpoch, (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);
            using var job = JobCommandScope.Begin(new SldWorksSettings(act.App), journal, CommandInProgressMode.Reads);
            var effects = new List<(string What, bool Held)>();
            void Effect(string what) => effects.Add((what, act.App.CommandInProgress));
            var reads = new List<(string What, int Section, bool Held)>();
            act.Component!.Part.Reading = what => reads.Add((what, act.Holds, act.App.CommandInProgress));
            act.Opening = () =>
            {
                Effect("open");
                act.Input!.Showing = () => Effect("show");
            };
            act.Closing = () => Effect("close");
            act.Assembly!.Saving = () => Effect("save");
            act.Snippet = () => Effect("snippet");

            Assert.Null(act.RunThrough());

            Assert.All(effects, effect => Assert.False(effect.Held, effect.What + " ran inside a read section"));
            foreach (var expected in SectionEffects)
                Assert.Contains(effects, effect => effect.What == expected);
            Assert.All(reads, read => Assert.True(read.Held, read.What + " read outside a read section"));
            // Each settings read follows its part's content read; both lie in the pass's one section.
            var settings = Enumerable.Range(1, reads.Count - 1).Where(index => reads[index].What == "settings" &&
                reads[index - 1].What == "content").ToArray();
            Assert.NotEmpty(settings);
            Assert.All(settings, index => Assert.Equal(reads[index - 1].Section, reads[index].Section));
        }
        finally { Directory.Delete(root, recursive: true); }
    });
}
