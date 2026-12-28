using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Journal;
using SwAgent.Internal;

namespace SwAgent.Host.Verification;

/// <summary>One open document as an observed read records it before and after the script (SPEC/11 §6.1 item 4).</summary>
/// <param name="Path">The saved path, or empty for an untitled document.</param>
/// <param name="Title">The SolidWorks title.</param>
/// <param name="Visible">Whether it has a window.</param>
/// <param name="Dirty">Whether it has unsaved changes.</param>
/// <param name="Stamp">Its update stamp.</param>
/// <param name="Configuration">Its active configuration; null for a drawing.</param>
/// <param name="File">Its saved file's stamp; null for an untitled document or a missing file.</param>
/// <param name="Lightweight">For an assembly, how many of its components are lightweight, so a resolution shows; null otherwise.</param>
internal sealed record ObservedDocument(string Path, string Title, bool Visible, bool Dirty, int Stamp, string? Configuration, ObservedFile? File,
    int? Lightweight = null)
{
    /// <summary>How the document is matched across the two snapshots: its path, or <c>doc:</c> and its title when untitled.</summary>
    internal string Key => Path.Length == 0 ? "doc:" + Title : Path;

    /// <summary>What a finding names: the path, or the title when untitled.</summary>
    internal string Identity => Path.Length == 0 ? Title : Path;
}

/// <summary>A file's last write time and length, as a save would change them.</summary>
/// <param name="LastWriteUtc">The last write time.</param>
/// <param name="Length">The length in bytes.</param>
internal sealed record ObservedFile(DateTime LastWriteUtc, long Length)
{
    /// <summary>The file's stamp, or null when it does not exist or cannot be read.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The stamp, or null.</returns>
    internal static ObservedFile? Read(string path)
    {
        if (path.Length == 0)
            return null;
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.LastWriteTimeUtc, info.Length) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// The SolidWorks session as an observed read records it before and after the script (SPEC/11 §6.1 item 4): each open
/// document's identity, visibility, save state, update stamp and active configuration, the active document's selection count,
/// the <c>DocumentVisible</c> defaults, the working directory, and the saved stamp of each declared target file, open or not.
/// It subscribes to no document events (issue #51) and walks no dependencies.
/// </summary>
/// <param name="Documents">The open documents.</param>
/// <param name="Active">The active document's key, or null.</param>
/// <param name="Selections">The active document's selection count, or null when it could not be read.</param>
/// <param name="VisibilityDefaults">The part, assembly and drawing <c>DocumentVisible</c> defaults.</param>
/// <param name="WorkingDirectory">The SolidWorks working directory.</param>
/// <param name="TargetFiles">The saved stamp of each declared target file, by path.</param>
/// <param name="CapturedAt">When the snapshot began (UTC): a file written since then was written during the read.</param>
internal sealed record ObservedSession(
    IReadOnlyList<ObservedDocument> Documents, string? Active, int? Selections, IReadOnlyList<bool> VisibilityDefaults,
    string? WorkingDirectory, IReadOnlyDictionary<string, ObservedFile?> TargetFiles, DateTime CapturedAt)
{
    /// <summary>The finding kind of a save: it withholds the value (<c>floor.read-saved</c>).</summary>
    internal const string SaveKind = "solidWorksSave";

    private static readonly int[] DocumentTypes =
        [(int)swDocumentTypes_e.swDocPART, (int)swDocumentTypes_e.swDocASSEMBLY, (int)swDocumentTypes_e.swDocDRAWING];

    /// <summary>Records the session. STA only.</summary>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="targetFiles">The declared target files whose saved stamp is recorded.</param>
    /// <param name="cancel">Checked between documents.</param>
    /// <returns>The snapshot.</returns>
    internal static ObservedSession Capture(ISldWorks app, IEnumerable<string> targetFiles, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(targetFiles);
        var capturedAt = DateTime.UtcNow;
        var documents = new List<ObservedDocument>();
        foreach (var item in ComObjects.AsArray(app.GetDocuments()))
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                JobCommandScope.Between();
                if (item is not ModelDoc2 model)
                    throw new InvalidOperationException("SolidWorks listed an open document that could not be identified.");
                var path = model.GetPathName() ?? string.Empty;
                ReadStageTrace.Mark("observed.document", path);
                var type = DocTypes.FromSolidWorks(model.GetType());
                documents.Add(new(path, model.GetTitle() ?? string.Empty, model.Visible, model.GetSaveFlag(), model.GetUpdateStamp(),
                    KitReader.ActiveConfigurationOf(model, type), ObservedFile.Read(path),
                    model is AssemblyDoc assembly ? assembly.GetLightWeightComponentCount() : null));
            }
            finally { ComObjects.Release(item); }
        }

        string? active = null;
        int? selections = null;
        var activeDoc = app.ActiveDoc;
        try
        {
            if (activeDoc is ModelDoc2 model)
            {
                var path = model.GetPathName() ?? string.Empty;
                active = path.Length == 0 ? "doc:" + model.GetTitle() : path;
                selections = SelectionCount(model);
            }
        }
        finally { ComObjects.Release(activeDoc); }

