using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Safety;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Jobs;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;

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
        var result = new JsonObject { ["session"] = AgentSession.SessionRef(SessionId), ["client"] = Client };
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

    /// <summary>The public tool of the holding change, when known.</summary>
    public string? Tool { get; init; }

    internal static HeldWrite From(ChangeRecord change) => new(change.Owner.SessionId, change.Owner.Client,
        change.Id, ChangeHistory.StageName(change.Stage), change.Started, change.Owner.Service)
    {
        StageSince = change.Stages[^1].At,
        Tool = change.Tool,
    };

    public JsonObject ToJson()
    {
        var result = new JsonObject
        {
            ["agent"] = Agent,
            ["changeId"] = ChangeId,
            ["stage"] = Stage,
            ["since"] = Since,
        };
        // A service change runs under the service's own session: name its initiator through service instead.
        if (Service is null)
            result["session"] = AgentSession.SessionRef(Session);
        else
            result["service"] = Service.ToJson();
        if (Tool is not null)
            result["tool"] = Tool;
        return result;
    }
}

internal sealed record ChangeRequestBinding(string CallerSid, string Key, string Sha256);

/// <summary>
/// A relaxed rule recorded on a change (SPEC/11 §9 item 1): the worker's <see cref="SafetyWaiver"/> with its class from the rule
/// registry, where it was found and how the mode decided it. Made only by <see cref="From"/>; stage S1 records none.
/// </summary>
/// <param name="RuleId">The rule's registry id.</param>
/// <param name="Class">Its class from the registry: proof, scope or backup.</param>
/// <param name="Targets">What it was waived for.</param>
/// <param name="Message">The specific refusal it replaced.</param>
/// <param name="FoundAt"><c>preflight</c> or <c>act</c>.</param>
/// <param name="Decision"><c>asked</c>, <c>auto</c> or <c>allowance</c>.</param>
/// <param name="CarriedFrom">
/// For an act waiver an earlier change met and this one carried into its preflight with <c>priorChangeId</c> (SPEC/11 §2.3 item 4):
/// that change's id. Its <see cref="FoundAt"/> is <c>act</c>. Null otherwise.
/// </param>
internal sealed record ChangeWaiver(string RuleId, string Class, IReadOnlyList<string> Targets, string Message, string FoundAt, string Decision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CarriedFrom = null)
{
    public const string DecisionAsked = "asked";
    public const string DecisionAuto = "auto";
    public const string DecisionAllowance = "allowance";

    /// <summary>The record of a worker's waiver.</summary>
    /// <param name="waiver">The waiver as the worker reported it.</param>
    /// <param name="foundAt">Whether the preflight or the act found it.</param>
    /// <param name="decision"><see cref="DecisionAsked"/>, <see cref="DecisionAuto"/> or <see cref="DecisionAllowance"/>.</param>
    /// <returns>The record.</returns>
    /// <param name="carriedFrom">The earlier change an act waiver was carried from, or null.</param>
    public static ChangeWaiver From(SafetyWaiver waiver, RuleDiscovery foundAt, string decision, string? carriedFrom = null)
    {
        ArgumentNullException.ThrowIfNull(waiver);
        if (decision is not (DecisionAsked or DecisionAuto or DecisionAllowance))
            throw new ArgumentOutOfRangeException(nameof(decision), decision, "Not a waiver decision.");
        return new(waiver.RuleId, SafetyRules.Find(waiver.RuleId)?.Class.ToWire() ?? SafetyRules.Unclassified, [.. waiver.Targets],
            waiver.Message, foundAt == RuleDiscovery.Act ? "act" : "preflight", decision, carriedFrom);
    }
}

/// <summary>
/// Under which safety policy a change ran (SPEC/11 §9 item 1): the mode frozen at admission, how its approval was settled,
/// the rules it waived and the recovery and verification it had. Written at admission and updated at each stage.
/// </summary>
/// <param name="Mode">The mode frozen at admission: <c>guarded</c>, <c>ask</c> or <c>auto</c>.</param>
/// <param name="Consent">
/// Null until the plan is bound for backup; then <c>user</c> (confirmed in the tray), <c>not-required</c> (the plan needed no
/// confirmation), and from later stages <c>mode-skipped</c> or <c>allowance</c>. It stays null for a change that never got
/// that far (refused, declined, expired).
/// </param>
/// <param name="Waivers">The relaxed rules.</param>
/// <param name="RecoveryLevel">
/// The recovery the change has, in the SPEC/11 §6.5 vocabulary: the weaker level a waived backup rule left, or else
/// <c>verified-checkpoint</c> for a route's verified backup (<see cref="RecoveryLevels.FromGuarantee"/>). Null before the plan is
/// bound and for a plan without a guarantee until the change records its level.
/// </param>
/// <param name="VerificationLevel"><c>full</c> once the plan is bound, or <c>reduced</c> when a waiver skipped a comparison.</param>
internal sealed record ChangePolicy(string Mode, string? Consent, ChangeWaiver[] Waivers, string? RecoveryLevel, string? VerificationLevel)
{
    public const string ConsentUser = "user";
    public const string ConsentNotRequired = "not-required";
    public const string ConsentModeSkipped = "mode-skipped";
    public const string ConsentAllowance = "allowance";
    public const string VerificationFull = "full";

