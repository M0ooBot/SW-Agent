#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    private const string InjectedMateName = "ProbeConcurrentMate";
    [ThreadStatic] private static PublicBatchFixture? _preparedPublicBatch;
    [ThreadStatic] private static PublicBatchFixture? _armedMateFixture;
    [ThreadStatic] private static (string Change, LoadedAssemblyRestoreEvidence.ParentEvidence State)? _injectedMate;

    [ThreadStatic] private static (PublicBatchFixture Fixture, string Checkpoint)? _armedFailure;
    [ThreadStatic] private static string? _injectedFailureChange;

    internal static void FailAtArmedCheckpoint(ISldWorks app, WriteRestoreRequest request, string point)
    {
        if (_armedFailure is not { } armed || point != armed.Checkpoint ||
            request.Plan.LoadedAssembly is not { } parent || request.Plan.NativeBatch?.Files is not [var first, var second])
            return;
        var fixture = armed.Fixture;
        if (!Paths.Equals(parent.Path, fixture.Parent) || !Paths.Equals(first.Scope.Destination, fixture.First) ||
            !Paths.Equals(second.Scope.Destination, fixture.Second) || FixtureGeneration.Read(app) != fixture.Generation ||
            FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(fixture.Parent)!) != fixture.Directory)
            return;
        _armedFailure = null;
        _injectedFailureChange = request.ChangeId;
        throw new IOException($"Injected synchronous disposable test failure at {point}.");
    }

    internal static bool InjectArmedMate(ISldWorks app, WriteRestoreRequest request, CancellationToken cancel)
    {
        if (_armedMateFixture is not { } fixture || request.Plan.LoadedAssembly is not { } approved ||
            request.Plan.NativeBatch?.Files is not [var first, var second] ||
            !Paths.Equals(approved.Path, fixture.Parent) || !Paths.Equals(first.Scope.Destination, fixture.First) ||
            !Paths.Equals(second.Scope.Destination, fixture.Second))
            return false;
        _armedMateFixture = null;
        cancel.ThrowIfCancellationRequested();
        using var directory = OutputDirectory.Pin(Path.GetDirectoryName(fixture.Parent)!, fixture.Directory);
        using var scope = new UiDocumentScope();
        using var reads = new ComReads();
        var parent = reads.Add(app.GetOpenDocumentByName(fixture.Parent) as ModelDoc2);
        Require(FixtureGeneration.Read(app) == fixture.Generation && parent is AssemblyDoc &&
            scope.Active(app) == scope.Identify(parent) && scope.Inventory(app).Length == 3 &&
            scope.Inventory(app).Select(doc => doc.Path).ToHashSet(Paths).SetEquals([fixture.Parent, fixture.First, fixture.Second]) &&
            FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk && parent.GetSaveFlag() &&
            LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel).ContentSha256 == approved.LiveContentSha256,
            "The exact disposable approved parent is unavailable for mate injection.");
        var target = Component((AssemblyDoc)parent!, fixture.FirstName, fixture.First, reads);
        var follower = Component((AssemblyDoc)parent!, fixture.SecondName, fixture.Second, reads);
        var left = reads.Add(target.GetModelDoc2() as ModelDoc2)!;
        var right = reads.Add(follower.GetModelDoc2() as ModelDoc2)!;
        Require(left.IsOpenedReadOnly() && !right.IsOpenedReadOnly() && !left.GetSaveFlag() && !right.GetSaveFlag() &&
            LivePartWritePreflight.ReadFile(fixture.First) == first.Current &&
            LivePartWritePreflight.ReadFile(fixture.Second) == second.Current &&
            FindMateFeature(parent!, expectedName: null, reads, excludedName: MateName) is null,
            "The exact first-release fixture boundary is unavailable for mate injection.");
        var oldMate = FindMateFeature(parent!, MateName, reads);
        var leftPlane = reads.Add(target.FeatureByName("Right Plane"));
        var rightPlane = reads.Add(follower.FeatureByName("Right Plane"));
        Require(oldMate is not null && leftPlane is not null && rightPlane is not null, "The target and follower planes are unavailable.");
        parent!.ClearSelection2(true);
        try
        {
            Require(leftPlane!.Select2(false, 1) && rightPlane!.Select2(true, 1), "Could not select both exact plane references.");
            var mate = reads.Add(((AssemblyDoc)parent).AddMate5((int)swMateType_e.swMateCOINCIDENT,
                (int)swMateAlign_e.swMateAlignCLOSEST, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int error));
            Require(mate is not null && error == (int)swAddMateError_e.swAddMateError_NoError,
                $"Synthetic native mate insertion failed ({error}).");
            var newFeature = FindMateFeature(parent, expectedName: null, reads, excludedName: MateName);
            Require(newFeature is not null && !Paths.Equals(newFeature.Name, MateName), "The new mate feature is unavailable.");
            newFeature!.Name = InjectedMateName;
            Require(parent.EditRebuild3() && ReadInjectedMate(parent, fixture.First, fixture.Second, reads) == true,
                "The injected mate did not verify against both fixture components.");
            _injectedMate = (request.ChangeId, LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel));
            return true;
        }
        finally { parent.ClearSelection2(true); }
    }

    private static bool? ReadInjectedMate(ModelDoc2 parent, string first, string second, ComReads reads)
    {
        var feature = FindMateFeature(parent, InjectedMateName, reads);
        if (feature is null)
            return null;
        var mate = reads.Add(feature.GetSpecificFeature2() as Mate2);
        if (feature.GetErrorCode2(out bool warning) != 0 || warning || feature.IsSuppressed() ||
            mate is null || mate.GetMateEntityCount() != 2)
            return false;
        var paths = new HashSet<string>(Paths);
        for (var i = 0; i < 2; i++)
        {
            var entity = reads.Add(mate.MateEntity(i));
            var component = reads.Add(entity?.ReferenceComponent);
            if (component is not null)
                paths.Add(component.GetPathName());
        }
        return paths.SetEquals([first, second]);
    }

    internal static JsonObject PublicBatchFixtureAction(ISldWorks app, DataRoot data, string action, string change,
        CancellationToken cancel)
    {
        var generation = FixtureGeneration.Read(app);
        if ((action == "openPublicBatch" || action == "samplePublicBatch" && change.Length != 0) && _preparedPublicBatch is null)
            _preparedPublicBatch = RebindPublicBatch(app, data, change, generation);
        if (_preparedPublicBatch is not { } fixture || fixture.Generation != generation)
            throw new IOException("Prepare the exact disposable public batch fixture in this worker first.");
        var folder = Path.GetDirectoryName(fixture.Parent)!;
        using var directory = OutputDirectory.Pin(folder, fixture.Directory);
        Require(FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk, "The saved fixture parent changed.");
        using var scope = new UiDocumentScope();
        using var reads = new ComReads();
        var probe = new LiveAssemblyRestoreProbe(app, generation, cancel);
        ModelDoc2 parent;
        if (action == "openPublicBatch")
        {
            Require(change.Length == 28 && change.StartsWith("c_", StringComparison.Ordinal) &&
                change.AsSpan(2).ToArray().All(char.IsAsciiLetterOrDigit), "The successful public native batch receipt is required.");
            using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, change + ".json")));
            var receipt = record.RootElement;
            var approved = WriteActRequest.Parse(receipt.GetProperty("approval"));
            Require(receipt.GetProperty("outcome").GetString() == "ok" && approved.ChangeId == change &&
                approved.Plan.Instance == new InstanceRef(generation.Pid, generation.Started) &&
                approved.Plan.NativeBatch is [var first, var second] && Paths.Equals(first.Source, fixture.First) &&
                Paths.Equals(second.Source, fixture.Second),
                "The public receipt did not bind exactly the two closed disposable child paths.");
            int errors = 0, warnings = 0;
            var flags = swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight;
            parent = app.GetDocumentCount() == 0
                ? reads.Add(app.OpenDoc6(fixture.Parent, (int)swDocumentTypes_e.swDocASSEMBLY, (int)flags, "Default", ref errors, ref warnings))!
                : reads.Add(app.GetOpenDocumentByName(fixture.Parent) as ModelDoc2)!;
            const int pending = (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen;
            Require(parent is AssemblyDoc && errors == 0 && (warnings & ~pending) == 0 && parent.Visible &&
                !parent.GetSaveFlag() && scope.Active(app) == scope.Identify(parent) &&
                scope.Inventory(app).Select(item => item.Path).ToHashSet(Paths).SetEquals([fixture.Parent, fixture.First, fixture.Second]) &&
                Paths.Equals(parent.GetPathName(), fixture.Parent), $"The disposable saved parent did not open resolved ({errors}/{warnings}).");
            var target = Component((AssemblyDoc)parent, fixture.FirstName, fixture.First, reads);
            var follower = Component((AssemblyDoc)parent, fixture.SecondName, fixture.Second, reads);
            var nativeTarget = reads.Add(target.GetModelDoc2() as ModelDoc2) ?? throw new IOException("The target part is unavailable.");
            AddMate(parent, target, follower, reads, ReadPart(nativeTarget).Depth);
            var plane = reads.Add(((AssemblyDoc)parent).FeatureByName("Right Plane") as Feature)
                ?? throw new IOException("The unrelated parent reference plane is unavailable.");
            plane.Name = ParentEdit;
            parent.SetSaveFlag();
        }
        else
        {
            parent = reads.Add(app.GetOpenDocumentByName(fixture.Parent) as ModelDoc2)!;
            Require(parent is AssemblyDoc && parent.Visible, "The exact prepared parent is no longer visible.");
        }
        var identity = scope.Identify(parent);
        var current = scope.Inventory(app);
        Require(scope.Active(app) == identity && current.Length == 3 &&
            current.Select(doc => doc.Path).ToHashSet(Paths).SetEquals([fixture.Parent, fixture.First, fixture.Second]),
            "The disposable loaded parent or child inventory changed.");
        var sample = probe.Read(parent, fixture.FirstName, fixture.First, fixture.SecondName, fixture.Second);
        var firstLive = reads.Add(Component((AssemblyDoc)parent, fixture.FirstName, fixture.First, reads).GetModelDoc2() as ModelDoc2)!;
        var secondLive = reads.Add(Component((AssemblyDoc)parent, fixture.SecondName, fixture.Second, reads).GetModelDoc2() as ModelDoc2)!;
        Require(firstLive is PartDoc && secondLive is PartDoc && !firstLive.Visible && !secondLive.Visible &&
            FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk && sample.ParentDirty && sample.UnrelatedParentEdit,
            "The paired native state or the exact dirty parent is unavailable.");
        if (action == "changePublicBatchChildAppearance")
            return ChangeChildAppearance(firstLive, fixture, cancel);
        if (action == "resetPublicBatchChildAppearance")
            return ResetChildAppearance(app, parent, firstLive, secondLive, fixture, directory, scope, reads, cancel);
        if (action == "armPublicBatchMate")
        {
            Require(!firstLive.IsOpenedReadOnly() && !secondLive.IsOpenedReadOnly() &&
                !firstLive.GetSaveFlag() && !secondLive.GetSaveFlag() &&
                _armedMateFixture is null && _armedFailure is null &&
                ReadInjectedMate(parent, fixture.First, fixture.Second, reads) is null,
                "The disposable public fixture is not ready for the one-time mate injection.");
            _armedMateFixture = fixture;
            return new JsonObject { ["armed"] = true };
        }
        if (action is "armPublicBatchFailureAfterRelease" or "armPublicBatchFailureAfterReplacement")
        {
            Require(!firstLive.IsOpenedReadOnly() && !secondLive.IsOpenedReadOnly() &&
                !firstLive.GetSaveFlag() && !secondLive.GetSaveFlag() && _armedMateFixture is null && _armedFailure is null &&
                ReadInjectedMate(parent, fixture.First, fixture.Second, reads) is null,
                "The exact disposable fixture is not ready for synchronous failure injection.");
            _armedFailure = (fixture, action == "armPublicBatchFailureAfterRelease" ? "first-release" : "first-replacement");
            return new JsonObject { ["armed"] = true };
        }
        if (action == "closePublicBatch")
        {
            Require(change.Length == 28 && change.StartsWith("c_", StringComparison.Ordinal) &&
                change.AsSpan(2).ToArray().All(char.IsAsciiLetterOrDigit), "The verified final restore receipt is required for cleanup.");
            using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, change + ".json")));
            var approved = WriteRestoreRequest.Parse(record.RootElement.GetProperty("approval"));
            var loaded = approved.Plan.LoadedAssembly;
            var pair = approved.Plan.NativeBatch?.Files;
            var outcome = record.RootElement.GetProperty("outcome").GetString();
            var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel);
            bool injected = _injectedMate is { } injection && injection.Change == change && injection.State == parentState &&
                outcome == "partial" && ReadInjectedMate(parent, fixture.First, fixture.Second, reads) == true;
            bool compensated = _injectedFailureChange == change && outcome == "failed" &&
                record.RootElement.GetProperty("report").GetProperty("observed").GetProperty("stage").GetString() == "compensated";
            Require((outcome == "restored" || injected || compensated) && approved.ChangeId == change &&
                approved.Plan.Instance == new InstanceRef(generation.Pid, generation.Started) && loaded is not null &&
                Paths.Equals(loaded.Path, fixture.Parent) && pair is [var left, var right] &&
                Paths.Equals(left.Scope.Destination, fixture.First) && Paths.Equals(right.Scope.Destination, fixture.Second),
                "Cleanup requires the final verified restore or exact injected test result for this disposable pair.");
            var firstDisk = LivePartWritePreflight.ReadFile(fixture.First);
            var secondDisk = LivePartWritePreflight.ReadFile(fixture.Second);
            Require(parentState.Disk == loaded!.Disk && (injected || parentState.ContentSha256 == loaded.LiveContentSha256) && parentState.Dirty &&
                !firstLive.GetSaveFlag() && !secondLive.GetSaveFlag() &&
                firstDisk == (injected || compensated ? pair![0].Current : pair![0].Archived! with { Identity = pair[0].Current!.Identity }) &&
                secondDisk == (injected || compensated ? pair[1].Current : pair[1].Archived! with { Identity = pair[1].Current!.Identity }),
                "The exact approved fixture changed before archiving its dirty parent.");
            var retainedParent = Path.Combine(folder, $"retained-parent-{Guid.NewGuid():N}{Path.GetExtension(fixture.Parent)}");
            LiveStepSource.SaveNativeCopy(parent, retainedParent);
            var preserved = FileFingerprint.Read(retainedParent);
            using var retainedPin = directory.OpenForBackup(Path.GetFileName(retainedParent));
            Require(retainedPin.State.Identity == preserved.Identity && retainedPin.State.Sha256 == preserved.Sha256,
                "The disposable parent archive changed before the independent native open.");
            var appHost = new SldWorksHiddenDocHost(app, generation.Pid, generation.Started);
            const int nativeType = (int)swDocumentTypes_e.swDocASSEMBLY;
            var wasVisible = appHost.GetDocumentVisible(nativeType);
            int nativeErrors = 0, nativeWarnings = 0;
            ModelDoc2? retained;
            try
            {
                appHost.SetDocumentVisible(false, nativeType);
                retained = reads.Add(app.OpenDoc6(retainedParent, nativeType, (int)(swOpenDocOptions_e.swOpenDocOptions_Silent |
                    swOpenDocOptions_e.swOpenDocOptions_ReadOnly), "Default", ref nativeErrors, ref nativeWarnings));
            }
            finally { appHost.SetDocumentVisible(wasVisible, nativeType); }
            Require(retained is AssemblyDoc && !retained.Visible && retained.IsOpenedReadOnly() &&
                nativeErrors == 0 && nativeWarnings == 0 && Paths.Equals(retained.GetPathName(), retainedParent),
                "The private parent artifact did not reopen independently.");
            var copyId = scope.Identify(retained!);
            var withCopy = scope.Inventory(app);
            var copyMatches = injected
                ? ReadInjectedMate(retained!, fixture.First, fixture.Second, reads) == true &&
                    probe.Read(retained!, fixture.FirstName, fixture.First, fixture.SecondName, fixture.Second) is
                        { MateHealthy: true, UnrelatedParentEdit: true } copied &&
                    SameFrame(sample.TargetPose, copied.TargetPose) && SameFrame(sample.FollowerPose, copied.FollowerPose)
                : LoadedAssemblyRestoreEvidence.ReadMate(retained!, fixture.First, ReadPart(firstLive).Depth,
                    fixture.Second, ReadPart(secondLive).Depth) == loaded.MateSha256;
            Require(withCopy.Length == current.Length + 1 && !current.Contains(copyId) && current.All(withCopy.Contains) &&
                LoadedAssemblyRestoreEvidence.ReadParent(retained!, retainedParent, cancel).ContentSha256 == parentState.ContentSha256 &&
                copyMatches &&
                FileFingerprint.Read(retainedParent) == preserved, "The private parent did not reproduce the approved edit and mate.");
            var reopened = reads.Add(app.GetOpenDocumentByName(retainedParent) as ModelDoc2);
            Require(reopened is not null && scope.Identify(reopened) == copyId && !reopened.GetSaveFlag() && !reopened.Visible,
                "The exact clean private archive could not be closed.");
            app.QuitDoc(retainedParent);
            cancel.ThrowIfCancellationRequested();
            Require(scope.Active(app) == identity && scope.Inventory(app).ToHashSet().SetEquals(current) &&
                LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState &&
                LivePartWritePreflight.ReadFile(fixture.First) == firstDisk && LivePartWritePreflight.ReadFile(fixture.Second) == secondDisk &&
                ClosedPartReferenceGraph.ReadDirect(app, retainedParent).ToHashSet(Paths).SetEquals([fixture.First, fixture.Second]) &&
                FileFingerprint.Read(retainedParent) == preserved,
                "The exact fixture parent or its independent native copy changed before close.");
            app.QuitDoc(fixture.Parent);
            foreach (var path in new[] { fixture.First, fixture.Second })
            {
                var remaining = reads.Add(app.GetOpenDocumentByName(path) as ModelDoc2);
                if (remaining is null)
                    continue;
                Require(current.Contains(scope.Identify(remaining)) && !remaining.GetSaveFlag() && !remaining.Visible,
                    "A remaining fixture component changed and was preserved.");
                Require(LivePartWritePreflight.ReadFile(path) == (Paths.Equals(path, fixture.First) ? firstDisk : secondDisk),
                    "A remaining child disk file changed before fixture cleanup.");
                app.QuitDoc(path);
            }
            Require(app.GetDocumentCount() == 0 && FileFingerprint.Read(fixture.Parent) == fixture.ParentDisk &&
                FileFingerprint.Read(retainedParent) == preserved && LivePartWritePreflight.ReadFile(fixture.First) == firstDisk &&
                LivePartWritePreflight.ReadFile(fixture.Second) == secondDisk, "The disposable cleanup did not verify.");
            if (injected)
                _injectedMate = null;
            if (compensated)
                _injectedFailureChange = null;
            return new JsonObject { ["closedOwnedFixtures"] = true, ["retainedParent"] = retainedParent };
        }
        return new JsonObject
        {
            ["assembly"] = JsonSerializer.SerializeToNode(sample),
            ["firstLive"] = JsonSerializer.SerializeToNode(ReadPart(firstLive)),
            ["secondLive"] = JsonSerializer.SerializeToNode(ReadPart(secondLive)),
            ["injectedMateHealthy"] = ReadInjectedMate(parent, fixture.First, fixture.Second, reads),
            ["firstReadOnly"] = firstLive.IsOpenedReadOnly(),
            ["secondReadOnly"] = secondLive.IsOpenedReadOnly(),
            ["firstDiskSha256"] = FileFingerprint.Read(fixture.First).Sha256,
            ["secondDiskSha256"] = FileFingerprint.Read(fixture.Second).Sha256,
            ["parentDiskSha256"] = fixture.ParentDisk.Sha256,
        };
    }

    private static JsonObject ChangeChildAppearance(ModelDoc2 child, PublicBatchFixture fixture, CancellationToken cancel)
    {
        const string dimension = LoadedAssemblyRestoreEvidence.Dimension;
        var disk = LivePartWritePreflight.ReadFile(fixture.First);
        var state = ReadPart(child);
        var original = child.MaterialPropertyValues as double[];
        if (child.IsOpenedReadOnly() || original is not { Length: 9 } || state.Dirty || !Near(state.Depth, .030))
            throw new IOException("The exact clean appearance test child is unavailable.");
        using var basic = LivePartState.Capture(child, dimension, cancel);
        using var extension = new ComReads();
        var preferences = extension.Add(child.Extension)!;
        Require(preferences.GetRenderMaterialsCount() == 0, "The clean test fixture already has a native render appearance.");
        var desired = (double[])original.Clone();
        desired[0] = original[0] < .5 ? .94 : .06;
        cancel.ThrowIfCancellationRequested();
        child.MaterialPropertyValues = desired;
        using var afterBasic = LivePartState.Capture(child, dimension, cancel);
        var measured = child.MaterialPropertyValues as double[];
        bool sameBasic = basic.SameModel(afterBasic, (PartDoc)child);
        return new JsonObject
        {
            ["path"] = fixture.First,
            ["beforeAppearance"] = JsonSerializer.SerializeToNode(original),
            ["afterAppearance"] = JsonSerializer.SerializeToNode(measured),
            ["dirty"] = afterBasic.Dirty,
            ["legacyEquivalent"] = sameBasic,
            ["renderMaterials"] = preferences.GetRenderMaterialsCount(),
            ["strictDifference"] = measured is not null && !measured.SequenceEqual(original),
            ["diskUnchanged"] = LivePartWritePreflight.ReadFile(fixture.First) == disk,
        };
    }

    private static JsonObject ResetChildAppearance(ISldWorks app, ModelDoc2 parent, ModelDoc2 child, ModelDoc2 sibling,
        PublicBatchFixture fixture, OutputDirectory directory, UiDocumentScope scope, ComReads reads, CancellationToken cancel)
    {
        var identity = scope.Identify(parent);
        var documents = scope.Inventory(app).ToHashSet();
        var before = ReadPart(child);
        var other = ReadPart(sibling);
        var childDisk = LivePartWritePreflight.ReadFile(fixture.First);
        var otherDisk = LivePartWritePreflight.ReadFile(fixture.Second);
        var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel);
        var extension = reads.Add(child.Extension)!;
        Require(!child.IsOpenedReadOnly() && !sibling.IsOpenedReadOnly() && Near(before.Depth, .030) &&
            Near(other.Depth, .030) && !other.Dirty && extension.GetRenderMaterialsCount() > 0,
            "The exact changed disposable appearance could not be identified for recovery.");
        var archive = Path.Combine(directory.Path, $"retained-appearance-{Guid.NewGuid():N}.SLDPRT");
        LiveStepSource.SaveNativeCopy(child, archive);
        using var copy = directory.OpenForBackup(Path.GetFileName(archive));
        using var target = directory.PinForInPlaceEdit(Path.GetFileName(fixture.First), ClosedStepAct.Identity(childDisk.Identity));
        Require(ReadPart(child) == before && scope.Active(app) == identity && scope.Inventory(app).ToHashSet().SetEquals(documents) &&
            LivePartWritePreflight.ReadFile(fixture.First) == childDisk && copy.State.Sha256 != childDisk.Sha256 &&
            LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) == parentState,
            "The disposable source or its independent appearance copy changed before recovery.");
        Require(extension.ReloadOrReplace(true, fixture.First, true, true) == 0 && child.IsOpenedReadOnly(),
            "The exact archived disposable child could not be released read-only.");
        LoadedAssemblyFileExchange.Reload(child, fixture.First);
        Require(parent.EditRebuild3() && parent.ForceRebuild3(true), "The disposable parent could not solve after recovery.");
        using var restored = LivePartState.Capture(child, LoadedAssemblyRestoreEvidence.Dimension, cancel, compareStrict: true);
        Require(!restored.Dirty && !child.IsOpenedReadOnly() && Near(restored.Metres, .030) && ReadPart(sibling) == other &&
            scope.Active(app) == identity && scope.Inventory(app).ToHashSet().SetEquals(documents) &&
            LivePartWritePreflight.ReadFile(fixture.First) == childDisk && LivePartWritePreflight.ReadFile(fixture.Second) == otherDisk &&
            LoadedAssemblyRestoreEvidence.ReadParent(parent, fixture.Parent, cancel) is { } actual &&
            actual.Disk == parentState.Disk && actual.Dirty && actual.ContentSha256 == parentState.ContentSha256,
            "The disposable child or protected parent did not recover its expected state.");
        _ = LoadedAssemblyRestoreEvidence.ReadMate(parent, fixture.First, .030, fixture.Second, .030);
        return new JsonObject { ["restored"] = true, ["archive"] = archive };
    }

    private static PublicBatchFixture RebindPublicBatch(ISldWorks app, DataRoot data, string change, FixtureGeneration generation)
    {
        Require(change.Length == 28 && change.StartsWith("c_", StringComparison.Ordinal) &&
            change.AsSpan(2).ToArray().All(char.IsAsciiLetterOrDigit), "The exact completed test batch is required.");
        using var record = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(data.ChangesDir, change + ".json")));
        var approved = WriteActRequest.Parse(record.RootElement.GetProperty("approval"));
        if (record.RootElement.GetProperty("outcome").GetString() != "ok" || approved.ChangeId != change ||
            approved.Plan.Instance != new InstanceRef(generation.Pid, generation.Started) ||
            approved.Plan.NativeBatch is not [var first, var second])
            throw new IOException("The previous closed batch did not succeed on the pinned test generation.");
        var folder = Path.GetDirectoryName(first.Source)!;
        var name = Path.GetFileName(folder);
        const string prefix = "phaseE-assembly-";
        if (Path.GetDirectoryName(folder) != @"C:\SwAgentSpikes\fixtures" ||
            !name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
            Path.GetFileNameWithoutExtension(first.Source) != name + "-target" ||
            Path.GetFileNameWithoutExtension(second.Source) != name + "-follower" ||
            Path.GetDirectoryName(second.Source) != folder)
            throw new IOException("The retained closed batch does not name the exact generated fixture.");
        var parent = Path.Combine(folder, name + "-parent.SLDASM");
        Require(ClosedPartReferenceGraph.ReadDirect(app, parent).ToHashSet(Paths).SetEquals([first.Source, second.Source]),
            "The retained parent does not reference both exact disposable files.");
        return new(generation, FileObjectIdentity.ReadDirectory(folder), parent, FileFingerprint.Read(parent),
            Path.GetFileNameWithoutExtension(first.Source) + "-1", first.Source,
            Path.GetFileNameWithoutExtension(second.Source) + "-1", second.Source);
    }

    private sealed record PublicBatchFixture(FixtureGeneration Generation, FileObjectIdentity Directory, string Parent,
        FileFingerprint ParentDisk, string FirstName, string First, string SecondName, string Second, bool NativeParent = false,
        bool MatedNativeParent = false);
}
#endif
