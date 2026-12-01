using System.Windows.Threading;
using SwAgent.Bridge.Jobs;
#if DEBUG
using SwAgent.Core.Ipc;
#endif

namespace SwAgent.Bridge.Tray;

internal sealed class WriteApprovalPresenter(Dispatcher dispatcher) : IWriteApprovalPresenter
{
#if DEBUG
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
