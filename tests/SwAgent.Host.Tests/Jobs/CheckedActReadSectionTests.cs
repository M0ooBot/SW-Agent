using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Support;
using Xunit;
using Environment = System.Environment;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: one read section per protected pass, comparison and part binding, and no effect inside one.</summary>
public sealed partial class CheckedActRecheckTests
{
#if DEBUG
    [Fact]
    public Task The_comparison_job_reports_each_reader_of_a_part() => OnSta(() =>
    {
        var part = new Part { Title = "Compared", Path = @"C:\fixture\compared.sldprt" };

        var row = CheapReadsJob.Compare(part.Model, CancellationToken.None);

        foreach (var reader in PartReaders)
            Assert.True((bool)row[reader]!["same"]!, row[reader]!.ToJsonString());
    });
#endif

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
