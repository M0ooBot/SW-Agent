using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class PackagedDryRunTests
{
    private const string Source = @"C:\Work\incoming";
    private const string Output = @"C:\Work\converted";
    private static readonly object Args = new { sourceFolder = Source, outputFolder = Output };

    [Fact]
    public async Task A_real_package_dry_run_holds_the_write_slot_and_binds_its_exact_scope_without_confirmation()
    {
        await using var bridge = await Start("--fake-package-dry-run");
        await using var owner = await bridge.ConnectAsync();
        await using var peer = await bridge.ConnectAsync();
        var (result, isError) = await owner.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = "convert-step", @params = Args, dryRun = true });
        Assert.False(isError, result.ToJsonString());
        var id = result["id"]!.GetValue<string>();
        var (status, _) = await peer.CallAsync("sw_status", new { });
        Assert.Equal(id, status["writeChange"]!["changeId"]!.GetValue<string>());
        var (busy, busyError) = await peer.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = "convert-step", @params = Args, dryRun = true });
        Assert.True(busyError);
        Assert.Equal("write_busy", busy["error"]!["code"]!.GetValue<string>());
        Assert.Equal(id, busy["busy"]!["changeId"]!.GetValue<string>());
        Assert.Equal(status["writeChange"]!["session"]!.GetValue<string>(), busy["busy"]!["session"]!.GetValue<string>());
        var (denied, cancelError) = await peer.CallAsync("sw_cancel", new { id });
        Assert.True(cancelError);
        Assert.Equal("not_owner", denied["error"]!["code"]!.GetValue<string>());

        var terminal = await Final(owner, id);
        Assert.True(terminal["ok"]!.GetValue<bool>(), terminal.ToJsonString());
        Assert.True(terminal["dryRun"]!.GetValue<bool>());
        Assert.Equal("ok", terminal["outcome"]!.GetValue<string>());
        Assert.Equal(Path.Combine(bridge.DataRoot.BackupsDir, id), terminal["backupDir"]!.GetValue<string>());
        Assert.Equal(Source, terminal["parameters"]!["sourceFolder"]!.GetValue<string>());
        Assert.Equal(Output, terminal["parameters"]!["outputFolder"]!.GetValue<string>());
        Assert.True(terminal["parameters"]!["recurse"]!.GetValue<bool>());
        Assert.Equal(CurrentState.Read(bridge.DataRoot.CurrentJsonPath)!.CurrentManifestSha256,
            terminal["manifestSha256"]!.GetValue<string>());
        Assert.Equal(PackageWriteBinding.SupportedScriptSha256, terminal["scriptSha256"]!.GetValue<string>());
        var durable = bridge.Host.Changes.Find(id)!;
        Assert.Equal(VerifiedScriptRequest.PackageTool, durable.Tool);
        Assert.Equal([ChangeStage.Queued, ChangeStage.Preflight, ChangeStage.Backup, ChangeStage.Acting, ChangeStage.Verifying, ChangeStage.Done],
            durable.Stages.Select(step => step.Stage));
        Assert.Equal(terminal["planHash"]!.GetValue<string>(), PackageDryRunActRequest.Parse(durable.Approval!.Value).PlanHash);
        Assert.False(durable.UndoAvailable);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Theory]
    [InlineData("--fake-package-dry-run-writes", "verify_failed", "Unexpected write")]
    [InlineData("--fake-package-dry-run", "verify_incomplete", "did not complete verification")]
    [InlineData("--fake-package-dry-run-unsealed", "verify_incomplete", "did not complete verification")]
    [InlineData("--fake-package-dry-run-cancelled", "cancelled", "was cancelled")]
    public async Task A_changed_or_interrupted_dry_run_reports_failure_and_keeps_its_backup(string mode, string code, string detail)
    {
        var flags = mode == "--fake-package-dry-run" ? new[] { mode, "--fake-stop-after-acting" } : [mode];
        await using var bridge = await Start(flags);
        await using var client = await bridge.ConnectAsync();
        var (pending, _) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = "convert-step", @params = Args, dryRun = true });
        var id = (pending["id"] ?? pending["changeId"])!.GetValue<string>();
        var result = await Final(client, id);
        Assert.Equal(code, result["error"]!["code"]!.GetValue<string>());
        Assert.Contains(detail, result["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(result["dryRun"]!.GetValue<bool>());
        Assert.NotNull(result["backupDir"]);
        Assert.False(bridge.Host.Changes.Find(id)!.UndoAvailable);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task Non_dry_and_incomplete_parameters_refuse_before_admission()
    {
        await using var bridge = await Start("--fake-package-dry-run");
        await using var client = await bridge.ConnectAsync();
        var (live, liveError) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = "convert-step", @params = Args, dryRun = false });
        Assert.True(liveError);
        Assert.Contains("dryRun: true", live["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var (bad, badError) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = "convert-step", @params = new { sourceFolder = Source }, dryRun = true });
        Assert.True(badError);
        Assert.Contains("outputFolder", bad["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task A_worker_without_the_capability_refuses_the_valid_package_and_a_tampered_file_fails_hash_validation()
    {
        await using var bridge = await Start();
        await using var client = await bridge.ConnectAsync();
        var request = new { id = "convert-step", @params = Args, dryRun = true };
        var (missing, _) = await client.CallAsync(VerifiedScriptRequest.PackageTool, request);
        Assert.Equal("preflight_failed", missing["error"]!["code"]!.GetValue<string>());
        var path = Path.Combine(bridge.DataRoot.SkillsVersionDir(KnowledgePin.Compiled.Version.ToString()),
            "scripts", "convert-step", "script.csx");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        var (tampered, _) = await client.CallAsync(VerifiedScriptRequest.PackageTool, request);
        Assert.Equal("preflight_failed", tampered["error"]!["code"]!.GetValue<string>());
        Assert.Contains("no longer matches", tampered["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restarted_dry_run_does_not_claim_verification_or_dispatch_a_rollback(bool verifying)
    {
        var id = string.Empty;
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            BeforeStart = data =>
            {
                InstallPinned(data);
                var pin = KnowledgePin.Compiled;
                var script = Path.Combine(data.SkillsVersionDir(pin.Version.ToString()), "scripts", PackageWriteBinding.SupportedId);
                var binding = new PackageWriteBinding(pin.Version.ToString(),
                    CurrentState.Read(data.CurrentJsonPath)!.CurrentManifestSha256!, PackageWriteBinding.SupportedScriptSha256,
                    File.ReadAllText(Path.Combine(script, "script.csx")), File.ReadAllText(Path.Combine(script, "script.json")),
                    PackageWriteBinding.BindParameters(JsonSerializer.SerializeToElement(Args), CallerInfo.Windows), true);
                var store = new ChangeHistory(data.ChangesDir, TimeProvider.System);
                var owner = new ChangeOwner("original-session", "test agent");
                var instance = new InstanceRef(4242, DateTimeOffset.UtcNow);
                Assert.True(store.TryAdmit(owner, new ChangeInstance(instance.Pid, instance.Start), VerifiedScriptRequest.PackageTool,
                    "Interrupted dry run", JsonSerializer.SerializeToElement(Args), out var record, ChangePolicy.Admitted(SafetyMode.Guarded)));
                id = record.Id;
                var plan = new PackageDryRunPlan(instance, binding, binding.Parameters);
                var request = new PackageDryRunActRequest(id, owner.SessionId, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
                store.Advance(id, ChangeStage.Queued, ChangeStage.Preflight);
                store.Advance(id, ChangeStage.Preflight, ChangeStage.Backup, request.ToPayload());
                store.Advance(id, ChangeStage.Backup, ChangeStage.Acting);
                if (verifying)
                    store.Advance(id, ChangeStage.Acting, ChangeStage.Verifying);
            },
        });
        await using var client = await bridge.ConnectAsync();
        var final = await Final(client, id);
        Assert.Equal("verify_incomplete", final["outcome"]!.GetValue<string>());
        Assert.True(final["dryRun"]!.GetValue<bool>());
        Assert.Equal(Path.Combine(bridge.DataRoot.BackupsDir, id), final["backupDir"]!.GetValue<string>());
        Assert.False(bridge.Host.Changes.Find(id)!.UndoAvailable);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    private static async Task<BridgeUnderTest> Start(params string[] flags)
    {
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            BeforeStart = InstallPinned,
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WorkerArgs = ["--fake-attached", "4242", .. flags],
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the packaged dry-run test worker");
        return bridge;
    }

    private static void InstallPinned(DataRoot data)
    {
        var pin = KnowledgePin.Compiled;
        var verified = PackageVerifier.Verify(data, RealPackageFixture.PinnedZip(pin), pin.Version, BuiltKit.Version, VerifierLimits.Default);
        var store = new KnowledgeStore(data, pin, BuiltKit.Version, new MemoryLog());
        store.Install(verified.Folder, pin.Version.ToString(), CurrentState.Empty, null, verified.Package.PackageJsonSha256);
    }

    private static async Task<JsonObject> Final(BridgeUnderTest.Client client, string id)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var (result, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 });
            if (result["pending"] is null)
                return result;
        }
        throw new TimeoutException("The packaged dry run did not finish.");
    }
}
