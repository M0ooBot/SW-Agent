using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>SPEC/11 §7: the unrestricted snippet's wire records, their bindings and the recovery level its copies give.</summary>
public sealed class UnrestrictedSnippetTests
{
    private static readonly InstanceRef Instance = new(4242, new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));

    private static UnrestrictedSnippetRequest Request(string[]? targets = null, JsonObject? parameters = null, string? output = null, int minutes = 10) =>
        new(Instance, "worker-1", "ctx.SetResult(1);", "Fix a dimension.", targets ?? [@"C:\Work\a.SLDPRT"], output, parameters ?? [], minutes, "session-1");

    [Fact]
    public void A_request_round_trips_through_its_payload()
    {
        var request = Request(output: @"C:\Work\out");
        var parsed = UnrestrictedSnippetRequest.Parse(request.ToPayload());
        Assert.Equal(request.ToPayload().GetRawText(), parsed.ToPayload().GetRawText());
    }

    public static TheoryData<UnrestrictedSnippetRequest> Invalid => new()
    {
        Request(targets: ["  "]),
        Request(targets: [@"C:\Work\a.SLDPRT", @"c:\work\A.sldprt"]),
        Request(targets: [.. Enumerable.Range(0, 33).Select(index => $@"C:\Work\{index}.SLDPRT")]),
        Request(parameters: new JsonObject { ["targets"] = "x" }),
        Request(output: "relative"),
        Request(minutes: 0),
        Request(minutes: 121),
        Request() with { OwnerSessionId = "" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void An_invalid_scope_is_refused(UnrestrictedSnippetRequest request) =>
        Assert.Throws<ArgumentException>(() => UnrestrictedSnippetRequest.Parse(request.ToPayload()));

    [Fact]
    public void A_dispatch_binds_its_plan_hash_and_owner()
    {
        var plan = new UnrestrictedSnippetPlan(Request(), "34.1.1", [], [@"C:\Work\a.SLDPRT"], []);
        var act = new UnrestrictedSnippetActRequest("c_01M94WR4QPB5WRQMK53ZA9QY14", "session-1", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(plan.ComputeHash(), UnrestrictedSnippetActRequest.Parse(act.ToPayload()).PlanHash);
        Assert.Throws<ArgumentException>(() => UnrestrictedSnippetActRequest.Parse((act with { PlanHash = new string('0', 64) }).ToPayload()));
        Assert.Throws<ArgumentException>(() => UnrestrictedSnippetActRequest.Parse((act with { OwnerSessionId = "other" }).ToPayload()));
        Assert.Throws<ArgumentException>(() => UnrestrictedSnippetPlan.Parse((plan with { ClosedTargets = [] }).ToJson()));
    }

    [Fact]
    public void The_recovery_level_follows_what_was_copied()
    {
        UnrestrictedLiveCopy copied = new("document:a", "a", "", @"C:\b\live\a.SLDPRT");
        UnrestrictedLiveCopy failed = copied with { Copy = null, Error = "no" };
        UnrestrictedDiskCopy disk = new(@"C:\Work\a.SLDPRT", @"C:\b\disk\a.SLDPRT", 1, new string('a', 64), true);
        Assert.Equal(UnrestrictedCopies.UnverifiedCopy, new UnrestrictedCopies("c", [copied], [], false, []).RecoveryLevel);
        Assert.Equal(UnrestrictedCopies.DiskBackup, new UnrestrictedCopies("c", [copied, failed], [disk], false, []).RecoveryLevel);
        Assert.Equal(UnrestrictedCopies.DiskBackup, new UnrestrictedCopies("c", [], [disk], false, []).RecoveryLevel);
        Assert.Equal(UnrestrictedCopies.NoRecovery, new UnrestrictedCopies("c", [failed], [], false, []).RecoveryLevel);
        var manifest = new UnrestrictedCopies("c", [copied], [disk], true, ["x: locked"]);
        Assert.Equal(manifest.ToJson().ToJsonString(), UnrestrictedCopies.Parse(manifest.ToUtf8()).ToJson().ToJsonString());
    }
}
