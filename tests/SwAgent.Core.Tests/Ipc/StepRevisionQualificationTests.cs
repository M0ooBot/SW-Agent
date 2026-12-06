using System.Text.RegularExpressions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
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

        foreach (var capability in typeof(WriteCapabilities).GetFields())
            Assert.Contains((string)capability.GetRawConstantValue()!, StepRevisionQualification.Rows.Keys);
        foreach (var (capability, policy) in StepRevisionQualification.Rows)
        {
            Assert.Equal(open.Contains(capability), policy.Open);
            string[] expectedRevisions = capability is AgentWritePlan.FirstSaveSet or AgentWritePlan.LiveAssemblyEdit or AgentWritePlan.CreateAssembly
                ? VerifiedAssemblyRevisions : service.Contains(capability) ? ["34.1.1"] :
                capability is AgentWritePlan.CreatePart or WriteCapabilities.ClosedStep or WriteCapabilities.ClosedStepRestore
                    ? ["34.0.0", "32.5.0", "34.1.1"] :
                capability is WriteCapabilities.ClosedStepPreferences or AgentWritePlan.ClosedEdit or AgentWritePlan.Export or
                    StepRevisionQualification.AgentFileRestore ? ["34.0.0", "34.1.1", "32.5.0"] :
                capability is AgentWritePlan.FirstSaveSetEquationCurves or AgentWritePlan.LiveAssemblyEditEquationCurves ? ["32.5.0", "34.0.0"] :
                availableOnSp5.Contains(capability) ? ["34.0.0", "32.5.0"] : ["34.0.0"];
            Assert.Equal(expectedRevisions, policy.Verified.Select(evidence => evidence.Revision).Distinct(StringComparer.Ordinal));
            Assert.Equal(expectedRevisions, StepRevisionQualification.Describe(null, capability).VerifiedOn);
            Assert.All(policy.Verified, evidence => Assert.StartsWith("https://", evidence.Evidence, StringComparison.Ordinal));
            Assert.Equal(policy.Open, StepRevisionQualification.AllowsCapability("future revision", capability));
            // No failure specific to one revision has been recorded, so no row carries a known limit.
            Assert.Empty(policy.KnownLimits);
        }
    }

    [Fact]
    public void Known_limits_carry_a_reason_and_a_link_to_the_recorded_failure() =>
        Assert.All(StepRevisionQualification.Rows.Values.SelectMany(policy => policy.KnownLimits), limit =>
        {
            Assert.False(string.IsNullOrWhiteSpace(limit.Reason));
            Assert.StartsWith("https://github.com/M0ooBot/SW-Agent/blob/main/", limit.Evidence, StringComparison.Ordinal);
            Assert.NotNull(StepRevisionQualification.Release(limit.Revision));
        });

    [Theory]
    // Evidence on one service pack counts for every service pack of that major version.
    [InlineData("34.0.0", true)]
    [InlineData("34.1.1", true)]
    [InlineData("34.4.0", true)]
    [InlineData("32.0.0", false)]
    [InlineData("33.3.0", false)]
    [InlineData("35.0.0", false)]
    [InlineData("future revision", false)]
    public void Verified_only_rows_run_on_every_service_pack_of_a_verified_major(string revision, bool allowed)
    {
        // NativeClosedPart has 2026 SP0 evidence only.
        Assert.Equal(allowed, StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.NativeClosedPart));
        Assert.Equal(allowed ? "verified" : "unavailable",
            StepRevisionQualification.Describe(revision, WriteCapabilities.NativeClosedPart).State);
        Assert.Equal(["34.0.0"], StepRevisionQualification.Describe(revision, WriteCapabilities.NativeClosedPart).VerifiedOn);
    }

    [Theory]
    [InlineData("32.0.0", "verified")]
    [InlineData("32.5.0", "verified")]
    [InlineData("34.2.0", "verified")]
    [InlineData("33.3.0", "unverified-revision")]
    [InlineData("future revision", "unverified-revision")]
    public void Open_rows_disclose_unverified_use_only_for_a_major_without_evidence(string revision, string state) =>
        Assert.Equal(state, StepRevisionQualification.Describe(revision, WriteCapabilities.ClosedStep).State);

    [Fact]
    public void A_demonstrated_limit_refuses_only_its_exact_revision_with_its_evidence()
    {
        const string evidence = "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/example.md#failure";
        var policy = new RevisionPolicy(false, [new("34.0.0", "https://example.invalid/evidence", [])],
            [new("34.3.0", "The STEP writer drops the solid on this revision.", evidence)]);

        Assert.Null(policy.Refusal("34.0.0", "route"));
        Assert.Null(policy.Refusal("34.1.1", "route"));
        Assert.NotNull(policy.Refusal("34.03.0", "route")); // the same revision written differently
        Assert.Equal("verified", policy.State("34.1.1", "route"));
        var refusal = policy.Refusal("34.3.0", "route");
        Assert.Contains("2026 SP3", refusal, StringComparison.Ordinal);
        Assert.Contains("34.3.0", refusal, StringComparison.Ordinal);
        Assert.Contains("route", refusal, StringComparison.Ordinal);
        Assert.Contains("The STEP writer drops the solid on this revision.", refusal, StringComparison.Ordinal);
        Assert.Contains(evidence, refusal, StringComparison.Ordinal);
        Assert.Contains("Approval cannot", refusal, StringComparison.Ordinal);
        Assert.Contains("sw_status", refusal, StringComparison.Ordinal);
        Assert.Equal("unavailable", policy.State("34.3.0", "route"));
        Assert.Equal("unavailable", (policy with { Open = true }).State("34.3.0", "route"));
    }

    [Theory]
    [InlineData("32.5.0", 32)]
    [InlineData("34.1.1", 34)]
    [InlineData("34.0", null)]
    [InlineData("34.0.0.11", null)]
    [InlineData("29.0.0", null)]
    [InlineData(null, null)]
    public void Majors_are_read_from_complete_api_revisions(string? revision, int? major) =>
        Assert.Equal(major, StepRevisionQualification.Major(revision));

    [Theory]
    [InlineData("32.5.0", "verified")]
    [InlineData("34.1.1", "verified")]
    [InlineData("34.0.0", "verified")]
    [InlineData("33.3.0", "unverified-revision")]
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
    [InlineData(null, false)]
    [InlineData("32.5.0", false)]
    [InlineData("34.0.0", true)]
    [InlineData("future revision", false)]
    public void Study_capture_recovery_requires_only_durable_file_evidence(string? revision, bool capture)
    {
        Assert.Equal(capture, StepRevisionQualification.AllowsCapability(revision, StudyCaptureActRequest.Capability));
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
    [InlineData("34.1.1", AgentWritePlan.Export)]
    [InlineData("34.1.1", AgentWritePlan.ClosedEdit)]
    [InlineData("34.1.1", WriteCapabilities.ClosedStep)]
    [InlineData("34.1.1", StepRevisionQualification.AgentFileRestore)]
    [InlineData("34.0.0", AgentWritePlan.Export)]
    [InlineData("32.5.0", WriteCapabilities.ClosedStep)]
    [InlineData("33.3.0", AgentWritePlan.ClosedEdit)]
    public void No_closed_route_has_a_known_limit(string revision, string capability)
    {
        Assert.Null(StepRevisionQualification.KnownLimit(revision, capability));
        Assert.Null(StepRevisionQualification.Refusal(revision, capability));
    }

    [Theory]
    [InlineData("34.0.0", true)]
    [InlineData("34.1.1", true)]
    [InlineData("32.5.0", false)]
    public void The_service_open_step_route_and_its_restore_follow_the_2026_evidence(string revision, bool allowed)
    {
        var provenance = new ServiceOpenStepProvenance(JobId.New(), revision);
        Assert.Equal(allowed, StepRevisionQualification.AllowsCapability(revision, WriteCapabilities.ClosedStep, serviceOpenStep: true));
        Assert.Equal(allowed, StepRevisionQualification.RestoreRefusal(revision, WriteCapabilities.ClosedStepRestore, provenance) is null);
        Assert.Contains("different revision",
            StepRevisionQualification.RestoreRefusal("34.2.0", WriteCapabilities.ClosedStepRestore, provenance), StringComparison.Ordinal);
        Assert.Null(StepRevisionQualification.RestoreRefusal(revision, WriteCapabilities.ClosedStepRestore, null));

        // The act-time recheck of the approved plan applies the same policy to the recorded provenance.
        var plan = new ClosedStepPlan(new(123, DateTimeOffset.UnixEpoch), ClosedStepPlan.SupportedCode,
            Path.GetFullPath("model.SLDPRT"), new(new(1, 2, 0), 256, new string('a', 64)), Path.GetFullPath("output"),
            new(1, 3, 0), "model.step", null, "Default", [], LiveSourceToken: new string('b', 64), ServiceOpenStep: provenance);
        Assert.Equal(allowed, StepRevisionQualification.AllowsExport(revision, plan));
    }

    [Fact]
    public async Task A_test_table_applies_to_its_async_flow_and_everything_it_starts_until_disposed()
    {
        var limit = new RevisionLimit("34.1.1", "Test limit.", "https://github.com/M0ooBot/SW-Agent/blob/main/docs/spikes/sp11-standard-routes.md");
        Assert.Null(StepRevisionQualification.KnownLimit("34.1.1", WriteCapabilities.ClosedStep));
        using (StepRevisionQualification.UseTableForTests(
            StepRevisionQualification.WithKnownLimitsForTests([(WriteCapabilities.ClosedStep, limit)])))
        {
            Assert.Equal(limit, StepRevisionQualification.KnownLimit("34.1.1", WriteCapabilities.ClosedStep));
            Assert.False(await Task.Run(() => StepRevisionQualification.AllowsCapability("34.1.1", WriteCapabilities.ClosedStep),
                TestContext.Current.CancellationToken));
            Assert.Equal("unavailable", StepRevisionQualification.Describe("34.1.1", WriteCapabilities.ClosedStep).State);
            Assert.True(StepRevisionQualification.AllowsCapability("34.1.2", WriteCapabilities.ClosedStep));
            Assert.Empty(StepRevisionQualification.Rows[WriteCapabilities.ClosedStep].KnownLimits);
        }
        Assert.True(StepRevisionQualification.AllowsCapability("34.1.1", WriteCapabilities.ClosedStep));
    }

    [Theory]
    [InlineData("32.5.0", true)]
    [InlineData("33.3.0", true)]
    [InlineData("34.0.0", true)]
    [InlineData("34.1.1", true)]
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
                // These literals reconstruct the provenance of historical untyped SP1.1 probe approvals.
                var allowed = Path.GetFileName(path) switch
                {
                    "WriteAdmission.cs" => line.Contains("const string LegacyProbeRevision", StringComparison.Ordinal),
                    _ => false,
                };
                Assert.True(allowed, $"{Path.GetRelativePath(source, path)}: {line.Trim()}");
            }
        }
    }

    [Fact]
    public void Only_tests_and_the_fake_worker_use_the_test_table()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src")))
            root = root.Parent;
        Assert.NotNull(root);
        var users = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains("ForTests(", StringComparison.Ordinal))
            .Select(Path.GetFileName);
        Assert.Equal(["StepRevisionQualification.cs"], users);
    }

    [GeneratedRegex("\"3[0-9]\\.[0-9]+\\.[0-9]+\"", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionLiteral();
}
