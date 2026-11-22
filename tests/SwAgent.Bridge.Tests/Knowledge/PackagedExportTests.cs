using System.Text.Json.Nodes;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class PackagedExportTests
{
    private const string Script = PackagedFileProvenance.ScriptId;
    private const string Source = @"C:\Work\sample.SLDPRT";
    private const string Output = @"C:\Work\export";
    private const string FileName = "sample.step";
    private const string Roles = """
        [
          {"name":"targets","type":"files","required":true,"role":"targets"},
          {"name":"output","type":"folder","required":true,"role":"output"},
          {"name":"fileName","type":"string","required":true}
        ]
        """;
    private static readonly object Args = new { targets = new[] { Source }, output = Output, fileName = FileName };

    [Fact]
    public async Task An_unverified_packaged_export_and_its_undo_each_bind_provenance_before_confirmation()
    {
        var presenter = new Presenter();
        var actual = Environment.GetEnvironmentVariable("SWAGENT_TEST_CLOSED_STEP_PACKAGE");
        await using var bridge = await Start(presenter, data =>
        {
            if (actual is null)
                Install(data, []);
            else
                InstallZip(data, actual);
        });
        await using var client = await bridge.ConnectAsync(clientName: "packaged export test client");
        var id = await Submit(client);
        var (review, approve) = await presenter.Next();
        Assert.Equal(id, review.ChangeId);
        Assert.Equal("packaged export test client", review.Owner);
        Assert.Contains(Script, review.Purpose, StringComparison.Ordinal);
        Assert.Equal(PackagedFileProvenance.SourceCode, review.Code);
        Assert.Equal(Path.Combine(Output, FileName), review.Destination);
        Assert.Contains(review.Paths, path => path.Role == "Closed source" && path.Path == Source);
        var waiting = bridge.Host.Changes.Find(id)!;
        Assert.Equal(ChangeStage.Confirming, waiting.Stage);
        Assert.Equal(review.Owner, waiting.Owner.Client);
        var authorized = WriteActRequest.Parse(waiting.Approval!.Value);
        var package = Assert.IsType<PackagedFileProvenance>(authorized.Plan.Package);
        Assert.Equal(CurrentState.Read(bridge.DataRoot.CurrentJsonPath)!.CurrentManifestSha256, package.ManifestSha256);
        Assert.Equal(review.PlanSha256, authorized.PlanHash);
        Assert.Equal(FileName, authorized.Plan.FileName);
        approve.SetResult(true);
        AssertReceipt(await Final(client, id), package, "ok");

        var (pending, undoError) = await client.CallAsync("sw_undo_change", new { changeId = id });
        Assert.False(undoError, pending.ToJsonString());
        var undoId = pending["id"]!.GetValue<string>();
        var (undoReview, undoApproval) = await presenter.Next();
        Assert.Contains(Script, undoReview.Purpose, StringComparison.Ordinal);
        var undo = WriteRestoreRequest.Parse(bridge.Host.Changes.Find(undoId)!.Approval!.Value);
        Assert.Equal(package.ScriptSha256, undo.Plan.Package!.ScriptSha256);
        Assert.Equal(id, undo.Plan.PriorChangeId);
        undoApproval.SetResult(true);
        AssertReceipt(await Final(client, undoId), package, "restored");

        if (actual is not null)
        {
            var (dryRun, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new
            {
                id = PackageWriteBinding.SupportedId,
                @params = new { sourceFolder = @"C:\Work\incoming", outputFolder = Output },
                dryRun = true,
            });
            Assert.False(error, dryRun.ToJsonString());
            var dryId = (dryRun["id"] ?? dryRun["changeId"])!.GetValue<string>();
            var report = await Final(client, dryId);
            Assert.True(report["ok"]!.GetValue<bool>(), report.ToJsonString());
            Assert.Equal(package.ManifestSha256, report["manifestSha256"]!.GetValue<string>());
            Assert.Equal(PackageWriteBinding.SupportedScriptSha256, report["scriptSha256"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task The_AP214_candidate_uses_its_distinct_script_ID_and_restores_through_the_existing_undo_gate()
    {
        const string script = PackagedFileProvenance.PreferenceScriptId;
        var presenter = new Presenter();
        await using var bridge = await Start(presenter, data =>
        {
            var actual = Environment.GetEnvironmentVariable("SWAGENT_TEST_AP214_PACKAGE");
            if (actual is null)
                Install(data, [], scriptId: script);
            else
                InstallZip(data, actual);
        }, preferences: true);
        await using var client = await bridge.ConnectAsync();
        var id = await Submit(client, script);
        var (review, decision) = await presenter.Next();
        Assert.Contains(script, review.Purpose, StringComparison.Ordinal);
        Assert.Equal(PackagedFileProvenance.PreferenceSourceCode, review.Code);
        var package = WriteActRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value).Plan.Package!;
        Assert.Equal(script, package.Id);
        decision.SetResult(true);
        AssertReceipt(await Final(client, id), package, "ok", script);

        var (pending, error) = await client.CallAsync("sw_undo_change", new { changeId = id });
        Assert.False(error, pending.ToJsonString());
        var undo = pending["id"]!.GetValue<string>();
        var (confirm, approval) = await presenter.Next();
        Assert.Contains(script, confirm.Purpose, StringComparison.Ordinal);
        Assert.Equal(script, WriteRestoreRequest.Parse(bridge.Host.Changes.Find(undo)!.Approval!.Value).Plan.Package!.Id);
        approval.SetResult(true);
        AssertReceipt(await Final(client, undo), package, "restored", script);
    }

    [Fact]
    public async Task A_packaged_dimension_edit_requires_confirmation_and_keeps_provenance_through_restore()
    {
        const string script = PackagedFileProvenance.NativeDimensionScriptId;
        var presenter = new Presenter();
        await using var bridge = await Start(presenter, data => InstallNative(data), native: true);
        await using var client = await bridge.ConnectAsync();
        var (started, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = script, @params = new { targets = new[] { Source }, dimension = "D1@Boss-Extrude1", metres = 0.025 } });
        Assert.False(error, started.ToJsonString());
        var id = (started["id"] ?? started["changeId"])!.GetValue<string>();
        var (review, decision) = await presenter.Next();
        Assert.Contains(script, review.Purpose, StringComparison.Ordinal);
        Assert.Contains("D1@Boss-Extrude1", review.Purpose, StringComparison.Ordinal);
        Assert.Equal(PackagedFileProvenance.NativeDimensionSourceCode, review.Code);
        Assert.Equal(Source, review.Destination);
        var approval = WriteActRequest.Parse(bridge.Host.Changes.Find(id)!.Approval!.Value);
        var package = Assert.IsType<PackagedFileProvenance>(approval.Plan.Package);
        Assert.Equal(new ClosedPartEdit("D1@Boss-Extrude1", 0.025), approval.Plan.NativeEdit);
        Assert.Equal(review.PlanSha256, approval.PlanHash);
        decision.SetResult(true);
        AssertReceipt(await Final(client, id), package, "ok", script);

        var (pending, undoError) = await client.CallAsync("sw_undo_change", new { changeId = id });
        Assert.False(undoError, pending.ToJsonString());
        var undo = pending["id"]!.GetValue<string>();
        var (undoReview, undoDecision) = await presenter.Next();
        Assert.Contains(script, undoReview.Purpose, StringComparison.Ordinal);
        var restore = WriteRestoreRequest.Parse(bridge.Host.Changes.Find(undo)!.Approval!.Value);
        Assert.True(restore.Plan.NativePart);
        Assert.Equal(package.ScriptSha256, restore.Plan.Package!.ScriptSha256);
        undoDecision.SetResult(true);
        AssertReceipt(await Final(client, undo), package, "restored", script);
    }

    [Theory]
    [InlineData(PackagedFileProvenance.RenameScriptId, "newName", ClosedPartFeatureEdit.Rename, PackagedFileProvenance.RenameSourceCode)]
    [InlineData(PackagedFileProvenance.GroupScriptId, "folder", ClosedPartFeatureEdit.Group, PackagedFileProvenance.GroupSourceCode)]
    public async Task Packaged_feature_actions_bind_distinct_bodies_and_exact_names_before_confirmation(
        string id, string parameter, string operation, string code)
    {
        var presenter = new Presenter();
        await using var bridge = await Start(presenter, data => InstallNative(data, id), native: true, features: true);
        await using var client = await bridge.ConnectAsync();
        var parameters = new Dictionary<string, object>
        {
            ["targets"] = new[] { Source },
            ["feature"] = "Boss-Extrude1",
            [parameter] = "Misleading\u202EName",
        };
        var (refused, refusedError) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new { id, @params = parameters });
        Assert.True(refusedError);
        Assert.Equal("invalid_argument", refused["error"]!["code"]!.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);

        parameters[parameter] = "ReviewedName";
        var (started, failed) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new { id, @params = parameters });
        Assert.False(failed, started.ToJsonString());
        var change = (started["id"] ?? started["changeId"])!.GetValue<string>();
        var (review, accept) = await presenter.Next();
        Assert.Equal(code, review.Code);
        Assert.Contains("ReviewedName", review.Purpose, StringComparison.Ordinal);
        var plan = WriteActRequest.Parse(bridge.Host.Changes.Find(change)!.Approval!.Value).Plan;
        Assert.Equal(new ClosedPartFeatureEdit(operation, "Boss-Extrude1", "ReviewedName"), plan.NativeEdit!.Feature);
        Assert.Equal(id, plan.Package!.Id);
        accept.SetResult(true);
        AssertReceipt(await Final(client, change), plan.Package, "ok", id);
    }

    [Fact]
    public async Task Verified_native_package_runs_without_a_presenter_on_the_matching_major()
    {
        const string script = PackagedFileProvenance.NativeDimensionScriptId;
        await using var bridge = await Start(null, data => InstallNative(data, verified: true), native: true);
        await using var client = await bridge.ConnectAsync();
        var (started, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = script, @params = new { targets = new[] { Source }, dimension = "D1@Boss-Extrude1", metres = 0.025 } });
        Assert.False(error, started.ToJsonString());
        var id = (started["id"] ?? started["changeId"])!.GetValue<string>();
        var report = await Final(client, id);
        var record = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(record.Stages, stage => stage.Stage == ChangeStage.Confirming);
        var approval = WriteActRequest.Parse(record.Approval!.Value);
        Assert.Equal(new ClosedPartEdit("D1@Boss-Extrude1", 0.025), approval.Plan.NativeEdit);
        AssertReceipt(report, approval.Plan.Package!, "ok", script);
    }

    [Fact]
    public async Task An_older_native_worker_refuses_packaged_dimension_edit_before_approval()
    {
        await using var bridge = await Start(new Presenter(), data => InstallNative(data), native: true, packagedNative: false);
        await using var client = await bridge.ConnectAsync();
        var (result, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new
        {
            id = PackagedFileProvenance.NativeDimensionScriptId,
            @params = new { targets = new[] { Source }, dimension = "D1@Boss-Extrude1", metres = 0.025 },
        });
        Assert.True(error);
        Assert.Equal("bridge_unavailable", result["error"]!["code"]!.GetValue<string>());
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task Verified_major_automatically_binds_the_same_plan_and_runs_without_a_presenter()
    {
        await using var bridge = await Start(null, data => Install(data, [34]));
        await using var client = await bridge.ConnectAsync();
        var id = await Submit(client);
        var report = await Final(client, id);
        var record = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(record.Stages, stage => stage.Stage == ChangeStage.Confirming);
        AssertReceipt(report, WriteActRequest.Parse(record.Approval!.Value).Plan.Package!, "ok");
    }

    [Theory]
    [InlineData(32, null)]
    [InlineData(34, "missing-evidence")]
    [InlineData(34, "partial-evidence")]
    [InlineData(34, "contradictory-revision")]
    public async Task A_claim_without_passing_evidence_on_the_attached_major_still_requires_consent(int major, string? fault)
    {
        var presenter = new Presenter();
        await using var bridge = await Start(presenter, data => Install(data, [major], fault));
        await using var client = await bridge.ConnectAsync();
        var id = await Submit(client);
        var (review, approve) = await presenter.Next();
        Assert.Equal(id, review.ChangeId);
        Assert.Equal(ChangeStage.Confirming, bridge.Host.Changes.Find(id)!.Stage);
        approve.SetResult(false);
        var declined = await Final(client, id);
        Assert.Equal("not_confirmed", declined["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(bridge.Host.Changes.Find(id)!.Stages, stage => stage.Stage == ChangeStage.Acting);
    }

    [Fact]
    public async Task A_successful_worker_reply_without_matching_provenance_cannot_verify_a_published_export()
    {
        await using var bridge = await Start(null, data => Install(data, [34]), wrongReceipt: true);
        await using var client = await bridge.ConnectAsync();
        var (started, _) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new { id = Script, @params = Args });
        var id = (started["id"] ?? started["changeId"])!.GetValue<string>();
        var receipt = await Final(client, id);
        Assert.Equal("verify_incomplete", receipt["error"]!["code"]!.GetValue<string>());
        Assert.Equal("backup", receipt["undo"]!.GetValue<string>());
        Assert.True(bridge.Host.Changes.Find(id)!.UndoAvailable);
        Assert.Null(bridge.Host.Changes.SlotStatus);
    }

    [Fact]
    public async Task A_changed_linked_evidence_file_fails_integrity_before_any_admission()
    {
        await using var bridge = await Start(null, data => Install(data, [34]));
        var path = Path.Combine(bridge.DataRoot.SkillsVersionDir("2.2.0"), "skills", "sw-macro-database", "evidence",
            $"2026-11-20-{Script}-cs-34.json");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        await using var client = await bridge.ConnectAsync();
        var (refused, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new { id = Script, @params = Args });
        Assert.True(error, refused.ToJsonString());
        Assert.Equal("preflight_failed", refused["error"]!["code"]!.GetValue<string>());
        Assert.Contains("no longer matches", refused["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Theory]
    [InlineData("code")]
    [InlineData("roles")]
    [InlineData("dry-run")]
    [InlineData("worker")]
    public async Task Invalid_and_incompatible_packaged_exports_never_enter_the_write_gate(string fault)
    {
        await using var bridge = await Start(null, data => Install(data, [], fault), capability: fault != "worker");
        if (fault == "code")
        {
            var path = Path.Combine(bridge.DataRoot.SkillsVersionDir("2.2.0"), "scripts", Script, "script.csx");
            File.AppendAllText(path, "// The installed executable bytes no longer match the reviewed archive.\n");
        }
        await using var client = await bridge.ConnectAsync();
        var (refusal, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = Script, @params = Args, dryRun = fault == "dry-run" });
        Assert.True(error, refusal.ToJsonString());
        Assert.Equal(fault switch { "worker" => "bridge_unavailable", "code" => "preflight_failed", _ => "invalid_argument" },
            refusal["error"]!["code"]!.GetValue<string>());
        Assert.Empty(bridge.Host.Changes.Recent(10));
    }

    [Fact]
    public async Task A_verified_package_uses_its_declared_roles_and_exact_distinct_body()
    {
        const string script = "project-step-delivery";
        const string body = """
            var source = ctx.Params.GetFile("model");
            var destination = Path.Combine(ctx.Params.GetFolder("deliverables"), ctx.Params.GetString("fileName"));
            ctx.Log("Exporting the reviewed model.");
            Kit.Docs.Export(source, destination);
            """;
        const string roles = """
            [
              {"name":"model","type":"file","required":true,"role":"targets"},
              {"name":"deliverables","type":"folder","required":true,"role":"output"},
              {"name":"fileName","type":"string","required":true}
            ]
            """;
        await using var bridge = await Start(null, data => Install(data, [34], scriptId: script, body: body, declaredRoles: roles));
        await using var client = await bridge.ConnectAsync();
        var (pending, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool,
            new { id = script, @params = new { model = Source, deliverables = Output, fileName = FileName } });
        Assert.False(error, pending.ToJsonString());
        var id = (pending["id"] ?? pending["changeId"])!.GetValue<string>();
        var result = await Final(client, id);
        var record = bridge.Host.Changes.Find(id)!;
        var request = WriteActRequest.Parse(record.Approval!.Value);
        Assert.Equal(body, request.Plan.Code);
        Assert.Equal(new WriteScriptRoles("model", true, "deliverables"), request.Plan.ScriptRoles);
        Assert.Equal(Source, request.Plan.Source);
        Assert.Equal(Output, request.Plan.OutputFolder);
        Assert.DoesNotContain(record.Stages, stage => stage.Stage == ChangeStage.Confirming);
        AssertReceipt(result, request.Plan.Package!, "ok", script);
    }

    private static void AssertReceipt(JsonObject receipt, PackagedFileProvenance package, string outcome, string script = Script)
    {
        Assert.True(receipt["ok"]!.GetValue<bool>(), receipt.ToJsonString());
        Assert.Equal(outcome, receipt["outcome"]!.GetValue<string>());
        Assert.Equal(script, receipt["scriptId"]!.GetValue<string>());
        Assert.Equal(package.PackageVersion, receipt["packageVersion"]!.GetValue<string>());
        Assert.Equal(package.ManifestSha256, receipt["manifestSha256"]!.GetValue<string>());
        Assert.Equal(package.ScriptSha256, receipt["scriptSha256"]!.GetValue<string>());
        Assert.Equal("backup", receipt["undo"]!.GetValue<string>());
    }

    private static async Task<BridgeUnderTest> Start(Presenter? presenter, Action<DataRoot> install,
        bool capability = true, bool wrongReceipt = false, bool preferences = false, bool native = false, bool packagedNative = true, bool features = false)
    {
        string[] flags = capability ? ["--fake-packaged-step-export"] : [];
        if (wrongReceipt)
            flags = [.. flags, "--fake-wrong-packaged-receipt"];
        if (preferences)
            flags = [.. flags, "--fake-closed-step-preferences"];
        if (native)
            flags = [.. flags, "--fake-native-closed-part"];
        if (native && packagedNative)
            flags = [.. flags, "--fake-packaged-native-closed-part"];
        if (features)
            flags = [.. flags, "--fake-packaged-native-feature"];
        var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            BeforeStart = install,
            WriteApprovalPresenter = presenter,
            InlineWindow = TimeSpan.FromMilliseconds(100),
            WorkerArgs = ["--fake-attached", "4242", "--fake-closed-step", "--fake-step-restore", "--fake-package-dry-run", .. flags],
        });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { Attached.Pid: 4242, State: BridgeState.Ready },
            TimeSpan.FromSeconds(10), "the packaged export worker");
        return bridge;
    }

    private static void Install(DataRoot data, int[] majors, string? fault = null, string scriptId = Script,
        string? body = null, string? declaredRoles = null)
    {
        var builder = TestPackageBuilder.Standard("2.2.0");
        var code = body ?? (scriptId == PackagedFileProvenance.PreferenceScriptId
            ? PackagedFileProvenance.PreferenceSourceCode : PackagedFileProvenance.SourceCode);
        var roles = declaredRoles ?? (fault == "roles"
            ? Roles.Replace("\"output\",\"type", "\"destination\",\"type", StringComparison.Ordinal) : Roles);
        builder.Scripts.Add(new TestScript(scriptId, "Export one closed part", "writes-new-files", false,
            majors.Length == 0 ? "unverified" : "verified", roles, majors, code)
        {
            SupportsDryRun = false,
            Evidence = fault == "missing-evidence" ? [] : [.. majors.Select(major => new JsonObject
            {
                ["id"] = $"2026-11-20-{scriptId}-cs-{major}",
                ["subject"] = scriptId,
                ["language"] = "csharp",
                ["swRevision"] = fault == "contradictory-revision" ? "32.0.0" : $"{major}.0.0",
                ["major"] = major,
                ["date"] = "2026-11-20",
                ["method"] = "smoke",
                ["result"] = "pass",
                ["scope"] = fault == "partial-evidence" ? "partial" : "full",
                ["observed"] = "Test fixture for the bridge consent policy. No CAD writes are performed.",
            })],
        });
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "package.zip");
        builder.WriteZip(path);
        InstallZip(data, path);
    }

    private static void InstallNative(DataRoot data, string id = PackagedFileProvenance.NativeDimensionScriptId, bool verified = false)
    {
        var variable = id != PackagedFileProvenance.NativeDimensionScriptId ? "SWAGENT_TEST_NATIVE_FEATURE_PACKAGE" :
            verified ? "SWAGENT_TEST_VERIFIED_NATIVE_PART_PACKAGE" : "SWAGENT_TEST_NATIVE_PART_PACKAGE";
        var actual = Environment.GetEnvironmentVariable(variable);
        if (actual is not null)
        {
            InstallZip(data, actual);
            return;
        }
        var builder = TestPackageBuilder.Standard("2.2.0");
        var (first, second, type, code) = id switch
        {
            PackagedFileProvenance.RenameScriptId => ("feature", "newName", "string", PackagedFileProvenance.RenameSourceCode),
            PackagedFileProvenance.GroupScriptId => ("feature", "folder", "string", PackagedFileProvenance.GroupSourceCode),
            _ => ("dimension", "metres", "number", PackagedFileProvenance.NativeDimensionSourceCode),
        };
        var roles = $$"""
            [
              {"name":"targets","type":"files","required":true,"role":"targets"},
              {"name":"{{first}}","type":"string","required":true},
              {"name":"{{second}}","type":"{{type}}","required":true}
            ]
            """;
        builder.Scripts.Add(new(id, "Edit one approved native part",
            "modifies-models", false, verified ? "verified" : "unverified", roles, verified ? [34] : [], code)
        {
            SupportsDryRun = false,
            Evidence = !verified ? [] : [new JsonObject
            {
                ["id"] = $"2026-11-20-{id}-cs-34",
                ["subject"] = id,
                ["language"] = "csharp",
                ["swRevision"] = "34.0.0",
                ["major"] = 34,
                ["date"] = "2026-11-20",
                ["method"] = "smoke",
                ["result"] = "pass",
                ["scope"] = "full",
                ["observed"] = "Test fixture for the bridge consent policy. No CAD writes are performed.",
            }],
        });
        using var temp = new TempFolder();
        var path = Path.Combine(temp.Path, "package.zip");
        builder.WriteZip(path);
        InstallZip(data, path);
    }

    private static void InstallZip(DataRoot data, string path)
    {
        var verified = PackageVerifier.Verify(data, path, null, BuiltKit.Version, VerifierLimits.Default);
        var store = new KnowledgeStore(data, KnowledgePin.Compiled, BuiltKit.Version, new MemoryLog());
        store.Install(verified.Folder, verified.Package.Version, CurrentState.Empty, null, verified.Package.PackageJsonSha256);
    }

    private static async Task<string> Submit(BridgeUnderTest.Client client, string script = Script)
    {
        var (result, error) = await client.CallAsync(VerifiedScriptRequest.PackageTool, new { id = script, @params = Args });
        Assert.False(error, result.ToJsonString());
        return (result["id"] ?? result["changeId"])!.GetValue<string>();
    }

    private static async Task<JsonObject> Final(BridgeUnderTest.Client client, string id)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var (reply, _) = await client.CallAsync("sw_change", new { id, waitSeconds = 1 });
            if (reply["pending"] is null)
                return reply;
        }
        throw new TimeoutException("The packaged export did not finish.");
    }

    private sealed class Presenter : IWriteApprovalPresenter
    {
        private readonly Channel<(WriteApproval Review, TaskCompletionSource<bool> Decision)> _prompts =
            Channel.CreateUnbounded<(WriteApproval, TaskCompletionSource<bool>)>();

        public async Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await _prompts.Writer.WriteAsync((approval, decision), cancellationToken);
            return await decision.Task.WaitAsync(cancellationToken);
        }

        internal Task<(WriteApproval Review, TaskCompletionSource<bool> Decision)> Next() =>
            _prompts.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
