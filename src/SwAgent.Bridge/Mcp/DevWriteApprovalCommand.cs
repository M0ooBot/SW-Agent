#if DEBUG
using System.Text;
using SwAgent.Bridge.Tray;

namespace SwAgent.Bridge.Mcp;

/// <summary>Approves one armed isolated test review through its own dispatcher.</summary>
internal static class DevWriteApprovalCommand
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    internal static async Task<TestCommandOutcome> RunAsync(WriteApprovalPresenter presenter, IReadOnlyList<string> args,
        CancellationToken cancel)
    {
        if (args is not [var changeId, var nonceText, var planHash, var actionText, var destinationText] ||
            !Guid.TryParseExact(nonceText, "N", out var nonce))
            return TestCommandOutcome.Fail("approve-write requires the exact change, nonce, plan hash, action and destination.");
        string action;
        string destination;
        try
        {
            action = Utf8.GetString(Convert.FromBase64String(actionText));
            destination = Utf8.GetString(Convert.FromBase64String(destinationText));
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return TestCommandOutcome.Fail("The action and destination must be UTF-8 encoded as base64.");
        }
        var refusal = await presenter.ApproveForTestAsync(changeId, nonce, planHash, action, destination, cancel).ConfigureAwait(false);
        return refusal is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail(refusal);
    }
}
#endif
