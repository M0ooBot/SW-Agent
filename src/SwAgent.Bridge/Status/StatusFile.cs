using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Status;

/// <summary>What <c>status.json</c> is built from at one moment.</summary>
/// <param name="Version">The bridge's version.</param>
/// <param name="BridgePid">The bridge's process id.</param>
/// <param name="BridgeStart">The bridge's process start time (readers check that process is alive).</param>
/// <param name="Slot">The <c>user</c> slot's state.</param>
/// <param name="Running">The job its worker runs, if any.</param>
/// <param name="AgentSessions">How many agent sessions are connected.</param>
/// <param name="LastCallAt">When the last tool call came, if any.</param>
/// <param name="Stopped">The bridge has quit: <c>solidWorks.state</c> is <c>stopped</c>.</param>
internal sealed record StatusView(
    string Version,
    int BridgePid,
    DateTimeOffset BridgeStart,
    SupervisorSnapshot Slot,
    Job? Running,
    int AgentSessions,
    DateTimeOffset? LastCallAt,
    bool Stopped = false)
{
    /// <summary>The knowledge package lookups answer from, or null (SPEC/03 §17).</summary>
    public string? KnowledgeVersion { get; init; }

    /// <summary>The knowledge update waiting for review, or null.</summary>
    public string? KnowledgePending { get; init; }

    public HeldWrite? WriteChange { get; init; }

    public HeldWrite? StudyWriteChange { get; init; }

    public MonitorState? Observation { get; init; }

    /// <summary>The user's safety mode (SPEC/11 §5.1 item 7), for status bars and the monitor.</summary>
    public StoredSafetyMode SafetyMode { get; init; } = StoredSafetyMode.Default;
}

/// <summary>
/// <c>&lt;data root&gt;\status.json</c> (SPEC/02 §12.2, DESIGN.md §13.2): rewritten on every change of what it holds, at most
/// every <see cref="MinInterval"/> (the last change of a burst is always written), by temp file and move. When a reader
/// holds the file and the move fails, it is tried again every <see cref="RetryInterval"/> with the newest state until it
/// succeeds, so it is never left stale. At Quit a last state says <c>stopped</c>. A write that fails is logged, never
/// fatal. Windows paths, UTF-8, <c>schema: 1</c>; SPEC/03 §17 adds <c>knowledge: {version, pending}</c>, SPEC/11 §5.1
/// <c>safetyMode: {mode, since}</c>.
/// </summary>
internal sealed class StatusFile : IDisposable
{
    /// <summary>The shortest time between two writes.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How soon a write a reader blocked is tried again.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(100);

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Func<StatusView> _view;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly ITimer _heartbeat;
    private bool _dirty;
    private bool _scheduled;
    private bool _writing;
    private bool _stopped;
    private bool _failing;
    private long _lastWrite;

