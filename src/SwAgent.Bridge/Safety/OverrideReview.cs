using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Safety;

/// <summary>What an override review asks about (SPEC/11 §8.1).</summary>
internal enum OverrideReviewKind
{
    /// <summary>An agent-v1 write whose plan carries waivers.</summary>
    Write,

    /// <summary>An unrestricted snippet (<c>mode.unrestricted</c>, SPEC/11 §7.1).</summary>
    Unrestricted,

    /// <summary>An observed read (<c>mode.observed-read</c>, SPEC/11 §6.1 item 7).</summary>
    ObservedRead,
}

/// <summary>One check a reviewed change or read would skip, as the window shows it.</summary>
/// <param name="RuleId">The registered rule.</param>
/// <param name="Summary">The rule's summary for the user.</param>
/// <param name="Message">The specific message, as the refusal would have said it.</param>
/// <param name="Targets">What it applies to.</param>
/// <param name="CarriedFrom">For a rule an earlier change's act met and this request carried with <c>priorChangeId</c>: that change.</param>
internal sealed record OverrideWaiver(string RuleId, string Summary, string Message, ImmutableArray<string> Targets, string? CarriedFrom = null)
{
    /// <summary>The window's row for a waiver.</summary>
    /// <param name="waiver">The waiver.</param>
    /// <param name="carriedFrom">The change it was carried from, or null.</param>
    /// <returns>The row.</returns>
    public static OverrideWaiver From(SafetyWaiver waiver, string? carriedFrom = null)
    {
        ArgumentNullException.ThrowIfNull(waiver);
        return new(waiver.RuleId, SafetyRules.Find(waiver.RuleId)?.Summary ?? waiver.RuleId, waiver.Message, [.. waiver.Targets], carriedFrom);
    }
}