        var files = new Dictionary<string, ObservedFile?>(PathIdentity.Comparer);
        foreach (var file in targetFiles)
            files[file] = ObservedFile.Read(file);
        return new(documents, active, selections, [.. DocumentTypes.Select(app.GetDocumentVisible)], app.GetCurrentWorkingDirectory(), files,
            capturedAt);
    }

    private static int? SelectionCount(ModelDoc2 model)
    {
        var manager = model.SelectionManager as SelectionMgr;
        try { return manager?.GetSelectedObjectCount2(-1); }
        catch (System.Runtime.InteropServices.COMException error) when (!ComErrors.IsDisconnect(error)) { return null; }
        finally { ComObjects.Release(manager); }
    }

    /// <summary>
    /// What changed between two snapshots, as findings: a save first (a rewritten saved file, or unsaved changes that became saved),
    /// then documents that opened or closed, visibility, content (an assembly's lightweight count included), the active document and
    /// selection changes. A declared target's
    /// own change is <c>inputChanged</c>; another document's is <c>changedDuringJob</c>. At most <see cref="SnippetWireLimits.Findings"/>
    /// rows, then one <c>findingsOverflow</c> row that counts the rest; a save is never the one left out.
    /// </summary>
    /// <param name="before">Before the script.</param>
    /// <param name="after">After the script and the cleanup of its hidden opens.</param>
    /// <param name="targets">The declared targets' keys: paths, or <c>doc:</c> and a title.</param>
    /// <returns>The findings.</returns>
    internal static IReadOnlyList<JobFinding> Compare(ObservedSession before, ObservedSession after, IReadOnlySet<string> targets)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(targets);
        var saves = new List<JobFinding>();
        var others = new List<JobFinding>();
        var earlier = Index(before.Documents);
        var later = Index(after.Documents);

        foreach (var (key, then) in earlier)
        {
            if (!later.TryGetValue(key, out var now))
            {
                others.Add(new("missingDocument", then.Identity, "The document was open before the read and is closed now."));
                continue;
            }
            if (then.File != now.File)
                saves.Add(new(SaveKind, now.Identity, now.File is null
                    ? "The document's saved file disappeared during the read."
                    : "The document's saved file was written during the read."));
            if (then.Visible != now.Visible)
                others.Add(new("uiChanged", now.Identity, now.Visible ? "The document became visible." : "The document was hidden."));
            var changes = Changes(then, now);
            if (changes.Count > 0)
                others.Add(new(targets.Contains(key) ? "inputChanged" : "changedDuringJob", now.Identity,
                    "The " + string.Join(", ", changes) + " changed during the read."));
        }
        foreach (var (key, now) in later)
        {
            if (earlier.ContainsKey(key))
                continue;
            if (now.File is { } written && written.LastWriteUtc >= before.CapturedAt)
                saves.Add(new(SaveKind, now.Identity, "A document was saved to this file during the read."));
            else
                others.Add(new("unexpectedDocument", now.Identity, "A document opened during the read and is still open."));
        }
        foreach (var (file, then) in before.TargetFiles)
        {
            if (earlier.ContainsKey(file) || !after.TargetFiles.TryGetValue(file, out var now))
                continue; // an open target's file is compared with its document
            if (then != now)
                saves.Add(new(SaveKind, file, now is null ? "The target's saved file disappeared during the read." : "The target's saved file was rewritten during the read."));
        }
        if (!string.Equals(before.Active, after.Active, StringComparison.OrdinalIgnoreCase))
            others.Add(new("activeChanged", after.Active ?? before.Active ?? "(session)", string.Create(CultureInfo.InvariantCulture,
                $"The active document went from {Name(before.Active)} to {Name(after.Active)} during the read.")));
        else if (before.Selections is { } selected && after.Selections is { } selecting && selected != selecting)
            others.Add(new("selectionChanged", after.Active ?? "(session)", string.Create(CultureInfo.InvariantCulture,
                $"The active document's selection went from {selected} to {selecting} items.")));

        var findings = new List<JobFinding>(saves);
        foreach (var finding in others)
        {
            if (findings.Count < SnippetWireLimits.Findings)
                findings.Add(finding);
        }
        var omitted = saves.Count + others.Count - findings.Count;
        if (omitted > 0)
            findings.Add(new("findingsOverflow", "(session)", string.Create(CultureInfo.InvariantCulture,
                $"{omitted} more differences were found and are not listed.")));
        return findings;
    }

    private static string Name(string? active) => active is null ? "no active document" : $"'{active}'";

    private static List<string> Changes(ObservedDocument then, ObservedDocument now)
    {
        var changes = new List<string>();
        if (then.Lightweight is { } lightweight && now.Lightweight is { } remaining && lightweight != remaining)
            changes.Add(string.Create(CultureInfo.InvariantCulture, $"lightweight component count ({lightweight} to {remaining}: {(remaining < lightweight ? "a component was resolved" : "a component was made lightweight")})"));
        if (then.Stamp != now.Stamp)
            changes.Add("update stamp");
        if (!then.Dirty && now.Dirty)
            changes.Add("save state (it has unsaved changes now)");
        else if (then.Dirty && !now.Dirty && then.File == now.File)
            changes.Add("save state (its unsaved changes are gone)");
        if (!string.Equals(then.Configuration, now.Configuration, StringComparison.Ordinal))
            changes.Add("active configuration");
        return changes;
    }

    private static Dictionary<string, ObservedDocument> Index(IEnumerable<ObservedDocument> documents)
    {
        var index = new Dictionary<string, ObservedDocument>(PathIdentity.Comparer);
        foreach (var document in documents)
            index.TryAdd(document.Key, document);
        return index;
    }
}
