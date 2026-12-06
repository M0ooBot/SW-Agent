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
    /// <returns>The copy.</returns>
    internal static AgentUnverifiedCopy Save(ISldWorks app, AgentDocumentState expected, string backupRoot, Action requireHolding,
        Action<string, Action>? wrapSave = null)
    {
        using var document = AgentDocuments.Resolve(app, expected.DocumentRef);
        if (document.State != expected)
            throw new IOException($"'{expected.Title}' changed before its unverified copy was saved.");
        var folder = Path.Combine(backupRoot, AgentUnverifiedCopy.Folder);
        Directory.CreateDirectory(folder);
        var extension = expected.Type switch
        {
            (int)swDocumentTypes_e.swDocASSEMBLY => ".sldasm",
            (int)swDocumentTypes_e.swDocDRAWING => ".slddrw",
            _ => ".sldprt",
        };
        var path = Path.Combine(folder, "copy-" + Guid.NewGuid().ToString("N") + extension);
        void SaveCopy()
        {
            var model = document.Model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                requireHolding();
                if (!model.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || !File.Exists(path))
                    throw new IOException(string.Create(CultureInfo.InvariantCulture,
                        $"SolidWorks could not save an unverified copy of '{expected.Title}' (errors {errors}, warnings {warnings})."));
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
            throw new IOException($"SolidWorks saved an empty copy of '{expected.Title}'.");
        if (AgentDocuments.Observe(app, document.Model) != expected)
            throw new IOException($"'{expected.Title}' changed while its unverified copy was saved.");
        var copy = new AgentUnverifiedCopy(expected.DocumentRef, path, fingerprint.Sha256.ToLowerInvariant(), fingerprint.Length);
        AtomicFile.Write(path + AgentUnverifiedCopy.RecordSuffix, JsonSerializer.SerializeToUtf8Bytes(copy, JsonSerializerOptions.Web),
            flushToDisk: true);
        return copy;
    }
}
