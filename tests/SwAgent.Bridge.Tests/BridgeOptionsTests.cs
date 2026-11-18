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
    public void A_switch_given_twice_is_refused() =>
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--test-sleep-job", "--test-sleep-job"], testSwitchesAllowed: true));
}
