using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Jobs;

internal enum ChangeStage
{
    Queued,
    Preflight,
    Confirming,
    Backup,
    Acting,
    Verifying,
    NeedsRecovery,
    RestorePending,
    Done,
}

internal sealed record ChangeOwner(string SessionId, string Client, ServiceJobAttribution? Service = null, JobId? ServiceJobId = null)
{
    public JsonObject ToJson()
    {
        var result = new JsonObject { ["sessionId"] = SessionId, ["client"] = Client };
        if (Service is not null)
            result["service"] = Service.ToJson();
        return result;
    }
}
internal sealed record ChangeInstance(int Pid, DateTimeOffset Started);
internal sealed record ChangeStep(ChangeStage Stage, DateTimeOffset At);
internal sealed record HeldWrite(string Session, string Agent, string ChangeId, string Stage, DateTimeOffset Since, ServiceJobAttribution? Service = null)
{
    public DateTimeOffset? StageSince { get; init; }

    internal static HeldWrite From(ChangeRecord change) => new(change.Owner.SessionId, change.Owner.Client,
        change.Id, ChangeHistory.StageName(change.Stage), change.Started, change.Owner.Service)
    {
        StageSince = change.Stages[^1].At,
    };

    public JsonObject ToJson()
    {
        var result = new JsonObject
        {
            ["session"] = Session,
            ["agent"] = Agent,
            ["changeId"] = ChangeId,
            ["stage"] = Stage,
            ["since"] = Since,
        };
        if (Service is not null)
            result["service"] = Service.ToJson();
        return result;
    }
}

internal sealed record ChangeRecord(
    string Id, ChangeOwner Owner, ChangeInstance Instance, string Tool, string Summary,
    DateTimeOffset Started, JsonElement Request, ChangeStep[] Stages, string? Outcome = null,
    bool UndoAvailable = false, JsonObject? Report = null, ErrorCode? ReportError = null, JsonElement? Approval = null,
    JsonObject? Interruption = null, JsonObject? Recovery = null)
{
    [JsonIgnore]
    public ChangeStage Stage => Stages[^1].Stage;

    public ToolResult ToResult()
    {
        if (Report is { } report)
            return ToolResult.FromPersisted(report, ReportError);
        var stage = ChangeHistory.StageName(Stage);
        var summary = Stage == ChangeStage.Confirming ? $"Change {Id} is waiting for confirmation in SW-Agent." :
            $"Change {Id} is at {stage}.";
        var result = ToolResult.Success(summary, ("pending", true), ("id", Id), ("stage", stage));
        if (Interruption is { } interruption)
            result = result.WithField("interruption", interruption.DeepClone());
        return Recovery is { } recovery ? result.WithField("recovery", recovery.DeepClone()) : result;
    }
}

