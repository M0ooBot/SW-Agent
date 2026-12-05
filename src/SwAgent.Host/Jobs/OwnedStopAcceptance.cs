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
        string stage, string? memberRef, long sequence, int allowanceMs, CancellationToken cancel) =>
        Reach(data, instance, changeId, "r3." + stage, cancel, folder =>
            File.WriteAllText(Path.Combine(folder, changeId + ".stage.json"), JsonSerializer.Serialize(new
            {
                changeId,
                jobId = jobId.ToString(),
                workerPid = Environment.ProcessId,
                instance,
                stage,
                memberRef,
                sequence,
                allowanceMs,
            }, JsonSerializerOptions.Web)));

    internal static bool Reach(DataRoot data, InstanceRef instance, string changeId, string stage, CancellationToken cancel,
        Action<string>? beforeEnter = null)
    {
        if (!IsPinned(data, instance))
            return false;

        if (changeId.Length != 28 || !changeId.StartsWith("c_", StringComparison.Ordinal) ||
            !changeId[2..].All(char.IsAsciiLetterOrDigit))
            return false;

        var folder = Path.Combine(data.Root, "owned-stop-acceptance");
        var arm = Path.Combine(folder, changeId + ".arm");
        if (!File.Exists(arm))
            return false;
        var settings = File.ReadAllLines(arm);
        if (settings.Length != 2 || settings[0] != stage || settings[1] is not ("observe" or "cooperative" or "simulated-native"))
            return false;
        beforeEnter?.Invoke(folder);
        File.Move(arm, Path.Combine(folder, changeId + ".entered"));
        if (settings[1] == "observe")
            return true;

        // The simulated native stage deliberately ignores cancellation. It performs no COM calls and is bounded
        // so a disconnected acceptance driver cannot leave the worker blocked indefinitely.
        var cooperative = settings[1] == "cooperative";
        var release = Path.Combine(folder, changeId + ".continue");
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
