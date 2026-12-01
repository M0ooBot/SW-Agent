#if DEBUG
using System.Text;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tray;

namespace SwAgent.Bridge.Mcp;

/// <summary>Approves one armed isolated test review through its own dispatcher.</summary>
internal static class DevWriteApprovalCommand
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    internal static async Task<TestCommandOutcome> RunAsync(WriteApprovalPresenter presenter, IReadOnlyList<string> args,
        CancellationToken cancel, bool decline = false, bool inspect = false)
    {
        if (args.Count is not (5 or 8) || !Guid.TryParseExact(args[1], "N", out var nonce))
            return TestCommandOutcome.Fail("The command requires the exact change, nonce, plan hash, action and destination.");
        string action;
        string destination;
        try
        {
            action = Utf8.GetString(Convert.FromBase64String(args[3]));
            destination = Utf8.GetString(Convert.FromBase64String(args[4]));
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return TestCommandOutcome.Fail("The action and destination must be UTF-8 encoded as base64.");
        }
        if (inspect)
        {
            if (args.Count != 5 || !DevWriteApprovalEvidence.Requested)
                return TestCommandOutcome.Fail("inspect-write requires explicitly enabled evidence and one exact file destination.");
            var result = await presenter.InspectForTestAsync(args[0], nonce, args[2], action, destination, cancel).ConfigureAwait(false);
            return result.Refusal is { } reason ? TestCommandOutcome.Fail(reason) : TestCommandOutcome.Answer(result.Evidence!);
        }
        if (decline)
        {
            if (args.Count != 5)
                return TestCommandOutcome.Fail("decline-write requires one exact file destination.");
            var result = await presenter.DeclineForTestAsync(args[0], nonce, args[2], action, destination, cancel).ConfigureAwait(false);
            return result.Refusal is { } reason ? TestCommandOutcome.Fail(reason) : TestCommandOutcome.Answer(result.Owner!);
        }
        var expected = args.Count == 8 ? new TestCreatedDocumentApproval(args[5], args[6], args[7]) : null;
        var refusal = await presenter.ApproveForTestAsync(args[0], nonce, args[2], action, destination, expected, cancel).ConfigureAwait(false);
        return refusal is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail(refusal);
    }
}
#endif
