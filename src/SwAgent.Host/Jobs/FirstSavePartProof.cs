using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>The verified checkpoint and its live baseline, retained on the worker STA until the set ends.</summary>
internal sealed class FirstSavePartProof(AgentFirstSaveSetTarget target, string approvedContent) : IDisposable
{
    private string? _content;
    private LiveStepGeometry? _geometry;
    private int _bodyCount;

    internal AgentDocumentCheckpoint Checkpoint { get; private set; } = null!;
    internal int CheckpointRebasedCurves { get; private set; }

    internal void RequireApproved(AgentDocumentState live, int count, string content, string hash)
    {
        var expected = target.PartEvidence!;
        var mismatches = new List<string>();
        if (live != target.Document)
            mismatches.Add($"live state changed (stamp {target.Document.Stamp} to {live.Stamp}, dirty {target.Document.Dirty} to {live.Dirty})");
        if (live.Title != target.Document.Title)
            mismatches.Add($"title changed from '{target.Document.Title}' to '{live.Title}'");
        if (count != expected.BodyCount)
            mismatches.Add($"body count {expected.BodyCount} at preflight but {count} in the live part");
        if (hash != expected.ContentSha256)
            mismatches.Add("content mismatch: " + AgentDocuments.FirstContentDifference(approvedContent, content, includeSketchName: true));
        if (mismatches.Count != 0)
            throw new IOException(AgentDocuments.LiveMismatchMessage(live.Title, mismatches));
    }

    internal void Retain(AgentDocumentCheckpoint checkpoint, string content, LiveStepGeometry? geometry, int bodyCount,
        int rebased)
    {
        Checkpoint = checkpoint;
        _content = content;
        _geometry = geometry;
        _bodyCount = bodyCount;
        CheckpointRebasedCurves = rebased;
    }

    internal void RefuseChangedContent(string content) => throw new IOException(AgentDocuments.LiveMismatchMessage(target.Document.Title,
        ["content mismatch: " + AgentDocuments.FirstContentDifference(_content!, content, includeSketchName: true)]));

    internal string[] LiveMismatches(ModelDoc2 model, StageTiming timing, CancellationToken cancel)
    {
        if (model is not PartDoc compared || KitReader.ActiveConfigurationOf(model, DocType.Part) != target.Document.Configuration)
            return ["the live part is unavailable in the approved configuration"];

        var differences = new List<string>();
        var count = AgentDocuments.BodyCount(compared);
        if (count != _bodyCount)
            differences.Add($"body count {_bodyCount} at the pre-pass but {count} in the live part");
        else if (_geometry?.Matches(compared, allowBooleanProof: true, timing: timing.At("geometry")) == false)
            differences.Add("native geometry mismatch: the solids did not match in place");

        var content = timing.Time("readContent",
            () => AgentDocuments.ReadCheckpointContent(model, target.Document.Configuration!, cancel, ownedArtifact: true));
        if (content != _content)
            differences.Add("content mismatch: " + AgentDocuments.FirstContentDifference(_content!, content, includeSketchName: true));
        return [.. differences];
    }

    internal AgentDocuments.CopyComparison CompareReopened(ModelDoc2 live, ModelDoc2 copy, StageTiming timing,
        CancellationToken cancel, Action<LiveStepGeometry.CoincidenceObservation>? observeCoincidence = null) =>
        AgentDocuments.CompareCheckpointCopy(live, copy, target.Document, _bodyCount,
            _geometry, _content!, ownedArtifact: true, cancel, timing, observeCoincidence: observeCoincidence);

    public void Dispose() => _geometry?.Dispose();
}

internal sealed class SaveSetRefusedException(string message, Exception? inner = null) : IOException(message, inner);
