#if DEBUG
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Win32.Windows;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private const string StyleAssembly = "U2StyleAssembly.sldasm";
    private const string StylePart = "U2StyleSpline.sldprt";
    private const string StyleSketch = "U2 Acceptance Style Spline";

    private sealed record StyleSeed(string Path, string Sha256);

    private static JsonObject PrepareU2StyleAssembly(ISldWorks app, string instance, string path,
        int pid, DateTimeOffset started, FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireU2FixtureDestination(instance, path, StyleAssembly);
        using var parent = OutputDirectory.Pin(@"C:\SwAgentSpikes", FileObjectIdentity.ReadDirectory(@"C:\SwAgentSpikes"));
        using var ui = new UiDocumentScope();
        RequireHold();
        if (ui.Inventory(app).Length != 0)
            throw new IOException("Prepare the style assembly in an empty disposable session.");

        // These same-revision originals are the empty assembly and saved layout
        // qualified by the archived seeded assembly harness. Only their private copies are opened.
        var (assemblySeed, partSeed) = app.RevisionNumber() switch
        {
            StepRevisionQualification.SolidWorks2024Sp5 => (
                new StyleSeed(@"C:\SwAgentBuild\spec10-2024\x3\create-8d6546a1df07\p\AppData\Local\SwAgentData-e3assemblycreate01716d2d82\backups\c_01M8YHKN8HBY6RHGX3TC4J5JVX\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f.sldasm",
                    "63615E2030DFFAA6F800F41998E32F8D002529BFF804AF1235D7FC2D22B6584A"),
                new StyleSeed(@"C:\SwAgentSpikes\e3saveset0984c795bcbb4e-output\Layout.sldprt",
                    "BCC5C4AB83F7C4AF5E85C6CF14AACA8AC9DCC4AFD2A87CCCA83F9875A0CA281D")),
            StepRevisionQualification.SolidWorks2026Sp0 => (
                new StyleSeed(@"C:\Users\M0obo\AppData\Local\SwAgentData-e3assemblycreatea8a95fac2e\backups\c_01M8V6FE9CCGCDA6GBFN7FZZN4\checkpoint-e19c97a809d74e9aa7e077277a1e5f64\checkpoint-e19c97a809d74e9aa7e077277a1e5f64.sldasm",
                    "36FE85F17792BA0895010D67966DAAADC366EF10FE09B9DCCEF308F0E6505F52"),
                new StyleSeed(@"C:\SwAgentSpikes\e3saveset1c48444cab9442-output\Layout.sldprt",
                    "04F92507D8C1703B05C9DBA1625579B48F11EA14F1A001092E18AE3E1E43FE24")),
            _ => throw new IOException("No same-revision style assembly seeds are qualified."),
        };

        var partPath = Path.Combine(folder, StylePart);
        using var output = parent.CreateChild(Path.GetFileName(folder));
        using var backup = output.CreateChild("backup");
        using var assemblyOriginal = OutputDirectory.Pin(Path.GetDirectoryName(assemblySeed.Path)!,
            FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(assemblySeed.Path)!));
        using var partOriginal = OutputDirectory.Pin(Path.GetDirectoryName(partSeed.Path)!,
            FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(partSeed.Path)!));
        using var assemblySource = assemblyOriginal.OpenForBackup(Path.GetFileName(assemblySeed.Path));
        using var partSource = partOriginal.OpenForBackup(Path.GetFileName(partSeed.Path));
        using var assemblyBackup = Stage(assemblySeed, assemblySource, StyleAssembly);
        using var partBackup = Stage(partSeed, partSource, StylePart);
        var blankAssembly = FileFingerprint.Read(path);
        var blankPart = FileFingerprint.Read(partPath);
        if (blankAssembly.Sha256 != assemblySeed.Sha256 || blankPart.Sha256 != partSeed.Sha256 ||
            blankAssembly.Identity == assemblyBackup.State.Identity || blankPart.Identity == partBackup.State.Identity)
            throw new IOException("The exact staged native destinations no longer match the checked seeds.");
        using var reads = new AssemblyReads();
        var workingDirectory = app.GetCurrentWorkingDirectory();
        string? lastStage = null;
        JsonNode? reopenPresentation = null;
        Record("verified-seeds-and-backups");
        foreach (var input in new[] { path, partPath })
            foreach (var search in new[] { false, true })
            {
                RequireInventory(null);
                if (app.GetDocumentDependencies2(input, false, search, false) is not (null or object[] { Length: 0 }))
                    throw new IOException($"Disposable seed '{input}' has a native dependency.");
            }

        var part = Open(partPath, false, blankPart);
        RequireActive(part, part);
        var partSlot = ui.Identify(part);
        var sketchEvidence = new JsonArray();
        var beforeSketch = ReadStyleFeatures(part, reads);
        var extension = reads.Keep(part.Extension);
        var manager = reads.Keep(part.SketchManager);
        var startingEdit = ActiveStyleSketch(part, reads);
        RecordSketch("before-edit", new
        {
            document = AgentDocuments.Observe(app, part),
            features = beforeSketch.Select(row => row.State).ToArray(),
            active = startingEdit,
        });
        if (beforeSketch.Any(row => string.Equals(row.State.Name, StyleSketch, StringComparison.OrdinalIgnoreCase)) ||
            startingEdit.Document is not null || startingEdit.Manager is not null)
            throw new IOException("The layout seed already has the fixture sketch name or an active sketch.");
        RequireActive(part, part);
        var planeSelected = extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
        RecordSketch("select-plane", new { planeSelected });
        if (!planeSelected)
            throw new IOException("The saved layout has no selectable Front Plane.");
        Record("editing-style-part");
        RequireActive(part, part);
        manager.InsertSketch(true);
        RequireActive(part, part);
        var sketch = reads.Keep(manager.ActiveSketch);
        // The same control polygon and degree-7 style-spline sentinel as the
        // independently verified U2 first-save style refusal fixture.
        double[] points = [-.06, .005, 0, -.05, .018, 0, -.04, .009, 0, -.025, .02, 0,
            -.005, -.01, 0, .015, -.004, 0, .027, .006, 0, .04, .012, 0, .052, -.006, 0,
            .063, -.01, 0, -999999999, -999999999, -999999969];
        RequireActive(part, part);
        RecordSketch("entered-edit", new { active = ActiveStyleSketch(part, reads), is3D = sketch?.Is3D() });
        if (sketch is null || sketch.Is3D())
            throw new IOException("The layout did not enter the expected planar sketch.");
        RequireActive(part, part);
        var created = reads.Keep(manager.CreateSpline2(points, true));
        RequireActive(part, part);
        var createdState = ReadStyleSegment(created);
        RecordSketch("created-spline", new
        {
            returned = createdState,
            active = ActiveStyleSketch(part, reads),
            segments = ReadStyleSegments(sketch, reads, out _),
        });
        if (createdState.IsStyleSpline is not true)
            throw new IOException("The saved layout did not accept the disposable native planar style spline.");

        // Resolve the new sketch once native edit has committed the feature.
        // Matching the feature-tree delta prevents renaming one of the layout's existing sketches.
        RequireActive(part, part);
        part.ClearSelection2(true);
        RequireActive(part, part);
        manager.InsertSketch(true);
        RequireActive(part, part);
        var afterSketch = ReadStyleFeatures(part, reads);
        var activeAfter = ActiveStyleSketch(part, reads);
        var inherited = beforeSketch.Select(row => row.State).ToHashSet();
        var added = afterSketch.Where(row => !inherited.Contains(row.State)).ToArray();
        RecordSketch("exited-edit", new
        {
            active = activeAfter,
            features = afterSketch.Select(row => row.State).ToArray(),
            added = added.Select(row => row.State).ToArray(),
        });
        if (activeAfter.Document is not null || activeAfter.Manager is not null ||
            !inherited.IsSubsetOf(afterSketch.Select(row => row.State)) ||
            added is not [var newFeature] || newFeature.State.Type != "ProfileFeature")
            throw new IOException("Exiting sketch edit did not add exactly one new planar feature to the unchanged layout.");
        RequireActive(part, part);
        newFeature.Feature.Name = StyleSketch;
        RequireActive(part, part);
        var verifiedSketch = ReadStyleSketch(part, reads, RecordSketch);
        if (verifiedSketch.FeatureId != newFeature.State.Id || verifiedSketch.SegmentId != createdState.Id)
            throw new IOException("The named sketch and spline do not match the exact newly created native identities.");
        RecordSketch("verified-new-sketch", new
        {
            feature = verifiedSketch, createdSegmentId = createdState.Id,
            segmentIdPreserved = verifiedSketch.SegmentId == createdState.Id,
        });
        var partSave = Save(part, partSlot, partBackup, blankPart, [partSlot]);
        var savedPart = partSave.File;
        partSlot = partSave.Target;

        var model = Open(path, true, blankAssembly, retained: partSlot);
        var assembly = (AssemblyDoc)model;
        var assemblySlot = ui.Identify(model);
        UiDocument[] family = [partSlot, assemblySlot];
        RequireInventory(assemblySlot, family);
        if (AgentAssemblySnapshot.Read(model, cancel) is not { Components.Length: 0, Mates.Length: 0 })
            throw new IOException("The checked assembly seed is not empty.");

        FileFingerprint savedAssembly;
        using (output.PinForInPlaceEdit(StylePart, savedPart.Identity))
        {
            Record("inserting-style-part");
            RequireSavedSupport(assemblySlot);
            var component = reads.Keep(assembly.AddComponent5(partPath, 0, "", false, "", 0, 0, 0) as Component2);
            RequireSavedSupport(assemblySlot);
            if (component is null || !PathIdentity.Comparer.Equals(component.GetPathName(), partPath) ||
                reads.Keep(component.GetModelDoc2() as ModelDoc2) is not { } mounted || ui.Identify(mounted) != partSlot)
                throw new IOException("The native assembly did not bind the exact saved style part.");
            RequireOccurrence(model, partPath, cancel);
            var assemblySave = Save(model, assemblySlot, assemblyBackup, blankAssembly, family, RequireSavedSupport);
            savedAssembly = assemblySave.File;
            assemblySlot = assemblySave.Target;
            family = [partSlot, assemblySlot];
            RequireSavedSupport(assemblySlot);
        }

        RequireInventory(assemblySlot, family);
        RequireSavedFamily(savedAssembly, savedPart);
        if (model.GetSaveFlag() || part.GetSaveFlag())
            throw new IOException("The independently reopened scratch family must first close cleanly.");
        Record("closing-verified-assembly");
        RequireInventory(assemblySlot, family);
        app.QuitDoc(path);

        RequireAuthority();
        if (ui.Inventory(app) is [var remaining] && remaining == partSlot)
        {
            RequireInventory(partSlot, partSlot);
            RequireSavedFamily(savedAssembly, savedPart);
            if (part.GetSaveFlag())
                throw new IOException("The exact remaining style part is dirty and has been retained.");
            Record("closing-verified-part");
            RequireInventory(partSlot, partSlot);
            app.QuitDoc(partPath);
        }
        RequireInventory(null);
        RequireSavedFamily(savedAssembly, savedPart);

        var reopened = Open(path, true, savedAssembly, autoLoaded: savedPart);
        var proof = ObserveU2StyleAssembly(app, instance, path, hold, cancel);
        if (proof["styleFeatureId"]?.GetValue<int>() != verifiedSketch.FeatureId ||
            proof["styleSegmentId"]?.GetValue<string>() != verifiedSketch.SegmentId ||
            proof["nativeStyleGeometrySha256"]?.GetValue<string>() != verifiedSketch.NativeStyleGeometrySha256 ||
            proof["controlPolygonSha256"]?.GetValue<string>() != verifiedSketch.ControlPolygonSha256)
            throw new IOException("The persisted style feature, segment, curve or control polygon differs from the pre-save witness.");
        var reopenedPart = reads.Keep(app.GetOpenDocumentByName(partPath) as ModelDoc2)
            ?? throw new IOException("The reopened assembly did not load the exact saved component.");
        RequireActive(reopened, reopened, reopenedPart);
        VerifySeed(assemblySeed, assemblySource, assemblyOriginal, assemblyBackup, StyleAssembly);
        VerifySeed(partSeed, partSource, partOriginal, partBackup, StylePart);
        RequireSavedFamily(savedAssembly, savedPart);
        // Leave the private working directory alone after a failed or ambiguous operation.
        RequireActive(reopened, reopened, reopenedPart);
        var currentDirectory = app.GetCurrentWorkingDirectory();
        RequireActive(reopened, reopened, reopenedPart);
        if (!PathIdentity.Comparer.Equals(currentDirectory, workingDirectory) &&
            (string.IsNullOrEmpty(workingDirectory) || !app.SetCurrentWorkingDirectory(workingDirectory)))
            throw new IOException("Could not restore the working directory of the exact private style fixture.");
        RequireActive(reopened, reopened, reopenedPart);
        if (!PathIdentity.Comparer.Equals(app.GetCurrentWorkingDirectory(), workingDirectory))
            throw new IOException("The private style fixture working directory changed during verification.");
        Record("verified-clean-reopen");
        proof["reopened"] = true;
        return proof;

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            parent.RequireCurrent();
            if (!hold.IsHolding)
                throw new IOException("Input authority was released from the disposable style fixture.");
        }

        void RequireAuthority()
        {
            RequireHold();
            output.RequireCurrent();
            RequireHold();
        }

        void RequireActive(ModelDoc2 active, params ModelDoc2[] expected)
        {
            RequireAuthority();
            RequireInventory(ui.Identify(active), expected.Select(ui.Identify).ToArray());
        }

        void RequireInventory(UiDocument? active, params UiDocument[] expected)
        {
            RequireAuthority();
            var observedActive = ui.Active(app);
            var observed = ui.Inventory(app);
            if (!StyleInventoryMatches(active, expected, observedActive, observed))
            {
                Record("inventory-mismatch", new { operation = lastStage, active, expected, observedActive, observed });
                throw new IOException("The active model or exact disposable style inventory changed.");
            }
            RequireAuthority();
        }

        void RecordSketch(string stage, object evidence)
        {
            RequireInventory(partSlot, partSlot);
            sketchEvidence.Add(JsonSerializer.SerializeToNode(new { stage, evidence }, JsonSerializerOptions.Web));
            AtomicFile.Write(Path.Combine(output.Path, "style-sketch-evidence.json"),
                JsonSerializer.SerializeToUtf8Bytes(sketchEvidence, JsonSerializerOptions.Web), flushToDisk: true);
        }

        void RequireSavedSupport(UiDocument target)
        {
            RequireInventory(target, partSlot, target);
            if (output.Find(StylePart) != savedPart.Identity || FileFingerprint.Read(partPath) != savedPart ||
                part.GetSaveFlag())
                throw new IOException("The exact saved style component changed during assembly preparation.");
            RequireInventory(target, partSlot, target);
        }

        void RequireSavedFamily(FileFingerprint assembly, FileFingerprint part)
        {
            RequireAuthority();
            if (FileFingerprint.Read(path) != assembly || FileFingerprint.Read(partPath) != part)
                throw new IOException("A saved native file in the exact style fixture family changed.");
            RequireAuthority();
        }

        void Record(string stage, object? observation = null)
        {
            RequireAuthority();
            WriteProgress(stage, observation);
        }

        void WriteProgress(string stage, object? observation = null)
        {
            output.RequireCurrent();
            AtomicFile.Write(Path.Combine(output.Path, "style-progress.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                instance, stage, assembly = path, part = partPath, observation, reopenPresentation,
                backups = new { assembly = assemblyBackup.State, part = partBackup.State },
            }, JsonSerializerOptions.Web), flushToDisk: true);
            lastStage = stage;
        }

        OutputDirectory.OutputFile Stage(StyleSeed seed, OutputDirectory.OutputFile source, string leaf)
        {
            RequireHold();
            output.RequireCurrent();
            backup.RequireCurrent();
            if (source.State.Sha256 != seed.Sha256)
                throw new IOException($"The verified seed for '{leaf}' changed.");
            source.CopyBackup(Path.Combine(backup.Path, leaf));
            source.CopyBackup(Path.Combine(output.Path, leaf));
            using var staged = output.OpenForBackup(leaf);
            var retained = backup.OpenForBackup(leaf);
            if (staged.State.Sha256 == seed.Sha256 && retained.State.Sha256 == seed.Sha256 &&
                new[] { staged.State.Identity, retained.State.Identity, source.State.Identity }.Distinct().Count() == 3)
                return retained;
            retained.Dispose();
            throw new IOException($"The disposable copy and recovery backup for '{leaf}' could not be verified.");
        }

        void VerifySeed(StyleSeed seed, OutputDirectory.OutputFile source, OutputDirectory directory,
            OutputDirectory.OutputFile retained, string leaf)
        {
            RequireHold();
            if (directory.Find(Path.GetFileName(seed.Path)) != source.State.Identity ||
                source.ReadCurrentState() != source.State || backup.Find(leaf) != retained.State.Identity ||
                retained.ReadCurrentState() != retained.State)
                throw new IOException($"A pinned original or its recovery backup changed for '{leaf}'.");
        }

        ModelDoc2 Open(string file, bool assembly, FileFingerprint expected, UiDocument? retained = null,
            FileFingerprint? autoLoaded = null)
        {
            UiDocument[] before = retained is { } retainedSlot ? [retainedSlot] : [];
            RequireInventory(retained, before);
            var leaf = Path.GetFileName(file);
            using var pin = output.PinForInPlaceEdit(leaf, expected.Identity);
            using var childPin = autoLoaded is null ? null : output.PinForInPlaceEdit(StylePart, autoLoaded.Identity);
            if (FileFingerprint.Read(file) != expected ||
                autoLoaded is not null && FileFingerprint.Read(partPath) != autoLoaded)
                throw new IOException($"The checked native inputs changed before open: '{file}'.");
            var type = (int)(assembly ? swDocumentTypes_e.swDocASSEMBLY : swDocumentTypes_e.swDocPART);
            var options = swOpenDocOptions_e.swOpenDocOptions_Silent |
                (assembly ? swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight : 0);
            int errors = 0, warnings = 0;
            ModelDoc2? opened;
            Action? requirePresentationFrame = null;
            if (autoLoaded is null)
                opened = NativeOpen();
            else
            {
                if (!assembly || retained is not null)
                    throw new IOException("Only the saved assembly may reopen visibly with its resolved private support.");
                RequireInventory(null);
                var frame = LiveStepInputHold.ReadFrame(app);
                var desktop = RequirePrivateFrame(frame);
                requirePresentationFrame = RequireOriginalFrame;
                var frameInitiallyVisible = app.Visible;
                var priorDefault = app.GetDocumentVisible(type);
                bool attemptedDefault = false;
                var presentation = new JsonObject
                {
                    ["pid"] = pid,
                    ["started"] = started,
                    ["frame"] = frame.ToInt64(),
                    ["desktop"] = desktop,
                    ["frameInitiallyVisible"] = frameInitiallyVisible,
                    ["assemblyVisibilityDefault"] = priorDefault,
                };
                reopenPresentation = presentation;
                Record("setting-visible-reopen");
                opened = WithStylePresentationRestore(() =>
                {
                    if (!frameInitiallyVisible)
                    {
                        RequireInventory(null);
                        RequireOriginalFrame();
                        // Leave the frame on this private desktop for the expected
                        // public edit, or for operator inspection if preparation fails.
                        presentation["frameShowAttempted"] = true;
                        Record("showing-private-style-frame");
                        RequireOriginalFrame();
                        app.Visible = true;
                    }
                    if (!priorDefault)
                    {
                        RequireInventory(null);
                        RequireOriginalFrame();
                        attemptedDefault = true;
                        presentation["assemblyVisibilityDefaultChangeAttempted"] = true;
                        Record("setting-private-style-open-preference");
                        RequireOriginalFrame();
                        app.DocumentVisible(true, type);
                    }
                    RequireOriginalFrame();
                    if (!app.Visible || !app.GetDocumentVisible(type))
                        throw new IOException("The exact private SolidWorks frame is not ready for a visible assembly reopen.");
                    return NativeOpen();
                }, () =>
                {
                    if (!attemptedDefault)
                        return;
                    RequireOriginalFrame();
                    if (app.GetDocumentVisible(type) != priorDefault)
                    {
                        RequireOriginalFrame();
                        app.DocumentVisible(priorDefault, type);
                    }
                    RequireOriginalFrame();
                    var actual = app.GetDocumentVisible(type);
                    presentation["assemblyVisibilityDefaultAfter"] = actual;
                    if (actual != priorDefault)
                        throw new IOException("The original private assembly-open visibility preference was not restored.");
                    WriteProgress("restored-style-open-preference");
                }, error =>
                {
                    presentation["styleOpenPreferenceRestoreError"] = error.Message;
                    WriteProgress("style-open-preference-restore-failed");
                });

                string RequirePrivateFrame(nint expectedFrame)
                {
                    RequireAuthority();
                    using var process = Process.GetProcessById(pid);
                    if (process.StartTime.ToUniversalTime() != started.UtcDateTime ||
                        !hold.MatchesHeldFrame(expectedFrame, pid) || LiveStepInputHold.ReadFrame(app) != expectedFrame)
                        throw new IOException("The captured private CAD process generation or interaction frame changed.");
                    return PrivateDesktop.RequireOwnedFrame(expectedFrame, pid);
                }

                void RequireOriginalFrame()
                {
                    if (!string.Equals(RequirePrivateFrame(frame), desktop, StringComparison.Ordinal))
                        throw new IOException("The captured private CAD desktop changed.");
                }

                // Retain the native frame authority through the exact-model show below.
                presentation["assemblyOpenVerifiedOnPrivateFrame"] = true;
            }

            ModelDoc2? NativeOpen()
            {
                Record("opening-" + leaf);
                RequireInventory(retained, before);
                requirePresentationFrame?.Invoke();
                return reads.Keep(app.OpenDoc6(file, type, (int)options, "", ref errors, ref warnings) as ModelDoc2);
            }
            RequireAuthority();
            var inventory = ui.Inventory(app);
            var expectedPaths = new HashSet<string>(PathIdentity.Comparer) { file };
            if (retained is not null)
                expectedPaths.Add(retained.Path);
            if (autoLoaded is not null)
                expectedPaths.Add(partPath);
            if (inventory.Length != expectedPaths.Count || !expectedPaths.SetEquals(inventory.Select(doc => doc.Path)) ||
                retained is not null && !inventory.Contains(retained))
                throw new IOException($"The native open of '{file}' escaped the exact disposable inventory.");
            var slot = inventory.Single(doc => PathIdentity.Comparer.Equals(doc.Path, file));
            var active = ui.Active(app);
            if (active is not null && !inventory.Contains(active))
                throw new IOException("The active document after native open is outside the exact private fixture.");
            RequireInventory(active, inventory);
            if (opened is null || (assembly ? opened is not AssemblyDoc : opened is not PartDoc) ||
                errors != 0 || warnings != 0 || ui.Identify(opened) != slot || opened.IsOpenedReadOnly() ||
                opened.GetSaveFlag() || FileFingerprint.Read(file) != expected ||
                autoLoaded is not null && FileFingerprint.Read(partPath) != autoLoaded)
                throw new IOException($"The disposable native seed '{file}' did not open cleanly ({errors}/{warnings}).");
            if (autoLoaded is not null)
            {
                var child = reads.Keep(app.GetOpenDocumentByName(partPath) as ModelDoc2);
                var childSlot = inventory.Single(doc => PathIdentity.Comparer.Equals(doc.Path, partPath));
                if (child is not PartDoc || ui.Identify(child) != childSlot || child.GetSaveFlag())
                    throw new IOException("The exact clean saved component is absent from the private reopened assembly.");
                var assemblyBefore = AgentDocuments.Observe(app, opened);
                var childBefore = AgentDocuments.Observe(app, child);
                var selection = UiSelection.Capture(ui, opened);
                var requireFrame = requirePresentationFrame ?? throw new IOException("The assembly has no bound private presentation frame.");
                requireFrame();
                if (!opened.Visible)
                    throw new IOException("The native visible reopen left the private assembly window hidden.");
                if (selection.Picks.Count != 0)
                    throw new IOException("The independently reopened assembly has a native selection.");
                if (active != slot)
                {
                    RequireInventory(active, inventory);
                    requireFrame();
                    int activationErrors = 0;
                    var activated = reads.Keep(app.ActivateDoc3(slot.Title, false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activationErrors) as ModelDoc2);
                    RequireInventory(slot, inventory);
                    if (activationErrors != 0 || activated is null || ui.Identify(activated) != slot)
                        throw new IOException($"Could not activate the exact private reopened assembly ({activationErrors}).");
                }
                RequireInventory(slot, inventory);
                requireFrame();
                var assemblyAfter = AgentDocuments.Observe(app, opened);
                var childAfter = AgentDocuments.Observe(app, child);
                var afterSelection = UiSelection.Capture(ui, opened);
                var presentation = reopenPresentation ?? throw new IOException("The visible reopen observation was not initialized.");
                presentation["documentWitness"] = JsonSerializer.SerializeToNode(
                    new { active = slot, assemblyBefore, assemblyAfter, childBefore, childAfter }, JsonSerializerOptions.Web);
                Record("checking-visible-reopen");
                if (!StylePresentationPreserved(assemblyBefore, assemblyAfter, childBefore, childAfter) ||
                    !selection.Matches(ui, afterSelection, opened))
                    throw new IOException("Showing the exact reopened assembly changed unexpected document or selection state.");
                requireFrame();
                Record("verified-visible-reopen");
            }
            RequireInventory(slot, inventory);
            return opened;
        }

        (FileFingerprint File, UiDocument Target) Save(ModelDoc2 model, UiDocument target,
            OutputDirectory.OutputFile retained, FileFingerprint staged, UiDocument[] expected,
            Action<UiDocument>? requireSupport = null)
        {
            RequireInventory(target, expected);
            var file = target.Path;
            var leaf = Path.GetFileName(file);
            using var pin = output.PinForInPlaceEdit(leaf, staged.Identity);
            if (!PathIdentity.Comparer.Equals(model.GetPathName(), file) ||
                backup.Find(leaf) != retained.State.Identity || retained.ReadCurrentState() != retained.State ||
                FileFingerprint.Read(file) != staged || !model.GetSaveFlag())
                throw new IOException($"The native save for '{leaf}' lost its checked destination or backup.");
            Record("saving-" + leaf, new { target, expected, staged });
            requireSupport?.Invoke(target);
            RequireInventory(target, expected);
            int errors = 0, warnings = 0;
            var saved = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
            RequireAuthority();
            var active = ui.Active(app);
            var observed = ui.Inventory(app);
            var after = StyleSaveTarget(target, expected, active, observed);
            Record("native-save-return-" + leaf, new { target, expected, active, observed, saved, errors, warnings, staged });
            if (after is null)
                throw new IOException("The active model or exact disposable style inventory changed during the native save.");
            var finalInventory = expected.Select(item => item == target ? after : item).ToArray();
            RequireInventory(after, finalInventory);
            requireSupport?.Invoke(after);
            if (!PathIdentity.Comparer.Equals(model.GetPathName(), file) || output.Find(leaf) != staged.Identity ||
                backup.Find(leaf) != retained.State.Identity || retained.ReadCurrentState() != retained.State)
                throw new IOException($"The returned native save for '{leaf}' lost its exact private file or backup.");
            var current = FileFingerprint.Read(file);
            if (!saved || errors != 0 || warnings != 0 || model.GetSaveFlag() ||
                current.Identity != staged.Identity || current.Sha256 == staged.Sha256)
                throw new IOException($"The exact disposable native save failed for '{leaf}' ({errors}/{warnings}).");
            RequireInventory(after, finalInventory);
            Record("verified-saved-" + leaf, new { previous = target, current = after, beforeFile = staged, afterFile = current });
            return (current, after);
        }

    }

    internal static T WithStylePresentationRestore<T>(Func<T> operation, Action restore, Action<Exception> recordFailure)
    {
        ExceptionDispatchInfo? primary = null;
        ExceptionDispatchInfo? restoration = null;
        T result = default!;
        try { result = operation(); }
        catch (Exception error) { primary = ExceptionDispatchInfo.Capture(error); }
        finally
        {
            try { restore(); }
            catch (Exception error)
            {
                restoration = ExceptionDispatchInfo.Capture(error);
                try { recordFailure(error); }
                catch (Exception evidenceError)
                {
                    (primary?.SourceException ?? error).Data["StylePresentationRecoveryEvidenceError"] = evidenceError.Message;
                }
                if (primary is not null)
                    primary.SourceException.Data["StylePresentationRestoreError"] = error.Message;
            }
        }
        (primary ?? restoration)?.Throw();
        return result;
    }

    internal static bool StylePresentationPreserved(AgentDocumentState assemblyBefore, AgentDocumentState assemblyAfter,
        AgentDocumentState childBefore, AgentDocumentState childAfter) =>
        !assemblyBefore.Dirty && !childBefore.Dirty && assemblyAfter == assemblyBefore with { Visible = true } &&
        childBefore == childAfter;

    internal static bool StyleInventoryMatches(UiDocument? expectedActive, UiDocument[] expected,
        UiDocument? observedActive, UiDocument[] observed) =>
        expectedActive == observedActive && expected.Length == observed.Length &&
        expected.ToHashSet().SetEquals(observed);

    internal static UiDocument? StyleSaveTarget(UiDocument target, UiDocument[] expected,
        UiDocument? active, UiDocument[] observed)
    {
        if (active is null || !expected.Contains(target) || active.Identity != target.Identity ||
            !PathIdentity.Comparer.Equals(target.Path, active.Path))
            return null;
        if (active != target)
        {
            // SolidWorks 2024 SP5 uppercases the native extension on Save3.
            // Accept case only in the extension of the saved target; the same
            // COM identity, folder, filename stem and all sibling slots must remain.
            var extension = Path.GetExtension(target.Path);
            if ((!PathIdentity.Comparer.Equals(extension, ".sldprt") && !PathIdentity.Comparer.Equals(extension, ".sldasm")) ||
                !string.Equals(Path.ChangeExtension(target.Path, null), Path.ChangeExtension(active.Path, null),
                    StringComparison.Ordinal) ||
                (active.Title != target.Title &&
                    (target.Title != Path.GetFileName(target.Path) || active.Title != Path.GetFileName(active.Path))))
                return null;
        }

        UiDocument[] after = expected.Select(item => item == target ? active : item).ToArray();
        return StyleInventoryMatches(active, after, active, observed) ? active : null;
    }

    private static JsonObject ObserveU2StyleAssembly(ISldWorks app, string instance, string path,
        FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireU2FixtureDestination(instance, path, StyleAssembly);
        var partPath = Path.Combine(folder, StylePart);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        using var ui = new UiDocumentScope();
        using var reads = new AssemblyReads();
        if (!hold.IsHolding)
            throw new IOException("The style fixture observation lost input authority.");
        using var assembly = AgentDocuments.Resolve(app, path);
        using var part = AgentDocuments.Resolve(app, partPath);
        if (assembly.State.Dirty || !assembly.State.Visible || part.State.Dirty ||
            ui.Active(app) != ui.Identify(assembly.Model) ||
            !new[] { ui.Identify(assembly.Model), ui.Identify(part.Model) }.ToHashSet().SetEquals(ui.Inventory(app)) ||
            AgentDocuments.Inventory(app).Length != 2 || !hold.IsHolding)
            throw new IOException("The style fixture observation requires the exact clean active assembly and part.");
        var (snapshot, occurrence) = RequireOccurrence(assembly.Model, partPath, cancel);
        var native = ((AssemblyDoc)assembly.Model).GetComponents(true);
        if (native is not object[] { Length: 1 } components || reads.Keep(components[0]) is not Component2 component ||
            reads.Keep(component.GetModelDoc2() as ModelDoc2) is not { } loaded || ui.Identify(loaded) != ui.Identify(part.Model) ||
            part.State.Configuration != occurrence.Configuration)
            throw new IOException("The reopened style fixture does not have the exact clean active assembly and resolved part.");
        var style = ReadStyleSketch(part.Model, reads);
        output.RequireCurrent();
        cancel.ThrowIfCancellationRequested();
        if (!hold.IsHolding)
            throw new IOException("The style fixture observation lost input authority.");
        var backupPath = Path.Combine(folder, "backup");
        using var backup = OutputDirectory.Pin(backupPath, FileObjectIdentity.ReadDirectory(backupPath));
        using var assemblyBackup = backup.OpenForBackup(StyleAssembly);
        using var partBackup = backup.OpenForBackup(StylePart);
        return (JsonObject)JsonSerializer.SerializeToNode(new
        {
            backup = new
            {
                assembly = new { path = Path.Combine(backupPath, StyleAssembly), state = assemblyBackup.State },
                part = new { path = Path.Combine(backupPath, StylePart), state = partBackup.State },
            },
            assembly = assembly.State, part = part.State, sketch = style.Name, isStyleSpline = true,
            styleFeatureId = style.FeatureId, styleSegmentId = style.SegmentId, style.NativeStyleGeometrySha256,
            style.ControlPolygonSha256, style.ControlPolygonEdges,
            occurrence, snapshotSha256 = snapshot.Fingerprint(),
            assemblyFile = FileFingerprint.Read(path), partFile = FileFingerprint.Read(partPath),
        }, JsonSerializerOptions.Web)!;
    }

    private static (AgentAssemblySnapshot Snapshot, AssemblyOccurrence Occurrence) RequireOccurrence(ModelDoc2 model,
        string partPath, CancellationToken cancel)
    {
        var snapshot = AgentAssemblySnapshot.Read(model, cancel);
        if (snapshot.Components is not [var occurrence] || occurrence.Virtual || occurrence.DocumentDirty != false ||
            !PathIdentity.Comparer.Equals(occurrence.Path, partPath) || snapshot.Mates.Length != 0)
            throw new IOException("Expected exactly one clean, resolved, external style part and no mates.");
        return (snapshot, occurrence);
    }

    private sealed record StyleFeatureState(string Name, string Type, int Id);
    private sealed record StyleFeature(Feature Feature, StyleFeatureState State);
    private sealed record StyleSketchState(string Name, int FeatureId, string SegmentId,
        string NativeStyleGeometrySha256, string ControlPolygonSha256, int ControlPolygonEdges);

    internal sealed record StylePolygonEdge(string? Id, bool Construction, double[] Start, double[] End);
    private sealed record StyleSegmentState(string? RuntimeType, int? NativeType, string? Id,
        bool? Construction, bool? IsStyleSpline, int? CurveType);

    private static StyleFeatureState StyleFeatureIdentity(Feature feature) =>
        new(feature.Name, feature.GetTypeName2(), feature.GetID());

    private static StyleFeature[] ReadStyleFeatures(ModelDoc2 model, AssemblyReads reads)
    {
        var result = new List<StyleFeature>();
        for (var feature = reads.Keep(model.FirstFeature() as Feature); feature is not null;
            feature = reads.Keep(feature.GetNextFeature() as Feature))
            result.Add(new(feature, StyleFeatureIdentity(feature)));
        return [.. result];
    }

    private sealed record StyleActiveSketch(StyleFeatureState? Document, StyleFeatureState? Manager);

    private static StyleActiveSketch ActiveStyleSketch(ModelDoc2 part, AssemblyReads reads)
    {
        var viaDocument = reads.Keep(part.GetActiveSketch2());
        var viaManager = reads.Keep(reads.Keep(part.SketchManager).ActiveSketch);
        return new(viaDocument is null ? null : StyleFeatureIdentity((Feature)viaDocument),
            viaManager is null ? null : StyleFeatureIdentity((Feature)viaManager));
    }

    private static StyleSegmentState ReadStyleSegment(object? entity)
    {
        if (entity is not SketchSegment segment)
            return new(entity?.GetType().FullName, null, null, null, null, null);
        var spline = segment as SketchSpline;
        var style = spline?.IsStyleSpline;
        var id = ComObjects.AsArray(segment.GetID());
        return new(entity.GetType().FullName, segment.GetType(),
            id is [int first, int second] ? FormattableString.Invariant($"{first}:{second}") : null,
            segment.ConstructionGeometry, style, style is true ? spline!.CurveType : null);
    }

    private static StyleSegmentState[] ReadStyleSegments(Sketch sketch, AssemblyReads reads, out object?[] native)
    {
        native = ComObjects.AsArray(sketch.GetSketchSegments());
        reads.KeepAll(native);
        return native.Select(ReadStyleSegment).ToArray();
    }

    private static StyleSketchState ReadStyleSketch(ModelDoc2 part, AssemblyReads reads,
        Action<string, object>? record = null)
    {
        var features = ReadStyleFeatures(part, reads);
        var named = features.Where(row => row.State.Name == StyleSketch && row.State.Type == "ProfileFeature").ToArray();
        var lookup = reads.Keep(((PartDoc)part).FeatureByName(StyleSketch) as Feature);
        var active = ActiveStyleSketch(part, reads);
        record?.Invoke("resolving-named-sketch", new
        {
            active,
            treeMatches = named.Select(row => row.State).ToArray(),
            nameLookup = lookup is null ? null : StyleFeatureIdentity(lookup),
            features = features.Select(row => row.State).ToArray(),
        });
        if (named is not [var match] || active.Document is not null || active.Manager is not null)
            throw new IOException("The closed native feature tree does not contain exactly one named planar style sketch.");
        if (lookup is not null && StyleFeatureIdentity(lookup) != match.State)
            throw new IOException("Native style sketch lookup disagrees with the exact feature-tree identity.");
        if (reads.Keep(match.Feature.GetSpecificFeature2()) is not Sketch sketch || sketch.Is3D())
            throw new IOException("The exact native style feature does not resolve to a planar sketch.");

        var segments = ReadStyleSegments(sketch, reads, out var nativeSegments);
        record?.Invoke("reading-native-segments", new { feature = match.State, active, segments });
        var styleIndexes = Enumerable.Range(0, segments.Length)
            .Where(index => segments[index].NativeType == (int)swSketchSegments_e.swSketchSPLINE).ToArray();
        if (styleIndexes is not [var styleIndex] ||
            segments[styleIndex] is not { Id: { } identity, Construction: false, IsStyleSpline: true, CurveType: 3 } ||
            nativeSegments[styleIndex] is not SketchSegment segment)
            throw new IOException("Expected exactly one non-construction degree-7 style spline in the named planar sketch.");
        if (reads.Keep(segment.GetCurve()) is not Curve curve ||
            !curve.GetEndParams(out var start, out var end, out var closed, out var periodic))
            throw new IOException("The planar style spline has no readable native curve.");
        var data = reads.Keep(curve.GetBCurveParams5(WantCubicIn: false, WantNRational: false,
            ForceNonPeriodic: false, IsClosed: closed));
        if (data is null || !data.GetControlPoints(out var rawControls) || !data.GetKnotPoints(out var rawKnots) ||
            rawControls is not double[] { Length: > 0 } controls || rawKnots is not double[] { Length: > 0 } knots ||
            data.Dimension != 3 || data.Order != 8 || data.ControlPointsCount != 10 || controls.Length != 30 ||
            data.KnotPointsCount != 18 || knots.Length != 18 || closed || periodic || data.Periodic != 0 ||
            !controls.All(double.IsFinite) || !knots.All(double.IsFinite) || !double.IsFinite(start) || !double.IsFinite(end) ||
            start >= end || knots.Zip(knots.Skip(1)).Any(pair => pair.First > pair.Second) ||
            knots.Take(data.Order).Any(knot => knot != start) ||
            knots.TakeLast(data.Order).Any(knot => knot != end) || knots[data.Order] <= start ||
            knots[^(data.Order + 1)] >= end)
            throw new IOException("The planar style spline has no readable native control or knot data.");
        var native = new
        {
            kind = curve.Identity(), start, end, closed, periodic, data.Dimension,
            data.Order, dataPeriodic = data.Periodic, data.ControlPointsCount, data.KnotPointsCount, controls, knots,
        };
        record?.Invoke("native-style-curve", native);
        // SketchSegment.GetCurve evaluates in sketch space. GetBCurveParams5
        // describes that same curve, and the line's SketchPoint X/Y/Z are also
        // sketch coordinates. The clamped endpoint evaluations verify the frame
        // before the raw control vertices are used to validate the polygon.
        var sketchControls = controls.Chunk(3).ToArray();
        var evaluatedStart = (curve.Evaluate2(start, 0) as double[])?.Take(3).ToArray();
        var evaluatedEnd = (curve.Evaluate2(end, 0) as double[])?.Take(3).ToArray();
        if (record is not null)
        {
            var transform = reads.Keep(sketch.ModelToSketchTransform);
            record("native-style-coordinate-frame", new
            {
                sketchControls, evaluatedStart, evaluatedEnd, modelToSketch = transform?.ArrayData,
            });
        }
        if (!StyleControlsMatchCurveEndpoints(sketchControls, evaluatedStart, evaluatedEnd))
            throw new IOException("The raw controls do not agree with the clamped native curve endpoints in sketch coordinates.");

        var edges = new List<StylePolygonEdge>();
        for (int index = 0; index < segments.Length; index++)
        {
            if (index == styleIndex)
                continue;
            if (segments[index].NativeType != (int)swSketchSegments_e.swSketchLINE ||
                nativeSegments[index] is not SketchLine line)
                throw new IOException("The style sketch contains an unrelated native segment outside its control polygon.");
            var first = reads.Keep(line.GetStartPoint2() as SketchPoint);
            var last = reads.Keep(line.GetEndPoint2() as SketchPoint);
            if (first is null || last is null)
                throw new IOException("A native style control polygon line has unreadable endpoints.");
            edges.Add(new(segments[index].Id, segments[index].Construction is true,
                [first.X, first.Y, first.Z], [last.X, last.Y, last.Z]));
        }
        var ordered = edges.OrderBy(edge => edge.Id, StringComparer.Ordinal).ToArray();
        record?.Invoke("native-style-control-polygon", new { sketchControls, edges = ordered });
        if (!StyleControlPolygonMatches(sketchControls, ordered))
            throw new IOException("The construction lines do not form exactly the native style spline control polygon.");

        return new(match.State.Name, match.State.Id, identity,
            Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(native))),
            Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ordered))), ordered.Length);
    }

    internal static bool StyleControlsMatchCurveEndpoints(double[][] controls, double[]? start, double[]? end) =>
        controls.Length >= 2 && start is not null && end is not null &&
        SameStylePoint(controls[0], start) && SameStylePoint(controls[^1], end);

    internal static bool StyleControlPolygonMatches(double[][] controls, StylePolygonEdge[] edges)
    {
        // The SP5 fixture reports native line IDs 0:1 through 8:9. Match the
        // complete chain and compare both line endpoints to its owning curve.
        if (controls.Length < 2 || edges.Length != controls.Length - 1 ||
            controls.Any(point => point.Length != 3 || !point.All(double.IsFinite)))
            return false;
        for (int index = 0; index < edges.Length; index++)
        {
            var expectedId = FormattableString.Invariant($"{index}:{index + 1}");
            var matches = edges.Where(edge => edge.Id == expectedId).ToArray();
            var first = controls[index];
            var last = controls[index + 1];
            if (matches is not [{ Construction: true } edge] || SameStylePoint(first, last) ||
                !(SameStylePoint(edge.Start, first) && SameStylePoint(edge.End, last) ||
                  SameStylePoint(edge.Start, last) && SameStylePoint(edge.End, first)))
                return false;
        }
        return true;
    }

    private static bool SameStylePoint(double[] a, double[] b) => a.Length == 3 && b.Length == 3 &&
        a.Zip(b).All(pair => double.IsFinite(pair.First) && double.IsFinite(pair.Second) &&
            Math.Abs(pair.First - pair.Second) <= 1e-10);

    private static string RequireU2FixtureDestination(string instance, string path, string expectedLeaf)
    {
        const string prefix = "e3saveset";
        if (instance.Length != prefix.Length + 14 || !instance.StartsWith(prefix, StringComparison.Ordinal) ||
            !instance[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new IOException("Use an exact disposable U2 acceptance instance for the style fixture.");
        var folder = Path.Combine(@"C:\SwAgentSpikes", instance + "-output");
        if (!PathIdentity.Comparer.Equals(path, Path.Combine(folder, expectedLeaf)))
            throw new IOException("Use the exact private style assembly destination.");
        return folder;
    }
}
#endif
