using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Jobs;

public sealed class PairedInterruptionTests
{
    [Fact]
    public void Bound_checkpoint_reports_only_the_historical_members_of_the_approved_pair()
    {
        using var folder = new TempFolder();
        var digest = new string('A', 64);
        var changed = new string('B', 64);
        var scope = new PairedStandaloneScope(new InstanceRef(42, DateTimeOffset.UnixEpoch),
            new(new(@"C:\Work\first.sldprt", LivePartLoadedParent.Dimension, .022),
                new(@"C:\Work\second.sldprt", LivePartLoadedParent.Dimension, .023)));
        var before = new PairedStandaloneCurrent[]
        {
            new(new(new(1, 2, 0), 500, digest), .020, false, 10, digest),
            new(new(new(1, 3, 0), 500, digest), .020, false, 11, digest),
        };
        var plan = new PairedStandaloneWritePlan(scope, Guid.NewGuid().ToString("N"), scope.Edit.Second.Target, before);
        var approved = new PairedStandaloneWriteRequest("c_01M7X91056B448GF66X067ZEHN", "owner",
            Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var first = new { path = scope.Edit.First.Target, lastVerified = "expected", attempted = true, model = new { contentSha256 = changed, metres = .022, dirty = true } };
        var second = new { path = scope.Edit.Second.Target, lastVerified = "original", attempted = false, model = new { contentSha256 = digest, metres = .020, dirty = false } };
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            approved.ChangeId,
            approved.PlanHash,
            scope.Instance,
            parts = new[]
            {
                new { first.path, before[0].Disk, expectedResult = first.model },
                new { second.path, before[1].Disk, expectedResult = second.model },
            },
        }, JsonSerializerOptions.Web);
        var archivePath = Path.Combine(folder.Path, "paired-standalone-manifest.json");
        File.WriteAllBytes(archivePath, manifest);
        var checkpointPath = Path.Combine(folder.Path, "paired-standalone-progress.json");
        var proof = JsonSerializer.SerializeToNode(new
        {
            approved.ChangeId,
            approved.PlanHash,
            scope.Instance,
            manifestSha256 = Convert.ToHexString(SHA256.HashData(manifest)),
            phase = "running",
            members = new[] { first, second },
        }, JsonSerializerOptions.Web)!.AsObject();
        File.WriteAllText(checkpointPath, proof.ToJsonString());

        var observed = Assert.IsType<JsonObject>(PairedInterruption.Read(folder.Path, approved));
        Assert.Equal("expected", observed["members"]![0]!["lastVerified"]!.GetValue<string>());
        Assert.True(PairedInterruption.HasVerifiedFirstMemberOnly(observed));
        observed["members"]![1]!["attempted"] = true;
        Assert.False(PairedInterruption.HasVerifiedFirstMemberOnly(observed));

        proof["phase"] = "verified";
        File.WriteAllText(checkpointPath, proof.ToJsonString());
        Assert.Null(PairedInterruption.Read(folder.Path, approved));

        proof["phase"] = "running";
        proof["members"]![0]!["path"] = second.path;
        File.WriteAllText(checkpointPath, proof.ToJsonString());
        Assert.Null(PairedInterruption.Read(folder.Path, approved));

        proof["members"]![0]!["path"] = first.path;
        File.WriteAllText(checkpointPath, proof.ToJsonString());
        File.AppendAllText(archivePath, " ");
        Assert.Null(PairedInterruption.Read(folder.Path, approved));
    }
}
