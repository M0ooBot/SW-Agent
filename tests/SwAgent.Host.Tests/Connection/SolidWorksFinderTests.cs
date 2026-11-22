using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Connection;

/// <summary>
/// What the finder asks a bound SolidWorks, over stand-ins that answer only what a test allows
/// (anything else throws): an instance still starting is asked nothing after
/// <c>StartupProcessCompleted</c> and is not handed back; one older than 2024 is not asked it.
/// </summary>
public sealed class SolidWorksFinderTests
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_instance_still_starting_is_asked_nothing_more_and_not_handed_back()
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => "34.0.0"),
            ("get_StartupProcessCompleted", _ => false));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => throw new InvalidOperationException("The start time is not read for an instance still starting."));

        Assert.Null(handed);
        Assert.Equal(new InstanceCandidate(7, "34.0.0", false, null, StillStarting: true), candidate);
        Assert.Contains("is still starting", InstanceRanking.Unusable(candidate), StringComparison.Ordinal);
    }

    [Fact]
    public void An_instance_done_starting_is_probed_and_handed_back()
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => "34.0.0"),
            ("get_StartupProcessCompleted", _ => true),
            ("get_ActiveDoc", _ => null));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Same(app, handed);
        Assert.Equal(new InstanceCandidate(7, "34.0.0", false, Started), candidate);
        Assert.Null(InstanceRanking.Unusable(candidate));
    }

    [Theory]
    [InlineData("31.5.0")]
    [InlineData("beta")]
    public void An_instance_older_than_2024_or_unreadable_is_not_asked_whether_it_started(string revision)
    {
        var app = StandIn.Create<ISldWorks>(
            ("GetProcessID", _ => 7),
            ("RevisionNumber", _ => revision));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Null(handed);
        Assert.NotNull(InstanceRanking.Unusable(candidate));
    }

    [Fact]
    public void The_selection_at_start_keeps_another_slots_instance_from_being_bound()
    {
        var source = new FakeSource(1, 2);
        var selection = new SelectionState(new InstanceSelection(new SelectionMessage([new InstanceRef(1, FakeSource.StartOf(1))])));
        source.Active.Add(1); // it would rank first

        var (found, _) = Finder(source, selection).Find(null);

        Assert.Equal(2, found?.Pid);
        Assert.Equal([2], source.Bound);
    }

    [Fact]
    public void A_changed_selection_holds_from_the_next_find()
    {
        var source = new FakeSource(1, 2);
        source.Active.Add(1);
        var selection = new SelectionState();
        var finder = Finder(source, selection);

        var (ranked, _) = finder.Find(null);
        Assert.Equal(1, ranked?.Pid);
        Assert.Equal([1, 2], source.Bound);
        Assert.Single(source.Released); // the one not chosen

        selection.Set(new InstanceSelection(new SelectionMessage([], new InstanceRef(2, FakeSource.StartOf(2)))));
        source.Bound.Clear();
        var (pinned, reason) = finder.Find(null);
        Assert.Equal(2, pinned?.Pid);
        Assert.Equal([2], source.Bound); // the pin binds only its own process
        Assert.Contains("the tray", reason, StringComparison.Ordinal);

        selection.Set(new InstanceSelection(new SelectionMessage([new InstanceRef(1, FakeSource.StartOf(1)), new InstanceRef(2, FakeSource.StartOf(2))])));
        source.Bound.Clear();
        Assert.Null(finder.Find(null).Instance);
        Assert.Empty(source.Bound);
    }

    [Fact]
    public void The_attached_instance_is_asked_through_its_own_object_and_handed_back_when_it_ranks_first()
    {
        var source = new FakeSource(1, 2);
        source.Active.Add(1);
        var current = new AttachedInstance(1, FakeSource.StartOf(1), "34.0.0", new object());

        var (found, _) = Finder(source, new SelectionState()).Find(null, current);

        Assert.Same(current, found);
        Assert.Equal([1], source.AskedAttached);
        Assert.Equal([2], source.Bound); // its moniker is never bound a second time
        Assert.DoesNotContain(current.App, source.Released);
        Assert.Single(source.Released);
    }

    [Fact]
    public void The_attached_instance_is_never_released_when_another_ranks_first()
    {
        var source = new FakeSource(1, 2);
        source.Active.Add(2);
        var current = new AttachedInstance(1, FakeSource.StartOf(1), "34.0.0", new object());

        var (found, _) = Finder(source, new SelectionState()).Find(null, current);

        Assert.Equal(2, found?.Pid);
        Assert.NotSame(current, found);
        Assert.Empty(source.Released);
    }

    [Fact]
    public void An_instance_answering_as_another_process_is_asked_nothing_more()
    {
        var app = StandIn.Create<ISldWorks>(("GetProcessID", _ => 8));

        var (candidate, handed) = SolidWorksFinder.ProbeApp(7, app, _ => Started);

        Assert.Null(handed);
        Assert.Contains("answers as PID 8", candidate.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_exact_worker_never_probes_a_lost_or_reused_pid_after_ranking(bool reused)
    {
        var source = new FakeSource(1, 2);
        var reads = 0;
        source.ReadStart = pid => pid == 2 && ++reads > 1
            ? reused ? FakeSource.StartOf(2).AddTicks(1) : null
            : FakeSource.StartOf(pid);
        var selection = new SelectionState(new InstanceSelection(new SelectionMessage([], AllowedOnly: [new(2, FakeSource.StartOf(2))])));

        Assert.Null(Finder(source, selection).Find(2).Instance);
        Assert.Empty(source.Bound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_exact_worker_releases_a_probed_app_when_its_pid_no_longer_matches(bool reused)
    {
        var source = new FakeSource(1, 2);
        source.ReadStart = pid => source.Bound.Contains(pid)
            ? reused ? FakeSource.StartOf(pid).AddTicks(1) : null
            : FakeSource.StartOf(pid);
        var selection = new SelectionState(new InstanceSelection(new SelectionMessage([], AllowedOnly: [new(2, FakeSource.StartOf(2))])));

        var (instance, reason) = Finder(source, selection).Find(2);

        Assert.Null(instance);
        Assert.Contains("allowed SolidWorks process generation", reason, StringComparison.Ordinal);
        Assert.Equal([2], source.Bound);
        Assert.Single(source.Released);
    }

    [Fact]
    public void An_exact_worker_rejects_a_rot_result_with_a_different_process_generation()
    {
        var source = new FakeSource(1, 2) { ReadProbeStart = pid => FakeSource.StartOf(pid).AddTicks(1) };
        var selection = new SelectionState(new InstanceSelection(new SelectionMessage([], AllowedOnly: [new(2, FakeSource.StartOf(2))])));

        Assert.Null(Finder(source, selection).Find(2).Instance);
        Assert.Equal([2], source.Bound);
        Assert.Single(source.Released);
    }

    private static SolidWorksFinder Finder(FakeSource source, SelectionState selection) =>
        new(new TestLog(), selection, isRunning: (_, _) => true, source: source);

    /// <summary>A Running Object Table of stand-ins: records what is bound, asked and released.</summary>
    private sealed class FakeSource(params int[] pids) : ISolidWorksSource
    {
        public List<int> Bound { get; } = [];

        public List<int> AskedAttached { get; } = [];

        public List<object> Released { get; } = [];

        public HashSet<int> Active { get; } = [];

        public Func<int, DateTimeOffset?> ReadStart { get; set; } = pid => StartOf(pid);

        public Func<int, DateTimeOffset?> ReadProbeStart { get; init; } = pid => StartOf(pid);

        public static DateTimeOffset StartOf(int pid) => Started.AddMinutes(pid);

        public IReadOnlyList<RunningObjectTable.Entry> Entries() => [.. pids.Select(p => new RunningObjectTable.Entry(p, $"SolidWorks_PID_{p}"))];

        public DateTimeOffset? StartTimeOf(int pid) => ReadStart(pid);

        public (InstanceCandidate Candidate, object? App) Probe(RunningObjectTable.Entry entry)
        {
            Bound.Add(entry.Pid);
            return (Candidate(entry.Pid), new object());
        }

        public InstanceCandidate ProbeAttached(AttachedInstance instance)
        {
            AskedAttached.Add(instance.Pid);
            return Candidate(instance.Pid);
        }

        public void Release(object app) => Released.Add(app);

        private InstanceCandidate Candidate(int pid) => new(pid, "34.0.0", Active.Contains(pid), ReadProbeStart(pid));
    }
}
