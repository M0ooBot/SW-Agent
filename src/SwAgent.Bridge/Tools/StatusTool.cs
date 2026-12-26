using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Processes;

namespace SwAgent.Bridge.Tools;

/// <summary>The versions <c>sw_status</c> reports beside the Kit's (the worker's) and the package's (read live, SPEC/03 §17).</summary>
/// <param name="Bridge">The bridge's version.</param>
/// <param name="Protocol">The agent-pipe protocol version.</param>
internal sealed record BridgeVersions(string Bridge, int Protocol)
{
    /// <summary>This bridge's versions.</summary>
    /// <returns>The versions.</returns>
    public static BridgeVersions Current() => new(
        typeof(BridgeVersions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(BridgeVersions).Assembly.GetName().Version?.ToString(3) ?? "unknown",
        HelloLine.ProtocolVersion);
}

/// <summary>What <c>sw_status</c> takes from the bridge beside the slot (SPEC/02 §12.1).</summary>
/// <param name="Sessions">How many agent sessions are connected.</param>
/// <param name="BridgeElevated">Whether the bridge runs elevated (SPEC/02 §9.3).</param>
/// <param name="Full">Whether <c>detail: "full"</c> was asked: the instances report is added.</param>
internal sealed record StatusExtras(int Sessions, bool BridgeElevated, bool Full)
{
    /// <summary>The user's safety mode as the bridge holds it (SPEC/11 §5.1); Guarded, never set, when not given.</summary>
    public StoredSafetyMode SafetyMode { get; init; } = StoredSafetyMode.Default;

    /// <summary>The calling session's allowances (SPEC/11 §8.3), as <c>safetyMode.allowances</c> lists them; none when not given.</summary>
    public JsonArray? Allowances { get; init; }

