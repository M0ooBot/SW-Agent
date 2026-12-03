using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    private static AgentDocumentCheckpoint CaptureAssemblyCleanupCheckpoint(ISldWorks app, AgentDocumentState expected,
        string root, HiddenDoc<ModelDoc2> hidden, Func<bool> isHolding, OwnedArtifact witness, CancellationToken cancel,
        StageTiming? timing = null)
    {
        using var elapsed = timing?.Measure("captureCheckpoint");
        using var document = Resolve(app, expected.DocumentRef);
        if (document.State != expected || document.Model is not AssemblyDoc assembly || expected.Path.Length != 0 ||
            ComObjects.AsStrings(document.Model.GetConfigurationNames()) is not [var configuration] ||
            configuration != expected.Configuration)
            throw new IOException("The assembly cleanup checkpoint requires the exact owned untitled assembly with one configuration.");

        var references = AgentAssemblyReferences.Read(assembly, identities: null, cancel);
        if (references.Any(item => item.Virtual || !AgentAssemblyReferences.IsSavedReference(item.Path)))
            throw new IOException("The assembly has a component reference that cannot be captured without a native save prompt.");
        var savedFiles = references.Select(item => item.Path).Distinct(PathIdentity.Comparer)
            .ToDictionary(path => path, LivePartWritePreflight.ReadFile, PathIdentity.Comparer);
        var initial = Inventory(app).ToHashSet();
        var active = ActiveReference(app);
        var baseline = timing.Time("readBaselineContent", () => AgentAssemblyReferences.Content(document.Model, cancel));
        var id = "checkpoint-" + Guid.NewGuid().ToString("N");
        var directory = Path.Combine(root, id);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".sldasm");
        RequireHold();
        witness.WithCheckpointCopy(path, () =>
        {
            using var saveElapsed = timing?.Measure("saveCopy");
            var extension = document.Model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                // The timing start can write to disk. Recheck the hold before dispatching the save.
                if (timing is not null)
                    RequireHold();
                if (!extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                    throw new IOException($"SolidWorks could not capture the private assembly checkpoint ({errors}/{warnings}).");
            }
            finally { ComObjects.Release(extension); }
        });
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            file.Flush(flushToDisk: true);
        var captured = LivePartWritePreflight.ReadFile(path);
        if (captured.Length == 0)
            throw new IOException("SolidWorks produced an empty assembly checkpoint.");
        RequireHold();
        using (timing?.Measure("withHiddenCopy"))
        {
            _ = hidden.With(path, copy =>
            {
                if (timing.Time("readReopenedContent", () => AgentAssemblyReferences.Content(copy, cancel)) != baseline)
                    throw new IOException("The reopened assembly copy does not match the owned document's feature, equation and occurrence evidence.");
                return true;
            }, cancel, allowedOpenWarnings: 0, retainedDependencies: savedFiles.Keys.ToHashSet(PathIdentity.Comparer),
                allowVisibleRetainedDependencies: true, timing: timing?.At("hiddenCopy"),
                beforeOpen: timing is null ? null : RequireHold);
        }
        if (Observe(app, document.Model) != expected ||
            timing.Time("readFinalLiveContent", () => AgentAssemblyReferences.Content(document.Model, cancel)) != baseline ||
            ActiveReference(app) != active || !initial.SetEquals(Inventory(app)) ||
            savedFiles.Any(item => LivePartWritePreflight.ReadFile(item.Key) != item.Value) ||
            LivePartWritePreflight.ReadFile(path) != captured)
            throw new IOException("The assembly copy or the open SolidWorks session changed during checkpoint verification.");
        RequireHold();
        var checkpoint = new AgentDocumentCheckpoint(id, expected, ManualRecovery, path, captured.Sha256, ContentHash(baseline), null,
        [
            "native assembly copy reopened in the same SolidWorks session",
            "features, displayed dimensions, properties, equations and active occurrence evidence matched",
            "the open document inventory and component file identities and bytes were preserved",
        ],
        ["The native assembly copy retains the observed component paths. Unsaved component edits are outside this checkpoint."]);
        AtomicFile.Write(Path.Combine(directory, "checkpoint.json"),
            JsonSerializer.SerializeToUtf8Bytes(checkpoint, JsonSerializerOptions.Web), flushToDisk: true);
        return checkpoint;

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!isHolding())
                throw new IOException("SolidWorks input was released during assembly checkpoint capture.");
        }
    }

    private static void ValidateAssemblyCleanupCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint, CancellationToken cancel,
        StageTiming? timing = null)
    {
        using var elapsed = timing?.Measure("validateCheckpoint");
        using var live = Resolve(app, checkpoint.Document.DocumentRef);
        if (live.State != checkpoint.Document ||
            LivePartWritePreflight.ReadFile(checkpoint.CopyPath).Sha256 != checkpoint.Sha256 ||
            ContentHash(timing.Time("readValidationContent", () => AgentAssemblyReferences.Content(live.Model, cancel))) !=
                checkpoint.LiveContentSha256 ||
            Observe(app, live.Model) != checkpoint.Document)
            throw new IOException("The assembly checkpoint no longer matches the approved live identity, state or verified copy.");
    }
}
