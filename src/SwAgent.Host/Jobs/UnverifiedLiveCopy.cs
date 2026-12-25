using System.Globalization;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The checkpoint's copy step without its comparison (SPEC/11 §6.5 <c>unverified-copy</c>): a silent native copy of a live document
/// into the change's backup folder, for manual recovery. It works on splines, several configurations and hidden loaded parts,
/// which the checked copy cannot cover. The document must keep its identity, path, stamp and save flag across the copy.
/// </summary>
internal static class UnverifiedLiveCopy
{
    /// <summary>Saves the copy and its record.</summary>
    /// <param name="app">SolidWorks.</param>
    /// <param name="expected">The document as the plan observed it.</param>
    /// <param name="backupRoot">The change's backup folder.</param>
    /// <param name="requireHolding">Checks the input hold right before the save.</param>
    /// <param name="wrapSave">Wraps the save, so an owned artifact's notice filter can recognize it; null to save directly.</param>
    /// <param name="named">Whether the copy is named after the document and records where that is saved.</param>
    /// <returns>The copy.</returns>
    internal static AgentUnverifiedCopy Save(ISldWorks app, AgentDocumentState expected, string backupRoot, Action requireHolding,
        Action<string, Action>? wrapSave = null, bool named = false)
    {
        using var document = AgentDocuments.Resolve(app, expected.DocumentRef);
        if (document.State != expected)
            throw new IOException($"'{expected.Title}' changed before its unverified copy was saved.");
        var (path, fingerprint) = Write(document.Model, expected.Title, expected.Type, named ? expected.Path : null, backupRoot,
            requireHolding, wrapSave);
        if (AgentDocuments.Observe(app, document.Model) != expected)
            throw new IOException($"'{expected.Title}' changed while its unverified copy was saved.");
        return Record(expected.DocumentRef, path, fingerprint, named && expected.Path.Length != 0 ? expected.Path : null);
    }

    /// <summary>The copy of a loaded part SolidWorks does not list among its documents, saved through the component's model.</summary>
    /// <param name="model">The component's model.</param>
    /// <param name="original">Its saved path.</param>
    /// <param name="backupRoot">The change's backup folder.</param>
    /// <param name="requireHolding">Checks the input hold right before the save.</param>
    /// <returns>The copy.</returns>
    internal static AgentUnverifiedCopy SaveUnlisted(ModelDoc2 model, string original, string backupRoot, Action requireHolding)
    {
        var (stamp, title) = (model.GetUpdateStamp(), model.GetTitle() ?? "");
        if (!model.GetSaveFlag())
            throw new IOException($"'{title}' changed before its unverified copy was saved.");
        var (path, fingerprint) = Write(model, title, model.GetType(), original, backupRoot, requireHolding, null);
        if (!model.GetSaveFlag() || model.GetUpdateStamp() != stamp || model.GetPathName() != original)
            throw new IOException($"'{title}' changed while its unverified copy was saved.");
        return Record("component:" + original, path, fingerprint, original);
    }

    private static AgentUnverifiedCopy Record(string reference, string path, FileFingerprint fingerprint, string? original)
    {
        var copy = new AgentUnverifiedCopy(reference, path, fingerprint.Sha256.ToLowerInvariant(), fingerprint.Length, original);
        AtomicFile.Write(path + AgentUnverifiedCopy.RecordSuffix, JsonSerializer.SerializeToUtf8Bytes(copy, JsonSerializerOptions.Web),
            flushToDisk: true);
        return copy;
    }

    private static (string Path, FileFingerprint Fingerprint) Write(ModelDoc2 source, string title, int type, string? named,
        string backupRoot, Action requireHolding, Action<string, Action>? wrapSave)
    {
        var folder = Path.Combine(backupRoot, AgentUnverifiedCopy.Folder);
        Directory.CreateDirectory(folder);
        var extension = type switch
        {
            (int)swDocumentTypes_e.swDocASSEMBLY => ".sldasm",
            (int)swDocumentTypes_e.swDocDRAWING => ".slddrw",
            _ => ".sldprt",
        };
        // A copy of a named document is found by its name; the suffix keeps it apart from the open document's own file name.
        var stem = named is null ? "" : Path.GetFileNameWithoutExtension(named.Length != 0 ? named : title);
        var path = Path.Combine(folder, (named is null ? "copy-" + Guid.NewGuid().ToString("N")
            : string.Concat(stem.AsSpan(0, Math.Min(stem.Length, 60)), ".before-", Guid.NewGuid().ToString("N").AsSpan(0, 8))) + extension);
        void SaveCopy()
        {
            var model = source.Extension;
            try
            {
                int errors = 0, warnings = 0;
                const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                requireHolding();
                if (!model.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || !File.Exists(path))
                    throw new IOException(string.Create(CultureInfo.InvariantCulture,
                        $"SolidWorks could not save an unverified copy of '{title}' (errors {errors}, warnings {warnings})."));
            }
            finally { ComObjects.Release(model); }
        }
        if (wrapSave is null)
            SaveCopy();
        else
            wrapSave(path, SaveCopy);
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            stream.Flush(flushToDisk: true);
        var fingerprint = FileFingerprint.Read(path);
        if (fingerprint.Length == 0)
            throw new IOException($"SolidWorks saved an empty copy of '{title}'.");
        return (path, fingerprint);
    }
}
