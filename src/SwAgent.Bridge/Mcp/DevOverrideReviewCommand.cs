#if DEBUG
using System.Text.RegularExpressions;
using SwAgent.Bridge.Tray;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// Answers one armed override review of an isolated test bridge through the real window (SPEC/11 §8.2 item 5), as
/// <see cref="DevWriteApprovalCommand"/> does for the write confirmation: <c>approve-override &lt;id&gt; &lt;hash&gt; &lt;rules&gt; once|session</c>,
/// <c>decline-override &lt;id&gt; &lt;hash&gt; &lt;rules&gt;</c> and <c>inspect-override &lt;id&gt; &lt;hash&gt; &lt;rules&gt;</c>. The id is the change or read,
/// the hash what the answer binds to (the change's plan hash, or the SHA-256 of the read's code) and the rules every waived rule
/// id, comma-separated in the review's order. Only a review bound to the disposable SolidWorks generation answers.
/// </summary>
internal static partial class DevOverrideReviewCommand
{
    internal enum Verb
    {
        Approve,
        Decline,
        Inspect,
    }

    [GeneratedRegex("^(c|r)_[0-9A-Z]{26}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReviewId();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256();

    [GeneratedRegex("^[a-z0-9.-]+(,[a-z0-9.-]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Rules();

    internal static async Task<TestCommandOutcome> RunAsync(WriteApprovalPresenter presenter, IReadOnlyList<string> args, Verb verb,
        CancellationToken cancel)
    {
        var count = verb == Verb.Approve ? 4 : 3;
        if (args.Count != count || !ReviewId().IsMatch(args[0]) || !Sha256().IsMatch(args[1]) || !Rules().IsMatch(args[2]) ||
            verb == Verb.Approve && args[3] is not ("once" or "session"))
            return TestCommandOutcome.Fail(verb == Verb.Approve
                ? "approve-override takes the change or read id, its hash, its comma-separated rules and once or session."
                : $"{(verb == Verb.Decline ? "decline" : "inspect")}-override takes the change or read id, its hash and its comma-separated rules.");
        if (verb == Verb.Inspect)
        {
            if (!DevWriteApprovalEvidence.Requested)
                return TestCommandOutcome.Fail("inspect-override requires explicitly enabled evidence.");
            var inspected = await presenter.InspectOverrideForTestAsync(args[0], args[1], args[2], cancel).ConfigureAwait(false);
            return inspected.Refusal is { } reason ? TestCommandOutcome.Fail(reason) : TestCommandOutcome.Answer(inspected.Evidence!);
        }
        var refusal = await presenter.AnswerOverrideForTestAsync(args[0], args[1], args[2],
            verb == Verb.Decline ? null : args[3] == "session", cancel).ConfigureAwait(false);
        return refusal is null ? TestCommandOutcome.Ok() : TestCommandOutcome.Fail(refusal);
    }
}
#endif
