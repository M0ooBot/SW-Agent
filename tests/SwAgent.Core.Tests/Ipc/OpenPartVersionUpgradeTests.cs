using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class OpenPartVersionUpgradeTests
{
    private const string Part = @"C:\models\open-part.SLDPRT";
    private const string Change = "c_01M7Y8RWXCNDF2ENQG4FWRFX7Y";
    private static readonly string Hash = new('A', 64);
    private static readonly WriteFileState Disk = new(new(1, 2, 3), 1100, Hash);
    private static readonly LivePartWriteScope Scope = new(new(42, DateTimeOffset.UnixEpoch), new(Part, "", 0, true),
        OpenUpgrade: new("2.2.0-e2.2", Hash, new string('B', 64)));

    [Fact]
    public void Exact_old_version_and_package_identity_are_bound_into_the_approval()
    {
        var plan = new LivePartWritePlan(Scope, Hash, Disk, 0, false, DiskVersion: new(18000, 19000));
        var approval = Request(plan);
        Assert.Equal(approval, LivePartWriteRequest.Parse(approval.ToPayload()));
        var body = JsonNode.Parse(approval.ToPayload().GetRawText())!;
        body[LivePartWriteRequest.ApprovalField]!["diskVersion"]!["saved"] = 17000;
        Assert.Throws<ArgumentException>(() => LivePartWriteRequest.Parse(JsonSerializer.SerializeToElement(body)));
    }

    [Fact]
    public void Dirty_current_and_dry_run_plans_cannot_act()
    {
        var plan = new LivePartWritePlan(Scope, Hash, Disk, 0, false, DiskVersion: new(18000, 19000));
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with { Dirty = true }).ToJson()));
        Assert.Throws<ArgumentException>(() => LivePartWritePlan.Read((plan with { DiskVersion = new(19000, 19000) }).ToJson()));
        var dry = plan with { Scope = Scope with { OpenUpgrade = Scope.OpenUpgrade! with { DryRun = true } } };
        Assert.Throws<ArgumentException>(() => LivePartWriteRequest.Parse(Request(dry).ToPayload()));
    }

    [Theory]
    [InlineData(true, OpenPartVersionUpgrade.Code, true)]
    [InlineData(false, PackagedFileProvenance.UpgradePartSourceCode, true)]
    [InlineData(true, PackagedFileProvenance.UpgradePartSourceCode, false)]
    [InlineData(false, OpenPartVersionUpgrade.Code, false)]
    public void Only_the_matching_package_declaration_can_bind_either_upgrade_body(bool openTargets, string code, bool accepted)
    {
        const string title = "Upgrade one standalone part";
        var metadata = JsonSerializer.Serialize(new
        {
            id = UpgradeTargetInspection.ScriptId,
            title,
            effects = "modifies-models",
            status = "unverified",
            irreversible = true,
            supportsDryRun = true,
            openTargets,
            @params = new[] { new { name = "targets", type = "files", role = "targets", required = true } },
        });
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(metadata + code)));
        var package = new PackagedFileProvenance("2.2.0-e2.2", Hash.ToLowerInvariant(), digest, metadata, [], code);
        if (!accepted)
        {
            Assert.Throws<ArgumentException>(() => package.Validate(code));
            return;
        }

        Assert.Equal(title, package.Validate(code));
        var parameters = JsonSerializer.SerializeToElement(new { targets = new[] { Part } });
        var scope = WritePreflightRequest.FromPackage(package, parameters, CallerInfo.Windows);
        Assert.Equal([Part], scope.Targets);
        Assert.True(scope.NativeEdit?.UpgradeVersion);
    }

    private static LivePartWriteRequest Request(LivePartWritePlan plan) =>
        new(Change, "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
}
