using System.Globalization;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Processes;

namespace SwAgent.Bridge.Worker;

/// <summary>
/// What SW-Agent says about a SolidWorks it cannot reach for elevation (SPEC/02 §9.3), one text for every place that
/// says it: `sw_status`, `sw_not_running` and the tray (its status line and balloon).
/// </summary>
internal static class ElevationNotes
{
    /// <summary>The message of a `sw_not_running` when every running SolidWorks is unreachable for elevation.</summary>
    public const string NotRunning = "SolidWorks and SW-Agent run at different elevation (one as administrator); restart SolidWorks normally.";

    /// <summary>Whether the instances report lists SolidWorks and every one is unreachable for elevation.</summary>
    /// <param name="instances">The worker's last instances report, or null.</param>
    /// <returns>True when there is at least one SolidWorks and none other.</returns>
    public static bool EveryoneMismatched(InstancesMessage? instances) =>
        instances is { List.Count: > 0 } seen && seen.List.All(i => i.Reason == ElevationClassifier.ElevationMismatch);

    /// <summary>The SolidWorks of the report that are unreachable for elevation.</summary>
    /// <param name="instances">The worker's last instances report, or null.</param>
    /// <returns>Their process ids, in the report's order.</returns>
    public static List<int> MismatchedPids(InstancesMessage? instances) =>
        [.. (instances?.List ?? []).Where(i => i.Reason == ElevationClassifier.ElevationMismatch).Select(i => i.Pid)];

    /// <summary>"SolidWorks PID 6161 runs at a different elevation than SW-Agent (one as administrator): restart SolidWorks normally" (no final stop).</summary>
    /// <param name="pids">The SolidWorks unreachable for elevation; at least one.</param>
    /// <returns>The text.</returns>
    public static string Mismatched(IEnumerable<int> pids)
    {
        ArgumentNullException.ThrowIfNull(pids);
        return string.Create(CultureInfo.InvariantCulture,
            $"SolidWorks PID {string.Join(", ", pids)} runs at a different elevation than SW-Agent (one as administrator): restart SolidWorks normally");
    }
}
