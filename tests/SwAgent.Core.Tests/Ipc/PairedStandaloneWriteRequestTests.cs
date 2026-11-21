using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class PairedStandaloneWriteRequestTests
{
    private const string First = @"C:\Work\first.sldprt";
    private const string Second = @"C:\Work\second.sldprt";
    private const string Dimension = LivePartLoadedParent.Dimension;
    private const string Change = "c_01M7X91056B448GF66X067ZEHN";
    private static readonly string Digest = new('a', 64);
    private static readonly string[] Targets = [First, Second];
    private static readonly PairedStandaloneEdit Intent = new(new(First, Dimension, .022), new(Second, Dimension, .023));

    [Fact]
    public void Only_the_reviewed_two_batches_receive_grants()
    {
        var original = Payload(PairedStandaloneEdit.Code);
        var scope = DocumentWriteInspection.Bind(original, CallerInfo.Windows, null);
        Assert.Equal(Intent, PairedStandaloneEdit.Bind(original, scope));
        var lf = PairedStandaloneEdit.Code.Replace("\r\n", "\n", StringComparison.Ordinal);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.Equal(Intent, PairedStandaloneEdit.Bind(Payload(lf), scope));
        Assert.Equal(Intent, PairedStandaloneEdit.Bind(Payload(crlf), scope));
        Assert.Null(PairedStandaloneEdit.Bind(Payload(PairedStandaloneEdit.Code + "\nKit.Docs.SaveOpenPart(ctx.Params.GetFiles(\"targets\")[0]);"),
            scope));
        Assert.Throws<ArgumentException>(() => PairedStandaloneEdit.Bind(original, scope with
        {
            Targets = [First, @"C:\Other\FIRST.SLDPRT"],
        }));
    }

    [Fact]
    public void Authorization_pins_separate_saved_files_and_the_observed_active_member()
    {
        PairedStandaloneCurrent[] before =
        [
            new(new(new(1, 2, 0), 512, Digest), .020, false, 10, Digest),
            new(new(new(1, 3, 0), 512, Digest), .020, false, 11, Digest),
        ];
        var scope = new PairedStandaloneScope(new(42, DateTimeOffset.UnixEpoch), Intent);
        var plan = new PairedStandaloneWritePlan(scope, Guid.NewGuid().ToString("N"), Second, before);
        var request = new PairedStandaloneWriteRequest(Change, "owner", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var accepted = PairedStandaloneWriteRequest.Parse(request.ToPayload());
        Assert.Equal(Second, accepted.Plan.ActiveTarget);
        Assert.Equal(before, accepted.Plan.Current.ToArray());

        Assert.Throws<ArgumentException>(() => Parse(plan with { Current = [before[0], before[0]] }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { Current = [before[0], before[1] with { Dirty = true }] }));
        Assert.Throws<ArgumentException>(() => Parse(plan with { ActiveTarget = @"C:\Work\other.sldprt" }));
        Assert.Throws<ArgumentException>(() => PairedStandaloneWriteRequest.Parse(
            (request with { Plan = plan with { ActiveTarget = First } }).ToPayload()));

        PairedStandaloneWriteRequest Parse(PairedStandaloneWritePlan candidate) =>
            PairedStandaloneWriteRequest.Parse((request with { Plan = candidate, PlanHash = candidate.ComputeHash() }).ToPayload());
    }

    private static JsonElement Payload(string code) => JsonSerializer.SerializeToElement(new
    {
        code,
        purpose = "Update two standalone driving lengths",
        effects = "edits-open-document",
        targets = Targets,
        @params = new { dimension = Dimension, firstMetres = .022, secondMetres = .023 },
    });
}
