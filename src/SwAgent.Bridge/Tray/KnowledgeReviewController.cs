using System.Windows.Threading;
using SwAgent.Bridge.Knowledge;

namespace SwAgent.Bridge.Tray;

/// <summary>Owns the one review window for the bridge, including a headless Debug instance.</summary>
internal sealed class KnowledgeReviewController : IDisposable
{
    private readonly KnowledgeUpdater _updater;
    private readonly Dispatcher _dispatcher;
    private readonly bool _activate;
    private readonly IBridgeLog _log;
    private KnowledgeReviewWindow? _window;
    private bool _disposed;
    private readonly NewestLoad _loads = new();

    public KnowledgeReviewController(KnowledgeUpdater updater, Dispatcher dispatcher, bool activate, IBridgeLog log)
    {
        _updater = updater;
        _dispatcher = dispatcher;
        _activate = activate;
        _log = log;
        updater.ReviewRequested += RequestAsync;
        updater.Changed += OnKnowledgeChanged;
    }

    public void Dispose()
    {
        _disposed = true;
        _updater.ReviewRequested -= RequestAsync;
        _updater.Changed -= OnKnowledgeChanged;
        _window?.Close();
    }

    private Task<bool> RequestAsync(KnowledgeReviewTarget? expected) =>
        _dispatcher.InvokeAsync(() => OpenAsync(expected)).Task.Unwrap();

    private async Task<bool> OpenAsync(KnowledgeReviewTarget? expected)
    {
        if (_disposed)
            return false;
        KnowledgeReview? prepared = null;
        if (expected is not null)
        {
            (prepared, _) = await _updater.ReadReviewAsync(expected).ConfigureAwait(true);
            if (_disposed || prepared is null || _updater.Status.ReviewTarget != expected)
                return false;
        }

        if (_window is { } existing)
        {
            if (existing.WindowState == System.Windows.WindowState.Minimized)
                existing.WindowState = System.Windows.WindowState.Normal;
            if (_activate)
                existing.Activate();
            if (prepared is not null)
            {
                _loads.Replace();
                existing.Render(prepared, null, prepared.Version);
            }
            else
                await RefreshAsync(existing, first: false).ConfigureAwait(true);
            return true;
        }
        var window = new KnowledgeReviewWindow(_updater, _activate);
        _window = window;
        window.Closed += (_, _) => _window = null;
        if (prepared is not null)
        {
            _loads.Replace();
            window.Render(prepared, null, prepared.Version);
        }
        else
            await RefreshAsync(window, first: true).ConfigureAwait(true);
        if (_disposed || !ReferenceEquals(_window, window))
            return false;
        window.Show();
        RefreshIfChanged(window);
        return true;
    }

    private void OnKnowledgeChanged() => _dispatcher.BeginInvoke(() =>
    {
        if (_window is not { IsVisible: true } window)
            return;
        RefreshIfChanged(window);
    });

    private void RefreshIfChanged(KnowledgeReviewWindow window)
    {
        var status = _updater.Status;
        if (window.Review?.Version != status.Pending || (window.Review is { } review &&
            (review.InstalledVersion != status.Current || review.PackageHash != status.ReviewTarget?.PackageSha256)))
            _ = RefreshAsync(window, first: false);
    }

    // A change of the status while a load reads starts another; the first then waits for it, so a request is answered only
    // once the window shows what was read last.
    private Task RefreshAsync(KnowledgeReviewWindow window, bool first) => _loads.Start(newest => LoadAsync(window, first, newest));

    private async Task LoadAsync(KnowledgeReviewWindow window, bool first, Func<bool> newest)
    {
        try
        {
            var (review, error) = await _updater.ReadReviewAsync().ConfigureAwait(true);
            if (_disposed || !ReferenceEquals(_window, window) || !newest())
                return;
            var previous = window.Review;
            var message = error;
            if (error is null && !first && previous is not null && previous.Version != review?.Version)
                message = review is null ? $"Update {previous.Version} is no longer pending." : $"A newer update replaced {previous.Version}.";
            window.Render(review, message, _updater.Status.Pending);
        }
#pragma warning disable CA1031 // An unavailable package should leave the dialog open with a reason.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("knowledge.reviewFailed", ex.ToString());
            if (!_disposed && ReferenceEquals(_window, window) && newest())
                window.Render(null, $"The review could not be opened: {ex.Message}", _updater.Status.Pending);
        }
    }
}
