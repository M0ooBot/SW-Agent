using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Internal;

/// <summary>
/// <see cref="Kit.Read"/>'s implementation, through the job's <see cref="IKitRuntime"/> on the
/// worker's STA thread (SPEC/01 §8.1). An open document is read in place; a closed one is opened
/// hidden through <see cref="IKitRuntime.WithHidden{T}"/>; references are read without opening.
/// Every wrapper a read obtains is released before it returns (a wrapper left alive keeps
/// SolidWorks from closing a hidden document). The job's cancellation is checked before each
/// SolidWorks call. Every method returns a list it built for this call (SPEC/01 §8.1: never a
/// cached one), so a query that downcasts and changes it changes nothing the next call sees.
/// </summary>
internal static partial class KitReader
{
    private const string FolderType = "FtrFolder";
    private const string FolderEndTag = "___EndTag___";
    private const string InstantExtrudeType = "ICE";
    private const string OlderBossType = "Boss";
    private const string BossType = "Extrusion";
    private const int MaxFeatures = 1_000_000;

    public static IReadOnlyList<DocInfo> OpenDocuments()
    {
        var runtime = KitRuntime.Required;
        return runtime is IScopedKitRuntime scoped ? scoped.OpenDocuments() : SessionOpenDocuments(runtime);
    }

    /// <summary>Every open document of the session, the active one marked: a plain query's and an observed read's view.</summary>
    /// <param name="runtime">The job's runtime.</param>
    /// <returns>The rows.</returns>
    internal static IReadOnlyList<DocInfo> SessionOpenDocuments(IKitRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var cancel = runtime.Cancel;
        var app = runtime.App;

        cancel.ThrowIfCancellationRequested();
        string? activeKey = null;
        var active = app.ActiveDoc;
        try
        {
            if (active is ModelDoc2 activeDoc)
                activeKey = KeyOf(activeDoc.GetPathName(), activeDoc.GetTitle());
        }
        finally
        {
            ComObjects.Release(active);
        }

        cancel.ThrowIfCancellationRequested();
        var rows = new List<DocInfo>();
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 doc)
                    continue;
                rows.Add(DocumentInfo(doc, (path, title) =>
                    activeKey is not null && string.Equals(KeyOf(path, title), activeKey, StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                ComObjects.Release(item);
            }
        }
        return rows;
    }

    internal static DocInfo DocumentInfo(ModelDoc2 doc, Func<string, string, bool> active)
    {
        var path = doc.GetPathName() ?? string.Empty;
        var title = doc.GetTitle() ?? string.Empty;
        var type = DocTypes.FromSolidWorks(doc.GetType());
        return new(KitPaths.FromSolidWorks(path), title, type, doc.Visible, doc.GetSaveFlag(),
            ActiveConfigurationOf(doc, type), active(path, title));
    }

    public static IReadOnlyList<RefInfo> References(SwPath path, Traverse traverse, bool search)
    {
        ArgumentNullException.ThrowIfNull(path);
        var runtime = KitRuntime.Required;
        return runtime is IScopedKitRuntime scoped ? scoped.References(path, traverse, search) : DiskReferences(runtime, path, traverse, search);
    }

    /// <summary>A saved document's references as its file records them, read without opening it.</summary>
    /// <param name="runtime">The job's runtime.</param>
    /// <param name="path">The document.</param>
    /// <param name="traverse">Direct or all levels.</param>
    /// <param name="search">Whether SolidWorks resolves each reference with its search rules.</param>
    /// <returns>The rows.</returns>
    internal static IReadOnlyList<RefInfo> DiskReferences(IKitRuntime runtime, SwPath path, Traverse traverse, bool search)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(path);
        var file = RequireDocumentPath(path, runtime);
        if (!File.Exists(file))
            throw new KitFileNotFoundException($"'{path.ToString(runtime.Caller)}' does not exist.", file);