    /// <summary>The SolidWorks options SW-Agent changed and has not set back (<see cref="Worker.OptionNotices"/>).</summary>
    public IReadOnlyList<string> UnrestoredOptions { get; init; } = [];
}

/// <summary>
/// <c>sw_status()</c> (SPEC/01 §7.2): from the bridge's cache only, never queued: the connection or
/// recovery state, the SolidWorks revision and PID, the active document, the open-document count,
/// <c>asOf</c> (the worker's last <c>status</c>), the caller, and the bridge, protocol, Kit and package
/// versions; a knowledge update waiting for review is said in the summary, and <c>detail: "full"</c> adds the knowledge
/// state (SPEC/03 §17).
/// </summary>
internal static class StatusTool
{
    /// <summary>Answers <c>sw_status</c> for the <c>user</c> slot (SPEC/02 §3.2, §12.1).</summary>
    /// <param name="snapshot">What the slot's supervisor knows.</param>
    /// <param name="running">The job the slot's worker is running, if any.</param>
    /// <param name="caller">The calling session's caller.</param>
    /// <param name="versions">The versions.</param>
    /// <param name="knowledge">The knowledge state, its <c>Current</c> the package lookups answer from now.</param>
    /// <param name="drives">Mapped-drive answers for rendering paths for WSL callers.</param>
    /// <param name="bridge">What the bridge adds: its sessions and elevation, and how much detail was asked for.</param>
    /// <returns>The result.</returns>
    public static ToolResult Answer(SupervisorSnapshot snapshot, Job? running, CallerInfo caller, BridgeVersions versions, KnowledgeStatus knowledge, IPathSystem? drives, StatusExtras? bridge = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(knowledge);
        bridge ??= new StatusExtras(0, false, false);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(versions);
        var status = snapshot.Status;
        var attached = snapshot.Connection is { State: ConnectionState.Attached } ? snapshot.Connection : null;
        var active = status?.ActiveDocument;
        var activePath = active is { Path.Length: > 0 } ? PathTranslator.ToCaller(active.Path, caller, drives) : null;

        List<(string, JsonNode?)> fields =
        [
            ("state", snapshot.State.ToWire()),
            ("since", Time(snapshot.Since)),
            ("connection", snapshot.Answer.Connection is { } connection ? SlotAnswer.ToWire(connection) : null),
            ("pinned", snapshot.Pinned is not null),
            ("notResponding", snapshot.NotResponding),
            ("safetyMode", SafetyModePolicy.Status(bridge.SafetyMode, bridge.Allowances)),
            ("writeCapabilities", WriteCapabilityStatus.Answer(snapshot, bridge.SafetyMode.Mode)),
        ];
        // SPEC/02 §12.1: the dialog while ModalDialog (holding the running call or recovery) or, SPEC/11 §14, while it holds a
        // starting SolidWorks (waiting_on_dialog); a dialog the user opened otherwise.
        if (snapshot.ModalDialog is { } dialog)
            fields.Add(("dialog", new JsonObject { ["title"] = dialog.Title, ["text"] = dialog.Text, ["since"] = Time(dialog.Since) }));
        if (snapshot.UserDialog is { } userDialog)
            fields.Add(("userDialog", new JsonObject { ["title"] = userDialog.Title, ["text"] = userDialog.Text, ["since"] = Time(userDialog.Since) }));
        fields.Add(("health", HealthStatus.Answer(snapshot))); // issue #12
        if (snapshot.PinWaitingFor is { } waiting)
        {
            var seen = snapshot.Instances?.List.FirstOrDefault(i => i.Pid == waiting.Pid);
            fields.Add(("waitingFor", new JsonObject
            {
                ["pid"] = waiting.Pid,
                ["started"] = Time(waiting.Start),
                ["reason"] = seen?.Reason ?? (seen is null ? "not seen yet" : null),
            }));
        }
        var unreachable = UnreachableOf(snapshot);
        fields.Add(("elevation", new JsonObject
        {
            ["bridge"] = bridge.BridgeElevated,
            ["unreachable"] = new JsonArray([.. unreachable.Select(i => (JsonNode)new JsonObject { ["pid"] = i.Pid, ["reason"] = i.Reason, ["certain"] = i.Certain })]),
        }));
        fields.Add(("sessions", bridge.Sessions));
        if (attached is not null)
        {
            fields.Add(("solidWorks", new JsonObject
            {
                ["pid"] = attached.SwPid,
                ["revision"] = attached.Revision,
                ["started"] = attached.SwStart is { } start ? Time(start) : null,
            }));
        }
        if (status is not null)
        {
            fields.Add(("activeDocument", active is null ? null : new JsonObject
            {
                ["path"] = activePath,
                ["type"] = active.Type.ToString().ToLowerInvariant(),
                ["configuration"] = active.Configuration,
            }));
            fields.Add(("openDocuments", status.OpenDocuments));
            fields.Add(("asOf", Time(status.AsOf)));
        }
        if (running is not null)
        {
            var runningFields = new JsonObject
            {
                ["id"] = running.Id.Value,
                ["tool"] = running.Request.Tool,
                ["stage"] = running.Stage.ToWire(),
                ["since"] = Time(running.DispatchedAt ?? running.CreatedAt),
            };
            if (running.OwnedStage is { } stage)
                runningFields["hangGuard"] = stage.ToJson();
            if (running.Request.Service is { } service)
                runningFields["service"] = service.ToJson();
            fields.Add(("running", runningFields));
        }
        if (snapshot.Problem is not null && snapshot.State != BridgeState.Ready)
            fields.Add(("problem", snapshot.Problem));
        if (snapshot.Notice is not null)
            fields.Add(("notice", snapshot.Notice));
        if (snapshot.RecoveryReport is not null)
            fields.Add(("recoveryReport", snapshot.RecoveryReport));
        if (bridge.UnrestoredOptions.Count > 0)
            fields.Add(("unrestoredOptions", new JsonArray([.. bridge.UnrestoredOptions.Select(option => (JsonNode?)JsonValue.Create(option))])));
        if (bridge.Full)
        {
            fields.Add(("instances", snapshot.Instances is not { } report ? null : new JsonArray([.. report.List.Select(i => (JsonNode)new JsonObject
            {
                ["pid"] = i.Pid,
                ["started"] = i.Start is { } at ? Time(at) : null,
                ["exeVersion"] = i.ExeVersion,
                ["revision"] = i.Revision,
                ["inRot"] = i.InRot,
                ["startupDone"] = i.StartupDone,
                ["usable"] = i.Usable,
                ["reason"] = i.Reason,
                ["certain"] = i.Certain,
                ["title"] = i.Title,
                ["pinned"] = snapshot.Pinned is { } pin && pin.Pid == i.Pid,
            })])));
            if (snapshot.Instances is { } seenAt)
                fields.Add(("instancesAsOf", Time(seenAt.AsOf)));
            fields.Add(("knowledge", new JsonObject
            {
                ["current"] = knowledge.Current,
                ["previous"] = knowledge.Previous,
                ["pending"] = knowledge.Pending,
                ["lastCheck"] = knowledge.LastCheck is { } check ? Time(check) : null,
                ["lastOutcome"] = knowledge.LastOutcome,
            }));
        }
        fields.Add(("caller", new JsonObject { ["kind"] = caller.Kind == CallerPlatform.Wsl ? "wsl" : "windows", ["distro"] = caller.Distro }));
        fields.Add(("versions", new JsonObject
        {
            ["bridge"] = versions.Bridge,
            ["protocol"] = versions.Protocol,
            ["kit"] = snapshot.KitVersion,
            ["package"] = knowledge.Current,
            ["packageInstalled"] = knowledge.Current is not null,
        }));
        var update = knowledge.Pending is { } pending ? $" Knowledge update {pending} waiting for review (the user reviews it from the SW-Agent tray)." : "";
        var mode = bridge.SafetyMode.Mode == Core.Safety.SafetyMode.Guarded ? ""
            : $" The user set SW-Agent's safety mode to {SafetyModeText.Name(bridge.SafetyMode.Mode)} (safetyMode).";
        var options = bridge.UnrestoredOptions.Count == 0 ? "" : " Tell the user: " + string.Join(" ", bridge.UnrestoredOptions);
        return ToolResult.Success(Summary(snapshot, attached, status, activePath) + Watched(snapshot) + HealthStatus.Summary(snapshot) + Elevation(bridge, unreachable) + mode + update + options, fields);
    }

