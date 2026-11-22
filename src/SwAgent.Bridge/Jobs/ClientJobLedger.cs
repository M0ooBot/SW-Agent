using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Jobs;

internal sealed record ClientJobRequest(string ClientId, string RequestKey, string Operation, JsonElement Input,
    SlotId Slot, string? InitiatingSessionId, string? StudyId, string ServiceName);

internal sealed record ClientJobReceipt(ClientJobRequest Request, JobId Id, JobStage Stage, ToolResult? Outcome, string? Progress,
    string? ChangeId = null, string? ChangeStage = null);

internal sealed class ClientRequestConflictException() : InvalidOperationException(
    "The request key is already bound to different input.");

/// <summary>Durable jobs for registered service clients. The bridge is the single writer for its data root.</summary>
internal sealed class ClientJobLedger
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Owner, string Key), Entry> _requests = [];
    private readonly Dictionary<JobId, Entry> _jobs = [];
    private readonly string _directory;
    private readonly IBridgeLog? _log;
    private readonly ChangeHistory? _changes;
    private bool _loaded;

    public ClientJobLedger(string directory, IBridgeLog? log = null, ChangeHistory? changes = null)
    {
        _directory = Path.GetFullPath(directory);
        _log = log;
        _changes = changes;
    }

    public ClientJobReceipt Submit(ClientJobRequest request, Func<JobId, Action<ToolResult>, Job> dispatch) =>
        Submit(request, isWrite: false, entry =>
        {
            try
            {
                entry.Attach(dispatch(entry.Id, entry.RecordOutcome));
            }
            catch (ObjectDisposedException)
            {
                entry.RecordOutcome(ToolResult.Failure(ErrorCode.BridgeUnavailable,
                    "The bridge stopped before it could queue this service job."));
            }
        });

    public ClientJobReceipt SubmitWrite(ClientJobRequest request, WriteAdmission writes, WritePreflightRequest scope,
        JsonElement serverSnippet)
    {
        if (_changes is null)
            throw new InvalidOperationException("A service write requires durable change history.");
        return Submit(request, isWrite: true, entry =>
        {
            if (writes.StartServiceExport(entry.Id, entry.ChangeId!, request, scope, serverSnippet) is { } refusal)
                entry.RecordOutcome(refusal);
        });
    }

    private ClientJobReceipt Submit(ClientJobRequest request, bool isWrite, Action<Entry> dispatch)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var key = (request.ClientId, request.RequestKey);
            if (_requests.TryGetValue(key, out var existing))
            {
                var previous = existing.Request;
                if (previous.Operation != request.Operation || previous.Slot != request.Slot ||
                    previous.InitiatingSessionId != request.InitiatingSessionId || previous.StudyId != request.StudyId ||
                    previous.ServiceName != request.ServiceName || !JsonElement.DeepEquals(previous.Input, request.Input))
                    throw new ClientRequestConflictException();
                return existing.Receipt();
            }

            var id = JobId.New();
            // Reserve the change identity before admission so a restart can follow E2 recovery at every boundary.
            var changeId = isWrite ? "c_" + id.Value[2..] : null;
            var entry = new Entry(FilePath(_directory, id), new StoredJob(id, request with { Input = request.Input.Clone() },
                ChangeId: changeId), _log, _changes);
            entry.Save();
            _requests.Add(key, entry);
            _jobs.Add(id, entry);
            dispatch(entry);
            return entry.Receipt();
        }
    }

    public ClientJobReceipt? Find(string clientId, JobId id)
    {
        Entry? entry;
        lock (_gate)
        {
            EnsureLoaded();
            _jobs.TryGetValue(id, out entry);
        }
        return entry is not null && entry.Request.ClientId == clientId ? entry.Receipt() : null;
    }

    public ToolResult Cancel(string clientId, JobId id, JobScheduler scheduler, WriteAdmission? writes = null)
    {
        var receipt = Find(clientId, id);
        if (receipt is null)
            return ToolResult.Failure(ErrorCode.NotFound, $"No service job has the id {id} for this client.");
        if (receipt.Stage == JobStage.Done)
            return ToolResult.Success($"Call {id} had already finished; nothing to cancel.", ("id", id.Value), ("stage", "done"));
        if (receipt.ChangeId is { } changeId)
        {
            ArgumentNullException.ThrowIfNull(writes);
            return writes.CancelService(changeId, id);
        }
        return scheduler.CancelService(id);
    }

    private void EnsureLoaded()
    {
        if (_loaded)
            return;
        _jobs.Clear();
        _requests.Clear();
        Directory.CreateDirectory(_directory);
        foreach (var path in Directory.EnumerateFiles(_directory, "j_*.json"))
        {
            var stored = JsonSerializer.Deserialize<StoredJob>(File.ReadAllBytes(path), Json);
            if (stored?.Request is not { } request || !JobId.TryParse(Path.GetFileNameWithoutExtension(path), out var id) ||
                id != stored.Id || string.IsNullOrWhiteSpace(request.ClientId) || string.IsNullOrWhiteSpace(request.RequestKey) ||
                request.Input.ValueKind == JsonValueKind.Undefined || _requests.ContainsKey((request.ClientId, request.RequestKey)))
                throw new InvalidDataException($"Invalid or duplicate service job record in {path}.");

            if (stored.ChangeId is { } changeId && (_changes is null || changeId != "c_" + stored.Id.Value[2..]))
                throw new InvalidDataException($"Invalid service change link in {path}.");
            var entry = new Entry(path, stored, _log, _changes);
            entry.InterruptIfUnfinished();
            _requests.Add((request.ClientId, request.RequestKey), entry);
            _jobs.Add(stored.Id, entry);
        }
        _loaded = true;
    }

    // A result spill is part of a durable job. Check for its record without reading or reconciling the ledger.
    // An access failure propagates so startup does not delete results whose ownership it could not determine.
    internal static bool HasRecord(string directory, JobId id)
    {
        try
        {
            return (File.GetAttributes(FilePath(directory, id)) & FileAttributes.Directory) == 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static string FilePath(string directory, JobId id) => Path.Combine(directory, id.Value + ".json");

    private sealed record StoredJob(JobId Id, ClientJobRequest Request, JsonObject? Outcome = null, ErrorCode? OutcomeError = null,
        string? ChangeId = null);

    private sealed class Entry(string path, StoredJob stored, IBridgeLog? log, ChangeHistory? changes)
    {
        private readonly Lock _gate = new();
        private bool _completed = stored.Outcome is not null;
        public JobId Id { get; } = stored.Id;
        public string? ChangeId { get; } = stored.ChangeId;
        private ToolResult? _unsavedOutcome;

        private Job? _job;

        public void Attach(Job job)
        {
            lock (_gate)
            {
                if (!_completed && _unsavedOutcome is null)
                    _job = job;
            }
        }

        public ClientJobRequest Request { get; } = stored.Request;

        public void Save() => Write(new StoredJob(Id, Request, ChangeId: ChangeId));

        public void InterruptIfUnfinished()
        {
            if (!_completed && FindChange() is null)
                Persist(ToolResult.Failure(ErrorCode.BridgeRestarted,
                    "The bridge restarted before this service job recorded its outcome. The job was interrupted."));
        }

        public void RecordOutcome(ToolResult result)
        {
            // Called by the scheduler before it releases Done. A storage failure must not stall the queue.
            lock (_gate)
            {
                try
                {
                    Persist(result);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _unsavedOutcome = result;
                    _job = null;
                    log?.Event("service.job.outcome_write_failed", $"{Id}: {ex.Message}");
                }
            }
        }

        public ClientJobReceipt Receipt()
        {
            lock (_gate)
            {
                if (FindChange() is { } change)
                {
                    var stage = ChangeHistory.StageName(change.Stage);
                    var result = change.ToResult();
                    return change.Stage == ChangeStage.Done
                        ? new(Request, Id, JobStage.Done, result, null, change.Id, stage)
                        : new(Request, Id, JobStage.Running, null, result.ToJson()["summary"]?.GetValue<string>(), change.Id, stage);
                }
                if (_unsavedOutcome is { } pending)
                    Persist(pending);
                if (_completed)
                {
                    var completed = JsonSerializer.Deserialize<StoredJob>(File.ReadAllBytes(path), Json);
                    if (completed?.Outcome is not { } report)
                        throw new InvalidDataException($"Missing outcome in service job record {path}.");
                    return new(Request, Id, JobStage.Done, ToolResult.FromPersisted(report, completed.OutcomeError), null);
                }
                return new(Request, Id, _job?.Stage ?? JobStage.Queued, null, _job?.ProgressText());
            }
        }

        private ChangeRecord? FindChange()
        {
            if (ChangeId is null || changes?.Find(ChangeId) is not { } record)
                return null;
            if (record.Owner.ServiceJobId != Id)
                throw new InvalidDataException($"Mismatched service job in change record {ChangeId}.");
            return record;
        }

        private void Persist(ToolResult result)
        {
            Write(new StoredJob(Id, Request, result.ToJson(), result.Error, ChangeId));
            _completed = true;
            _unsavedOutcome = null;
            _job = null;
        }

        private void Write(StoredJob record) => AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(record, Json), flushToDisk: true);
    }
}
