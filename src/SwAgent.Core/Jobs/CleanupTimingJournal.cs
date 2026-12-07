using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwAgent.Core.Jobs;

/// <summary>The complete untitled ownership inventory from one exact worker generation.</summary>
public sealed record OwnedDocumentInventory(string WorkerGeneration, Ipc.AgentDocumentArtifact[] Artifacts,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Ipc.InstanceRef? Instance = null);

/// <summary>Records completed diagnostic timing rows during owned document capture and cleanup.</summary>
public sealed class CleanupTimingJournal : IDisposable
{
    private const int MaximumRows = 32_768;
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumGuardRowBytes = 1024;
    private const int MaximumProofRowBytes = 64 * 1024;
    private readonly FileStream? _stream;
    private readonly FileStream? _guardStream;
    private readonly FileStream? _proofStream;
    private readonly bool _requiresProof;
    private long _proofRows;
    private bool _proofFailed;
    private readonly long _guardRowLimit;
    private long _guardRows;
    private bool _guardFailed;
    private readonly string _ownershipPath;
    private TimeSpan _rowWriteTime;
    private int _rows;
    private bool _failed;

    /// <summary>Opens a timing journal whose completed rows survive termination of the worker.</summary>
    public CleanupTimingJournal(string resultsDirectory, JobId job, long computeDeadlineMs, bool staged = false, long? maxGuardStages = null)
    {
        _ownershipPath = OwnershipPath(resultsDirectory, job);
        _requiresProof = staged;
        if (staged && maxGuardStages is > 0 and <= int.MaxValue)
        {
            _guardRowLimit = 3 * maxGuardStages.Value;
            try
            {
                Directory.CreateDirectory(resultsDirectory);
                _guardStream = new FileStream(GuardPath(resultsDirectory, job), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read | FileShare.Delete);
                WriteRow(_guardStream, Encode(new JsonObject
                {
                    ["computeAllowanceTotalMs"] = computeDeadlineMs,
                    ["guardStageLimit"] = maxGuardStages.Value,
                }));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _guardFailed = true;
            }
            try
            {
                _proofStream = new FileStream(ProofPath(resultsDirectory, job), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read | FileShare.Delete);
                WriteRow(_proofStream, Encode(new JsonObject { ["proofRowLimit"] = _guardRowLimit }), durable: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _proofFailed = true;
            }
        }
        try
        {
            Directory.CreateDirectory(resultsDirectory);
            _stream = new FileStream(JournalPath(resultsDirectory, job), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read | FileShare.Delete);
            Write(new JsonObject { [staged ? "computeAllowanceTotalMs" : "computeDeadlineMs"] = computeDeadlineMs });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _failed = true;
        }
    }

    /// <summary>Appends one completed timing row without making diagnostics a condition of execution.</summary>
    public void Record(string callSite, double milliseconds, int sequence = 0)
    {
        var row = new JsonObject { ["callSite"] = callSite, ["milliseconds"] = milliseconds };
        if (sequence > 0)
            row["sequence"] = sequence;
        Append(row);
    }

    /// <summary>Appends a uniquely paired start without inventing a duration for an interrupted native call.</summary>
    public void RecordStart(int sequence, string callSite) =>
        Append(new JsonObject { ["sequence"] = sequence, ["startedCallSite"] = callSite });

    /// <summary>Flushes the guard stage start before it is announced to the bridge.</summary>
    public bool RecordGuardStageStart(long sequence, string? memberRef, string stage)
    {
        var row = new JsonObject { ["guardStageStart"] = sequence, ["stage"] = stage };
        if (memberRef is not null)
            row["memberRef"] = memberRef;
        return AppendGuard(row);
    }

    /// <summary>Records the allowance from the bridge's acknowledgement.</summary>
    public void RecordGuardStageAllowance(long sequence, int allowanceMs) =>
        AppendGuard(new JsonObject { ["guardStageAllowance"] = sequence, ["allowanceMs"] = allowanceMs });

    /// <summary>Records the completed interval without inventing timings for a killed stage.</summary>
    public void RecordGuardStageEnd(long sequence, double elapsedMs, double? computeMilliseconds = null)
    {
        var row = new JsonObject { ["guardStageEnd"] = sequence, ["milliseconds"] = elapsedMs };
        if (computeMilliseconds is { } compute)
            row["computeMilliseconds"] = compute;
        AppendGuard(row);
    }

    /// <summary>Records the latest ownership capture, including when its cost could not be measured.</summary>
    public void RecordOwnedCapture(Ipc.AgentDocumentArtifact artifact, double? milliseconds) =>
        Append(new JsonObject
        {
            ["ownedCapture"] = JsonSerializer.SerializeToNode(artifact, Ipc.IpcJsonContext.Default.AgentDocumentArtifact),
            ["captureMilliseconds"] = milliseconds is { } measured ? JsonValue.Create(measured) : null,
        });

    /// <summary>Appends an exact artifact reference after the worker has verified its native close.</summary>
    public void RecordVerifiedClose(string artifactRef) => AppendProof(new JsonObject { ["verifiedClosedArtifactRef"] = artifactRef });

    /// <summary>Appends the artifact's complete structured interruption evidence.</summary>
    public void RecordCleanupInterruption(JsonObject evidence) =>
        AppendProof(new JsonObject { ["cleanupInterrupted"] = evidence });

    /// <summary>Records every currently untitled owned artifact before any native mutation.</summary>
    public void RefreshOwnershipInventory(Ipc.AgentDocumentArtifact[] artifacts)
    {
        if (ReadOwnershipInventory(_ownershipPath) is { } inventory)
            WriteOwnershipInventory(_ownershipPath, inventory with { Artifacts = artifacts });
    }

    /// <summary>Publishes the ownership inventory independently of the optional timing journal.</summary>
    public static void RecordOwnershipInventory(string resultsDirectory, JobId job, OwnedDocumentInventory inventory) =>
        WriteOwnershipInventory(OwnershipPath(resultsDirectory, job), inventory);

    private static void WriteOwnershipInventory(string path, OwnedDocumentInventory inventory) =>
        AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(inventory, Ipc.IpcJsonContext.Default.OwnedDocumentInventory), flushToDisk: true);

