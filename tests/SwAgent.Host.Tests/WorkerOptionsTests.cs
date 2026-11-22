using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>The worker's command line (SPEC/01 §2, SPEC/02 §4.1): test switches in Debug builds only; <c>--slot</c> required.</summary>
public sealed class WorkerOptionsTests
{
    private const string Pipe = "SwAgent-worker-0123456789abcdef0123456789abcdef";

    [Fact]
    public void The_pipe_alone_is_a_release_command_line()
    {
        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user"], testSwitchesAllowed: false);
        Assert.Equal(new WorkerOptions(Pipe), options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_build_takes_recovering_from_the_bridge(bool testSwitchesAllowed)
    {
        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering"], testSwitchesAllowed);
        Assert.Equal(new WorkerOptions(Pipe, Recovering: true), options);
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering", "--recovering"], testSwitchesAllowed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_build_takes_the_instance_a_recovering_worker_waits_for(bool testSwitchesAllowed)
    {
        var started = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var text = SwAgent.Core.Ipc.Endpoints.FormatInstance(4242, started);
        Assert.Equal("4242@" + started.UtcTicks, text);

        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering", "--recovering-instance", text], testSwitchesAllowed);

        Assert.Equal(new WorkerOptions(Pipe, Recovering: true, RecoveringInstance: (4242, started)), options);
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering-instance", text], testSwitchesAllowed)); // only with --recovering
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering", "--recovering-instance", "4242"], testSwitchesAllowed));
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--recovering", "--recovering-instance", "-1@5"], testSwitchesAllowed));
    }

    [Fact]
    public void Debug_builds_take_the_test_switches()
    {
        var options = WorkerOptions.Parse(
            ["--pipe", Pipe, "--slot", "user", "--instance", "smoke", "--sw-pid", "4242", "--test-crash-at-start", "--test-delay-open", "2.5", "--test-sleep-job"],
            testSwitchesAllowed: true);
        Assert.Equal(new WorkerOptions(Pipe, "smoke", 4242, true, TimeSpan.FromSeconds(2.5), true), options);
    }

    [Fact]
    public void Work_delay_does_not_change_the_inside_gate_recovery_delay()
    {
        var options = WorkerOptions.Parse(
            ["--pipe", Pipe, "--slot", "user", "--test-delay-open", "2.5", "--test-delay-work", "4"],
            testSwitchesAllowed: true);

        Assert.Equal(TimeSpan.FromSeconds(2.5), options.TestDelayOpen);
        Assert.Equal(TimeSpan.FromSeconds(4), options.TestDelayWork);
    }

    [Theory]
    [InlineData("--sw-pid", "4242")]
    [InlineData("--instance", "smoke")]
    [InlineData("--test-crash-at-start", null)]
    [InlineData("--test-delay-open", "5")]
    [InlineData("--test-delay-work", "5")]
    [InlineData("--test-sleep-job", null)]
    public void Release_builds_refuse_every_test_switch(string name, string? value)
    {
        string[] args = value is null ? ["--pipe", Pipe, "--slot", "user", name] : ["--pipe", Pipe, "--slot", "user", name, value];
        var ex = Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(args, testSwitchesAllowed: false));
        Assert.Contains("Release", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("--pipe")]
    [InlineData("--pipe", "other-pipe")]
    [InlineData("--pipe", "SwAgent-worker-")]
    [InlineData("--pipe", "SwAgent-worker-xyz", "--slot", "user")]
    [InlineData("--pipe", Pipe)]
    [InlineData("--pipe", Pipe, "--slot")]
    [InlineData("--pipe", Pipe, "--slot", "study")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--slot", "user")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--selection", "{}")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--selection", "not json")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--selection", """{"excluded":[{"pid":0,"start":"2026-11-18T08:00:00+00:00"}]}""")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--pipe", Pipe)]
    [InlineData("--pipe", Pipe, "--slot", "user", "--sw-pid", "0")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--sw-pid", "abc")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--instance", "Smoke")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--test-delay-open", "0")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--sw-pid", "--test-sleep-job")]
    [InlineData("--pipe", Pipe, "--slot", "user", "--verbose")]
    public void Bad_command_lines_are_refused(params string[] args) =>
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(args, testSwitchesAllowed: true));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_build_takes_its_slot_and_a_selection_without_an_allow_list(bool testSwitchesAllowed)
    {
        var start = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var selection = new SelectionMessage([new InstanceRef(11, start)], new InstanceRef(10, start));

        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--selection", selection.ToCommandLine()], testSwitchesAllowed);

        Assert.Equal(SlotId.User, options.Slot);
        Assert.Equal(new InstanceRef(10, start), options.Selection.Pinned);
        Assert.Equal([new InstanceRef(11, start)], options.Selection.Excluded);
        Assert.Null(options.Selection.AllowedOnly);
        Assert.Same(SelectionMessage.None, WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user"], testSwitchesAllowed).Selection);
    }

    [Fact]
    public void A_study_worker_in_any_build_requires_one_exact_owned_process_generation()
    {
        var owned = new InstanceRef(4242, DateTimeOffset.UnixEpoch);
        var selection = new SelectionMessage([], AllowedOnly: [owned]).ToCommandLine();
        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "study", "--selection", selection], testSwitchesAllowed: false);
        Assert.Equal(SlotId.Study, options.Slot);
        Assert.Equal(owned, Assert.Single(options.Selection.AllowedOnly!));

        var ambiguous = new SelectionMessage([], AllowedOnly: [owned, owned with { Start = owned.Start.AddTicks(1) }]).ToCommandLine();
        Assert.Throws<ArgumentException>(() =>
            WorkerOptions.Parse(["--pipe", Pipe, "--slot", "study", "--selection", ambiguous], testSwitchesAllowed: false));
    }

    [Fact]
    public void Test_slots_and_allow_lists_are_debug_only()
    {
        var allowNone = new SelectionMessage([], AllowedOnly: []).ToCommandLine();
        Assert.Contains("Debug", Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "user", "--selection", allowNone], testSwitchesAllowed: false)).Message, StringComparison.Ordinal);
        Assert.Contains("Debug", Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--slot", "test-1"], testSwitchesAllowed: false)).Message, StringComparison.Ordinal);

        var options = WorkerOptions.Parse(["--pipe", Pipe, "--slot", "test-1", "--selection", allowNone], testSwitchesAllowed: true);
        Assert.Equal(SlotId.Test(1), options.Slot);
        Assert.Empty(options.Selection.AllowedOnly!);
    }

    [Fact]
    public void This_build_takes_test_switches_only_in_debug()
    {
#if DEBUG
        Assert.True(WorkerOptions.TestSwitchesAllowed);
#else
        Assert.False(WorkerOptions.TestSwitchesAllowed);
#endif
    }
}
