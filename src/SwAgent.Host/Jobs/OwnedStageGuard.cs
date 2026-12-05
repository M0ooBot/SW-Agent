using System.Diagnostics;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Jobs;

/// <summary>Advances the bridge watchdog before an owned-document stage can run.</summary>
internal sealed class OwnedStageGuard(JobId jobId, BridgeJobClock clock, CleanupTimingJournal journal,
    Action<IpcMessage> send, CancellationToken cancel, CancellationToken release) : IDisposable
{
    private long _sequence;
    private long? _started;
    private int _allowanceMs;
    private double _leadMilliseconds;
    private FrameInputHold? _hold;
#if DEBUG
    internal Action<string, string?, long, int>? AfterStart { get; set; }
#endif

    internal void BindHold(FrameInputHold hold) => _hold = hold;

    internal void Start(string stage, string? memberRef = null, TimeSpan setupLead = default)
    {
        Finish();
        RequireAvailable();
        var started = Stopwatch.GetTimestamp();
        var sequence = ++_sequence;
        if (!journal.RecordGuardStageStart(sequence, memberRef, stage))
            throw Unavailable("The owned-document stage could not be recorded.");
        send(new StageMessage(jobId, memberRef, stage, sequence));
        Func<bool>? isHolding = _hold is null ? null : () => _hold.IsHolding;
        var current = clock.WaitForStage(sequence, isHolding, cancel, release);
        if (current.StageSeq == sequence && current.StageAllowanceMs > 0)
        {
            _started = started;
            _allowanceMs = current.StageAllowanceMs;
            _leadMilliseconds = setupLead.TotalMilliseconds;
            journal.RecordGuardStageAllowance(sequence, current.StageAllowanceMs);
        }
        RequireAvailable();
        if (current.StageSeq != sequence || current.StageAllowanceMs <= 0)
            throw Unavailable("The bridge did not acknowledge the owned-document stage.");
        // SolidWorks can return from a modal call before the next bridge sample sees the dialog close.
        current = clock.Read();
        if (current.Paused)
        {
            current = clock.WaitForStageResume(sequence, isHolding, cancel, release);
            RequireAvailable();
        }
        if (current.StageSeq != sequence)
            throw Unavailable("The bridge clock moved away from the acknowledged owned-document stage.");
        if (current.Paused)
            throw new CleanupStageInterrupted(ErrorCode.UserBusy, "SolidWorks input is blocked by a dialog.");
        if (current.Remaining <= TimeSpan.Zero)
            throw new CleanupStageInterrupted(ErrorCode.Timeout, "The owned-document stage allowance elapsed before work began.");
#if DEBUG
        AfterStart?.Invoke(stage, memberRef, sequence, current.StageAllowanceMs);
        RequireAvailable();
#endif
    }

    internal bool CanAuditFailure
    {
        get
        {
            var current = clock.Read();
            return _started.HasValue && current.StageSeq == _sequence && !cancel.IsCancellationRequested &&
                !release.IsCancellationRequested && _hold?.IsHolding != false &&
                !current.LeaseExpired && !current.Paused && current.Remaining > TimeSpan.Zero;
        }
    }

    private void RequireAvailable()
    {
        cancel.ThrowIfCancellationRequested();
        if (release.IsCancellationRequested || _hold?.Reason is "release-input" or "esc-esc")
            throw CleanupStageInterrupted.InputReleased();
        if (clock.LeaseExpired)
            throw Unavailable("The bridge job clock was lost.");
        if (_hold?.IsHolding == false)
            throw new CleanupStageInterrupted(ErrorCode.UserBusy, "SolidWorks input could no longer be verified as held.");
    }

    private void Finish()
    {
        if (_started is not { } started)
            return;
        _started = null;
        var current = clock.Read();
        var compute = current.StageSeq == _sequence && !current.LeaseExpired
            ? Math.Clamp(_allowanceMs - current.Remaining.TotalMilliseconds, 0, _allowanceMs)
            : (double?)null;
        journal.RecordGuardStageEnd(_sequence, _leadMilliseconds + Stopwatch.GetElapsedTime(started).TotalMilliseconds, compute);
    }

    public void Dispose() => Finish();

    private static CleanupStageInterrupted Unavailable(string message) => new(ErrorCode.BridgeUnavailable, message);
}
