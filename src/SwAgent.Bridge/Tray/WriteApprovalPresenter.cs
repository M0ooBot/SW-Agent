using System.Windows.Threading;
using SwAgent.Bridge.Jobs;

namespace SwAgent.Bridge.Tray;

internal sealed class WriteApprovalPresenter(Dispatcher dispatcher) : IWriteApprovalPresenter
{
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
        window.Show();
        var approved = await closed.Task.ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        return approved;
    }
}
