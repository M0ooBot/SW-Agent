using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;
#if DEBUG
using SwAgent.Core.Ipc;
#endif

namespace SwAgent.Bridge.Tray;

/// <summary>
/// Shows the tray's reviews on its dispatcher: the write confirmation (DESIGN §12.4) and Ask mode's override review (SPEC/11 §8.1).
/// Each review is its own window; any number can be open at once.
/// </summary>
internal sealed class WriteApprovalPresenter(Dispatcher dispatcher) : IWriteApprovalPresenter, IOverrideReviewPresenter
{
#if DEBUG
    private sealed record PendingOverride(OverrideReview Review, OverrideReviewWindow Window, Task<OverrideAnswer> Closed, CancellationToken Cancellation);
    private readonly List<PendingOverride> _overrides = [];

    // The Debug driver answers one exact override review (SPEC/11 §8.2 item 5): the change or read, what its answer binds to (the
    // plan hash, or the read's code hash) and every waived rule, for the disposable SolidWorks generation only.
    private string? CheckOverride(string id, string hash, string rules, out PendingOverride? pending)
    {
        pending = _overrides.LastOrDefault(item => item.Review.Id == id && !item.Closed.IsCompleted && !item.Cancellation.IsCancellationRequested);
        if (pending is null)
            return "No override review is pending.";
        var review = pending.Review;
        return review.TestBinding is { } binding && binding == TestApprovalTarget && review.Hash == hash && review.RuleList == rules
            ? null : "The pending override review does not match the requested id, hash and rules.";
    }

