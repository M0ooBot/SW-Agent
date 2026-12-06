using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Jobs;

internal sealed record ClientJobRequest(string ClientId, string RequestKey, string Operation, JsonElement Input,
    SlotId Slot, string? InitiatingSessionId, string? StudyId, string ServiceName, bool Delegated = false,
    string? OwnerSessionId = null, string? OwnerDisplayClient = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClientExtensionRead? ExtensionRead = null);

internal sealed record ClientExtensionRead(string Id, string Version, string? Digest, string Entry, bool Development,
    string Summary, DateTimeOffset Started)
{
    internal JsonObject Describe() => new()
    {
        ["id"] = Id,
        ["version"] = Version,
        ["digest"] = Digest,
        ["entry"] = Entry,
        ["development"] = Development,
    };
}

internal sealed record ClientJobReceipt(ClientJobRequest Request, JobId Id, JobStage Stage, ToolResult? Outcome, string? Progress,
    string? ChangeId = null, string? ChangeStage = null, JsonObject? QueueReceipt = null);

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
    private readonly ChangeHistory? _studyChanges;
    private readonly TimeProvider _time;
    private bool _loaded;
    private bool _stoppingDelegated;

    internal UpdateAdmission? UpdateAdmission { get; init; }

    public ClientJobLedger(string directory, IBridgeLog? log = null, ChangeHistory? changes = null,
        ChangeHistory? studyChanges = null, TimeProvider? time = null)
    {
        _directory = Path.GetFullPath(directory);
        _log = log;
        _changes = changes;
        _studyChanges = studyChanges;
        _time = time ?? TimeProvider.System;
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

    public ClientJobReceipt SubmitWrite(ClientJobRequest request, Func<JobId, string, ToolResult?> dispatch)
    {
        if (_changes is null)
            throw new InvalidOperationException("A service write requires durable change history.");
        return Submit(request, isWrite: true, entry =>
        {
            if (dispatch(entry.Id, entry.ChangeId!) is { } refusal)
                entry.RecordOutcome(refusal);
        });
    }

    public ClientJobReceipt SubmitStudy(ClientJobRequest request, Func<JobId, string, CancellationToken, Task<ToolResult>> dispatch)
    {
        if (request.Slot != SlotId.Study || _studyChanges is null)
            throw new InvalidOperationException("A study mutation requires separate durable study change history.");
        return Submit(request, isWrite: true, entry =>
            entry.RunStudy(token => dispatch(entry.Id, entry.ChangeId!, token), UpdateAdmission?.Enter()));
    }

    public void ResumeStudy(Func<ClientJobRequest, JobId, string, CancellationToken, Task<ToolResult>> recover)
    {
        lock (_gate)
        {
            if (!Directory.Exists(_directory))
                return;
            EnsureLoaded();
            foreach (var entry in _jobs.Values.Where(entry => entry.Request.Slot == SlotId.Study && entry.ChangeId is not null &&
                entry.Receipt().Stage != JobStage.Done))
                entry.RunStudy(token => recover(entry.Request, entry.Id, entry.ChangeId!, token), UpdateAdmission?.Enter());
        }
    }

    public ToolResult CancelStudyFromTray(JobId id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var entry) && entry.Request.Slot == SlotId.Study
                ? entry.CancelStudy()
                : ToolResult.Failure(ErrorCode.NotFound, "The study job has already finished.");
    }

    public Task DrainStudyAsync()
    {
        lock (_gate)
            return Task.WhenAll(_jobs.Values.Where(entry => entry.Request.Slot == SlotId.Study)
                .Select(entry => entry.StopStudy()));
    }

    private ChangeHistory? History(SlotId slot) => slot == SlotId.Study ? _studyChanges : _changes;

    internal ClientJobReceipt? Replay(ClientJobRequest request)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return ReplayLocked(request);
        }
    }

    internal (ClientJobReceipt? Receipt, ToolResult? Error) SubmitDelegated(ClientJobRequest request, bool isWrite,
        Func<JobId, (ClientJobRequest Request, ToolResult? Error)> authorize,
        Func<JobId, string?, Action<Job>, CancellationToken, Task<ToolResult>> dispatch)
    {
        lock (_gate)
        {
            if (_stoppingDelegated)
                throw new ObjectDisposedException(nameof(ClientJobLedger), "The bridge is stopping service admissions.");
            EnsureLoaded();
            if (ReplayLocked(request) is { } replay)
                return (replay, null);

            var id = JobId.New();
            var (admitted, error) = authorize(id);
            if (error is not null)
                return (null, error);
            var entry = SaveLocked(admitted, id, isWrite);
            entry.RunDelegated(dispatch);
            return (entry.Receipt(), null);
        }
    }

    internal Task StopDelegatedAsync()
    {
        lock (_gate)
        {
            _stoppingDelegated = true;
            return Task.WhenAll(_jobs.Values.Where(entry => entry.Request.Delegated).Select(entry => entry.StopDelegated()));
        }
    }

    private static void CheckReplay(ClientJobRequest previous, ClientJobRequest request)
    {
        if (previous.Operation != request.Operation || previous.Slot != request.Slot ||
            (!previous.Delegated && previous.InitiatingSessionId != request.InitiatingSessionId) ||
            previous.StudyId != request.StudyId || previous.ServiceName != request.ServiceName ||
            !JsonElement.DeepEquals(previous.Input, request.Input))
            throw new ClientRequestConflictException();
    }

    private ClientJobReceipt Submit(ClientJobRequest request, bool isWrite, Action<Entry> dispatch)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (ReplayLocked(request) is { } replay)
                return replay;
            var entry = SaveLocked(request, JobId.New(), isWrite);
            dispatch(entry);
            return entry.Receipt();
        }
    }

    private Entry SaveLocked(ClientJobRequest request, JobId id, bool isWrite)
    {
        // Reserve the change identity before dispatch so a restart can follow E2 recovery at every boundary.
        var changeId = isWrite ? "c_" + id.Value[2..] : null;
        var entry = new Entry(FilePath(_directory, id), new StoredJob(id, request with { Input = request.Input.Clone() },
            ChangeId: changeId), _log, History(request.Slot), _time);
        entry.Save();
        _requests.Add((request.ClientId, request.RequestKey), entry);
        _jobs.Add(id, entry);
        return entry;
    }

    private ClientJobReceipt? ReplayLocked(ClientJobRequest request)
    {
        if (!_requests.TryGetValue((request.ClientId, request.RequestKey), out var existing))
            return null;
        CheckReplay(existing.Request, request);
        return existing.Receipt();
    }

    internal ClientJobRequest? FindRequest(string clientId, JobId id)
    {
        lock (_gate)
            return _jobs.TryGetValue(id, out var entry) && entry.Request.ClientId == clientId ? entry.Request : null;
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

    internal ClientJobReceipt[] RecentExtensionReads(string sessionId, int limit)
    {
        Entry[] candidates;
        lock (_gate)
        {
            if (!_loaded && !Directory.Exists(_directory))
                return [];
            EnsureLoaded();
            candidates = _jobs.Values.Where(entry => IsOwnedExtensionRead(entry, sessionId))
                .OrderByDescending(entry => entry.Request.ExtensionRead!.Started).Take(limit).ToArray();
        }
        return [.. candidates.Select(entry => entry.Receipt())];
    }

    internal ClientJobReceipt? FindExtensionRead(string sessionId, JobId id)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_loaded && !Directory.Exists(_directory))
                return null;
            EnsureLoaded();
            _jobs.TryGetValue(id, out entry);
        }
        return entry is not null && IsOwnedExtensionRead(entry, sessionId) ? entry.Receipt() : null;
    }

    private static bool IsOwnedExtensionRead(Entry entry, string sessionId) =>
        entry.ChangeId is null && entry.Request.ExtensionRead is not null && entry.Request.OwnerSessionId == sessionId;

    public ToolResult Cancel(string clientId, JobId id, JobScheduler scheduler, WriteAdmission? writes = null)
    {
        var receipt = Find(clientId, id);
        if (receipt is null)
            return ToolResult.Failure(ErrorCode.NotFound, $"No service job has the id {id} for this client.");
        if (receipt.Stage == JobStage.Done)
            return ToolResult.Success($"Call {id} had already finished; nothing to cancel.", ("id", id.Value), ("stage", "done"));
        if (receipt.Request.Delegated)
        {
            lock (_gate)
                return _jobs[id].CancelDelegated();
        }
        if (receipt.Request.Slot == SlotId.Study)
        {
            lock (_gate)
                return _jobs[id].CancelStudy();
        }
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

            var history = History(request.Slot);
            if (stored.ChangeId is { } changeId && (history is null || changeId != "c_" + stored.Id.Value[2..]))
                throw new InvalidDataException($"Invalid service change link in {path}.");
            var entry = new Entry(path, stored, _log, history, _time);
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

    private sealed class Entry(string path, StoredJob stored, IBridgeLog? log, ChangeHistory? changes, TimeProvider time)
    {
        private readonly Lock _gate = new();
        private bool _completed = stored.Outcome is not null;
        public JobId Id { get; } = stored.Id;
        public string? ChangeId { get; } = stored.ChangeId;
        private ToolResult? _unsavedOutcome;

        private Job? _job;
        private CancellationTokenSource? _delegated;
        private Task _delegatedTask = Task.CompletedTask;
        private CancellationTokenSource? _study;
        private Task _studyTask = Task.CompletedTask;

        public void Attach(Job job)
        {
            lock (_gate)
            {
                if (!_completed && _unsavedOutcome is null)
                    _job = job;
            }
        }

        internal void RunDelegated(Func<JobId, string?, Action<Job>, CancellationToken, Task<ToolResult>> dispatch)
        {
            var source = new CancellationTokenSource();
            lock (_gate)
                _delegated = source;
            // The ledger gate owns admission and shutdown. Authorize has already released the grant gate.
            _delegatedTask = CompleteDelegatedAsync(dispatch, source);
        }

        internal Task StopDelegated()
        {
            lock (_gate)
            {
                if (_delegated is not null)
                    _ = _delegated.CancelAsync();
                return _delegatedTask;
            }
        }

        internal ToolResult CancelDelegated()
        {
            lock (_gate)
            {
                if (_delegated is null)
                    return ToolResult.Success($"Call {Id} is no longer running.", ("id", Id.Value));
                _ = _delegated.CancelAsync();
                return ToolResult.Success($"Cancellation requested for call {Id}.", ("id", Id.Value));
            }
        }

        private async Task CompleteDelegatedAsync(Func<JobId, string?, Action<Job>, CancellationToken, Task<ToolResult>> dispatch,
            CancellationTokenSource source)
        {
            try
            {
                RecordOutcome(await dispatch(Id, ChangeId, Attach, source.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                RecordOutcome(ToolResult.Failure(ErrorCode.Cancelled, "The delegated service job was cancelled."));
            }
#pragma warning disable CA1031 // Every admitted job needs a terminal outcome, regardless of the dispatch failure.
            catch (Exception error)
#pragma warning restore CA1031
            {
                log?.Event("service.job.failed", $"{Id}: {error.GetType().Name}");
                RecordOutcome(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The bridge could not process the service job."));
            }
            finally
            {
                lock (_gate)
                    _delegated = null;
                source.Dispose();
            }
        }

        public void RunStudy(Func<CancellationToken, Task<ToolResult>> dispatch, IDisposable? admission)
        {
            lock (_gate)
            {
                if (_study is not null || _completed)
                {
                    admission?.Dispose();
                    return;
                }
                var source = new CancellationTokenSource();
                _study = source;
                _studyTask = Task.Run(async () =>
                {
                    try
                    {
                        RecordOutcome(await dispatch(source.Token).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) when (source.IsCancellationRequested)
                    {
                        RecordOutcome(ToolResult.Failure(ErrorCode.Cancelled, "The service owner cancelled the study job."));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
                    {
                        log?.Event("study.job.failed", $"{Id}: {error.Message}");
                        RecordOutcome(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The durable study job could not be processed."));
                    }
                    finally
                    {
                        admission?.Dispose();
                        lock (_gate)
                        {
                            _study = null;
                            source.Dispose();
                        }
                    }
                });
            }
        }

        public Task StopStudy()
        {
            lock (_gate)
            {
                if (_study is not null)
                    _ = _study.CancelAsync();
                return _studyTask;
            }
        }

        public ToolResult CancelStudy()
        {
            lock (_gate)
            {
                if (_study is null || _completed)
                    return ToolResult.Success($"Call {Id} is no longer running.", ("id", Id.Value));
                _ = _study.CancelAsync();
                return ToolResult.Success($"Cancellation requested for study job {Id}.", ("id", Id.Value));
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
                        : new(Request, Id, JobStage.Running, null, result.ToJson()["summary"]?.GetValue<string>(), change.Id, stage,
                            result.ToJson()[QueueJobReceipt.Field]?.DeepClone().AsObject());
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
                return new(Request, Id, _job?.Stage switch
                {
                    JobStage.Done when Request.Delegated => JobStage.Running,
                    { } stage => stage,
                    _ => JobStage.Queued,
                }, null, _job?.ProgressText(),
                    Request.Slot == SlotId.Study ? ChangeId : null,
                    QueueReceipt: _job?.Receipt(Request.Slot, null, time.GetUtcNow()).ToJson());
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

        private void Write(StoredJob record) =>
            AtomicFile.WriteAllowingSharedReplacement(path, JsonSerializer.SerializeToUtf8Bytes(record, Json), flushToDisk: true);
    }
}