    /// <summary>The policy of a change just admitted under a mode.</summary>
    /// <param name="mode">The frozen mode.</param>
    /// <returns>The policy.</returns>
    public static ChangePolicy Admitted(SafetyMode mode) => new(SafetyModeText.ToWire(mode), null, [], null, null);

    /// <summary>The policy once the exact plan is bound for backup, after a tray confirmation or without one.</summary>
    /// <param name="confirmed">Whether the user confirmed the plan in the tray.</param>
    /// <param name="recoveryGuarantee">The plan's recovery guarantee, recorded as the recovery level unless a waived backup rule set one.</param>
    /// <returns>The policy.</returns>
    public ChangePolicy Bound(bool confirmed, string? recoveryGuarantee) => Bound(confirmed ? ConsentUser : ConsentNotRequired, recoveryGuarantee);

    /// <summary>The policy once the exact plan is bound for backup, with how its approval was settled.</summary>
    /// <param name="consent"><see cref="ConsentUser"/>, <see cref="ConsentNotRequired"/>, <see cref="ConsentModeSkipped"/> or <see cref="ConsentAllowance"/>.</param>
    /// <param name="recoveryGuarantee">The plan's recovery guarantee, recorded as the recovery level unless a waived backup rule set one.</param>
    /// <returns>The policy.</returns>
    /// <param name="verificationLevel">The plan's declared verification level (SPEC/11 §6.5), or null for full.</param>
    public ChangePolicy Bound(string consent, string? recoveryGuarantee, string? verificationLevel = null) => this with
    {
        Consent = Consent ?? consent,
        // One vocabulary (SPEC/11 §6.5): a guarantee that is not itself a level records the route's verified checkpoint.
        RecoveryLevel = RecoveryLevel ?? RecoveryLevels.FromGuarantee(recoveryGuarantee),
        VerificationLevel = VerificationLevel ?? verificationLevel ?? VerificationFull,
    };

    public JsonObject ToJson() => (JsonObject)JsonSerializer.SerializeToNode(this, JsonSerializerOptions.Web)!;
}

