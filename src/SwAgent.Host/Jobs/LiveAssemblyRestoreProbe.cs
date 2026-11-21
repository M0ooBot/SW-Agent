#if HOLD_OFF_PROBE
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Exercises component reload with a geometric mate oracle in an empty pinned test instance.</summary>
internal sealed class LiveAssemblyRestoreProbe(ISldWorks app, FixtureGeneration generation, CancellationToken cancel)
{
    private const double Baseline = .020;
    private const double Edited = .030;
    private const double Tolerance = 1e-7;
    private const string DimensionName = "D1@Boss-Extrude1";
    private const string ParentEdit = "ProbeUnrelatedParentPlane";
    private const string MateName = "ProbeDepthMate";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly double[] TargetPose = [1, 0, 0, 0, 1, 0, 0, 0, 1, .03, .01, .04, 1, 0, 0, 0];

    internal static JsonObject Run(ISldWorks app, FixtureGeneration generation, string mode, CancellationToken cancel) =>
        new LiveAssemblyRestoreProbe(app, generation, cancel).Run(mode);

    private JsonObject Run(string mode)
    {
        Require(app.GetDocumentCount() == 0, "Start in an empty disposable SolidWorks instance.");
        var directory = Directory.CreateTempSubdirectory("swagent-component-restore-");
        string folder = directory.FullName;
        var folderIdentity = FileObjectIdentity.ReadDirectory(folder);
        string PathFor(string role, string extension = "SLDPRT") =>
            Path.Combine(folder, directory.Name + "-" + role + "." + extension);
        string target = PathFor("target");
        string follower = PathFor("follower");
        string parent = PathFor("parent", "SLDASM");
        string baseline = PathFor("baseline-backup");
        string edited = PathFor("edited-backup");
        var evidence = new JsonObject
        {
            ["mode"] = mode,
            ["folder"] = folder,
            ["targetPath"] = target,
            ["followerPath"] = follower,
            ["parentPath"] = parent,
            ["baselineBackup"] = baseline,
            ["editedBackup"] = edited,
            ["verified"] = false,
        };
        using var setup = new ComReads();
        var owned = new Dictionary<string, FileObjectIdentity>(Paths);
        ModelDoc2? parentModel = null;
        bool publicationStarted = false;
        bool baselineReloaded = false;
        var stage = "create-blocks";
        try
        {
            CheckDirectory();
            var part = New(swDocumentTypes_e.swDocPART, setup);
            MeasurementFixtureJob.Extrude(part, [0, 0, 0, .04, .02, Baseline]);
            Save(part, target, copy: false, setup);
            var targetBefore = FileFingerprint.Read(target);
            owned.Add(target, targetBefore.Identity);
            CheckInventory();
            ClosedPartSnapshot.Copy(target, baseline);
            var baselineFile = FileFingerprint.Read(baseline);
            Require(SameBytes(targetBefore, baselineFile) && targetBefore.Identity != baselineFile.Identity &&
                FileFingerprint.Read(target) == targetBefore, "The independent baseline backup does not match the target.");
            var depth = setup.Add(part.Parameter(DimensionName) as Dimension)
                ?? throw new IOException("The target has no extrusion depth dimension.");
            Require(Near(depth.SystemValue, Baseline), "The original extrusion depth differs from the fixture specification.");
            Require(depth.SetSystemValue3(Edited, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) == 0 &&
                part.EditRebuild3() && Near(depth.SystemValue, Edited), "Could not generate the edited target backup.");
            Save(part, edited, copy: true, setup);
            var editedFile = FileFingerprint.Read(edited);
            Require(!SameBytes(editedFile, baselineFile) && FileFingerprint.Read(target) == targetBefore,
                "The edited archive must differ without altering the baseline target on disk.");
            Close(target, part);
            part = Open(target, swDocumentTypes_e.swDocPART, setup);
            var other = New(swDocumentTypes_e.swDocPART, setup);
            MeasurementFixtureJob.Extrude(other, [0, 0, 0, .025, .015, .010]);
            Save(other, follower, copy: false, setup);
            var followerFile = FileFingerprint.Read(follower);
            owned.Add(follower, followerFile.Identity);

            stage = "create-assembly";
            parentModel = New(swDocumentTypes_e.swDocASSEMBLY, setup);
            var asm = (AssemblyDoc)parentModel;
            var a = setup.Add(asm.AddComponent5(target, 0, "", false, "", 0, 0, 0))
                ?? throw new IOException("Failed to insert the target component.");
            var b = setup.Add(asm.AddComponent5(follower, 0, "", false, "", .18, .02, 0))
                ?? throw new IOException("Failed to insert the follower component.");
            string targetName = a.Name2;
            string followerName = b.Name2;
            evidence["targetComponent"] = targetName;
            evidence["followerComponent"] = followerName;
            Place(parentModel, a, TargetPose, fix: true, setup);
            Place(parentModel, b, [1, 0, 0, 0, 1, 0, 0, 0, 1, .18, .02, 0, 1, 0, 0, 0], fix: false, setup);
            Require(parentModel.EditRebuild3(), "Initial assembly rebuild failed.");
            bool dirtyMode = mode == "dirty";
            if (!dirtyMode)
                AddMate(parentModel, a, b, setup);
            Save(parentModel, parent, copy: false, setup);
            var parentFile = FileFingerprint.Read(parent);
            owned.Add(parent, parentFile.Identity);
            CheckInventory();

            // Close the setup documents and reopen only the parent. The next access to each
            // part is via the resolved component, as in a normal assembly-only session.
            Close(parent, parentModel);
            CloseIfOpen(target);
            CloseIfOpen(follower);
            OpenParent();
            if (dirtyMode)
            {
                using var reads = new ComReads();
                var current = Parent();
                AddMate(current, Component((AssemblyDoc)current, targetName, target, reads),
                    Component((AssemblyDoc)current, followerName, follower, reads), reads);
                var plane = reads.Add(((AssemblyDoc)current).FeatureByName("Right Plane") as Feature)
                    ?? throw new IOException("The unrelated parent reference plane could not be located.");
                plane.Name = ParentEdit;
                current.SetSaveFlag();
            }

            stage = "sample-before-edit";
            var before = Record("beforeEdit", Baseline, expectedPose: null, requireDirty: dirtyMode);
            Require(before.GeometryMatches && before.ParentEditsMatch && before.SaveFlagMatches,
                "The baseline failed its fixture oracle. See beforeEdit.");
            var currentTarget = targetBefore;

            stage = "apply-edited-file";
            bool editRebuilt = Swap(edited, editedFile, "editSwap");
            var afterEdit = Record("afterEdit", Edited, before.Sample.FollowerPose, requireDirty: dirtyMode ? true : null);
            stage = "restore-baseline-file";
            bool restoreRebuilt = Swap(baseline, baselineFile, "restoreSwap");
            baselineReloaded = true;
            var afterRestore = Record("afterRestore", Baseline, before.Sample.FollowerPose, requireDirty: dirtyMode);

            stage = "verify";
            bool targetRestored = SameBytes(targetBefore, FileFingerprint.Read(target));
            bool parentDiskUnchanged = FileFingerprint.Read(parent) == parentFile;
            bool followerDiskUnchanged = FileFingerprint.Read(follower) == followerFile;
            bool geometryVerified = editRebuilt && restoreRebuilt && afterEdit.GeometryMatches && afterRestore.GeometryMatches;
            bool parentPreserved = afterEdit.ParentEditsMatch && afterRestore.ParentEditsMatch &&
                afterEdit.SaveFlagMatches && afterRestore.SaveFlagMatches && parentDiskUnchanged;
            bool verified = geometryVerified && parentPreserved && targetRestored && followerDiskUnchanged;
            evidence["targetRestoredBytes"] = targetRestored;
            evidence["parentDiskUnchanged"] = parentDiskUnchanged;
            evidence["followerDiskUnchanged"] = followerDiskUnchanged;
            evidence["rebuildsSucceeded"] = editRebuilt && restoreRebuilt;
            evidence["geometryVerified"] = geometryVerified;
            evidence["parentPreserved"] = parentPreserved;
            evidence["parentRemainedOpen"] = mode != "reopen";
            evidence["parentBecameDirtyAfterEdit"] = !before.Sample.ParentDirty && afterEdit.Sample.ParentDirty;
            evidence["parentDirtiedReferencing"] = mode != "reopen" && !before.Sample.ParentDirty && afterRestore.Sample.ParentDirty;
            evidence["parentReopenedClean"] = mode == "reopen" && !afterRestore.Sample.ParentDirty;
            evidence["verified"] = verified;
            evidence["outcome"] = !geometryVerified ? "assemblyVerificationInconclusive" :
                verified ? "verified" : "preservationFailed";
            if (!targetRestored || !parentDiskUnchanged || !followerDiskUnchanged || !restoreRebuilt ||
                !afterRestore.GeometryMatches || !afterRestore.ParentEditsMatch || dirtyMode && !afterRestore.SaveFlagMatches)
            {
                evidence["recovery"] = RecoveryEvidence();
                evidence["remainingDocuments"] = app.GetDocumentCount();
                return evidence;
            }
            stage = "cleanup";
            Close(parent, Parent());
            CloseIfOpen(target);
            CloseIfOpen(follower);
            Require(app.GetDocumentCount() == 0, "The disposable instance is not empty after cleanup.");
            evidence["closedOwnedFixtures"] = true;

            void OpenParent()
            {
                parentModel = Open(parent, swDocumentTypes_e.swDocASSEMBLY, setup);
                using var reads = new ComReads();
                int activationErrors = 0;
                var activated = reads.Add(app.ActivateDoc3(parentModel.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors) as ModelDoc2);
                Require(activated is not null && UndoProbeJob.SameDocument(activated, parentModel),
                    $"Failed to activate the owned assembly (errors {activationErrors}).");
                CheckInventory();
            }

            ModelDoc2 Parent()
            {
                Require(parentModel is not null, "The assembly has not been opened.");
                RequireCurrent(parent, parentModel!);
                Require(parentModel!.Visible, "The parent assembly is no longer visible.");
                return parentModel;
            }

            Observation Record(string label, double expectedDepth, double[]? expectedPose, bool? requireDirty)
            {
                var sample = Read(Parent(), targetName, target, followerName, follower);
                var desired = (double[])(expectedPose ?? sample.FollowerPose).Clone();
                desired[9] = .18;
                desired[10] = .02;
                desired[11] = TargetPose[11] + expectedDepth;
                var expectedPoint = new[] { TargetPose[9] + .02, TargetPose[10] + .01, TargetPose[11] + expectedDepth };
                var findings = new List<string>();
                if (!Near(sample.PartDepth, expectedDepth))
                    findings.Add("Native child document has the wrong extrusion depth.");
                if (!SameFrame(sample.TargetPose, TargetPose))
                    findings.Add("Fixed target changed its assembly transform.");
                if (sample.FacePoints.Length != 1 || !SameFrame(sample.FacePoints[0], expectedPoint))
                    findings.Add("Component body does not put its far face at the expected assembly point.");
                if (!SameFrame(sample.FollowerPose, desired))
                    findings.Add("Follower transform did not track the mate face.");
                if (!sample.MateHealthy)
                    findings.Add("The named mate or its component entities are missing, changed, or report a problem.");
                if (!sample.MateEntities.TryGetValue(targetName, out var targetEntity) ||
                    !MatePlaneMatches(targetEntity, TargetPose[9], TargetPose[10], expectedPoint[2]) ||
                    !sample.MateEntities.TryGetValue(followerName, out var followerEntity) ||
                    !MatePlaneMatches(followerEntity, desired[9], desired[10], desired[11]))
                    findings.Add("A mate entity's assembly-space plane disagrees with the expected face location.");
                if (!IsResolved(sample.TargetResolution) || !IsResolved(sample.FollowerResolution))
                    findings.Add("Both fixture components must be resolved.");
                if (sample.AssemblyDiagnostics != 0)
                    findings.Add("SolidWorks reports assembly warnings or rebuild errors.");
                bool geometryMatches = findings.Count == 0;
                bool parentEditsMatch = sample.UnrelatedParentEdit == dirtyMode;
                bool saveFlagMatches = !requireDirty.HasValue || sample.ParentDirty == requireDirty;
                if (!parentEditsMatch)
                    findings.Add("The unrelated parent reference-plane rename differs from the trial expectation.");
                if (!saveFlagMatches)
                    findings.Add("The parent save flag differs from the trial expectation.");
                evidence[label] = JsonSerializer.SerializeToNode(new
                {
                    sample,
                    expectedDepth,
                    expectedPoint,
                    expectedFollowerPose = desired,
                    geometryMatches,
                    parentEditsMatch,
                    saveFlagMatches,
                    findings,
                });
                return new(sample, geometryMatches, parentEditsMatch, saveFlagMatches);
            }

            bool Swap(string archive, FileFingerprint archiveFile, string label)
            {
                var trace = new JsonObject();
                evidence[label] = trace;
                CheckInventory();
                var current = Parent();
                if (mode == "reopen")
                {
                    Require(FileFingerprint.Read(parent) == parentFile,
                        "The top-level reopen control requires the unchanged saved assembly.");
                    // The control owns the whole rig. Solver/rebuild bookkeeping on the parent
                    // may dirty it, but there is no unsaved parent edit in this route.
                    Close(parent, current);
                    CloseIfOpen(target);
                    CloseIfOpen(follower);
                    Require(app.GetDocumentCount() == 0, "The reopen control could not release the whole fixture.");
                    Replace();
                    OpenParent();
                    bool reopenedRebuild = Parent().EditRebuild3();
                    trace["rebuild"] = reopenedRebuild;
                    return reopenedRebuild;
                }

                using (var reads = new ComReads())
                {
                    var live = Child(current, reads);
                    Require(!live.Visible && !live.GetSaveFlag(), "Release requires a clean, component-only target.");
                    var extension = reads.Add(live.Extension)!;
                    int released = extension.ReloadOrReplace(true, target, true, true);
                    trace["releaseCode"] = released;
                    Require(released == 0 && Child(Parent(), reads).IsOpenedReadOnly(),
                        "The component did not release its file as read-only.");
                }

                Replace();
                using (var reads = new ComReads())
                {
                    var live = Child(Parent(), reads);
                    int reloaded = reads.Add(live.Extension)!.ReloadOrReplace(false, target, true, true);
                    trace["reloadCode"] = reloaded;
                    Require(reloaded == 0 && !Child(Parent(), reads).IsOpenedReadOnly(),
                        "Reload did not restore a writable target component.");
                }
                trace["beforeRebuild"] = JsonSerializer.SerializeToNode(Read(Parent(), targetName, target, followerName, follower));
                bool rebuilt = Parent().EditRebuild3();
                trace["rebuild"] = rebuilt;
                trace["afterEditRebuild"] = JsonSerializer.SerializeToNode(Read(Parent(), targetName, target, followerName, follower));
                bool forced = Parent().ForceRebuild3(true);
                trace["forceTopRebuild"] = forced;
                return rebuilt && forced;

                ModelDoc2 Child(ModelDoc2 assembly, ComReads reads)
                {
                    var component = Component((AssemblyDoc)assembly, targetName, target, reads);
                    var child = reads.Add(component.GetModelDoc2() as ModelDoc2)
                        ?? throw new IOException("The named component is no longer loaded.");
                    RequireCurrent(target, child);
                    return child;
                }

                void Replace()
                {
                    CheckInventory();
                    CheckDirectory();
                    Require(FileFingerprint.Read(archive) == archiveFile && FileFingerprint.Read(target) == currentTarget &&
                        FileFingerprint.Read(parent) == parentFile && FileFingerprint.Read(follower) == followerFile,
                        "A fixture or archive changed before replacement.");
                    // A read-only component still denies deletion. Write only the verified
                    // original NTFS object, retaining both independent archives.
                    using (var input = ClosedPartSnapshot.OpenForBackup(archive))
                    using (var output = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                    {
                        Require(MatchesOpenFile(input, archiveFile) && MatchesOpenFile(output, currentTarget),
                            "The open file handles do not identify the verified archive and target states.");
                        input.Position = 0;
                        output.Position = 0;
                        publicationStarted = true;
                        input.CopyTo(output);
                        output.SetLength(input.Length);
                        output.Flush(flushToDisk: true);
                    }
                    var published = FileFingerprint.Read(target);
                    Require(published.Identity == currentTarget.Identity && SameBytes(published, archiveFile) &&
                        FileFingerprint.Read(archive) == archiveFile, "Published bytes did not match the verified archive.");
                    currentTarget = published;
                    trace["publishedSha256"] = published.Sha256;
                }
            }
        }
        catch (Exception ex) when (IsProbeFailure(ex) || ex is OperationCanceledException && publicationStarted)
        {
            evidence["verified"] = false;
            evidence["outcome"] = "assemblyVerificationInconclusive";
            evidence["failureStage"] = stage;
            evidence["error"] = ex.Message;
            if (publicationStarted)
                evidence["recovery"] = RecoveryEvidence();
            try { evidence["remainingDocuments"] = app.GetDocumentCount(); }
            catch (COMException inventoryError) { evidence["inventoryError"] = inventoryError.Message; }
        }

        return evidence;

        JsonObject RecoveryEvidence() => new()
        {
            ["needed"] = true,
            ["baselineReloadReturned"] = baselineReloaded,
            ["target"] = ObserveFile(target),
            ["baselineArchive"] = ObserveFile(baseline),
            ["editedArchive"] = ObserveFile(edited),
            ["parent"] = ObserveFile(parent),
            ["follower"] = ObserveFile(follower),
        };

        void CheckDirectory()
        {
            cancel.ThrowIfCancellationRequested();
            Require(FixtureGeneration.Read(app) == generation && FileObjectIdentity.ReadDirectory(folder) == folderIdentity,
                "The pinned SolidWorks process or fixture folder changed.");
        }

        void CheckInventory()
        {
            CheckDirectory();
            using var reads = new ComReads();
            foreach (var item in ComObjects.AsArray(app.GetDocuments()))
                reads.Add(item);
            foreach (var item in reads.Items)
                Require(item is ModelDoc2 model && owned.TryGetValue(model.GetPathName(), out var identity) &&
                    FileObjectIdentity.Read(model.GetPathName()) == identity,
                    "The SolidWorks inventory includes a document outside the private fixture.");
        }

        void RequireCurrent(string path, ModelDoc2 model)
        {
            CheckInventory();
            using var reads = new ComReads();
            var current = reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2);
            Require(current is not null && Paths.Equals(model.GetPathName(), path) &&
                Paths.Equals(current.GetPathName(), path) && UndoProbeJob.SameDocument(model, current),
                "The current model no longer identifies the owned path: " + path);
        }

        void Close(string path, ModelDoc2 model)
        {
            RequireCurrent(path, model);
            app.QuitDoc(path);
            using var reads = new ComReads();
            Require(reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2) is null, "The fixture did not close: " + path);
        }

