using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal sealed class AgentDocument(ModelDoc2 model, AgentDocumentState state) : IDisposable
{
    internal ModelDoc2 Model => model;
    internal AgentDocumentState State => state;
    public void Dispose() => ComObjects.Release(model);
}

/// <summary>Worker-local document identity. Matching always requires current open membership.</summary>
internal static partial class AgentDocuments
{
    internal const string ReferencePrefix = "document:";
    internal const string ManualRecovery = "manual-recovery-from-checked-copy";

    [ThreadStatic] private static Registry? _registry;
    [ThreadStatic] private static Action<AgentDocumentArtifact[]>? _publishOwnership;

    // Installed for each job on the same STA as the registry. The callback only writes the private spool.
    internal static void SetOwnershipPublisher(Action<AgentDocumentArtifact[]>? publish) => _publishOwnership = publish;


    internal static AgentDocument Resolve(ISldWorks app, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var candidates = FindOpen(app, (_, reference, model) => target switch
        {
            _ when target.StartsWith(ReferencePrefix, StringComparison.Ordinal) => reference == target,
            _ when target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase) =>
                string.Equals(model.GetTitle(), target[4..], StringComparison.OrdinalIgnoreCase),
            _ => PathIdentity.Comparer.Equals(model.GetPathName(), target),
        });
        OpenDocument? chosen = null;
        try
        {
            if (candidates.Length != 1)
                throw new UnavailableDocumentException(target.StartsWith(ReferencePrefix, StringComparison.Ordinal)
                    ? $"Document reference '{target}' is stale or unavailable on this worker. Inspect the live document again."
                    : $"'{target}' identifies {candidates.Length} live documents. Supply an unambiguous path or doc:<title>.");
            if (!Matches(candidates[0].State, target))
                throw new InconsistentMeasurementException("The SolidWorks document changed while being resolved.");
            chosen = candidates[0];
            return new(chosen.Model, chosen.State);
        }
        finally
        {
            foreach (var candidate in candidates)
                if (!ReferenceEquals(candidate, chosen))
                    ComObjects.Release(candidate.Model);
        }
    }

    internal static AgentDocumentState Observe(ISldWorks app, ModelDoc2 model)
    {
        var wanted = Marshal.GetIUnknownForObject(model);
        try
        {
            var candidates = FindOpen(app, (pointer, _, _) => pointer == wanted);
            try
            {
                return candidates.SingleOrDefault(candidate => candidate.Pointer == wanted)?.State ??
                    throw new UnavailableDocumentException("The exact model is no longer in this SolidWorks instance's open inventory.");
            }
            finally
            {
                foreach (var candidate in candidates)
                    ComObjects.Release(candidate.Model);
            }
        }
        finally { Marshal.Release(wanted); }
    }

    internal static AgentDocumentState[] Inventory(ISldWorks app)
    {
        var candidates = FindOpen(app);
        try { return candidates.Select(candidate => candidate.State).ToArray(); }
        finally
        {
            foreach (var candidate in candidates)
                ComObjects.Release(candidate.Model);
        }
    }

    /// <summary>Every open document with its model, in SolidWorks' order. The caller disposes each one.</summary>
    internal static AgentDocument[] OpenDocuments(ISldWorks app) =>
        [.. FindOpen(app).Select(candidate => new AgentDocument(candidate.Model, candidate.State))];

    /// <summary>
    /// The open documents <paramref name="take"/> accepts, each with its model. A document it refuses costs only what
    /// <paramref name="take"/> itself reads. The caller disposes each one.
    /// </summary>
    internal static AgentDocument[] OpenDocuments(ISldWorks app, Func<string, ModelDoc2, bool> take) =>
        [.. FindOpen(app, (_, reference, model) => take(reference, model))
            .Select(candidate => new AgentDocument(candidate.Model, candidate.State))];

    internal static AgentDocumentArtifact[] OwnershipInventory(ISldWorks app)
    {
        if (_registry?.Artifacts.Count is null or 0)
            return [];
        var untitled = Inventory(app).Where(document => document.Path.Length == 0)
            .ToDictionary(document => document.DocumentRef, StringComparer.Ordinal);
        return [.. _registry!.Artifacts.Values.Select(witness => witness.Artifact)
            .Where(artifact => untitled.ContainsKey(artifact.Document.DocumentRef))
            .Select(artifact => artifact with { Document = untitled[artifact.Document.DocumentRef] })];
    }

    internal static string Own(ISldWorks app, string changeId, AgentDocumentState state,
        Func<bool>? isHolding = null, CancellationToken cancel = default) =>
        Own(app, changeId, state, isHolding, null, cancel);

    internal static string Own(ISldWorks app, string changeId, AgentDocumentState state,
        Func<bool>? isHolding, string? ownerSessionId, CancellationToken cancel = default) =>
        Own(app, changeId, state, isHolding, ownerSessionId, recordOwnership: null, cancel);

    internal static string Own(ISldWorks app, string changeId, AgentDocumentState state,
        Func<bool>? isHolding, string? ownerSessionId, Action<AgentDocumentArtifact>? recordOwnership,
        CancellationToken cancel = default)
    {
        using var phase = JobMeasurements.Phase("ownership");
        using var live = Resolve(app, state.DocumentRef);
        if (live.State != state)
            throw new IOException("The created document no longer has an observed worker identity.");
        var artifacts = _registry!.Artifacts;
        var prior = artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == state.DocumentRef);
        var artifact = NewOrRefreshedArtifact(prior?.Artifact, changeId, state);
        if (prior is not null && ownerSessionId != prior.OwnerSessionId)
            throw new IOException("The artifact belongs to a different owner session.");
        var witness = new OwnedArtifact(artifact, ownerSessionId);
        try
        {
            SessionTrace.Time("act.ownTrack", () => witness.Track(app, live.Model, cancel));
            recordOwnership?.Invoke(artifact);
            cancel.ThrowIfCancellationRequested();
            if (isHolding?.Invoke() == false)
                throw new IOException("SolidWorks input was released before recording artifact ownership.");
            var registry = _registry!;
            PublishOwnership(registry, [.. registry.LastOpenArtifacts.Where(item => item.ArtifactRef != artifact.ArtifactRef), artifact]);
            artifacts[artifact.ArtifactRef] = witness;
        }
        catch
        {
            witness.Dispose();
            throw;
        }
        prior?.Dispose();
        return artifact.ArtifactRef;
    }

    internal static AgentDocumentArtifact NewOrRefreshedArtifact(AgentDocumentArtifact? prior, string changeId,
        AgentDocumentState state)
    {
        if (prior is null)
            return new("artifact:" + Guid.NewGuid().ToString("N"), changeId, state);
        if (prior.ChangeId != changeId || prior.Document.DocumentRef != state.DocumentRef)
            throw new IOException("Artifact ownership belongs to a different change or document.");
        return prior with { Document = state };
    }

    internal static bool Matches(AgentDocumentState document, string target)
    {
        if (target.StartsWith(ReferencePrefix, StringComparison.Ordinal))
            return string.Equals(document.DocumentRef, target, StringComparison.Ordinal);
        if (target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            return string.Equals(document.Title, target[4..], StringComparison.OrdinalIgnoreCase);
        return document.Path.Length != 0 && PathIdentity.Comparer.Equals(document.Path, target);
    }

    /// <summary>
    /// Records that an owned artifact's change notices so far came from a verified SW-Agent job on it (SPEC/11 §6.6 item 2); does
    /// nothing for a document that is not an owned artifact.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="documentRef">The document the job edited.</param>
    /// <param name="markAtStart">The witness's notice count when the job started (<see cref="NoticeMark"/>).</param>
    /// <param name="cancel">Cancels the proof read.</param>
    internal static void AttributeAgentChanges(ISldWorks app, string documentRef, long? markAtStart, CancellationToken cancel)
    {
        if (_registry?.Artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == documentRef) is not { } witness)
            return;
        using var live = Resolve(app, documentRef);
        witness.AttributeAgentChanges(app, live.Model, markAtStart, cancel);
    }

    /// <summary>
    /// The notice count of an owned artifact's witness when an edit job starts, to attribute only that job's notices later (SPEC/11
    /// §6.6 item 2); null for a document that is not an owned artifact or whose notices are incomplete.
    /// </summary>
    /// <param name="documentRef">The document the job edits.</param>
    /// <returns>The mark.</returns>
    internal static long? NoticeMark(string documentRef) =>
        _registry?.Artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == documentRef)?.NoticeMark;

    /// <summary>
    /// The owned artifact witness's copy scope for a document, so the save notice of a copy SW-Agent takes is not read as an edit;
    /// null for a document that is not an owned artifact.
    /// </summary>
    /// <param name="documentRef">The document.</param>
    /// <returns>The scope, or null.</returns>
    internal static Action<string, Action>? ArtifactCopyScope(string documentRef) =>
        _registry?.Artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == documentRef) is { } witness
            ? witness.WithCheckpointCopy : null;

    /// <summary>
    /// Adopts artifacts an earlier worker generation recorded for this SolidWorks process (SPEC/11 §6.6 item 2): each one whose
    /// reference this worker does not know and that matches exactly one open, visible, untitled document of its type and title, no
    /// other artifact owns. The adopted witness has no notices and no proof, so a dirty one is closed only after the user confirms.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="inherited">The artifacts as the earlier generation recorded them.</param>
    /// <param name="ownerSessionId">The requesting session, which the bridge checked owns their changes.</param>
    internal static void AdoptInherited(ISldWorks app, IEnumerable<AgentDocumentArtifact> inherited, string ownerSessionId)
    {
        // The inventory attaches the registry, which a recycled worker has not created yet.
        var inventory = Inventory(app);
        var registry = _registry!;
        foreach (var adopted in MatchInherited(inherited, inventory, registry.Artifacts.Keys,
            registry.Artifacts.Values.Select(item => item.Artifact.Document.DocumentRef)))
            registry.Artifacts[adopted.ArtifactRef] = OwnedArtifact.Inherited(adopted, ownerSessionId);
    }

    /// <summary>
    /// The inherited artifacts a recycled worker adopts (SPEC/11 §6.6 item 2), with their current documents: each unknown reference
    /// whose title and type match exactly one open, visible, untitled document that no known artifact owns and no other inherited
    /// artifact claims. A title two documents share, or two artifacts claim, adopts nothing.
    /// </summary>
    /// <param name="inherited">The artifacts the earlier generation recorded.</param>
    /// <param name="inventory">The open documents.</param>
    /// <param name="knownRefs">The artifact references this worker already has.</param>
    /// <param name="ownedDocuments">The documents this worker's artifacts already own.</param>
    /// <returns>The adopted artifacts.</returns>
    internal static AgentDocumentArtifact[] MatchInherited(IEnumerable<AgentDocumentArtifact> inherited, IReadOnlyList<AgentDocumentState> inventory,
        IEnumerable<string> knownRefs, IEnumerable<string> ownedDocuments)
    {
        var known = knownRefs.ToHashSet(StringComparer.Ordinal);
        var owned = ownedDocuments.ToHashSet(StringComparer.Ordinal);
        var candidates = inherited.Where(artifact => !known.Contains(artifact.ArtifactRef))
            .Select(artifact => (Artifact: artifact, Matches: inventory.Where(document => document is { Path.Length: 0, Visible: true } &&
                document.Type == artifact.Document.Type &&
                string.Equals(document.Title, artifact.Document.Title, StringComparison.OrdinalIgnoreCase)).ToArray()))
            .Where(item => item.Matches is [var current] && !owned.Contains(current.DocumentRef))
            .ToArray();
        var claims = candidates.GroupBy(item => item.Matches[0].DocumentRef, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return [.. candidates.Where(item => claims[item.Matches[0].DocumentRef] == 1)
            .Select(item => item.Artifact with { Document = item.Matches[0] })];
    }

    /// <summary>The specific reason an owned artifact has no originating cleanup proof, or null when it has one.</summary>
    internal static string? CleanupProofRefusal(string artifactRef) =>
        _registry?.Artifacts.GetValueOrDefault(artifactRef)?.CleanupProofRefusal;

    internal static StageTiming.Entry[] ArtifactCaptureTiming(string artifactRef) =>
        _registry?.Artifacts.GetValueOrDefault(artifactRef)?.CaptureTiming ?? [];

    // A trace may end before either native measurement if the originating proof was refused.
    internal static double? MeasuredCaptureMilliseconds(IEnumerable<StageTiming.Entry> captureTiming)
    {
        double? total = null;
        foreach (var sample in captureTiming)
            if (sample.CallSite is "readContent" or "captureGeometry")
                total = (total ?? 0) + sample.Milliseconds;
        return total;
    }

    internal static double? ArtifactCaptureMilliseconds(string artifactRef) =>
        _registry?.Artifacts.GetValueOrDefault(artifactRef)?.CaptureMilliseconds;

    internal static AgentDocumentArtifact? CapturedArtifact(string artifactRef) =>
        _registry?.Artifacts.GetValueOrDefault(artifactRef)?.Artifact;

    /// <summary>The cleanup proof status reported with one ownership record. The last status for a reference is current.</summary>
    internal static JobFinding CleanupProofFinding(string artifactRef, string? refusal, int stamp) => refusal is null
        ? new("artifactCleanupProofRecorded", artifactRef,
            $"The originating proof was recorded at stamp {stamp}. Cleanup still recaptures and compares the checkpoint.")
        : new("artifactCleanupUnproven", artifactRef, refusal);

    /// <summary>Which recorded state moved, with no title, path or configuration name.</summary>
    internal static string StateDrift(AgentDocumentState expected, AgentDocumentState actual)
    {
        var changes = new List<string>();
        if (expected.Stamp != actual.Stamp)
            changes.Add($"update stamp {expected.Stamp} to {actual.Stamp}");
        if (expected.Dirty != actual.Dirty)
            changes.Add($"dirty {expected.Dirty} to {actual.Dirty}");
        if (expected.Configuration != actual.Configuration)
            changes.Add("active configuration");
        if (expected.Title != actual.Title)
            changes.Add("title");
        if (expected.Path != actual.Path)
            changes.Add("path");
        if (expected.Visible != actual.Visible)
            changes.Add($"visible {expected.Visible} to {actual.Visible}");
        if (expected.Type != actual.Type || expected.DocumentRef != actual.DocumentRef)
            changes.Add("document identity or type");
        return changes.Count == 0
            ? "The document state differed after its originating proof was captured."
            : $"The document changed while its originating proof was captured ({string.Join(", ", changes)}).";
    }

    /// <summary>Names a change notice by kind only. Its identity and origin can carry paths or property names.</summary>
    internal static string NoticeName(ReadNotice notice) => notice.Kind switch
    {
        ReadNoticeKind.Modified => "a modification",
        ReadNoticeKind.Content => "a feature, dimension, property, undo or redo change",
        ReadNoticeKind.Configuration => "a configuration change",
        ReadNoticeKind.Save => FormattableString.Invariant($"a save (SolidWorks save type {notice.SaveKind})"),
        ReadNoticeKind.Closed => "a close",
        ReadNoticeKind.Opened => "an open",
        _ => "an unclassified notice",
    };

    internal static bool IsOriginatingDocument(string reference) => _registry?.Artifacts.Values.Any(witness =>
        witness.Artifact.Document.DocumentRef == reference) == true;

    internal static void BindAssemblyInputs(ISldWorks app, string artifactRef, IEnumerable<string> paths)
    {
        var witness = _registry!.Artifacts[artifactRef];
        var inventory = Inventory(app);
        witness.WorkerAssemblyInputs = paths.Select(path => inventory.Single(document =>
            PathIdentity.Comparer.Equals(path, document.Path) && !document.Visible && !document.Dirty)).ToArray();
    }

    internal static void RequireNoForeignFirstSaveOwner(AgentDocumentState document, string? requestingSession)
    {
        var owner = _registry?.Artifacts.Values.SingleOrDefault(item =>
            item.Artifact.Document.DocumentRef == document.DocumentRef)?.OwnerSessionId;
        if (!CanFirstSaveSingle(owner, requestingSession))
            throw new IOException($"Document '{document.Title}' belongs to another first-save owner session.");
    }

    internal static bool CanFirstSaveSingle(string? existingOwner, string? requestingSession) =>
        existingOwner is null || string.Equals(existingOwner, requestingSession, StringComparison.Ordinal);

    internal static AgentDocumentArtifact RequireFirstSaveOwner(ISldWorks app, string documentRef, string ownerSessionId)
    {
        using var live = Resolve(app, documentRef);
        var owner = _registry?.Artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == documentRef);
        if (owner is null || owner.OwnerSessionId != ownerSessionId || live.State.Path.Length != 0 || !live.State.Visible)
            throw new IOException($"Document '{live.State.Title}' is not an open untitled artifact of this owner session.");
        return owner.Artifact;
    }

    internal static Action<string, Action> FirstSaveCheckpointWitness(AgentFirstSaveSetTarget target, string ownerSessionId)
    {
        var witness = _registry?.Artifacts.GetValueOrDefault(target.ArtifactRef);
        if (witness is null || witness.OwnerSessionId != ownerSessionId ||
            witness.Artifact.Document.DocumentRef != target.Document.DocumentRef ||
            witness.Artifact.ChangeId != target.OriginatingChangeId)
            throw new IOException($"The owned first-save witness for '{target.Document.DocumentRef}' is unavailable.");
        return witness.WithCheckpointCopy;
    }

    private static OpenDocument[] FindOpen(ISldWorks app, Func<nint, string, ModelDoc2, bool>? include = null)
    {
        using var reads = JobCommandScope.Reads();
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Agent document identities belong to the worker STA.");
        var registry = Attach(app);
        var raw = ComObjects.AsArray(app.GetDocuments());
        JobMeasurements.SetOpenDocuments(raw.Length);
        var found = new List<OpenDocument>(raw.Length);
        var skipped = new List<ModelDoc2>();
        var seen = new HashSet<nint>();
        try
        {
            foreach (var item in raw)
            {
                if (item is not ModelDoc2 model)
                    throw new IOException("SolidWorks did not expose an exact model for an open document.");
                var pointer = Marshal.GetIUnknownForObject(model);
                try
                {
                    if (!seen.Add(pointer))
                        throw new IOException("SolidWorks returned a duplicate open document identity.");
                    var reference = registry.Documents.For(pointer);
                    if (include?.Invoke(pointer, reference, model) == false)
                    {
                        skipped.Add(model);
                        continue;
                    }
                    var type = model.GetType();
                    var stamp = model.GetUpdateStamp();
                    var config = KitReader.ActiveConfigurationOf(model, DocTypes.FromSolidWorks(type));
                    var state = new AgentDocumentState(reference, model.GetPathName() ?? "", model.GetTitle() ?? "",
                        config, model.GetSaveFlag(), stamp, type, model.Visible);
                    if (stamp != model.GetUpdateStamp())
                        throw new InconsistentMeasurementException("A SolidWorks document changed while being observed.");
                    found.Add(new(pointer, model, state));
                }
                finally { Marshal.Release(pointer); }
            }
        }
        catch
        {
            foreach (var item in raw)
                ComObjects.Release(item);
            throw;
        }
        foreach (var model in skipped)
            ComObjects.Release(model);
        foreach (var reference in registry.Documents.RetireMissing(seen))
        {
            if (registry.Measurements.Remove(reference, out var measurement))
                DisposeMeasurement(measurement);
            foreach (var artifact in registry.Artifacts.Values.Where(artifact => artifact.Artifact.Document.DocumentRef == reference).ToArray())
            {
                registry.Artifacts.Remove(artifact.Artifact.ArtifactRef);
                artifact.Dispose();
            }
        }
        try
        {
            if (registry.Artifacts.Count != 0 || registry.LastOpenArtifacts.Length != 0)
            {
                var observed = found.ToDictionary(item => item.State.DocumentRef, item => item.State, StringComparer.Ordinal);
                var prior = registry.LastOpenArtifacts.ToDictionary(item => item.ArtifactRef, StringComparer.Ordinal);
                var retained = new List<AgentDocumentArtifact>(registry.Artifacts.Count);
                foreach (var witness in registry.Artifacts.Values)
                {
                    var artifact = witness.Artifact;
                    if (observed.TryGetValue(artifact.Document.DocumentRef, out var state))
                    {
                        if (state.Path.Length == 0)
                            retained.Add(artifact with { Document = artifact.Document with { Title = state.Title } });
                    }
                    else if (prior.TryGetValue(artifact.ArtifactRef, out var lastOpen))
                        retained.Add(lastOpen);
                }
                PublishOwnership(registry, [.. retained]);
            }
            return [.. found];
        }
        catch
        {
            foreach (var item in found)
                ComObjects.Release(item.Model);
            throw;
        }
    }

    private static void PublishOwnership(Registry registry, AgentDocumentArtifact[] artifacts)
    {
        if (registry.LastOpenArtifacts.SequenceEqual(artifacts))
            return;
        _publishOwnership?.Invoke(artifacts);
        registry.LastOpenArtifacts = artifacts;
    }

    private static Registry Attach(ISldWorks app)
    {
        var pointer = Marshal.GetIUnknownForObject(app);
        if (_registry is { } registry)
        {
            if (pointer == registry.Application)
            {
                Marshal.Release(pointer);
                return registry;
            }
            foreach (var artifact in registry.Artifacts.Values)
                artifact.Dispose();
            foreach (var measurement in registry.Measurements.Values)
                DisposeMeasurement(measurement);
            registry.Documents.Dispose();
            Marshal.Release(registry.Application);
        }
        return _registry = new Registry(pointer);
    }

    /// <summary>The rules an owned artifact witness applies to its change notices (SPEC/11 §6.6 item 2).</summary>
    internal static class OwnedArtifactRules
    {
        /// <summary>
        /// Whether an edit job's notices may be attributed to SW-Agent (SPEC/11 §6.6 item 2): the notices are complete, and the count
        /// when the job started equals the last attributed count, so no edit came between SW-Agent's last attributed work and the job.
        /// </summary>
        /// <param name="markAtStart">The count when the job started, or null when the notices were missing or incomplete then.</param>
        /// <param name="attributed">The last attributed count.</param>
        /// <param name="markNow">The count now, or null when the notices are missing or incomplete now.</param>
        /// <returns>Whether to attribute.</returns>
        internal static bool ShouldAttribute(long? markAtStart, long attributed, long? markNow) =>
            markAtStart is { } start && markNow is { } now && start == attributed && now >= start;
    }

    /// <summary>How complete an owned artifact's change notices are.</summary>
    internal enum NoticeCoverage { Complete, Incomplete, Missing }

    /// <summary>What a waived cleanup knows about one artifact when it decides whether to ask (SPEC/11 §6.6 item 2).</summary>
    /// <param name="Dirty">Whether the document has unsaved changes.</param>
    /// <param name="Coverage">Whether its change notices are complete, incomplete or missing (for example after a worker restart).</param>
    /// <param name="Gap">Why the notices are incomplete, or null.</param>
    /// <param name="UnattributedNotices">Whether SolidWorks reported changes since SW-Agent's last attributed edit.</param>
    /// <param name="FirstNotice">The first notice, when SW-Agent never attributed one, or null.</param>
    /// <param name="StateDrift">How the update stamp, configuration or save flag changed since SW-Agent last saw it, or null.</param>
    /// <param name="ProofMismatch">Whether the content was compared with SW-Agent's proof and differs.</param>
    /// <param name="CopyFailed">Whether an earlier cleanup could save no copy.</param>
    internal sealed record DispositionEvidence(bool Dirty, NoticeCoverage Coverage, string? Gap, bool UnattributedNotices, string? FirstNotice,
        string? StateDrift, bool ProofMismatch, bool CopyFailed);

    /// <summary>
    /// Why closing a waived artifact could discard work SW-Agent cannot attribute to itself (SPEC/11 §6.6 item 2), or null when
    /// nothing is asked. It asks only for a dirty artifact (or one no copy could be saved of) and when SW-Agent cannot show the
    /// unsaved state is its own: the notices are missing or incomplete, they report a change no attributed SW-Agent job made, the
    /// state drifted with no notice to explain it, or the content no longer matches SW-Agent's proof. Missing proof alone is not a
    /// reason: SW-Agent's own unproven part closes after an unverified copy.
    /// </summary>
    /// <param name="evidence">What the cleanup knows.</param>
    /// <returns>The reasons, or null.</returns>
    internal static string[]? DiscardReasons(DispositionEvidence evidence)
    {
        var reasons = new List<string>();
        switch (evidence.Coverage)
        {
            case NoticeCoverage.Missing:
                reasons.Add("SW-Agent has no change notices for it (for example after a worker restart), so your own edits cannot be told apart from its work.");
                break;
            case NoticeCoverage.Incomplete:
                reasons.Add($"SW-Agent cannot tell your edits from its own: {evidence.Gap ?? "its change notices are incomplete"}.");
                break;
        }
        var noticed = evidence.Coverage == NoticeCoverage.Complete && evidence.UnattributedNotices;
        if (noticed)
            reasons.Add(evidence.FirstNotice is { } first
                ? $"SolidWorks reported a change that no SW-Agent job made (first notice: {first})."
                : "SolidWorks reported a change after SW-Agent's last edit of it.");
        if (!noticed && evidence.StateDrift is { } drift)
            reasons.Add($"Its state changed after SW-Agent last recorded it ({drift}), and no change notice explains it.");
        if (!noticed && evidence.StateDrift is null && evidence.ProofMismatch)
            reasons.Add("Its content no longer matches what SW-Agent recorded, and no change notice explains it.");
        if (evidence.CopyFailed)
            reasons.Add("No copy of it could be saved, so its unsaved state cannot be recovered.");
        return (evidence.Dirty || evidence.CopyFailed) && reasons.Count != 0 ? [.. reasons] : null;
    }

    /// <summary>How a document's update stamp, configuration or save flag changed from a recorded state, or null when none did.</summary>
    /// <param name="recorded">The state SW-Agent recorded.</param>
    /// <param name="observed">The state now.</param>
    /// <returns>The change in words, or null.</returns>
    internal static string? StateDriftOf(AgentDocumentState recorded, AgentDocumentState observed)
    {
        var changes = new List<string>();
        if (recorded.Stamp != observed.Stamp)
            changes.Add(FormattableString.Invariant($"update stamp {recorded.Stamp} to {observed.Stamp}"));
        if (recorded.Configuration != observed.Configuration)
            changes.Add($"configuration '{recorded.Configuration}' to '{observed.Configuration}'");
        if (!recorded.Dirty && observed.Dirty)
            changes.Add("it gained unsaved changes");
        return changes.Count == 0 ? null : string.Join(", ", changes);
    }

    private sealed record OpenDocument(nint Pointer, ModelDoc2 Model, AgentDocumentState State);

    private sealed record Registry(nint Application)
    {
        internal AgentDocumentReferences Documents { get; } = new(
            static pointer => Marshal.AddRef(pointer), static pointer => Marshal.Release(pointer));
        internal Dictionary<string, MeasurementWitness> Measurements { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, OwnedArtifact> Artifacts { get; } = new(StringComparer.Ordinal);
        internal AgentDocumentArtifact[] LastOpenArtifacts { get; set; } = [];
    }

    private sealed class OwnedArtifact(AgentDocumentArtifact artifact, string? ownerSessionId) : IDisposable
    {
        // SaveAs3(Copy | Silent) emits temporary document-unit property notifications.
        // The copy and the unchanged source are compared separately after this authorized call.
        private static readonly HashSet<string> CopyUnitProperties = new(StringComparer.Ordinal)
        {
            "SW_UnitSystem", "SW_UnitsLinear", "SW_UnitsLinearDecimalDisplay", "SW_UnitsLinearDecimalPlaces",
            "SW_UnitsLinearFractionDenominator", "SW_UnitsDualLinear", "SW_UnitsTimeUnits", "SW_UnitsPowerUnits",
            "SW_UnitsEnergyUnits", "SW_UnitsDualLinearDecimalDisplay", "SW_UnitsDualLinearDecimalPlaces",
            "SW_UnitsDualLinearFractionDenominator", "SW_UnitsAngular", "SW_UnitsAngularDecimalPlaces",
            "SW_UnitsMassPropLength", "SW_UnitsMassPropDecimalPlaces", "SW_UnitsMassPropMass", "SW_UnitsMassPropVolume",
            "SW_UnitsTimeDecimalPlaces", "SW_UnitsForce", "SW_UnitsForceDecimalPlaces", "SW_UnitsPowerDecimalPlaces",
            "SW_UnitsEnergyDecimalPlaces", "SW_UnitsDecimalRounding", "SW_UnitsLinearFeetAndInchesFormat",
            "SW_UnitsLinearRoundToNearestFraction", "SW_UnitsDualLinearRoundToNearestFraction",
            "SW_UnitsDualLinearFeetAndInchesFormat",
        };

        private readonly Guid _identity = Guid.NewGuid();
        private ReadSessionNotices? _notices;
        private AgentDocument? _observed;
        private LiveStepGeometry? _geometry;
        private string? _content;
        private string? _refusal;
        private int _bodyCount;
        private string? _copyPath;
        private long _attributedEpoch;
        private AgentDocumentState? _attributedState;
        private readonly StageTiming _captureTiming = new();

        internal AgentDocumentArtifact Artifact => artifact;
        internal StageTiming.Entry[] CaptureTiming => _captureTiming.Snapshot();
        internal double? CaptureMilliseconds => MeasuredCaptureMilliseconds(CaptureTiming);
        internal double CaptureContentMilliseconds => CaptureTiming
            .Where(entry => entry.CallSite == "readContent").Sum(entry => entry.Milliseconds);
        internal string? OwnerSessionId => ownerSessionId;
        internal AgentDocumentState[] WorkerAssemblyInputs { get; set; } = [];

        /// <summary>Why no originating cleanup proof was recorded, or null when it was.</summary>
        internal string? CleanupProofRefusal => _content is null ? _refusal ?? "The originating proof was not captured." : null;

        /// <summary>Whether an earlier cleanup could save no copy of this artifact (SPEC/11 §6.6 item 2).</summary>
        internal bool CopyFailed { get; set; }

        /// <summary>
        /// An artifact an earlier worker generation recorded for this SolidWorks process, adopted by its untitled title and type after
        /// a worker recycle (SPEC/11 §6.6 item 2). It has no change notices and no originating proof.
        /// </summary>
        /// <param name="artifact">The artifact, with the document's current state.</param>
        /// <param name="ownerSessionId">The session that owns its change.</param>
        /// <returns>The witness.</returns>
        internal static OwnedArtifact Inherited(AgentDocumentArtifact artifact, string? ownerSessionId) =>
            new(artifact, ownerSessionId) { _refusal = "The artifact was adopted after a worker restart, so its originating proof and change notices are gone." };

        /// <summary>Whether the change notices are incomplete: past their retention limit, or event delivery failed.</summary>
        private string? NoticeGap => _notices?.Observation switch
        {
            { Overflowed: true } => "its change notices exceeded their limit",
            { Lost: { } lost } => $"its change notices stopped arriving ({(lost.Length > 200 ? lost[..200] + "..." : lost)})",
            _ => null,
        };

        /// <summary>
        /// The witness's model notice count, the mark an edit job takes when it starts, or null when the notices are missing or
        /// incomplete (SPEC/11 §6.6 item 2).
        /// </summary>
        internal long? NoticeMark => _notices is { } notices && NoticeGap is null ? notices.ModelEpoch(_identity) : null;

        /// <summary>
        /// Records that the change notices since the last attribution came from SW-Agent's own verified job on this document, so a
        /// cleanup can tell them from the user's hand edits (SPEC/11 §6.6 item 2). It attributes only when the notice count at the
        /// job's start equals the last attributed count: a hand edit before the job is never laundered into SW-Agent's work. It then
        /// records the document's state and, where the content can be read, a fresh proof, so SW-Agent's own edit is neither a state
        /// drift nor a content mismatch later. It changes nothing a Guarded cleanup checks: any notice still refuses there.
        /// </summary>
        /// <param name="app">SolidWorks.</param>
        /// <param name="model">The document.</param>
        /// <param name="markAtStart">The <see cref="NoticeMark"/> the job took when it started.</param>
        /// <param name="cancel">Cancels the proof read.</param>
        /// <returns>Whether the job's changes were attributed.</returns>
        internal bool AttributeAgentChanges(ISldWorks app, ModelDoc2 model, long? markAtStart, CancellationToken cancel)
        {
            if (_notices is not { } notices || !OwnedArtifactRules.ShouldAttribute(markAtStart, _attributedEpoch, NoticeMark))
                return false;
            var epoch = notices.ModelEpoch(_identity);
            var state = Observe(app, model);
            var proof = state.Configuration is { } configuration ? CaptureProof(model, state, configuration, cancel) : null;
            if (notices.ModelEpoch(_identity) != epoch || NoticeGap is not null || Observe(app, model) != state)
            {
                proof?.Geometry?.Dispose();
                return false;
            }
            _attributedEpoch = epoch;
            _attributedState = state;
            if (proof is { } captured)
            {
                _geometry?.Dispose();
                (_content, _bodyCount, _geometry, _refusal) = (captured.Content, captured.Bodies, captured.Geometry, captured.Refusal);
            }
            return true;
        }

        /// <summary>
        /// How a cleanup with proof.cleanup-unproven waived handles this artifact (SPEC/11 §6.6): the copy it takes, and the reasons
        /// the user is asked first (<see cref="DiscardReasons"/>).
        /// </summary>
        /// <param name="observed">The document's state now.</param>
        /// <param name="proofMismatch">Whether its content was compared with SW-Agent's proof and differs.</param>
        /// <returns>The disposition.</returns>
        internal AgentCleanupDisposition WaivedDisposition(AgentDocumentState observed, bool proofMismatch)
        {
            var notices = _notices;
            var reasons = DiscardReasons(new(
                observed.Dirty,
                notices is null ? NoticeCoverage.Missing : NoticeGap is { } gap ? NoticeCoverage.Incomplete : NoticeCoverage.Complete,
                NoticeGap,
                notices is not null && notices.ModelEpoch(_identity) != _attributedEpoch,
                _attributedState is null && notices?.FirstModelNotice(_identity) is { } first ? NoticeName(first) : null,
                StateDriftOf(_attributedState ?? artifact.Document, observed),
                proofMismatch,
                CopyFailed));
            var copy = CopyFailed ? AgentCleanupDisposition.NoCopy : AgentCleanupDisposition.Unverified;
            return new(artifact.ArtifactRef, copy, reasons);
        }

        /// <summary>Whether this witness holds a proof its cleanup can compare content against.</summary>
        internal bool HasProof => _content is not null;

        /// <summary>
        /// Whether a waived cleanup must compare the content to decide (SPEC/11 §6.6): the witness has a proof, its notices are complete
        /// and attributed, and the state matches what SW-Agent last recorded, so a content difference is the only thing left to find.
        /// </summary>
        /// <param name="observed">The document's state now.</param>
        /// <returns>Whether to compare.</returns>
        internal bool NeedsContentComparison(AgentDocumentState observed) =>
            _content is not null && _notices is { } notices && NoticeGap is null && notices.ModelEpoch(_identity) == _attributedEpoch &&
            StateDriftOf(_attributedState ?? artifact.Document, observed) is null && (Attributed || observed != artifact.Document);

        /// <summary>Marks a <see cref="RequireUnchanged"/> refusal whose content was compared with the proof and differs.</summary>
        internal const string ProofMismatchKey = "swagent.proofMismatch";

        /// <summary>
        /// Whether SW-Agent has attributed a verified job's changes to this artifact (<see cref="AttributeAgentChanges"/>), so the
        /// notices before that point are its own.
        /// </summary>
        internal bool Attributed => _attributedState is not null;

        /// <summary>
        /// Compares the live content with SW-Agent's proof (SPEC/11 §6.6): true when it differs, false when it matches, null when there
        /// is no proof to compare. Reads the content once.
        /// </summary>
        internal bool? ProofDiffers(ModelDoc2 model, StageTiming? timing, CleanupStageGuard? requireBudget, CancellationToken cancel)
        {
            if (_content is null)
                return null;
            try
            {
                switch (model)
                {
                    case AssemblyDoc:
                        return CleanupStageBudget.ReadContent(timing, requireBudget, "readAssemblyContent",
                            () => AgentAssemblyReferences.Content(model, cancel)) != _content;
                    case PartDoc part:
                        return ReadPartContent(model, timing, requireBudget, cancel) != _content ||
                            timing.Time("bodyCount", () => BodyCount(part)) != _bodyCount;
                    default:
                        return true;
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                // Content that can no longer be read is not the content SW-Agent recorded.
                return true;
            }
        }

        private string? MutationRefusal()
        {
            if (_notices is not { } notices)
                return "SolidWorks change notices were not attached";
            if (notices.ModelEpoch(_identity) != 0)
                return notices.FirstModelNotice(_identity) is { } first
                    ? $"SolidWorks reported a change to the document (first notice: {NoticeName(first)})"
                    : "SolidWorks reported a change to the document";
            return notices.Observation switch
            {
                { Overflowed: true } => "SolidWorks change notices exceeded their retention limit",
                { Lost: { } lost } => $"SolidWorks change notices stopped arriving ({lost})",
                _ => null,
            };
        }

        // The cleanup proof of one document: its content, body count and solid, or why they could not be read. Each stage names what
        // it was proving, so a refusal says which evidence was unavailable.
        private ProofCapture CaptureProof(ModelDoc2 model, AgentDocumentState state, string configuration, CancellationToken cancel)
        {
            var stage = "The part does not meet the cleanup checkpoint requirements";
            LiveStepGeometry? geometry = null;
            try
            {
                var bodies = 0;
                if (model is PartDoc part)
                {
                    // The cleanup checkpoint's own prerequisites, so an unmet one is reported when ownership is recorded.
                    RequireCheckpointPart(model, state);
                    stage = "The body inventory could not be read";
                    bodies = _captureTiming.Time("bodyCount", () => BodyCount(part));
                    stage = "The solid could not be captured for native comparison";
                    geometry = bodies == 0 ? null : _captureTiming.Time("captureGeometry", () => LiveStepGeometry.Capture(part));
                }
                stage = model is AssemblyDoc ? "The assembly references could not be verified" :
                    "The feature, dimension, property and sketch content could not be verified";
                var content = _captureTiming.Time("readContent", () => model is AssemblyDoc
                    ? AgentAssemblyReferences.Content(model, cancel)
                    : ReadCheckpointContent(model, configuration, cancel, ownedArtifact: true));
                return new(content, bodies, geometry, null);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                geometry?.Dispose();
                return new(null, 0, null, $"{stage}: {error.Message}");
            }
        }

        private sealed record ProofCapture(string? Content, int Bodies, LiveStepGeometry? Geometry, string? Refusal);

        internal void Track(ISldWorks app, ModelDoc2 model, CancellationToken cancel)
        {
            using var elapsed = _captureTiming.Measure("track");
            if (model is not (PartDoc or AssemblyDoc))
            {
                _refusal = "Cleanup proof covers only parts and assemblies.";
                return;
            }
            if (artifact.Document.Configuration is not { } config)
            {
                _refusal = "SolidWorks did not report the document's active configuration.";
                return;
            }
            // Each stage names what it was proving, so a refusal says which evidence was unavailable.
            var stage = "The exact live document could not be resolved";
            try
            {
                _observed = Resolve(app, artifact.Document.DocumentRef);
                stage = "SolidWorks change notices could not be attached";
                // A long-lived witness needs only its model's notices: no app-wide subscriptions, retained history or part UI observer.
                _notices = new(app, trackSession: false);
                _notices.Track(app, _observed.Model, new(artifact.Document.Path, artifact.Document.Title, _identity),
                    allModelItems: true, trackPartUi: false, preparedSave: (kind, path) =>
                        kind == (int)SolidWorks.Interop.swconst.swFileSaveTypes_e.swFileSaveAsCopy &&
                        PathIdentity.Comparer.Equals(path, Volatile.Read(ref _copyPath)),
                    preparedNativeProperty: (name, configuration) => Volatile.Read(ref _copyPath) is not null &&
                        string.IsNullOrEmpty(configuration) && CopyUnitProperties.Contains(name));
                var proof = CaptureProof(model, artifact.Document, config, cancel);
                (_bodyCount, _geometry) = (proof.Bodies, proof.Geometry);
                if (proof.Refusal is { } unreadable)
                {
                    _refusal = unreadable;
                    return;
                }
                stage = "The document could not be observed again after capture";
                var after = Observe(app, model);
                _refusal = after != artifact.Document ? StateDrift(artifact.Document, after) :
                    MutationRefusal() is { } mutation ? mutation + " while its originating proof was captured." : null;
                if (_refusal is null)
                    _content = proof.Content;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                // Retain the originating identity for inspection even if cleanup evidence is unavailable.
                _content = null;
                _refusal = $"{stage}: {error.Message}";
            }
        }

        internal void RequireUnchanged(ModelDoc2 model, CancellationToken cancel, StageTiming? timing = null,
            bool comparePartGeometry = true, string? checkpointContentSha256 = null, CleanupStageGuard? requireBudget = null,
            bool describeChanges = true)
        {
            using var elapsed = timing?.Measure("requireUnchanged");
            if (CleanupProofRefusal is { } refusal)
                throw Retained($"no originating proof was recorded. {refusal}");
            if (MutationRefusal() is { } before)
                throw Retained(WithPartContentDetail(before + " after its originating proof."));
            if (Mismatch() is { } mismatch)
            {
                var differs = Retained(mismatch);
                differs.Data[ProofMismatchKey] = true;
                throw differs;
            }
            if (MutationRefusal() is { } during)
                throw Retained(during + " during the comparison.");

            // The full content read that names what changed is for a refusal the user reads; a waived cleanup (describeChanges
            // false) decides from the notices and the state instead, and skips it.
            string WithPartContentDetail(string reason) =>
                describeChanges && model is PartDoc && DescribeChangedPartContent(model, timing, requireBudget, cancel) is { } detail
                    ? reason + " " + detail : reason;

            // Read structural evidence before geometry so a changed sketch can be identified even if the part's solid changed.
            string? Mismatch()
            {
                switch (model)
                {
                    case AssemblyDoc:
                        return CleanupStageBudget.ReadContent(timing, requireBudget, "readAssemblyContent",
                            () => AgentAssemblyReferences.Content(model, cancel)) == _content ? null
                            : "its assembly references differ from the originating proof.";
                    case PartDoc part:
                        var content = ReadPartContent(model, timing, requireBudget, cancel);
                        if (content != _content)
                            return PartContentDifference(content);
                        if (checkpointContentSha256 is not null && ContentHash(content) != checkpointContentSha256)
                            return "its content no longer matches the verified checkpoint.";
                        if (timing.Time("bodyCount", () => BodyCount(part)) is var bodies && bodies != _bodyCount)
                            return $"body count mismatch: {bodies} bodies where the originating proof recorded {_bodyCount}.";
                        return comparePartGeometry ? NativeGeometry(part) : null;
                    default:
                        return "the document type has no supported comparison.";
                }
            }

            // Only this proof and its cleanup checkpoint accept a symmetric solid through the native Boolean fallback.
            string? NativeGeometry(PartDoc part)
            {
                try
                {
                    return _geometry?.Matches(part, allowBooleanProof: true, timing: timing?.At("originatingGeometry"), requireBudget: requireBudget) == false
                        ? "native geometry mismatch: the solid no longer occupies the originating native region."
                        : null;
                }
                catch (IOException error)
                {
                    return $"native geometry comparison unavailable: {error.Message}";
                }
            }
        }

        internal string? DescribeChangedPartContent(ModelDoc2 model, StageTiming? timing,
            CleanupStageGuard? requireBudget, CancellationToken cancel)
        {
            if (_content is null)
                return null;
            try
            {
                var content = ReadPartContent(model, timing, requireBudget, cancel);
                return content == _content ? null : PartContentDifference(content);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                return "The changed sketch and feature fields could not be identified. " + error.Message;
            }
        }

        private string ReadPartContent(ModelDoc2 model, StageTiming? timing,
            CleanupStageGuard? requireBudget, CancellationToken cancel) =>
            CleanupStageBudget.ReadContent(timing, requireBudget, "readPartContent",
                () => ReadCheckpointContent(model, artifact.Document.Configuration!, cancel, ownedArtifact: true));

        private string PartContentDifference(string content) =>
            "Document structural content mismatch in " + FirstContentDifference(_content!, content, includeSketchName: true) + ".";

        // This reads the in-memory record, so the final guard itself cannot dispatch a CAD query.
        internal void RequireNoMutationBeforeClose()
        {
            if (MutationRefusal() is { } mutation)
                throw Retained(mutation + " before close.");
        }

        private IOException Retained(string reason) => SafetyRules.Attach(new IOException(CleanupRetainedMessage(artifact,
            artifact.Document.Title, $"The worker could not verify unchanged originating content. {reason}")),
            SafetyRules.ProofCleanupUnproven);

        internal void WithCheckpointCopy(string path, Action save)
        {
            Volatile.Write(ref _copyPath, path);
            try { save(); }
            finally { Volatile.Write(ref _copyPath, null); }
        }

        public void Dispose()
        {
            try { _notices?.Dispose(); }
            catch (Exception error) when (error is COMException or InvalidComObjectException or System.Reflection.TargetInvocationException)
            {
                // The registry has already dropped this closed or detached model.
            }
            finally
            {
                _observed?.Dispose();
                _geometry?.Dispose();
            }
        }
    }
}
