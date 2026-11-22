#if HOLD_OFF_PROBE
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Processes;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    private void CaptureStudy(JsonObject evidence, ModelDoc2 parent, string targetName, string target,
        string followerName, string follower, OutputDirectory fixture, Func<bool> holding, Action? takeOver)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var reads = new ComReads();
        var assembly = (AssemblyDoc)parent;
        var child = reads.Add(Component(assembly, targetName, target, reads).GetModelDoc2() as ModelDoc2)
            ?? throw new IOException("The source child is unresolved.");
        var sibling = reads.Add(Component(assembly, followerName, follower, reads).GetModelDoc2() as ModelDoc2)
            ?? throw new IOException("The source sibling is unresolved.");
        string[] sources = [parent.GetPathName(), target, follower];
        var saved = sources.Select(FileFingerprint.Read).ToArray();
        var originalIds = saved.Select(state => state.Identity).ToHashSet();
        using var controls = takeOver is null ? fixture.CreateChild("study-controls") : null;
        var alias = controls is null ? null : Path.Combine(controls.Path, "alias.SLDPRT");
        if (alias is not null)
        {
            Require(CreateStudyHardLink(alias, target, 0), "Could not create the disposable NTFS identity-alias control.");
            Require(FileObjectIdentity.Read(alias) == saved[1].Identity, "The NTFS alias did not point to the original child.");
        }
        using var observation = FileWriteObservation.Arm(sources, cancel);
        observation.CaptureBaseline(cancel);
        using var ui = new UiDocumentScope();
        var sourceUi = ui.Inventory(app).ToHashSet();
        var sourceActive = ui.Identify(parent);
        Require(sourceUi.Count == sources.Length && ui.Active(app) == sourceActive, "The source UI inventory changed.");
        RequireBound();
        ApplyDepth(child, Edited);
        Require(parent.EditRebuild3() && parent.ForceRebuild3(true), "Could not solve the assembly with the dirty child.");
        RequireBound();
        using var childLive = LivePartState.Capture(child, DimensionName, cancel, compareStrict: true);
        using var siblingLive = LivePartState.Capture(sibling, DimensionName, cancel, compareStrict: true);
        Require(childLive.Dirty && Near(childLive.Metres, Edited) && !Near(childLive.Metres, Baseline),
            "The fixture does not have a dirty child distinct from its saved baseline.");
        var sourceAssembly = LoadedAssemblyRestoreEvidence.ReadParent(parent, sources[0], cancel);
        var sourceMate = LoadedAssemblyMateEvidence.Read(parent, target, childLive.Metres, follower, siblingLive.Metres);
        evidence["originalInputs"] = JsonSerializer.SerializeToNode(sources.Zip(saved, (path, state) => new { path, state }));
        evidence["savedChildDepthMetres"] = Baseline;
        evidence["liveChildDepthMetres"] = childLive.Metres;
        evidence["liveChildDirty"] = childLive.Dirty;
        evidence["liveChildFingerprint"] = childLive.NativeContentSha256();

        using var run = fixture.CreateChild("study-run");
        var tag = Guid.NewGuid().ToString("N");
        var names = new[] { tag + "-study.SLDASM", tag + "-child.SLDPRT", tag + "-sibling.SLDPRT" };
        var paths = names.Select(name => Path.Combine(run.Path, name)).ToArray();
        var manifestPath = Path.Combine(run.Path, StudyCapturePublication.ManifestName);
        evidence["runFolder"] = run.Path;
        evidence["runFolderIdentity"] = JsonSerializer.SerializeToNode(run.Identity);
        evidence["sourcePid"] = generation.Pid;
        evidence["sourceStartUtcTicks"] = generation.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        LiveStepSource.SaveNativeCopy(child, paths[1]);
        LiveStepSource.SaveNativeCopy(sibling, paths[2]);
        LiveStepSource.SaveNativeCopy(parent, paths[0]);
        takeOver?.Invoke();
        if (!holding() && takeOver is not null)
        {
            evidence["takeoverRejected"] = true;
            evidence["originalsPreserved"] = CheckOriginals();
            evidence["capturePublished"] = File.Exists(manifestPath);
            return;
        }
        RequireBound();

        var beforeReferences = ClosedPartReferenceGraph.ReadDirect(app, paths[0]);
        Require(beforeReferences.ToHashSet(Paths).SetEquals([target, follower]),
            "The plain Saved As Copy did not establish the known original-link control.");
        evidence["plainCopyReferences"] = JsonSerializer.SerializeToNode(beforeReferences);
        ExpectRefused("originalLinksRejected", () => VerifyClosedGraph(run, paths));
        Relink(run, paths[0], target, paths[1]);
        Relink(run, paths[0], follower, paths[2]);
        var fingerprints = VerifyClosedGraph(run, paths);
        evidence["capturedFiles"] = JsonSerializer.SerializeToNode(paths.Zip(fingerprints, (path, state) => new { path, state }));
        evidence["remappedReferences"] = JsonSerializer.SerializeToNode(ClosedPartReferenceGraph.ReadDirect(app, paths[0]));

        if (controls is not null)
        {
            var unresolved = Path.Combine(controls.Path, "unresolved.SLDASM");
            var disappearing = Path.Combine(controls.Path, "missing.SLDPRT");
            var goodSibling = Path.Combine(controls.Path, "sibling.SLDPRT");
            ClosedPartSnapshot.Copy(paths[0], unresolved);
            ClosedPartSnapshot.Copy(paths[1], disappearing);
            ClosedPartSnapshot.Copy(paths[2], goodSibling);
            Relink(controls, unresolved, paths[1], disappearing);
            Relink(controls, unresolved, paths[2], goodSibling);
            _ = VerifyClosedGraph(controls, [unresolved, disappearing, goodSibling]);
            File.Delete(disappearing);
            ExpectRefused("unresolvedReferenceRejected", () => VerifyClosedGraph(controls, [unresolved, disappearing, goodSibling]));
            ExpectRefused("originalIdentityAliasRejected", () => VerifyClosedGraph(controls, [unresolved, alias!, goodSibling]));
        }

        RequireBound();
        using var pinnedParent = run.OpenForBackup(names[0]);
        using var pinnedChild = run.OpenForBackup(names[1]);
        using var pinnedSibling = run.OpenForBackup(names[2]);
        var pinned = new[] { pinnedParent.State, pinnedChild.State, pinnedSibling.State };
        Require(pinned.Zip(fingerprints).All(pair => pair.First.Identity == pair.Second.Identity &&
            pair.First.Length == pair.Second.Length && Paths.Equals(pair.First.Sha256, pair.Second.Sha256)),
            "A captured file changed before the read-only SolidWorks open.");
        var privateDepth = VerifyResolvedAssembly();
        Require(fingerprints.SequenceEqual(VerifyClosedGraph(run, paths)), "Opening the private assembly changed captured bytes.");
        Require(CheckOriginals(), "The original disk bytes or live geometry changed during capture.");
        RequireBound();
        evidence["capturedChildDepthMetres"] = privateDepth;
        evidence["originalsPreserved"] = true;
        evidence["solidWorksRevision"] = app.RevisionNumber();
        evidence["elapsedMs"] = clock.ElapsedMilliseconds;
        var published = (JsonObject)evidence.DeepClone();
        published["verified"] = true;
        published["capturePublished"] = true;
        published["manifest"] = manifestPath;
        using var receipt = fixture.CreateChild("study-receipt");
        evidence["captureSha256"] = StudyCapturePublication.Commit(receipt, run, JsonSerializer.SerializeToUtf8Bytes(published), () =>
        {
            Require(CheckLiveOriginals(), "The original live models changed before capture publication.");
            RequireBound();
            Require(CheckSavedOriginals(), "The original disk changed before capture publication.");
            cancel.ThrowIfCancellationRequested();
            Require(ProcessIdentity.IsRunning(generation.Pid, generation.Started) == true && holding(),
                "Input hold or process ownership was lost at capture publication.");
        });
        evidence["capturePublished"] = true;
        evidence["manifest"] = manifestPath;
        observation.Dispose();
        if (alias is not null)
        {
            try
            {
                controls!.RequireCurrent();
                if (controls.Find(Path.GetFileName(alias)) == saved[1].Identity)
                    File.Delete(alias);
            }
            catch (Exception error) when (IsProbeFailure(error))
            {
                evidence["aliasCleanupWarning"] = error.Message;
            }
        }

        void RequireBound()
        {
            cancel.ThrowIfCancellationRequested();
            fixture.RequireCurrent();
            Require(FixtureGeneration.Read(app) == generation && holding(), "Input hold or process ownership was lost during study capture.");
        }

        bool CheckOriginals() => CheckLiveOriginals() && CheckSavedOriginals();

        bool CheckSavedOriginals() =>
            sources.Select(FileFingerprint.Read).SequenceEqual(saved) && observation.Verify(cancel).Count == 0;

        bool CheckLiveOriginals()
        {
            using var afterChild = LivePartState.Capture(child, DimensionName, cancel, compareStrict: true);
            using var afterSibling = LivePartState.Capture(sibling, DimensionName, cancel, compareStrict: true);
            return ui.Inventory(app).ToHashSet().SetEquals(sourceUi) && ui.Active(app) == sourceActive &&
                childLive.SameLiveState(afterChild, (PartDoc)child) && siblingLive.SameLiveState(afterSibling, (PartDoc)sibling) &&
                LoadedAssemblyRestoreEvidence.ReadParent(parent, sources[0], cancel) == sourceAssembly &&
                LoadedAssemblyMateEvidence.Read(parent, target, childLive.Metres, follower, siblingLive.Metres) == sourceMate;
        }

        void Relink(OutputDirectory folder, string privateParent, string oldPath, string newPath)
        {
            RequireBound();
            var identity = FileObjectIdentity.Read(privateParent);
            Require(!originalIds.Contains(identity), "The proposed private parent aliases a source file.");
            using var pin = folder.PinForInPlaceEdit(Path.GetFileName(privateParent), identity);
            Require(app.ReplaceReferencedDocument(privateParent, oldPath, newPath),
                $"SolidWorks did not remap '{oldPath}' to '{newPath}'.");
        }

        FileFingerprint[] VerifyClosedGraph(OutputDirectory folder, string[] expected)
        {
            folder.RequireCurrent();
            var identities = new HashSet<FileObjectIdentity>(originalIds);
            var files = new List<FileFingerprint>();
            foreach (var path in expected)
            {
                var anchor = folder.Find(Path.GetFileName(path));
                Require(Paths.Equals(Path.GetDirectoryName(path), folder.Path) && anchor is not null && identities.Add(anchor.Value),
                    $"The study dependency is missing, escapes its run folder or aliases another file: '{path}'.");
                var fingerprint = FileFingerprint.Read(path);
                Require(fingerprint.Identity == anchor, "A study dependency changed identity while reading it.");
                files.Add(fingerprint);
            }
            var graph = ClosedPartReferenceGraph.Inspect(app, expected[0], cancel);
            Require(graph.Select(node => node.Path).ToHashSet(Paths).SetEquals(expected) &&
                graph[0].References.ToHashSet(Paths).SetEquals(expected.Skip(1)) &&
                graph.Skip(1).All(node => node.References.Length == 0), "The private assembly reference closure differs from the exact run folder.");
            return [.. files];
        }

        void ExpectRefused(string field, Action verify)
        {
            try { verify(); }
            catch (IOException error)
            {
                evidence[field] = error.Message;
                return;
            }
            throw new IOException($"The {field} control unexpectedly passed.");
        }

        double VerifyResolvedAssembly()
        {
            using var privateReads = new ComReads();
            int errors = 0, warnings = 0;
            var flags = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly |
                swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
            var model = privateReads.Add(app.OpenDoc6(paths[0], (int)swDocumentTypes_e.swDocASSEMBLY, (int)flags, "", ref errors, ref warnings));
            try
            {
                // The three anchored file handles deliberately deny write access during this read-only open.
                const int expectedWarnings = (int)(swFileLoadWarning_e.swFileLoadWarning_NeedsRegen |
                    swFileLoadWarning_e.swFileLoadWarning_ReadOnly | swFileLoadWarning_e.swFileLoadWarning_SharingViolation);
                evidence["privateOpenWarnings"] = warnings;
                Require(model is AssemblyDoc && model.IsOpenedReadOnly() && Paths.Equals(model.GetPathName(), paths[0]) && errors == 0 &&
                    (warnings & ~expectedWarnings) == 0 && !sourceUi.Contains(ui.Identify(model)),
                    $"The private assembly did not reopen in the verified run folder ({errors}/{warnings}).");
                var expected = new HashSet<string>(paths.Skip(1), Paths);
                var nameMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var components = ComObjects.AsArray(((AssemblyDoc)model!).GetComponents(false));
                Require(components.Length == 2, "The private assembly did not open with exactly two resolved components.");
                double? measured = null;
                foreach (var item in components)
                {
                    var component = privateReads.Add(item as Component2) ?? throw new IOException("The private component is unresolved.");
                    var resolved = privateReads.Add(component.GetModelDoc2() as ModelDoc2);
                    var path = component.GetPathName();
                    Require(resolved is PartDoc && resolved.IsOpenedReadOnly() && expected.Remove(path) && Paths.Equals(resolved.GetPathName(), path) &&
                        !sourceUi.Contains(ui.Identify(resolved)) &&
                        !originalIds.Contains(FileObjectIdentity.Read(path)), $"The resolved study component escapes the copied set: '{path}'.");
                    using var state = LivePartState.Capture(resolved!, DimensionName, cancel, compareStrict: true);
                    var targetComponent = Paths.Equals(path, paths[1]);
                    Require(nameMap.TryAdd(component.Name2, targetComponent ? targetName : followerName),
                        "The copied assembly's resolved component names are ambiguous.");
                    var source = targetComponent ? childLive : siblingLive;
                    Require(source.SameModel(state, (PartDoc)resolved!), $"The private study component differs from its original live geometry: '{path}'.");
                    if (targetComponent)
                        measured = state.Metres;
                }
                var parentContent = LoadedAssemblyRestoreEvidence.ReadParentContent(model!,
                    ReadModelState.Capture(model!, full: true, cancel), cancel, nameMap);
                Require(parentContent == sourceAssembly.ContentSha256,
                    "The privately opened assembly does not reproduce the live source assembly's mapped native content.");
                var mate = LoadedAssemblyMateEvidence.Read(model!, paths[1], childLive.Metres, paths[2], siblingLive.Metres);
                var mappedPath = Paths.Equals(mate.FixedPath, paths[1]) ? target : follower;
                Require((mate with { FixedPath = mappedPath }) == sourceMate,
                    "The privately opened assembly has different mates or component placements.");
                evidence["capturedParentFingerprint"] = parentContent;
                evidence["liveParentFingerprint"] = sourceAssembly.ContentSha256;
                return measured ?? throw new IOException("The dirty child was not independently measured.");
            }
            finally
            {
                var opened = ui.Inventory(app).Where(doc => !sourceUi.Contains(doc)).ToArray();
                foreach (var path in paths)
                {
                    if (opened.Any(doc => Paths.Equals(doc.Path, path)))
                        app.QuitDoc(path);
                }
                int activateErrors = 0;
                _ = privateReads.Add(app.ActivateDoc3(parent.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors));
            }
        }
    }

    internal static JsonObject ContinueRetainedStudy(ISldWorks app, FixtureGeneration generation, string manifest, bool edit,
        string? expectedHash, CancellationToken cancel, PublicStudyCaptureProbe.Request? inspect = null)
    {
        var runFolder = Path.GetDirectoryName(manifest);
        var fixture = runFolder is null ? null : Path.GetDirectoryName(runFolder);
        var stem = Path.GetFileName(fixture);
        Require(Path.IsPathFullyQualified(manifest) && Paths.Equals(manifest, Path.GetFullPath(manifest)) &&
            Path.GetFileName(manifest) == "capture.json" && Path.GetFileName(runFolder) == "study-run" &&
            stem is not null && stem.StartsWith("swagent-component-restore-", StringComparison.Ordinal) && fixture is not null &&
            Paths.Equals(Path.GetDirectoryName(fixture), Path.TrimEndingDirectorySeparator(Path.GetTempPath())),
            "The manifest must belong to a retained disposable capture run.");
        using var pinned = OutputDirectory.Pin(runFolder!, FileObjectIdentity.ReadDirectory(runFolder!));
        using var manifestFile = pinned.OpenForBackup(StudyCapturePublication.ManifestName, StudyCapturePublication.MaxManifestBytes);
        var capture = StudyCapturePublication.ReadCommitted(pinned, manifestFile, expectedHash);
        Require(capture.GetProperty("verified").GetBoolean() && capture.GetProperty("retainedSource").GetBoolean() &&
            capture.GetProperty("sourcePid").GetInt32() == generation.Pid &&
            capture.GetProperty("sourceStartUtcTicks").GetString() == generation.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
            capture.GetProperty("runFolderIdentity").Deserialize<FileObjectIdentity>() == pinned.Identity &&
            Paths.Equals(capture.GetProperty("runFolder").GetString(), pinned.Path),
            "The durable capture was produced by a different process or run folder.");

        var original = ReadFiles("originalInputs");
        string[] sourcePaths = [Path.Combine(fixture!, stem + "-parent.SLDASM"), Path.Combine(fixture!, stem + "-target.SLDPRT"),
            Path.Combine(fixture!, stem + "-follower.SLDPRT")];
        Require(original.Select(file => file.Path).SequenceEqual(sourcePaths, Paths) &&
            original.All(file => FileFingerprint.Read(file.Path) == file.State),
            "The original saved files no longer match the exact disposable fixture.");
        var copies = ReadFiles("capturedFiles");
        Require(copies.Length == 3 && copies.All(file => Paths.Equals(Path.GetDirectoryName(file.Path), pinned.Path) &&
            pinned.Find(Path.GetFileName(file.Path)) == file.State.Identity && FileFingerprint.Read(file.Path) == file.State),
            "The verified run changed after capture.");

        using var ui = new UiDocumentScope();
        var inventory = ui.Inventory(app);
        Require(inventory.Length == sourcePaths.Length && inventory.Select(document => document.Path).ToHashSet(Paths).SetEquals(sourcePaths),
            "The visible source process does not hold exactly the disposable assembly fixture.");
        using var reads = new ComReads();
        var parent = reads.Add(app.GetOpenDocumentByName(sourcePaths[0]) as ModelDoc2);
        Require(parent is AssemblyDoc && parent.Visible && Paths.Equals(parent.GetPathName(), sourcePaths[0]),
            "The exact visible disposable assembly is unavailable.");
        cancel.ThrowIfCancellationRequested();
        pinned.RequireCurrent();
        if (inspect is not null)
            return PublicStudyCaptureProbe.Observe(inspect, @"C:\SwAgentSpikes\fixtures", generation.Pid,
                generation.Started.UtcTicks, original, cancel);
        if (!edit)
        {
            foreach (var source in sourcePaths)
            {
                if (reads.Add(app.GetOpenDocumentByName(source) as ModelDoc2) is { } document && Paths.Equals(document.GetPathName(), source))
                    app.QuitDoc(source);
            }
            Require(app.GetDocumentCount() == 0, "The retained disposable assembly did not close cleanly.");
            return new JsonObject { ["released"] = true, ["remainingDocuments"] = 0, ["manifest"] = manifest };
        }

        var componentName = capture.GetProperty("targetComponent").GetString()!;
        var child = reads.Add(Component((AssemblyDoc)parent!, componentName, sourcePaths[1], reads).GetModelDoc2() as ModelDoc2)
            ?? throw new IOException("The exact target component is unavailable.");
        Require(ui.Active(app) == ui.Identify(parent!), "Re-activate the disposable assembly before the user-slot edit.");
        using var before = LivePartState.Capture(child, DimensionName, cancel, compareStrict: true);
        Require(before.Dirty && Near(before.Metres, Edited) &&
            before.NativeContentSha256() == capture.GetProperty("liveChildFingerprint").GetString(),
            "The retained child is no longer the dirty captured state.");
        using var observe = FileWriteObservation.Arm(sourcePaths, cancel);
        observe.CaptureBaseline(cancel);
        const double newDepth = .035;
        ApplyDepth(child, newDepth);
        Require(parent!.EditRebuild3() && parent.ForceRebuild3(true), "The disposable user-side assembly did not rebuild.");
        using var after = LivePartState.Capture(child, DimensionName, cancel, compareStrict: true);
        var readbackUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        _ = LoadedAssemblyMateEvidence.Read(parent, sourcePaths[1], newDepth, sourcePaths[2], .010);
        Require(after.Dirty && Near(after.Metres, newDepth) && ui.Inventory(app).ToHashSet().SetEquals(inventory) &&
            original.All(file => FileFingerprint.Read(file.Path) == file.State) && observe.Verify(cancel).Count == 0 &&
            copies.All(file => FileFingerprint.Read(file.Path) == file.State),
            "The visible user-side edit did not leave disk and captured data unchanged.");
        return new JsonObject
        {
            ["edited"] = true,
            ["savedDepthMetres"] = Baseline,
            ["capturedDepthMetres"] = before.Metres,
            ["userDepthMetres"] = after.Metres,
            ["userReadbackUtcTicks"] = readbackUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["userSourceDirty"] = true,
            ["originalDiskPreserved"] = true,
            ["capturedBytesPreserved"] = true,
            ["manifest"] = manifest,
        };

        (string Path, FileFingerprint State)[] ReadFiles(string field) =>
            [.. capture.GetProperty(field).EnumerateArray().Select(file =>
                (file.GetProperty("path").GetString() ?? throw new IOException("The manifest is missing a file path."),
                    file.GetProperty("state").Deserialize<FileFingerprint>() ?? throw new IOException("The manifest is missing a fingerprint.")))];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateStudyHardLink(string alias, string source, nint reserved);
}
#endif
