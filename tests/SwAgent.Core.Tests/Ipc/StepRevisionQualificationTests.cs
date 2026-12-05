using System.Text.RegularExpressions;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed partial class StepRevisionQualificationTests
{
    private static readonly string[] VerifiedAssemblyRevisions = ["32.5.0", "34.1.1", "34.0.0"];

    [Fact]
    public void Rows_preserve_legacy_policies_and_distinguish_agent_routes()
    {
        string[] open =
        [
            WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery,
            WriteCapabilities.ClosedStepPreferences, AgentWritePlan.ClosedEdit, AgentWritePlan.LiveEdit, AgentWritePlan.LiveAssemblyEdit,
            AgentWritePlan.CreatePart, AgentWritePlan.CreateAssembly, AgentWritePlan.FirstSave, AgentWritePlan.FirstSaveSet, AgentWritePlan.Export, AgentWritePlan.LiveSave,
            StepRevisionQualification.AgentFileRestore, StepRevisionQualification.AgentFileRecovery,
            StudyCaptureRecoveryRequest.Capability,
        ];
        string[] service =
        [
            StepRevisionQualification.ServiceOpenStep, StudyCaptureActRequest.Capability,
            StudyCaptureRecoveryRequest.Capability, StudyVariantRequest.Capability, StudyVariantRequest.RecoveryCapability,
        ];
        string[] availableOnSp5 =
        [
            WriteCapabilities.ClosedStep, WriteCapabilities.ClosedStepRestore, WriteCapabilities.ClosedStepRecovery,
        ];
        string[] withoutStandardRestore = [.. availableOnSp5, WriteCapabilities.ClosedStepPreferences,
            AgentWritePlan.ClosedEdit, AgentWritePlan.Export, StepRevisionQualification.AgentFileRestore,
            StepRevisionQualification.AgentFileRecovery];

        foreach (var capability in typeof(WriteCapabilities).GetFields())
            Assert.Contains((string)capability.GetRawConstantValue()!, StepRevisionQualification.Rows.Keys);
        foreach (var (capability, policy) in StepRevisionQualification.Rows)
        {
            Assert.Equal(open.Contains(capability), policy.Open);
            string[] expectedRevisions = capability is AgentWritePlan.FirstSaveSet or AgentWritePlan.LiveAssemblyEdit or AgentWritePlan.CreateAssembly
                ? VerifiedAssemblyRevisions : service.Contains(capability) ? ["34.1.1"] :
                capability == AgentWritePlan.CreatePart ? ["34.0.0", "32.5.0", "34.1.1"] :
                capability is AgentWritePlan.FirstSaveSetEquationCurves or AgentWritePlan.LiveAssemblyEditEquationCurves ? ["32.5.0", "34.0.0"] :
                availableOnSp5.Contains(capability) ? ["34.0.0", "32.5.0"] : ["34.0.0"];
            Assert.Equal(expectedRevisions, policy.Verified.Select(evidence => evidence.Revision).Distinct(StringComparer.Ordinal));
            Assert.Equal(expectedRevisions, StepRevisionQualification.Describe(null, capability).VerifiedOn);
            Assert.All(policy.Verified, evidence => Assert.StartsWith("https://", evidence.Evidence, StringComparison.Ordinal));
            Assert.Equal(policy.Open, StepRevisionQualification.AllowsCapability("future revision", capability));
            if (!withoutStandardRestore.Contains(capability))
            {
                Assert.Empty(policy.KnownLimits);
                continue;
            }
            var limit = Assert.Single(policy.KnownLimits);
            Assert.Equal("34.1.1", limit.Revision);
            Assert.Contains("provenance", limit.Reason, StringComparison.Ordinal);
            var refusal = StepRevisionQualification.Refusal(limit.Revision, capability);
            Assert.Contains("2026 SP1.1", refusal, StringComparison.Ordinal);
            Assert.Contains("34.1.1", refusal, StringComparison.Ordinal);
            Assert.Contains(capability, refusal, StringComparison.Ordinal);
            Assert.Contains(limit.Reason, refusal, StringComparison.Ordinal);
            Assert.Contains(limit.Evidence, refusal, StringComparison.Ordinal);
            Assert.Contains("Approval cannot", refusal, StringComparison.Ordinal);
            Assert.Contains("sw_status", refusal, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("32.5.0", "verified")]
    [InlineData("34.1.1", "verified")]
    [InlineData("34.0.0", "verified")]
    [InlineData("future revision", "unverified-revision")]
    [InlineData(null, "unavailable")]
    public void Open_live_assembly_edit_discloses_verified_revisions_and_requires_an_attachment(string? revision, string state)
    {
        const string route = AgentWritePlan.LiveAssemblyEdit;
        Assert.Equal(revision is not null, StepRevisionQualification.AllowsCapability(revision, route));
        var disclosure = StepRevisionQualification.Describe(revision, route);
        Assert.Equal(state, disclosure.State);
        Assert.Equal(VerifiedAssemblyRevisions, disclosure.VerifiedOn);
        Assert.All(StepRevisionQualification.Rows[route].Verified.Where(evidence => evidence.Revision != "34.0.0"), evidence =>
        {
            Assert.EndsWith("docs/spikes/09-assembly-edits.md#installed-x32-qualification", evidence.Evidence, StringComparison.Ordinal);
            Assert.Equal(5, evidence.ChangeIds.Distinct(StringComparer.Ordinal).Count());
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("32.5.0")]
    [InlineData("34.0.0")]
    [InlineData("future revision")]
    public void Study_capture_recovery_requires_only_durable_file_evidence(string? revision)
    {
        Assert.False(StepRevisionQualification.AllowsCapability(revision, StudyCaptureActRequest.Capability));
        Assert.True(StepRevisionQualification.AllowsCapability(revision, StudyCaptureRecoveryRequest.Capability));
        Assert.Equal("revision-independent", StepRevisionQualification.Describe(revision, StudyCaptureRecoveryRequest.Capability).State);
    }

    [Theory]
    [InlineData("32.5.0", "2024 SP5")]
    [InlineData("33.3.0", "2025 SP3")]
    [InlineData("34.0.0", "2026 SP0")]
    [InlineData("34.1.1", "2026 SP1.1")]
    [InlineData("future revision", null)]
    public void Releases_follow_the_api_revision(string revision, string? release) =>
        Assert.Equal(release, StepRevisionQualification.Release(revision));

    [Fact]
    public void Native_legacy_route_explains_missing_revision_evidence()
    {
        var refusal = StepRevisionQualification.Refusal("33.3.0", WriteCapabilities.NativeClosedPart);
        Assert.Contains("2025 SP3", refusal, StringComparison.Ordinal);
        Assert.Contains(WriteCapabilities.NativeClosedPart, refusal, StringComparison.Ordinal);
        Assert.Contains("not yet verified", refusal, StringComparison.Ordinal);
        Assert.Contains("Approval cannot", refusal, StringComparison.Ordinal);
        Assert.Contains("sw_status", refusal, StringComparison.Ordinal);
        Assert.True(StepRevisionQualification.AllowsCapability("33.3.0", AgentWritePlan.ClosedEdit));
    }

    [Theory]
    [InlineData("34.1.1", AgentWritePlan.Export, true)]
    [InlineData("34.1.1", AgentWritePlan.ClosedEdit, true)]
    [InlineData("34.1.1", WriteCapabilities.ClosedStep, true)]
    [InlineData("34.1.1", StepRevisionQualification.AgentFileRestore, true)]
    [InlineData("34.1.1", AgentWritePlan.LiveSave, false)]
    [InlineData("34.1.1", WriteCapabilities.NativeClosedPart, false)]
    [InlineData("34.0.0", AgentWritePlan.Export, false)]
    [InlineData("32.5.0", WriteCapabilities.ClosedStep, false)]
    [InlineData("33.3.0", AgentWritePlan.ClosedEdit, false)]
    public void Known_limits_are_found_by_revision_and_route(string revision, string capability, bool limited)
    {
        var limit = StepRevisionQualification.KnownLimit(revision, capability);
        Assert.Equal(limited, limit is not null);
        if (limit is null)
            return;
        Assert.Equal(revision, limit.Revision);
        Assert.Contains("service STEP provenance", limit.Reason, StringComparison.Ordinal);
        Assert.Contains(limit.Reason, StepRevisionQualification.Refusal(revision, capability), StringComparison.Ordinal);
    }

    [Fact]
    public void The_service_open_step_route_has_no_sp11_limit() =>
        Assert.Null(StepRevisionQualification.KnownLimit("34.1.1", WriteCapabilities.ClosedStep, serviceOpenStep: true));

    [Theory]
    [InlineData("32.5.0", true)]
    [InlineData("33.3.0", true)]
    [InlineData("34.0.0", true)]
    [InlineData("34.1.1", false)]
    public void Closed_step_admission_and_act_agree(string revision, bool allowed)
    {
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.SupportedCode,
            Path.GetFullPath("model.SLDPRT"), new(new(1, 2, 0), 256, new string('a', 64)), Path.GetFullPath("output"),
            new(1, 3, 0), "model.step", null, "Default", []);
        Assert.Equal(allowed, StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStep));
        Assert.Equal(allowed, StepRevisionQualification.AllowsExport(revision, plan));
        Assert.Equal(allowed, StepRevisionQualification.AllowsExport(revision, plan with { Code = ClosedStepPlan.PreferenceCode }));
    }

    [Fact]
    public void Attached_revision_literals_exist_only_in_the_table()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src")))
            root = root.Parent;
        Assert.NotNull(root);
        var source = Path.Combine(root.FullName, "src");
        foreach (var path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path) == "StepRevisionQualification.cs")
                continue;
            var text = File.ReadAllLines(path);
            Assert.DoesNotContain(text, line => line.Contains("StudyInstall.QualifiedRevision", StringComparison.Ordinal));
            foreach (var line in text.Where(line => RevisionLiteral().IsMatch(line)))
            {
                // These literals identify saved service provenance, or reconstruct a historically qualified probe.
                var allowed = Path.GetFileName(path) switch
                {
                    "ServiceOpenStepProvenance.cs" => line.Contains("Revision is not", StringComparison.Ordinal),
                    "WriteAdmission.cs" => line.Contains("ServiceOpenStep?.Revision", StringComparison.Ordinal) ||
                        line.Contains("revision.GetString()", StringComparison.Ordinal) ||
                        line.Contains("ServiceOpenStep = new(job,", StringComparison.Ordinal) ||
                        line.Contains("new ServiceOpenStepProvenance(owner,", StringComparison.Ordinal) ||
                        line.Contains("qualified.Revision ==", StringComparison.Ordinal),
                    _ => false,
                };
                Assert.True(allowed, $"{Path.GetRelativePath(source, path)}: {line.Trim()}");
            }
        }
    }

    [GeneratedRegex("\"3[0-9]\\.[0-9]+\\.[0-9]+\"", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionLiteral();
}
