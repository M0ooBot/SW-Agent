using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>
/// One observed read waiting for, or past, the user's answer in Ask mode (SPEC/11 §6.1 item 7): its review, then either the
/// result that ended it (declined, expired, withdrawn, cancelled) or the read job it started.
/// </summary>
internal sealed class PendingRead : IDisposable
{
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal PendingRead(string id, AgentSession session, OverrideReview review, DateTimeOffset created)
    {
        Id = id;
        Session = session;
        Review = review;
        Created = created;
    }

    /// <summary>The read id (<c>r_…</c>) the agent polls with <c>sw_change</c>.</summary>
    public string Id { get; }

    /// <summary>The session that asked; only it polls or cancels the read.</summary>
    public AgentSession Session { get; }

    /// <summary>What the user is asked.</summary>
    public OverrideReview Review { get; }

    /// <summary>When it was asked.</summary>
    public DateTimeOffset Created { get; }

    /// <summary>How the read's waiver was decided once it runs: <c>asked</c> or <c>allowance</c>.</summary>
    public string? Decision { get; private set; }

    /// <summary>The result that ended the read without running it, once there is one.</summary>
    public ToolResult? Ended { get; private set; }

    /// <summary>The read's job, once the user allowed it.</summary>
    public Job? Job { get; private set; }

    /// <summary>When the read stopped waiting for the user (it ended, or its job started).</summary>
    public DateTimeOffset? SettledAt { get; private set; }

    /// <summary>Completes when the read stops waiting for the user.</summary>
    public Task Settled => _settled.Task;

    internal CancellationTokenSource Cancellation { get; } = new();

    /// <inheritdoc/>
    public void Dispose() => Cancellation.Dispose();

    internal void Run(Job job, string decision, DateTimeOffset at)
    {
        (Job, Decision, SettledAt) = (job, decision, at);
        _settled.TrySetResult();
    }

    internal void End(ToolResult result, DateTimeOffset at)
    {
        (Ended, SettledAt) = (result, at);
        _settled.TrySetResult();
    }
}

/// <summary>
/// The read-pending ledger (SPEC/11 §6.1 item 7): observed reads that Ask asks the user about, kept apart from the change history so
/// a question never holds the write slot. An agent gets <c>pending</c> with a read id and polls <c>sw_change</c>; once the user allows
/// it, the read runs as an ordinary observed-read job. In memory only: a bridge restart forgets the questions, as it closes their
/// windows. Finished entries are kept <see cref="Retention"/> for polls.
/// </summary>
/// <param name="gate">The override review gate.</param>
/// <param name="time">The clock.</param>
/// <param name="log">The bridge log.</param>
internal sealed class ReadReviews(OverrideReviewGate gate, TimeProvider time, IBridgeLog log)
{
    /// <summary>The prefix of a read id.</summary>
    public const string Prefix = "r_";

    /// <summary>How long a settled read stays pollable.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    // At most this many questions wait at once; a further request is refused rather than queueing windows without bound.
    private const int MaxWaiting = 16;
    private const int MaxEntries = 256;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingRead> _reads = new(StringComparer.Ordinal);

    /// <summary>The override review gate the ledger asks through.</summary>
    public OverrideReviewGate Gate { get; } = gate;

    /// <summary>Where a read the user did not let run is recorded with its outcome (SPEC/11 §9 item 3); none when null.</summary>
    public ObservedReadHistory? History { get; init; }

    /// <summary>Whether text is a read id: <c>r_</c> and a ULID, as job ids are formed.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Whether it is one.</returns>
    public static bool IsId([NotNullWhen(true)] string? text) =>
        text is { Length: > 2 } && text.StartsWith(Prefix, StringComparison.Ordinal) && JobId.TryParse(JobId.Prefix + text[Prefix.Length..], out _);

