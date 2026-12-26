using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Processes;
using SwAgent.Win32.Processes;
using SwAgent.Win32.Windows;

namespace SwAgent.Bridge.Slots;

/// <summary>How long the study slot's SolidWorks is waited for.</summary>
internal sealed record StudyTimings
{
    /// <summary>How long a study request waits for the slot's SolidWorks to be ready.</summary>
    public TimeSpan Startup { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long after its launch a SolidWorks may still be loading before it is ended anyway. One was seen to take 31 minutes
    /// and then finish (SolidWorks CAM's temporary icon names used up).
    /// </summary>
    public TimeSpan Loading { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>How long a start-up question may stay open, nobody being able to answer it, before SolidWorks is ended.</summary>
    public TimeSpan Question { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long an attached SolidWorks with no question open is left alone before it may be ended.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The same for a quit, which the user waits for.</summary>
    public TimeSpan QuitQuiet { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a quit waits for a SolidWorks that is still loading.</summary>
    public TimeSpan Quit { get; init; } = TimeSpan.FromMinutes(2);
}

/// <summary>Owns the bridge's one private CAD generation and its scheduler, worker and desktop.</summary>
internal sealed class StudySlotLifecycle : IAsyncDisposable
{
    private const string InventorySession = "private-study-inventory";
    private static readonly JsonElement InventoryQuery = JsonSerializer.SerializeToElement(new { code = "OpenDocuments().Count" });
    private static readonly TimeSpan CloseDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    // SPEC/11 §14: how long a dialog may stay up while the slot's acknowledger takes it (the watchdog's next look) and
    // while it answers a known informational one and the dialog closes.
    private static readonly TimeSpan AcknowledgeTake = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AcknowledgeGrace = TimeSpan.FromSeconds(15);
    private (nint Hwnd, long Since)? _seenDialog;
    private readonly StudyTimings _timings;
    private readonly Func<string, bool> _supported;
    private readonly Func<string> _inputDesktop;
    private readonly Func<PrivateDesktop, IReadOnlyList<TopWindow>> _desktopWindows;
    private readonly string _noticePath;
    private readonly string _executable;
    private readonly string _ownershipPath;
    private readonly string _scopePath;
    private readonly BridgeSlots _slots;
    private readonly Func<InstanceRef, PrivateDesktop, IProcessJob, InstanceSlot> _createSlot;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly TimeSpan _idleClose;
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _idle;
    private Generation? _active;

    internal InstanceSlot? ActiveSlot => Volatile.Read(ref _active)?.Slot;
    internal event Action? Changed;

    /// <summary>A line for the user (the tray).</summary>
    internal event Action<string>? Notice;

    /// <summary>The slot's SolidWorks runs and may not be ended yet: it is still starting.</summary>
    internal bool Starting => Volatile.Read(ref _active) is { Launched: not null, Settled: false };

    /// <summary>The tray's line while <see cref="Starting"/>.</summary>
    internal const string StartingLine = "Hidden SolidWorks still starting; quitting SW-Agent ends it";

    private const string EndedEarly = "SW-Agent ended its hidden SolidWorks before it finished starting. If SolidWorks 2026 asks " +
        "whether to continue loading an add-in, answer Yes to keep it.";

    /// <summary>What the last quit had to tell and could not, its tray closing; null when nothing. Read once.</summary>
    internal static string? TakeNotice(string dataRoot, IBridgeLog log)
    {
        var path = Path.Combine(dataRoot, NoticeFileName);
        try
        {
            if (!File.Exists(path))
                return null;
            var notice = File.ReadAllText(path);
            File.Delete(path);
            return notice;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.Event("study.noticeUnreadable", error.Message);
            return null;
        }
    }

    private const string NoticeFileName = "study-notice.txt";

    public StudySlotLifecycle(string executable, string ownershipPath, string scopePath, BridgeSlots slots,
        Func<InstanceRef, PrivateDesktop, IProcessJob, InstanceSlot> createSlot, IBridgeLog log, TimeProvider time,
        TimeSpan? idleClose = null, StudyTimings? timings = null, Func<string, bool>? supported = null,
        Func<string>? inputDesktop = null, Func<PrivateDesktop, IReadOnlyList<TopWindow>>? desktopWindows = null)
    {
        _desktopWindows = desktopWindows ?? (static desktop => desktop.Windows());
        _inputDesktop = inputDesktop ?? PrivateDesktop.InputName;
        _timings = timings ?? new StudyTimings();
        _supported = supported ?? StudyInstall.IsSupportedExecutable;
        _executable = Path.GetFullPath(executable);
        // A test's stand-in (its own check) goes by another name, so no process but SolidWorks is ever called that.
        if (supported is null && !string.Equals(Path.GetFileName(_executable), "SLDWORKS.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The study executable must be an installed SLDWORKS.exe.", nameof(executable));
        _ownershipPath = ownershipPath;
        _noticePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ownershipPath))!, NoticeFileName);
        _scopePath = scopePath;
        _slots = slots;
        _createSlot = createSlot;
        _log = log;
        _time = time;
        _idleClose = idleClose ?? TimeSpan.FromMinutes(10);
        // Reserve a surviving generation before any user worker is started, even if its cleanup needs a retry.
        try
        {
            if (ReadOwnership() is { } previous)
                _slots.ReserveStudy(previous.Instance);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // The user slot remains usable if study ownership needs operator attention.
            _log.Event("study.ownershipUnreadable", error.Message);
        }
    }

    /// <summary>Executes one admitted study request against the exact owned instance and its dedicated queue.</summary>
    internal Task<ToolResult> RunAsync(Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch,
        TimeSpan deadline, CancellationToken cancellationToken) =>
        RunCoreAsync(null, dispatch, deadline, cancellationToken);

    /// <summary>Admits verified private capture files and publishes their exact identities for interactive write preflight.</summary>
    public Task<ToolResult> RunAsync(string captureManifest, string captureSha256,
        Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch, TimeSpan deadline,
        CancellationToken cancellationToken) =>
        RunCoreAsync(instance => StudyScopePins.Open(instance, captureManifest, captureSha256), dispatch, deadline, cancellationToken);

    private async Task<ToolResult> RunCoreAsync(Func<InstanceRef, StudyScopePins>? openScope,
        Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch, TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        try
        {
            await _admission.WaitAsync(request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        try
        {
            await CancelIdleAsync().ConfigureAwait(false);
            if (_active is { HasExited: true })
                await CloseAsync("process already exited").ConfigureAwait(false);
            // One whose study did not end well is not used again. Waiting for it to settle is not part of a new start's time.
            if (_active is { Spent: true } spent)
            {
                await AwaitSettledAsync(spent, _timings.Quiet + _timings.Startup, _timings.Quiet, request.Token).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
                if (!spent.Settled && !spent.HasExited)
                    throw new StudyFailure(ErrorCode.Timeout, "The private SolidWorks of the last study had not settled in time to be replaced.");
                await CloseAsync("its last study did not end well").ConfigureAwait(false);
            }
            if (_active is not { Ready: true })
            {
                using var startup = new CancellationTokenSource(_timings.Startup, _time);
                using var starting = CancellationTokenSource.CreateLinkedTokenSource(startup.Token, request.Token);
                try
                {
                    if (_active is null)
                        await LaunchAsync(starting.Token).ConfigureAwait(false);
                    await AwaitReadyAsync(_active!, starting.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (startup.IsCancellationRequested && !request.IsCancellationRequested)
                {
                    throw new StudyFailure(ErrorCode.Timeout, "The private SolidWorks did not attach within its startup deadline.");
                }
            }

            var current = _active!;
            Check(current);
            using var scope = openScope?.Invoke(current.Instance);
            if (scope is null)
                File.Delete(_scopePath);
            else
                scope.Scope.Publish(_scopePath);
            using var elapsed = new CancellationTokenSource(deadline, _time);
            using var working = CancellationTokenSource.CreateLinkedTokenSource(elapsed.Token, request.Token);
            current.Spent = true; // until the study has ended well
            var work = DispatchAndVerifyEmptyAsync(current, dispatch, working.Token);
            try
            {
                while (!work.IsCompleted)
                {
                    await Task.WhenAny(work, Task.Delay(PollInterval, _time, working.Token)).ConfigureAwait(false);
                    working.Token.ThrowIfCancellationRequested();
                    Check(current);
                }
                working.Token.ThrowIfCancellationRequested();
                Check(current);
                var result = await work.ConfigureAwait(false);
                if (!result.Ok)
                {
                    await ReleaseAsync("study needs isolated recovery").ConfigureAwait(false);
                }
                else
                {
                    current.Spent = false;
                    ScheduleEnd(current);
                }
                return result;
            }
            finally
            {
                if (!work.IsCompleted)
                {
                    await working.CancelAsync().ConfigureAwait(false);
                    _ = work.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (StudyFailure failure)
        {
            // One shown on the user's own desktop is ended at once, loading or not.
            var left = false;
            if (failure.Exposed)
                await CloseAsync(failure.Message).ConfigureAwait(false);
            else
                left = await ReleaseAsync(failure.Message).ConfigureAwait(false);
            // A question while it loads stays unanswered here, and SolidWorks may well ask the user the same.
            var message = failure.Message + (left ? StillLoading +
                (failure.Title is null ? "" : " If it is a question, SolidWorks 2026 may ask you the same at your next start of it: answer it there.") : "");
            return failure.Title is null ? ToolResult.Failure(failure.Code, message) :
                ToolResult.Failure(failure.Code, message, [("title", JsonValue.Create(failure.Title)), ("windowClass", JsonValue.Create(failure.ClassName))]);
        }
        catch (OperationCanceledException)
        {
            var left = await ReleaseAsync("study cancelled or hit its deadline").ConfigureAwait(false);
            return request.IsCancellationRequested ? Cancelled() :
                ToolResult.Failure(ErrorCode.Timeout, "The study exceeded its CAD deadline." + (left ? StillLoading : " The owned process was released."));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or JsonException)
        {
            var left = await ReleaseAsync("study failed").ConfigureAwait(false);
            _log.Event("study.failed", error.Message);
            return ToolResult.Failure(ErrorCode.SwNotRunning, $"The private SolidWorks could not be used. {error.Message}{(left ? StillLoading : "")}");
        }
        finally
        {
            _admission.Release();
        }
    }

    private async Task LaunchAsync(CancellationToken cancellationToken)
    {
        await ReconcileAsync(cancellationToken).ConfigureAwait(false);
        var fileVersion = StudyInstall.FileVersion(_executable);
        if (!_supported(_executable))
            throw new StudyFailure(ErrorCode.SwNotRunning,
                $"The installed SolidWorks executable (file version {fileVersion ?? "unreadable"}) is not a released SolidWorks 2026 build.");
        _log.Event("study.executable", $"{_executable} file version {fileVersion}");
        var desktop = PrivateDesktop.Create();
        var job = new WorkerJob();
        try
        {
            var command = BridgeOptions.RestartCommandLine([_executable, "/b"]);
            using var launch = job.UseLaunchHandle(handle => SuspendedDesktopProcess.Create(
                _executable, command, Path.GetDirectoryName(_executable)!, desktop.StartupName, handle));
            var process = launch.Process;
            var instance = new InstanceRef(process.Id, process.StartTime.ToUniversalTime());
            AtomicFile.Write(_ownershipPath, JsonSerializer.SerializeToUtf8Bytes(new Ownership(instance, _executable)));
            _slots.ReserveStudy(instance);
            if (!await _slots.ConfirmStudyExclusionAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
                throw new StudyFailure(ErrorCode.SwBusy, "The user worker did not acknowledge the study process exclusion.");
            if (string.Equals(_inputDesktop(), desktop.Name, StringComparison.OrdinalIgnoreCase))
                throw new StudyFailure(ErrorCode.SwNotRunning, "The study desktop was the current Windows input desktop.");
            var slot = _createSlot(instance, desktop, job);
            var generation = new Generation(instance, desktop, job, process, slot);
            Volatile.Write(ref _active, generation);
            Changed?.Invoke();
            launch.Resume();
            generation.Launched = _time.GetTimestamp();
            slot.Start();
        }
        catch
        {
            if (_active is null)
            {
                job.Dispose();
                desktop.Dispose();
            }
            throw;
        }
    }

    private async Task AwaitReadyAsync(Generation generation, CancellationToken cancellationToken)
    {
        var (instance, slot) = (generation.Instance, generation.Slot);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Check(generation);
            var state = slot.Supervisor.Snapshot();
            if (Loaded(generation) && state.State == BridgeState.Ready && state.Connection is { State: ConnectionState.Attached } connection)
            {
                if (StepRevisionQualification.Refusal(connection.Revision, StudyVariantRequest.Capability) is { } refusal)
                    throw new StudyFailure(ErrorCode.PreflightFailed, refusal);
                break;
            }
            if (state.State is BridgeState.StartFailed or BridgeState.LeftOpen)
                throw new StudyFailure(ErrorCode.SwNotRunning, state.Problem ?? "The private study worker failed to start.");
            await Task.Delay(PollInterval, _time, cancellationToken).ConfigureAwait(false);
        }
        await RequireEmptyAsync(slot, cancellationToken).ConfigureAwait(false);
        Check(generation);
        new StudyPeerScope(instance, []).Publish(_scopePath);
        generation.Ready = true;
        _log.Event("study.attached", FormattableString.Invariant(
            $"{Endpoints.FormatInstance(instance.Pid, instance.Start)} startupMs={_time.GetElapsedTime(generation.Launched!.Value).TotalMilliseconds:N0}"));
    }

    // The worker has attached: it never attaches to a SolidWorks whose StartupProcessCompleted is still false.
    private bool Loaded(Generation generation)
    {
        if (generation.LoadedAt is null && generation.Slot.Supervisor.Snapshot().Connection is
                { State: ConnectionState.Attached, SwPid: { } pid, SwStart: { } start } &&
            generation.Instance == new InstanceRef(pid, start))
            generation.LoadedAt = _time.GetTimestamp();
        return generation.LoadedAt is not null;
    }

    // Whether a question is open: a start-up one, or a box holding a shown frame. Null when the desktop cannot be read.
    private bool? Asking(Generation generation)
    {
        try
        {
            var windows = _desktopWindows(generation.Desktop);
            if (generation.Unreadable)
            {
                generation.Unreadable = false;
                _log.Event("study.desktopReadable", Endpoints.FormatInstance(generation.Instance.Pid, generation.Instance.Start));
            }
            return DialogRule.FindStartupDialog(windows, generation.Instance.Pid, WindowSnapshot.Caption) is not null ||
                DialogRule.FindHold(windows, generation.Instance.Pid) is not null;
        }
        catch (Win32Exception error)
        {
            // Asked several times a second: the log says when this starts and ends.
            if (!generation.Unreadable)
                _log.Event("study.desktopUnreadable", error.Message);
            generation.Unreadable = true;
            return null;
        }
    }

    // Loaded, and quiet for a moment with no question open: only then may it be ended. Once so, it stays so. A shorter
    // quiet time (quit's) answers true without that.
    private bool Settled(Generation generation, TimeSpan? quiet = null)
    {
        if (generation.Settled)
            return true;
        var asking = Asking(generation);
        if (asking != false)
        {
            if (asking == true)
                generation.AskingSince ??= _time.GetTimestamp();
            generation.QuietSince = null;
            return false;
        }
        generation.AskingSince = null;
        if (!Loaded(generation))
            return false;
        generation.QuietSince ??= _time.GetTimestamp();
        var still = _time.GetElapsedTime(generation.QuietSince.Value);
        if (still < _timings.Quiet)
            return still >= quiet;
        generation.Settled = true;
        Changed?.Invoke();
        return true;
    }

    // Ends the generation, unless SolidWorks is still starting: one ended then asks about its add-ins at the next start of
    // that year, the user's own too (DESIGN, "Ending a disposable SolidWorks"). True when it was left to finish.
    private async Task<bool> ReleaseAsync(string reason)
    {
        if (_active is not { Launched: not null } active || active.HasExited || Settled(active))
        {
            await CloseAsync(reason).ConfigureAwait(false);
            return false;
        }
        ScheduleEnd(active); // first: whatever fails after this, something ends it
        _log.Event("study.stillLoading", $"{Endpoints.FormatInstance(active.Instance.Pid, active.Instance.Start)} left to finish loading: {reason}");
        Notice?.Invoke("SW-Agent's hidden SolidWorks is still starting. It is left to finish and is then ended; quitting SW-Agent ends it.");
        return true;
    }

    // Until SolidWorks may be ended: settled or exited, its time to load or to have a question open over, shown to the user,
    // or (quitting) the wait given over.
    private async Task AwaitSettledAsync(Generation generation, TimeSpan? atMost, TimeSpan quiet, CancellationToken cancellationToken)
    {
        var began = _time.GetTimestamp();
        while (!generation.HasExited && !Settled(generation, quiet) && !Shown(generation) &&
            _time.GetElapsedTime(generation.Launched!.Value) < _timings.Loading &&
            (generation.AskingSince is not { } asked || _time.GetElapsedTime(asked) < _timings.Question) &&
            (atMost is null || _time.GetElapsedTime(began) < atMost))
        {
            // The worker's attach is the only sign of the end of loading: a worker that gave up is asked again.
            if (generation.Slot.Supervisor.Snapshot().State == BridgeState.StartFailed)
                generation.Slot.Supervisor.Retry();
            await Task.Delay(PollInterval, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    // Ends the generation once it may be and has then idled. A later request takes it back by cancelling this.
    private void ScheduleEnd(Generation generation)
    {
        _idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _ = EndAsync(generation, _idle.Token);
    }

    private async Task EndAsync(Generation generation, CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await AwaitSettledAsync(generation, null, _timings.Quiet, cancellationToken).ConfigureAwait(false);
                if (generation is { Settled: true, Spent: false }) // one no study will take again has nothing to idle for
                    await Task.Delay(_idleClose, _time, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Whatever goes wrong while waiting, the hidden SolidWorks must still be ended.
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                _log.Event("study.waitFailed", error.ToString());
            }
            await _admission.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (cancellationToken.IsCancellationRequested || _active != generation)
                    return;
                var early = !generation.Settled && !generation.HasExited;
                if (early)
                    Notice?.Invoke(EndedEarly);
                await CloseAsync(early ? "ended while still loading" : "idle timeout").ConfigureAwait(false);
            }
            finally
            {
                _admission.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Whether SolidWorks shows on the user's desktop. At the lock screen or a UAC prompt the input desktop cannot be read:
    // the private one is not it then.
    private bool Shown(Generation generation)
    {
        try
        {
            if (string.Equals(_inputDesktop(), generation.Desktop.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch (Win32Exception)
        {
        }
        return WindowSnapshot.TopLevel().Any(window => window.Pid == generation.Instance.Pid && window.Visible);
    }

    private bool Exposed(Generation generation) =>
        string.Equals(_inputDesktop(), generation.Desktop.Name, StringComparison.OrdinalIgnoreCase) ||
        WindowSnapshot.TopLevel().Any(window => window.Pid == generation.Instance.Pid && window.Visible);

    private async Task<ToolResult> DispatchAndVerifyEmptyAsync(Generation current,
        Func<InstanceSlot, InstanceRef, CancellationToken, Task<ToolResult>> dispatch, CancellationToken cancellationToken)
    {
        var result = await dispatch(current.Slot, current.Instance, cancellationToken).ConfigureAwait(false);
        if (result.Ok)
        {
            await RequireEmptyAsync(current.Slot, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Check(current);
            // Keep the exact empty proof visible to other slots before the capture file pins are released.
            new StudyPeerScope(current.Instance, []).Publish(_scopePath);
        }
        return result;
    }

    private static async Task RequireEmptyAsync(InstanceSlot slot, CancellationToken cancellationToken)
    {
        var job = slot.Scheduler.Submit(new JobRequest(InventorySession, "sw_query", JobKind.Query, InventoryQuery,
            CallerInfo.Windows, new JobDeadlines(10_000, 10_000), JobResultReader.Bridge));
        while (!job.IsDone)
        {
            var changed = job.ChangedAsync();
            if (!job.IsDone)
                await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (slot.Scheduler.TakeResult(job) is not { Ok: true } result ||
            result.ToJson()["value"] is not JsonValue value || !value.TryGetValue<int>(out var count) || count != 0)
            throw new StudyFailure(ErrorCode.VerifyIncomplete, "The study worker could not prove its exact native document inventory was empty.");
    }

    private void Check(Generation generation)
    {
        if (generation.HasExited)
            throw new StudyFailure(ErrorCode.SwLost, "The owned SolidWorks study process exited.");
        if (Exposed(generation))
            throw new StudyFailure(ErrorCode.SwNotRunning, "The owned SolidWorks appeared on the Windows input desktop.") { Exposed = true };
        _ = Settled(generation); // noted while a study waits or runs, so one that fails late can be ended at once
        var windows = _desktopWindows(generation.Desktop);
        // Startup can briefly show an untitled #32770 shell: a standalone dialog needs its own caption unless the standard
        // ownership rule already identified a disabled frame (DialogRule.FindStartupDialog).
        var dialog = DialogRule.FindStartupDialog(windows, generation.Instance.Pid, WindowSnapshot.Caption);
        if (dialog is null)
        {
            _seenDialog = null;
            return;
        }
        // SPEC/11 §14: a known informational dialog (the toolbar message) is answered by the slot's acknowledger; it is
        // given the time to take it and to close it. Any other dialog ends the study, as nobody can answer it.
        var hwnd = dialog.Value.Hwnd;
        if (_seenDialog?.Hwnd != hwnd)
            _seenDialog = (hwnd, _time.GetTimestamp());
        var up = _time.GetElapsedTime(_seenDialog!.Value.Since);
        if (up < AcknowledgeTake || (up < AcknowledgeGrace && generation.Slot.AcknowledgingDialog(hwnd)))
            return;
        var title = WindowSnapshot.Caption(dialog.Value.Hwnd);
        if (title.Length == 0)
            title = dialog.Value.ClassName;
        throw new StudyFailure(ErrorCode.SwModalDialog, $"The private SolidWorks displayed “{title}”.", title, dialog.Value.ClassName);
    }

    private Ownership? ReadOwnership()
    {
        if (!File.Exists(_ownershipPath))
            return null;
        var prior = JsonSerializer.Deserialize<Ownership>(File.ReadAllBytes(_ownershipPath));
        if (prior is null || prior.Instance.Pid <= 0 || prior.Instance.Start == default ||
            !string.Equals(prior.Executable, _executable, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The private study ownership record is invalid.");
        return prior;
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (ReadOwnership() is not { } prior)
            return;
        var instance = prior.Instance;
        if (ProcessIdentity.IsRunning(instance.Pid, instance.Start) != false)
        {
            using var process = Process.GetProcessById(instance.Pid);
            _ = process.Handle;
            if (!process.HasExited && process.StartTime.ToUniversalTime() == instance.Start &&
                string.Equals(process.MainModule?.FileName, prior.Executable, StringComparison.OrdinalIgnoreCase))
            {
                // The prior bridge's job normally removes this process at bridge exit. Its record still proves
                // ownership if the OS has not completed that cleanup by the time this bridge starts.
                process.Kill();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (!process.HasExited && process.StartTime.ToUniversalTime() == instance.Start)
                throw new IOException("The study ownership record no longer matches its process image.");
        }
        File.Delete(_scopePath);
        File.Delete(_ownershipPath);
        _slots.ReleaseStudy(instance);
        _log.Event("study.reconciled", Endpoints.FormatInstance(instance.Pid, instance.Start));
    }

    private async Task CloseAsync(string reason)
    {
        if (_active is not { } active)
            return;
        Volatile.Write(ref _active, null);
        try
        {
            // Close this study's whole process group first. A modal can hold its COM call and worker shutdown.
            active.Job.Dispose();
            Changed?.Invoke();
            await active.Slot.DisposeAsync().ConfigureAwait(false);
            await active.Process.WaitForExitAsync().WaitAsync(CloseDeadline, _time).ConfigureAwait(false);
            File.Delete(_scopePath);
            File.Delete(_ownershipPath);
            _slots.ReleaseStudy(active.Instance);
            _log.Event("study.closed", $"{Endpoints.FormatInstance(active.Instance.Pid, active.Instance.Start)} {reason}");
        }
#pragma warning disable CA1031 // Ending the slot never cuts short what its caller does next: a timer, the quit.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Event("study.closeIncomplete", error.Message);
        }
        finally
        {
            active.Process.Dispose();
            active.Desktop.Dispose();
        }
    }

    private async Task CancelIdleAsync()
    {
        if (_idle is not { } idle)
            return;
        _idle = null;
        await idle.CancelAsync().ConfigureAwait(false);
        idle.Dispose();
    }

    private const string StillLoading = " The private SolidWorks had not finished starting; it is left to finish and is then ended.";

    private static ToolResult Cancelled() => ToolResult.Failure(ErrorCode.Cancelled, "The study was cancelled.");

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _admission.WaitAsync().ConfigureAwait(false);
        try
        {
            await CancelIdleAsync().ConfigureAwait(false);
            if (_active is { Launched: not null } loading)
                await AwaitQuitAsync(loading).ConfigureAwait(false);
            await CloseAsync("bridge stopped").ConfigureAwait(false);
        }
        finally
        {
            _admission.Release();
        }
    }

    // The job would end a SolidWorks still starting with the bridge all the same, so the quit waits for it, within a limit.
    private async Task AwaitQuitAsync(Generation loading)
    {
        var settled = false;
        try
        {
            if (loading.HasExited || Settled(loading, _timings.QuitQuiet))
                return;
            _log.Event("study.quitWaitsForLoading", Endpoints.FormatInstance(loading.Instance.Pid, loading.Instance.Start));
            Notice?.Invoke("SW-Agent is waiting for its hidden SolidWorks to finish starting before it quits.");
            await AwaitSettledAsync(loading, _timings.Quit, _timings.QuitQuiet, CancellationToken.None).ConfigureAwait(false);
            settled = loading.HasExited || Settled(loading, _timings.QuitQuiet);
        }
#pragma warning disable CA1031 // The quit goes on, and the slot is closed, whatever goes wrong here.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Event("study.waitFailed", error.ToString());
        }
        if (!settled)
            SayAtNextStart();
    }

    // The tray is closing: said at the next start.
    private void SayAtNextStart()
    {
        try
        {
            File.WriteAllText(_noticePath, EndedEarly);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Event("study.noticeNotWritten", error.Message);
        }
    }

    private sealed record Ownership(InstanceRef Instance, string Executable);

    private sealed record Generation(InstanceRef Instance, PrivateDesktop Desktop, WorkerJob Job, Process Process, InstanceSlot Slot)
    {
        public bool HasExited => Process.HasExited;

        /// <summary>When the process began to run; null while it is held suspended.</summary>
        public long? Launched { get; set; }

        public long? LoadedAt { get; set; }

        public long? AskingSince { get; set; }

        public long? QuietSince { get; set; }

        public bool Settled { get; set; }

        /// <summary>Its desktop's windows could not be read at the last look.</summary>
        public bool Unreadable { get; set; }

        /// <summary>A study was dispatched to it and has not ended well.</summary>
        public bool Spent { get; set; }

        /// <summary>A study may use it: attached, qualified and proved empty.</summary>
        public bool Ready { get; set; }
    }

    private sealed class StudyFailure(ErrorCode code, string message, string? title = null, string? className = null) : Exception(message)
    {
        public bool Exposed { get; init; }
        public ErrorCode Code { get; } = code;
        public string? Title { get; } = title;
        public string? ClassName { get; } = className;
    }
}
