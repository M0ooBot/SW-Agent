using SwAgent.Bridge.Tests.Support;
using Xunit;

namespace SwAgent.Bridge.Tests;

/// <summary>The bridge's command line (SPEC/01 §2, §11).</summary>
public sealed class BridgeOptionsTests
{
    [Fact]
    public void No_arguments_runs_the_bridge()
    {
        var options = BridgeOptions.Parse([], testSwitchesAllowed: false);
        Assert.Null(options.DumpToolsPath);
        Assert.Null(options.Instance);
        Assert.Empty(options.WorkerArguments());
    }

    [Fact]
    public void The_product_starts_the_worker_from_the_worker_folder()
    {
        var config = BridgeConfig.ForProduct(new BridgeOptions(Instance: FakeWorkers.NewInstance()), new MemoryLog());
        using var knowledge = config.Knowledge;
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "worker", "SwAgent.Host.exe"), config.Supervisor.Launch.ExePath);
        // The tests' fake worker sits in that same place.
        Assert.Equal(config.Supervisor.Launch.ExePath, FakeWorkers.ExePath);
        Assert.True(File.Exists(FakeWorkers.ExePath), FakeWorkers.ExePath);
    }

    [Fact]
    public void Dump_tools_is_accepted_by_every_build()
    {
        Assert.Equal(@"C:\t.json", BridgeOptions.Parse(["--dump-tools", @"C:\t.json"], testSwitchesAllowed: false).DumpToolsPath);
    }

    [Fact]
    public void Test_switches_are_forwarded_to_the_worker()
    {
        var options = BridgeOptions.Parse(
            ["--instance", "smoke-1", "--sw-pid", "4242", "--test-crash-at-start", "--test-delay-open", "2.5", "--test-sleep-job"],
            testSwitchesAllowed: true);
        Assert.Equal("smoke-1", options.Instance);
        Assert.Equal(
            ["--instance", "smoke-1", "--sw-pid", "4242", "--test-crash-at-start", "--test-delay-open", "2.5", "--test-sleep-job"],
            options.WorkerArguments());
    }

    [Fact]
    public void Headless_is_the_bridges_own_switch_not_the_workers()
    {
        var options = BridgeOptions.Parse(["--instance", "e2e-1", "--test-headless"], testSwitchesAllowed: true);
        Assert.True(options.TestHeadless);
        Assert.Equal(["--instance", "e2e-1"], options.WorkerArguments());
    }

    [Theory]
    [InlineData("--instance", "smoke")]
    [InlineData("--sw-pid", "1")]
    [InlineData("--test-sleep-job", null)]
    [InlineData("--test-headless", null)]
    public void A_release_build_refuses_test_switches(string name, string? value)
    {
        string[] args = value is null ? [name] : [name, value];
        var ex = Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: false));
        Assert.Contains("Release", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--instance", "Smoke")]
    [InlineData("--sw-pid", "0")]
    [InlineData("--test-delay-open", "-1")]
    [InlineData("--frobnicate", null)]
    [InlineData("--dump-tools", null)]
    public void Bad_arguments_are_refused(string name, string? value)
    {
        string[] args = value is null ? [name] : [name, value];
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: true));
    }

    [Fact]
    public void Write_tools_json_and_started_by_task_are_accepted_by_every_build()
    {
        var options = BridgeOptions.Parse(["--write-tools-json", @"C:\t.json", "--started-by-task"], testSwitchesAllowed: false);
        Assert.Equal(@"C:\t.json", options.WriteToolsJsonPath);
        Assert.True(options.StartedByTask);
    }

    [Theory]
    [InlineData("--test-commands", null)]
    [InlineData("--test-crash-after", "70")]
    public void A_release_build_refuses_the_phase_b_test_switches(string name, string? value)
    {
        string[] args = value is null ? [name] : [name, value];
        Assert.Contains("Release", Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: false)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_commands_need_sw_pid_so_a_driven_bridge_attaches_to_nothing_else()
    {
        Assert.Contains("--sw-pid", Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--instance", "e2e-1", "--test-commands"], testSwitchesAllowed: true)).Message, StringComparison.Ordinal);
        var options = BridgeOptions.Parse(["--instance", "e2e-1", "--sw-pid", "42", "--test-commands"], testSwitchesAllowed: true);
        Assert.True(options.TestCommands);
        Assert.DoesNotContain("--test-commands", options.WorkerArguments());
    }

    [Fact]
    public void Dump_tools_and_write_tools_json_are_separate_runs() =>
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--dump-tools", "a", "--write-tools-json", "b"], testSwitchesAllowed: false));

    [Fact]
    public void A_test_bridge_registers_a_restart_only_with_test_crash_after()
    {
        Assert.True(new BridgeOptions().RegistersRestart);
        Assert.True(new BridgeOptions(StartedByTask: true).RegistersRestart);
        Assert.False(new BridgeOptions(Instance: "e2e-1").RegistersRestart);
        var crashing = BridgeOptions.Parse(["--instance", "e2e-1", "--test-headless", "--test-crash-after", "70"], testSwitchesAllowed: true);
        Assert.Equal(TimeSpan.FromSeconds(70), crashing.TestCrashAfter);
        Assert.True(crashing.RegistersRestart);
    }

    [Fact]
    public void The_restart_command_line_is_the_arguments_quoted_for_windows()
    {
        Assert.Equal("--started-by-task", BridgeOptions.RestartCommandLine(["--started-by-task"]));
        Assert.Equal(@"--write-tools-json ""C:\a b\t.json"" """" ""q\""x"" tail\", BridgeOptions.RestartCommandLine(["--write-tools-json", @"C:\a b\t.json", "", "q\"x", "tail\\"]));
    }

    [Fact]
    public void A_switch_given_twice_is_refused() =>
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--test-sleep-job", "--test-sleep-job"], testSwitchesAllowed: true));
}