    /// <summary>Adds a new exact artifact candidate to the guarded act's complete snapshot.</summary>
    public void RecordNewOwnership(Ipc.AgentDocumentArtifact artifact)
    {
        if (ReadOwnershipInventory(_ownershipPath) is { } inventory)
            WriteOwnershipInventory(_ownershipPath, inventory with
            {
                Artifacts = [.. inventory.Artifacts.Where(item => item.ArtifactRef != artifact.ArtifactRef), artifact],
            });
    }

    /// <summary>Returns a complete, atomic snapshot or null if the worker never finished recording one.</summary>
    public static OwnedDocumentInventory? ReadOwnershipInventory(string resultsDirectory, JobId job) =>
        ReadOwnershipInventory(OwnershipPath(resultsDirectory, job));

    /// <summary>Publishes the last observed inventory independently of any one job's setup.</summary>
    public static void RecordGenerationOwnershipInventory(string resultsDirectory, OwnedDocumentInventory inventory) =>
        WriteOwnershipInventory(GenerationOwnershipPath(resultsDirectory, inventory.WorkerGeneration), inventory);

    /// <summary>Reads fallback evidence bound to the exact worker and SolidWorks attachment.</summary>
    public static OwnedDocumentInventory? ReadGenerationOwnershipInventory(string resultsDirectory, string generation, Ipc.InstanceRef instance) =>
        ReadOwnershipInventory(GenerationOwnershipPath(resultsDirectory, generation)) is { } inventory &&
        inventory.WorkerGeneration == generation && inventory.Instance == instance ? inventory : null;

