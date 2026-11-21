using System.Security.Cryptography;
using System.Text;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class ConfigurationSplitOutputsTests
{
    [Fact]
    public void Formats_each_independent_configuration_once()
    {
        var rows = ConfigurationSplitOutputs.Plan("beam", "{name}-{config}", ["Wide", "Default"]);
        Assert.Equal(new ConfigurationSplitOutputs.Row("Default", "beam-Default.SLDPRT"), rows[0]);
        Assert.Equal(new ConfigurationSplitOutputs.Row("Wide", "beam-Wide.SLDPRT"), rows[1]);
    }

    [Theory]
    [InlineData("{config}", "A/B", "A\\B")]
    [InlineData("{config}", "Small", "small")]
    [InlineData("{name}", "Small", "Wide")]
    [InlineData("{unknown}", "Small", "Wide")]
    public void Unsafe_or_ambiguous_destinations_fail_before_writing(string format, string first, string second)
    {
        Assert.Throws<ArgumentException>(() => ConfigurationSplitOutputs.Plan("beam", format, [first, second]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Publication_binds_exact_package_bytes_and_recomputes_all_approved_leaves(bool open)
    {
        var metadata = $$"""
            {"id":"split-configurations","effects":"writes-new-files","openTargets":{{(open ? "true" : "false")}},"irreversible":false,"supportsDryRun":true}
            """;
        var code = open ? ConfigurationSplitInspection.OpenSourceCode : ConfigurationSplitInspection.SourceCode;
        var scriptDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(metadata + code)));
        var fingerprint = new WriteFileState(new(7, 8, 9), 100, new('a', 64));
        var scope = new ConfigurationSplitInspection(Path.Join(Path.GetTempPath(), "master.SLDPRT"), Path.GetTempPath(),
            ConfigurationSplitOutputs.DefaultFormat, AllowOpenMaster: open);
        var rows = ConfigurationSplitOutputs.Plan("master", scope.NameFormat, ["Long", "Default"]);
        var live = open ? new ConfigurationSplitOpenMaster(Guid.NewGuid().ToString("N"), new('e', 64), "Default", 17, true) : null;
        var plan = new ConfigurationSplitPlan(new(42, DateTimeOffset.UnixEpoch), scope, fingerprint, new(7, 10, 11), rows,
            new("candidate", new('b', 64), scriptDigest, metadata, [], code), live);
        const string change = "c_01M7X91056B448GF66X067ZEHN";
        var request = new ConfigurationSplitWriteRequest(change, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var parsed = ConfigurationSplitWriteRequest.Parse(request.ToPayload());
        Assert.Equal(plan.Outputs.ToArray(), parsed.Plan.Outputs.ToArray());
        Assert.Equal(live, parsed.Plan.OpenMaster);

        var forgedLeaf = plan with { Outputs = [rows[0], rows[1] with { Leaf = "unapproved.SLDPRT" }] };
        Assert.Throws<ArgumentException>(() => ConfigurationSplitWriteRequest.Parse(
            (request with { Plan = forgedLeaf, PlanHash = forgedLeaf.ComputeHash() }).ToPayload()));
        var forgedCode = plan with { Package = plan.Package with { Code = code + " " } };
        Assert.Throws<ArgumentException>(() => ConfigurationSplitWriteRequest.Parse(
            (request with { Plan = forgedCode, PlanHash = forgedCode.ComputeHash() }).ToPayload()));
        if (live is not null)
        {
            var forgedMaster = plan with { OpenMaster = live with { ActiveConfiguration = "Long" } };
            Assert.Throws<ArgumentException>(() => ConfigurationSplitWriteRequest.Parse(
                (request with { Plan = forgedMaster, PlanHash = forgedMaster.ComputeHash() }).ToPayload()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_and_inverse_distinguish_absence_from_a_missing_wire_field(bool withdraw)
    {
        const string change = "c_01M7X91056B448GF66X067ZEHN";
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var folder = Path.GetTempPath();
        var parent = new WriteFileIdentity(7, 8, 9);
        var output = new WriteFileIdentity(7, 10, 11);
        var fingerprint = new WriteFileState(new(7, 22, 23), 100, new('a', 64));
        var hash = new string('a', 64);
        string[] leaves = ["default.SLDPRT", "wide.SLDPRT"];
        var recovery = new ConfigurationSplitRecovery(change, hash, instance, folder, parent, KnownOutput: null, leaves);
        Assert.Null(ConfigurationSplitRecovery.Parse(recovery.ToPayload()).KnownOutput);
        var inverse = new ConfigurationSplitRestoreScope(instance, change, hash, folder, output, parent,
            leaves.Select(leaf => new ConfigurationSplitRestoreItem(leaf, withdraw ? fingerprint : null, withdraw ? null : fingerprint)).ToArray());
        Assert.Equal(inverse.Items.ToArray(), ConfigurationSplitRestoreScope.Parse(inverse.ToPayload()).Items.ToArray());
    }
}
