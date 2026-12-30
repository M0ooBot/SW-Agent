using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Core.Ipc;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Internal;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Documents;

/// <summary>
/// <see cref="IHiddenDocHost{TDoc}"/> over the attached SolidWorks. Every wrapper a read obtains is
/// released at once: a wrapper kept alive would keep SolidWorks from closing the very document it
/// names. STA thread only.
/// </summary>
/// <param name="app">The attached SolidWorks.</param>
/// <param name="pid">The SolidWorks process identifier.</param>
/// <param name="started">The process generation.</param>
/// <param name="openPrivateWritable">Allows saving an exact hidden worker-owned copy.</param>
internal sealed class SldWorksHiddenDocHost(ISldWorks app, int pid, DateTimeOffset started, bool openPrivateWritable = false) : IHiddenDocHost<ModelDoc2>
{
    public (int Pid, DateTimeOffset Started)? SessionIdentity => (pid, started);

    public string? FindOpenFailureDialog() => InteractivePrecheck.FindOpenFailureDialog(pid);

    public string? FindHiddenOpenBusy() => InteractivePrecheck.FindBusy(app, pid, hiddenOpen: true);

    public int? ExternalReferencesSetting() => app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swLoadExternalReferences);

    public IHiddenModelIdentity Identify(ModelDoc2 document) => new HiddenModelIdentity(document);

    public bool Matches(string path, IHiddenModelIdentity identity, bool requireInvisible = false)
    {
        var item = app.GetOpenDocumentByName(path);
        try { return item is ModelDoc2 model && ((HiddenModelIdentity)identity).Matches(model) && (!requireInvisible || !model.Visible); }
        finally { ComObjects.Release(item); }
    }

    public JobFinding? ReturnWritable(string path, IHiddenModelIdentity? expected)
    {
        var candidate = app.GetOpenDocumentByName(path);
        try
        {
            if (candidate is not ModelDoc2 model || !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase)
                || expected is not HiddenModelIdentity { HoldsReference: true } identity || !identity.Matches(model))
                return new("leftReadOnly", path, "The window could not be matched to the original hidden document.");
            if (!model.Visible && !ReferencedByVisibleDocuments().Any(reference => string.Equals(reference.Held, path, StringComparison.OrdinalIgnoreCase)))
                return new("leftReadOnly", path, "The original document was no longer visible or held when writable handoff was checked.");
            if (!model.IsOpenedReadOnly())
                return null;
            if (identity.InitiallyReadOnly != true)
                return new("leftReadOnly", path, "The initial hidden load was not confirmed read-only.");
            var changed = model.SetReadOnlyState(false);
            return model.IsOpenedReadOnly()
                ? new("leftReadOnly", path, changed ? "SolidWorks still reports the document as read-only."
                    : "SolidWorks refused to make the document writable.")
                : new("madeWritable", path, "Returned the document writable in SolidWorks.");
        }
        finally { ComObjects.Release(candidate); }
    }

    private const int OpenOptions = (int)swOpenDocOptions_e.swOpenDocOptions_Silent | (int)swOpenDocOptions_e.swOpenDocOptions_ReadOnly;

    /// <inheritdoc/>
    public bool GetDocumentVisible(int type) => app.GetDocumentVisible(type);

    /// <inheritdoc/>
    public void SetDocumentVisible(bool visible, int type)
    {
        app.DocumentVisible(visible, type);
        if (app.GetDocumentVisible(type) != visible)
            throw new IOException($"SolidWorks did not set the visibility default for document type {type}.");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <c>GetDocuments</c> hands back a SAFEARRAY, marshalled as <c>object[]</c>, except with exactly
    /// one document open, when it arrives as the bare document; missing that case leaks the last
    /// reference a read pulled in.
    /// </remarks>
    public IReadOnlyList<OpenDocument> OpenDocuments() => ReadDocuments(null, null, out _);

    internal IReadOnlyList<OpenDocument> OpenDocuments(Action<OpenDocument, ModelDoc2> observe) =>
        ReadDocuments(null, observe, out _);

    public IReadOnlyList<OpenDocument> CaptureImmediate(Func<OpenDocument, bool> outside,
        Action<OpenDocument, ModelDoc2> observe, out IHiddenOpenPresentation? presentation) =>
        ReadDocuments(outside, observe, out presentation);

    private List<OpenDocument> ReadDocuments(Func<OpenDocument, bool>? outside,
        Action<OpenDocument, ModelDoc2>? observe, out IHiddenOpenPresentation? presentation)
    {
        var documents = new List<OpenDocument>();
        HiddenOpenPresentation? observed = null;
        try
        {
            foreach (var item in ComObjects.AsArray(app.GetDocuments()))
            {
                try
                {
                    if (item is not ModelDoc2 model)
                        continue;
                    var snapshot = new OpenDocument(model.GetPathName() ?? string.Empty, model.GetTitle() ?? string.Empty, model.Visible);
                    documents.Add(snapshot);
                    observe?.Invoke(snapshot, model);
                    if (outside?.Invoke(snapshot) == true)
                    {
                        observed ??= new HiddenOpenPresentation(app, pid);
                        observed.Capture(snapshot.Path, model);
                    }
                }
                finally { ComObjects.Release(item); }
            }
            presentation = observed;
            return documents;
        }
        catch
        {
            observed?.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Only what is held in memory counts: an assembly's components that are resolved, not
    /// suppressed, and loaded (<c>GetModelDoc2</c> answers), at every level; a drawing's views' models
    /// (<c>ReferencedDocument</c>). A reference written in a file but not loaded holds nothing open.
    /// Needs verification on SolidWorks: that the views' models of a drawing come back this way.
    /// </remarks>
    public IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments() =>
        ReferencedByVisibleDocuments(inspectUnloadedComponent: null);

    internal IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments(
        Action<Component2, string>? inspectUnloadedComponent,
        bool assemblyComponentsOnly = false,
        Func<Component2, ModelDoc2, string, bool>? takeLoadedComponent = null)
    {
        using var reads = JobCommandScope.Reads();
        var held = new List<(string, string)>();
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            foreach (var item in documents)
            {
                JobCommandScope.Between();
                if (item is not ModelDoc2 { Visible: true } model)
                    continue;
                if (model is AssemblyDoc assembly)
                {
                    if (AddComponents(assembly, HolderName(model), held, inspectUnloadedComponent, takeLoadedComponent))
                        break;
                }
                else if (!assemblyComponentsOnly && model is DrawingDoc drawing)
                    AddViewModels(drawing, HolderName(model), held);
            }
        }
        finally
        {
            foreach (var item in documents)
                ComObjects.Release(item);
        }
        return held;
    }

    private static string HolderName(ModelDoc2 model) =>
        model.GetPathName() is { Length: > 0 } saved ? saved : model.GetTitle() ?? string.Empty;

    public ModelDoc2? BorrowLoadedComponent(SwPath path)
    {
        ModelDoc2? result = null;
        try
        {
            ReferencedByVisibleDocuments(inspectUnloadedComponent: null,
                assemblyComponentsOnly: true,
                takeLoadedComponent: (component, model, modelPath) =>
                {
                    if (result is not null || !MatchesPath(modelPath) || model.Visible ||
                        (swComponentSuppressionState_e)component.GetSuppression2() is not
                            (swComponentSuppressionState_e.swComponentResolved or swComponentSuppressionState_e.swComponentFullyResolved))
                        return false;
                    result = model;
                    return true;
                });
            // Every open assembly counts, visible or not: a hidden one that holds the file lightweight is resolved by opening it too.
            if (result is null && LightweightHolder([path.WindowsPath]) is { } lightweight)
                throw SafetyRules.Attach(LightweightComponentException.For(lightweight.Path, lightweight.Holder), SafetyRules.ScopeReadLightweight);
            return result;
        }
        catch
        {
            ComObjects.Release(result);
            throw;
        }

        bool MatchesPath(string? candidate) =>
            candidate is not null && Path.IsPathFullyQualified(candidate) &&
            string.Equals(Path.GetFileName(candidate), path.Name, StringComparison.OrdinalIgnoreCase) &&
            KitPaths.FromSolidWorks(candidate) == path;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Asks each open assembly for its lightweight count first (one call), and walks the components of only those that hold any, at
    /// every level: a lightweight sub-assembly has no document of its own, so its components appear only through its parents.
    /// </remarks>
    public (string Path, string Holder)? LightweightHolder(IReadOnlyCollection<string> paths)
    {
        using var reads = JobCommandScope.Reads();
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
            return null;
        var wanted = paths.Where(Path.IsPathFullyQualified).Select(path => KitPaths.FromSolidWorks(path)!).ToHashSet();
        var names = wanted.Select(path => path.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            foreach (var item in documents)
            {
                if (item is not AssemblyDoc assembly || item is not ModelDoc2 model || assembly.GetLightWeightComponentCount() == 0)
                    continue;
                var components = ComObjects.AsArray(assembly.GetComponents(false));
                try
                {
                    foreach (var entry in components)
                    {
                        if (entry is not Component2 component ||
                            (swComponentSuppressionState_e)component.GetSuppression2() is not
                                (swComponentSuppressionState_e.swComponentLightweight or swComponentSuppressionState_e.swComponentFullyLightweight))
                            continue;
                        var file = component.GetPathName();
                        if (file is { Length: > 0 } && Path.IsPathFullyQualified(file) && names.Contains(Path.GetFileName(file)) &&
                            wanted.Contains(KitPaths.FromSolidWorks(file)!))
                            return (file, HolderName(model));
                    }
                }
                finally
                {
                    foreach (var entry in components)
                        ComObjects.Release(entry);
                }
            }
        }
        finally
        {
            foreach (var item in documents)
                ComObjects.Release(item);
        }
        return null;
    }

    internal IReadOnlyList<string> LoadedAssemblyComponents(string path)
    {
        var candidate = app.GetOpenDocumentByName(path);
        try
        {
            if (candidate is not AssemblyDoc assembly || candidate is not ModelDoc2 model ||
                !string.Equals(model.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The loaded assembly '{path}' could not be identified for preflight.");
            var held = new List<(string Held, string Holder)>();
            AddComponents(assembly, path, held, inspectUnloadedComponent: null);
            return held.Select(reference => reference.Held).ToArray();
        }
        finally { ComObjects.Release(candidate); }
    }

    private static bool AddComponents(AssemblyDoc assembly, string holder, List<(string, string)> held,
        Action<Component2, string>? inspectUnloadedComponent,
        Func<Component2, ModelDoc2, string, bool>? takeLoadedComponent = null)
    {
        var components = ComObjects.AsArray(assembly.GetComponents(false));
        try
        {
            foreach (var item in components)
            {
                if (item is not Component2 component)
                    continue;
                object? loaded = null;
                try
                {
                    if (!component.IsSuppressed())
                        loaded = component.GetModelDoc2();
                    if (loaded is ModelDoc2 model && model.GetPathName() is { Length: > 0 } path)
                    {
                        held.Add((path, holder));
                        if (takeLoadedComponent?.Invoke(component, model, path) == true)
                        {
                            loaded = null; // Transfer this one COM reference to the borrowing read.
                            return true;
                        }
                    }
                    else
                        inspectUnloadedComponent?.Invoke(component, holder);
                }
                finally { ComObjects.Release(loaded); }
            }
        }
        finally
        {
            foreach (var item in components)
                ComObjects.Release(item);
        }
        return false;
    }

    private static void AddViewModels(DrawingDoc drawing, string holder, List<(string, string)> held)
    {
        var view = drawing.GetFirstView() as View; // the sheet; its views follow
        while (view is not null)
        {
            ModelDoc2? model = null;
            View? next;
            try
            {
                model = view.ReferencedDocument;
                if (model?.GetPathName() is { Length: > 0 } path)
                    held.Add((path, holder));
                next = view.GetNextView() as View;
            }
            finally
            {
                ComObjects.Release(model);
                ComObjects.Release(view);
            }
            view = next;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The flat array alternates name and path (SW-Macro-Database reading/01). A virtual component
    /// (its name has <c>^</c>) lives inside its assembly, not as a file, and is left out.
    /// </remarks>
    public IReadOnlyList<string> Dependencies(string path)
    {
        var paths = new List<string>();
        foreach (var search in new[] { false, true })
        {
            var flat = ComObjects.AsStrings(app.GetDocumentDependencies2(path, true, search, false));
            for (var i = 0; i + 1 < flat.Length; i += 2)
            {
                if (!flat[i].Contains('^', StringComparison.Ordinal) && flat[i + 1].Length > 0)
                    paths.Add(flat[i + 1]);
            }
        }
        return paths;
    }

    /// <inheritdoc/>
    public ModelDoc2? Open(string path, int type, out int errors, out int warnings)
    {
        errors = 0;
        warnings = 0;
        var options = openPrivateWritable ? (int)swOpenDocOptions_e.swOpenDocOptions_Silent : OpenOptions;
        return app.OpenDoc6(path, type, options, string.Empty, ref errors, ref warnings) as ModelDoc2;
    }

    /// <inheritdoc/>
    public string PathOf(ModelDoc2 document) => document.GetPathName() ?? string.Empty;

    /// <inheritdoc/>
    /// <remarks>Every reference at once: the worker opened the document and nothing else in the worker holds it.</remarks>
    public void Release(ModelDoc2 document) => ComObjects.ReleaseFinal(document);

    /// <inheritdoc/>
    public void QuitDoc(string name) => app.QuitDoc(name);

    /// <inheritdoc/>
    /// <remarks>
    /// Runs the finalizers of wrappers nothing references any more and releases those that belong
    /// to this apartment. Needs verification on SolidWorks: whether this lets a document close that
    /// a leaked wrapper held (the sweep logs <c>hidden.collect</c> before and the outcome after).
    /// </remarks>
    public void CollectReleasedWrappers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Marshal.CleanupUnusedObjectsInCurrentContext();
    }
    private sealed class HiddenModelIdentity : IHiddenModelIdentity
    {
        private readonly nint _address;
        private ModelDoc2? _managed;
        private bool _held = true;

        internal HiddenModelIdentity(ModelDoc2 model)
        {
            try { InitiallyReadOnly = model.IsOpenedReadOnly(); }
            catch (COMException ex) when (!ComErrors.IsDisconnect(ex)) { }

            if (Marshal.IsComObject(model))
                _address = Marshal.GetIUnknownForObject(model);
            else
                _managed = model;
        }

        internal bool HoldsReference => _held;

        internal bool? InitiallyReadOnly { get; }

        internal bool Matches(ModelDoc2 model)
        {
            if (_address == 0)
                return ReferenceEquals(_managed, model);
            var current = Marshal.GetIUnknownForObject(model);
            try { return _address == current; }
            finally { Marshal.Release(current); }
        }

        public void ReleaseForClose()
        {
            if (!_held)
                return;
            _held = false;
            if (_address != 0)
                Marshal.Release(_address);
        }

        public void Dispose()
        {
            ReleaseForClose();
            _managed = null;
        }
    }

}
