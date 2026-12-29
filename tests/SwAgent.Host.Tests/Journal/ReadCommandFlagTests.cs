using Microsoft.Extensions.Time.Testing;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Journal;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Journal;

/// <summary>
/// SPEC/12 "CommandInProgress in reads": the owner may be working in SolidWorks while a read runs, so the flag is held only over
/// SW-Agent's own reads, never while the user is busy, and given back after a slice.
/// </summary>
public sealed class ReadCommandFlagTests : IDisposable
{
    private static readonly int[] OutsideThenInside = [0, 1];
    private static readonly bool[] NotSuppressed = [false];
    private readonly string _root = Directory.CreateTempSubdirectory("swagent-readflag-").FullName;
    private readonly FakeSettings _settings = new([]);
    private readonly FakeTimeProvider _time = new();
    private readonly TestLog _log = new();
    private bool _busy;

    [Fact]
    public void A_read_section_holds_the_flag_and_gives_it_back_and_nests()
    {
        var journal = Open();
        using var job = Begin(journal, out var flag);
        Assert.Equal(0, _settings.Holds); // the job itself holds nothing

        using (JobCommandScope.Reads())
        {
            using (JobCommandScope.Reads())
                Assert.Equal(1, _settings.Holds);
            Assert.Equal(1, _settings.Holds);
        }

        Assert.Equal(0, _settings.Holds);
        Assert.Empty(journal.Entries);
        Assert.Equal(1, flag.Slices);
    }

    [Fact]
    public void It_is_not_set_while_the_user_is_busy()
    {
        using var job = Begin(Open(), out var flag);
        _busy = true;

        using (JobCommandScope.Reads())
            Assert.Equal(0, _settings.Holds);

        Assert.Equal(0, flag.Slices);
        Assert.Equal(1, flag.Busy);
    }

    [Fact]
    public void It_is_given_back_when_the_user_gets_busy_and_taken_again_after()
    {
        using var job = Begin(Open(), out _);
        using var reads = JobCommandScope.Reads();
        _busy = true;
        JobCommandScope.Between();
        Assert.Equal(1, _settings.Holds); // the check is repeated, not run at every step

        _time.Advance(ReadJobFlag.BusyCheckEvery);
        JobCommandScope.Between();
        Assert.Equal(0, _settings.Holds);

        _busy = false;
        _time.Advance(ReadJobFlag.BusyRecheckAfter);
        JobCommandScope.Between();
        Assert.Equal(1, _settings.Holds);
    }

    // The check asks SolidWorks several things, each slow without the flag.
    [Fact]
    public void A_busy_user_is_not_asked_about_again_for_a_while()
    {
        var journal = Open();
        var asked = 0;
        using var job = JobCommandScope.BeginRead(_settings, journal,
            new ReadJobFlag(_settings, journal, () => { asked++; return true; }, _time));
        using (JobCommandScope.Reads())
        {
            for (var step = 0; step < 7; step++)
            {
                _time.Advance(ReadJobFlag.BusyCheckEvery);
                JobCommandScope.Between();
            }
        }

        using (JobCommandScope.Walk())
            Assert.Equal(1, asked);
        _time.Advance(ReadJobFlag.BusyRecheckAfter);
        using (JobCommandScope.Walk())
            Assert.Equal(2, asked);
        Assert.Equal(0, _settings.Holds);
    }

    [Fact]
    public void A_slice_ends_at_the_next_safe_point_after_its_length()
    {
        var events = new List<string>();
        var settings = new FakeSettings(events);
        var journal = Open();
        var flag = new ReadJobFlag(settings, journal, () => false, _time);
        using var job = JobCommandScope.BeginRead(settings, journal, flag);
        using (JobCommandScope.Reads())
        {
            for (var document = 0; document < 4; document++)
            {
                _time.Advance(ReadJobFlag.Slice / 2);
                JobCommandScope.Between();
                Assert.Equal(1, settings.Holds);
            }
        }

        Assert.Equal(3, flag.Slices);
        Assert.Equal(ReadJobFlag.Slice, flag.Longest);
        Assert.Equal(0, settings.Holds);
        Assert.Empty(journal.Entries);
    }

