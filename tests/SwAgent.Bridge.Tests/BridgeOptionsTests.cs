using SwAgent.Bridge.Knowledge;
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
    public void First_run_agent_setup_opens_only_on_an_interactive_launch()
    {
        Assert.True(BridgeOptions.Parse(["--first-run-agent-setup"], testSwitchesAllowed: false).FirstRunAgentSetup);
        Assert.False(BridgeOptions.Parse([], testSwitchesAllowed: false).FirstRunAgentSetup);
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(
            ["--first-run-agent-setup", "--started-by-task"], testSwitchesAllowed: false));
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
    public void Outside_gate_work_delay_is_forwarded_independently()
    {
        var options = BridgeOptions.Parse(["--test-delay-open", "2", "--test-delay-work", "3.5"], testSwitchesAllowed: true);

        Assert.Equal(TimeSpan.FromSeconds(2), options.TestDelayOpen);
        Assert.Equal(TimeSpan.FromSeconds(3.5), options.TestDelayWork);
        Assert.Equal(["--test-delay-open", "2", "--test-delay-work", "3.5"], options.WorkerArguments());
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
    [InlineData("--test-delay-work", "-1")]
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
    [InlineData("--test-approve-writes", null)]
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

#if DEBUG
    [Fact]
    public void Dev_write_approval_requires_an_explicit_visible_instance_and_one_bound_generation()
    {
        string[] valid = ["--instance", "approval-smoke", "--test-commands", "--test-approve-writes",
            "--sw-pid", "42", "--test-allow", "42@123"];
        var options = BridgeOptions.Parse(valid, testSwitchesAllowed: true);
        Assert.True(options.TestApproveWrites);
        Assert.DoesNotContain("--test-approve-writes", options.WorkerArguments());
        Assert.False(BridgeOptions.Parse([.. valid.Where(arg => arg != "--test-approve-writes")],
            testSwitchesAllowed: true).TestApproveWrites);
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(valid[2..], testSwitchesAllowed: true));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse([.. valid, "--test-headless"], testSwitchesAllowed: true));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse([.. valid[..^1], "41@123"], testSwitchesAllowed: true));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse([.. valid, "--test-allow", "43@123"], testSwitchesAllowed: true));
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse([.. valid.Where(arg => arg != "--test-commands")], testSwitchesAllowed: true));
    }
