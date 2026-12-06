using System.Text;
using System.Text.Json;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>The optional SPEC/11 §2.2 fields on the worker's results: additive, bounded, and ignored by a reader without them.</summary>
public sealed class SafetyWireTests
{
    private static readonly JobId Job = JobId.Create(new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero), new byte[10]);

    [Fact]
    public void A_failure_carries_its_rule_and_waivers_across_the_pipe()
    {
        var waiver = new SafetyWaiver(SafetyRules.ScopeStepEquations, [@"C:\Work\a.SLDPRT"], "The part has 4 equations.");
        var error = new JobError(ErrorCode.PreflightFailed, "refused") { RuleId = SafetyRules.FloorPrivateDataRoot, Waivers = [waiver] };
        var bytes = IpcSerializer.Serialize(ResultMessage.Failure(Job, error, JobTiming.Zero));
        using (var json = JsonDocument.Parse(bytes))
        {
            var wire = json.RootElement.GetProperty("error");
            Assert.Equal(SafetyRules.FloorPrivateDataRoot, wire.GetProperty("ruleId").GetString());
            Assert.Equal(SafetyRules.ScopeStepEquations, wire.GetProperty("waivers")[0].GetProperty("ruleId").GetString());
        }
        var read = Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(bytes));
        Assert.Equal(SafetyRules.FloorPrivateDataRoot, read.Error!.RuleId);
        Assert.Equal(waiver.Message, Assert.Single(read.Error.Waivers!).Message);
    }

    [Fact]
    public void A_success_carries_waivers_and_an_unclassified_failure_omits_the_fields()
    {
        var waiver = new SafetyWaiver(SafetyRules.ProofReadEmbeddedOwnership, [], "Virtual component 'Bolt^Asm'.");
        var success = ResultMessage.Success(Job, JsonDocument.Parse("1").RootElement, JobTiming.Zero) with { Waivers = [waiver] };
        Assert.Single(Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(IpcSerializer.Serialize(success))).Waivers!);

        var plain = Encoding.UTF8.GetString(IpcSerializer.Serialize(ResultMessage.Failure(Job, new JobError(ErrorCode.PreflightFailed, "refused"), JobTiming.Zero)));
        Assert.DoesNotContain("ruleId", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("waivers", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void JobError_From_reads_the_rule_the_refusal_carries()
    {
        var refusal = SafetyRules.Attach(new IOException("inside the data root"), SafetyRules.FloorPrivateDataRoot);
        var error = JobError.From(ErrorCode.PreflightFailed, new InvalidOperationException("wrapped", refusal));
        Assert.Equal(("wrapped", SafetyRules.FloorPrivateDataRoot), (error.Message, error.RuleId));
        Assert.Null(JobError.From(ErrorCode.PreflightFailed, new IOException("plain")).RuleId);
    }

    [Fact]
    public void A_reader_without_the_fields_skips_them()
    {
        // An older bridge reads a newer worker's result with the same source-generated options, which skip unknown members
        // (no JsonUnmappedMemberHandling on the pipe messages), so the additive fields need no protocol bump. A field this
        // build does not know stands in for them here.
        var json = """{"type":"result","jobId":"JOB","ok":false,"timing":{"compileMs":0,"runMs":0,"serialiseMs":0,"totalMs":0},"error":{"code":"preflight_failed","message":"refused","ruleId":"floor.private-data-root","futureField":{"x":1}},"futureWaivers":[1]}"""
            .Replace("JOB", Job.Value, StringComparison.Ordinal);
        var read = Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(ErrorCode.PreflightFailed, read.Error!.Code);
        Assert.Equal(SafetyRules.FloorPrivateDataRoot, read.Error.RuleId);
    }

    [Theory]
    [InlineData("Not A Rule")]
    [InlineData("unclassified")]
    [InlineData("")]
    public void A_malformed_rule_id_is_refused(string ruleId)
    {
        var error = new JobError(ErrorCode.PreflightFailed, "refused") { RuleId = ruleId };
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job, error, JobTiming.Zero)));
    }

    [Fact]
    public void Waivers_are_bounded()
    {
        var waiver = new SafetyWaiver(SafetyRules.ScopeStepEquations, [], "Equations.");
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job,
            new JobError(ErrorCode.PreflightFailed, "refused") { Waivers = [.. Enumerable.Repeat(waiver, SafetyWaiver.MaxCount + 1)] }, JobTiming.Zero)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job,
            new JobError(ErrorCode.PreflightFailed, "refused") { Waivers = [] }, JobTiming.Zero)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job,
            new JobError(ErrorCode.PreflightFailed, "refused") { Waivers = [waiver with { Message = "" }] }, JobTiming.Zero)));
        Assert.Throws<IpcProtocolException>(() => IpcSerializer.Serialize(ResultMessage.Failure(Job,
            new JobError(ErrorCode.PreflightFailed, "refused"), JobTiming.Zero) with { Waivers = [waiver] }));
    }

    [Theory]
    [InlineData("32.5.0", WriteCapabilities.NativeClosedPart, SafetyRules.RevisionUnverified)]
    [InlineData(null, WriteCapabilities.NativeClosedPart, SafetyRules.PlumbingRevisionUnreported)]
    [InlineData("", AgentWritePlan.LiveEdit, SafetyRules.PlumbingRevisionUnreported)]
    [InlineData("34.0.0", WriteCapabilities.NativeClosedPart, null)]
    [InlineData("34.1.1", WriteCapabilities.NativeClosedPart, null)] // evidence on 34.0.0 counts for every 2026 service pack
    [InlineData("34.1.1", AgentWritePlan.Export, null)]
    [InlineData("34.0.0", "not-a-policy-row", SafetyRules.PlumbingWorkerCapability)]
    [InlineData(null, "not-a-policy-row", SafetyRules.PlumbingWorkerCapability)]
    [InlineData("32.5.0", AgentWritePlan.LiveEdit, null)]
    public void A_revision_refusal_names_its_rule(string? revision, string capability, string? expected)
    {
        Assert.Equal(expected, StepRevisionQualification.RefusalRule(revision, capability));
        Assert.Equal(expected is null, StepRevisionQualification.Refusal(revision, capability) is null);
    }

    private static readonly RevisionLimit TestLimit = new("34.1.1", "Test limit: the route fails on this revision.",
        "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/sp11-standard-routes.md");

    [Theory]
    [InlineData("34.1.1", AgentWritePlan.Export, SafetyRules.ScopeRevisionKnownLimit)]
    [InlineData("34.01.1", WriteCapabilities.ClosedStep, SafetyRules.ScopeRevisionKnownLimit)] // the same revision, written differently
    [InlineData("34.1.1", WriteCapabilities.ClosedStepRestore, SafetyRules.ScopeRevisionKnownLimit)]
    [InlineData("34.1.2", AgentWritePlan.Export, null)] // a limit refuses only its exact revision
    [InlineData(null, AgentWritePlan.Export, SafetyRules.PlumbingRevisionUnreported)]
    [InlineData("32.5.0", WriteCapabilities.NativeClosedPart, SafetyRules.RevisionUnverified)]
    public void A_recorded_limit_is_a_scope_rule_before_the_other_revision_rules(string? revision, string capability, string? expected)
    {
        using var table = StepRevisionQualification.UseTableForTests(StepRevisionQualification.WithKnownLimitsForTests(
            new[] { AgentWritePlan.Export, WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore }.Select(row => (row, TestLimit))));
        Assert.Equal(expected, StepRevisionQualification.RefusalRule(revision, capability));
        Assert.Equal(expected is null, StepRevisionQualification.Refusal(revision, capability) is null);
    }

    [Fact]
    public void A_restore_refusal_names_its_rule()
    {
        var provenance = new ServiceOpenStepProvenance(Job, "34.1.1");
        Assert.Null(StepRevisionQualification.RestoreRule("34.1.1", WriteCapabilities.ClosedStepRestore, null));
        Assert.Null(StepRevisionQualification.RestoreRule("34.1.1", WriteCapabilities.ClosedStepRestore, provenance));
        // A service provenance recorded on another revision is unverified on this one.
        Assert.Equal(SafetyRules.RevisionUnverified,
            StepRevisionQualification.RestoreRule("34.2.0", WriteCapabilities.ClosedStepRestore, provenance));
        Assert.NotNull(StepRevisionQualification.RestoreRefusal("34.2.0", WriteCapabilities.ClosedStepRestore, provenance));
        Assert.Equal(SafetyRules.PlumbingRevisionUnreported,
            StepRevisionQualification.RestoreRule(null, WriteCapabilities.ClosedStepRestore, null));
    }
}