        // GetDocumentDependencies2(document, traverse, search, addReadOnlyInfo): a flat array
        // alternating name, path. Read without opening the file (SW-Macro-Database reading/01).
        runtime.Cancel.ThrowIfCancellationRequested();
        var app = runtime.App;
        var flat = ComObjects.AsStrings(KitMeasurements.Measure(nameof(app.GetDocumentDependencies2),
            () => app.GetDocumentDependencies2(file, traverse == Traverse.All, search, false)));
        var rows = new List<RefInfo>(flat.Length / 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < flat.Length; i += 2)
        {
            var (name, referenced) = (flat[i], flat[i + 1]);
            if (name.Contains('^', StringComparison.Ordinal) || referenced.Length == 0 || !seen.Add(referenced))
                continue; // a virtual component lives inside its assembly, not as a file
            rows.Add(new RefInfo(KitPaths.FromSolidWorks(referenced)!, DocTypes.FromPath(referenced), File.Exists(referenced)));
        }

        // A file SolidWorks cannot read comes back with no references, like a part that has none.
        // Only a real document has a save history (SW File Manager's SwConnector).
        if (rows.Count == 0)
        {
            runtime.Cancel.ThrowIfCancellationRequested();
            if (ComObjects.AsStrings(runtime.App.VersionHistory(file)).Length == 0)
                throw new InvalidOperationException($"SolidWorks cannot read '{path.ToString(runtime.Caller)}': the file may be damaged or not a SolidWorks document.");
        }
        return rows;
    }

    public static IReadOnlyList<FeatureInfo> FeatureTree(SwPath path, string? filter)
    {
        var rows = WithDocument(path, (doc, runtime) => KitMeasurements.Measure(nameof(FeatureTree), () => WalkFeatures(doc, runtime)));
        if (string.IsNullOrEmpty(filter))
            return rows;
        return [.. rows.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.Type.Contains(filter, StringComparison.OrdinalIgnoreCase))];
    }

    public static IReadOnlyList<PropInfo> Properties(SwPath path, string? configuration) => WithDocument(path, (doc, runtime) =>
    {
        var type = DocTypes.FromSolidWorks(doc.GetType());
        if (configuration is not null)
        {
            if (runtime is IObservedKitRuntime observed)
                observed.RequireConfiguration(configuration);
            RequireConfiguration(doc, type, configuration, path, runtime);
        }

        runtime.Cancel.ThrowIfCancellationRequested();
        var extension = doc.Extension;
        CustomPropertyManager? manager = null;
        try
        {
            manager = extension.get_CustomPropertyManager(configuration ?? string.Empty);
            var rows = new List<PropInfo>();
            if (manager is null)
                return rows;
            foreach (var name in ComObjects.AsStrings(manager.GetNames()))
            {
                runtime.Cancel.ThrowIfCancellationRequested();
                manager.Get6(name, false, out var value, out var evaluated, out _, out _);
                rows.Add(new PropInfo(name, value ?? string.Empty, evaluated ?? string.Empty, configuration));
            }
            return rows;
        }
        finally
        {
            ComObjects.Release(manager);
            ComObjects.Release(extension);
        }
    });

    public static IReadOnlyList<ConfigInfo> Configurations(SwPath path) => WithDocument(path, (doc, runtime) =>
    {
        var rows = new List<ConfigInfo>();
        var type = DocTypes.FromSolidWorks(doc.GetType());
        if (type == DocType.Drawing)
            return rows;

        var active = ActiveConfigurationOf(doc, type);
        runtime.Cancel.ThrowIfCancellationRequested();
        foreach (var name in ComObjects.AsStrings(doc.GetConfigurationNames()))
        {
            runtime.Cancel.ThrowIfCancellationRequested();
            var item = doc.GetConfigurationByName(name);
            try
            {
                var parent = item is Configuration configuration && configuration.IsDerived() ? ParentName(configuration) : null;
                rows.Add(new ConfigInfo(name, string.Equals(name, active, StringComparison.Ordinal), parent));
            }
            finally
            {
                ComObjects.Release(item);
            }
        }
        return rows;
    });

    /// <summary>
    /// Reads a document in place when SolidWorks has it open, otherwise opened hidden for the call.
    /// SolidWorks holds one document per file name (GOTCHAS §99), so every open document with the
    /// same file name is looked at, not just an exact path match: when it is the same file by
    /// canonical identity (another spelling, a mapped drive, a junction) it is read in place; when
    /// it is another file of that name the read is refused, since opening would hand back, and
    /// closing could close, that other document.
    /// </summary>
    private static T WithDocument<T>(SwPath path, Func<ModelDoc2, IKitRuntime, T> read)
    {
        ArgumentNullException.ThrowIfNull(path);
        var runtime = KitRuntime.Required;
        if (runtime is IScopedKitRuntime scoped)
            return scoped.WithDocument(path, doc => read(doc, runtime));
        var file = RequireDocumentPath(path, runtime);

        runtime.Cancel.ThrowIfCancellationRequested();
        var open = FindSameName(runtime.App, path, runtime);
        if (open is not null)
        {
            try
            {
                return read(open, runtime);
            }
            finally
            {
                ComObjects.Release(open);
            }
        }

        if (DocTypes.FromPath(file) != DocType.Drawing &&
            runtime.TryWithLoadedComponent(path, doc => read(doc, runtime), out var borrowed))
            return borrowed;

        if (!File.Exists(file))
            throw new KitFileNotFoundException($"'{path.ToString(runtime.Caller)}' does not exist.", file);
        return runtime.WithHidden(path, doc => read(doc, runtime));
    }

    /// <summary>
    /// The open document that is <paramref name="path"/>, or null when none with its file name is
    /// open; every other wrapper is released.
    /// </summary>
    /// <exception cref="KitArgumentException">Another file with the same name is open.</exception>
    private static ModelDoc2? FindSameName(ISldWorks app, SwPath path, IKitRuntime runtime)
    {
        var name = path.Name;
        var stem = Path.GetFileNameWithoutExtension(path.WindowsPath);
        ModelDoc2? match = null;
        string? conflict = null;
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            var keep = false;
            try
            {
                if (item is not ModelDoc2 doc || match is not null || conflict is not null)
                    continue;
                var docPath = doc.GetPathName() ?? string.Empty;
                var sameName = docPath.Length > 0
                    ? Path.GetFileName(docPath).Equals(name, StringComparison.OrdinalIgnoreCase)
                    : (doc.GetTitle() ?? string.Empty) is var title && (title.Equals(name, StringComparison.OrdinalIgnoreCase) || title.Equals(stem, StringComparison.OrdinalIgnoreCase));
                if (!sameName)
                    continue;
                if (docPath.Length > 0 && KitPaths.FromSolidWorks(docPath) == path)
                {
                    // Only visible documents are safe to read outside the shared hidden-open gate.
                    if (doc.Visible)
                    {
                        match = doc;
                        keep = true;
                    }
                }
                else
                {
                    conflict = docPath.Length > 0 ? docPath : doc.GetTitle();
                }
            }
            finally
            {
                if (!keep)
                    ComObjects.Release(item);
            }
        }

        if (conflict is not null)
        {
            ComObjects.Release(match);
            throw SafetyRules.Attach(new KitArgumentException(
                $"'{path.ToString(runtime.Caller)}' cannot be read now: SolidWorks has another document named '{name}' open ('{conflict}'), " +
                "and it holds only one document per file name. Read that one, or ask the user to close it.", nameof(path)), SafetyRules.FloorSameNameDocument);
        }
        return match;
    }

    private static string RequireDocumentPath(SwPath path, IKitRuntime runtime)
    {
        if (DocTypes.FromPath(path.WindowsPath) == DocType.Other)
            throw new KitArgumentException($"'{path.ToString(runtime.Caller)}' is not a SolidWorks part, assembly or drawing (.sldprt, .sldasm, .slddrw).", nameof(path));
        KitPaths.RequireNotOnWslFileSystem(path, runtime.Caller);
        return path.WindowsPath;
    }

    /// <summary>
    /// The tree along the top-level chain (<c>FirstFeature</c> / <c>GetNextFeature</c>), with folder
    /// nesting as the depth. A folder is two <c>FtrFolder</c> features, the folder and a closing tag
    /// after its contents; both list the same contents, so a folder whose first item the walk has
    /// already passed is the tag (GOTCHAS §19, SW-Macro-Database curves/11). Tags are not rows.
    /// Sub-features are not walked: that puts absorbed features inside folders and the tags stop
    /// lining up (GOTCHAS §37).
    /// </summary>
    private static List<FeatureInfo> WalkFeatures(ModelDoc2 doc, IKitRuntime runtime, Func<bool>? details = null,
        Func<Feature, FeatureInfo, bool>? visit = null)
    {
        var rows = new List<FeatureInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var depth = 0;
        runtime.Cancel.ThrowIfCancellationRequested();
        using var hold = (runtime as IKitWalkHolder)?.HoldWalk();
        var current = doc.FirstFeature();
        for (var count = 0; current is not null; count++)
        {
            object? next;
            var stop = false;
            try
            {
                if (count >= MaxFeatures)
                    throw new InvalidOperationException($"The feature tree has more than {MaxFeatures} features; the walk stopped.");
                runtime.Cancel.ThrowIfCancellationRequested();
                hold?.Between();
                if (current is Feature feature)
                {
                    var name = feature.Name ?? string.Empty;
                    var type = TypeNameOf(feature);
                    if (type == FolderType && ClosesFolder(feature, name, seen))
                    {
                        depth = Math.Max(0, depth - 1);
                    }
                    else
                    {
                        var full = details?.Invoke() ?? true;
                        rows.Add(new FeatureInfo(name, type, full && IsSuppressed(feature), full ? feature.GetErrorCode2(out _) : 0, depth));
                        stop = visit is not null && !visit(feature, rows[^1]); // the caller has all it can return
                        seen.Add(name);
                        if (type == FolderType)
                            depth++;
                    }
                    next = stop ? null : feature.GetNextFeature();
                }
                else
                {
                    next = null;
                }
            }
            finally
            {
                ComObjects.Release(current);
            }
            current = next;
        }
        return rows;
    }

    /// <summary>
    /// The feature's type name: <c>GetTypeName2</c>, except where SolidWorks 2026 answers <c>ICE</c>
    /// for every cut-extrude and for extrudes after the first. <c>GetTypeName</c> still tells those
    /// apart, as <c>Cut</c> and <c>Boss</c> (Smoke runs, 2026-11-18; SW-Macro-Database features/02);
    /// <c>Boss</c> is reported as <c>Extrusion</c>, the name <c>GetTypeName2</c> gives the first
    /// extrude, so every boss-extrude reads the same.
    /// </summary>
    private static string TypeNameOf(Feature feature)
    {
        var type = feature.GetTypeName2() ?? string.Empty;
        if (type != InstantExtrudeType || feature.GetTypeName() is not { Length: > 0 } older)
            return type;
        return older == OlderBossType ? BossType : older;
    }

    private static bool ClosesFolder(Feature feature, string name, HashSet<string> seen)
    {
        var specific = feature.GetSpecificFeature2();
        try
        {
            if (specific is IFeatureFolder folder)
            {
                var held = ComObjects.AsArray(folder.GetFeatures());
                try
                {
                    if (held.Length > 0 && held[0] is Feature first)
                        return seen.Contains(first.Name ?? string.Empty);
                }
                finally
                {
                    foreach (var item in held)
                        ComObjects.Release(item);
                }
            }
        }
        finally
        {
            ComObjects.Release(specific);
        }
        return name.Contains(FolderEndTag, StringComparison.Ordinal); // an empty folder has only its name to go by
    }

    private static bool IsSuppressed(Feature feature)
    {
        var states = feature.IsSuppressed2((int)swInConfigurationOpts_e.swThisConfiguration, null);
        return states switch
        {
            bool[] { Length: > 0 } flags => flags[0],
            object[] { Length: > 0 } boxed when boxed[0] is bool flag => flag,
            _ => feature.IsSuppressed(),
        };
    }

    /// <summary>The active configuration's name; null for a drawing or when SolidWorks does not say.</summary>
    /// <param name="doc">The document.</param>
    /// <param name="type">Its type.</param>
    /// <returns>The name, or null.</returns>
    internal static string? ActiveConfigurationOf(ModelDoc2 doc, DocType type)
    {
        if (type == DocType.Drawing)
            return null;
        var manager = doc.ConfigurationManager;
        Configuration? active = null;
        try
        {
            active = manager?.ActiveConfiguration;
            return active?.Name;
        }
        finally
        {
            ComObjects.Release(active);
            ComObjects.Release(manager);
        }
    }

    private static string? ParentName(Configuration configuration)
    {
        var parent = configuration.GetParent();
        try
        {
            return parent?.Name;
        }
        finally
        {
            ComObjects.Release(parent);
        }
    }

    private static void RequireConfiguration(ModelDoc2 doc, DocType type, string configuration, SwPath path, IKitRuntime runtime)
    {
        if (type == DocType.Drawing)
            throw new KitArgumentException($"'{path.ToString(runtime.Caller)}' is a drawing; drawings have no configurations.", nameof(configuration));
        runtime.Cancel.ThrowIfCancellationRequested();
        var found = doc.GetConfigurationByName(configuration);
        var exists = found is not null;
        ComObjects.Release(found);
        if (!exists)
            throw new KitArgumentException($"'{path.ToString(runtime.Caller)}' has no configuration '{configuration}'.", nameof(configuration));
    }

    private static string KeyOf(string? pathName, string? title) =>
        string.IsNullOrEmpty(pathName) ? "title:" + title : "path:" + pathName;
}

