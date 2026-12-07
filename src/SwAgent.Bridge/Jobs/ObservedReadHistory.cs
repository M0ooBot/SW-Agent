using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Jobs;

/// <summary>One finished observed read, as <c>sw_changes_list includeReads</c> shows it (SPEC/11 §6.1 item 6, §9 item 3).</summary>
/// <param name="Id">The call id.</param>
/// <param name="SessionId">The session that ran it.</param>
/// <param name="Client">That session's client.</param>
/// <param name="Purpose">The snippet's purpose, cut to a line.</param>
/// <param name="Targets">The declared targets, as written.</param>
/// <param name="Started">When it was submitted.</param>
/// <param name="Finished">When it finished.</param>
/// <param name="Outcome"><c>ok</c>, or the error code.</param>
/// <param name="Mode">The mode it ran under.</param>
/// <param name="Waivers">How many rules it waived.</param>
/// <param name="Findings">How many differences it reported.</param>
/// <param name="Withheld">Whether a save during the read withheld its value (<c>floor.read-saved</c>).</param>
/// <param name="RuleIds">The rules it relaxed, by id, for the monitor's counts (SPEC/11 §9 item 4); null in a record written before S6.</param>
internal sealed record ObservedReadRecord(string Id, string SessionId, string Client, string Purpose, string[] Targets, DateTimeOffset Started,
    DateTimeOffset Finished, string Outcome, string Mode, int Waivers, int Findings, bool Withheld, string[]? RuleIds = null)
{
    /// <summary>The <c>read</c> column.</summary>
    /// <returns>The object.</returns>
    public JsonObject Describe() => new()
    {
        ["verification"] = "observed",
        ["targets"] = new JsonArray([.. Targets.Select(target => (JsonNode?)JsonValue.Create(target))]),
        ["finished"] = Finished,
        ["findings"] = Findings,
        ["withheld"] = Withheld,
    };
}

/// <summary>
/// The recent observed reads (SPEC/11 §6.1 item 6), kept apart from the change history: an observed read is a job, not a change,
/// and holds no write slot. The newest <see cref="MaxRecords"/> are kept in <c>observed-reads.json</c> in the data root, so the list
/// and the monitor's counts survive a restart. A read that ended up verified (<c>verification: "auto"</c>) is not recorded.
/// </summary>
/// <param name="path">The history file.</param>
/// <param name="log">The bridge log.</param>
/// <param name="time">The clock.</param>
internal sealed class ObservedReadHistory(string path, IBridgeLog log, TimeProvider time)
{
    /// <summary>The most reads kept.</summary>
    public const int MaxRecords = 200;

    private const int PurposeLength = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { WriteIndented = true };

    private readonly Lock _gate = new();
    private List<ObservedReadRecord>? _records;

    /// <summary>Raised after a read is recorded.</summary>
    public event Action? Changed;

    /// <summary>Raised after a read that ran is recorded, for the monitor's counts (SPEC/11 §9 item 4); not for one Ask never ran.</summary>
    public event Action<ObservedReadRecord>? Ran;

