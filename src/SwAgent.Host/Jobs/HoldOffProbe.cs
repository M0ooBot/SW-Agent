#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>The manual E2 experiment against the Host-attested dimension fixture.</summary>
internal static class HoldOffProbe
{
    internal static JsonObject Run(ISldWorks app, string path, Func<JsonObject> sample, string action, RunMessage run,
        Action<IpcMessage> send, CancellationToken releaseInput, CancellationToken cancel)
    {
        if (app.GetDocumentCount() != 1)
            throw new InvalidOperationException("The prepared dimension fixture must be the only open document.");
        var before = sample();
        if (before["depthMetres"] is null || before["saveFlag"]?.GetValue<bool>() != false)
            throw new InvalidOperationException("The dimension fixture must have a clean depth baseline.");

        var pid = app.GetProcessID();
        int seconds = action switch
        {
            "holdOffExpiry" => 8,
            "holdOffStall" => 25,
            _ => 45,
        };
        using var holdOff = LiveStepInputHold.Create(app, pid, run, TimeSpan.FromSeconds(seconds), send);
        holdOff.TestStall = action == "holdOffStall";
        using var registration = cancel.Register(() => holdOff.Release("cancelled"));
        using var release = releaseInput.Register(() => holdOff.Release("release-input"));

        cancel.ThrowIfCancellationRequested();
        holdOff.Start();
        if (!holdOff.WaitForProbeEnd(TimeSpan.FromSeconds(seconds + 3)))
            throw new InvalidOperationException("The input hold did not report completion.");
        if (holdOff.RemovalError is not null || holdOff.Failure is not null)
            throw new InvalidOperationException($"The input hold probe failed. {holdOff.Failure} {holdOff.ProbeEvidence()}");
        cancel.ThrowIfCancellationRequested();

        // Observe edits made after the tray restores input while this test job is still active.
        if (holdOff.Reason == "release-input" && cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(8)))
            cancel.ThrowIfCancellationRequested();
        return new JsonObject
        {
            ["path"] = path,
            ["pid"] = pid,
            ["holdSeconds"] = seconds,
            ["before"] = before,
            ["after"] = sample(),
            ["holdOff"] = holdOff.ProbeEvidence(),
        };
    }
}
#endif
