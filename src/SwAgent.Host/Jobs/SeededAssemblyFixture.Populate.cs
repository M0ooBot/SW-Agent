#if DEBUG
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class SeededAssemblyFixture
{
    internal const string PreparePopulatedAction = "preparePopulatedSeededAssembly";
    internal const string PrepareSplineEditAction = "prepareSplineEditSeededAssembly";
    internal const string VerifySplineEditAction = "verifySplineEditSeededAssembly";
    private const string PopulatedLeaf = "Populated.sldasm";
    private Dictionary<string, PartContent>? _populatedParts;
    private sealed record PartContent(string Exact, LivePartStructure.FixtureRawRange[] Ranges);
    private sealed class RawRangeDriftException(string message) : IOException(message);

    private JsonObject? Populate(ISldWorks app, Func<bool> holding, PopulationProgress progress, bool includeGearMate, CancellationToken cancel)
    {
        var output = _scratch!;
        var blank = _copies[0];
        var children = _copies.Skip(1).ToArray();
        var destination = Path.Combine(output.Path, PopulatedLeaf);
        var measurements = new JsonObject();
        var nativeErrors = new JsonObject();
        var receipt = new JsonObject
        {
            ["destination"] = destination,
            ["partMeasurements"] = measurements,
            ["nativeStageErrors"] = nativeErrors,
        };
        _population = receipt;
        var stage = "verify blank and inputs";
        try
        {
            progress.Record(stage, "started");
            RequireActive();
            foreach (var copy in _copies)
                RequireUnchanged(app, copy, cancel);
            using var reads = new AssemblyReads();
            var parent = reads.Keep(app.GetOpenDocumentByName(blank.Path) as ModelDoc2) ??
                throw new IOException("The verified scratch blank is no longer open.");
            if (_ui.Identify(parent) != blank.Live!.Document)
                throw new IOException("The scratch blank changed native identity.");

            using var backupDirectory = output.CreateChild("population-backup");
            var backupPath = Path.Combine(backupDirectory.Path, Path.GetFileName(blank.Path));
            _seeds[0].File.CopyBackup(backupPath);
            using var backup = backupDirectory.OpenForBackup(Path.GetFileName(backupPath));
            var backupState = backup.State;
            if (_copies.Any(copy => copy.Fingerprint.Identity == backupState.Identity) ||
                _seeds.Any(seed => seed.File.State.Identity == backupState.Identity) ||
                backupState.Sha256 != blank.Fingerprint.Sha256 || backupState.Length != blank.Fingerprint.Length)
                throw new IOException("The populated fixture blank backup was not physically independent and byte identical.");
            receipt["blankBackup"] = JsonSerializer.SerializeToNode(new { path = backupPath, state = backupState }, JsonSerializerOptions.Web);
            // Keep the exact blank and child files pinned throughout native placement and SaveAs.
            _observer = FileWriteObservation.Arm(_copies.Select(copy => copy.Path), cancel);
            _observer.CaptureBaseline(cancel);
            progress.Record(stage, "returned");
            var baseline = Capture("beforePlacement");
            var childPaths = children.Select(copy => copy.Path).ToArray();
            stage = "place checked U2 fixture occurrences";
            var placed = AgentAcceptanceFixture.PlaceU2Assembly(app, parent, blank.Path, childPaths, RequireActive,
                (boundary, nativeError) =>
                {
                    stage = boundary;
                    if (nativeError is not null)
                        nativeErrors[boundary] = nativeError.Message;
                    Capture(boundary, baseline, RequirePlacementDiagnosticAuthority, verifyHealth: nativeError is null);
                    if (nativeError is null)
                        RequireActive();
                    stage = "place checked U2 fixture occurrences";
                }, cancel, progress, includeGearMate);
            progress.Run("verifyPlacedGraph", () => VerifyResolvedGraph(parent, placed));

            stage = "save populated assembly to an absent sibling";
            RequireActive();
            if (!Paths.Equals(WritePreflight.ResolveDeclaredPath(destination, "Populated scratch destination"), destination) ||
                output.Find(PopulatedLeaf) is not null)
                throw new IOException("The fresh populated scratch destination already exists or is redirected.");
            var extension = reads.Keep(parent.Extension);
            var errors = 0;
            var warnings = 0;
            backupDirectory.RequireCurrent();
            if (backup.ReadCurrentState() != backupState || backupDirectory.Find(Path.GetFileName(backupPath)) != backupState.Identity)
                throw new IOException("The independent blank backup changed before saving the populated fixture.");
            RequireActive();
            if (output.Find(PopulatedLeaf) is not null)
                throw new IOException("The populated scratch destination stopped being absent.");
            var workingDirectory = app.GetCurrentWorkingDirectory();
            var saved = false;
            Exception? saveError = null;
            progress.Record("savePopulatedAssembly", "started", new JsonObject { ["priorWorkingDirectory"] = workingDirectory });
            backupDirectory.RequireCurrent();
            if (backup.ReadCurrentState() != backupState || backupDirectory.Find(Path.GetFileName(backupPath)) != backupState.Identity ||
                output.Find(PopulatedLeaf) is not null)
                throw new IOException("The blank backup or destination changed before native save.");
            RequireActive();
            try
            {
                saved = extension.SaveAs3(destination, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            }
            catch (System.Runtime.InteropServices.COMException error) { saveError = error; }
            receipt["save"] = new JsonObject { ["returned"] = saved, ["errors"] = errors, ["warnings"] = warnings };
            if (saveError is not null)
                receipt["save"]!["nativeError"] = saveError.Message;
            progress.Record("savePopulatedAssembly", saveError is null ? "returned" : "failed", receipt["save"]!.AsObject());
            Capture("afterSave", baseline, RequireAfterSaveAuthority, verifyHealth: false);
            if (saveError is not null)
                throw new IOException("The populated native save raised an error.", saveError);
            if (!saved || errors != 0 || warnings != 0 || !Paths.Equals(parent.GetPathName(), destination) ||
                !Paths.Equals(WritePreflight.ResolveDeclaredPath(destination, "Saved populated scratch assembly"), destination))
                throw new IOException("SolidWorks did not cleanly save the populated assembly at its exact scratch destination.");
            RequireHold(holding, cancel);
            var state = Sample(parent);
            if (state.Document.Identity != blank.Live.Document.Identity || !state.Visible || state.ReadOnly ||
                state.Configuration != blank.Live.Configuration)
                throw new IOException("The populated save changed the parent’s native identity or configuration.");
            var fingerprint = FileFingerprint.Read(destination);
            if (_copies.Any(copy => copy.Fingerprint.Identity == fingerprint.Identity) ||
                _seeds.Any(seed => seed.File.State.Identity == fingerprint.Identity) ||
                fingerprint.Sha256 == blank.Fingerprint.Sha256)
                throw new IOException("The populated save did not produce independent, changed assembly bytes.");
            var pin = output.PinAgainstReplacement(PopulatedLeaf, out var identity);
            _retainedBlank = blank;
            _copies[0] = new Copy(destination, fingerprint, pin) { Live = state };
            if (fingerprint.Identity != identity)
                throw new IOException("The populated scratch destination changed before it could be pinned.");
            RequireActive();
            _publishedObserver = ArmPublished("afterSave");
            var afterSave = AgentAcceptanceFixture.ReadPopulatedU2Assembly(parent, childPaths, _revision, cancel, progress, "afterSave", includeGearMate);
            RequireSameAssembly(placed, afterSave, progress, "afterTopOnlyRebuild", "afterSave");
            VerifyPublished("afterSaveGraph", ("readHandle", _publishedObserver));
            RestoreVerifiedWorkingDirectory(workingDirectory, app.GetCurrentWorkingDirectory, app.SetCurrentWorkingDirectory, RequireActive);

            stage = "verify stored and searched references with parent closed";
            RequireActive();
            VerifyPublished("beforeClose", ("readHandle", _publishedObserver));
            progress.RunMutation("closePopulatedAssembly", RequireActive, () =>
            {
                try { app.QuitDoc(destination); }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    nativeErrors["afterCloseBeforeReopen"] = error.Message;
                    throw;
                }
                finally
                {
                    try { VerifyPublished("afterClose", ("readHandle", _publishedObserver)); }
                    finally { Capture("afterCloseBeforeReopen", baseline, RequireAfterReopenAuthority, verifyHealth: false); }
                }
            });
            _copies[0].Live = null;
            RequireInventory(app, Loaded());
            receipt["closedDependencies"] = progress.Run("readClosedDependencies",
                () => ReadPopulatedDependencies(app, destination, childPaths, RequireClosedAuthority, holding, cancel));
            VerifyPublished("afterClosedDependencies", ("readHandle", _publishedObserver));
            if (IsTurnFixture)
            {
                stage = "capture immutable closed turn parent backup";
                CaptureClosedTurnBackup(_copies[0], "closed-before-writable-reopen", RequireClosedAuthority, progress, cancel);
            }

            stage = "strictly reopen and read saved assembly";
            RequireClosedAuthority();
            progress.Record("reopenPopulatedAssembly", "started");
            using (var reopenObservation = FileWriteObservation.ArmForPinnedFixtureReopen(destination, cancel))
            {
                reopenObservation.CaptureBaseline(cancel);
                OpenCopy(app, 0, holding, cancel, (openErrors, openWarnings, nativeError) =>
                {
                    receipt["reopen"] = new JsonObject { ["errors"] = openErrors, ["warnings"] = openWarnings };
                    if (nativeError is not null)
                        receipt["reopen"]!["nativeError"] = nativeError.Message;
                    progress.Record("reopenPopulatedAssembly", nativeError is null ? "returned" : "failed", receipt["reopen"]!.AsObject());
                    try
                    {
                        RequireAfterReopenAuthority();
                        VerifyPublished("afterNativeReopen", ("read", reopenObservation));
                        if (nativeError is null && openErrors == 0 && openWarnings == 0)
                        {
                            using var rebind = new AssemblyReads();
                            var opened = rebind.Keep(app.GetOpenDocumentByName(destination) as ModelDoc2);
                            if (opened is not AssemblyDoc || !Paths.Equals(opened.GetPathName(), destination) ||
                                _ui.Active(app) != _ui.Identify(opened) || opened.IsOpenedReadOnly())
                                throw new IOException("The native reopen did not bind the exact active writable scratch parent.");
                            _publishedObserver = ArmPublished("afterNativeReopen");
                            VerifyPublished("restoreReadHandleCoverage", ("read", reopenObservation), ("readHandle", _publishedObserver));
                        }
                    }
                    finally { Capture("afterReopen", baseline, RequireAfterReopenAuthority, verifyHealth: false); }
                }, progress, beforeNativeOpen: () =>
                {
                    RequireClosedAuthority();
                    VerifyPublished("beforeNativeReopen", ("readHandle", _publishedObserver), ("read", reopenObservation));
                    progress.Record("publishedObservation/writableReopen", "authorized", JsonSerializer.SerializeToNode(new
                    {
                        path = destination,
                        published = _copies[0].Fingerprint,
                        operation = "OpenDoc6",
                        allowDiskWrites = false,
                    }, JsonSerializerOptions.Web)!.AsObject());
                    RequireClosedAuthority();
                    VerifyPublished("sealPreReopenReadHandle", ("readHandle", _publishedObserver), ("read", reopenObservation));
                    // The Read witness overlaps both Read-Handle intervals. The owned file
                    // and its pinned ancestor stay bound while SolidWorks obtains its handle.
                    _publishedObserver!.Dispose();
                    _publishedObserver = null;
                    VerifyPublished("releasedReadHandleForNativeReopen", ("read", reopenObservation));
                });
                VerifyPublished("afterWritableReopenAndActivation", ("read", reopenObservation), ("readHandle", _publishedObserver));
            }
            var reopened = reads.Keep(app.GetOpenDocumentByName(destination) as ModelDoc2) ??
                throw new IOException("The saved populated scratch parent did not reopen.");
            var persisted = AgentAcceptanceFixture.ReadPopulatedU2Assembly(reopened, childPaths, _revision, cancel, progress, "afterReopen", includeGearMate);
            VerifyResolvedGraph(reopened, persisted);
            RequireSameAssembly(afterSave, persisted, progress, "afterSave", "afterReopen");
            _parentFingerprint = persisted.Fingerprint();
            receipt["occurrences"] = JsonSerializer.SerializeToNode(persisted.Components, JsonSerializerOptions.Web);
            receipt["mates"] = JsonSerializer.SerializeToNode(persisted.Mates, JsonSerializerOptions.Web);
            if (includeGearMate && U2GearMateEvidence.ForRevision(_revision) is { } observation)
                receipt["gearMateReadbackProvenance"] = JsonSerializer.SerializeToNode(new
                {
                    revision = _revision,
                    instance = observation.Instance,
                    populationProgressSha256 = observation.JournalSha256,
                    requestedNumerator = U2GearMateEvidence.RequestedNumerator,
                    requestedDenominator = U2GearMateEvidence.RequestedDenominator,
                    requestedFlip = U2GearMateEvidence.RequestedFlip,
                    storedNumerator = observation.Numerator,
                    storedDenominator = observation.Denominator,
                    storedReverse = observation.Reverse,
                }, JsonSerializerOptions.Web);
            receipt["context"] = JsonSerializer.SerializeToNode(new
            {
                persisted.Configuration, persisted.Configurations, persisted.Equations, persisted.EquationSettings,
                persisted.Features, persisted.Properties,
            }, JsonSerializerOptions.Web);
            receipt["retainedBlank"] = JsonSerializer.SerializeToNode(new { blank.Path, blank.Fingerprint }, JsonSerializerOptions.Web);
            receipt["cleanReopenVerified"] = true;
            progress.Record("verifyReopenedGraph", "verified");

            stage = "sample per-source strict read results";
            var refusals = new JsonObject();
            receipt["strictPartReads"] = refusals;
            foreach (var child in children)
            {
                RequireActive();
                var part = reads.Keep(app.GetOpenDocumentByName(child.Path) as ModelDoc2) ??
                    throw new IOException("The protected fixture source is no longer open.");
                try
                {
                    var strictStage = $"strictPartRead/{Path.GetFileName(child.Path)}";
                    _ = progress.Run(strictStage, () => AgentDocuments.ReadCheckpointContent(part, child.Live!.Configuration, cancel));
                    refusals[child.Path] = new JsonObject { ["verified"] = true };
                }
                catch (IOException error) when (error.Message.Contains("includes a spline segment whose live geometry cannot be verified",
                           StringComparison.Ordinal))
                {
                    refusals[child.Path] = new JsonObject { ["verified"] = false, ["error"] = error.Message };
                }
            }

            RequireActive();
            _populatedParts = Capture("beforePublicEdit", baseline);
            VerifyPublished("beforeProtectedPhase", ("readHandle", _publishedObserver));
            receipt["publishedObservationReopenVerified"] = true;
            return null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            receipt["failedStage"] = stage;
            receipt["error"] = error.Message;
            var retained = RetainedPopulation(error, stage);
            retained["rawRangeDriftObserved"] = measurements.Any(boundary =>
                boundary.Value is JsonObject rows && HasObservedRawDrift(rows));
            retained["population"] = receipt.DeepClone();
            return retained;
        }

        void RequireActive()
        {
            RequireHold(holding, cancel);
            RequireFiles();
            RequireInventory(app, Loaded());
            if (_ui.Active(app) != _copies[0].Live!.Document)
                throw new IOException("Scratch authority escaped: The exact scratch parent is no longer active.");
            RequireHold(holding, cancel);
        }

        void RequirePlacementDiagnosticAuthority() => RequireDiagnosticInventory(app, holding,
            candidate => candidate == blank.Live!.Document, cancel);

        void RequireAfterSaveAuthority() => RequireDiagnosticInventory(app, holding, candidate =>
            candidate.Identity == blank.Live!.Document.Identity &&
            (Paths.Equals(candidate.Path, blank.Path) || Paths.Equals(candidate.Path, destination)), cancel);

        FileWriteObservation ArmPublished(string boundary)
        {
            var observer = FileWriteObservation.Arm([destination], cancel);
            try
            {
                observer.CaptureBaseline(cancel);
                RequireFiles();
                progress.Record($"publishedObservation/{boundary}/armReadHandle", "verified",
                    JsonSerializer.SerializeToNode(new { path = destination, fingerprint = _copies[0].Fingerprint }, JsonSerializerOptions.Web)!.AsObject());
                return observer;
            }
            catch
            {
                observer.Dispose();
                throw;
            }
        }

        void VerifyPublished(string boundary, params (string Mode, FileWriteObservation? Observer)[] witnesses)
        {
            RequireHold(holding, cancel);
            RequireFiles();
            var evidence = new JsonObject
            {
                ["path"] = destination,
                ["fingerprint"] = JsonSerializer.SerializeToNode(_copies[0].Fingerprint, JsonSerializerOptions.Web),
            };
            var originalFindings = _observer!.Verify(cancel);
            evidence["originalScratch"] = JsonSerializer.SerializeToNode(originalFindings, JsonSerializerOptions.Web);
            var sound = originalFindings.Count == 0;
            foreach (var (mode, observer) in witnesses)
            {
                var findings = observer?.Verify(cancel);
                evidence[mode] = JsonSerializer.SerializeToNode(findings, JsonSerializerOptions.Web);
                sound &= findings is { Count: 0 };
            }
            progress.Record($"publishedObservation/{boundary}", sound ? "verified" : "refused", evidence);
            if (!sound)
                throw new IOException($"The pinned scratch write observation failed at '{boundary}': " +
                    evidence.ToJsonString(JsonSerializerOptions.Web));
        }

        void RequireClosedAuthority()
        {
            RequireFiles();
            RequireInventory(app, Loaded());
            RequireHold(holding, cancel);
        }

        void RequireAfterReopenAuthority()
        {
            using var reads = new AssemblyReads();
            RequireHold(holding, cancel);
            RequireFiles();
            var reopened = reads.Keep(app.GetOpenDocumentByName(destination) as ModelDoc2);
            UiDocument? parent = null;
            if (reopened is not null)
            {
                if (reopened is not AssemblyDoc || !Paths.Equals(reopened.GetPathName(), destination))
                    throw new IOException("Scratch authority escaped: The reopened document was not the exact scratch parent.");
                parent = _ui.Identify(reopened);
            }
            RequireDiagnosticInventory(app, holding, candidate => candidate == parent, cancel);
        }

        Dictionary<string, PartContent> Capture(string boundary, Dictionary<string, PartContent>? reference = null,
            Action? requireAuthority = null, bool verifyHealth = true)
        {
            var rows = new JsonObject();
            measurements[boundary] = rows;
            stage = boundary;
            return progress.Run($"measureProtectedParts/{boundary}", () =>
                ReadProtectedParts(app, boundary, rows, reference, requireAuthority ?? RequireActive, cancel,
                    preparing: true, verifyHealth, progress));
        }

        void VerifyResolvedGraph(ModelDoc2 model, AgentAssemblySnapshot snapshot)
        {
            RequireActive();
            using var reads = new AssemblyReads();
            var extension = reads.Keep(model.Extension);
            var names = new Dictionary<string, string>(Paths);
            foreach (var occurrence in snapshot.Components)
            {
                var child = children.Single(copy => Paths.Equals(copy.Path, occurrence.Path));
                var native = AgentAssemblySnapshot.ResolveOccurrence((AssemblyDoc)model, extension, occurrence.Identity, reads);
                var part = reads.Keep(native?.GetModelDoc2() as ModelDoc2);
                if (part is not PartDoc || _ui.Identify(part) != child.Live!.Document ||
                    occurrence.Configuration != child.Live.Configuration || occurrence.Suppression is not (2 or 3) ||
                    occurrence.Transform is null)
                    throw new IOException($"Occurrence '{occurrence.Name}' did not bind its exact resolved fixture input.");
                var leaf = Path.GetFileName(occurrence.Path);
                var frame = occurrence.Transform;
                var x = leaf == "W.sldprt" ? .060 : 0;
                var z = leaf == "Layout.sldprt" ? 0 : -.005;
                if (!At(frame[9], x) || !At(frame[10], 0) || !At(frame[11], z) ||
                    !At(frame[6], 0) || !At(frame[7], 0) || !At(frame[8], 1) || !At(frame[12], 1))
                    throw new IOException($"Occurrence '{occurrence.Name}' did not retain its prescribed fixture origin and axis.");
                names.Add(leaf, occurrence.Name);
            }
            var layout = names["Layout.sldprt"];
            var pinion = names["P.sldprt"];
            var wheel = names["W.sldprt"];
            if (!OneMate(swMateType_e.swMateCOINCIDENT, layout, pinion) || !OneMate(swMateType_e.swMateCOINCIDENT, layout, wheel) ||
                !OneMate(swMateType_e.swMateDISTANCE, layout, pinion) || !OneMate(swMateType_e.swMateDISTANCE, layout, wheel) ||
                OneMate(swMateType_e.swMateGEAR, pinion, wheel) != includeGearMate)
                throw new IOException("The populated scratch assembly did not contain the expected mate graph.");

            bool OneMate(swMateType_e type, string first, string second) => snapshot.Mates.Count(mate =>
                mate.NativeType == (int)type && mate.Endpoints.Length == 2 &&
                mate.Endpoints.Select(endpoint => endpoint.Component).ToHashSet(StringComparer.Ordinal).SetEquals([first, second])) == 1;

            static bool At(double actual, double expected) => Math.Abs(actual - expected) <= 1e-7;
        }
    }

    private static JsonObject VerifySplineEdit(ISldWorks app, Authority authority, Func<bool> holding, CancellationToken cancel)
    {
        if (_prepared is not { _populatedParts: { } parts } fixture || fixture._authority != authority ||
            fixture._population?["gearMateReadbackProvenance"] is not null)
            throw new IOException("The public edit proof requires its exact prepared spline fixture.");
        RequireFixture();
        var rows = new JsonObject();
        _ = fixture.ReadProtectedParts(app, "afterPublicSplineEdit", rows, parts, RequireFixture, cancel,
            verifyHealth: false, includeExact: true, requireRawRangeEquality: false);
        RequireFixture();
        var findings = (fixture._observer ?? throw new IOException("The scratch file observer was lost.")).Verify(cancel)
            .Concat((fixture._publishedObserver ?? throw new IOException("The published file observer was lost.")).Verify(cancel))
            .ToArray();
        if (findings.Length != 0)
            throw new IOException("Public edit wrote to the seeded fixture: " + JsonSerializer.Serialize(findings, JsonSerializerOptions.Web));
        using var reads = new AssemblyReads();
        var parent = reads.Keep(app.GetOpenDocumentByName(fixture._copies[0].Path) as ModelDoc2);
        if (parent is not AssemblyDoc || fixture._ui.Identify(parent) != fixture._copies[0].Live!.Document)
            throw new IOException("The public edit proof did not bind its exact native assembly.");
        var graph = AgentAcceptanceFixture.ReadPopulatedU2Assembly(parent, parts.Keys, fixture._revision,
            cancel, requireCleanParts: false);
        RequireFixture();
        var proof = fixture.Report();
        proof["postPublicGearMate"] = JsonSerializer.SerializeToNode(
            graph.Mates.Single(mate => mate.NativeType == (int)swMateType_e.swMateGEAR), JsonSerializerOptions.Web);
        proof["postPublicPartMeasurements"] = rows;
        proof["diskVerified"] = true;
        return proof;

        void RequireFixture()
        {
            RequireHold(holding, cancel);
            fixture.RequireInventory(app, fixture.Loaded());
            if (fixture._ui.Active(app) != fixture._copies[0].Live!.Document)
                throw new IOException("The same private assembly is no longer active.");
        }
    }

    private static JsonObject RetainedPopulation(Exception error, string stage) => new()
    {
        ["verified"] = false,
        ["disposition"] = "retained-unverified",
        ["preserveLiveForOperator"] = true,
        ["failedStage"] = error is PopulationProgress.JournalException journal ? journal.Stage : stage,
        ["error"] = error.Message,
    };

    private void RequireDiagnosticInventory(ISldWorks app, Func<bool> holding,
        Func<UiDocument, bool> isExactParent, CancellationToken cancel)
    {
        RequireHold(holding, cancel);
        RequireFiles();
        var children = _copies.Skip(1).Select(child => child.Live!.Document).ToHashSet();
        var inventory = _ui.Inventory(app);
        var active = _ui.Active(app);
        if (app.GetDocumentCount() != inventory.Length || inventory.Distinct().Count() != inventory.Length ||
            inventory.Any(candidate => !children.Contains(candidate) && !isExactParent(candidate)) ||
            inventory.Count(isExactParent) > 1 || active is not null && !inventory.Contains(active))
            throw new IOException("Scratch authority escaped: Read-only diagnosis could not verify a scratch-only inventory.");
        RequireHold(holding, cancel);
    }

    private Dictionary<string, PartContent> ReadProtectedParts(ISldWorks app, string boundary, JsonObject rows,
        Dictionary<string, PartContent>? reference, Action requireAuthority, CancellationToken cancel,
        bool preparing = false, bool verifyHealth = true, PopulationProgress? progress = null, bool includeExact = false,
        Action<string, JsonObject>? recordRange = null, Action<string, JsonObject>? recordPart = null,
        bool requireRawRangeEquality = true)
    {
        var current = new Dictionary<string, PartContent>(Paths);
        var readFailures = new List<string>();
        using var reads = new AssemblyReads();
        var observed = new List<(Copy Child, ModelDoc2 Model)>();
        foreach (var child in _copies.Skip(1))
        {
            var partStage = $"measureProtectedParts/{boundary}/{Path.GetFileName(child.Path)}";
            progress?.Record(partStage, "started", new JsonObject { ["path"] = child.Path });
            requireAuthority();
            var live = child.Live!;
            var row = new JsonObject
            {
                ["document"] = JsonSerializer.SerializeToNode(live.Document, JsonSerializerOptions.Web),
                ["configuration"] = live.Configuration,
            };
            rows[child.Path] = row;
            var model = reads.Keep(app.GetOpenDocumentByName(child.Path) as ModelDoc2);
            if (model is not PartDoc || _ui.Identify(model) != live.Document)
            {
                row["unavailable"] = "The exact protected scratch input could not be rebound.";
                progress?.Record(partStage, "failed", row);
                recordPart?.Invoke(child.Path, row);
                readFailures.Add(child.Path);
                continue;
            }
            LivePartStructure.FixtureRawRange[] seen = [];
            PartContent? content = null;
            try
            {
                var earlier = reference?[child.Path].Ranges.ToDictionary(RangeKey);
                var logged = new HashSet<LivePartStructure.FixtureRawRange>();
                var (exact, ranges) = LivePartStructure.MeasureFixtureRanges(() =>
                    AgentDocuments.ReadCheckpointContent(model, live.Configuration, cancel, ownedArtifact: true),
                    partial => seen = partial, progress is null && recordRange is null ? null : range =>
                    {
                        if (!logged.Add(range))
                            return;
                        var evidence = RawRangeEvidence(range);
                        if (earlier?.TryGetValue(RangeKey(range), out var prior) == true && prior != range)
                        {
                            evidence["rawRangeDrift"] = true;
                            evidence["before"] = RawRangeEvidence(prior);
                        }
                        progress?.Record(partStage, "rawRange", evidence);
                        recordRange?.Invoke(child.Path, evidence);
                    });
                content = new(exact, ranges);
                if (!Paths.Equals(Path.GetFileName(child.Path), "Layout.sldprt") && ranges.Length == 0)
                    throw new IOException("The protected gear has no native range witness.");
                current.Add(child.Path, content);
                if (includeExact)
                    row["exactContent"] = exact;
                row["exactContentSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(exact)));
            }
            catch (Exception error) when (error is not PopulationProgress.JournalException &&
                error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                row["exactReadError"] = error.Message;
                readFailures.Add(child.Path);
            }
            finally
            {
                if (reference is not null)
                {
                    var prior = reference[child.Path];
                    var drift = prior.Ranges.Join(seen, RangeKey, RangeKey, (before, after) => (Before: before, After: after))
                        .Where(pair => pair.Before.StartBits != pair.After.StartBits || pair.Before.EndBits != pair.After.EndBits)
                        .Select(pair => new { Before = RawRangeEvidence(pair.Before), After = RawRangeEvidence(pair.After) }).ToArray();
                    if (drift.Length != 0)
                        row["rawRangeDifferences"] = JsonSerializer.SerializeToNode(drift, JsonSerializerOptions.Web);
                    if (content is not null)
                    {
                        row["rawRangeInventoryMatches"] = prior.Ranges.Select(RangeKey).SequenceEqual(content.Ranges.Select(RangeKey));
                        row["exactContentMatches"] = prior.Exact == content.Exact;
                    }
                }
                row["rawRanges"] = new JsonArray((content?.Ranges ?? seen).Select(range =>
                {
                    var evidence = RawRangeEvidence(range);
                    if (includeExact)
                    {
                        evidence["start"] = NativeEndpoint(range.Start);
                        evidence["end"] = NativeEndpoint(range.End);
                    }
                    return evidence;
                }).ToArray());
                if (progress?.Fault is null)
                    progress?.Record(partStage, row["exactContentSha256"] is null ? "incomplete" : "returned", row);
                recordPart?.Invoke(child.Path, row);
            }
            observed.Add((child, model));
        }

        if (requireRawRangeEquality && HasObservedRawDrift(rows))
            throw new RawRangeDriftException($"Native raw range drift was observed at '{boundary}'.");
        if (readFailures.Count != 0)
            throw new IOException($"Exact protected inputs could not be read at '{boundary}': {string.Join(", ", readFailures)}.");
        if (reference is not null && current.Any(item =>
                !reference[item.Key].Ranges.Select(RangeKey).SequenceEqual(item.Value.Ranges.Select(RangeKey)) ||
                (requireRawRangeEquality && !reference[item.Key].Ranges.SequenceEqual(item.Value.Ranges)) ||
                reference[item.Key].Exact != item.Value.Exact))
            throw new IOException($"The exact protected input content or native range inventory changed at '{boundary}'.");

        // Sample health only after observing both gears. Incorporation can advance a clean
        // child's stamp. The public checkpoint requires its final stamp to remain unchanged.
        if (verifyHealth)
            foreach (var (child, model) in observed)
            {
                requireAuthority();
                var live = Sample(model);
                if (live != (preparing ? child.Live! with { UpdateStamp = live.UpdateStamp } : child.Live))
                    throw new IOException($"Protected input state changed for '{child.Path}' at '{boundary}'.");
                child.Live = live;
            }
        return current;
    }

    private static (string Sketch, int Feature, int Segment0, int Segment1, string Range) RangeKey(
        LivePartStructure.FixtureRawRange row) => (row.Sketch, row.FeatureId, row.SegmentId0, row.SegmentId1, row.Range);

    internal static JsonObject RawRangeEvidence(LivePartStructure.FixtureRawRange row) => new()
    {
        ["sketch"] = row.Sketch,
        ["featureId"] = row.FeatureId,
        ["segmentId0"] = row.SegmentId0,
        ["segmentId1"] = row.SegmentId1,
        ["range"] = row.Range,
        ["startBits"] = row.StartBits.ToString("X16", System.Globalization.CultureInfo.InvariantCulture),
        ["endBits"] = row.EndBits.ToString("X16", System.Globalization.CultureInfo.InvariantCulture),
    };

    private static JsonValue? NativeEndpoint(double value) => double.IsFinite(value) ? JsonValue.Create(value) :
        JsonValue.Create(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));

    private static bool HasObservedRawDrift(JsonObject rows) => rows.Any(row =>
        row.Value is JsonObject part && part["rawRangeDifferences"] is JsonArray { Count: > 0 });

    private static JsonObject ReadPopulatedDependencies(ISldWorks app, string parent, string[] childPaths,
        Action requireAuthority, Func<bool> holding, CancellationToken cancel)
    {
        var result = new JsonObject();
        var workingDirectory = app.GetCurrentWorkingDirectory();
        foreach (var search in new[] { false, true })
        {
            RequireHold(holding, cancel);
            var rows = app.GetDocumentDependencies2(parent, false, search, false);
            if (rows is not object[] values || values.Length != childPaths.Length * 2 ||
                values.Any(value => value is not string { Length: > 0 }))
                throw new IOException($"The closed populated parent returned invalid direct references (search={search}).");
            var paths = values.Where((_, index) => index % 2 != 0).Cast<string>().ToArray();
            if (!childPaths.ToHashSet(Paths).SetEquals(paths))
                throw new IOException($"The closed populated parent references a path outside the exact scratch family (search={search}).");
            result[search ? "searched" : "stored"] = JsonSerializer.SerializeToNode(paths, JsonSerializerOptions.Web);
        }
        RestoreVerifiedWorkingDirectory(workingDirectory, app.GetCurrentWorkingDirectory, app.SetCurrentWorkingDirectory, requireAuthority);
        return result;
    }

    private static void RequireSameAssembly(AgentAssemblySnapshot expected, AgentAssemblySnapshot actual,
        PopulationProgress progress, string expectedPhase, string actualPhase)
    {
        const double tolerance = 1e-7;
        var equivalent = expected.EquivalentCopy(actual, tolerance);
        progress.Record($"assemblyGraph/{actualPhase}", "copyComparison", new JsonObject
        {
            ["expectedPhase"] = expectedPhase,
            ["expectedFingerprint"] = expected.Fingerprint(),
            ["actualFingerprint"] = actual.Fingerprint(),
            ["occurrenceTransformTolerance"] = tolerance,
            ["equivalent"] = equivalent,
        });
        if (!equivalent)
            throw new IOException("The saved populated assembly differs from the checked live graph: " +
                expected.DescribeCopyDifference(actual, tolerance));
    }
}
#endif