    internal Task<string?> AnswerOverrideForTestAsync(string id, string hash, string rules, bool? forSession, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<string?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckOverride(id, hash, rules, out var pending) is { } refusal)
                return refusal;
            if (forSession is not { } session)
            {
                pending!.Window.Close();
                return null;
            }
            if (session && pending!.Review.AllowableRules.IsEmpty)
                return "This override review has no rule to allow for the session.";
            // As a person answers: read to the end, set the checkbox, then press the armed verb.
            pending!.Window.ScrollToEnd();
            pending.Window.SetForSessionForTest(session);
            if (!pending.Window.IsRenderedForTest)
                return "The exact override review is not armed.";
            return pending.Window.TryAllow(session) ? null : "The exact override review is not armed.";
        }, DispatcherPriority.Normal, cancellationToken).Task;

    internal Task<(string? Refusal, string? Evidence)> InspectOverrideForTestAsync(string id, string hash, string rules, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<(string?, string?)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CheckOverride(id, hash, rules, out var pending) is { } refusal)
                return (refusal, null);
            // The top of the review as it opens: what is visible before any scrolling.
            if (!pending!.Window.IsVisible || !pending.Window.IsLoaded)
                return ("The exact override review is not armed.", null);
            return DevWriteApprovalEvidence.CaptureOverride(pending.Window) is { } evidence
                ? (null, evidence) : ("No bounded capture is available for this override review.", null);
        }, DispatcherPriority.Normal, cancellationToken).Task;

    private sealed record PendingReview(WriteApproval Approval, WriteApprovalWindow Window, Task<bool> Closed, CancellationToken Cancellation);
    private PendingReview? _pending;
    internal InstanceRef? TestApprovalTarget { get; set; }

    internal Task<(string? Refusal, string? Evidence)> InspectForTestAsync(string changeId, Guid nonce, string planHash,
        string action, string destination, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<(string?, string?)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var refusal = CheckPending(changeId, nonce, planHash, action, destination, null, out var pending);
            if (refusal is not null)
                return (refusal, null);
            if (!pending!.Window.IsRenderedForTest)
                return ("The exact write confirmation is not armed.", null);
            return DevWriteApprovalEvidence.Capture(pending.Window, pending.Approval) is { } evidence
                ? (null, evidence) : ("No bounded capture is available for this write confirmation.", null);
        }, DispatcherPriority.Normal, cancellationToken).Task;

    internal Task<string?> ApproveForTestAsync(string changeId, Guid nonce, string planHash, string action, string destination,
        TestCreatedDocumentApproval? expectedCreated, CancellationToken cancellationToken) => dispatcher.InvokeAsync<string?>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var refusal = CheckPending(changeId, nonce, planHash, action, destination, expectedCreated, out var pending);
            return refusal ?? (pending!.Window.TryApprove() ? null : "The exact write confirmation is not armed.");
        }, DispatcherPriority.Normal, cancellationToken).Task;

    internal Task<(string? Refusal, string? Owner)> DeclineForTestAsync(string changeId, Guid nonce, string planHash,
        string action, string destination, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync<(string?, string?)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var refusal = CheckPending(changeId, nonce, planHash, action, destination, null, out var pending);
            if (refusal is not null)
                return (refusal, null);
            var owner = pending!.Window.OwnerLineForTest();
            pending.Window.Close();
            return (null, owner);
        }, DispatcherPriority.Normal, cancellationToken).Task;

    private string? CheckPending(string changeId, Guid nonce, string planHash, string action, string destination,
        TestCreatedDocumentApproval? expectedCreated, out PendingReview? pending)
    {
        pending = _pending;
        if (pending is null || pending.Closed.IsCompleted || pending.Cancellation.IsCancellationRequested)
            return "No write confirmation is pending.";
        var approval = pending.Approval;
        return approval.TestBinding is { } binding && binding.Instance == TestApprovalTarget && binding.Nonce == nonce &&
            approval.ChangeId == changeId && approval.PlanSha256 == planHash && approval.Action == action &&
            MatchesDestination(approval, destination, expectedCreated)
            ? null : "The pending review does not match the requested change, plan, action and destination.";
    }

    private static bool MatchesDestination(WriteApproval approval, string destination, TestCreatedDocumentApproval? expectedCreated)
    {
        if (expectedCreated is null)
            return approval.TestCreatedDocument is null &&
                string.Equals(approval.Destination, destination, StringComparison.OrdinalIgnoreCase) &&
                approval.Destination.StartsWith(@"C:\SwAgentSpikes\", StringComparison.OrdinalIgnoreCase);
        return approval.TestCreatedDocument == expectedCreated && approval.Destination == destination &&
            approval.Action is "Close" or "Recover";
    }
#endif

    public Task<OverrideAnswer> ReviewAsync(OverrideReview review, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync(() => ShowOverrideAsync(review, cancellationToken), DispatcherPriority.Normal,
            cancellationToken).Task.Unwrap();

    private async Task<OverrideAnswer> ShowOverrideAsync(OverrideReview review, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = new OverrideReviewWindow(review);
        var closed = new TaskCompletionSource<OverrideAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult(window.Answer);
        using var registration = cancellationToken.Register(() => dispatcher.BeginInvoke(() =>
        {
            if (!closed.Task.IsCompleted)
                window.Close();
        }));
#if DEBUG
        PendingOverride? pending = null;
        if (TestApprovalTarget is not null && review.TestBinding == TestApprovalTarget)
            _overrides.Add(pending = new(review, window, closed.Task, cancellationToken));
        try
        {
            if (pending is not null && DevWriteApprovalEvidence.Requested)
                DevWriteApprovalEvidence.ObserveShow(window);
            else
#endif
                window.Show();
            var answer = await closed.Task.ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            return answer;
#if DEBUG
        }
        finally
        {
            if (pending is not null)
                _overrides.Remove(pending);
        }
#endif
    }

    public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync(() => ShowAsync(approval, cancellationToken), DispatcherPriority.Normal,
            cancellationToken).Task.Unwrap();

    private async Task<bool> ShowAsync(WriteApproval approval, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = new WriteApprovalWindow(approval);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult(window.Approved);
        using var registration = cancellationToken.Register(() => dispatcher.BeginInvoke(() =>
        {
            if (!closed.Task.IsCompleted)
                window.Close();
        }));
#if DEBUG
        if (TestApprovalTarget is not null && approval.TestBinding?.Instance == TestApprovalTarget)
            _pending = new(approval, window, closed.Task, cancellationToken);
        try
        {
#endif
#if DEBUG
            if (_pending?.Window == window && DevWriteApprovalEvidence.Requested)
                DevWriteApprovalEvidence.ObserveShow(window);
            else
#endif
                window.Show();
            var approved = await closed.Task.ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            return approved;
#if DEBUG
        }
        finally
        {
            if (_pending?.Window == window)
                _pending = null;
        }
#endif
    }
}