/// <summary>Paths SolidWorks reports, as <see cref="SwPath"/> values, and the paths Kit refuses.</summary>
internal static class KitPaths
{
    /// <summary>
    /// Refuses a SolidWorks document on the WSL file system (DESIGN.md §9, spike 8): SolidWorks does
    /// not resolve references reliably there (through <c>\\wsl.localhost\…</c> never, after which it
    /// may load same-named files from another folder, and a save re-points the references there;
    /// <c>\\wsl$\…</c> is untested in some cases), so no document there is opened, read or saved,
    /// before anything is asked of SolidWorks. The path counts as written and as what it leads
    /// to (a mapped or <c>subst</c> drive, a link); when where it leads cannot be verified, even by the
    /// gate's fresh probe, it is refused too. Kit's path resolution calls this for every path argument
    /// that becomes a document, and the worker's hidden open again as a backstop.
    /// </summary>
    /// <param name="path">The document's path.</param>
    /// <param name="caller">The job's caller: the path and the advice are rendered in its style.</param>
    /// <exception cref="KitArgumentException">The path is, or may be, on the WSL file system (<c>invalid_argument</c>).</exception>
    public static void RequireNotOnWslFileSystem(SwPath path, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(caller);
        WslCheck check;
        try
        {
            check = WslFileSystem.Check(path.WindowsPath, PathCanonicalizer.Windows);
        }
        catch (PathFormatException ex)
        {
            throw new KitArgumentException(ex.Message, nameof(path), ex);
        }
        var windowsDrive = PathTranslator.ToCaller(@"C:\", caller.ToCallerInfo()).TrimEnd('/', '\\') + (caller.Kind == CallerKind.Wsl ? "/" : "\\");
        switch (check.Outcome)
        {
            case WslCheckOutcome.OnWsl:
                var leadsThere = string.Equals(check.Location, path.WindowsPath, StringComparison.OrdinalIgnoreCase) ? "" : $" (it leads to '{check.Location}')";
                throw SafetyRules.Attach(new KitArgumentException(
                    $"'{path.ToString(caller)}' is on the WSL file system{leadsThere}. SolidWorks does not resolve references reliably on the WSL file system " +
                    @"(through \\wsl.localhost not at all: an assembly can load its components from other folders, and a save re-points them), so SW-Agent does not open, " +
                    $"read or save SolidWorks documents on it. Copy the files to a Windows drive (for example under {windowsDrive}) and use that path.",
                    nameof(path)), SafetyRules.FloorWslFileSystem);
            case WslCheckOutcome.Unverified:
                throw SafetyRules.Attach(new KitArgumentException(
                    $"'{path.ToString(caller)}' is refused: SW-Agent could not verify the path is not on the WSL file system ({check.Problem}). " +
                    $"SolidWorks documents on the WSL file system are refused; use a path on a Windows drive that answers (for example under {windowsDrive}).",
                    nameof(path)), SafetyRules.FloorWslFileSystem);
        }
    }

    /// <summary>A path SolidWorks reported (a Windows path), or null for none.</summary>
    /// <param name="windowsPath">The path; empty for a document never saved.</param>
    /// <returns>The path, or null when empty.</returns>
    /// <exception cref="InvalidOperationException">The path is not one SW-Agent can read (not the caller's argument at fault).</exception>
    public static SwPath? FromSolidWorks(string? windowsPath)
    {
        if (string.IsNullOrEmpty(windowsPath))
            return null;
        try
        {
            return SwPath.From(windowsPath, CallerContext.Windows);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"SolidWorks reported a path SW-Agent cannot read: '{windowsPath}' ({ex.Message})", ex);
        }
    }
}
