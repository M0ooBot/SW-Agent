#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Internal;
using SwAgent.Spikes;
using SwAgent.Spikes.Spike06.Worker;
using static SwAgent.Spikes.Spike06.Worker.NativeMethods;

namespace SwAgent.Host.Jobs;

/// <summary>The manual E2 experiment against the Host-attested dimension fixture.</summary>
internal static class HoldOffProbe
{
    // Set the process default before the worker STA creates its message-only heartbeat window.
    internal static void ConfigureDpi() => _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    internal static JsonObject Run(ISldWorks app, string path, Func<JsonObject> sample, string action, RunMessage run,
        Action<IpcMessage> send, CancellationToken releaseInput, CancellationToken cancel)
    {
        if (app.GetDocumentCount() != 1)
            throw new InvalidOperationException("The prepared dimension fixture must be the only open document.");
        var before = sample(); // Rechecks the recorded model, file and process identities.
        if (before["depthMetres"] is null || before["saveFlag"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("The dimension fixture must have a clean depth baseline.");

        var pid = app.GetProcessID();
        var frame = ReadFrame(app);
        _ = GetWindowThreadProcessId(frame, out var framePid);
        if (frame == 0 || !IsWindow(frame) || framePid != (uint)pid)
            throw new InvalidOperationException("The SolidWorks frame does not belong to the attached fixture process.");

        // The hook and its overlay are created on a new thread which inherits this process default.
        if (GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()) != DPI_AWARENESS_PER_MONITOR_AWARE)
            throw new InvalidOperationException("The hold-off probe requires per-monitor DPI awareness.");

        int seconds = action switch
        {
            "holdOffExpiry" => 8,
            "holdOffStall" => 25,
            _ => 45,
        };
        bool stallTrial = action == "holdOffStall";
        using var log = new JsonLog("host-hold-off-probe");
        using var holdOff = new ProductHoldOff(log, pid, frame, seconds, stallOnce: stallTrial);
        cancel.ThrowIfCancellationRequested();
        HoldOffEnd? ended = null;
        try
        {
            holdOff.Start();
            using var registration = cancel.Register(() => holdOff.Release("cancelled"));
            using var release = releaseInput.Register(() => holdOff.Release("release-input"));
            var timeLeft = (int)Math.Ceiling(holdOff.Remaining.TotalSeconds);
            if (timeLeft > 0 && !holdOff.Ended.IsCompleted)
                send(new HoldOffStateMessage(run.JobId, "on", timeLeft));
            // Wait for teardown even when the job's token is cancelled.
            ended = holdOff.Ended.WaitAsync(TimeSpan.FromSeconds(seconds + 3), CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            holdOff.Release("probe-exit");
            // Windows frees windows and hooks when their owner thread terminates. If the thread
            // cannot exit in time, terminate this disposable worker to release its controls.
            if (!holdOff.WaitForThreadExit(TimeSpan.FromSeconds(2)))
                System.Environment.FailFast($"The hold-off owner thread did not exit for {run.JobId}. Teardown: {JsonLog.ToNode(ended)?.ToJsonString() ?? "not reported"}");
        }
        if (!ended.Removed)
            throw new InvalidOperationException($"The hold-off probe could not confirm removal of its input controls. {JsonLog.Serialize(ended)}");
        send(new HoldOffStateMessage(run.JobId, "off", 0, ended.Reason));
        cancel.ThrowIfCancellationRequested();
        // Keep the probe active after a tray release so an edit with input restored can be observed.
        if (ended.Reason == "release-input" && cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(8)))
            cancel.ThrowIfCancellationRequested();
        var after = sample();
        return new JsonObject
        {
            ["path"] = path,
            ["pid"] = pid,
            ["holdSeconds"] = seconds,
            ["before"] = before,
            ["after"] = after,
            ["holdOff"] = JsonLog.ToNode(ended),
        };
    }

    private static nint ReadFrame(ISldWorks app)
    {
        var frame = app.Frame();
        try { return frame is IFrame nativeFrame ? (nint)nativeFrame.GetHWndx64() : 0; }
        finally { ComObjects.Release(frame); }
    }
}
#endif
