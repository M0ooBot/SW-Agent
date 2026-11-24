using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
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

    internal static string Own(ISldWorks app, string changeId, AgentDocumentState state,
        Func<bool>? isHolding = null, CancellationToken cancel = default)
    {
        using var live = Resolve(app, state.DocumentRef);
        if (live.State != state)
            throw new IOException("The created document no longer has an observed worker identity.");
        var artifacts = _registry!.Artifacts;
        var prior = artifacts.Values.SingleOrDefault(item => item.Artifact.Document.DocumentRef == state.DocumentRef);
        var artifact = NewOrRefreshedArtifact(prior?.Artifact, changeId, state);
        var witness = new OwnedArtifact(artifact);
        try
        {
            witness.Track(app, live.Model, cancel);
            if (isHolding?.Invoke() == false)
                throw new IOException("SolidWorks input was released before recording artifact ownership.");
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

    internal static bool IsOriginatingDocument(string reference) => _registry?.Artifacts.Values.Any(witness =>
        witness.Artifact.Document.DocumentRef == reference) == true;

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
        return [.. found];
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
    }

    private sealed class OwnedArtifact(AgentDocumentArtifact artifact) : IDisposable
    {
        private readonly Guid _identity = Guid.NewGuid();
        private ReadSessionNotices? _notices;
        private LiveStepGeometry? _geometry;
        private string? _content;
        private int _bodyCount;
        private string? _copyPath;

        internal AgentDocumentArtifact Artifact => artifact;

        internal void Track(ISldWorks app, ModelDoc2 model, CancellationToken cancel)
        {
            if (model is not PartDoc part || artifact.Document.Configuration is not { } config)
                return;
            try
            {
                _notices = new(app);
                _notices.Track(app, model, new(artifact.Document.Path, artifact.Document.Title, _identity),
                    allModelItems: true, preparedSave: (kind, path) =>
                        kind == (int)SolidWorks.Interop.swconst.swFileSaveTypes_e.swFileSaveAsCopy &&
                        PathIdentity.Comparer.Equals(path, Volatile.Read(ref _copyPath)));
                _bodyCount = BodyCount(part);
                _geometry = _bodyCount == 0 ? null : LiveStepGeometry.Capture(part);
                _content = ReadCheckpointContent(model, config, cancel);
                if (Observe(app, model) != artifact.Document)
                    _content = null;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                // Retain the originating identity for inspection even if cleanup evidence is unavailable.
                _content = null;
            }
        }

        internal void RequireUnchanged(ModelDoc2 model, CancellationToken cancel)
        {
            if (model is not PartDoc part || _content is null || !HasNoMutation ||
                BodyCount(part) != _bodyCount || _geometry?.Matches(part) == false ||
                ReadCheckpointContent(model, artifact.Document.Configuration!, cancel) != _content || !HasNoMutation)
                throw new IOException($"Artifact '{artifact.ArtifactRef}' lacks uninterrupted proof of unchanged originating content and was retained.");
        }

        private bool HasNoMutation => _notices is { } observer && !observer.Observation.Overflowed &&
            observer.ModelEpoch(_identity) == 0;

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
            finally { _geometry?.Dispose(); }
        }
    }
}