    /// <summary>
    /// Every worker generation's last observed inventory for one SolidWorks process, oldest first: what a recycled worker's cleanup
    /// can inherit (SPEC/11 §6.6 item 2).
    /// </summary>
    /// <param name="resultsDirectory">The bridge's results directory.</param>
    /// <param name="instance">The SolidWorks process.</param>
    /// <returns>The inventories.</returns>
    public static OwnedDocumentInventory[] ReadInstanceOwnershipInventories(string resultsDirectory, Ipc.InstanceRef instance)
    {
        FileInfo[] files;
        try { files = new DirectoryInfo(resultsDirectory).GetFiles("*-owned-generation.json"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
        return [.. files.OrderBy(file => file.LastWriteTimeUtc).Select(file => ReadOwnershipInventory(file.FullName))
            .OfType<OwnedDocumentInventory>().Where(inventory => inventory.Instance == instance)];
    }

    private static OwnedDocumentInventory? ReadOwnershipInventory(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var inventory = JsonSerializer.Deserialize(stream, Ipc.IpcJsonContext.Default.OwnedDocumentInventory);
            return inventory is { WorkerGeneration.Length: > 0, Artifacts: not null } ? inventory : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Marks the window in which a native close or first save may have taken effect.</summary>
    public void RecordOwnershipMutation(string documentRef)
    {
        if (!AppendProof(new JsonObject { ["mutatingOwnedDocument"] = documentRef }) && _requiresProof)
            throw new IOException("The worker could not durably record the pending ownership mutation.");
    }

    /// <summary>Records an exact live path remap verified after native save.</summary>
    public void RecordOwnedSave(string documentRef) => AppendProof(new JsonObject { ["savedOwnedDocument"] = documentRef });

    private bool Append(JsonObject row)
    {
        if (_failed || _stream is null)
            return false;
        if (_rows == MaximumRows)
        {
            _failed = true;
            return false;
        }
        var started = Stopwatch.GetTimestamp();
        try
        {
            ++_rows;
            Write(row);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _failed = true;
        }
        finally { _rowWriteTime += Stopwatch.GetElapsedTime(started); }
        return !_failed;
    }

    private bool AppendProof(JsonObject row)
    {
        if (!_requiresProof)
            return Append(row);
        if (_proofStream is null || _proofFailed || _proofRows == _guardRowLimit)
            return false;
        var json = Encode(row);
        if (json.Length >= MaximumProofRowBytes)
            return false;
        try
        {
            WriteRow(_proofStream, json, durable: true);
            _proofRows++;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _proofFailed = true;
            return false;
        }
    }

    private bool AppendGuard(JsonObject row)
    {
        if (_guardStream is null || _guardFailed || _guardRows == _guardRowLimit)
            return false;
        var json = Encode(row);
        if (json.Length >= MaximumGuardRowBytes)
            return false;
        try
        {
            WriteRow(_guardStream, json);
            _guardRows++;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _guardFailed = true;
            return false;
        }
    }

    private static byte[] Encode(JsonObject row) => Encoding.UTF8.GetBytes(row.ToJsonString());

    private void Write(JsonObject row)
    {
        var json = Encode(row);
        if (_stream!.Position + json.Length + 1 > MaximumFileBytes)
        {
            _failed = true;
            return;
        }

        WriteRow(_stream, json);
    }

    private static void WriteRow(FileStream stream, byte[] json, bool durable = false)
    {
        stream.Write(json);
        stream.WriteByte((byte)'\n');
        // The bridge reads the timing after the worker exits, including after a process kill.
        stream.Flush(flushToDisk: durable);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try { _proofStream?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        try { _guardStream?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (_stream is null)
            return;
        try
        {
            if (!_failed)
                Write(new JsonObject { ["complete"] = true, ["journalWriteMs"] = _rowWriteTime.TotalMilliseconds });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { _stream.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Reads all complete rows, preserving timings recorded before an interrupted final write.</summary>
    public static JsonObject? Read(string resultsDirectory, JobId job, out string[] verifiedClosedArtifacts)
    {
        var diagnostics = ReadDiagnostics(resultsDirectory, job, out verifiedClosedArtifacts);
        var guard = ReadGuard(resultsDirectory, job);
        var proof = ReadProof(resultsDirectory, job);
        if (guard is null && proof is null)
            return diagnostics;
        diagnostics ??= new JsonObject { ["entries"] = new JsonArray(), ["complete"] = false };
        if (guard is { } guardTiming)
        {
            diagnostics["computeAllowanceTotalMs"] = guardTiming.TotalMs;
            diagnostics["guardStages"] = guardTiming.Stages;
        }
        if (proof is { } durable)
        {
            verifiedClosedArtifacts = [.. verifiedClosedArtifacts.Concat(durable.Closed).Distinct(StringComparer.Ordinal)];
            MergeEvidence("cleanupInterruptedArtifacts", durable.Interruptions);
            MergeEvidence("mutatingOwnedDocuments", durable.Mutating);
            MergeEvidence("savedOwnedDocuments", durable.Saved);
        }
        diagnostics["ownershipProofReadable"] = proof is { Readable: true };
        return diagnostics;

        void MergeEvidence(string field, JsonArray rows)
        {
            if (rows.Count == 0)
                return;
            if (diagnostics[field] is not JsonArray existing)
                diagnostics[field] = rows;
            else
                foreach (var row in rows)
                    existing.Add(row?.DeepClone());
        }
    }

    private sealed class OwnershipProof
    {
        internal bool Readable { get; set; }
        internal HashSet<string> Closed { get; } = new(StringComparer.Ordinal);
        internal JsonArray Interruptions { get; } = [];
        internal JsonArray Mutating { get; } = [];
        internal JsonArray Saved { get; } = [];
    }

    private static OwnershipProof? ReadProof(string directory, JobId job)
    {
        try
        {
            using var stream = new FileStream(ProofPath(directory, job), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            using var first = ReadRow(reader);
            if (first?.RootElement is not { } header || PropertyCount(header) != 1 ||
                !header.TryGetProperty("proofRowLimit", out var value) || value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt64(out var limit) || limit is <= 0 or > 3L * int.MaxValue ||
                stream.Length > (limit + 1) * MaximumProofRowBytes)
                return null;

            var proof = new OwnershipProof();
            for (var index = 0L; !reader.EndOfStream; index++)
            {
                if (index == limit)
                    return proof;
                using var document = ReadRow(reader, MaximumProofRowBytes);
                if (document?.RootElement is not { } row || !ReadProofRow(row, proof))
                    return proof;
            }
            proof.Readable = true;
            return proof;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool ReadProofRow(JsonElement row, OwnershipProof proof)
    {
        if (PropertyCount(row) != 1)
            return false;
        if (ReadText(row, "verifiedClosedArtifactRef") is { } reference && Ipc.AgentCleanupRequest.ValidArtifactRefs([reference]))
            proof.Closed.Add(reference);
        else if (row.TryGetProperty("cleanupInterrupted", out var interruption) && interruption.ValueKind == JsonValueKind.Object)
            proof.Interruptions.Add(JsonNode.Parse(interruption.GetRawText()));
        else if (ReadText(row, "mutatingOwnedDocument") is { } mutation)
            proof.Mutating.Add((JsonNode?)JsonValue.Create(mutation));
        else if (ReadText(row, "savedOwnedDocument") is { } save)
            proof.Saved.Add((JsonNode?)JsonValue.Create(save));
        else
            return false;
        return true;
    }

    private static (long TotalMs, JsonArray Stages)? ReadGuard(string directory, JobId job)
    {
        try
        {
            using var stream = new FileStream(GuardPath(directory, job), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            using var first = ReadRow(reader);
            if (first?.RootElement is not { } header || PropertyCount(header) != 2 ||
                !header.TryGetProperty("computeAllowanceTotalMs", out var allowance) || allowance.ValueKind != JsonValueKind.Number ||
                !allowance.TryGetInt64(out var totalMs) || totalMs <= 0 ||
                !header.TryGetProperty("guardStageLimit", out var limitValue) || limitValue.ValueKind != JsonValueKind.Number ||
                !limitValue.TryGetInt32(out var limit) || limit <= 0 ||
                stream.Length > (3L * limit + 1) * MaximumGuardRowBytes)
                return null;

            var stages = new JsonArray();
            for (var index = 0L; index < 3L * limit; index++)
            {
                using var document = ReadRow(reader);
                if (document?.RootElement is not { } row || !AddGuardStageRow(row, PropertyCount(row), stages, limit))
                    break;
            }
            return (totalMs, stages);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonObject? ReadDiagnostics(string resultsDirectory, JobId job, out string[] verifiedClosedArtifacts)
    {
        verifiedClosedArtifacts = [];
        try
        {
            using var stream = new FileStream(JournalPath(resultsDirectory, job), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumFileBytes)
                return null;
            using var reader = new StreamReader(stream);
            using var first = ReadRow(reader);
            if (first?.RootElement is not { } header || PropertyCount(header) != 1)
                return null;
            var staged = header.TryGetProperty("computeAllowanceTotalMs", out var deadline);
            if ((!staged && !header.TryGetProperty("computeDeadlineMs", out deadline)) || deadline.ValueKind != JsonValueKind.Number ||
                !deadline.TryGetInt64(out var computeDeadlineMs) || computeDeadlineMs <= 0)
                return null;

            var entries = new JsonArray();
            var captures = new JsonObject();
            var interruptions = new JsonArray();
            var mutating = new JsonArray();
            var saved = new JsonArray();
            var active = new SortedDictionary<int, string>();
            var latestStart = 0;
            var verified = new HashSet<string>(StringComparer.Ordinal);
            var result = new JsonObject
            {
                [staged ? "computeAllowanceTotalMs" : "computeDeadlineMs"] = computeDeadlineMs,
                ["entries"] = entries,
                ["complete"] = false,
            };
            var guardStages = new JsonArray();
            if (staged)
                result["guardStages"] = guardStages;
            for (var index = 0; index <= MaximumRows; ++index)
            {
                using var document = ReadRow(reader);
                if (document?.RootElement is not { } row)
                    break;
                var count = PropertyCount(row);
                if (count == 2 && row.TryGetProperty("complete", out var marker) && marker.ValueKind == JsonValueKind.True &&
                    ReadDuration(row, "journalWriteMs", out var writeMs))
                {
                    result["complete"] = true;
                    result["journalWriteMs"] = writeMs;
                    break;
                }
                if (index == MaximumRows)
                    break;
                if (count is 2 or 3 && ReadText(row, "callSite") is { } callSite &&
                    ReadDuration(row, "milliseconds", out var milliseconds))
                {
                    if (count == 3)
                    {
                        if (!ReadSequence(row, out var finishedSequence) ||
                            !active.TryGetValue(finishedSequence, out var startedCallSite) || startedCallSite != callSite)
                            break;
                        active.Remove(finishedSequence);
                    }
                    entries.Add((JsonNode)new JsonObject { ["callSite"] = callSite, ["milliseconds"] = milliseconds });
                }
                else if (count == 2 && ReadText(row, "startedCallSite") is { } started &&
                    ReadSequence(row, out var sequence) && sequence > latestStart)
                {
                    latestStart = sequence;
                    active.Add(sequence, started);
                }
                else if (staged && AddGuardStageRow(row, count, guardStages))
                {
                    continue;
                }
                else if (count == 2 && row.TryGetProperty("ownedCapture", out var capture) && capture.ValueKind == JsonValueKind.Object &&
                    ReadText(capture, "artifactRef") is { } capturedRef && Ipc.AgentCleanupRequest.ValidArtifactRefs([capturedRef]) &&
                    ReadCaptureCost(row, out var captureMs))
                    captures[capturedRef] = new JsonObject
                    {
                        ["artifact"] = JsonNode.Parse(capture.GetRawText()),
                        ["milliseconds"] = captureMs is { } measured ? JsonValue.Create(measured) : null,
                    };
                else if (count == 1 && ReadText(row, "verifiedClosedArtifactRef") is { } reference &&
                    Ipc.AgentCleanupRequest.ValidArtifactRefs([reference]))
                    verified.Add(reference);
                else if (count == 1 && row.TryGetProperty("cleanupInterrupted", out var interruption) &&
                    interruption.ValueKind == JsonValueKind.Object)
                    interruptions.Add(JsonNode.Parse(interruption.GetRawText()));
                else if (count == 1 && ReadText(row, "mutatingOwnedDocument") is { } mutation)
                    mutating.Add((JsonNode?)JsonValue.Create(mutation));
                else if (count == 1 && ReadText(row, "savedOwnedDocument") is { } save)
                    saved.Add((JsonNode?)JsonValue.Create(save));
                else
                    break;
            }
            if (interruptions.Count > 0)
                result["cleanupInterruptedArtifacts"] = interruptions;
            if (mutating.Count > 0)
                result["mutatingOwnedDocuments"] = mutating;
            if (saved.Count > 0)
                result["savedOwnedDocuments"] = saved;
            if (captures.Count > 0)
                result["ownedCaptures"] = captures;
            if (active.Count > 0)
                result["inProgress"] = new JsonArray([.. active.Values.Select(callSite => (JsonNode?)JsonValue.Create(callSite))]);
            verifiedClosedArtifacts = [.. verified];
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool AddGuardStageRow(JsonElement row, int count, JsonArray stages, int stageLimit = int.MaxValue)
    {
        if (count is 2 or 3 && GuardSequence(row, "guardStageStart", out var start) &&
            stages.Count < stageLimit && start == stages.Count + 1 && ReadText(row, "stage") is { } name)
        {
            var member = ReadText(row, "memberRef");
            if ((count == 3 && member is null) || !Ipc.OwnedStagePlan.ValidKey(member, name))
                return false;
            var entry = new JsonObject { ["sequence"] = start, ["stage"] = name };
            if (member is not null)
                entry["memberRef"] = member;
            stages.Add((JsonNode)entry);
            return true;
        }
        if (count == 2 && GuardSequence(row, "guardStageAllowance", out var acknowledge) &&
            acknowledge <= stages.Count && row.TryGetProperty("allowanceMs", out var allowance) &&
            allowance.ValueKind == JsonValueKind.Number && allowance.TryGetInt32(out var limit) && limit is > 0 and <= Ipc.OwnedStagePlan.CeilingMs &&
            stages[acknowledge - 1] is JsonObject acknowledged && !acknowledged.ContainsKey("allowanceMs"))
        {
            acknowledged["allowanceMs"] = limit;
            return true;
        }
        if (count is 2 or 3 && GuardSequence(row, "guardStageEnd", out var end) && end <= stages.Count &&
            ReadDuration(row, "milliseconds", out var elapsed) && stages[end - 1] is JsonObject ended &&
            ended.ContainsKey("allowanceMs") && !ended.ContainsKey("milliseconds"))
        {
            if (count == 3)
            {
                if (!ReadDuration(row, "computeMilliseconds", out var compute))
                    return false;
                ended["computeMilliseconds"] = compute;
            }
            ended["milliseconds"] = elapsed;
            return true;
        }
        return false;
    }

    private static bool GuardSequence(JsonElement row, string property, out int sequence)
    {
        sequence = 0;
        return row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out sequence) && sequence > 0;
    }

    private static int PropertyCount(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object ? row.EnumerateObject().Count() : 0;

    private static string? ReadText(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        try { return value.GetString() is { Length: > 0 and <= 512 } text ? text : null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool ReadSequence(JsonElement row, out int sequence)
    {
        sequence = 0;
        return row.TryGetProperty("sequence", out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out sequence) && sequence > 0;
    }

    private static bool ReadCaptureCost(JsonElement row, out double? cost)
    {
        cost = null;
        if (!row.TryGetProperty("captureMilliseconds", out var value))
            return false;
        if (value.ValueKind == JsonValueKind.Null)
            return true;
        if (!ReadDuration(row, "captureMilliseconds", out var milliseconds))
            return false;
        cost = milliseconds;
        return true;
    }

    private static bool ReadDuration(JsonElement row, string name, out double milliseconds)
    {
        milliseconds = 0;
        return row.TryGetProperty(name, out var duration) && duration.ValueKind == JsonValueKind.Number &&
            duration.TryGetDouble(out milliseconds) && double.IsFinite(milliseconds) && milliseconds >= 0;
    }

    private static JsonDocument? ReadRow(StreamReader reader, int maxLength = 4096)
    {
        if (reader.ReadLine() is not { Length: > 0 } line || line.Length > maxLength)
            return null;
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; }
    }

    // Use the existing result retention policy, with a suffix that cannot collide with a job result.
    private static string OwnershipPath(string directory, JobId job) => Path.Combine(directory, job.Value + "-owned-inventory.json");

    private static string GenerationOwnershipPath(string directory, string generation) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(generation))) + "-owned-generation.json");

    private static string ProofPath(string directory, JobId job) => Path.Combine(directory, job.Value + "-owned-proof.json");

    private static string GuardPath(string directory, JobId job) => Path.Combine(directory, job.Value + "-owned-guard.json");

    private static string JournalPath(string directory, JobId job) => Path.Combine(directory, job.Value + "-cleanup-timings.json");
}
