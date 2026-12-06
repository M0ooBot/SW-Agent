using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    private static AgentDocumentCheckpoint CaptureAssemblyCleanupCheckpoint(ISldWorks app, AgentDocumentState expected,
        HiddenDoc<ModelDoc2> hidden, Action<string> requireHold, OwnedArtifact witness, StageTiming? timing,
        CleanupStageGuard? requireBudget, OwnedCleanupCheckpoint staging, CancellationToken cancel) =>
        CaptureCheckpointWithInput(requireHold, checkInput =>
        {
            using var elapsed = timing?.Measure("captureCheckpoint");
            checkInput("captureCheckpoint");
            using var document = Resolve(app, expected.DocumentRef);
            if (document.State != expected || document.Model is not AssemblyDoc assembly || expected.Path.Length != 0 ||
                ComObjects.AsStrings(document.Model.GetConfigurationNames()) is not [var configuration] ||
                configuration != expected.Configuration)
                throw new IOException("The assembly cleanup checkpoint requires the exact owned untitled assembly with one configuration.");

            var references = CleanupStageBudget.ReadContent(timing, Guard, "readAssemblyReferences",
                () => AgentAssemblyReferences.Read(assembly, identities: null, cancel));
            if (references.Any(item => item.Virtual || !AgentAssemblyReferences.IsSavedReference(item.Path)))
                throw SafetyRules.Attach(new IOException("The assembly has a component reference that cannot be captured without a native save prompt."),
                    SafetyRules.BackupAssemblyCheckpoint);
            var savedFiles = references.Select(item => item.Path).Distinct(PathIdentity.Comparer)
                .ToDictionary(path => path, LivePartWritePreflight.ReadFile, PathIdentity.Comparer);
            var initial = Inventory(app).ToHashSet();
            var active = ActiveReference(app);
            var baseline = CleanupStageBudget.ReadContent(timing, Guard, "readBaselineContent", () => AgentAssemblyReferences.Content(document.Model, cancel));
            var path = staging.CopyPath;
            if (Path.Exists(path))
                throw new IOException("The private native checkpoint destination is occupied.");
            checkInput("saveCopy");
            witness.WithCheckpointCopy(path, () =>
            {
                using var saveElapsed = timing?.Measure("saveCopy");
                var extension = document.Model.Extension;
                try
                {
                    int errors = 0, warnings = 0;
                    const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                    // The timing start can write to disk. Recheck the hold before dispatching the save.
                    Guard("saveCopy", CleanupNativeOperation.Save);
                    var saved = extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings);
                    checkInput("saveCopy");
                    if (!saved || errors != 0 || warnings != 0)
                        throw new IOException($"SolidWorks could not capture the private assembly checkpoint ({errors}/{warnings}).");
                }
                finally { ComObjects.Release(extension); }
            });
            checkInput("sealSavedCopy");
            var captured = staging.SealSavedCopy();
            if (captured.Length == 0)
                throw new IOException("SolidWorks produced an empty assembly checkpoint.");
            checkInput("withHiddenCopy");
            using (timing?.Measure("withHiddenCopy"))
            {
                _ = hidden.With(path, copy =>
                {
                    checkInput("reopen");
                    var reopened = CleanupStageBudget.ReadContent(timing, Guard, "readReopenedContent",
                        () => AgentAssemblyReferences.Content(copy, cancel));
                    checkInput("readReopenedContent");
                    if (reopened != baseline)
                        throw new IOException("The reopened assembly copy does not match the owned document's feature, equation and occurrence evidence.");
                    return true;
                }, cancel, allowedOpenWarnings: 0, retainedDependencies: savedFiles.Keys.ToHashSet(PathIdentity.Comparer),
                    allowVisibleRetainedDependencies: true, timing: timing?.At("hiddenCopy"),
                    beforeOpen: () => Guard("reopen", CleanupNativeOperation.Reopen));
            }
            checkInput("readFinalLiveContent");
            if (Observe(app, document.Model) != expected)
                throw new IOException($"The live document '{expected.Title}' changed during native assembly capture verification.");
            var finalContent = CleanupStageBudget.ReadContent(timing, Guard, "readFinalLiveContent",
                () => AgentAssemblyReferences.Content(document.Model, cancel));
            checkInput("readFinalLiveContent");
            if (finalContent != baseline)
                throw new IOException($"The live document '{expected.Title}' no longer matches its feature, equation and occurrence evidence.");
            if (ActiveReference(app) != active || !initial.SetEquals(Inventory(app)) ||
                savedFiles.Any(item => LivePartWritePreflight.ReadFile(item.Key) != item.Value))
                throw new IOException("The assembly copy or the open SolidWorks session changed during checkpoint verification.");
            checkInput("publishCheckpoint");
            var checkpoint = new AgentDocumentCheckpoint(staging.Id, expected, ManualRecovery, path, captured.Sha256, ContentHash(baseline), null,
            [
                "native assembly copy reopened in the same SolidWorks session",
                "features, displayed dimensions, properties, equations and active occurrence evidence matched",
                "the open document inventory and component file identities and bytes were preserved",
            ],
            ["The native assembly copy retains the observed component paths. Unsaved component edits are outside this checkpoint."]);
            staging.Publish(checkpoint);
            return checkpoint;

            void Guard(string stage, CleanupNativeOperation operation)
            {
                checkInput(stage);
                requireBudget?.Invoke(stage, operation);
            }
        }, cancel);

    private static void ValidateAssemblyCleanupCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint,
        StageTiming? timing, CleanupStageGuard? requireBudget, CancellationToken cancel)
    {
        using var elapsed = timing?.Measure("validateCheckpoint");
        using var live = Resolve(app, checkpoint.Document.DocumentRef);
        if (live.State != checkpoint.Document ||
            ContentHash(CleanupStageBudget.ReadContent(timing, requireBudget, "readValidationContent", () => AgentAssemblyReferences.Content(live.Model, cancel))) !=
                checkpoint.LiveContentSha256 ||
            Observe(app, live.Model) != checkpoint.Document)
            throw new IOException("The assembly checkpoint no longer matches the approved live identity, state or verified copy.");
    }
}
