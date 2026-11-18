using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>The worker's command line (SPEC/01 §2): test switches in Debug builds only.</summary>
public sealed class WorkerOptionsTests
{
    private const string Pipe = "SwAgent-worker-0123456789abcdef0123456789abcdef";

    [Fact]
    public void The_pipe_alone_is_a_release_command_line()
    {
        var options = WorkerOptions.Parse(["--pipe", Pipe], testSwitchesAllowed: false);
        Assert.Equal(new WorkerOptions(Pipe), options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_build_takes_recovering_from_the_bridge(bool testSwitchesAllowed)
    {
        var options = WorkerOptions.Parse(["--pipe", Pipe, "--recovering"], testSwitchesAllowed);
        Assert.Equal(new WorkerOptions(Pipe, Recovering: true), options);
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--recovering", "--recovering"], testSwitchesAllowed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_build_takes_the_instance_a_recovering_worker_waits_for(bool testSwitchesAllowed)
    {
        var started = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var text = SwAgent.Core.Ipc.Endpoints.FormatInstance(4242, started);
        Assert.Equal("4242@" + started.UtcTicks, text);

        var options = WorkerOptions.Parse(["--pipe", Pipe, "--recovering", "--recovering-instance", text], testSwitchesAllowed);

        Assert.Equal(new WorkerOptions(Pipe, Recovering: true, RecoveringInstance: (4242, started)), options);
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--recovering-instance", text], testSwitchesAllowed)); // only with --recovering
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--recovering", "--recovering-instance", "4242"], testSwitchesAllowed));
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(["--pipe", Pipe, "--recovering", "--recovering-instance", "-1@5"], testSwitchesAllowed));
    }

    [Fact]
    public void Debug_builds_take_the_test_switches()
    {
        var options = WorkerOptions.Parse(
            ["--pipe", Pipe, "--instance", "smoke", "--sw-pid", "4242", "--test-crash-at-start", "--test-delay-open", "2.5", "--test-sleep-job"],
            testSwitchesAllowed: true);
        Assert.Equal(new WorkerOptions(Pipe, "smoke", 4242, true, TimeSpan.FromSeconds(2.5), true), options);
    }

    [Theory]
    [InlineData("--sw-pid", "4242")]
    [InlineData("--instance", "smoke")]
    [InlineData("--test-crash-at-start", null)]
    [InlineData("--test-delay-open", "5")]
    [InlineData("--test-sleep-job", null)]
    public void Release_builds_refuse_every_test_switch(string name, string? value)
    {
        string[] args = value is null ? ["--pipe", Pipe, name] : ["--pipe", Pipe, name, value];
        var ex = Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(args, testSwitchesAllowed: false));
        Assert.Contains("Release", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("--pipe")]
    [InlineData("--pipe", "other-pipe")]
    [InlineData("--pipe", "SwAgent-worker-")]
    [InlineData("--pipe", "SwAgent-worker-xyz")]
    [InlineData("--pipe", Pipe, "--pipe", Pipe)]
    [InlineData("--pipe", Pipe, "--sw-pid", "0")]
    [InlineData("--pipe", Pipe, "--sw-pid", "abc")]
    [InlineData("--pipe", Pipe, "--instance", "Smoke")]
    [InlineData("--pipe", Pipe, "--test-delay-open", "0")]
    [InlineData("--pipe", Pipe, "--sw-pid", "--test-sleep-job")]
    [InlineData("--pipe", Pipe, "--verbose")]
    public void Bad_command_lines_are_refused(params string[] args) =>
        Assert.Throws<ArgumentException>(() => WorkerOptions.Parse(args, testSwitchesAllowed: true));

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
