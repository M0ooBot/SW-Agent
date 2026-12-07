using System.Collections.Concurrent;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Safety;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>
/// A tray presenter for bridge tests: records every write confirmation and override review (SPEC/11 §8) and answers each as told.
/// <see cref="Hold"/> keeps a review open until the test answers it or the bridge withdraws or expires it.
/// </summary>
internal sealed class FakeReviews : IWriteApprovalPresenter, IOverrideReviewPresenter
{
    private readonly ConcurrentQueue<OverrideReview> _reviews = new();
    private readonly ConcurrentQueue<WriteApproval> _approvals = new();
    private readonly Channel<OverrideReview> _opened = Channel.CreateUnbounded<OverrideReview>();
    private TaskCompletionSource<OverrideAnswer>? _held;

    /// <summary>How each override review is answered; Allow once by default.</summary>
    public OverrideAnswer Answer { get; set; } = OverrideAnswer.AllowOnce;

    /// <summary>Whether write confirmations are confirmed.</summary>
    public bool ConfirmWrites { get; set; } = true;

    /// <summary>Whether reviews stay open until <see cref="Release"/>, withdrawal or expiry.</summary>
    public bool Hold { get; set; }

    /// <summary>Runs while a review is open, just before it is answered (a click that races a mode switch).</summary>
    public Action<OverrideReview>? BeforeAnswer { get; set; }

    /// <summary>Runs while a write confirmation is open, just before it is answered.</summary>
    public Action<WriteApproval>? BeforeConfirm { get; set; }

    /// <summary>The override reviews shown, in order.</summary>
    public IReadOnlyList<OverrideReview> Reviews => [.. _reviews];

    /// <summary>The write confirmations shown, in order.</summary>
    public IReadOnlyList<WriteApproval> Approvals => [.. _approvals];

    /// <summary>The cancellation of the last review, to see that the bridge withdrew it.</summary>
    public CancellationToken LastCancellation { get; private set; }

    public async Task<OverrideAnswer> ReviewAsync(OverrideReview review, CancellationToken cancellationToken)
    {
        _reviews.Enqueue(review);
        LastCancellation = cancellationToken;
        if (!Hold)
        {
            _opened.Writer.TryWrite(review);
            BeforeAnswer?.Invoke(review);
            return Answer;
        }
        var held = new TaskCompletionSource<OverrideAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _held, held);
        _opened.Writer.TryWrite(review);
        return await held.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
    {
        _approvals.Enqueue(approval);
        BeforeConfirm?.Invoke(approval);
        return Task.FromResult(ConfirmWrites);
    }

    /// <summary>Waits until the next review is shown.</summary>
    public async Task OpenedAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Xunit.TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        await _opened.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
    }

    /// <summary>Answers the held review.</summary>
    public void Release(OverrideAnswer answer) =>
        (Volatile.Read(ref _held) ?? throw new InvalidOperationException("No review is held.")).TrySetResult(answer);
}