internal sealed record ChangeRecord(
    string Id, ChangeOwner Owner, ChangeInstance Instance, string Tool, string Summary,
    DateTimeOffset Started, JsonElement Request, ChangeStep[] Stages, string? Outcome = null,
    bool UndoAvailable = false, JsonObject? Report = null, ErrorCode? ReportError = null, JsonElement? Approval = null,
    JsonObject? Interruption = null, JsonObject? Recovery = null, ChangeRequestBinding? RequestBinding = null,
    string? QueueSlot = null, QueueJobReceipt[]? QueueJobs = null, RevisionDisclosure? Qualification = null,
    JsonObject? OwnedArtifactReconciliation = null, ChangeRequestBinding? ReleasedRequestBinding = null, ChangePolicy? Policy = null,
    DateTimeOffset? FloorBreachesShown = null)
{
    /// <summary>How many floor breaches the change's report names (SPEC/11 §7.4); 0 for any other change.</summary>
    [JsonIgnore]
    internal int FloorBreachCount => Report?["floorBreached"] is JsonArray breaches ? breaches.Count : 0;

    [JsonIgnore]
    public ChangeStage Stage => Stages[^1].Stage;

    /// <summary>The safety mode frozen at admission; Guarded for a record written before safety modes.</summary>
    [JsonIgnore]
    internal SafetyMode FrozenMode => SafetyModeText.Parse(Policy?.Mode) ?? SafetyMode.Guarded;

    /// <summary>
    /// Whether this change still owns its request key (SPEC/11 §5.3): while it runs, and after it dispatched its act, so
    /// acknowledgement-loss recovery replays it. A change that ended without dispatching its act (refused at preflight,
    /// declined, expired or cancelled first) releases the key, and a later request with it is admitted fresh. Finish moves a
    /// released binding to <see cref="ReleasedRequestBinding"/>, so no two records ever share a <see cref="RequestBinding"/>:
    /// an older bridge, which refuses duplicates, still loads the history. The stage test keeps covering records an earlier
    /// build finished before that move.
    /// </summary>
    [JsonIgnore]
    internal bool HoldsRequestKey => RequestBinding is not null && (Stage != ChangeStage.Done || Stages.Any(step => step.Stage == ChangeStage.Acting));

    [JsonIgnore]
    internal JsonElement? Extension =>
        Request.TryGetProperty("extension", out var extension) && extension.ValueKind == JsonValueKind.Object ? extension : null;

    public ToolResult ToResult()
    {
        var result = ToResultBody();
        // A finished report holds the policy as it was at the end (ChangeHistory.Finish).
        if (Report is null)
            result = WithPolicy(result);
        if (Report is null && OwnedArtifactReconciliation is { } reconciliation)
            result = result.WithField("ownedArtifactReconciliation", reconciliation.DeepClone());
        if (Report is null && Qualification is { } qualification)
            result = result.WithField("qualification", JsonSerializer.SerializeToNode(qualification, JsonSerializerOptions.Web)!);
        if (Extension is { } extension)
        {
            result = result.Edit(body =>
            {
                body["extension"] = JobResults.DescribeExtension(extension);
                body["jobHash"] = extension.GetProperty("jobHash").GetString();
            });
        }
        return WithQueueReceipt(result);
    }

    // SPEC/11 §9 item 2: the policy, and waived: true when a rule was waived. Records written before safety modes have none;
    // they ran under what Guarded is now.
    internal ToolResult WithPolicy(ToolResult result)
    {
        if (Policy is not { } policy)
            return result;
        result = result.WithField("policy", policy.ToJson());
        return policy.Waivers.Length > 0 ? result.WithField("waived", JsonValue.Create(true)!) : result;
    }

    internal ToolResult WithQueueReceipt(ToolResult result)
        => QueueSlot is null ? result : result.WithField(QueueJobReceipt.Field, QueueJobReceipt.ForChange(
            Id, QueueSlot, QueueJobs ?? [], Outcome is "ok" ? "succeeded" : Outcome ?? "pending"));

    private ToolResult ToResultBody()
    {
        if (Report is { } report)
            return ToolResult.FromPersisted(report, ReportError);
        var stage = ChangeHistory.StageName(Stage);
        var summary = Stage == ChangeStage.Confirming ? $"Change {Id} is waiting for confirmation in SW-Agent." :
            $"Change {Id} is at {stage}.";
        var result = ToolResult.Success(summary, ("pending", true), ("id", Id), ("stage", stage));
        if (Request.TryGetProperty("original", out var original) && original.ValueKind == JsonValueKind.Object &&
            original.TryGetProperty("writeContract", out var contract) && contract.ValueKind == JsonValueKind.String &&
            contract.GetString() == AgentWriteArguments.Contract)
        {
            result = result.WithField("writeContract", JsonValue.Create(AgentWriteArguments.Contract)!)
                .WithField("recoveryPolicy", JsonValue.Create(original.GetProperty("recoveryPolicy").GetString())!)
                .WithField("actDispatched", JsonValue.Create(Stages.Any(step => step.Stage == ChangeStage.Acting))!);
            if (Approval is { } approval && approval.TryGetProperty("plan", out var plan))
            {
                if (plan.TryGetProperty("recoveryGuarantee", out var guarantee) && guarantee.ValueKind == JsonValueKind.String)
                    result = result.WithField("plannedRecoveryGuarantee", JsonValue.Create(guarantee.GetString())!);
                if (plan.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.String)
                    result = result.WithField("route", JsonValue.Create(route.GetString())!);
                if (plan.TryGetProperty("requiresApproval", out var needsApproval) && needsApproval.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    result = result.WithField("requiresApproval", JsonValue.Create(needsApproval.GetBoolean())!);
            }
        }
        if (Interruption is { } interruption)
            result = result.WithField("interruption", interruption.DeepClone());
        return Recovery is { } recovery ? result.WithField("recovery", recovery.DeepClone()) : result;
    }
}

/// <summary>Bridge-only history. The bridge is the single writer for its data root.</summary>
/// <param name="directory">The records' folder.</param>
/// <param name="time">The clock.</param>
/// <param name="cut">Bounds the reports a record keeps (its final report, interruption and recovery evidence) to the result cap:
/// bulk goes to the pruned results folder, named by <c>fullResultPath</c> (issue #18). Null keeps them whole.</param>
/// <param name="resultsDirectory">The private worker diagnostic journals to attach to completed reports.</param>
internal sealed class ChangeHistory(string directory, TimeProvider time, ResultCut? cut = null, string? resultsDirectory = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    private readonly object _gate = new();
    private TaskCompletionSource _stageChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile HeldWrite? _visibleSlot;
    private bool _slotLoaded;
    private Dictionary<(string Sid, string Key), string>? _requestKeys;
    private readonly Dictionary<string, Dictionary<string, (SlotId Slot, string Stage, Job Job)>> _liveQueueJobs = new(StringComparer.Ordinal);

    public HeldWrite? SlotStatus => _visibleSlot;


    public event Action? StatusChanged;

    /// <summary>Raised with each record once it is finished and written, outside the history's lock (the monitor's counts, SPEC/11 §9 item 4).</summary>
    public event Action<ChangeRecord>? Finished;

    /// <summary>Where a <see cref="Finished"/> handler's failure is logged; the bridge sets it.</summary>
    internal IBridgeLog? Log { get; init; }

    // The record is written by now: a handler that throws must not turn the finished change into a failed Finish.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "Finished handlers are observers; their failure is logged and the finished record stands.")]
    private void RaiseFinished(ChangeRecord record)
    {
        try { Finished?.Invoke(record); }
        catch (Exception error)
        {
            Log?.Event("changes.finishedHandlerFailed", $"{record.Id}: {error.Message}");
        }
    }

    internal static bool IsId(string id) =>
        id.StartsWith("c_", StringComparison.Ordinal) && JobId.TryParse("j_" + id[2..], out _);

    internal static string StageName(ChangeStage stage) => JsonNamingPolicy.SnakeCaseLower.ConvertName(stage.ToString());

    /// <summary>Persist admission before returning its ID. An unfinished record keeps the slot after restart.</summary>
    public bool TryAdmit(ChangeOwner owner, ChangeInstance instance, string tool, string summary,
        JsonElement request, out ChangeRecord record, ChangePolicy policy, string? reservedId = null, ChangeRequestBinding? requestBinding = null,
        SlotId? queueSlot = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        lock (_gate)
        {
            if (Active() is { } active)
            {
                record = active;
                return false;
            }

            if (requestBinding is not null && FindByRequestKey(requestBinding) is not null)
                throw new InvalidOperationException("A change already exists for the request key.");

            var now = time.GetUtcNow();
            var id = reservedId ?? "c_" + JobId.New().Value[2..];
            if (reservedId is not null && Find(reservedId) is not null)
                throw new JsonException("A change already exists with the reserved ID.");
            record = new(id, owner, instance, tool, summary, now, request.Clone(), [new(ChangeStage.Queued, now)],
                RequestBinding: requestBinding, QueueSlot: queueSlot?.Value, Policy: policy);
            Write(record);
            return true;
        }
    }

    internal void TrackQueueJob(string id, SlotId slot, string stage, Job job)
    {
        lock (_gate)
        {
            var current = Read(PathFor(id));
            if (!_liveQueueJobs.TryGetValue(id, out var jobs))
                _liveQueueJobs.Add(id, jobs = new(StringComparer.Ordinal));
            jobs.Add(job.Id.Value, (slot, stage, job));
            try { Write(current with { QueueSlot = slot.Value }); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                jobs.Remove(job.Id.Value);
                if (jobs.Count == 0)
                    _liveQueueJobs.Remove(id);
                throw;
            }
        }
    }

    /// <summary>Look up a request in the authenticated principal's durable key namespace.</summary>
    public ChangeRecord? FindByRequestKey(ChangeRequestBinding binding)
    {
        lock (_gate)
        {
            if (_requestKeys is null)
            {
                var keys = new Dictionary<(string Sid, string Key), string>();
                foreach (var change in Paths().Select(Read))
                    if (change is { HoldsRequestKey: true, RequestBinding: { } saved } && !keys.TryAdd((saved.CallerSid, saved.Key), change.Id))
                        throw new JsonException("Multiple changes hold the same durable request key.");
                _requestKeys = keys;
            }
            if (!_requestKeys.TryGetValue((binding.CallerSid, binding.Key), out var id))
                return null;
            var holder = Read(PathFor(id));
            return holder.HoldsRequestKey ? WithLiveReceipts(holder) : null;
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
        ToolResult? interruption = null, RevisionDisclosure? qualification = null, string? consent = null)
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
            return Write(current with
            {
                // The plan is bound for backup here: confirmed in the tray when the change waited in confirming.
                Policy = next == ChangeStage.Backup
                    ? current.Policy?.Bound(consent ?? (expected == ChangeStage.Confirming ? ChangePolicy.ConsentUser : ChangePolicy.ConsentNotRequired),
                        PlanText(approval ?? current.Approval, "recoveryLevel") ?? PlanText(approval ?? current.Approval, "recoveryGuarantee"),
                        PlanText(approval ?? current.Approval, "verificationLevel"))
                    : current.Policy,
                Approval = approval?.Clone() ?? current.Approval,
                // Binding the exact plan replaces the provisional route disclosure. A qualified
                // plan has no warning, even when the initially inferred route was unqualified.
                Qualification = approval is not null ? qualification : qualification ?? current.Qualification,
                Interruption = interruption is null ? current.Interruption : Bounded(interruption, id + "-interruption").ToJson(),
                Stages = [.. current.Stages, new(next, time.GetUtcNow())],
            });
        }
    }

    /// <summary>
    /// Records waivers on an active change's policy (SPEC/11 §9 item 1), after those it already holds: the plan's preflight
    /// waivers when Auto binds it, the act's waivers when it reports them.
    /// </summary>
    /// <param name="id">The change.</param>
    /// <param name="expected">The stage it must be at.</param>
    /// <param name="waivers">The waivers.</param>
    /// <returns>The updated record.</returns>
    public ChangeRecord RecordWaivers(string id, ChangeStage expected, IReadOnlyList<ChangeWaiver> waivers)
    {
        ArgumentNullException.ThrowIfNull(waivers);
        lock (_gate)
        {
            var current = RequireStage(id, expected);
            if (waivers.Count == 0)
                return current;
            if (current.Policy is not { } policy)
                throw new InvalidOperationException("A change without a safety policy cannot record waivers.");
            return Write(current with { Policy = policy with { Waivers = [.. policy.Waivers, .. waivers] } });
        }
    }

    public ChangeRecord Finish(string id, ChangeStage expected, string outcome, bool undoAvailable, ToolResult report,
        Func<ChangePolicy, ChangePolicy>? policy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        // The record keeps the refusal exactly as the agent sees it, with its rule fields (SPEC/11 §2.2).
        ArgumentNullException.ThrowIfNull(report);
        ChangeRecord updated;
        lock (_gate)
        {
            var current = RequireStage(id, expected);
            // The refusal is worded for the mode the change was admitted with (Guarded for a service change), not the mode now.
            report = SafetyRefusals.Annotate(report, current.FrozenMode, userModeApplies: current.Owner.Service is null);
            var dispatched = current.Stages.Any(step => step.Stage == ChangeStage.Acting);
            var finished = WithLiveReceipts(current with
            {
                Stages = [.. current.Stages, new(ChangeStage.Done, time.GetUtcNow())],
                RequestBinding = dispatched ? current.RequestBinding : null,
                ReleasedRequestBinding = dispatched ? current.ReleasedRequestBinding : current.RequestBinding ?? current.ReleasedRequestBinding,
                Outcome = outcome,
                UndoAvailable = undoAvailable,
                ReportError = report.Error,
                OwnedArtifactReconciliation = null, // the finished report retains this evidence, including in its full spill
                Policy = current.Policy is { } recorded && policy is not null ? policy(recorded) : current.Policy,
            });
            if (current.OwnedArtifactReconciliation is { } reconciliation)
                report = report.WithField("ownedArtifactReconciliation", reconciliation.DeepClone());
            report = finished.WithPolicy(WithOwnedDocumentEvidence(finished, report));
            var whole = ToolResult.FromPersisted(FinalReport(id, outcome, current.Qualification is { } qualification
                ? report.WithField("qualification", JsonSerializer.SerializeToNode(qualification, JsonSerializerOptions.Web)!)
                : report), report.Error);
            finished = finished with { Report = whole.ToJson() };
            // A client reads the report with its queue receipt attached: bound the two together.
            var receipt = finished.ToResult().ToJsonString().Length - whole.ToJsonString().Length;
            updated = Write(finished with { Report = Bounded(whole, WholeReportName(current), Math.Max(receipt, 0)).ToJson() });
            _liveQueueJobs.Remove(id);
        }
        RaiseFinished(updated);
        return updated;
    }

    internal void RecordOwnershipReconciliation(string id, ChangeStage expected, JsonObject reconciliation)
    {
        lock (_gate)
        {
            var current = RequireStage(id, expected);
            Write(current with { OwnedArtifactReconciliation = reconciliation });
        }
    }

    /// <summary>Records when a finished change's floor breaches were shown to its session (SPEC/11 §7.4).</summary>
    internal void RecordFloorBreachesShown(string id, DateTimeOffset at)
    {
        lock (_gate)
        {
            var current = Read(PathFor(id));
            if (current.Stage != ChangeStage.Done)
                throw new InvalidOperationException($"Change {id} is at {current.Stage}, not done.");
            if (current.FloorBreachesShown is null)
                Write(current with { FloorBreachesShown = at });
        }
    }

    public void RecordRecoveryAttempt(string id, ToolResult report)
    {
        lock (_gate)
        {
            var current = RequireStage(id, ChangeStage.RestorePending);
            Write(current with { Recovery = Bounded(report, id + "-recovery").ToJson() });
        }
    }

    // A service change's whole report is named by its service job, whose results file is kept as long as the job's record.
    private static string WholeReportName(ChangeRecord change) => change.Owner.ServiceJobId?.Value ?? change.Id;

    // What a record keeps of a report: within the cap (less room for what is attached when it is read), or whole without a cut.
    private ToolResult Bounded(ToolResult report, string fileName, int reserveCharacters = 0) =>
        cut?.Bound(report, fileName, reserveCharacters) ?? report;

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
            try { return WithLiveReceipts(Read(PathFor(id))); }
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

    /// <summary>
    /// Whether a change admitted after <paramref name="priorId"/> already carried that change's act waivers (SPEC/11 §2.3 item 4):
    /// its frozen request names it as <c>carriedFrom</c>. Change ids sort by time, so only the later records are read.
    /// </summary>
    /// <param name="priorId">The change that stopped before its first write.</param>
    /// <returns>Whether its waivers were carried once already.</returns>
    public bool WasCarried(string priorId)
    {
        lock (_gate)
            return Paths().TakeWhile(path => string.CompareOrdinal(Path.GetFileNameWithoutExtension(path), priorId) > 0)
                .Select(Read).Any(record => record.Request.ValueKind == JsonValueKind.Object &&
                    record.Request.TryGetProperty("carriedFrom", out var from) && from.ValueKind == JsonValueKind.String &&
                    from.GetString() == priorId);
    }

    /// <summary>The prior change a change carried act waivers from (<see cref="WasCarried"/>), or null.</summary>
    /// <param name="record">The change.</param>
    /// <returns>The prior change id.</returns>
    public static string? CarriedFrom(ChangeRecord record) =>
        record.Request.ValueKind == JsonValueKind.Object && record.Request.TryGetProperty("carriedFrom", out var from) &&
        from.ValueKind == JsonValueKind.String ? from.GetString() : null;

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

    // A bound plan's text field: its recovery level (SPEC/11 §6.5), recovery guarantee or verification level.
    private static string? PlanText(JsonElement? approval, string name) =>
        approval is { ValueKind: JsonValueKind.Object } bound && bound.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object &&
        plan.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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
        if (change is { RequestBinding: not null, ReleasedRequestBinding: not null } ||
            new[] { change.RequestBinding, change.ReleasedRequestBinding }.Any(binding => binding is not null &&
                (string.IsNullOrWhiteSpace(binding.CallerSid) || string.IsNullOrWhiteSpace(binding.Key) || binding.Key.Length > 128 ||
                    binding.Sha256 is not { Length: 64 } || !binding.Sha256.All(char.IsAsciiHexDigit))))
            throw new JsonException("Invalid durable request key binding.");
        if (change.Policy is { } policy && (SafetyModeText.Parse(policy.Mode) is null || policy.Waivers is null || policy.Waivers.Any(waiver => waiver is null)))
            throw new JsonException("Invalid safety policy in durable change record.");
        if (change.Report is { } report && (report["ok"] is not JsonValue flag ||
            !flag.TryGetValue<bool>(out var ok) || ok != (change.ReportError is null)))
            throw new JsonException("Invalid durable change report.");
        return change;
    }

    private static bool IsTransientReplacement(Exception error) =>
        error is IOException or UnauthorizedAccessException &&
        unchecked((uint)error.HResult) is 0x80070005 or 0x80070020 or 0x80070021;

    private ChangeRecord WithLiveReceipts(ChangeRecord record)
    {
        if (record.QueueSlot is null)
            return record;
        var jobs = (record.QueueJobs ?? []).ToDictionary(job => job.JobId, StringComparer.Ordinal);
        _liveQueueJobs.TryGetValue(record.Id, out var liveJobs);
        foreach (var receipt in jobs.Values.Where(job => job.Outcome == "pending").ToArray())
            if (liveJobs?.ContainsKey(receipt.JobId) != true)
                jobs[receipt.JobId] = receipt with
                {
                    // A restart may have interrupted the transport before the next ledger write.
                    Outcome = "bridge_restarted",
                    WorkerDispatched = receipt.WorkerDispatched == true ? true : null,
                };
        if (liveJobs is not null)
        {
            var now = time.GetUtcNow();
            foreach (var (slot, stage, job) in liveJobs.Values)
            {
                var receipt = job.Receipt(slot, stage, now);
                jobs[job.Id.Value] = record.Stage == ChangeStage.Done && receipt.Outcome == "pending"
                    ? receipt with { Outcome = "outcome_unavailable" }
                    : receipt;
            }
        }
        return record with { QueueJobs = [.. jobs.Values] };
    }

    internal JsonObject? ReadOwnedCaptures(JobId act)
    {
        if (resultsDirectory is null ||
            CleanupTimingJournal.Read(resultsDirectory, act, out _) is not { } timing ||
            timing["ownedCaptures"] is not JsonObject captures)
            return null;

        // A truncated journal can retain an older measurement and omit its refresh.
        if (timing["complete"]?.GetValue<bool>() != true)
            foreach (var (_, row) in captures)
                if (row is JsonObject capture)
                    capture["milliseconds"] = null;
        return captures;
    }

    internal OwnedDocumentInventory? ReadOwnershipInventory(JobId job) =>
        resultsDirectory is null ? null : CleanupTimingJournal.ReadOwnershipInventory(resultsDirectory, job);

    internal OwnedDocumentInventory[] ReadInstanceOwnershipInventories(InstanceRef instance) =>
        resultsDirectory is null ? [] : CleanupTimingJournal.ReadInstanceOwnershipInventories(resultsDirectory, instance);

    internal OwnedDocumentInventory? ReadGenerationOwnershipInventory(string generation, InstanceRef instance) =>
        resultsDirectory is null ? null : CleanupTimingJournal.ReadGenerationOwnershipInventory(resultsDirectory, generation, instance);

    internal JsonObject? ReadOwnedDocumentJournal(JobId job, out string[] closed)
    {
        closed = [];
        return resultsDirectory is null ? null : CleanupTimingJournal.Read(resultsDirectory, job, out closed);
    }

    private ToolResult WithOwnedDocumentEvidence(ChangeRecord record, ToolResult report)
    {
        if (resultsDirectory is null || record.QueueJobs is null ||
            record.Tool is not (AgentWriteArguments.CleanupTool or SnippetRequest.Tool))
            return report;

        var timings = new JsonObject();
        var interruptions = new List<JsonObject>();
        var verifiedClosed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in record.QueueJobs)
        {
            if (job.ChangeStage is not ("preflight" or "act") ||
                !JobId.TryParse(job.JobId, out var id) ||
                CleanupTimingJournal.Read(resultsDirectory, id, out var observedClosed) is not { } timing)
                continue;
            if (job.HangGuard is { } stage)
                timing["activeGuardStage"] = stage.ToJson();
            timings[job.ChangeStage] = timing;
            if (job.ChangeStage == "act")
            {
                verifiedClosed.UnionWith(observedClosed);
                if (timing["cleanupInterruptedArtifacts"] is JsonArray rows)
                    interruptions.AddRange(rows.OfType<JsonObject>());
                timing.Remove("cleanupInterruptedArtifacts");
            }
        }
        if (timings.Count == 0)
            return record.Tool == AgentWriteArguments.CleanupTool
                ? WithCleanupInterruption(record, report, interruptions, verifiedClosed)
                : report;

        // A worker spill covers the original worker result. Keep that link separately so the
        // change report's own spill can contain this merged evidence.
        report = report.Edit(body =>
        {
            if (body["fullResultPath"] is not JsonValue path || !path.TryGetValue<string>(out var workerPath))
                return;
            var worker = new JsonObject { ["fullResultPath"] = workerPath };
            if (body["truncated"] is { } truncated)
                worker["truncated"] = truncated.DeepClone();
            body["workerResult"] = worker;
            body.Remove("fullResultPath");
            body.Remove("truncated");
        });

        if (record.Tool != AgentWriteArguments.CleanupTool)
            return report.WithField("artifactCaptureTimings", timings);

        report = report.WithField("cleanupTimings", timings);
        return WithCleanupInterruption(record, report, interruptions, verifiedClosed);
    }

    private static ToolResult WithCleanupInterruption(ChangeRecord record, ToolResult report, List<JsonObject> interruptions,
        HashSet<string> verifiedClosed)
    {
        if (report.Ok || record.Approval is not { } approval)
            return report;

        try
        {
            var act = AgentCleanupActRequest.Parse(approval);
            if (act.ChangeId != record.Id || act.Plan.AssemblyEditEvidence is not null)
                return report;
            var artifacts = act.Plan.OrderedArtifacts().ToArray();
            if (report.ToJson()["findings"] is JsonArray findings)
            {
                foreach (var finding in findings.OfType<JsonObject>())
                {
                    var kind = Text(finding, "kind");
                    if (kind == "artifactClosed" && Text(finding, "path") is { } verifiedRef)
                        verifiedClosed.Add(verifiedRef);
                    if (kind != "cleanupInterrupted" || Text(finding, "detail") is not { } detail)
                        continue;
                    try
                    {
                        if (JsonNode.Parse(detail) is JsonObject evidence)
                            interruptions.Add(evidence);
                    }
                    catch (JsonException) { } // A clipped finding is not evidence.
                }
            }
            var interrupted = new JsonArray();
            foreach (var artifact in artifacts.Where(artifact => !verifiedClosed.Contains(artifact.ArtifactRef)))
            {
                var row = interruptions.FirstOrDefault(candidate =>
                    Text(candidate, "artifactRef") == artifact.ArtifactRef &&
                    Text(candidate, "documentRef") == artifact.Document.DocumentRef &&
                    Text(candidate, "reason") is "input-released" or "cooperative-stop" &&
                    Text(candidate, "disposition") is "not-closed" or "close-unconfirmed" &&
                    (Text(candidate, "stage") is { Length: > 0 } || Text(candidate, "lastObservedStage") is { Length: > 0 }) &&
                    candidate["liveOpenVerified"] is JsonValue verified && verified.TryGetValue<bool>(out _));
                if (row is not null)
                    interrupted.Add(row.DeepClone());
            }
            if (interrupted.Count > 0)
                report = report.WithField("cleanupInterruptedArtifacts", interrupted);
            if (!record.Stages.Any(step => step.Stage == ChangeStage.Acting))
                return report;

            var closed = artifacts.Where(artifact => verifiedClosed.Contains(artifact.ArtifactRef))
                .Select(artifact => new { artifact.ArtifactRef, document = artifact.Document, disposition = "closed" }).ToArray();
            return closed.Length == 0 ? report
                : report.WithField("verifiedClosedArtifacts", JsonSerializer.SerializeToNode(closed, JsonSerializerOptions.Web)!);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return report;
        }

        static string? Text(JsonObject row, string key) => row[key] is JsonValue value &&
            value.TryGetValue<string>(out var text) ? text : null;
    }

    /// <summary>
    /// Test hook: called each time a record's replacement was refused by another holder of the file and is retried, before the
    /// wait. Lets a test release its holder exactly then instead of guessing how long the retries take on a busy machine.
    /// </summary>
    internal Action? ReplacementRetried { get; set; }

    private ChangeRecord Write(ChangeRecord record)
    {
        record = WithLiveReceipts(record);
        var path = PathFor(record.Id);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                AtomicFile.Write(path, bytes, flushToDisk: true);
                break;
            }
            catch (Exception error) when (attempt < 5 && IsTransientReplacement(error) && File.Exists(path))
            {
                // An external poller or scanner may briefly hold the old file without delete sharing.
                ReplacementRetried?.Invoke();
                Thread.Sleep(15 << attempt);
            }
        }
        if ((record.RequestBinding ?? record.ReleasedRequestBinding) is { } binding && _requestKeys is not null)
        {
            var key = (binding.CallerSid, binding.Key);
            if (record.HoldsRequestKey)
                _requestKeys[key] = record.Id;
            else if (_requestKeys.TryGetValue(key, out var holder) && holder == record.Id)
                _requestKeys.Remove(key);
        }
        _visibleSlot = record.Stage == ChangeStage.Done ? null : HeldWrite.From(record);
        var previous = _stageChanged;
        _stageChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.SetResult();
        StatusChanged?.Invoke();
        return record;
    }
}