/// <summary>Bridge-only history. The bridge is the single writer for its data root.</summary>
internal sealed class ChangeHistory(string directory, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    private readonly object _gate = new();
    private TaskCompletionSource _stageChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HeldWrite? _visibleSlot;
    private bool _slotLoaded;

    public HeldWrite? SlotStatus => _visibleSlot;

    public event Action? StatusChanged;

    internal static bool IsId(string id) =>
        id.StartsWith("c_", StringComparison.Ordinal) && JobId.TryParse("j_" + id[2..], out _);

    internal static string StageName(ChangeStage stage) => JsonNamingPolicy.SnakeCaseLower.ConvertName(stage.ToString());

    /// <summary>Persist admission before returning its ID. An unfinished record keeps the slot after restart.</summary>
    public bool TryAdmit(ChangeOwner owner, ChangeInstance instance, string tool, string summary,
        JsonElement request, out ChangeRecord record, string? reservedId = null)
    {
        lock (_gate)
        {
            if (Active() is { } active)
            {
                record = active;
                return false;
            }

            var now = time.GetUtcNow();
            var id = reservedId ?? "c_" + JobId.New().Value[2..];
            if (reservedId is not null && Find(reservedId) is not null)
                throw new JsonException("A change already exists with the reserved ID.");
            record = new(id, owner, instance, tool, summary, now, request.Clone(), [new(ChangeStage.Queued, now)]);
            Write(record);
            return true;
        }
    }

    /// <summary>Find the held slot at startup without changing its last durable stage.</summary>
    public ChangeRecord? Active()
    {
        lock (_gate)
        {
            if (!_slotLoaded)
            {
                var unfinished = Paths().Select(Read).Where(change => change.Stage != ChangeStage.Done).Take(2).ToArray();
                if (unfinished.Length > 1)
                    throw new JsonException("More than one durable change holds the write slot.");
                var active = unfinished.SingleOrDefault();
                _visibleSlot = active is null ? null : HeldWrite.From(active);
                _slotLoaded = true;
                return active;
            }
            return _visibleSlot is { } held ? Read(PathFor(held.ChangeId)) : null;
        }
    }

    /// <summary>Persist a boundary synchronously before its caller starts the next stage.</summary>
    public ChangeRecord Advance(string id, ChangeStage expected, ChangeStage next, JsonElement? approval = null,
        ToolResult? interruption = null)
    {
        lock (_gate)
        {
            var current = RequireStage(id, expected);
            if (!CanAdvance(current, next))
                throw new InvalidOperationException($"Cannot advance a change from {expected} to {next}.");
            if (approval is not null && (current.Approval is not null ||
                next != ChangeStage.Confirming && (expected != ChangeStage.Preflight || next != ChangeStage.Backup)))
                throw new InvalidOperationException("The exact plan must be bound once, either before confirmation or before automatic backup.");
            if (interruption is not null && next != ChangeStage.NeedsRecovery)
                throw new InvalidOperationException("Interruption evidence belongs to the recovery boundary.");
            var updated = current with
            {
                Approval = approval?.Clone() ?? current.Approval,
                Interruption = interruption?.ToJson() ?? current.Interruption,
                Stages = [.. current.Stages, new(next, time.GetUtcNow())],
            };
            Write(updated);
            return updated;
        }
    }

    public ChangeRecord Finish(string id, ChangeStage expected, string outcome, bool undoAvailable, ToolResult report)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        lock (_gate)
        {
            var current = RequireStage(id, expected);
            var updated = current with
            {
                Stages = [.. current.Stages, new(ChangeStage.Done, time.GetUtcNow())],
                Outcome = outcome,
                UndoAvailable = undoAvailable,
                Report = FinalReport(id, outcome, report),
                ReportError = report.Error,
            };
            Write(updated);
            return updated;
        }
    }

    public void RecordRecoveryAttempt(string id, ToolResult report)
    {
        lock (_gate)
        {
            var current = RequireStage(id, ChangeStage.RestorePending);
            Write(current with { Recovery = report.ToJson() });
        }
    }

    private static JsonObject FinalReport(string id, string outcome, ToolResult report)
    {
        var body = report.ToJson();
        if (body["changeId"] is { } declared && declared.GetValue<string>() != id)
            throw new ArgumentException("The report belongs to another change.", nameof(report));
        body["changeId"] = id;
        body["outcome"] = outcome;
        return body;
    }

    public ChangeRecord? Find(string id)
    {
        // Windows can refuse replacement of an open destination even with FileShare.Delete.
        // Close bridge-owned read handles under the same gate as the durable stage writes.
        lock (_gate)
        {
            try { return Read(PathFor(id)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
    }

    public async Task<ChangeRecord?> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task transition;
        ChangeRecord? current;
        lock (_gate)
        {
            current = Find(id);
            if (current is null || current.Stage == ChangeStage.Done || timeout == TimeSpan.Zero)
                return current;
            transition = _stageChanged.Task;
        }

        try { await transition.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return Find(id);
    }

    public IReadOnlyList<ChangeRecord> Recent(int limit)
    {
        lock (_gate)
            return Paths().Take(limit).Select(Read).ToArray();
    }

    private IEnumerable<string> Paths()
    {
        try
        {
            return Directory.GetFiles(directory, "c_*.json")
                .Where(path => IsId(Path.GetFileNameWithoutExtension(path)))
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal);
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    private ChangeRecord RequireStage(string id, ChangeStage expected)
    {
        var record = Read(PathFor(id));
        if (expected == ChangeStage.Done || record.Stage != expected)
            throw new InvalidOperationException($"Change {id} is at {record.Stage}, expected an active {expected} change.");
        return record;
    }

    private static bool CanAdvance(ChangeRecord current, ChangeStage to) => (current.Stage, to) switch
    {
        (ChangeStage.Queued, ChangeStage.Preflight) => true,
        (ChangeStage.Preflight, ChangeStage.Confirming or ChangeStage.Backup) => true,
        (ChangeStage.Confirming, ChangeStage.Backup) => true,
        (ChangeStage.Backup, ChangeStage.Acting) => true,
        (ChangeStage.Acting, ChangeStage.Verifying) => true,
        (ChangeStage.Queued or ChangeStage.Preflight or ChangeStage.Confirming or ChangeStage.Backup or
            ChangeStage.Acting or ChangeStage.Verifying, ChangeStage.NeedsRecovery) => true,
        (ChangeStage.NeedsRecovery, ChangeStage.RestorePending) => current.Stages is [.., { Stage: ChangeStage.Acting }, _],
        _ => false,
    };

    private string PathFor(string id) => IsId(id) ? Path.Combine(directory, id + ".json") :
        throw new ArgumentException("Invalid change ID.", nameof(id));

    private static ChangeRecord Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var change = JsonSerializer.Deserialize<ChangeRecord>(file, Json);
        if (change is null || change.Id != Path.GetFileNameWithoutExtension(path) ||
            change.Owner is null || change.Instance is null || string.IsNullOrWhiteSpace(change.Tool) ||
            string.IsNullOrWhiteSpace(change.Summary) || change.Request.ValueKind != JsonValueKind.Object ||
            change.Stages is not [{ Stage: ChangeStage.Queued }, ..] || change.Stages.Any(step => step is null) ||
            (change.Stage == ChangeStage.Done) != (change.Report is not null))
            throw new JsonException("Invalid durable change record.");
        if ((change.Owner.Service is null) != (change.Owner.ServiceJobId is null) ||
            (change.Owner.ServiceJobId is { } job && (change.Owner.Service?.BridgeJobId != job.Value ||
                change.Id != "c_" + job.Value[2..])))
            throw new JsonException("Invalid service job identity in durable change record.");
        if (change.Report is { } report && (report["ok"] is not JsonValue flag ||
            !flag.TryGetValue<bool>(out var ok) || ok != (change.ReportError is null)))
            throw new JsonException("Invalid durable change report.");
        return change;
    }

    private void Write(ChangeRecord record)
    {
        AtomicFile.Write(PathFor(record.Id), JsonSerializer.SerializeToUtf8Bytes(record, Json), flushToDisk: true);
        _visibleSlot = record.Stage == ChangeStage.Done ? null : HeldWrite.From(record);
        var previous = _stageChanged;
        _stageChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.SetResult();
        StatusChanged?.Invoke();
    }
}
