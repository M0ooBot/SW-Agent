#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
using System.Collections.Concurrent;
#endif
#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
#endif
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>Reports the input hold and binds its release to the live STEP job's lifetime.</summary>
internal static class LiveStepInputHold
{
    internal static T Run<T>(ISldWorks app, int pid, string source, RunMessage run, TimeSpan remaining,
        Action<IpcMessage> send, Action<JobFinding> report, Func<T> execute, CancellationToken releaseInput,
        CancellationToken cancel) =>
        Run(app, pid, source, run, remaining, send, report, _ => execute(), releaseInput, cancel);

    internal static T Run<T>(ISldWorks app, int pid, string source, RunMessage run, TimeSpan remaining,
        Action<IpcMessage> send, Action<JobFinding> report, Func<FrameInputHold, T> execute,
        CancellationToken releaseInput, CancellationToken cancel, BridgeJobClock? bridgeClock = null)
    {
        cancel.ThrowIfCancellationRequested();
        FrameInputHold hold;
        using (JobMeasurements.Phase("inputHold"))
            hold = Create(app, pid, run, remaining, send, bridgeClock);
        using var cancelled = cancel.Register(() => hold.Release("cancelled"));
        using var released = releaseInput.Register(() => hold.Release("release-input"));
        try
        {
            using (JobMeasurements.Phase("inputHold"))
            {
                cancel.ThrowIfCancellationRequested();
                hold.Start();
                cancel.ThrowIfCancellationRequested();
                if (Documents.InteractivePrecheck.FindBusy(app, pid) is { } busy)
                {
                    hold.Release("user-busy");
                    throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
                }
            }
            return execute(hold);
        }
        finally
        {
            using var phase = JobMeasurements.Phase("inputHold");
            hold.Dispose();
            report(new JobFinding("inputHoldOff", source, Describe(hold)));
        }
    }

    private static string Describe(FrameInputHold hold)
    {
        var status = hold.Reason switch
        {
            "act-ended" => "The input hold ended with the operation.",
            "esc-esc" => "The user released input with Escape twice.",
            "release-input" => "The user released input from the tray.",
            "cancelled" => "The input hold was released on cancellation.",
            "user-busy" => "The input hold was released because SolidWorks was busy.",
            "maxDuration" => "The input hold reached the job deadline.",
            "bridgeClockLost" => "The input hold lost contact with the bridge.",
            "frameGone" => "The input hold ended because the SolidWorks frame disappeared.",
            _ => "The input hold was unavailable.",
        };
        if (hold.Failure is { } failure)
            status += " " + failure;
        if (hold.RemovalError is { } removal)
            status += " " + removal;
        return status;
    }

    internal static FrameInputHold Create(ISldWorks app, int pid, RunMessage run, TimeSpan duration, Action<IpcMessage> send,
        BridgeJobClock? bridgeClock = null)
    {
        void Report(int secondsLeft, string? reason) =>
            send(new HoldOffStateMessage(run.JobId, reason is null ? "on" : "off", secondsLeft, reason)
            {
                ObservedAt = DateTimeOffset.UtcNow,
            });

        return new FrameInputHold(pid, ReadFrame(app), duration, Report, bridgeClock,
            run.CaptureOwnershipInventory ? secondsLeft => Report(secondsLeft, null) : null);
    }

    internal static nint ReadFrame(ISldWorks app)
    {
        var frame = app.Frame();
        try { return frame is IFrame nativeFrame ? (nint)nativeFrame.GetHWndx64() : 0; }
        finally { ComObjects.Release(frame); }
    }
}

#if HOLD_OFF_PROBE
internal sealed partial class FrameInputHold
{
    internal nint ProbeShield => _shield;
    private int _clicks, _wheel, _keysBlocked, _callbacksAfterStall, _keysBlockedAfterStall;
    private double _stallStarted, _stallEnded;

    internal bool TestStall { get; set; }
#if LIVE_PART_WRITE_CANDIDATE
    internal ConcurrentQueue<ProbeKey>? ProbeKeys { get; set; }

    internal sealed record ProbeKey(int Key, long Foreground, bool Blocked, DateTimeOffset At);

    partial void ObserveProbeKey(int key, bool down, bool exempt, uint flags, nint foreground)
    {
        const int Left = 0x25;
        const int Escape = 0x1b;
        const uint Injected = 0x10;
        if (!exempt && down && key is Left or Escape && (flags & Injected) == 0 && ProbeKeys is { Count: < 32 } keys)
            keys.Enqueue(new(key, foreground.ToInt64(), true, DateTimeOffset.UtcNow));
    }
#endif

    private double Seconds => Math.Round(_clock.Elapsed.TotalSeconds, 2);

    internal bool WaitForProbeEnd(TimeSpan timeout) => _thread?.Join(timeout) ?? true;

    partial void ObserveClick() => _clicks++;
    partial void ObserveWheel() => _wheel++;

    partial void ObserveKeyboardCallback()
    {
        if (_stallEnded > 0)
            _callbacksAfterStall++;
    }

    partial void ObserveBlockedKey()
    {
        _keysBlocked++;
        if (_stallEnded > 0)
            _keysBlockedAfterStall++;
    }

    partial void ProbeStall()
    {
        if (!TestStall || _stallStarted > 0 || _clock.Elapsed.TotalSeconds < 8)
            return;
        _stallStarted = Seconds;
        Thread.Sleep(TimeSpan.FromSeconds(5));
        _stallEnded = Seconds;
    }

    internal JsonNode? ProbeEvidence() => JsonSerializer.SerializeToNode(new
    {
        mechanism = "product",
        reason = Reason,
        seconds = Seconds,
        removed = RemovalError is null,
        removeError = RemovalError,
        stats = new
        {
            window = new { clicksSwallowed = _clicks, wheelSwallowed = _wheel },
            keysBlocked = _keysBlocked,
            stall = TestStall ? new { startedSeconds = _stallStarted, endedSeconds = _stallEnded,
                keyboardCallbacksAfterStall = _callbacksAfterStall, frameKeysBlockedAfterStall = _keysBlockedAfterStall } : null,
        },
    });
}
#endif
