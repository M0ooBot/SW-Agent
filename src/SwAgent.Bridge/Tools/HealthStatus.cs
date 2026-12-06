using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Watchdog;
using SwAgent.Bridge.Worker;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// <c>sw_status.health</c> and its sentence in the summary (issue #12): the slot's health history
/// (<see cref="HealthHistory"/>) as <c>{state, pid, started, warnings: [...]}</c>, so the next agent call learns what
/// the watchdog and earlier job results saw although it is gone from the screen.
/// </summary>
internal static class HealthStatus
{
    /// <summary>The <c>health</c> field.</summary>
    /// <param name="snapshot">What the slot's supervisor knows.</param>
    /// <returns>The field.</returns>
    public static JsonObject Answer(SupervisorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var health = snapshot.Health;
        return new JsonObject
        {
            ["state"] = ToWire(health?.State ?? HealthState.Ok),
            ["attached"] = health?.Instance is { } shown && shown == snapshot.Attached, // false: it describes a SolidWorks that has exited (or no SolidWorks)
            ["pid"] = health?.Instance?.Pid,
            ["started"] = health?.Instance is { } instance ? Time(instance.Start) : null,
            ["warnings"] = new JsonArray([.. (health?.Warnings ?? []).Select(w => (JsonNode)Warning(w, health!.AsOf))]),
        };
    }

    /// <summary>
    /// The summary's health sentence, while the history is about the attached SolidWorks: a restart recommended and why
    /// (unless the dialog that says why is the user dialog the summary already names), or how often it stopped responding lately.
    /// </summary>
    /// <param name="snapshot">What the slot's supervisor knows.</param>
    /// <returns>The sentence with a leading space, or empty.</returns>
    public static string Summary(SupervisorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Health is not { } health || health.Instance is null || health.Instance != snapshot.Attached)
            return "";
        if (health.RestartReason is { } reason)
        {
            if (reason.Kind == HealthKind.Dialog && snapshot.UserDialog?.Hwnd == reason.Hwnd)
                return "";
            return $" Health: restart recommended: {reason.Message} (at {Time(reason.At)}). Do not make further changes in this SolidWorks; tell the user to save their work and restart it.";
        }
        var caught = health.Warnings.Where(w => w.Kind == HealthKind.IgnoredFault && HealthHistory.IsRecent(w, health.AsOf)).ToList();
        var faults = caught.Count == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
            $" Health: SolidWorks failed inside {caught.Count} call{(caught.Count == 1 ? "" : "s")} a job caught and carried on past (last at {Time(caught[^1].At)}); watch for odd behaviour.");
        var hangs = health.Warnings.Where(w => w.Kind is HealthKind.Hang or HealthKind.HangReport && HealthHistory.IsRecent(w, health.AsOf)).ToList();
        if (hangs.Count == 0)
            return faults;
        var last = hangs[^1];
        var detail = last.Kind == HealthKind.HangReport ? "Windows logged it as hung"
            : last.Ongoing ? string.Create(CultureInfo.InvariantCulture, $"still, for {HealthHistory.Seconds(health.AsOf - last.At)} s so far")
            : string.Create(CultureInfo.InvariantCulture, $"for {HealthHistory.Seconds(last.Until!.Value - last.At)} s");
        return string.Create(CultureInfo.InvariantCulture,
            $" Health: SolidWorks stopped responding {hangs.Count} time{(hangs.Count == 1 ? "" : "s")} lately (last at {Time(last.At)}, {detail}).") + faults;
    }

    /// <summary>The wire name of a state.</summary>
    /// <param name="state">The state.</param>
    /// <returns><c>ok</c>, <c>warning</c> or <c>restart_recommended</c>.</returns>
    public static string ToWire(HealthState state) => state switch
    {
        HealthState.Ok => "ok",
        HealthState.Warning => "warning",
        HealthState.RestartRecommended => "restart_recommended",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown health state."),
    };

    /// <summary>The wire name of a kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns><c>dialog</c>, <c>hang</c>, <c>fault</c>, <c>crash</c>, <c>hang_report</c>, <c>caught_fault</c> or <c>acknowledged</c>.</returns>
    public static string ToWire(HealthKind kind) => kind switch
    {
        HealthKind.Dialog => "dialog",
        HealthKind.Hang => "hang",
        HealthKind.Fault => "fault",
        HealthKind.Crash => "crash",
        HealthKind.HangReport => "hang_report",
        HealthKind.IgnoredFault => "caught_fault",
        HealthKind.Acknowledged => "acknowledged",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown health warning kind."),
    };

    private static JsonObject Warning(HealthWarning warning, DateTimeOffset asOf)
    {
        var json = new JsonObject
        {
            ["kind"] = ToWire(warning.Kind),
            ["at"] = Time(warning.At),
            ["pid"] = warning.Pid,
        };
        if (warning.Kind == HealthKind.Hang)
        {
            json["until"] = warning.Until is { } until ? Time(until) : null;
            json["seconds"] = HealthHistory.Seconds((warning.Until ?? asOf) - warning.At);
            json["ongoing"] = warning.Ongoing;
        }
        if (warning.Kind is HealthKind.Dialog or HealthKind.Acknowledged)
        {
            json["title"] = warning.Title;
            json["text"] = warning.Text;
            json["pattern"] = warning.Pattern;
        }
        json["restart"] = warning.CallsForRestart;
        json["message"] = warning.Message;
        return json;
    }

    private static string Time(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
}