    /// <summary>
    /// Starts an observed read in Ask mode: runs it at once when a session allowance covers <c>mode.observed-read</c>, otherwise shows
    /// the review and runs it when the user allows it. Returns null when too many questions already wait.
    /// </summary>
    /// <param name="session">The asking session.</param>
    /// <param name="review">The review, whose id becomes the read id.</param>
    /// <param name="admittedAt">The gate's <see cref="OverrideReviewGate.Tightenings"/>, read just before the read's mode was read.</param>
    /// <param name="submit">Submits the read's job.</param>
    /// <returns>The pending read, or null.</returns>
    public PendingRead? Start(AgentSession session, OverrideReview review, int admittedAt, Func<Job> submit)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(submit);
        var read = new PendingRead(review.Id, session, review, time.GetUtcNow());
        lock (_gate)
        {
            Prune();
            if (_reads.Values.Count(item => !item.Settled.IsCompleted) >= MaxWaiting)
                return null;
            _reads[read.Id] = read;
        }
        if (Gate.Covering(session.SessionId, [SafetyRules.ModeObservedRead]) is { } covering)
        {
            log.Event("read.allowanceUsed", $"{read.Id}: allowed by {string.Join(",", covering.Select(item => item.Id))}");
            read.Run(submit(), ChangeWaiver.DecisionAllowance, time.GetUtcNow());
            return read;
        }
        _ = AskAsync(read, admittedAt, submit);
        return read;
    }

    /// <summary>A read by id, while it is kept.</summary>
    /// <param name="id">The read id.</param>
    /// <returns>The read, or null.</returns>
    public PendingRead? Find(string id)
    {
        lock (_gate)
            return _reads.GetValueOrDefault(id);
    }

    /// <summary>Cancels a read still waiting for the user; a running read is cancelled through its job.</summary>
    /// <param name="read">The read.</param>
    /// <returns>Whether its question was cancelled.</returns>
    public static bool CancelQuestion(PendingRead read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (read.Settled.IsCompleted)
            return false;
        try { read.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { return false; }
        return true;
    }

    /// <summary>Cancels every read of a session still waiting for the user: the session ended.</summary>
    /// <param name="sessionId">The session.</param>
    public void SessionExpired(string sessionId)
    {
        PendingRead[] waiting;
        lock (_gate)
            waiting = [.. _reads.Values.Where(read => read.Session.SessionId == sessionId && !read.Settled.IsCompleted)];
        foreach (var read in waiting)
            CancelQuestion(read);
    }

    private async Task AskAsync(PendingRead read, int admittedAt, Func<Job> submit)
    {
        try
        {
            var (outcome, _) = await Gate.AskAsync(read.Review, read.Session, admittedAt, read.Cancellation.Token).ConfigureAwait(false);
            if (outcome is OverrideOutcome.AllowedOnce or OverrideOutcome.AllowedForSession)
            {
                read.Run(submit(), ChangeWaiver.DecisionAsked, time.GetUtcNow());
                return;
            }
            read.End(Unanswered(read, outcome), time.GetUtcNow());
            History?.RecordUnrun(read.Id, read.Session, read.Review, read.Created, read.SettledAt!.Value, Outcome(outcome));
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            // The queue refused the job (the bridge is stopping); the read ends without running.
            log.Event("read.notStarted", $"{read.Id}: {error.Message}");
            read.End(ToolResult.Failure(ErrorCode.Cancelled, "SW-Agent stopped before the observed read could start. No read was started."), time.GetUtcNow());
        }
    }

    // The history's outcome of a read that did not run.
    private static string Outcome(OverrideOutcome outcome) => outcome switch
    {
        OverrideOutcome.Declined => "declined",
        OverrideOutcome.Expired => "expired",
        OverrideOutcome.Withdrawn => "withdrawn",
        OverrideOutcome.Cancelled => "cancelled",
        OverrideOutcome.Unavailable => "unavailable",
        _ => "not_shown",
    };

    // How a read the user did not allow ends: not confirmed, with mode.observed-read and the waiver listed (SPEC/11 §8.2 item 4).
    private static ToolResult Unanswered(PendingRead read, OverrideOutcome outcome)
    {
        const string Operation = "The observed read";
        var (code, message, field, next) = outcome switch
        {
            OverrideOutcome.Declined => (ErrorCode.NotConfirmed, Operation + SafetyRefusals.DeclinedEnding, "declined", (string?)null),
            OverrideOutcome.Expired => (ErrorCode.NotConfirmed, Operation + " confirmation expired.", "expired",
                "The user did not answer the SW-Agent review within 10 minutes, so no read was started. Ask the user whether they still want it, then submit it again."),
            OverrideOutcome.Withdrawn => (ErrorCode.NotConfirmed, Operation + SafetyRefusals.WithdrawnEnding, "withdrawn", WriteAdmission.WithdrawnNextStep),
            OverrideOutcome.Cancelled => (ErrorCode.Cancelled, "The observed read was cancelled before the user answered. No read was started.", null, null),
            OverrideOutcome.Unavailable => (ErrorCode.PreflightFailed,
                "The observed read needs the user's answer in the SW-Agent tray (the safety mode is Ask), and no tray is available to ask. No read was started.", null, null),
            _ => (ErrorCode.NotConfirmed, Operation + " confirmation could not be displayed.", null, null),
        };
        var result = SafetyRefusals.WithRule(ToolResult.Failure(code, message), SafetyRules.ModeObservedRead, next)
            .WithField(SafetyRefusals.WaiversField, SafetyRefusals.ToJson(
                read.Review.Waivers.Select(waiver => new SafetyWaiver(waiver.RuleId, waiver.Targets, waiver.Message))));
        return field is null ? result : result.WithField(field, JsonValue.Create(true)!);
    }

    // Drops settled reads past their retention, then the oldest settled ones over the bound; never a read whose job still runs.
    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var read in _reads.Values.Where(read => Finished(read) && now - read.SettledAt!.Value > Retention).ToArray())
            Remove(read);
        while (_reads.Count >= MaxEntries && _reads.Values.Where(Finished).MinBy(read => read.Created) is { } oldest)
            Remove(oldest);

        static bool Finished(PendingRead read) => read.SettledAt is not null && read.Job?.IsDone != false;
    }

    private void Remove(PendingRead read)
    {
        _reads.Remove(read.Id);
        read.Dispose();
    }
}