        void CloseIfOpen(string path)
        {
            using var reads = new ComReads();
            if (reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2) is { } model)
                Close(path, model);
        }

        ModelDoc2 Open(string path, swDocumentTypes_e type, ComReads reads)
        {
            CheckInventory();
            using (var existing = new ComReads())
                Require(existing.Add(app.GetOpenDocumentByName(path) as ModelDoc2) is null, "The fixture is already open.");
            Require(owned.TryGetValue(path, out var identity) && FileObjectIdentity.Read(path) == identity,
                "Only an owned file may be reopened.");
            int errors = 0, warnings = 0;
            var options = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
            var model = reads.Add(app.OpenDoc6(path, (int)type, (int)options, "", ref errors, ref warnings));
            const int supportedWarning = (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen;
            Require(model is not null && Paths.Equals(model.GetPathName(), path) && errors == 0 &&
                (warnings & ~supportedWarning) == 0, $"OpenDoc6 could not reopen {path} ({errors}/{warnings}).");
            return model!;
        }
    }

    private ModelDoc2 New(swDocumentTypes_e type, ComReads reads)
    {
        string template = app.GetDocumentTemplate((int)type, "", 0, 0, 0);
        Require(File.Exists(template), "A configured fixture template is required: " + type);
        var model = reads.Add(app.NewDocument(template, 0, 0, 0) as ModelDoc2);
        Require(model is not null && model.GetType() == (int)type && string.IsNullOrEmpty(model.GetPathName()),
            "The template did not create a new " + type);
        return model!;
    }

    private static void Save(ModelDoc2 model, string path, bool copy, ComReads reads)
    {
        Require(!Path.Exists(path), "The fixture destination already exists: " + path);
        var extension = reads.Add(model.Extension)!;
        int errors = 0, warnings = 0;
        var options = swSaveAsOptions_e.swSaveAsOptions_Silent;
        if (copy)
            options |= swSaveAsOptions_e.swSaveAsOptions_Copy;
        bool saved = extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings);
        Require(saved && File.Exists(path) && errors == 0 && warnings == 0 &&
            (copy || (Paths.Equals(model.GetPathName(), path) && !model.GetSaveFlag())),
            $"The fixture save failed for {path} ({errors}/{warnings}).");
    }

    private void Place(ModelDoc2 model, Component2 component, double[] pose, bool fix, ComReads reads)
    {
        var asm = (AssemblyDoc)model;
        if (component.IsFixed())
        {
            Require(component.Select4(false, null, false), "Could not select a fixed fixture component.");
            asm.UnfixComponent();
        }
        var math = reads.Add((MathUtility)app.GetMathUtility())!;
        component.Transform2 = reads.Add((MathTransform)math.CreateTransform(pose));
        if (fix)
        {
            Require(component.Select4(false, null, false), "Could not select the target component to fix it.");
            asm.FixComponent();
        }
        model.ClearSelection2(true);
        Require(component.IsFixed() == fix && SameFrame(Pose(component, reads), pose), "A component did not retain its specified pose.");
    }

    private static void AddMate(ModelDoc2 parent, Component2 a, Component2 b, ComReads reads)
    {
        var body = reads.Add(a.GetBody() as Body2) ?? throw new IOException("The target component has no resolved body.");
        var face = FaceAt(body, Baseline, reads) ?? throw new IOException("Could not locate the target's 20 mm mate face.");
        var selection = reads.Add((SelectionMgr)parent.SelectionManager)!;
        var data = reads.Add((SelectData)selection.CreateSelectData())!;
        data.Mark = 1;
        var plane = reads.Add(b.FeatureByName("Front Plane"))
            ?? throw new IOException("The follower has no Front Plane.");
        parent.ClearSelection2(true);
        Require(((Entity)face).Select4(false, data) && plane.Select2(true, 1), "Selecting both mate entities failed.");
        var mate = reads.Add(((AssemblyDoc)parent).AddMate5((int)swMateType_e.swMateCOINCIDENT,
            (int)swMateAlign_e.swMateAlignCLOSEST, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int error));
        Require(mate is not null && error == (int)swAddMateError_e.swAddMateError_NoError, $"Mate insertion failed ({error}).");
        var feature = FindMateFeature(parent, expectedName: null, reads)
            ?? throw new IOException("The fixture's coincident mate does not appear in the feature tree.");
        feature.Name = MateName;
        parent.ClearSelection2(true);
        Require(parent.EditRebuild3(), "The baseline assembly mate did not rebuild.");
    }

    private Sample Read(ModelDoc2 parent, string targetName, string target, string followerName, string follower)
    {
        using var reads = new ComReads();
        var asm = (AssemblyDoc)parent;
        var a = Component(asm, targetName, target, reads);
        var b = Component(asm, followerName, follower, reads);
        var part = reads.Add(a.GetModelDoc2() as ModelDoc2)
            ?? throw new IOException("The named component has no loaded part.");
        var dimension = reads.Add(part.Parameter(DimensionName) as Dimension)
            ?? throw new IOException("The target's native extrusion depth is missing.");
        var body = reads.Add(a.GetBody() as Body2) ?? throw new IOException("The target component has no resolved body.");
        var math = reads.Add((MathUtility)app.GetMathUtility())!;
        var transform = reads.Add(a.Transform2)!;
        // GetBody is the component's own body (including assembly-level changes).
        // Its coordinates are local to the part, even when retrieved from the assembly.
        var points = new List<double[]>();
        foreach (double z in new[] { Baseline, Edited })
        {
            if (FaceAt(body, z, reads) is null)
                continue;
            var local = reads.Add((MathPoint)math.CreatePoint(new[] { .02, .01, z }))!;
            var world = reads.Add((MathPoint)local.MultiplyTransform(transform))!;
            points.Add((double[])world.ArrayData);
        }
        var mateFeature = FindMateFeature(parent, MateName, reads);
        var mate = reads.Add(mateFeature?.GetSpecificFeature2() as Mate2);
        int? mateError = mateFeature?.GetErrorCode2(out _);
        bool? mateSuppressed = mateFeature?.IsSuppressed();
        var entities = new Dictionary<string, double[]?>(StringComparer.Ordinal);
        if (mate is not null)
        {
            for (int i = 0; i < mate.GetMateEntityCount(); i++)
            {
                var entity = reads.Add(mate.MateEntity(i));
                var component = reads.Add(entity?.ReferenceComponent);
                if (component is not null)
                    entities[component.Name2] = entity?.EntityParams as double[];
            }
        }
        return new(dimension.SystemValue, points.ToArray(), Pose(a, reads), Pose(b, reads),
            (swComponentSuppressionState_e)a.GetSuppression(),
            (swComponentSuppressionState_e)b.GetSuppression(), mateError, mateSuppressed,
            mateError == 0 && mateSuppressed == false && entities.Count == 2 &&
                entities.ContainsKey(targetName) && entities.ContainsKey(followerName),
            entities, reads.Add(parent.Extension)!.GetWhatsWrongCount(), parent.GetSaveFlag(),
            reads.Add(asm.FeatureByName(ParentEdit)) is not null);
    }

    private static Feature? FindMateFeature(ModelDoc2 parent, string? expectedName, ComReads reads)
    {
        for (var feature = reads.Add(parent.FirstFeature() as Feature); feature is not null;
             feature = reads.Add(feature.GetNextFeature() as Feature))
        {
            if (feature.GetTypeName2() != "MateGroup")
                continue;
            for (var child = reads.Add(feature.GetFirstSubFeature() as Feature); child is not null;
                 child = reads.Add(child.GetNextSubFeature() as Feature))
            {
                if (child.GetTypeName2() == "MateCoincident" && (expectedName is null || child.Name == expectedName))
                    return child;
            }
        }
        return null;
    }

    private static Face2? FaceAt(Body2 body, double z, ComReads reads)
    {
        var faces = ComObjects.AsArray(body.GetFaces());
        foreach (var item in faces)
            reads.Add(item);
        foreach (var face in faces.OfType<Face2>())
        {
            if (reads.Add(face.GetSurface() as Surface)?.IsPlane() == true &&
                face.GetClosestPointOn(.02, .01, z) is double[] { Length: >= 3 } point &&
                Near(point[0], .02) && Near(point[1], .01) && Near(point[2], z))
                return face;
        }
        return null;
    }

    private static Component2 Component(AssemblyDoc asm, string name, string path, ComReads reads)
    {
        var component = reads.Add(asm.GetComponentByName(name));
        Require(component is not null && Paths.Equals(component.GetPathName(), path),
            "A named component no longer references its original private path: " + name);
        return component!;
    }

    private static double[] Pose(Component2 component, ComReads reads) =>
        reads.Add(component.Transform2)?.ArrayData as double[] ??
        throw new IOException("The named component's transform is unavailable: " + component.Name2);

    private static bool SameFrame(double[] actual, double[] expected) =>
        actual.Length == expected.Length && actual.Zip(expected).All(axis => Near(axis.First, axis.Second));
    private static bool MatePlaneMatches(double[]? parameters, double x, double y, double z) =>
        parameters is { Length: >= 6 } p && Near(p[0], x) && Near(p[1], y) && Near(p[2], z) &&
        Near(p[3], 0) && Near(p[4], 0) && Near(Math.Abs(p[5]), 1);
    private static bool IsResolved(swComponentSuppressionState_e state) =>
        state is swComponentSuppressionState_e.swComponentResolved or swComponentSuppressionState_e.swComponentFullyResolved;
    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) <= Tolerance;
    private static bool SameBytes(FileFingerprint actual, FileFingerprint expected) =>
        actual.Length == expected.Length && actual.Sha256 == expected.Sha256;
    private static bool MatchesOpenFile(FileStream stream, FileFingerprint expected) =>
        FileObjectIdentity.ReadSingleStream(stream.SafeFileHandle) == expected.Identity &&
        stream.Length == expected.Length && Convert.ToHexString(SHA256.HashData(stream)) == expected.Sha256;
    private static bool IsProbeFailure(Exception ex) =>
        ex is IOException or InvalidOperationException or UnauthorizedAccessException or COMException or Win32Exception;

    private static JsonObject ObserveFile(string path)
    {
        var observation = new JsonObject { ["path"] = path };
        try
        {
            var file = FileFingerprint.Read(path);
            observation["sha256"] = file.Sha256;
            observation["length"] = file.Length;
        }
        catch (Exception ex) when (IsProbeFailure(ex)) { observation["error"] = ex.Message; }
        return observation;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new IOException(reason);
    }

    private sealed record Observation(Sample Sample, bool GeometryMatches, bool ParentEditsMatch, bool SaveFlagMatches);
    private sealed record Sample(double PartDepth, double[][] FacePoints, double[] TargetPose, double[] FollowerPose,
        swComponentSuppressionState_e TargetResolution, swComponentSuppressionState_e FollowerResolution,
        int? MateError, bool? MateSuppressed, bool MateHealthy,
        Dictionary<string, double[]?> MateEntities, int AssemblyDiagnostics, bool ParentDirty, bool UnrelatedParentEdit);

    private sealed class ComReads : IDisposable
    {
        private readonly List<object> _items = [];
        internal IReadOnlyList<object> Items => _items;

        internal T? Add<T>(T? value) where T : class
        {
            if (value is not null)
                _items.Add(value);
            return value;
        }

        public void Dispose()
        {
            for (int i = _items.Count - 1; i >= 0; i--)
                ComObjects.Release(_items[i]);
        }
    }
}
#endif
