using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class WriteActRequestTests
{
    [Fact]
    public void Sp5_preserves_guarded_step_variants_and_verified_preferences()
    {
        const string revision = "32.5.0";
        Assert.True(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStep));
        Assert.True(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStepRestore));
        Assert.True(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStepRecovery));
        Assert.False(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.NativeClosedPart));
        Assert.False(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.OpenStepSource));
        Assert.False(StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStep, serviceOpenStep: true));
        Assert.True(StepRevisionQualification.AllowsCapability("32.4.0", WriteCapabilities.ClosedStep));
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.SupportedCode,
            Path.GetFullPath("model.SLDPRT"), new(new(1, 2, 0), 256, new string('a', 64)), Path.GetFullPath("output"),
            new(1, 3, 0), "model.step", null, "Default", []);
        Assert.True(StepRevisionQualification.AllowsExport(revision, plan));
        Assert.False(StepRevisionQualification.AllowsExport(revision, plan with { LiveSourceToken = new string('a', 64) }));
        Assert.True(StepRevisionQualification.AllowsExport(revision, plan with { Code = ClosedStepPlan.PreferenceCode }));
        // The AP214 variant passed on 32.5.0 (docs/spikes/sp11-standard-routes.md#3250-regression).
        Assert.Equal("verified", StepRevisionQualification.Describe(revision, WriteCapabilities.ClosedStepPreferences).State);
    }

    [Fact]
    public void Closed_only_package_admission_is_opt_in_on_the_wire()
    {
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var request = new WritePreflightRequest(instance, [], Path.GetFullPath("output"));

        Assert.False(request.ToPayload().TryGetProperty("closedTargetsOnly", out _));
        Assert.True(WritePreflightRequest.Parse((request with { ClosedTargetsOnly = true }).ToPayload()).ClosedTargetsOnly);
    }

    [Fact]
    public void Open_source_requires_the_single_builtin_preflight_profile()
    {
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var source = Path.GetFullPath("model.SLDPRT");
        var request = new WritePreflightRequest(instance, [source], Path.GetFullPath("output"), "model.step");

        Assert.False(request.ToPayload().TryGetProperty("allowLiveSource", out _));
        var live = request with { AllowLiveSource = true };
        Assert.True(WritePreflightRequest.Parse(live.ToPayload()).AllowLiveSource);
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { ClosedTargetsOnly = true }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { ScriptRoles = new("targets", false, "output") }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { NeutralSource = Path.GetFullPath("input.step") }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { Targets = [] }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { StepFileName = null }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((live with { Targets = [Path.GetFileName(source)] }).ToPayload()));
    }

    [Fact]
    public void An_open_source_token_is_signed_and_does_not_change_legacy_closed_plan_bytes()
    {
        const string id = "c_00000000000000000000000001";
        var source = Path.GetFullPath("model.SLDPRT");
        var output = Path.GetFullPath("output");
        var diskHash = new string('a', 64);
        var token = new string('b', 64);
        const string legacy = """
            {"instance":{"pid":123,"start":"1970-01-01T00:00:00+00:00"},"code":CODE,"source":SOURCE,"sourceState":{"identity":{"volume":1,"low":2,"high":0},"length":256,"sha256":"DISKHASH"},"outputFolder":OUTPUT,"outputIdentity":{"volume":1,"low":1,"high":0},"fileName":"model.step","existingOutput":null,"configuration":"Default","outputTree":[]}
            """;
        var signedPlan = legacy.Replace("CODE", JsonSerializer.Serialize(ClosedStepPlan.SupportedCode), StringComparison.Ordinal)
            .Replace("SOURCE", JsonSerializer.Serialize(source), StringComparison.Ordinal)
            .Replace("OUTPUT", JsonSerializer.Serialize(output), StringComparison.Ordinal)
            .Replace("DISKHASH", diskHash, StringComparison.Ordinal);
        var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(signedPlan)));
        var nonce = Guid.NewGuid().ToString("N");
        using var payload = JsonDocument.Parse($$"""
            {"changeId":"{{id}}","ownerSessionId":"session","nonce":"{{nonce}}","planHash":"{{legacyHash}}","plan":{{signedPlan}}}
            """);
        var closed = WriteActRequest.Parse(payload.RootElement);
        Assert.Null(closed.Plan.LiveSourceToken);
        Assert.Equal(legacyHash, closed.Plan.ComputeHash());
        Assert.Equal(signedPlan, closed.ToPayload().GetProperty("plan").GetRawText());
        var live = closed.Plan with { LiveSourceToken = token };
        var approved = closed with { Plan = live, PlanHash = live.ComputeHash() };
        var parsed = WriteActRequest.Parse(approved.ToPayload());
        Assert.Equal(token, parsed.Plan.LiveSourceToken);
        Assert.Equal(diskHash, parsed.Plan.SourceState.Sha256);
        Assert.NotEqual(legacyHash, parsed.PlanHash);

        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse((approved with { Plan = closed.Plan }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse(
            (approved with { Plan = live with { LiveSourceToken = new string('c', 64) } }).ToPayload()));
        Reject(live with { LiveSourceToken = string.Empty });
        Reject(live with { LiveSourceToken = token.ToUpperInvariant() });
        Reject(live with { Code = ClosedStepPlan.PreferenceCode });
        Reject(live with { Code = ClosedStepPlan.SupportedCode + "\n// Custom C#." });
        Reject(live with { OutputTree = null });
        Reject(live with { Package = new("fake", diskHash, diskHash, "{}", []) });
        Reject(live with { ScriptRoles = new("targets", false, "output") });
        Reject(live with { NativeEdit = new("D1@Boss-Extrude1", 0.025) });

        void Reject(ClosedStepPlan plan) => Assert.Throws<ArgumentException>(() =>
            WriteActRequest.Parse((approved with { Plan = plan, PlanHash = plan.ComputeHash() }).ToPayload()));
    }

    [Fact]
    public void Service_open_step_provenance_binds_revision_and_job_to_the_approved_open_profile()
    {
        const string id = "c_00000000000000000000000001";
        var job = JobId.Parse("j_" + id[2..]);
        var service = new ServiceOpenStepProvenance(job, "34.1.1");
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var source = Path.GetFullPath("service.SLDPRT");
        var output = Path.GetFullPath("output");
        var state = new WriteFileState(new(1, 2, 0), 256, new string('A', 64));
        var preflight = new WritePreflightRequest(instance, [source], output, "model.step", AllowLiveSource: true,
            ServiceOpenStep: service);
        Assert.Equal(service, WritePreflightRequest.Parse(preflight.ToPayload()).ServiceOpenStep);
        Assert.Throws<ArgumentException>(() => WritePreflightRequest.Parse((preflight with { AllowLiveSource = false }).ToPayload()));

        var plan = new ClosedStepPlan(instance, ClosedStepPlan.SupportedCode, source, state, output, new(1, 3, 0),
            "model.step", null, "Default", [], LiveSourceToken: new string('a', 64), ServiceOpenStep: service);
        var approved = new WriteActRequest(id, "service:" + job.Value, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(service, WriteActRequest.Parse(approved.ToPayload()).Plan.ServiceOpenStep);
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse((approved with { OwnerSessionId = "ordinary-agent" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse((approved with { ChangeId = "c_00000000000000000000000002" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse(
            (approved with { Plan = plan with { ServiceOpenStep = service with { Revision = "34.0.0" } } }).ToPayload()));
        var closed = plan with { LiveSourceToken = null };
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse((approved with { Plan = closed, PlanHash = closed.ComputeHash() }).ToPayload()));
        // The recorded revision must be a readable API revision; the revision policy decides where the route runs.
        (service with { Revision = "34.1.2" }).Validate();
        Assert.Throws<ArgumentException>(() => (service with { Revision = "34.1" }).Validate());
        Assert.Throws<ArgumentException>(() => (service with { Revision = "future revision" }).Validate());

        // The standard and service routes both run on every 2026 service pack; the service route needs 2026 evidence.
        Assert.True(StepRevisionQualification.AllowsCapability(service.Revision, WriteCapabilities.ClosedStep, serviceOpenStep: true));
        Assert.True(StepRevisionQualification.AllowsCapability(service.Revision, WriteCapabilities.ClosedStep, serviceOpenStep: false));
        Assert.True(StepRevisionQualification.AllowsCapability("34.1.2", WriteCapabilities.ClosedStep, serviceOpenStep: true));
        Assert.False(StepRevisionQualification.AllowsCapability("32.5.0", WriteCapabilities.ClosedStep, serviceOpenStep: true));
        Assert.True(StepRevisionQualification.AllowsCapability("34.0.0", WriteCapabilities.ClosedStep, serviceOpenStep: false));
    }

    [Fact]
    public void Scoped_native_roles_round_trip_without_an_output_role_and_bind_exact_source()
    {
        var source = Path.GetFullPath("scoped.SLDPRT");
        var parent = Path.GetDirectoryName(source)!;
        var state = new WriteFileState(new(1, 2, 0), 256, new string('a', 64));
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var code = ClosedPartEdit.RenameCode + "\n// The source stays exactly as supplied.";
        var edit = new ClosedPartEdit(Feature: new(ClosedPartFeatureEdit.Rename, "Boss-Extrude1", "New boss"));
        var preflight = new WritePreflightRequest(instance, [source], parent, Path.GetFileName(source), edit,
            ScriptRoles: new("targets", false));
        Assert.Equal(preflight.ScriptRoles, WritePreflightRequest.Parse(preflight.ToPayload()).ScriptRoles);
        var plan = new ClosedStepPlan(instance, code, source, state, parent, new(1, 1, 0), Path.GetFileName(source),
            state, "Default", NativeEdit: edit, ScriptRoles: preflight.ScriptRoles);
        var request = new WriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        var parsed = WriteActRequest.Parse(request.ToPayload());
        Assert.Equal(code, parsed.Plan.Code);
        Assert.Equal(plan.ScriptRoles, parsed.Plan.ScriptRoles);
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse(
            (request with { Plan = plan with { Code = code + "\n// later edit" } }).ToPayload()));

        var legacy = new StepRestorePlan(instance, request.ChangeId, parent, new(1, 1, 0),
            Path.GetFileName(source), state, state, NativePart: true);
        var restore = new WriteRestoreRequest("c_00000000000000000000000002", request.OwnerSessionId,
            Guid.NewGuid().ToString("N"), legacy.ComputeHash(), legacy);
        Assert.Equal(legacy.ComputeHash(), WriteRestoreRequest.Parse(restore.ToPayload()).PlanHash);
    }

    [Fact]
    public void New_step_roles_do_not_infer_a_preference_from_source_text()
    {
        var parent = Path.GetFullPath("output");
        var source = Path.GetFullPath("model.SLDPRT");
        var state = new WriteFileState(new(1, 2, 0), 256, new string('a', 64));
        var legacy = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.PreferenceCode,
            source, state, parent, new(1, 1, 0), "model.step", null, "Default");
        Assert.Equal(214, legacy.StepProtocol);
        Assert.Null((legacy with { ScriptRoles = new("model", true, "deliverables") }).StepProtocol);
        Assert.Equal(214, (legacy with { ScriptRoles = new("model", true, "deliverables", 214) }).StepProtocol);
    }

    [Fact]
    public void Neutral_import_allows_only_one_new_native_output_and_never_combines_with_a_native_closure()
    {
        const string metadata = """
            {"id":"convert-step-part","title":"Import a standalone part","effects":"writes-new-files",
             "status":"unverified","openTargets":false,"supportsDryRun":false,"irreversible":false,"params":[
               {"name":"source","type":"file","required":true},
               {"name":"output","type":"folder","role":"output","required":true},
               {"name":"fileName","type":"string","required":true}]}
            """;
        const string code = PackagedFileProvenance.ImportPartSourceCode;
        const string id = "c_00000000000000000000000001";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(metadata + code)));
        var package = new PackagedFileProvenance("2.2.0-e1.11", new string('a', 64), hash, metadata, []);
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var output = Path.GetFullPath("output");
        var file = new WriteFileIdentity(1, 1, 0);
        var source = new WriteFileState(new(1, 2, 0), 256, new string('b', 64));
        const string name = "converted.SLDPRT";
        var plan = new ClosedStepPlan(instance, code, Path.GetFullPath("source.step"), source, output,
            file, name, null, "Default", [], package);
        Assert.True(Parse(plan).Plan.ImportsPart);
        Assert.Throws<ArgumentException>(() => Parse(plan with { ExistingOutput = source }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { OutputTree = null }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { NativeClosure = new([]) }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { Package = null }));
        var recovery = new WriteRecoveryRequest(id, instance, output, file, name, NativeOutput: true);
        Assert.Equal(recovery, WriteRecoveryRequest.Parse(recovery.ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((recovery with { NativeClosure = new([]) }).ToPayload()));
        Assert.Throws<ArgumentException>(() => WriteRecoveryRequest.Parse((recovery with { NativePart = true }).ToPayload()));

        static WriteActRequest Parse(ClosedStepPlan candidate) =>
            WriteActRequest.Parse(new WriteActRequest(id, "session", Guid.NewGuid().ToString("N"),
                candidate.ComputeHash(), candidate).ToPayload());
    }

    [Fact]
    public void A_native_closure_binds_transitive_edges_and_every_member_fingerprint()
    {
        var folder = Path.GetFullPath("parts");
        var source = Path.Combine(folder, "source.SLDPRT");
        var dependency = Path.Combine(folder, "dependency.SLDPRT");
        var leaf = Path.Combine(folder, "leaf.SLDPRT");
        var baseline = new WriteFileState(new(1, 2, 0), 1024, new string('a', 64));
        var root = new WriteClosureMember(source, baseline, [dependency]);
        var child = new WriteClosureMember(dependency, baseline with { Identity = new(1, 3, 0) }, [leaf]);
        var last = new WriteClosureMember(leaf, baseline with { Identity = new(1, 4, 0) }, []);
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedPartEdit.Code,
            source, baseline, folder, new(1, 1, 0), Path.GetFileName(source), baseline, "Default",
            NativeEdit: new("D1@Boss-Extrude1", 0.025), NativeClosure: new([root, child, last]));
        var request = new WriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        var bound = WriteActRequest.Parse(request.ToPayload()).Plan;
        Assert.Equal(plan.ComputeHash(), bound.ComputeHash());
        Assert.Equal([leaf], bound.NativeClosure!.Members[1].References);
        Assert.Throws<ArgumentException>(() => Parse(root, child));
        Assert.Throws<ArgumentException>(() => Parse(root, child with { References = [source] }, last));
        Assert.Throws<ArgumentException>(() => Parse(root, child with { References = [] }, last));
        Assert.Throws<ArgumentException>(() => Parse(root, child, last with { State = baseline }));

        WriteActRequest Parse(params WriteClosureMember[] members)
        {
            var altered = plan with { NativeClosure = new(members) };
            return WriteActRequest.Parse((request with { Plan = altered, PlanHash = altered.ComputeHash() }).ToPayload());
        }
    }

    [Fact]
    public void A_native_batch_binds_the_exact_code_order_and_distinct_physical_files()
    {
        const string id = "c_00000000000000000000000001";
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var parent = Path.GetFullPath("parts");
        var directory = new WriteFileIdentity(1, 1, 0);
        var leftState = new WriteFileState(new(1, 2, 0), 256, new string('a', 64));
        var rightState = leftState with { Identity = new(1, 3, 0) };
        var left = new ClosedStepInputs(Path.Combine(parent, "left.SLDPRT"), leftState, parent, directory, "left.SLDPRT", leftState);
        var right = new ClosedStepInputs(Path.Combine(parent, "right.SLDPRT"), rightState, parent, directory, "right.SLDPRT", rightState);
        var plan = new ClosedStepPlan(instance, ClosedPartEdit.BatchCode, left.Source, leftState, parent, directory, left.FileName,
            leftState, "Default", NativeEdit: new("D1@Boss-Extrude1", 0.025), NativeBatch: [left, right]);
        var request = new WriteActRequest(id, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal([left, right], WriteActRequest.Parse(request.ToPayload()).Plan.NativeBatch);
        Assert.Throws<ArgumentException>(() => Parse(plan with { NativeBatch = [right, left] }));
        Assert.Throws<ArgumentException>(() => Parse(plan with
        {
            NativeBatch = [left, right with { SourceState = leftState, ExistingOutput = leftState }],
        }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { Code = ClosedPartEdit.Code }));
        Assert.Throws<ArgumentException>(() => WriteActRequest.Parse(
            (request with { Plan = plan with { NativeBatch = [left, right with { SourceState = rightState with { Length = 257 } }] } }).ToPayload()));

        WriteActRequest Parse(ClosedStepPlan candidate) =>
            WriteActRequest.Parse((request with { Plan = candidate, PlanHash = candidate.ComputeHash() }).ToPayload());
    }

    [Fact]
    public void Native_restore_keeps_an_already_absent_member_while_other_members_have_work()
    {
        const string priorId = "c_00000000000000000000000001";
        var instance = new InstanceRef(123, DateTimeOffset.UnixEpoch);
        var folder = Path.GetFullPath("parts");
        var directory = new WriteFileIdentity(1, 1, 0);
        var left = new WriteNativeFile(folder, directory, "left.SLDPRT");
        var right = new WriteNativeFile(folder, directory, "right.SLDPRT");
        var archive = new WriteFileState(new(1, 3, 0), 256, new string('b', 64));
        var batch = new WriteNativeRestoreBatch(new string('a', 64), [new(left, null, null), new(right, null, archive)]);
        var plan = new StepRestorePlan(instance, priorId, folder, directory, left.FileName, NativePart: true, NativeBatch: batch);
        Assert.Equal(batch.Files, Parse(plan).Plan.NativeBatch!.Files);
        Assert.Throws<ArgumentException>(() => Parse(plan with { NativeBatch = batch with { Files = [new(left, null, null), new(right, null, null)] } }));

        static WriteRestoreRequest Parse(StepRestorePlan candidate)
        {
            var request = new WriteRestoreRequest("c_00000000000000000000000002", "session", Guid.NewGuid().ToString("N"),
                candidate.ComputeHash(), candidate);
            return WriteRestoreRequest.Parse(request.ToPayload());
        }
    }

    [Fact]
    public void Output_tree_requires_parent_order_and_the_selected_physical_state()
    {
        var root = new WriteFileIdentity(1, 1, 0);
        var folder = new WriteOutputEntry("folder", new(1, 2, 0), true, null, DateTime.UnixEpoch, null);
        var nested = new WriteOutputEntry("folder\\note.txt", new(1, 3, 0), false, 1, DateTime.UnixEpoch, new string('A', 64));
        var selected = new WriteOutputEntry("part.step", new(1, 4, 0), false, 2, DateTime.UnixEpoch, new string('B', 64));
        var expected = new WriteFileState(selected.Identity, 2, selected.Sha256!);
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.SupportedCode,
            Path.GetFullPath("sample.sldprt"), expected, Path.GetFullPath("output"), root, selected.RelativePath, expected,
            "Default", [folder, nested, selected]);
        Assert.Equal(plan.OutputTree, RoundTrip(plan).Plan.OutputTree);
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([nested, folder, selected], root));
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([folder, nested with { Identity = selected.Identity }, selected], root));
        Assert.Throws<ArgumentException>(() => RoundTrip(plan with { ExistingOutput = null }));
        Assert.Throws<ArgumentException>(() => WriteOutputTree.Validate([selected with { RelativePath = "..\\part.step" }], root));

        static WriteActRequest RoundTrip(ClosedStepPlan plan)
        {
            var request = new WriteActRequest("c_00000000000000000000000001", "session", Guid.NewGuid().ToString("N"),
                plan.ComputeHash(), plan);
            return WriteActRequest.Parse(request.ToPayload());
        }
    }

    [Theory]
    [InlineData("part.step", true)]
    [InlineData("part.rev2.STP", true)]
    [InlineData(".step", false)]
    [InlineData("CON.step", false)]
    [InlineData("PRN.more.step", false)]
    [InlineData("COM1 .step", false)]
    [InlineData("LPT².step", false)]
    [InlineData("../part.step", false)]
    [InlineData("part:extra.step", false)]
    [InlineData("part.step ", false)]
    [InlineData(null, false)]
    public void Output_leaf_must_be_an_ordinary_step_file_name(string? leaf, bool expected) =>
        Assert.Equal(expected, ClosedStepPlan.IsStepLeaf(leaf));
}
