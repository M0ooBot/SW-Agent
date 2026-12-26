using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    // One target of a STEP export batch: its private work folder, the snapshot that proves its saved source unchanged, and its own
    // publication transaction into the shared output folder.
    private sealed class BatchTarget(int number, JsonObject item, OutputDirectory work, ClosedPartSnapshot snapshot,
        StepOutputChange transaction, StepOutputManifest manifest) : IDisposable
    {
        internal int Number { get; } = number;
        internal string Target { get; } = item["target"]!.GetValue<string>();
        internal string Leaf { get; } = item["fileName"]!.GetValue<string>();
        internal ClosedStepInputs Files { get; } = ClosedStepInputs.Read(item["files"]!)!;
        internal JsonNode? Loaded { get; } = item["loadedExport"];
        internal AgentDocumentState? Document { get; } = item["document"]?.Deserialize<AgentDocumentState>(Wire);
        internal OutputDirectory Work { get; } = work;
        internal ClosedPartSnapshot Snapshot { get; } = snapshot;
        internal StepOutputChange Transaction { get; } = transaction;
        internal StepOutputManifest Manifest { get; set; } = manifest;
        internal string Staged => Path.Combine(Work.Path, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, Leaf));
        internal string Destination => Path.Combine(Files.OutputFolder, Leaf);
        internal bool Attempted { get; set; }
        internal int? Bodies { get; set; }
        internal FileFingerprint? Stage { get; set; }
        internal bool Published { get; set; }
        internal bool Verified { get; set; }
        internal string? Error { get; set; }

        public void Dispose()
        {
            Snapshot.Dispose();
            Work.Dispose();
        }
    }

    // SPEC/11 §6.3 item 5: up to 32 STEP files in one change. Each target is backed up, staged and published on its own, like a
    // single export; a target that fails (its export, its publication or its verification) is reported for that target and does
    // not stop the others. The destinations were vacant at preflight and are published without replacing anything, so recovery
    // is deleting the new files. The session, the saved sources and the output folder are checked as for a single export.
    private JsonObject FilesBatch(OutputDirectory work, Runtime runtime, ScriptParams parameters, Action verifySession)
    {
        var batch = _plan.Evidence[AgentWritePreflight.BatchEvidence]!.AsObject();
        var folder = batch["outputFolder"]!.GetValue<string>();
        var tree = batch["outputTree"]!.Deserialize<WriteOutputEntry[]>(Wire)!;
        using var output = OutputDirectory.Pin(folder, ClosedStepAct.Identity(batch["outputIdentity"]!.Deserialize<WriteFileIdentity>(Wire)!));
        using var namespaceWatch = FileWriteObservation.ArmTree(
            tree.Where(item => !item.IsDirectory).Select(item => Path.Combine(output.Path, item.RelativePath)),
            tree.Where(item => item.IsDirectory).Select(item => Path.Combine(output.Path, item.RelativePath)).Prepend(output.Path), cancel);
        namespaceWatch.CaptureBaseline(cancel);
        var targets = new List<BatchTarget>();
        try
        {
            foreach (var item in batch["targets"]!.AsArray().OfType<JsonObject>())
            {
                cancel.ThrowIfCancellationRequested();
                var files = ClosedStepInputs.Read(item["files"]!)!;
                var number = targets.Count + 1;
                var itemWork = work.CreateChild(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"t{number:00}"));
                ClosedPartSnapshot? snapshot = null;
                try
                {
                    snapshot = ClosedPartSnapshot.Capture(files.Source, ClosedStepAct.Identity(files.SourceState.Identity), itemWork.Path, cancel);
                    if (snapshot.Baseline.Length != files.SourceState.Length || snapshot.Baseline.Sha256 != files.SourceState.Sha256)
                        throw new IOException($"The saved bytes of '{files.Source}' changed before backup.");
                    var transaction = new StepOutputChange(output, itemWork, item["fileName"]!.GetValue<string>());
                    var manifest = transaction.BackUp(request.ChangeId, files.Source, snapshot.Baseline, snapshot.BackupState,
                        snapshot.ModifiedUtc, original: null);
                    targets.Add(new(number, item, itemWork, snapshot, transaction, manifest));
                }
                catch
                {
                    snapshot?.Dispose();
                    itemWork.Dispose();
                    throw;
                }
            }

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
                var match = targets.SingleOrDefault(target => PathIdentity.Comparer.Equals(target.Files.Source, source.WindowsPath) &&
                    PathIdentity.Comparer.Equals(target.Destination, destination.WindowsPath));
                if (match is null || match.Attempted || protocol is not null && !preferenceActive)
                    throw runtime.Reject("Export requires an approved STEP source and destination of this batch, each once.");
                match.Attempted = true;
                try
                {
                    match.Stage = match.Loaded is { } loaded ? ExportLoaded(match.Staged, loaded, match.Document!)
                        : WithActivePrivatePart(match.Snapshot.Snapshot, readOnly: true, model =>
                        {
                            var configuration = KitReader.ActiveConfigurationOf(model, DocType.Part) ??
                                throw new IOException("The export configuration could not be established.");
                            ClosedPartStepExport.WriteOwned(model, match.Staged, configuration,
                                allowEquations: _plan.Waives(SafetyRules.ScopeStepEquations));
                            StepBodyCount.RequireMatch(match.Staged, model, match.Files.Source);
                            return FileFingerprint.Read(match.Staged);
                        }, allowDependencies: _plan.Waives(SafetyRules.ScopeStepExternalReferences));
                    match.Bodies = StepBodyCount.Read(match.Staged);
                }
                // A target's own export failure is its result; losing SolidWorks, the input hold or the job is the batch's, and fails
                // it once rather than once per remaining target.
                catch (Exception error) when (error is IOException or COMException or InvalidOperationException &&
                    !cancel.IsCancellationRequested && hold.IsHolding && error is not CleanupStageInterrupted && !LostSolidWorks(error))
                {
                    match.Error = error.Message;
                    report(new("exportTargetFailed", match.Target, error.Message));
                }
            };
            Start();
            _result["result"] = RunSnippet(runtime, null, parameters);
            if (runtime.Denied)
                throw new IOException("The snippet ran outside the checked Kit export boundary.");
            foreach (var target in targets.Where(target => !target.Attempted))
                target.Error = "The snippet did not export this target.";

            // SPEC/12: with something to publish, the session is compared inside each publication, not here as well: the captures
            // read the same, and nothing in between leaves anything on the user's files or session.
            var sessionCompared = false;
            if (!targets.Any(target => target.Error is null && target.Stage is not null))
                Compare();
            foreach (var target in targets)
                RequireUnchangedSource(target);
            ClosedStepAct.RequireCompleteScriptObservation(namespaceWatch.Verify(cancel), report);
            RequireHolding();
            RecheckBeforePublishing(Compare);
            var uninspected = AgentWritePreflight.WaivedOwnershipGaps(_plan, _plan.Evidence[AgentWritePreflight.BatchEvidence]!.AsObject());
            foreach (var target in targets.Where(target => target.Error is null && target.Stage is not null))
            {
                try
                {
                    target.Manifest = target.Transaction.Publish(target.Manifest, () =>
                    {
                        RequireHolding();
                        RequireOutputClosed(target.Destination, uninspected);
                        if (target.Loaded is null)
                            RequireOutputClosed(target.Files.Source, uninspected);
                        Compare();
                    }, expectedStage: new(target.Stage!.Identity, target.Stage.Length, target.Stage.Sha256));
                    target.Published = true;
                }
                catch (IOException error) when (hold.IsHolding && !cancel.IsCancellationRequested)
                {
                    target.Error = $"The STEP file was not published: {error.Message}";
                    report(new("exportTargetFailed", target.Target, target.Error));
                }
            }
            // No publication got as far as the comparison, or each one failed it: compare here, so a changed session ends the batch as
            // it did before.
            if (!sessionCompared)
                Compare();
            if (!targets.Any(target => target.Published))
                throw new IOException("No target of the batch was exported: " +
                    string.Join(" ", targets.Select(target => $"'{target.Target}': {target.Error}")));
            Verify();
            foreach (var target in targets.Where(target => target.Published))
            {
                try
                {
                    target.Manifest = target.Transaction.Verify(target.Manifest, () =>
                    {
                        verifySession();
                        target.Snapshot.VerifyCopies();
                        RequireUnchangedSource(target);
                        if (FileFingerprint.Read(target.Destination) is var published &&
                            (published.Sha256 != target.Stage!.Sha256 || published.Identity != target.Stage.Identity))
                            throw new IOException($"The published STEP '{target.Destination}' differs from the verified stage.");
                    });
                    target.Verified = true;
                }
                catch (IOException error) when (hold.IsHolding && !cancel.IsCancellationRequested)
                {
                    target.Error = $"The published STEP file could not be verified: {error.Message}";
                    report(new("exportTargetFailed", target.Target, target.Error));
                }
            }
            var results = new JsonArray([.. targets.Select(target => (JsonNode?)new JsonObject
            {
                ["target"] = target.Target,
                ["source"] = target.Files.Source,
                ["destination"] = target.Destination,
                ["outcome"] = target.Verified ? "exported" : target.Published ? "unverified" : "failed",
                ["error"] = target.Error,
                ["sha256"] = target.Verified ? target.Stage!.Sha256 : null,
                ["solidBodies"] = target.Verified ? target.Bodies : null,
                ["backupDir"] = target.Work.Path,
            })]);
            var exported = targets.Count(target => target.Verified);
            return new JsonObject
            {
                ["summary"] = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"Exported {exported} of {targets.Count} STEP files into the approved output folder."),
                ["targets"] = results,
                ["exported"] = exported,
                ["failed"] = targets.Count - exported,
                ["verification"] = new JsonObject
                {
                    ["protectedSessionUnchanged"] = true,
                    ["sourcesPreserved"] = true,
                    ["newFilesOnly"] = true,
                    ["geometryIntent"] = "agent acceptance required",
                },
            };

            void Compare()
            {
                verifySession();
                sessionCompared = true;
            }
        }
        catch
        {
            ClosedStepAct.InspectFailedWrite("(session)", verifySession, report);
            foreach (var target in targets)
                ClosedStepAct.InspectFailedWrite(target.Files.Source, () => RequireUnchangedSource(target), report);
            ClosedStepAct.InspectFailedWrite(output.Path, () => ClosedStepAct.RequireCompleteScriptObservation(
                namespaceWatch.Verify(CancellationToken.None), report), report);
            foreach (var target in targets.Where(target => target.Published))
                report(new("artifactRetained", target.Destination, "This STEP file was published before the batch failed. Delete it if it is not wanted."));
            throw;
        }
        finally
        {
            foreach (var target in targets)
                target.Dispose();
        }

        static bool LostSolidWorks(Exception error)
        {
            for (var current = error; current is not null; current = current.InnerException)
                if (current is InvalidComObjectException || current is COMException com && ComErrors.IsDisconnect(com.HResult))
                    return true;
            return false;
        }

        static void RequireUnchangedSource(BatchTarget target)
        {
            if (!target.Snapshot.VerifySource(CancellationToken.None).IsUnchanged(target.Snapshot.Baseline))
                throw new IOException($"The saved part '{target.Files.Source}' changed or its continuous observation was lost.");
        }
    }
}