/// <summary>
/// The override review of one change or read (SPEC/11 §8.1): who asks and why, what it touches, each check it would skip, the
/// recovery and verification it will have, the code it runs and, for a write that also needs today's confirmation, that write
/// review, so the user sees one window per change.
/// </summary>
/// <param name="Id">The change id (<c>c_…</c>) or read id (<c>r_…</c>).</param>
/// <param name="Kind">What is asked about.</param>
/// <param name="Owner">The agent and session asking, for the user.</param>
/// <param name="Caller">Where the agent runs (Windows, or WSL and its distribution).</param>
/// <param name="Purpose">The request's purpose.</param>
/// <param name="Targets">The targets and destinations, one line each (a role and a path).</param>
/// <param name="Waivers">The checks it would skip, at least one.</param>
/// <param name="RecoveryLevel">The recovery the job will have, in words.</param>
/// <param name="VerificationLevel">The verification it will have, in words.</param>
/// <param name="Code">The C# it runs, when the review shows it.</param>
/// <param name="Write">The write review of a change that also needs today's confirmation, shown in the same window.</param>
/// <param name="Hash">What the answer binds to: the plan hash of a change, the SHA-256 of a read's code.</param>
internal sealed record OverrideReview(string Id, OverrideReviewKind Kind, string Owner, string Caller, string Purpose,
    ImmutableArray<string> Targets, ImmutableArray<OverrideWaiver> Waivers, string RecoveryLevel, string VerificationLevel,
    string? Code, WriteApproval? Write, string Hash)
{
    /// <summary>The rules the checkbox would allow for the session: those an allowance can cover.</summary>
    public ImmutableArray<string> AllowableRules =>
        [.. Waivers.Select(waiver => waiver.RuleId).Where(SessionAllowances.CanCover).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>Whether allowing these rules would let the session run unrestricted snippets without asking (SPEC/11 §8.3).</summary>
    public bool AllowsUnrestricted => AllowableRules.Contains(SafetyRules.ModeUnrestricted);

    /// <summary>Every waived rule id, in order.</summary>
    public string RuleList => string.Join(",", Waivers.Select(waiver => waiver.RuleId));

    /// <summary>The SHA-256 of a read's code, as an observed read's review binds to it.</summary>
    /// <param name="code">The code.</param>
    /// <returns>Lower-case hex.</returns>
    public static string CodeHash(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

#if DEBUG
    /// <summary>The disposable SolidWorks generation a Debug test driver may answer this review for.</summary>
    internal SwAgent.Core.Ipc.InstanceRef? TestBinding { get; init; }
#endif
}

/// <summary>The user's answer to an override review.</summary>
internal enum OverrideAnswer
{
    /// <summary>Cancel, or the window closed: the change or read is declined.</summary>
    Declined,

    /// <summary>Allow once.</summary>
    AllowOnce,

    /// <summary>Allow, and allow these rules for the agent session (SPEC/11 §8.3).</summary>
    AllowForSession,
}

/// <summary>Shows override reviews (the tray's <c>OverrideReviewWindow</c>).</summary>
internal interface IOverrideReviewPresenter
{
    /// <summary>Shows the review and returns the user's answer. Closes the window before completing, including on cancellation.</summary>
    /// <param name="review">The review.</param>
    /// <param name="cancellationToken">Expiry, withdrawal or the caller's cancellation.</param>
    /// <returns>The answer.</returns>
    Task<OverrideAnswer> ReviewAsync(OverrideReview review, CancellationToken cancellationToken);
}

/// <summary>How an override review ended.</summary>
internal enum OverrideOutcome
{
    /// <summary>Allowed once.</summary>
    AllowedOnce,

    /// <summary>Allowed, and the rules were allowed for the session.</summary>
    AllowedForSession,

    /// <summary>The user declined: final for this change, in every mode (SPEC/11 §8.2 item 4).</summary>
    Declined,

    /// <summary>Unanswered for the review's 10 minutes.</summary>
    Expired,

    /// <summary>The user moved to a stricter mode while it was open (SPEC/11 §5.2 item 5).</summary>
    Withdrawn,

    /// <summary>The change or read was cancelled (the agent, its session ending, a shutdown).</summary>
    Cancelled,

    /// <summary>The window could not be shown.</summary>
    NotShown,

    /// <summary>No tray is available to ask (a headless bridge).</summary>
    Unavailable,
}

/// <summary>
/// The Ask mode gate (SPEC/11 §8): shows the override review of a change or read, answers it with a session allowance where one
/// covers every rule, expires an unanswered review after 10 minutes, and withdraws every open review when the user moves to a
/// stricter mode. One gate serves the write gate and the read-pending ledger.
/// </summary>
internal sealed class OverrideReviewGate(IOverrideReviewPresenter? presenter, SessionAllowances allowances, TimeProvider time, IBridgeLog log,
    TimeSpan? timeout = null)
{
    /// <summary>How long a review waits for the user.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly HashSet<CancellationTokenSource> _open = [];
    private int _tightenings;

    /// <summary>The session allowances the gate grants and consults.</summary>
    public SessionAllowances Allowances { get; } = allowances;

    /// <summary>Whether a tray can show reviews.</summary>
    public bool CanAsk => presenter is not null;

    /// <summary>How many times the mode became stricter since the bridge started; a change admitted before the last one is withdrawn.</summary>
    public int Tightenings => Volatile.Read(ref _tightenings);

    /// <summary>
    /// Withdraws every open review: the user moved to a stricter mode (SPEC/11 §5.2 item 5). A review that starts later for a change
    /// admitted before this is withdrawn too (see <see cref="AskAsync"/>). Returns at once: the windows close on the tray's thread.
    /// </summary>
    public void Tighten()
    {
        CancellationTokenSource[] open;
        lock (_gate)
        {
            _tightenings++;
            open = [.. _open];
        }
        if (open.Length == 0)
            return;
        log.Event("safetyMode.reviewsWithdrawn", $"{open.Length} open override review(s) withdrawn by a stricter mode");
        // Cancelling runs the reviews' continuations; never on the tray thread that raised this.
        _ = Task.Run(() =>
        {
            foreach (var source in open)
            {
                try { source.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        });
    }

    /// <summary>
    /// Watches a question the gate does not show itself (the write confirmation of a change a session allowance covers): its token is
    /// cancelled when the mode becomes stricter. Null when the mode already became stricter after <paramref name="admittedAt"/>.
    /// </summary>
    /// <param name="admittedAt">The value of <see cref="Tightenings"/> when the change was admitted.</param>
    /// <returns>The watch, to dispose when the question ends, or null.</returns>
    public Withdrawal? Watch(int admittedAt)
    {
        var withdrawal = new Withdrawal(this);
        lock (_gate)
        {
            if (admittedAt != _tightenings)
            {
                withdrawal.Source.Dispose();
                return null;
            }
            _open.Add(withdrawal.Source);
        }
        return withdrawal;
    }

    /// <summary>Whether the mode has not become stricter since <paramref name="admittedAt"/>: an answer given now still counts.</summary>
    /// <param name="admittedAt">The value of <see cref="Tightenings"/> when the change or read was admitted.</param>
    /// <returns>Whether it is still current.</returns>
    public bool IsCurrent(int admittedAt)
    {
        lock (_gate)
            return admittedAt == _tightenings;
    }

    /// <summary>A question the gate withdraws when the mode becomes stricter; dispose it when the question ends.</summary>
    internal sealed class Withdrawal(OverrideReviewGate gate) : IDisposable
    {
        public CancellationTokenSource Source { get; } = new();

        public CancellationToken Token => Source.Token;

        public bool IsWithdrawn => Source.IsCancellationRequested;

        public void Dispose()
        {
            lock (gate._gate)
                gate._open.Remove(Source);
            Source.Dispose();
        }
    }

    /// <summary>The allowances covering every rule of a review for the session, or null when the review must be shown.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="ruleIds">The rules.</param>
    /// <returns>The allowances, or null.</returns>
    public IReadOnlyList<SessionAllowance>? Covering(string sessionId, IReadOnlyCollection<string> ruleIds) =>
        Allowances.Covering(sessionId, ruleIds);

    /// <summary>
    /// Shows a review and waits for the answer. On Allow for the session, grants the allowance. A change admitted before the mode last
    /// became stricter (<paramref name="admittedAt"/> below <see cref="Tightenings"/>) is withdrawn without a window.
    /// </summary>
    /// <param name="review">The review.</param>
    /// <param name="session">The session asking.</param>
    /// <param name="admittedAt">The value of <see cref="Tightenings"/> when the change or read was admitted.</param>
    /// <param name="cancellation">The change's or read's own cancellation.</param>
    /// <returns>How it ended, and the allowance granted, if any.</returns>
    public async Task<(OverrideOutcome Outcome, SessionAllowance? Allowance)> AskAsync(OverrideReview review, AgentSession session, int admittedAt,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(session);
        if (presenter is null)
            return (OverrideOutcome.Unavailable, null);
        using var withdrawal = Watch(admittedAt);
        if (withdrawal is null)
            return (OverrideOutcome.Withdrawn, null);
        using var expires = new CancellationTokenSource(timeout ?? DefaultTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(expires.Token, withdrawal.Token, cancellation);
        try
        {
            var answer = await presenter.ReviewAsync(review, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            // An answer given after the user moved to a stricter mode does not count, and grants nothing (the click raced the switch).
            if (!IsCurrent(admittedAt))
                return (OverrideOutcome.Withdrawn, null);
            switch (answer)
            {
                case OverrideAnswer.AllowForSession:
                    var allowance = Allowances.Grant(session.SessionId, session.DisplayClient, review.AllowableRules, review.Id);
                    log.Event("safetyMode.allowanceGranted", $"{review.Id}: {string.Join(",", allowance?.RuleIds ?? [])} for {AgentSession.SessionRef(session.SessionId)}");
                    return (allowance is null ? OverrideOutcome.AllowedOnce : OverrideOutcome.AllowedForSession, allowance);
                case OverrideAnswer.AllowOnce:
                    return (OverrideOutcome.AllowedOnce, null);
                default:
                    return (OverrideOutcome.Declined, null);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return (withdrawal.IsWithdrawn ? OverrideOutcome.Withdrawn
                : cancellation.IsCancellationRequested ? OverrideOutcome.Cancelled : OverrideOutcome.Expired, null);
        }
        catch (InvalidOperationException error)
        {
            log.Event("safetyMode.reviewNotShown", $"{review.Id}: {error.Message}");
            return (OverrideOutcome.NotShown, null);
        }
    }
}