    // The SolidWorks processes SW-Agent sees but cannot reach (SPEC/02 §9.3), from the instances report.
    private static List<InstanceInfo> UnreachableOf(SupervisorSnapshot snapshot) =>
        [.. (snapshot.Instances?.List ?? []).Where(i => i.Reason is ElevationClassifier.ElevationMismatch or ElevationClassifier.NotRegistered)];

    // In the summary only when there is something to say (SPEC/02 §9.3).
    private static string Elevation(StatusExtras bridge, List<InstanceInfo> unreachable)
    {
        var text = "";
        if (bridge.BridgeElevated)
            text += " SW-Agent is running as administrator; it cannot see a SolidWorks started normally.";
        var mismatched = unreachable.Where(i => i.Reason == ElevationClassifier.ElevationMismatch).ToList();
        if (mismatched.Count > 0)
            text += " " + ElevationNotes.Mismatched(mismatched.Select(i => i.Pid)) + ".";
        var unregistered = unreachable.Where(i => i.Reason == ElevationClassifier.NotRegistered).ToLookup(i => i.WasRegistered == true);
        if (unregistered[false].Any())
            text += string.Create(CultureInfo.InvariantCulture, $" SolidWorks PID {string.Join(", ", unregistered[false].Select(i => i.Pid))} runs but never registered for automation (still starting, or broken).");
        if (unregistered[true].Any())
            text += string.Create(CultureInfo.InvariantCulture, $" SolidWorks PID {string.Join(", ", unregistered[true].Select(i => i.Pid))} runs but is no longer registered for automation (it was; it withdrew while still running, as when it hangs closing).");
        return text;
    }

    // What the watchdog adds to the summary (SPEC/02 §5.1): a dialog the user opened, a hung main window; neither changes what calls get.
    // A dialog that says SolidWorks is unusable (issue #12) is said as such: reads may still be answered, but nothing should go on.
    private static string Watched(SupervisorSnapshot snapshot) =>
        (snapshot.UserDialog is not { } dialog ? ""
            : Watchdog.UnusableDialogs.Match(dialog.Title, dialog.Text) is { } unusable
                ? $" SolidWorks shows “{dialog.Title}”{(dialog.Text is { } text ? $" (“{text}”)" : "")}: {unusable.Meaning}. Do not make further changes; tell the user."
                : $" The user has a SolidWorks dialog open (“{dialog.Title}”); reads of open documents go on.")
        + (snapshot.NotResponding ? " SolidWorks' main window is not responding (a long rebuild can do this)." : "");

    private static string Summary(SupervisorSnapshot snapshot, StateMessage? attached, StatusMessage? status, string? activePath)
    {
        if (snapshot.State == BridgeState.Ready && snapshot.ModalDialog is { } dialog)
        {
            var waits = snapshot.Answer.Connection == SlotConnection.WaitingOnDialog
                ? "SolidWorks cannot finish starting, and SW-Agent cannot attach to it, until it is answered"
                : "SW-Agent's running call waits for the user's answer";
            return $"SolidWorks dialog waiting: “{dialog.Title}”{(dialog.Text is { } text ? $" (“{text}”)" : "")}; {waits}: tell the user.";
        }
        if (snapshot.State != BridgeState.Ready)
            return $"{snapshot.State.ToWire()}: {snapshot.What} (since {Time(snapshot.Since)}).";
        if (snapshot.PinWaitingFor is not null)
            return $"Pinned: {snapshot.What}.";
        return snapshot.ConnectionState switch
        {
            ConnectionState.Attached when attached is not null =>
                string.Create(CultureInfo.InvariantCulture, $"SolidWorks {attached.Revision ?? "?"} (PID {attached.SwPid}) attached")
                + (status is null ? "." : string.Create(CultureInfo.InvariantCulture, $"; {status.OpenDocuments} document{(status.OpenDocuments == 1 ? "" : "s")} open")
                    + (activePath is not null ? $", active: {activePath}." : status.ActiveDocument is not null ? ", active: an unsaved document." : "."))
                ,
            ConnectionState.Attached => "SolidWorks is attached.",
            ConnectionState.Lost => "The attached SolidWorks went away; SW-Agent attaches again when one is running.",
            _ => "No SolidWorks (2024 or newer) is running; ask the user to start it.",
        };
    }

    private static string Time(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
}
