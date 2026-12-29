using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private JsonObject Files(OutputDirectory work, AgentDocument? live, AgentDocumentCheckpoint? checkpoint, Runtime runtime,
        ScriptParams parameters, Action verifySession)
    {
        var files = ClosedStepInputs.Read(_plan.Evidence["files"]!)!;
        var native = _plan.Route == AgentWritePlan.ClosedEdit;
        using var output = OutputDirectory.Pin(files.OutputFolder, ClosedStepAct.Identity(files.OutputIdentity));
        using var snapshot = ClosedPartSnapshot.Capture(files.Source, ClosedStepAct.Identity(files.SourceState.Identity), work.Path, cancel);
        if (snapshot.Baseline.Length != files.SourceState.Length || snapshot.Baseline.Sha256 != files.SourceState.Sha256)
            throw new IOException("The source bytes changed before backup.");
        using var tree = files.OutputTree is null ? null : StepOutputBackup.Capture(output, work, files.FileName,
            new HashSet<FileObjectIdentity> { snapshot.Baseline.Identity }, files.OutputTree, cancel);
        using var namespaceWatch = native ? null : FileWriteObservation.ArmTree(
            files.OutputTree!.Where(item => !item.IsDirectory).Select(item => Path.Combine(output.Path, item.RelativePath)),
            files.OutputTree!.Where(item => item.IsDirectory).Select(item => Path.Combine(output.Path, item.RelativePath))
                .Prepend(output.Path), cancel);
        namespaceWatch?.CaptureBaseline(cancel);
        var transaction = new StepOutputChange(output, work, files.FileName);
        var original = ClosedStepAct.ExistingState(files.ExistingOutput);
        var manifest = transaction.BackUp(request.ChangeId, files.Source, snapshot.Baseline, snapshot.BackupState,
            snapshot.ModifiedUtc, original, tree);
        var stageLeaf = StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, files.FileName);
        var staged = Path.Combine(work.Path, stageLeaf);
        FileFingerprint? stage = null;
        string? configuration = null;
        ReadModelContent? expectedContent = null;
        try
        {
            var privateSource = checkpoint?.CopyPath ?? snapshot.Snapshot;
            if (_plan.Request.ActiveConfiguration is { } required && _app.GetActiveConfigurationName(privateSource) != required)
                throw new IOException("The private source does not have the approved configuration active.");
            Start();
            if (native)
            {
                _ = WithActivePrivatePart(snapshot.Snapshot, readOnly: true, model =>
                {
                    configuration = KitReader.ActiveConfigurationOf(model, DocType.Part);
                    if (configuration is null || _plan.Request.ActiveConfiguration is { } expected && configuration != expected)
                        throw new IOException("The private part did not open in the approved configuration.");
                    runtime.SaveNative = candidate =>
                    {
                        RequireHolding();
                        if (!ReferenceEquals(model, candidate) || stage is not null || Path.Exists(staged))
                            throw runtime.Reject("Save requires the exact provided private model and one vacant stage.");
                        if (!PathIdentity.Comparer.Equals(model.GetPathName(), snapshot.Snapshot) || !model.IsOpenedReadOnly())
                            throw runtime.Reject("The private model changed its path or open mode.");
                        SaveAs(model, staged, copy: true);
                        stage = FileFingerprint.Read(staged);
                    };
                    _result["result"] = RunSnippet(runtime, model, parameters);
                    if (stage is null)
                        throw new IOException("The snippet did not call Kit.Docs.SaveNativePart(ctx.Document).");
                    if (ReadContent(model, cancel).Content is not { } liveContent)
                        throw new IOException("The edited model could not be sampled.");
                    _result["nativeFeatureCount"] = liveContent.Features.Length;
                    expectedContent = liveContent;
                    return 0;
                });
                if (stage is null || stage.Sha256 == snapshot.Baseline.Sha256 || stage.Identity == snapshot.Baseline.Identity ||
                    stage.Identity == snapshot.SnapshotState.Identity || stage.Identity == snapshot.BackupState.Identity)
                    throw new IOException("The native stage is not independently owned.");
                var reopened = hidden.With(staged, model =>
                {
                    ClosedPartStepExport.RequireOwnedPart(model, staged);
                    return ReadContent(model, cancel);
                }, cancel, allowedOpenWarnings: 0);
                if (reopened.Configuration != configuration || reopened.Content is null ||
                    expectedContent is null || !reopened.Content.SameAs(expectedContent))
                    throw new IOException("The independently reopened native stage does not match the edited model.");
            }
            else
            {
                var prefs = new JournaledPreferences(new SldWorksSettings(_app), journal);
                var protocol = _plan.Request.Params["stepProtocol"]?.GetValue<int>();
                var preferenceActive = false;
                var preferenceUsed = false;
                runtime.Preference = (type, id, value, action) =>
                {
                    if (protocol is not { } approved || preferenceUsed || type != PreferenceType.IntegerValue ||
                        id != (int)swUserPreferenceIntegerValue_e.swStepAP || !value.TryGetInt32(out var actual) || actual != approved)
                        throw runtime.Reject("The requested application preference is outside the approved STEP scope.");
                    preferenceUsed = true;
                    prefs.With(type, id, value, () =>
                    {
                        preferenceActive = true;
                        try { action(); }
                        finally { preferenceActive = false; }
                    }, cancel);
                };
                runtime.ExportPart = (source, destination) =>
                {
                    RequireHolding();
                    if (stage is not null || protocol is not null && !preferenceActive ||
                        !PathIdentity.Comparer.Equals(files.Source, source.WindowsPath) ||
                        !PathIdentity.Comparer.Equals(_plan.Destination, destination.WindowsPath))
                        throw runtime.Reject("Export requires the exact approved STEP source and destination.");
                    stage = IsLoadedExport ? ExportLoaded(staged, _plan.Evidence["loadedExport"]!, _plan.Document.Deserialize<AgentDocumentState>(Wire)!)
                        : WithActivePrivatePart(privateSource, readOnly: true, model =>
                    {
                        var current = KitReader.ActiveConfigurationOf(model, DocType.Part);
                        var expected = live?.State.Configuration ?? _plan.Request.ActiveConfiguration ?? current;
                        if (expected is null)
                            throw new IOException("The export configuration could not be established.");
                        ClosedPartStepExport.WriteOwned(model, staged, expected, allowEquations: _plan.Waives(SafetyRules.ScopeStepEquations));
                        return FileFingerprint.Read(staged);
                    }, allowDependencies: _plan.Waives(SafetyRules.ScopeStepExternalReferences));
                };
                _result["result"] = RunSnippet(runtime, live?.Model, parameters);
            }
            if (runtime.Denied || stage is not { } saved || saved.Length <= 0 || FileFingerprint.Read(staged) != saved)
                throw new IOException("The snippet did not produce a verified stage through the checked Kit boundary.");
            // SPEC/12: an export is not checked here. The check inside the publication below repeats all of this, the checkpoint
            // validation included, and nothing in between leaves anything on the user's files or session.
            if (native)
                CheckProtected();
            if (namespaceWatch is not null)
                ClosedStepAct.RequireCompleteScriptObservation(namespaceWatch.Verify(cancel), report);
            RequireHolding();
            // Full preflight needs an exclusive filesystem probe. Run it before Publish acquires
            // the exact original for rename. The callbacks recheck the scope with that handle held.
            if (native)
                Recheck();
            else
                RecheckBeforePublishing(CheckProtected);
            manifest = transaction.Publish(manifest, () =>
            {
                RequireHolding();
                // SPEC/11 §6.3: with proof.export-ownership waived, the documents whose indirect references the preflight could not
                // inspect do not stop the publication; a new one does, and a document that visibly holds the destination or the
                // closed source still does.
                var uninspected = AgentWritePreflight.WaivedOwnershipGaps(_plan, _plan.Evidence);
                RequireOutputClosed(Path.Combine(files.OutputFolder, files.FileName), uninspected);
                if (!native && live is null)
                    RequireOutputClosed(files.Source, uninspected);
                CheckProtected();
            }, () =>
            {
                RequireHolding();
                verifySession();
                if (!native)
                    StepOutputBackup.Check(tree, output.Path, files.FileName, present: false, requireApproved: true, report, cancel);
            }, expectedStage: new(saved.Identity, saved.Length, saved.Sha256));
            Verify();
            manifest = transaction.Verify(manifest, () =>
            {
                verifySession();
                snapshot.VerifyCopies();
                tree?.VerifyArchive(CancellationToken.None);
                if (!native)
                {
                    StepOutputBackup.Check(tree, output.Path, files.FileName, present: true, requireApproved: false, report, CancellationToken.None);
                    RequireUnchangedSource();
                }
            });
            var result = transaction.Report(manifest);
            result["verification"] = new JsonObject
            {
                ["protectedSessionUnchanged"] = true,
                ["stageHashMatched"] = true,
                ["nativeStageIndependentlyReopened"] = native,
                ["sourcePreserved"] = !native,
                ["geometryIntent"] = "agent acceptance required",
            };
            return result;
        }
        catch
        {
            ClosedStepAct.InspectFailedWrite("(session)", verifySession, report);
            if (!native)
                ClosedStepAct.InspectFailedWrite(files.Source, RequireUnchangedSource, report);
            if (namespaceWatch is not null)
                ClosedStepAct.InspectFailedWrite(output.Path, () => ClosedStepAct.RequireCompleteScriptObservation(
                    namespaceWatch.Verify(CancellationToken.None), report), report);
            throw;
        }

        void CheckProtected()
        {
            verifySession();
            RequireUnchangedSource();
            snapshot.VerifyCopies();
            if (checkpoint is not null)
                AgentDocuments.ValidateCheckpoint(_app, checkpoint);
        }

        void RequireUnchangedSource()
        {
            if (!snapshot.VerifySource(CancellationToken.None).IsUnchanged(snapshot.Baseline))
                throw new IOException("The source changed or its continuous observation was lost.");
        }
    }

    // SPEC/11 §6.3 item 4: exports the loaded part itself by a SaveAs3 copy to STEP, without activating it or making it visible
    // and without a checkpoint. S0c showed the STEP translator writes the target's own body, unsaved edits included, whichever
    // document is active, on 2024 SP5 and 2026 SP1.1 (docs/spikes/11-hidden-export.md); other formats are not qualified. The
    // STEP must hold the part's solid body count, read back from the file, and the part and the session must be unchanged.
    private FileFingerprint ExportLoaded(string staged, JsonNode evidence, AgentDocumentState expected)
    {
        RequireHolding();
        using var target = AgentDocuments.Resolve(_app, evidence["documentRef"]!.GetValue<string>());
        if (target.State != expected)
            throw new IOException("The loaded part changed after preflight.");
        var bodies = StepBodyCount.Solids(target.Model);
        if (bodies != evidence["solidBodies"]!.GetValue<int>() || bodies == 0)
            throw new IOException($"The loaded part has {bodies} visible solid bodies; preflight observed {evidence["solidBodies"]}.");
        if (Path.Exists(staged))
            throw new IOException("The private STEP output must be new.");
        SaveAs(target.Model, staged, copy: true);
        // The translator writes the active document's geometry in some cases (S0c): the body count and the vertex extents catch a
        // file written from another document.
        var written = StepBodyCount.RequireMatch(staged, target.Model, expected.Path);
        if (AgentDocuments.Observe(_app, target.Model) != expected)
            throw new IOException("The loaded part's state changed during the export.");
        if (_plan.Evidence["loadedExport"] is not null)
            _result["loadedExport"] = new JsonObject { ["solidBodies"] = bodies, ["stepSolidBodies"] = written };
        if (expected.Dirty)
            _warnings.Add($"'{expected.Path}' had unsaved changes; the STEP file includes them, and the saved part file does not.");
        return FileFingerprint.Read(staged);
    }

    // SaveAs3's neutral-format translator requires the exact private model to be active.
    // Compare COM identity and the complete inventory before operating on or closing it. allowDependencies: the plan waived
    // scope.step-external-references (SPEC/11 §6.3 item 3), so the private copy may reference other files.
    private T WithActivePrivatePart<T>(string path, bool readOnly, Func<ModelDoc2, T> work, bool allowDependencies = false)
    {
        RequireHolding();
        using var ui = new UiDocumentScope();
        var before = ui.Inventory(_app);
        var previous = ui.Active(_app);
        var stem = Path.GetFileNameWithoutExtension(path);
        if (before.Any(doc => PathIdentity.Comparer.Equals(stem, Path.GetFileNameWithoutExtension(doc.Title)) ||
            PathIdentity.Comparer.Equals(stem, Path.GetFileNameWithoutExtension(doc.Path))))
            throw new IOException("The private part has an ambiguous activation name.");
        if (previous is not null)
            CreatedPartWrite.ResolveCloseTitle(before, previous);
        if (!allowDependencies)
            WritePreflight.RequireClosedIndependentPart(_app, path);
        else
            WritePreflight.RequireFileAvailable(path);
        var options = swOpenDocOptions_e.swOpenDocOptions_Silent;
        if (readOnly)
            options |= swOpenDocOptions_e.swOpenDocOptions_ReadOnly;
        int errors = 0, warnings = 0;
        var opened = _app.OpenDoc6(path, (int)swDocumentTypes_e.swDocPART, (int)options, "",
            ref errors, ref warnings);
        try
        {
            if (opened is not ModelDoc2 model || model is not PartDoc ||
                !PathIdentity.Comparer.Equals(path, model.GetPathName()) || model.IsOpenedReadOnly() != readOnly)
                throw new IOException($"SolidWorks did not return the exact private part ({errors}/{warnings}).");
            var owned = ui.Identify(model);
            // allowDependencies (SPEC/11 §6.3 item 3): opening the private copy loads the files it references when they are not open
            // already (SolidWorks reports an in-context base loaded this way as visible, though it has no window). They belong to
            // this open: they are reported and closed with the private part.
            UiDocument[] loadedReferences = allowDependencies
                ? [.. ui.Inventory(_app).Where(doc => doc.Identity != owned.Identity && !before.Contains(doc))]
                : [];
            if (before.Any(doc => doc.Identity == owned.Identity) || !HasExactInventory() || loadedReferences.Any(doc => doc.Path.Length == 0))
            {
                report(new("artifactRetained", path, "The private part or its dependencies require inspection."));
                throw new IOException("The private open did not establish one exact new standalone part.");
            }
            if (loadedReferences.Length != 0)
                report(new("snapshotReferencesLoaded", path, "Opening the private copy loaded its references from their saved files: " +
                    string.Join(", ", loadedReferences.Select(doc => $"'{doc.Path}'{(IsVisible(doc) ? " (reported visible)" : " (hidden)")}")) +
                    ". They were closed with it."));
            T result;
            try
            {
                // A part with external references whose reference is open and changed opens needing a rebuild (NeedsRegen).
                // SolidWorks updates it from the open reference when it exports (measured: the STEP has the reference's unsaved
                // state), which the scope.export-dirty-dependency waiver says.
                const int referenceWarnings = (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen;
                if (!model.Visible || errors != 0 || (warnings & ~(allowDependencies ? referenceWarnings : 0)) != 0)
                    throw new IOException($"The controlled private open reported errors {errors}, warnings {warnings}, or an invisible model.");
                if ((warnings & referenceWarnings) != 0)
                    report(new("snapshotNeedsRebuild", path, "SolidWorks reported that the private copy needs a rebuild against a changed open reference. " +
                        "The export takes that reference as it is open, unsaved changes included."));
                if (ui.Active(_app) != owned)
                    Activate(owned);
                RequireHolding();
                result = work(model);
            }
            catch
            {
                ClosedStepAct.InspectFailedWrite(path, Restore, report);
                throw;
            }
            Restore();
            return result;

            void Restore()
            {
                if (!hold.IsHolding || !HasExactInventory() || ui.Identify(model) != owned || ui.Active(_app) != owned)
                {
                    report(new("artifactRetained", path, "The worker could not prove safe closure of the private model."));
                    throw new IOException("Input, activation, or private ownership changed. The private model was retained.");
                }
                CreatedPartWrite.ResolveCloseTitle(ui.Inventory(_app), owned);
                _app.CloseDoc(owned.Title);
                // References the private open loaded are released with it; one still loaded is closed here, as this open's own.
                foreach (var reference in loadedReferences.Where(doc => ui.Inventory(_app).Contains(doc)))
                {
                    CreatedPartWrite.ResolveCloseTitle(ui.Inventory(_app), reference);
                    _app.CloseDoc(reference.Title);
                }
                if (!before.ToHashSet().SetEquals(ui.Inventory(_app)))
                    throw new IOException("SolidWorks did not close exactly the private part and the references it loaded.");
                if (previous is not null && ui.Active(_app) != previous)
                    Activate(previous);
                if (ui.Active(_app) != previous)
                    throw new IOException("The pre-existing active document could not be verified after private cleanup.");
            }

            bool HasExactInventory() => before.Append(owned).Concat(loadedReferences).ToHashSet().SetEquals(ui.Inventory(_app));

            // An open document is visible unless SolidWorks says otherwise; it is found by its identity in this observation.
            bool IsVisible(UiDocument doc)
            {
                var documents = ComObjects.AsArray(_app.GetDocuments());
                try
                {
                    return !documents.OfType<ModelDoc2>().Any(item => ui.Identify(item).Identity == doc.Identity && !item.Visible);
                }
                finally
                {
                    foreach (var item in documents)
                        ComObjects.Release(item);
                }
            }
        }
        finally { ComObjects.Release(opened); }

        void Activate(UiDocument target)
        {
            RequireHolding();
            CreatedPartWrite.ResolveCloseTitle(ui.Inventory(_app), target);
            var error = 0;
            var activated = _app.ActivateDoc3(target.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
            try
            {
                if (error != 0 || activated is not ModelDoc2 model || ui.Identify(model) != target || ui.Active(_app) != target)
                    throw new IOException($"SolidWorks did not activate the exact approved document ({error}).");
            }
            finally { ComObjects.Release(activated); }
        }
    }

    // SPEC/11 §6.5: a first save starts from the verified checkpoint, or, at recovery level unverified-copy, from the unverified copy;
    // then the reduced verification compares the copy and the saved file by body count and solid only, since the content reader is
    // what could not cover this part.
    private JsonObject FirstSave(OutputDirectory work, AgentDocument live, AgentDocumentCheckpoint? checkpoint, CheckpointBaseline held,
        AgentUnverifiedCopy? unverified, Runtime runtime, ScriptParams parameters, Action verifyBystanders)
    {
        var reduced = _plan.VerificationReduced;
        var source = (checkpoint, unverified) switch
        {
            ({ } verified, null) when !reduced => (Id: (string?)verified.CheckpointId, Copy: verified.CopyPath, Sha256: verified.Sha256),
            (null, { } copy) when reduced && _plan.RecoveryLevel == RecoveryLevels.UnverifiedCopy => (Id: null, Copy: copy.CopyPath, Sha256: copy.Sha256),
            _ => throw new IOException("The first save has no recovery copy for its declared recovery level."),
        };
        const string reservationLeaf = "first-save-reservation.sldprt";
        var destination = _plan.Destination!;
        var leaf = Path.GetFileName(destination);
        var folder = Path.GetDirectoryName(destination)!;
        var expectedDirectory = _plan.Evidence["outputIdentity"]!.Deserialize<WriteFileIdentity>(Wire)!;
        var outputTree = _plan.Evidence["outputTree"]!.Deserialize<WriteOutputEntry[]>(Wire)!;
        using var output = OutputDirectory.Pin(folder, ClosedStepAct.Identity(expectedDirectory));
        using var siblings = StepOutputBackup.Capture(output, work, leaf, new HashSet<FileObjectIdentity>(), outputTree, cancel);
        var previous = outputTree.SingleOrDefault(item => PathIdentity.Comparer.Equals(item.RelativePath, leaf));
        using var prior = previous is null ? null : output.Open(leaf);
        FileFingerprint? archived = null;
        var priorArchivePath = Path.Combine(work.Path, "prior-destination.sldprt");
        if (previous is not null && prior is not null)
        {
            if (prior.State.Identity != ClosedStepAct.Identity(previous.Identity) || prior.State.Length != previous.Length ||
                prior.State.Sha256 != previous.Sha256 || prior.LastWriteUtc != previous.LastWriteUtc)
                throw new IOException("The existing native destination changed before backup.");
            prior.CopyBackup(priorArchivePath);
            archived = FileFingerprint.Read(priorArchivePath);
            if (archived.Identity == prior.State.Identity || archived.Length != prior.State.Length || archived.Sha256 != prior.State.Sha256)
                throw new IOException("The previous native destination backup could not be verified.");
            report(new("backupRetained", priorArchivePath, "The approved previous native destination was copied and verified."));
        }
        var staged = Path.Combine(work.Path, reservationLeaf);
        ClosedPartSnapshot.Copy(source.Copy, staged);
        var configuration = live.State.Configuration
            ?? throw new IOException("The live native configuration could not be established.");
        // SPEC/12: with a checkpoint, the saved file is compared with what the capture read, as in a first-save set; the check just
        // before the save compares the live part with that checkpoint again. Without one, the part is read here.
        var expectedContent = reduced ? null : held.Content ?? throw new IOException("The checkpoint kept no content to compare.");
        var bodyCount = checkpoint is null ? AgentDocuments.BodyCount((PartDoc)live.Model) : held.BodyCount;
        using var read = checkpoint is not null || bodyCount == 0 ? null : LiveStepGeometry.Capture((PartDoc)live.Model);
        var geometry = checkpoint is null ? read : held.Geometry;
        using var reservation = work.Open(reservationLeaf);
        if (!string.Equals(reservation.State.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The native recovery copy and first-save reservation differ.");
        var original = reservation.State.Identity;
        var scope = new JsonObject
        {
            ["document"] = JsonSerializer.SerializeToNode(live.State, Wire),
            ["checkpointId"] = source.Id,
            ["unverifiedCopy"] = unverified?.CopyPath,
            ["destination"] = destination,
            ["reservation"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(original), Wire),
            ["previousDestination"] = JsonSerializer.SerializeToNode(previous, Wire),
            ["previousDestinationArchive"] = JsonSerializer.SerializeToNode(archived, Wire),
        };
        AtomicFile.Write(Path.Combine(work.Path, "agent-first-save-intent.json"),
            JsonSerializer.SerializeToUtf8Bytes(scope, Wire), flushToDisk: true);
        using var witness = new NativeSaveWitness(_app, work.Path, "agent-first-save-observed.json", destination,
            live.State.DocumentRef, checkpoint, report, cancel);
        var lockLeaf = "~$" + leaf;
        var lockPath = Path.Combine(folder, lockLeaf);
        FileObjectIdentity? nativeLock = null;
        var savedFolders = outputTree.Where(item => item.IsDirectory)
            .Select(item => Path.Combine(folder, item.RelativePath)).Prepend(folder).ToArray();
        using var outputWatch = FileWriteObservation.ArmDirectories(outputTree.Where(item => item.IsDirectory)
            .Select(item => Path.Combine(folder, item.RelativePath)).Prepend(folder), cancel);
        outputWatch.CaptureBaseline(cancel);
        FirstSaveDestinationResult? checkedDestination = null;
        runtime.FirstSavePart = (title, path) =>
        {
            RequireHolding();
            if (witness.Entered || title != live.State.Title || !PathIdentity.Comparer.Equals(destination, path.WindowsPath))
                throw runtime.Reject("First save requires the exact approved untitled title and native destination.");
            if (checkpoint is not null)
                AgentDocuments.ValidateCheckpoint(_app, checkpoint);
            else if (AgentDocuments.Observe(_app, live.Model) != live.State)
                throw new IOException("The live part changed after its unverified copy was saved.");
            checkedDestination = RequireFirstSaveClosed(destination, live.Model);
            siblings.RequireCoverage(report, cancel);
            StepOutputBackup.Check(siblings, folder, leaf, present: prior is not null, requireApproved: true, report, cancel);
            ClosedStepAct.RequireCompleteScriptObservation(outputWatch.Verify(cancel), report);
            if (prior is not null)
            {
                if (prior.State != prior.ReadCurrentState() || archived != FileFingerprint.Read(priorArchivePath))
                    throw new IOException("The approved previous destination or its backup changed.");
                prior.MoveNoReplace(work, "prior-destination-escrow.sldprt");
            }
            reservation.MoveNoReplace(output, leaf);
            reservation.Dispose();
            witness.Pin(output, original);
            report(new("artifactRetained", destination, "The owned native first-save reservation was published."));
            if (output.Find(leaf) != original)
                throw new IOException("The first-save reservation changed before saving.");
            if (Path.Exists(lockPath))
                throw new IOException("The native lock entry appeared before the approved SolidWorks save.");
            RequireHolding();
            witness.Entered = true;
            SaveAs(live.Model, destination, copy: false);
            if (Path.Exists(lockPath))
            {
                var attributes = File.GetAttributes(lockPath);
                if ((attributes & (FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Hidden)
                    throw new IOException("The lock entry created during the native save is not an ordinary hidden SolidWorks lock file.");
                nativeLock = output.Find(lockLeaf) ?? throw new IOException("The expected SolidWorks lock entry changed after saving.");
                using var checkedLock = output.PinForInPlaceEdit(lockLeaf, nativeLock.Value);
                report(new("nativeLockObserved", lockPath, "The exact hidden, singly linked lock entry appeared during the approved SolidWorks save. Its content is outside the comparison."));
            }
            witness.Record(live, original, savedFolders);
        };
        try { return ExecuteAndVerify(); }
        catch
        {
            witness.Reconcile();
            ClosedStepAct.InspectFailedWrite(folder, CheckSiblings, report);
            throw;
        }

        JsonObject ExecuteAndVerify()
        {
            Start();
            _result["result"] = RunSnippet(runtime, live.Model, parameters);
            Verify();
            if (runtime.Denied || witness.SealedSave is not { } savedDisk)
                throw new IOException("The snippet did not complete a checked first native save.");
            witness.RequireContinuous();
            verifyBystanders();
            var current = AgentDocuments.Observe(_app, live.Model);
            using var observed = AgentDocuments.Resolve(_app, current.DocumentRef);
            var verifiedCopy = Path.Combine(work.Path, $"verify-first-save-{Guid.NewGuid():N}.sldprt");
            ClosedPartSnapshot.Copy(destination, verifiedCopy);
            var verifyState = LivePartWritePreflight.ReadFile(verifiedCopy);
            if (verifyState.Length != savedDisk.Length || verifyState.Sha256 != savedDisk.Sha256)
                throw new IOException("The independently archived first-save result differs from the saved bytes.");
            var reopened = hidden.With(verifiedCopy, copy => NativeMatches(copy), cancel, allowedOpenWarnings: 0);
            siblings.VerifyArchive(cancel);
            CheckSiblings();
            if (observed.State != current || current.DocumentRef != live.State.DocumentRef || current.Dirty ||
                !PathIdentity.Comparer.Equals(current.Path, destination) || output.Find(leaf) != original || savedDisk.Length <= 0 ||
                !reopened || !LiveMatches() || LivePartWritePreflight.ReadFile(verifiedCopy) != verifyState ||
                LivePartWritePreflight.ReadFile(destination) != savedDisk ||
                archived is not null && archived != FileFingerprint.Read(priorArchivePath))
                throw new IOException("The saved native file or live identity remap could not be verified.");
            witness.RequireContinuous();
            return new JsonObject
            {
                ["summary"] = "Saved and independently verified the first native file for the approved untitled part.",
                ["document"] = JsonSerializer.SerializeToNode(current, Wire),
                ["documentRef"] = current.DocumentRef,
                ["previousDocumentRef"] = live.State.DocumentRef,
                ["nativePath"] = destination,
                ["nativeSha256"] = savedDisk.Sha256,
                ["destinationWasVacant"] = checkedDestination!.Vacant,
                ["unreadDocuments"] = new JsonArray([.. checkedDestination.Unread.Select(name => (JsonNode?)JsonValue.Create(name))]),
                ["unreadRisk"] = checkedDestination.Unread.Length != 0 ? WritePreflight.UnreadRisk : null,
                ["destinationNotes"] = new JsonArray([.. checkedDestination.Notes.Select(note => (JsonNode?)JsonValue.Create(note))]),
                ["previousDestinationBackup"] = archived is null ? null : priorArchivePath,
                ["savedVerificationCopy"] = verifiedCopy,
                ["verification"] = new JsonObject
                {
                    ["stateRemapVerified"] = true,
                    ["bystandersPreserved"] = true,
                    ["nativeStageIndependentlyReopened"] = true,
                    ["featureSketchAndBodyEvidenceMatched"] = reduced ? null : true,
                    ["bodyCountAndSolidMatched"] = reduced ? true : null,
                    ["skippedComparisons"] = reduced ? JsonSerializer.SerializeToNode(_plan.SkippedComparisons, Wire) : null,
                    ["nativeLockObservation"] = nativeLock is null ? null :
                        "The newly created hidden lock leaf was checked for identity, type, and link count. Its content was not compared.",
                },
            };
        }

        void CheckSiblings()
        {
            if (nativeLock is { } identity)
            {
                using var checkedLock = output.PinForInPlaceEdit(lockLeaf, identity);
                if ((File.GetAttributes(lockPath) & (FileAttributes.Hidden | FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Hidden)
                    throw new IOException("The SolidWorks lock entry changed after the approved native save.");
            }
            StepOutputBackup.Check(siblings, folder, leaf, present: witness.Entered, requireApproved: true,
                report, CancellationToken.None, verifiedNativeLock: nativeLock is null ? null : lockLeaf);
        }

        bool LiveMatches()
        {
            // The last read of the live part after the save, apart in the timing log.
            using var phase = JobMeasurements.Phase("nativeMatches");
            return NativeMatches(live.Model);
        }

        bool NativeMatches(ModelDoc2 model) => model is PartDoc part &&
            KitReader.ActiveConfigurationOf(model, DocType.Part) == configuration && AgentDocuments.BodyCount(part) == bodyCount &&
            geometry?.Matches(part) != false &&
            (expectedContent is null || AgentDocuments.ReadCheckpointContent(model, configuration, cancel) == expectedContent);
    }

    // SPEC/11 §6.5: at recovery level disk-backup the live save has no checkpoint; its recovery is the backup of the file it replaces,
    // and its verification, which reopens the saved file and compares it with the live model, is unchanged.
    private JsonObject LiveSave(OutputDirectory work, AgentDocument live, AgentDocumentCheckpoint? checkpoint, Runtime runtime,
        ScriptParams parameters, Action verifyBystanders)
    {
        if ((checkpoint is null) != (_plan.RecoveryLevel == RecoveryLevels.DiskBackup))
            throw new IOException("The live save has no recovery for its declared recovery level.");
        const string saveCoverage = "The file identity stayed pinned against replacement. From release of the pre-save observer until the post-save observer was armed, " +
            "including the Save3 call, the worker could not distinguish a competing in-place write from SolidWorks' own writes. " +
            "The saved bytes were independently reopened and compared to the live model.";
        var path = live.State.Path;
        // Through a waived reparse point, the file is read, pinned and observed at its final path (SPEC/11 §6.7 item 2); the
        // document keeps the path SolidWorks opened it by.
        var reparse = Reparse;
        var diskPath = reparse?.Final ?? path;
        var leaf = Path.GetFileName(diskPath);
        var expected = _plan.Evidence["disk"]!.Deserialize<WriteFileState>(Wire)!;
        var parent = _plan.Evidence["outputIdentity"]!.Deserialize<WriteFileIdentity>(Wire)!;
        if (reparse is not null)
            ReparsePaths.RequireSame(reparse);
        using var output = OutputDirectory.Pin(Path.GetDirectoryName(diskPath)!, ClosedStepAct.Identity(parent));
        using var pin = output.PinForInPlaceEdit(leaf, ClosedStepAct.Identity(expected.Identity));
        using var snapshot = ClosedPartSnapshot.Capture(diskPath, ClosedStepAct.Identity(expected.Identity), work.Path, cancel);
        if (LivePartWritePreflight.ReadFile(diskPath) != expected ||
            !snapshot.VerifySource(cancel).IsUnchanged(snapshot.Baseline))
            throw new IOException("The live part's saved bytes changed before backup.");
        snapshot.VerifyCopies();
        report(new("backupRetained", snapshot.Backup, "The original saved native file was copied and verified."));
        var preSave = new JsonObject
        {
            ["target"] = path,
            ["documentRef"] = live.State.DocumentRef,
            ["diskBackup"] = snapshot.Backup,
            ["diskState"] = JsonSerializer.SerializeToNode(expected, Wire),
            ["liveCheckpoint"] = checkpoint?.CheckpointId,
        };
        AtomicFile.Write(Path.Combine(work.Path, "agent-live-save-intent.json"),
            JsonSerializer.SerializeToUtf8Bytes(preSave, Wire), flushToDisk: true);
        using var witness = new NativeSaveWitness(_app, work.Path, "agent-live-save-observed.json", path,
            live.State.DocumentRef, checkpoint, report, cancel, diskPath);
        try
        {
            runtime.SaveLive = source =>
            {
                RequireHolding();
                if (witness.Entered || !PathIdentity.Comparer.Equals(path, source.WindowsPath))
                    throw runtime.Reject("SaveOpenPart requires the exact approved saved part and one save.");
                using var current = AgentDocuments.Resolve(_app, live.State.DocumentRef);
                if (!PathIdentity.Comparer.Equals(current.State.Path, path) || current.State.Configuration != live.State.Configuration ||
                    !current.State.Visible || !snapshot.VerifySource(cancel).IsUnchanged(snapshot.Baseline))
                    throw new IOException("The approved live identity, configuration, or saved file changed before Save3.");
                verifyBystanders();
                snapshot.VerifyCopies();
                snapshot.Dispose();
                if (LivePartWritePreflight.ReadFile(diskPath) != expected)
                    throw new IOException("The pinned saved file changed before Save3.");
                RequireHolding();
                int errors = 0, warnings = 0;
                witness.Entered = true;
                report(new("observationBoundary", path,
                    "The exact identity is pinned against replacement. Competing in-place writes cannot be distinguished during the native Save3 call."));
                if (!live.Model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings) ||
                    errors != 0 || warnings != 0)
                    throw new IOException($"SolidWorks reported an in-place native save failure (errors {errors}, warnings {warnings}).");
                witness.Record(live, ClosedStepAct.Identity(expected.Identity), []);
            };
            Start();
            _result["result"] = RunSnippet(runtime, live.Model, parameters);
            Verify();
            if (runtime.Denied || witness.SealedSave is not { } saved || saved.Identity != expected.Identity)
                throw new IOException("The exact live native save did not produce a verified saved identity.");
            witness.RequireContinuous();
            var verificationPath = Path.Combine(work.Path, $"verify-{Guid.NewGuid():N}.sldprt");
            ClosedPartSnapshot.Copy(diskPath, verificationPath);
            var verifyingCopy = LivePartWritePreflight.ReadFile(verificationPath);
            var modelState = ReadContent(live.Model, cancel);
            var reopened = hidden.With(verificationPath, model => ReadContent(model, cancel), cancel, allowedOpenWarnings: 0);
            var currentState = AgentDocuments.Observe(_app, live.Model);
            verifyBystanders();
            if (LivePartWritePreflight.ReadFile(diskPath) != saved ||
                verifyingCopy.Sha256 != saved.Sha256 || LivePartWritePreflight.ReadFile(verificationPath) != verifyingCopy ||
                currentState.DocumentRef != live.State.DocumentRef || currentState.Dirty ||
                currentState.Configuration != live.State.Configuration || !PathIdentity.Comparer.Equals(currentState.Path, path) ||
                reopened.Configuration != modelState.Configuration || reopened.Content is null || modelState.Content is null ||
                !reopened.Content.SameAs(modelState.Content))
                throw new IOException("The independently reopened native save did not match the live part or approved file.");
            witness.RequireContinuous();
            if (reparse is not null)
            {
                // SPEC/11 §6.7 item 2: the same final path and the same volume serial and file ID after the act.
                ReparsePaths.RequireSame(reparse);
                _result["reparse"] = JsonSerializer.SerializeToNode(reparse, Wire);
                _result["reparseIdentityVerified"] = true;
            }
            return new JsonObject
            {
                ["summary"] = "Saved and independently verified the native file for the approved live part.",
                ["document"] = JsonSerializer.SerializeToNode(currentState, Wire),
                ["nativePath"] = path,
                ["nativeSha256"] = saved.Sha256,
                ["diskBackup"] = snapshot.Backup,
                ["savedVerificationCopy"] = verificationPath,
                ["verification"] = new JsonObject
                {
                    ["nativeStageIndependentlyReopened"] = true,
                    ["bystandersPreserved"] = true,
                    ["diskObservation"] = saveCoverage,
                },
            };
        }
        catch
        {
            witness.Reconcile();
            throw;
        }
    }

    private static void SaveAs(ModelDoc2 model, string destination, bool copy, Action? beforeSave = null)
    {
        using var phase = JobMeasurements.Phase("save");
        var options = swSaveAsOptions_e.swSaveAsOptions_Silent;
        if (copy)
            options |= swSaveAsOptions_e.swSaveAsOptions_Copy;
        var extension = model.Extension;
        try
        {
            var errors = 0;
            var warnings = 0;
            beforeSave?.Invoke();
            if (!extension.SaveAs3(destination, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)options, null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                throw new IOException($"SolidWorks reported a native save failure (errors {errors}, warnings {warnings}).");
        }
        finally { ComObjects.Release(extension); }
    }

    /// <summary>Seals the save before returning control to the cooperative snippet and observes surviving effects on failure.</summary>
    // path: the document's path, as SolidWorks and the plan name it. diskPath: where the worker reads and observes the file,
    // which differs from path only when it goes through a waived reparse point (SPEC/11 §6.7 item 2).
    // checkpoint: the live checkpoint, or null at a weaker recovery level (SPEC/11 §6.5); documentRef names the saved document either way.
    private sealed class NativeSaveWitness(ISldWorks app, string backupRoot, string receiptLeaf, string path, string documentRef,
        AgentDocumentCheckpoint? checkpoint, Action<JobFinding> report, CancellationToken cancel, string? diskPath = null) : IDisposable
    {
        private readonly string _recovery = checkpoint is null ? "no live checkpoint (weaker recovery level)" : $"live checkpoint {checkpoint.CheckpointId}";
        private readonly string _disk = diskPath ?? path;
        private FileWriteObservation? _observation;
        private SafeFileHandle? _savedPin;
        private AgentDocumentState? _document;
        private WriteFileState? _observedFile;
        internal bool Entered { get; set; }
        internal WriteFileState? SealedSave { get; private set; }

        internal void Pin(OutputDirectory output, FileObjectIdentity identity) =>
            _savedPin = output.PinForInPlaceEdit(Path.GetFileName(_disk), identity);

        internal void Record(AgentDocument live, FileObjectIdentity expectedIdentity, string[] folders)
        {
            report(new("artifactRetained", path, $"SolidWorks returned from native save. Original {_recovery}."));
            _observation = FileWriteObservation.ArmTree([_disk], folders, cancel);
            _observation.CaptureBaseline(cancel);
            var observed = LivePartWritePreflight.ReadFile(_disk);
            _observedFile = observed;
            _document = AgentDocuments.Observe(app, live.Model);
            var receipt = new JsonObject
            {
                ["nativePath"] = path,
                ["previousDocumentRef"] = documentRef,
                ["document"] = JsonSerializer.SerializeToNode(_document, Wire),
                ["file"] = JsonSerializer.SerializeToNode(observed, Wire),
                ["checkpointId"] = checkpoint?.CheckpointId,
                ["checkpointCopy"] = checkpoint?.CopyPath,
            };
            AtomicFile.Write(Path.Combine(backupRoot, receiptLeaf), JsonSerializer.SerializeToUtf8Bytes(receipt, Wire), flushToDisk: true);
            report(new("artifactRetained", path,
                $"Observed {_document.DocumentRef}, SHA-256 {observed.Sha256}; receipt {Path.Combine(backupRoot, receiptLeaf)}."));
            if (_document.DocumentRef != documentRef || !PathIdentity.Comparer.Equals(_document.Path, path) ||
                _document.Dirty || observed.Identity != StepOutputInventory.Wire(expectedIdentity))
                throw new IOException("The native save's observed remap, dirty flag, or file identity did not match the approved boundary.");
            RequireContinuous();
            SealedSave = observed;
        }

        internal void RequireContinuous()
        {
            if (_observation is null)
                throw new IOException("The native save has no continuous post-save observation.");
            ClosedStepAct.RequireCompleteScriptObservation(_observation.Verify(CancellationToken.None), report);
        }

        internal void Reconcile()
        {
            if (!Entered)
                return;
            if (_observedFile is null)
                report(new("artifactRetained", path,
                    $"Native save entered SolidWorks. Inspect any surviving destination and the {_recovery}."));
            ClosedStepAct.InspectFailedWrite(path, () =>
            {
                if (_observedFile is not { } saved)
                    throw new IOException($"The native save entered SolidWorks and did not establish a checked result. Inspect the retained destination and the {_recovery}.");
                RequireContinuous();
                if (LivePartWritePreflight.ReadFile(_disk) != saved)
                    throw new IOException("The surviving native file differs from the checked save. It was retained.");
                var evidence = SealedSave is not null ? "The sealed file identity and SHA-256 survived." :
                    "The observed file identity and SHA-256 survived, but the native save receipt was not sealed.";
                report(new("nativeSaveSurvived", path, $"{evidence} Recovery: {_recovery}."));
            }, report);
            ClosedStepAct.InspectFailedWrite(path, () =>
            {
                using var current = AgentDocuments.Resolve(app, documentRef);
                if (_document is null || current.State != _document)
                    throw new IOException($"The live save identity or observation changed. Current target: {current.State.DocumentRef} at '{current.State.Path}'.");
                report(new("nativeSaveSurvived", path, $"The checked live document {current.State.DocumentRef} survived at '{path}'."));
            }, report);
        }

        public void Dispose()
        {
            _observation?.Dispose();
            _savedPin?.Dispose();
        }
    }

    private static ReadModelState ReadContent(ModelDoc2 model, CancellationToken cancel)
    {
        var state = ReadModelState.Capture(model, full: true, cancel);
        var content = state.Content!;
        var dimensions = content.Dimensions.Select(item =>
        {
            var suffix = item.Name.LastIndexOf('@');
            return suffix > item.Name.IndexOf('@') ? item with { Name = item.Name[..suffix] } : item;
        }).ToArray();
        return state with { Content = content with { Dimensions = dimensions } };
    }
}
