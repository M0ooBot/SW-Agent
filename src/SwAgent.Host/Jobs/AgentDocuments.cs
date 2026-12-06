using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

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
            witness.Track(app, live.Model, cancel);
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
    /// <param name="documentRef">The document the job edited.</param>
    internal static void AttributeAgentChanges(string documentRef)
    {
        foreach (var witness in _registry?.Artifacts.Values.Where(item => item.Artifact.Document.DocumentRef == documentRef) ?? [])
            witness.AttributeAgentChanges();
    }

    /// <summary>
    /// Adopts artifacts an earlier worker generation recorded for this SolidWorks process (SPEC/11 §6.6 item 2): each one whose
    /// reference this worker does not know and that matches exactly one open, visible, untitled document of its type and title, no
    /// other artifact owns. The adopted witness has no notices and no proof, so a dirty one is closed only after the user confirms.
    /// </summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="inherited">The artifacts as the earlier generation recorded them.</param>
    /// <param name="ownerSessionId">The requesting session, which the bridge checked owns their changes.</param>
    internal static void AdoptInherited(ISldWorks app, IEnumerable<AgentDocumentArtifact> inherited, string? ownerSessionId)
    {
        var inventory = Inventory(app);
        var registry = _registry!;
        foreach (var artifact in inherited)
        {
            if (registry.Artifacts.ContainsKey(artifact.ArtifactRef))
                continue;
            var matches = inventory.Where(document => document is { Path.Length: 0, Visible: true } && document.Type == artifact.Document.Type &&
                string.Equals(document.Title, artifact.Document.Title, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is not [var current] || registry.Artifacts.Values.Any(item => item.Artifact.Document.DocumentRef == current.DocumentRef))
                continue;
            var adopted = artifact with { Document = current };
            registry.Artifacts[adopted.ArtifactRef] = OwnedArtifact.Inherited(adopted, ownerSessionId);
        }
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
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Agent document identities belong to the worker STA.");
        var registry = Attach(app);
        var raw = ComObjects.AsArray(app.GetDocuments());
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

        /// <summary>
        /// Records that the change notices so far came from SW-Agent's own verified job on this document, so a cleanup can tell them
        /// from the user's hand edits (SPEC/11 §6.6 item 2). It changes nothing a Guarded cleanup checks.
        /// </summary>
        internal void AttributeAgentChanges()
        {
            if (_notices is { Observation.Overflowed: false } notices)
                _attributedEpoch = notices.ModelEpoch(_identity);
        }

        /// <summary>
        /// How a cleanup with proof.cleanup-unproven waived handles this artifact (SPEC/11 §6.6): the copy it takes, and the reasons
        /// the user is asked first. It asks when the artifact is dirty and SW-Agent has no change notices for it, its notices show a
        /// change no SW-Agent job made, its content no longer matches the proof without a notice to explain it, or an earlier cleanup
        /// could save no copy. Missing proof alone is not a reason: such an artifact closes after an unverified copy.
        /// </summary>
        /// <param name="dirty">Whether the artifact has unsaved changes.</param>
        /// <returns>The disposition.</returns>
        internal AgentCleanupDisposition WaivedDisposition(bool dirty)
        {
            var reasons = new List<string>();
            if (_notices is null)
                reasons.Add("SW-Agent has no change notices for it (for example after a worker restart), so your own edits cannot be told apart from its work.");
            else if (_notices.Observation.Overflowed)
                reasons.Add("Its change notices exceeded their limit, so your own edits cannot be told apart from SW-Agent's work.");
            else if (_notices.ModelEpoch(_identity) != _attributedEpoch)
                reasons.Add(_attributedEpoch == 0 && _notices.FirstModelNotice(_identity) is { } first
                    ? $"SolidWorks reported a change that no SW-Agent job made (first notice: {NoticeName(first)})."
                    : "SolidWorks reported a change after SW-Agent's last edit of it.");
            else if (_content is not null)
                reasons.Add("Its content no longer matches what SW-Agent recorded, and no change notice explains it.");
            if (CopyFailed)
                reasons.Add("No copy of it could be saved, so its unsaved state cannot be recovered.");
            var copy = CopyFailed ? AgentCleanupDisposition.NoCopy : AgentCleanupDisposition.Unverified;
            return new(artifact.ArtifactRef, copy, (dirty || CopyFailed) && reasons.Count != 0 ? [.. reasons] : null);
        }

        private string? MutationRefusal()
        {
            if (_notices is not { } notices)
                return "SolidWorks change notices were not attached";
            if (notices.ModelEpoch(_identity) != 0)
                return notices.FirstModelNotice(_identity) is { } first
                    ? $"SolidWorks reported a change to the document (first notice: {NoticeName(first)})"
                    : "SolidWorks reported a change to the document";
            return notices.Observation.Overflowed ? "SolidWorks change notices exceeded their retention limit" : null;
        }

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
                _notices = new(app);
                _notices.Track(app, _observed.Model, new(artifact.Document.Path, artifact.Document.Title, _identity),
                    allModelItems: true, preparedSave: (kind, path) =>
                        kind == (int)SolidWorks.Interop.swconst.swFileSaveTypes_e.swFileSaveAsCopy &&
                        PathIdentity.Comparer.Equals(path, Volatile.Read(ref _copyPath)),
                    preparedNativeProperty: (name, configuration) => Volatile.Read(ref _copyPath) is not null &&
                        string.IsNullOrEmpty(configuration) && CopyUnitProperties.Contains(name));
                if (model is PartDoc part)
                {
                    // The cleanup checkpoint's own prerequisites, so an unmet one is reported when ownership is recorded.
                    stage = "The part does not meet the cleanup checkpoint requirements";
                    RequireCheckpointPart(model, artifact.Document);
                    stage = "The body inventory could not be read";
                    _bodyCount = _captureTiming.Time("bodyCount", () => BodyCount(part));
                    stage = "The solid could not be captured for native comparison";
                    _geometry = _bodyCount == 0 ? null :
                        _captureTiming.Time("captureGeometry", () => LiveStepGeometry.Capture(part));
                }
                stage = model is AssemblyDoc ? "The assembly references could not be verified" :
                    "The feature, dimension, property and sketch content could not be verified";
                var content = _captureTiming.Time("readContent", () => model is AssemblyDoc
                    ? AgentAssemblyReferences.Content(model, cancel)
                    : ReadCheckpointContent(model, config, cancel, ownedArtifact: true));
                stage = "The document could not be observed again after capture";
                var after = Observe(app, model);
                _refusal = after != artifact.Document ? StateDrift(artifact.Document, after) :
                    MutationRefusal() is { } mutation ? mutation + " while its originating proof was captured." : null;
                if (_refusal is null)
                    _content = content;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                // Retain the originating identity for inspection even if cleanup evidence is unavailable.
                _content = null;
                _refusal = $"{stage}: {error.Message}";
            }
        }

        internal void RequireUnchanged(ModelDoc2 model, CancellationToken cancel, StageTiming? timing = null,
            bool comparePartGeometry = true, string? checkpointContentSha256 = null, CleanupStageGuard? requireBudget = null)
        {
            using var elapsed = timing?.Measure("requireUnchanged");
            if (CleanupProofRefusal is { } refusal)
                throw Retained($"no originating proof was recorded. {refusal}");
            if (MutationRefusal() is { } before)
                throw Retained(WithPartContentDetail(before + " after its originating proof."));
            if (Mismatch() is { } mismatch)
                throw Retained(mismatch);
            if (MutationRefusal() is { } during)
                throw Retained(during + " during the comparison.");

            string WithPartContentDetail(string reason) =>
                model is PartDoc && DescribeChangedPartContent(model, timing, requireBudget, cancel) is { } detail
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
