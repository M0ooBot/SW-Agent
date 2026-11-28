using System.Diagnostics;
using System.IO;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Updates;

internal static class UpdateWorkerHealth
{
    public static async Task CheckAsync(InstanceSlot slot, CancellationToken cancel)
    {
        if (slot.Config.Supervisor.PrerequisiteProblem?.Invoke() is not null)
        {
            await VerifyRuntimeAsync(slot.Config.Supervisor.Launch.ExePath, cancel).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var status = slot.Supervisor.Snapshot();
            if (status is { State: BridgeState.Ready, ReadyAt: not null, WorkerPid: not null })
                return;
            if (status.State is BridgeState.StartFailed or BridgeState.LeftOpen or BridgeState.Stopping)
                throw new IOException(status.Problem ?? $"The replacement worker reached {status.State} before sending ready.");
            await Task.Delay(150, cancel).ConfigureAwait(false);
        }
    }

    internal static async Task VerifyRuntimeAsync(string workerPath, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!File.Exists(workerPath))
            throw new FileNotFoundException("The release is missing its packaged SolidWorks worker.", workerPath);
        var start = new ProcessStartInfo(workerPath) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(WorkerSwitches.RuntimeProbe);
        using var probe = Process.Start(start) ?? throw new IOException("The packaged worker runtime probe did not start.");
        try
        {
            await probe.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!probe.HasExited)
                probe.Kill(entireProcessTree: true);
            throw;
        }
        if (probe.ExitCode != WorkerSwitches.RuntimeProbePassed)
            throw new IOException($"The packaged worker runtime probe failed (exit {probe.ExitCode}).");
    }
}