    /// <summary>
    /// Records <paramref name="job"/> when it finishes, if it ran observed: the bridge sent it as observed, the worker reported it
    /// running observed, or its result says so. A read that ended without a result of its own (<c>sw_lost</c>, a deadline stop) is
    /// recorded too. Returns at once.
    /// </summary>
    /// <param name="job">The read's job.</param>
    /// <param name="session">The session that asked.</param>
    /// <param name="snippet">The request.</param>
    /// <param name="mode">The mode it was admitted under.</param>
    /// <param name="observed">Whether the bridge sent it as observed (rather than <c>auto</c>, which the worker resolves).</param>
    public void Track(Job job, AgentSession session, SnippetRequest snippet, SafetyMode mode, bool observed)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snippet);
        var client = session.DisplayClient;
        _ = Task.Run(async () =>
        {
            while (!job.IsDone)
                await job.ChangedAsync().ConfigureAwait(false);
            if (job.Result is not { } result || !observed && !job.RunsObserved && ResultVerification(result) != "observed")
                return;
            var body = result.ToJson();
            var findings = body["findings"] is JsonArray rows ? rows.Count : 0;
            var waived = body["waivers"] as JsonArray;
            var waivers = waived?.Count ?? 0;
            string[] rules = [.. (waived ?? []).Select(waiver => waiver?["ruleId"]).OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var rule) ? rule : null).OfType<string>().Distinct(StringComparer.Ordinal)];
            var outcome = result.Ok ? "ok" : result.Error?.ToWire() ?? "failed";
            var withheld = body["error"]?["ruleId"]?.GetValueKind() == JsonValueKind.String &&
                body["error"]!["ruleId"]!.GetValue<string>() == SafetyRules.FloorReadSaved;
            var record = new ObservedReadRecord(job.Id.Value, session.SessionId, client, OneLine(snippet.Purpose),
                [.. snippet.Targets.Take(SafetyWaiver.MaxTargets)], job.CreatedAt, job.FinishedAt ?? time.GetUtcNow(), outcome,
                SafetyModeText.ToWire(mode), waivers, findings, withheld, rules);
            Add(record);
            Ran?.Invoke(record);
        });
    }

    /// <summary>
    /// Records an observed read Ask asked about that never ran (SPEC/11 §6.1 item 7, §9 item 3): declined, expired, withdrawn by a
    /// stricter mode or cancelled, under the read id the agent polled.
    /// </summary>
    /// <param name="id">The read id.</param>
    /// <param name="session">The session that asked.</param>
    /// <param name="review">Its review.</param>
    /// <param name="started">When it was asked.</param>
    /// <param name="finished">When it ended.</param>
    /// <param name="outcome"><c>declined</c>, <c>expired</c>, <c>withdrawn</c>, <c>cancelled</c>, <c>unavailable</c> or <c>not_shown</c>.</param>
    public void RecordUnrun(string id, AgentSession session, Safety.OverrideReview review, DateTimeOffset started, DateTimeOffset finished, string outcome)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(review);
        var targets = review.Waivers.SelectMany(waiver => waiver.Targets).Distinct(StringComparer.OrdinalIgnoreCase).Take(SafetyWaiver.MaxTargets);
        Add(new(id, session.SessionId, session.DisplayClient, OneLine(review.Purpose), [.. targets], started, finished, outcome, SafetyModeText.ToWire(SafetyMode.Ask),
            review.Waivers.Length, 0, false));
    }

    /// <summary>The newest reads first.</summary>
    /// <param name="limit">How many.</param>
    /// <returns>The reads.</returns>
    public IReadOnlyList<ObservedReadRecord> Recent(int limit)
    {
        lock (_gate)
            return [.. Load().OrderByDescending(record => record.Started).Take(limit)];
    }

    internal void Add(ObservedReadRecord record)
    {
        lock (_gate)
        {
            var records = Load();
            records.Add(record);
            if (records.Count > MaxRecords)
                records.RemoveRange(0, records.Count - MaxRecords);
            try { Save(records); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log.Event("observedReads.saveFailed", error.Message);
            }
        }
        Changed?.Invoke();
    }

    private static string? ResultVerification(ToolResult result) =>
        result.ToJson()[ReadVerifications.Field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private List<ObservedReadRecord> Load()
    {
        if (_records is not null)
            return _records;
        _records = [];
        try
        {
            if (File.Exists(path))
                _records = JsonSerializer.Deserialize<List<ObservedReadRecord>>(File.ReadAllBytes(path), Json)?
                    .Where(record => record is { Id.Length: > 0, SessionId.Length: > 0 }).TakeLast(MaxRecords).ToList() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable history starts empty and is replaced by the next read; the change history is untouched.
            log.Event("observedReads.loadFailed", error.Message);
        }
        return _records;
    }

    private void Save(List<ObservedReadRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(records, Json));
        File.Move(temporary, path, overwrite: true);
    }

    private static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return line.Length <= PurposeLength ? line : line[..(PurposeLength - 1)] + "…";
    }
}
