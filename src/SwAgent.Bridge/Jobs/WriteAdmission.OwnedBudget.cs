using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Jobs;

internal sealed partial class WriteAdmission
{
    private const int OwnedBudgetCeilingMs = 600_000;
    private const int OwnedBudgetOverheadMs = 30_000;
    private const int LegacyOwnedGuardMs = 120_000;
    private const int OwnedCaptureMultiple = 16;
    private const int MaxIndexedCaptures = 2_048;

    // These records can become stale when a model closes. They only select a time allowance.
    // The worker independently resolves and authorizes every member during preflight and act.
    private readonly Dictionary<string, (AgentDocumentArtifact Artifact, string Owner, double Ms)> _ownedCaptures =
        new(StringComparer.Ordinal);
    private readonly Queue<string> _ownedCaptureOrder = new();
    private (string? Worker, InstanceRef Instance)? _ownedCaptureGeneration;

    internal static int OwnedDocumentBudget(IEnumerable<double?> captureCosts, bool measureOwnedDocuments, bool firstSaveSet = false)
    {
        if (measureOwnedDocuments)
            return 600_000;
        var sum = 0d;
        var missing = false;
        foreach (var cost in captureCosts)
        {
            if (cost is { } milliseconds && double.IsFinite(milliseconds) && milliseconds >= 0)
                sum += milliseconds;
            else
                missing = true;
        }
        if (missing && firstSaveSet)
            return OwnedBudgetCeilingMs;
        var budget = Math.Clamp(OwnedCaptureMultiple * sum + OwnedBudgetOverheadMs,
            missing ? LegacyOwnedGuardMs : OwnedBudgetOverheadMs, OwnedBudgetCeilingMs);
        return (int)Math.Ceiling(budget);
    }

    private void RememberOwnedCaptures(RunningWrite running)
    {
        if (changes.ReadOwnedCaptures(running.Job.Id) is not { } captures)
            return;
        lock (_gate)
        {
            var attachment = slot.Supervisor.Snapshot();
            if (running.WorkerGeneration is not { } generation ||
                attachment.WorkerGeneration != generation || attachment.Attached != running.Instance)
                return;
            UseCaptureGeneration(generation, running.Instance);
            foreach (var (reference, value) in captures)
            {
                if (value is not JsonObject row ||
                    ParseEvidence<AgentDocumentArtifact>(row["artifact"]) is not { Document: { } state } artifact ||
                    artifact.ArtifactRef != reference || artifact.ChangeId != running.Id ||
                    state.Path != "" || string.IsNullOrEmpty(state.DocumentRef) ||
                    row["milliseconds"] is not JsonValue duration || !duration.TryGetValue<double>(out var ms) ||
                    !double.IsFinite(ms) || ms < 0)
                    continue;
                if (!_ownedCaptures.ContainsKey(reference))
                {
                    if (_ownedCaptureOrder.Count == MaxIndexedCaptures)
                        _ownedCaptures.Remove(_ownedCaptureOrder.Dequeue());
                    _ownedCaptureOrder.Enqueue(reference);
                }
                _ownedCaptures[reference] = (artifact, running.Session.SessionId, ms);
            }
        }
    }

    // Called under the admission gate. Ownership cannot survive a worker generation change.
    private void UseCaptureGeneration(string? generation, InstanceRef instance)
    {
        if (_ownedCaptureGeneration is { } current && current == (generation, instance))
            return;
        _ownedCaptures.Clear();
        _ownedCaptureOrder.Clear();
        _ownedCaptureGeneration = (generation, instance);
    }

    private int CleanupBudget(AgentCleanupRequest request, string? generation, bool measure)
    {
        UseCaptureGeneration(generation, request.Instance);
        return OwnedDocumentBudget(request.ArtifactRefs.Select(reference =>
            _ownedCaptures.TryGetValue(reference, out var capture) && capture.Artifact.ChangeId == request.PriorChangeId
                ? (double?)capture.Ms : null), measure);
    }

    private int FirstSaveSetBudget(AgentWriteRequest request, string? generation, bool measure)
    {
        UseCaptureGeneration(generation, request.Instance);
        var eligible = _ownedCaptures.Values.Where(capture => capture.Owner == request.OwnerSessionId)
            .ToDictionary(capture => capture.Artifact.Document.DocumentRef, capture => capture.Ms, StringComparer.Ordinal);
        // A title can move to another live document. Only an exact worker reference prices
        // preflight; after it resolves titles the worker reports the actual current cost.
        return FirstSaveSetPreflightBudget(request.Targets, eligible, measure);
    }

    internal static int FirstSaveSetPreflightBudget(IEnumerable<string> targets, IReadOnlyDictionary<string, double> costs,
        bool measure) => OwnedDocumentBudget(targets.Select(target =>
            target.StartsWith("document:", StringComparison.Ordinal) && costs.TryGetValue(target, out var ms)
                ? (double?)ms : null), measure, firstSaveSet: true);
}