#endif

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
        Assert.Empty(BridgeOptions.RestartCommandLine(["--first-run-agent-setup"]));
        Assert.Equal(@"--write-tools-json ""C:\a b\t.json"" """" ""q\""x"" tail\", BridgeOptions.RestartCommandLine(["--write-tools-json", @"C:\a b\t.json", "", "q\"x", "tail\\"]));
    }

    [Fact]
    public void A_switch_given_twice_is_refused() =>
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(["--test-sleep-job", "--test-sleep-job"], testSwitchesAllowed: true));

    [Fact]
    public void Allow_lists_test_slots_and_their_pids_are_read_and_may_repeat()
    {
        var start = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var instance = Core.Ipc.Endpoints.FormatInstance(4242, start);
        var options = BridgeOptions.Parse(
            ["--sw-pid", "11", "--test-allow", instance, "--test-allow", Core.Ipc.Endpoints.FormatInstance(4343, start), "--test-jobs", "--test-commands",
             "--test-slots", "2", "--test-slot-sw-pid", "test-1=22", "--test-slot-sw-pid", "test-2=33"],
            testSwitchesAllowed: true);

        Assert.Equal([new Core.Ipc.InstanceRef(4242, start), new Core.Ipc.InstanceRef(4343, start)], options.AllowedOnly);
        Assert.True(options.TestJobs);
        Assert.Equal([Core.SlotId.User, Core.SlotId.Test(1), Core.SlotId.Test(2)], options.Slots);
        Assert.Equal(["--sw-pid", "11"], options.WorkerArguments(Core.SlotId.User));
        Assert.Equal(["--sw-pid", "22"], options.WorkerArguments(Core.SlotId.Test(1)));
        Assert.Equal(["--sw-pid", "33"], options.WorkerArguments(Core.SlotId.Test(2)));
        Assert.Empty(BridgeOptions.Parse(["--test-allow-none", "--test-jobs"], testSwitchesAllowed: true).AllowedOnly!);
    }

    [Theory]
    [InlineData("--test-commands")]
    [InlineData("--test-jobs")]
    [InlineData("--test-slots", "1", "--test-slot-sw-pid", "test-1=5")]
    public void A_bridge_a_test_drives_needs_sw_pid_or_an_allow_list(params string[] args)
    {
        // SPEC/02 §2: its workers must reach no SolidWorks the test did not choose.
        var ex = Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: true));
        Assert.Contains("--sw-pid, --test-allow or --test-allow-none", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(BridgeOptions.Parse([.. args, "--test-allow-none"], testSwitchesAllowed: true));
        Assert.NotNull(BridgeOptions.Parse([.. args, "--sw-pid", "9"], testSwitchesAllowed: true));
    }

    [Theory]
    [InlineData("a test slot with neither its own pid nor an allow list", "--sw-pid", "9", "--test-slots", "1")]
    [InlineData("a pid for a slot that is not there", "--sw-pid", "9", "--test-slots", "1", "--test-slot-sw-pid", "test-2=5")]
    [InlineData("a pid given twice for one slot", "--sw-pid", "9", "--test-slots", "1", "--test-slot-sw-pid", "test-1=5", "--test-slot-sw-pid", "test-1=6")]
    [InlineData("the user slot named as a test slot", "--sw-pid", "9", "--test-slots", "1", "--test-slot-sw-pid", "user=5")]
    [InlineData("both allow forms", "--test-allow-none", "--test-allow", "1@2026-11-18T08:00:00.0000000+00:00")]
    [InlineData("an allow entry that is not pid@start", "--test-allow", "1234")]
    [InlineData("too many test slots", "--sw-pid", "9", "--test-allow-none", "--test-slots", "9")]
    public void Bad_slot_and_allow_switches_are_refused(string why, params string[] args)
    {
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: true));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Fact]
    public void A_generation_reservation_requires_one_start_time_and_one_test_slot()
    {
        string[] valid = ["--test-allow", "42@123", "--test-slots", "2", "--test-slot-sw-pid", "test-1=42"];
        var config = BridgeConfig.ForProduct(BridgeOptions.Parse(valid, testSwitchesAllowed: true), new MemoryLog());
        using var knowledge = config.Knowledge;
        Assert.Equal(new Core.Ipc.InstanceRef(42, new DateTimeOffset(123, TimeSpan.Zero)), config.TestSlots[0].ReservedInstance);
        Assert.Null(config.TestSlots[1].ReservedInstance);
        var ambiguous = Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(
            [.. valid, "--test-allow", "42@124"], testSwitchesAllowed: true));
        Assert.Contains("single --test-allow generation", ambiguous.Message, StringComparison.Ordinal);
        var shared = Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(
            [.. valid, "--test-slot-sw-pid", "test-2=42"], testSwitchesAllowed: true));
        Assert.Contains("reserved by only one slot", shared.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--test-jobs")]
    [InlineData("--test-allow-none")]
    [InlineData("--test-slots", "1")]
    public void A_release_build_refuses_the_test_jobs_allow_and_slot_switches(params string[] args)
    {
        var ex = Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: false));
        Assert.Contains("Release", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_product_config_gives_each_test_slot_its_own_worker_and_the_debug_tools()
    {
        var config = BridgeConfig.ForProduct(
            BridgeOptions.Parse(["--instance", FakeWorkers.NewInstance(), "--sw-pid", "11", "--test-slots", "1", "--test-slot-sw-pid", "test-1=22", "--test-jobs"], testSwitchesAllowed: true),
            new MemoryLog());
        using var knowledge = config.Knowledge;
        var slot = Assert.Single(config.TestSlots);
        Assert.Equal(Core.SlotId.Test(1), slot.Id);
        Assert.Equal(Core.SlotId.Test(1), slot.Supervisor.Launch.Slot);
        Assert.Contains("22", slot.Supervisor.Launch.Arguments);
        Assert.NotNull(config.PinRefused); // --sw-pid wins over a pin
        Assert.NotNull(config.Catalog.Find(Bridge.Mcp.ToolCatalog.TestJobTool));
        Assert.Contains("\"slot\"", config.Catalog.Find("sw_query")!.InputSchema.GetRawText(), StringComparison.Ordinal);
    }

    private const string Digest = "sha256:83ef6f9de027bc1d5267168de907190a2d72c50995d85734bddf18c26b7aa456";

    [Fact]
    public void The_knowledge_switches_are_read()
    {
        var options = BridgeOptions.Parse(
            ["--instance", "e2e", "--test-knowledge-feed", "http://localhost:4242", "--test-knowledge-pin", "v2.0.0 " + Digest, "--test-kit-version", "0.2.0"],
            testSwitchesAllowed: true);
        Assert.Equal(("http://localhost:4242", "v2.0.0 " + Digest, "0.2.0"), (options.TestKnowledgeFeed, options.TestKnowledgePin, options.TestKitVersion));

        var updates = KnowledgeUpdaterOptions.ForBridge(options);
        Assert.True(updates.Source!.TestFeed);
        Assert.Equal("http://localhost:4242/releases/latest", updates.Source.LatestUrl.ToString());
        Assert.Equal("v2.0.0", updates.Pin.Tag);
        Assert.Equal("0.2.0", updates.Kit.Text);
        Assert.EndsWith(" (Kit 0.2.0)", updates.RefusalKey, StringComparison.Ordinal); // a refusal by the built Kit is offered again

        Assert.Equal(@"C:\p.zip", BridgeOptions.Parse(["--install-knowledge-zip", @"C:\p.zip", "--instance", "smoke"], testSwitchesAllowed: true).InstallKnowledgeZipPath);
    }

    [Fact]
    public void A_test_instance_without_the_feed_has_no_knowledge_source_and_the_product_has_github()
    {
        Assert.Null(KnowledgeUpdaterOptions.ForBridge(BridgeOptions.Parse(["--instance", "e2e"], testSwitchesAllowed: true)).Source);
        var product = KnowledgeUpdaterOptions.ForBridge(BridgeOptions.Parse([], testSwitchesAllowed: false));
        Assert.Equal(KnowledgeSource.GitHubApi, product.Source!.ApiBase);
        Assert.Equal(KnowledgePin.Compiled.Tag, product.Pin.Tag);
        Assert.Equal(BuiltKit.Version.Text, product.Kit.Text);
        Assert.Null(BridgeConfig.ForProduct(BridgeOptions.Parse(["--instance", FakeWorkers.NewInstance()], testSwitchesAllowed: true), new MemoryLog()).KnowledgeUpdates.Source);
    }

    [Fact]
    public void Install_pinned_knowledge_is_accepted_by_every_build_and_the_rest_only_by_debug()
    {
        Assert.True(BridgeOptions.Parse(["--install-pinned-knowledge"], testSwitchesAllowed: false).InstallPinnedKnowledge);
        foreach (var args in new[] { new[] { "--install-knowledge-zip", "a.zip" }, ["--test-knowledge-feed", "http://localhost:4242"], ["--test-kit-version", "0.2.0"] })
            Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: false));
    }

    [Theory]
    [InlineData("--install-pinned-knowledge", "--install-knowledge-zip", "a.zip")]
    [InlineData("--install-pinned-knowledge", "--dump-tools", "t.json")]
    [InlineData("--install-knowledge-zip", "a.zip", "--write-tools-json", "t.json")]
    [InlineData("--test-knowledge-pin", "v2.0.0 " + Digest)]
    [InlineData("--test-knowledge-feed", "https://localhost:4242")]
    [InlineData("--test-knowledge-feed", "http://localhost")]
    [InlineData("--test-knowledge-feed", "http://example.com:4242")]
    [InlineData("--test-knowledge-feed", "http://localhost:4242", "--test-knowledge-pin", "2.0.0 " + Digest)]
    [InlineData("--test-kit-version", "1.0")]
    [InlineData("--install-pinned-knowledge", "--instance", "e2e")]
    public void Bad_knowledge_switches_are_refused(params string[] args) =>
        Assert.Throws<ArgumentException>(() => BridgeOptions.Parse(args, testSwitchesAllowed: true));
}
