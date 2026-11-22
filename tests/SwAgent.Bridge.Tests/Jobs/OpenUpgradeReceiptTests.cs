using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class OpenUpgradeReceiptTests
{
    private static readonly string Manifest = new('a', 64);
    private static readonly string Script = new('b', 64);
    private static readonly OpenPartVersionUpgrade Package = new("2.2.0-e2.2", Manifest, Script);

    [Fact]
    public void Verified_package_provenance_can_be_decorated_more_than_once()
    {
        var worker = ToolResult.Success("Verified.", ("packageVersion", Package.PackageVersion),
            ("packageManifestSha256", Manifest), ("packageScriptSha256", Script));
        var once = WriteAdmission.WithOpenUpgradePackage(worker, Package);
        var repeated = WriteAdmission.WithOpenUpgradePackage(once, Package).ToJson();
        Assert.True(JsonNode.DeepEquals(repeated, once.ToJson()));
        Assert.Equal(UpgradeTargetInspection.ScriptId, repeated["scriptId"]?.GetValue<string>());
    }

    [Fact]
    public void Verified_upgrade_receipt_rejects_a_different_package_or_version()
    {
        var plan = new LivePartWritePlan(
            new(new(42, DateTimeOffset.UnixEpoch), new(@"C:\fixture\part.SLDPRT", "", 0, true), OpenUpgrade: Package),
            Manifest, new(new(1, 2, 3), 4096, Manifest), 0, false, DiskVersion: new(18000, 19000));
        var receipt = new JsonObject
        {
            ["beforeSavedVersion"] = 18000, ["savedVersion"] = 19000, ["writerVersion"] = 19000,
            ["packageVersion"] = Package.PackageVersion, ["packageManifestSha256"] = Manifest, ["packageScriptSha256"] = Script,
        };
        Assert.True(WriteAdmission.VerifiedOpenUpgrade(receipt, Package, plan));
        receipt["packageScriptSha256"] = Manifest;
        Assert.False(WriteAdmission.VerifiedOpenUpgrade(receipt, Package, plan));
        receipt["packageScriptSha256"] = Script;
        receipt["savedVersion"] = 18000;
        Assert.False(WriteAdmission.VerifiedOpenUpgrade(receipt, Package, plan));
    }
}