    [Fact]
    public void Somebody_elses_hold_is_left_as_it_is()
    {
        using var job = Begin(Open(), out var flag);
        _settings.AddForeignHold();

        using (JobCommandScope.Reads())
        {
            _time.Advance(ReadJobFlag.Slice);
            JobCommandScope.Between();
            Assert.Equal(1, _settings.Holds);
        }

        Assert.Equal(1, _settings.Holds);
        Assert.Equal(0, flag.Slices);
    }

    [Fact]
    public void The_script_runs_without_it_and_a_walk_it_asks_for_holds_it()
    {
        using var job = Begin(Open(), out _);
        using (JobCommandScope.Script())
        {
            using (JobCommandScope.Reads())
                Assert.Equal(0, _settings.Holds);
            using (JobCommandScope.Walk())
                Assert.Equal(1, _settings.Holds);
            Assert.Equal(0, _settings.Holds);
        }
    }

    [Fact]
    public void What_is_not_a_read_runs_without_it()
    {
        using var job = Begin(Open(), out _);
        using var reads = JobCommandScope.Reads();

        using (JobCommandScope.Aside())
        {
            Assert.Equal(0, _settings.Holds);
            using (JobCommandScope.Reads())
                Assert.Equal(0, _settings.Holds);
        }

        Assert.Equal(1, _settings.Holds);
        using (JobCommandScope.Write())
            Assert.Equal(0, _settings.Holds);
        Assert.Equal(1, _settings.Holds);
    }

    [Fact]
    public void A_busy_check_that_fails_means_busy()
    {
        var journal = Open();
        using var job = JobCommandScope.BeginRead(_settings, journal,
            new ReadJobFlag(_settings, journal, () => throw new InvalidOperationException("no window"), _time));

        using (JobCommandScope.Reads())
            Assert.Equal(0, _settings.Holds);
    }

    [Fact]
    public void A_write_job_has_no_walks_of_its_own_to_hold()
    {
        using var job = JobCommandScope.Begin(_settings, Open(), CommandInProgressMode.Reads);

        Assert.Null(JobCommandScope.Walk());
        Assert.Null(JobCommandScope.Aside());
        Assert.Null(JobCommandScope.Script());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("ON\r\n", true)]
    [InlineData("off", false)]
    [InlineData("", false)]
    [InlineData("reads", false)]
    public void Reads_hold_it_unless_the_file_says_otherwise(string? content, bool expected)
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        if (content is not null)
            File.WriteAllText(Path.Combine(root, ReadCommandFlagSetting.FileName), content);

        Assert.Equal(expected, ReadCommandFlagSetting.On(new DataRoot(root), _log.Event));
    }

    [Fact]
    public void A_Kit_feature_walk_holds_it_and_the_query_around_it_does_not()
    {
        var path = Path.Combine(_root, "a.SLDPRT");
        File.WriteAllText(path, "");
        var held = new List<int>();
        var feature = StandIn.Create<Feature>(
            ("get_Name", _ => { held.Add(_settings.Holds); return "Plane1"; }),
            ("GetTypeName2", _ => "RefPlane"), ("IsSuppressed2", _ => NotSuppressed),
            ("GetErrorCode2", args => { args[0] = false; return 0; }), ("GetNextFeature", _ => null));
        var document = StandIn.Create<ModelDoc2>(("GetPathName", _ => path), ("get_Visible", _ => true), ("GetTitle", _ => "a.SLDPRT"),
            ("FirstFeature", _ => feature));
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => { held.Add(_settings.Holds); return new object[] { document }; }));
        using var job = Begin(Open(), out var flag);

        using (JobCommandScope.Script())
        {
            _ = Queries.Run($"Read.FeatureTree(@\"{path}\").Count",
                new JobKitRuntime(() => app, CallerContext.Windows, _ => throw new NotSupportedException(), CancellationToken.None));
        }

        Assert.Equal(OutsideThenInside, held); // the document is found outside the hold, its features are read inside
        Assert.Equal(1, flag.Slices);
        Assert.Equal(0, _settings.Holds);
    }

    private JobCommandScope Begin(WorkerJournal journal, out ReadJobFlag flag)
    {
        flag = new ReadJobFlag(_settings, journal, () => _busy, _time);
        return JobCommandScope.BeginRead(_settings, journal, flag);
    }

    private WorkerJournal Open() => WorkerJournal.Open(new JournalStore(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json")),
        42, DateTimeOffset.UnixEpoch, (_, _) => true, _log, TimeProvider.System, swMajor: 34);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
