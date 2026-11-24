using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    internal static AgentDocumentCheckpoint CaptureCheckpoint(ISldWorks app, AgentDocumentState expected,
        string checkpointRoot, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel) =>
        CaptureCheckpoint(app, expected, checkpointRoot, hidden, null, null, cancel);

    internal static AgentDocumentCheckpoint CaptureCheckpoint(ISldWorks app, AgentDocumentState expected,
        string checkpointRoot, HiddenDoc<ModelDoc2> hidden, Func<bool>? isHolding, Action<string, Action>? saveCopy,
        CancellationToken cancel)
    {
        using var document = Resolve(app, expected.DocumentRef);
        if (document.State != expected)
            throw new IOException("The live document changed after its scope was observed.");
        RequireCheckpointPart(document.Model, expected);
        var initialDisk = expected.Path.Length == 0 ? null : LivePartWritePreflight.ReadFile(expected.Path);
        var initialInventory = Inventory(app);
        var initialActive = ActiveReference(app);
        var baseline = ReadCheckpointContent(document.Model, expected.Configuration!, cancel);
        var kind = BodyCount((PartDoc)document.Model);
        using var geometry = kind == 0 ? null : LiveStepGeometry.Capture((PartDoc)document.Model);

        var id = "checkpoint-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(checkpointRoot, id);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".sldprt");
        if (Path.Exists(path))
            throw new IOException("The private native checkpoint destination is occupied.");
        RequireHold();
        if (saveCopy is null)
            SaveCopy();
        else
            saveCopy(path, SaveCopy);

        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            file.Flush(flushToDisk: true);
        var captured = LivePartWritePreflight.ReadFile(path);
        if (captured.Length == 0)
            throw new IOException("SolidWorks produced an empty native checkpoint.");
        RequireHold();
        _ = hidden.With(path, copy =>
        {
            var configuration = KitReader.ActiveConfigurationOf(copy, DocType.Part);
            if (copy is not PartDoc copiedPart || configuration != expected.Configuration ||
                BodyCount(copiedPart) != kind || geometry?.Matches(copiedPart) == false ||
                ReadCheckpointContent(copy, configuration!, cancel) != baseline)
                throw new IOException("The reopened native checkpoint does not match the observed live feature, sketch and body evidence.");
            return true;
        }, cancel, allowedOpenWarnings: 0);

        if (Observe(app, document.Model) != expected ||
            ReadCheckpointContent(document.Model, expected.Configuration!, cancel) != baseline ||
            geometry?.Matches((PartDoc)document.Model) == false ||
            (initialDisk is not null && LivePartWritePreflight.ReadFile(expected.Path) != initialDisk) ||
            ActiveReference(app) != initialActive ||
            !initialInventory.ToHashSet().SetEquals(Inventory(app)) ||
            LivePartWritePreflight.ReadFile(path) != captured)
            throw new IOException("The checkpoint or SolidWorks state changed during native capture verification.");

        RequireHold();
        var checkpoint = new AgentDocumentCheckpoint(id, expected, ManualRecovery, path, captured.Sha256,
            ContentHash(baseline), initialDisk,
            [
                "native copy reopened with the source configuration",
                "feature inventory, displayed dimensions, custom properties and supported sketch geometry and relations matched",
                kind == 0 ? "both parts reported zero bodies" : "single solid topology and in-place coincidence matched",
                "live identity, stamp, dirty state, active document and inventory were preserved",
                initialDisk is null ? "the source remained untitled" : "the source disk identity and bytes were unchanged",
            ],
            ["independent comparison covers the listed observations. Detailed definitions of arbitrary features and transient UI state are outside that coverage."]);
        AtomicFile.Write(Path.Combine(directory, "checkpoint.json"),
            JsonSerializer.SerializeToUtf8Bytes(checkpoint, JsonSerializerOptions.Web), flushToDisk: true);
        return checkpoint;

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (isHolding?.Invoke() == false)
                throw new IOException("SolidWorks input was released during native checkpoint capture.");
        }

        void SaveCopy()
        {
            var extension = document.Model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                if (!extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                    throw new IOException($"SolidWorks could not capture the private native checkpoint ({errors}/{warnings}).");
            }
            finally { ComObjects.Release(extension); }
        }
    }

    internal static void ValidateCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint, CancellationToken cancel = default)
    {
        using var live = Resolve(app, checkpoint.Document.DocumentRef);
        if (live.State != checkpoint.Document ||
            LivePartWritePreflight.ReadFile(checkpoint.CopyPath).Sha256 != checkpoint.Sha256 ||
            (checkpoint.SourceDisk is not null && LivePartWritePreflight.ReadFile(live.State.Path) != checkpoint.SourceDisk) ||
            ContentHash(ReadCheckpointContent(live.Model, live.State.Configuration!, cancel)) != checkpoint.LiveContentSha256 ||
            Observe(app, live.Model) != checkpoint.Document)
            throw new IOException("The checkpoint no longer matches the approved live identity, state or verified copy.");
    }

    internal static void RequireCheckpointPart(ModelDoc2 model, AgentDocumentState state)
    {
        if (model is not PartDoc || !state.Visible || string.IsNullOrEmpty(state.Configuration) ||
            ComObjects.AsStrings(model.GetConfigurationNames()) is not [var config] || config != state.Configuration)
            throw new IOException("The native checkpoint requires a visible part with one configuration.");
        var extension = model.Extension;
        try
        {
            if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The native checkpoint needs a fully rebuilt part without diagnostics or external references.");
        }
        finally { ComObjects.Release(extension); }
    }

    private static string? ActiveReference(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Observe(app, model).DocumentRef : null; }
        finally { ComObjects.Release(active); }
    }

    internal static int BodyCount(PartDoc part)
    {
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swAllBodies, false));
        try { return bodies.Length; }
        finally
        {
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
    }

    internal static string ReadCheckpointContent(ModelDoc2 model, string configuration, CancellationToken cancel)
    {
        var content = ReadModelContent.Capture(model, configuration, cancel);
        var structure = LivePartStructure.Capture(model, cancel, compareRelations: true);
        return JsonSerializer.Serialize(new
        {
            content.Features,
            content.Properties,
            Dimensions = content.Dimensions.Select(row => row with { Name = WithoutDocument(row.Name) })
                .OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Value),
            Structure = structure,
        });
    }

    private static string WithoutDocument(string name)
    {
        var separator = name.LastIndexOf('@');
        return separator > name.IndexOf('@') ? name[..separator] : name;
    }

    private static string ContentHash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