    /// <summary>A status file; nothing is written until <see cref="Changed"/>.</summary>
    /// <param name="path">The file (<see cref="DataRoot.StatusJsonPath"/>).</param>
    /// <param name="view">Reads what the bridge holds now.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    public StatusFile(string path, Func<StatusView> view, IBridgeLog log, TimeProvider time)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _timer = time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var heartbeatInterval = TimeSpan.FromSeconds(9);
        _heartbeat = time.CreateTimer(_ => Changed(), null, heartbeatInterval, heartbeatInterval);
        _lastWrite = time.GetTimestamp() - (long)(MinInterval.TotalSeconds * time.TimestampFrequency);
    }

    /// <summary>Something it holds changed: a write is due within <see cref="MinInterval"/>.</summary>
    public void Changed()
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            _dirty = true;
            ScheduleLocked(Remaining());
        }
    }

    /// <summary>At Quit: the last state, <c>stopped</c>, written now (tried for a moment while a reader holds the file); no write follows.</summary>
    public void WriteStopped()
    {
        lock (_gate)
        {
            _stopped = true;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        while (true)
        {
            // A write under way finishes first, so the last state on disk is this one.
            lock (_gate)
            {
                if (!_writing)
                    break;
            }
            Thread.Sleep(10);
        }
        StatusView view;
        try
        {
            view = _view() with { Stopped = true };
        }
#pragma warning disable CA1031 // Quit goes on: the readers' pid check still says the bridge is gone.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("status.writeFailed", $"{_path}: the last state could not be read: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        for (var attempt = 1; ; attempt++)
        {
            if (TryWrite(view))
                return;
            if (attempt >= 20)
                return; // logged; the readers' pid check still says the bridge is gone
            Thread.Sleep(RetryInterval);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
            _stopped = true;
        _timer.Dispose();
        _heartbeat.Dispose();
    }

    /// <summary>The file's contents for a view.</summary>
    /// <param name="view">The state.</param>
    /// <param name="now">When.</param>
    /// <returns>The JSON object.</returns>
    public static JsonObject Build(StatusView view, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(view);
        var slot = view.Slot;
        var attached = slot.Connection is { State: ConnectionState.Attached } connection ? connection : null;
        var status = slot.Status;
        var active = status?.ActiveDocument;
        var running = view.Running;
        var runningFields = view.Stopped || running is null ? null : new JsonObject
        {
            ["id"] = running.Id.Value,
            ["tool"] = running.Request.Tool,
            ["stage"] = running.Stage.ToWire(),
            ["since"] = Time(running.DispatchedAt ?? running.CreatedAt),
            ["session"] = running.Request.Service is null ? AgentSession.SessionRef(running.Request.SessionId) : null,
        };
        if (runningFields is not null && running?.Request.Service is { } service)
            runningFields["service"] = service.ToJson();
        if (runningFields is not null && running is not null && JobResults.Extension(running) is { } extension)
            runningFields["extension"] = JobResults.DescribeExtension(extension);
        return new JsonObject
        {
            ["schema"] = 1,
            ["asOf"] = Time(now),
            ["bridge"] = new JsonObject { ["version"] = view.Version, ["pid"] = view.BridgePid, ["start"] = Time(view.BridgeStart) },
            ["solidWorks"] = new JsonObject
            {
                ["state"] = view.Stopped ? "stopped" : slot.State.ToWire(),
                ["connection"] = view.Stopped || slot.Answer.Connection is not { } wire ? null : SlotAnswer.ToWire(wire),
                ["pid"] = attached?.SwPid,
                ["revision"] = attached?.Revision,
                ["pinned"] = slot.Pinned is not null,
                ["notResponding"] = !view.Stopped && slot.NotResponding,
                ["dialog"] = view.Stopped || slot.ModalDialog is not { } dialog ? null : new JsonObject
                {
                    ["title"] = dialog.Title,
                    ["text"] = dialog.Text,
                    ["since"] = Time(dialog.Since),
                },
                ["userDialog"] = view.Stopped || slot.UserDialog is not { } userDialog ? null : new JsonObject { ["title"] = userDialog.Title },
                ["health"] = view.Stopped ? null : Tools.HealthStatus.ToWire(slot.Health?.State ?? Watchdog.HealthState.Ok), // issue #12
            },
            ["activeDocument"] = view.Stopped || active is null ? null : new JsonObject
            {
                ["path"] = active.Path.Length > 0 ? active.Path : null,
                ["type"] = active.Type.ToString().ToLowerInvariant(),
                ["configuration"] = active.Configuration,
            },
            ["openDocuments"] = view.Stopped ? null : status?.OpenDocuments,
            ["writeChange"] = view.WriteChange?.ToJson(),
            ["studyWriteChange"] = view.StudyWriteChange?.ToJson(),
            ["running"] = runningFields,
            ["extensionCalls"] = new JsonArray([.. (view.Stopped ? [] : view.Observation?.ExtensionCalls ?? [])
                .Select(call => new JsonObject
                {
                    ["id"] = call.Id, ["extension"] = call.ExtensionId, ["tool"] = call.Tool, ["stage"] = call.Stage,
                    ["session"] = call.SessionLabel, ["client"] = call.Client, ["changeId"] = call.ChangeId,
                })]),
            ["pendingConfirmation"] = !view.Stopped && view.Observation?.PendingConfirmations is { Count: > 0 } pending ? WriteJson(pending[0]) : null,
            ["currentWrite"] = view.Stopped ? null : WriteJson(view.Observation?.Slots.Select(s => s.CurrentWrite).OfType<MonitorWrite>().FirstOrDefault()),
            ["lastCallAt"] = view.LastCallAt is { } last ? Time(last) : null,
            ["flags"] = view.Observation?.FlagCount ?? 0,
            ["sessions"] = new JsonObject { ["agent"] = view.Stopped ? 0 : view.AgentSessions },
            ["knowledge"] = new JsonObject { ["version"] = view.KnowledgeVersion, ["pending"] = view.KnowledgePending },
            ["safetyMode"] = SafetyModePolicy.StatusFile(view.SafetyMode),
        };
    }

    // Holds _gate. Arms the timer unless a write is armed or under way (that one picks the change up).
    private void ScheduleLocked(TimeSpan due)
    {
        if (_scheduled || _writing || _stopped)
            return;
        _scheduled = true;
        _timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    // Holds _gate.
    private TimeSpan Remaining()
    {
        var since = _time.GetElapsedTime(_lastWrite);
        return since >= MinInterval ? TimeSpan.Zero : MinInterval - since;
    }

    // The timer's callback: nothing may escape it (an exception on a timer thread ends the process).
    private void OnTimer()
    {
        try
        {
            Write();
        }
#pragma warning disable CA1031 // A status file that cannot be written must never end the bridge.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("status.writeFailed", $"{_path}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Write()
    {
        lock (_gate)
        {
            _scheduled = false;
            if (!_dirty || _stopped)
                return;
            _dirty = false;
            _writing = true;
        }
        var ok = false;
        var failed = true;
        try
        {
            ok = TryWrite(_view());
            failed = false;
        }
        finally
        {
            // Whatever happened, the write is over (WriteStopped waits for that); a view or build that threw leaves the
            // change for the next one, and is logged by the caller.
            lock (_gate)
            {
                _writing = false;
                if (ok)
                    _lastWrite = _time.GetTimestamp();
                else
                    _dirty = true; // a reader held it (again with the newest state), or it threw
                if (_dirty && !failed)
                    ScheduleLocked(ok ? Remaining() : RetryInterval);
            }
        }
    }

    private bool TryWrite(StatusView view)
    {
        try
        {
            AtomicFile.Write(_path, Encoding.UTF8.GetBytes(Build(view, _time.GetUtcNow()).ToJsonString()));
            if (_failing)
                _log.Event("status.written", $"{_path}: written again");
            _failing = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_failing)
                _log.Event("status.writeFailed", $"{_path}: {ex.Message}; tried again every {RetryInterval.TotalMilliseconds:0} ms");
            _failing = true;
            return false;
        }
    }

    private static string Time(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static JsonObject? WriteJson(MonitorWrite? write)
    {
        if (write is null)
            return null;
        var result = new JsonObject
        {
            ["changeId"] = write.ChangeId, ["session"] = write.Service is null && write.SessionId is { } session ? AgentSession.SessionRef(session) : null, ["agent"] = write.Agent,
            ["stage"] = write.Stage, ["since"] = Time(write.Since), ["slot"] = write.Slot,
        };
        if (write.Service is { } service)
            result["service"] = new JsonObject
            {
                ["client"] = service.Client, ["studyId"] = service.StudyId, ["extension"] = service.Extension,
                ["initiatingSession"] = service.Extension is not null ? service.InitiatingSessionId :
                    service.InitiatingSessionId is { } initiator ? AgentSession.SessionRef(initiator) : null,
                ["jobId"] = service.JobId,
            };
        return result;
    }
}
