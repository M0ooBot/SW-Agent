#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Host.Jobs;

/// <summary>A one-shot, non-COM gate for acceptance on an explicitly pinned disposable CAD generation.</summary>
internal static class OwnedStopAcceptance
{
    internal static bool IsPinned(DataRoot data, InstanceRef instance) =>
        data.Instance is { } instanceName && instanceName.StartsWith("e3ownedstop", StringComparison.Ordinal) &&
        Endpoints.TryParseInstance(Environment.GetEnvironmentVariable("SW_AGENT_TEST_OWNED_STOP") ?? "", out var pin) &&
        pin.Pid == instance.Pid && pin.Start == instance.Start;

    internal static void ReachStage(DataRoot data, InstanceRef instance, string changeId, JobId jobId,
        string stage, string? memberRef, long sequence, int allowanceMs, CancellationToken cancel)
    {
        if (IsChange(changeId))
            ReachGuard(data, instance, changeId, changeId + ".arm", jobId, stage, memberRef, sequence, allowanceMs, cancel);
    }

    internal static void ReachPreflightStage(DataRoot data, InstanceRef instance, bool cleanup, JobId jobId,
        string stage, string? memberRef, long sequence, int allowanceMs, CancellationToken cancel) =>
        ReachGuard(data, instance, jobId.Value, cleanup ? "preflight-cleanup.arm" : "preflight-save-set.arm",
            jobId, stage, memberRef, sequence, allowanceMs, cancel);

    private static void ReachGuard(DataRoot data, InstanceRef instance, string gateId, string armName, JobId jobId,
        string stage, string? memberRef, long sequence, int allowanceMs, CancellationToken cancel) =>
        ReachGate(data, instance, gateId, armName, "r3." + stage, cancel, folder =>
            File.WriteAllText(Path.Combine(folder, gateId + ".stage.json"), JsonSerializer.Serialize(new
            {
                changeId = gateId == jobId.Value ? null : gateId,
                jobId = jobId.Value,
                workerPid = Environment.ProcessId,
                instance,
                stage,
                memberRef,
                sequence,
                allowanceMs,
            }, JsonSerializerOptions.Web)));

    internal static bool Reach(DataRoot data, InstanceRef instance, string changeId, string stage, CancellationToken cancel) =>
        IsChange(changeId) &&
        ReachGate(data, instance, changeId, changeId + ".arm", stage, cancel);

    private static bool IsChange(string id) => id.Length == 28 && id.StartsWith("c_", StringComparison.Ordinal) &&
        id[2..].All(char.IsAsciiLetterOrDigit);

    private static bool ReachGate(DataRoot data, InstanceRef instance, string gateId, string armName, string stage,
        CancellationToken cancel, Action<string>? beforeEnter = null)
    {
        if (!IsPinned(data, instance))
            return false;

        var folder = Path.Combine(data.Root, "owned-stop-acceptance");
        var arm = Path.Combine(folder, armName);
        if (!File.Exists(arm))
            return false;
        var settings = File.ReadAllLines(arm);
        if (settings.Length != 2 || settings[0] != stage || settings[1] is not ("observe" or "cooperative" or "simulated-native"))
            return false;
        beforeEnter?.Invoke(folder);
        File.Move(arm, Path.Combine(folder, gateId + ".entered"));
        if (settings[1] == "observe")
            return true;

        // The simulated native stage deliberately ignores cancellation. It performs no COM calls and is bounded
        // so a disconnected acceptance driver cannot leave the worker blocked indefinitely.
        var cooperative = settings[1] == "cooperative";
        var release = Path.Combine(folder, gateId + ".continue");
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromMinutes(11) && !File.Exists(release))
        {
            if (cooperative)
            {
                if (cancel.WaitHandle.WaitOne(20))
                    return false;
            }
            else
                Thread.Sleep(20);
        }
        return false;
    }
}
#endif
