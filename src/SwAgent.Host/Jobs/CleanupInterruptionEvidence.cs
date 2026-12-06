using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;

namespace SwAgent.Host.Jobs;

/// <summary>Tracks what this act can prove about each approved artifact when it stops cooperatively.</summary>
internal sealed class CleanupInterruptionEvidence(IEnumerable<AgentDocumentArtifact> artifacts)
{
    private readonly AgentDocumentArtifact[] _artifacts = [.. artifacts];
    private readonly HashSet<string> _closeInvoked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    private HashSet<string> _observedOpen = new(StringComparer.Ordinal);
    private Dictionary<string, CleanupBudgetCheckpoint> _checkpoints = new(StringComparer.Ordinal);
    private string? _checkedStage;

    internal void RecordCheckedStage(string stage) => _checkedStage = stage;

    internal CleanupStageGuard? TrackBudget(CleanupStageGuard? guard, string? context = null) => guard is null ? null : (stage, operation) =>
    {
        try
        {
            guard(stage, operation);
        }
        catch (Exception error) when (error is CleanupStageInterrupted { InputWasReleased: true } or OperationCanceledException)
        {
            RecordCheckedStage(context is null ? stage : context + "." + stage);
            throw;
        }
    };

    internal void ObserveOpen(IEnumerable<AgentDocumentState> documents) =>
        _observedOpen = documents.Where(document => document.Path.Length == 0)
            .Select(document => document.DocumentRef).ToHashSet(StringComparer.Ordinal);

    internal void BeginClose(string artifactRef) => _closeInvoked.Add(artifactRef);

    internal void VerifyClosed(string artifactRef) => _closed.Add(artifactRef);

    internal void VerifyCheckpoints(IEnumerable<CleanupBudgetCheckpoint> checkpoints) =>
        _checkpoints = checkpoints.ToDictionary(checkpoint => checkpoint.ArtifactRef, StringComparer.Ordinal);

    internal IEnumerable<JobFinding> Findings(string callSite, string reason, bool stillHolding)
    {
        // The timing name identifies a particular artifact, but every unclosed approved member needs a disposition.
        foreach (var artifact in _artifacts)
            callSite = callSite.Replace(artifact.ArtifactRef + ".", "", StringComparison.Ordinal);
        foreach (var artifact in _artifacts)
        {
            var reference = artifact.ArtifactRef;
            if (_closed.Contains(reference))
                continue;

            var documentRef = artifact.Document.DocumentRef;
            var invoked = _closeInvoked.Contains(reference);
            var liveOpenVerified = stillHolding && !invoked && _observedOpen.Contains(documentRef);
            yield return new("cleanupInterrupted", reference, JsonSerializer.Serialize(new
            {
                artifactRef = reference,
                documentRef,
                stage = _checkedStage,
                lastObservedStage = _checkedStage is null ? callSite : null,
                reason,
                disposition = invoked ? "close-unconfirmed" : "not-closed",
                liveOpenVerified,
                checkpoint = _checkpoints.GetValueOrDefault(reference),
            }, JsonSerializerOptions.Web));
        }
    }
}
