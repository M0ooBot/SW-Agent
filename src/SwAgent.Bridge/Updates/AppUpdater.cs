using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwAgent.Core;

namespace SwAgent.Bridge.Updates;

internal enum AppUpdatePhase { Idle, Checking, Downloading, Waiting, Applying }

internal sealed record AppUpdateStatus(AppRelease? Offer, AppUpdatePhase Phase, string? Detail = null);

internal delegate void StartAppActivation(AppRelease release, string packagePath);

/// <summary>Owns the in-memory consent for one exact release in this running bridge.</summary>
internal sealed class AppUpdater(IAppReleaseFeed feed, string directory, IBridgeLog log, TimeProvider time,
    Func<(IDisposable? Admission, string? Reason)> reserve, StartAppActivation activate, Action quit) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _attempt;
    private AppUpdateStatus _status = new(null, AppUpdatePhase.Idle);

    public event Action? Changed;
    public event Action<AppRelease>? Offered;

    public string? ReadActivationResult()
    {
        try
        {
            var path = Path.Combine(directory, "activation-result");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("appUpdate.resultUnreadable", ex.Message);
            return null;
        }
    }

    public AppUpdateStatus Status
    {
        get { lock (_gate) return _status; }
    }

    public void Start() => _ = Task.Run(() => ScheduleAsync(_stop.Token));

    public async Task CheckAsync()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _attempt is not null || _status.Phase != AppUpdatePhase.Idle)
                return;
            _status = _status with { Phase = AppUpdatePhase.Checking, Detail = null };
        }
        Changed?.Invoke();
        try
        {
            var release = await CheckFeedAsync(_stop.Token).ConfigureAwait(false);
            Set(new(release, AppUpdatePhase.Idle));
            Announce(release);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            Failure("Could not check for SW-Agent updates.", ex);
        }
    }

    public async Task<bool> ApproveAsync(AppRelease offered)
    {
        CancellationTokenSource attempt;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || _attempt is not null ||
                _status is not { Phase: AppUpdatePhase.Idle, Offer: { } active } || active != offered)
                return false;
            _attempt = attempt = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            _status = new(offered, AppUpdatePhase.Downloading, "Checking that the offered release is still available…");
        }
        Changed?.Invoke();
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".nupkg");
        var handedOff = false;
        IDisposable? held = null;
        try
        {
            if (!await StillOfferedAsync(offered, attempt.Token).ConfigureAwait(false))
                return false;
            Set(new(offered, AppUpdatePhase.Downloading, $"Downloading SW-Agent {offered.Version}…"));
            Directory.CreateDirectory(directory);
            using (var download = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token))
            {
                download.CancelAfter(TimeSpan.FromMinutes(15));
                await feed.DownloadAsync(offered, path, download.Token).ConfigureAwait(false);
            }

            while (true)
            {
                attempt.Token.ThrowIfCancellationRequested();
                var (admission, reason) = reserve();
                if (admission is not null)
                {
                    // Reopen CAD work during the network request. A second reservation closes the race at handoff.
                    admission.Dispose();
                    if (!await StillOfferedAsync(offered, attempt.Token).ConfigureAwait(false))
                        return false;
                    (admission, reason) = reserve();
                }
                if (admission is not null)
                {
                    held = admission;
                    lock (_gate)
                    {
                        attempt.Token.ThrowIfCancellationRequested();
                        _status = new(offered, AppUpdatePhase.Applying, $"Installing SW-Agent {offered.Version}…");
                    }
                    Changed?.Invoke();
                    activate(offered, path);
                    handedOff = true;
                    quit();
                    return true;
                }
                Set(new(offered, AppUpdatePhase.Waiting, reason));
                await Task.Delay(TimeSpan.FromSeconds(1), time, attempt.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            Set(new(offered, AppUpdatePhase.Idle, $"Update to {offered.Version} cancelled."));
            return false;
        }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            Failure($"Could not prepare SW-Agent {offered.Version}.", ex);
            return false;
        }
        finally
        {
            lock (_gate)
            {
                if (_attempt == attempt)
                    _attempt = null;
                attempt.Dispose();
            }
            if (!handedOff)
            {
                held?.Dispose();
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.Event("appUpdate.cleanupFailed", ex.Message);
                }
            }
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_status.Phase is AppUpdatePhase.Downloading or AppUpdatePhase.Waiting)
                _attempt?.Cancel();
        }
    }

    public void Dispose() => _stop.Cancel();

    private async Task ScheduleAsync(CancellationToken cancel)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
            do { await CheckAsync().ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(cancel).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    private async Task<AppRelease?> CheckFeedAsync(CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        return await feed.CheckAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<bool> StillOfferedAsync(AppRelease offered, CancellationToken cancel)
    {
        var fresh = await CheckFeedAsync(cancel).ConfigureAwait(false);
        if (fresh == offered)
            return true;
        Set(new(fresh, AppUpdatePhase.Idle, $"Update {offered.Version} changed or was withdrawn. Review the current offer."));
        Announce(fresh);
        return false;
    }

    private void Set(AppUpdateStatus status)
    {
        lock (_gate)
        {
            if (_status == status)
                return;
            _status = status;
        }
        Changed?.Invoke();
    }

    private void Announce(AppRelease? release)
    {
        if (release is null)
            return;
        try
        {
            var version = Encoding.UTF8.GetBytes(release.Version);
            var path = Path.Combine(directory, "announced", Convert.ToHexString(SHA256.HashData(version)));
            if (File.Exists(path))
                return;
            AtomicFile.Write(path, version);
            Offered?.Invoke(release);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("appUpdate.noticeFailed", ex.Message);
        }
    }

    private void Failure(string message, Exception ex)
    {
        log.Event("appUpdate.failed", ex.ToString());
        Set(new(Status.Offer, AppUpdatePhase.Idle, message));
    }

    private static bool IsUpdateFailure(Exception ex) => ex is
        IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or
        HttpRequestException or JsonException or FormatException or OperationCanceledException or Win32Exception;
}
