using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Processes;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Captures the approved live native assembly without changing the original files or live models.</summary>
internal static class StudyCaptureAct
{
    private const string AuthorityLeaf = "capture-publication.json";
    private static readonly StringComparer Paths = PathIdentity.Comparer;

    internal static JsonObject Run(StudyCaptureActRequest request, AttachedInstance instance, DataRoot data,
        FrameInputHold hold, Action<ChangeBoundary> acknowledge, Action<JobFinding> report, CancellationToken cancel)
    {
        var plan = request.Plan;
        RequireOutsideDataRoot(data, plan.RunFolder);
        RequireHeld();
        return StudyCaptureEligibility.Observe(instance, plan.Inputs[0].Path, plan.RunFolder, Capture, cancel);

        JsonObject Capture(StudyCaptureEligibility.Source source)
        {
            if (source.Plan.ComputeHash() != plan.ComputeHash())
                throw new IOException("The confirmed assembly, live edits or run directory changed. Request a new capture.");
            RequireOutsideDataRoot(data, source.Plan.RunFolder);
            using var backup = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
            using var saved = backup.CreateChild("saved");
            using var live = backup.CreateChild("live");
            var stem = Guid.NewGuid().ToString("N");
            string[] leaves = [stem + "-assembly.SLDASM", stem + "-first.SLDPRT", stem + "-second.SLDPRT"];
            ModelDoc2[] originals = [source.Parent, source.Children[0].Model, source.Children[1].Model];
            var savedCopies = new FileFingerprint[originals.Length];
            var liveCopies = new FileFingerprint[originals.Length];
            var livePaths = leaves.Select(leaf => Path.Combine(live.Path, leaf)).ToArray();
            var privateIds = source.Saved.Select(state => state.Identity).ToHashSet();

            for (var index = 0; index < originals.Length; index++)
            {
                RequireHeld();
                var savedPath = Path.Combine(saved.Path, leaves[index]);
                ClosedPartSnapshot.Copy(plan.Inputs[index].Path, savedPath);
                var copy = FileFingerprint.Read(savedPath);
                var expected = source.Saved[index];
                if (!privateIds.Add(copy.Identity) || copy.Length != expected.Length || copy.Sha256 != expected.Sha256)
                    throw new IOException("The private disk backup did not match the approved saved bytes.");
                savedCopies[index] = copy;
            }
            // Record the original closed reference graph in the native parent copy before
            // replacing any edge, while the original COM documents and ownership remain bound.
            foreach (var index in new[] { 1, 2, 0 })
            {
                RequireHeld();
                live.RequireCurrent();
                LiveStepSource.SaveNativeCopy(originals[index], livePaths[index]);
                var copy = FileFingerprint.Read(livePaths[index]);
                if (!privateIds.Add(copy.Identity) || copy.Length <= 0)
                    throw new IOException("The native live backup aliases an existing file or is empty.");
                liveCopies[index] = copy;
            }
            RequireOriginalLinks(source.App, livePaths[0], source.Children);
            source.RequireUnchanged();
            RequireHeld();

            acknowledge(ChangeBoundary.Acting);
            RequireHeld();
            using var run = source.OutputParent.CreateChild(Path.GetFileName(plan.RunFolder));
            var paths = leaves.Select(leaf => Path.Combine(run.Path, leaf)).ToArray();
            var stagedIds = new FileObjectIdentity[paths.Length];
            for (var index = 0; index < paths.Length; index++)
            {
                RequireHeld();
                using var input = live.OpenForBackup(leaves[index]);
                var expected = liveCopies[index];
                if (input.State != new OutputFileState(expected.Identity, expected.Length, expected.Sha256))
                    throw new IOException("The independently retained live backup changed before staging.");
                input.CopyBackup(paths[index]);
                using var staged = run.OpenForBackup(leaves[index]);
                if (!privateIds.Add(staged.State.Identity) || staged.State.Length != expected.Length ||
                    staged.State.Sha256 != expected.Sha256)
                    throw new IOException("A staged native input is not a distinct copy of the live backup.");
                stagedIds[index] = staged.State.Identity;
            }
            RequireOriginalLinks(source.App, paths[0], source.Children);
            using (run.PinForInPlaceEdit(leaves[0], stagedIds[0]))
            {
                for (var index = 1; index < paths.Length; index++)
                {
                    RequireHeld();
                    using var part = run.OpenForBackup(leaves[index]);
                    if (part.State.Identity != stagedIds[index] || part.State.Sha256 != liveCopies[index].Sha256)
                        throw new IOException("The replacement component changed before the reference remap.");
                    var oldPath = source.Children[index - 1].Path;
                    if (!source.App.ReplaceReferencedDocument(paths[0], oldPath, paths[index]))
                        throw new IOException($"SolidWorks could not remap the reference to '{oldPath}' into the capture.");
                }
            }
            RequireHeld();
            acknowledge(ChangeBoundary.Verifying);
            RequireHeld();

            using var parentPin = run.OpenForBackup(leaves[0]);
            using var firstPin = run.OpenForBackup(leaves[1]);
            using var secondPin = run.OpenForBackup(leaves[2]);
            OutputDirectory.OutputFile[] pins = [parentPin, firstPin, secondPin];
            if (!pins.Select(pin => pin.State.Identity).SequenceEqual(stagedIds) ||
                !pins.Skip(1).Select(pin => pin.State.Sha256).SequenceEqual(liveCopies.Skip(1).Select(copy => copy.Sha256)))
                throw new IOException("The staged files changed before the isolated native verification.");
            StudyCaptureEligibility.RequireGraph(source.App, paths, cancel);
            var warnings = VerifyResolvedAssembly(source, paths, RequireHeld, hold, report, cancel);
            RequireHeld();
            StudyCaptureEligibility.RequireGraph(source.App, paths, cancel);
            RequirePins(run, paths, pins);

            var manifestPath = Path.Combine(run.Path, StudyCapturePublication.ManifestName);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                verified = true,
                capturePublished = true,
                changeId = request.ChangeId,
                planHash = request.PlanHash,
                serviceJobId = request.ServiceJobId.Value,
                clientId = request.ClientId,
                studyId = request.StudyId,
                initiatingSessionId = request.InitiatingSessionId,
                authorizeVariants = request.AuthorizeVariants == true,
                originalInputs = plan.Inputs.Select((input, index) => new
                {
                    path = input.Path,
                    state = source.Saved[index],
                    liveSha256 = input.LiveSha256,
                    dirty = input.Dirty,
                    updateStamp = input.UpdateStamp,
                    savedBackup = Path.Combine(saved.Path, leaves[index]),
                    savedBackupState = savedCopies[index],
                    liveBackup = livePaths[index],
                    liveBackupState = liveCopies[index],
                }),
                runFolder = run.Path,
                runFolderIdentity = run.Identity,
                manifest = manifestPath,
                sourcePid = plan.Instance.Pid,
                sourceStartUtcTicks = plan.Instance.Start.UtcTicks.ToString(CultureInfo.InvariantCulture),
                capturedFiles = paths.Select((path, index) => new { path, state = pins[index].State }),
                remappedReferences = paths.Skip(1),
                assembly = paths[0],
                nativeParts = source.Children.Select((child, index) => new
                {
                    source = child.Path,
                    capturedPath = paths[index + 1],
                    sourceComponentName = child.ComponentName,
                    fixedComponent = Paths.Equals(child.Path, source.Mate.FixedPath),
                    drivingDimension = LoadedAssemblyRestoreEvidence.Dimension,
                    liveDimensionMetres = source.Live[index].Metres,
                }),
                liveParentFingerprint = plan.Inputs[0].LiveSha256,
                mateSha256 = plan.MateSha256,
                privateOpenWarnings = warnings,
                solidWorksRevision = source.App.RevisionNumber(),
                originalsPreserved = true,
            });
            var receipt = StudyCapturePublication.Commit(run, manifest, prepared =>
            {
                backup.RequireCurrent();
                var authority = new PublicationAuthority(request.ChangeId, request.PlanHash, backup.Identity, run.Identity, prepared);
                using var file = new FileStream(Path.Combine(backup.Path, AuthorityLeaf), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(file, authority, JsonSerializerOptions.Web);
                file.Flush(flushToDisk: true);
            }, (stagedLeaf, publish) =>
            {
                RequirePins(run, paths, pins, stagedLeaf);
                for (var index = 0; index < leaves.Length; index++)
                    if (FileFingerprint.Read(Path.Combine(saved.Path, leaves[index])) != savedCopies[index] ||
                        FileFingerprint.Read(livePaths[index]) != liveCopies[index])
                        throw new IOException("A retained source backup changed before capture publication.");
                source.RequireUnchanged();
                RequireHeld();
                hold.PublishWhileHolding(() =>
                {
                    cancel.ThrowIfCancellationRequested();
                    publish();
                });
            });
            return Report(run, receipt, leaves.Skip(1), recovered: false);
        }

        void RequireHeld()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding || ProcessIdentity.IsRunning(instance.Pid, instance.Started) != true)
                throw new IOException("SolidWorks input or process ownership was released during study capture.");
        }
    }

    internal static JsonObject Recover(StudyCaptureRecoveryRequest request, DataRoot data, CancellationToken cancel)
    {
        var approval = request.Approval;
        var plan = approval.Plan;
        try
        {
            cancel.ThrowIfCancellationRequested();
            RequireOutsideDataRoot(data, plan.RunFolder);
            using var backup = ClosedFileSetRecovery.OpenGroup(data, approval.ChangeId);
            using var authorityPin = backup.OpenForBackup(AuthorityLeaf, 16 * 1024);
            using var authorityStream = File.OpenRead(Path.Combine(backup.Path, AuthorityLeaf));
            var authority = JsonSerializer.Deserialize<PublicationAuthority>(authorityStream, JsonSerializerOptions.Web);
            if (authority is null || authority.ChangeId != approval.ChangeId || authority.PlanHash != approval.PlanHash ||
                authority.Backup != backup.Identity || authority.Receipt is null)
                throw new IOException("The retained publication authority does not match the original approval.");
            using var parent = OutputDirectory.Pin(Path.GetDirectoryName(plan.RunFolder)!, ClosedStepAct.Identity(plan.RunParentIdentity));
            using var run = OutputDirectory.Pin(plan.RunFolder, authority.Run);
            RequireOutsideDataRoot(data, run.Path);
            using var receipt = run.OpenForBackup(StudyCapturePublication.ManifestName, StudyCapturePublication.MaxManifestBytes);
            if (receipt.State != authority.Receipt)
                throw new IOException("The public receipt does not match the exact privately prepared file.");
            var manifest = StudyCapturePublication.ReadCommitted(run, receipt, authority.Receipt.Sha256);
            if (manifest.GetProperty("schemaVersion").GetInt32() != 1 ||
                manifest.GetProperty("changeId").GetString() != approval.ChangeId ||
                manifest.GetProperty("planHash").GetString() != approval.PlanHash ||
                manifest.GetProperty("serviceJobId").GetString() != approval.ServiceJobId.Value ||
                manifest.GetProperty("clientId").GetString() != approval.ClientId ||
                manifest.GetProperty("studyId").GetString() != approval.StudyId ||
                manifest.GetProperty("initiatingSessionId").GetString() != approval.InitiatingSessionId ||
                AuthorizedVariants(manifest) != (approval.AuthorizeVariants == true))
                throw new IOException("The public receipt does not belong to the approved study capture.");
            var inputs = manifest.GetProperty("capturedFiles").EnumerateArray().Select(row => new CapturedFile(
                row.GetProperty("path").GetString()!, row.GetProperty("state").Deserialize<OutputFileState>()!)).ToArray();
            var originalIds = plan.Inputs.Select(input => ClosedStepAct.Identity(input.Saved.Identity)).ToHashSet();
            using var first = Open(inputs[0]);
            using var second = Open(inputs[1]);
            using var third = Open(inputs[2]);
            RequirePins(run, inputs.Select(input => input.Path).ToArray(), [first, second, third], StudyCapturePublication.ManifestName);
            cancel.ThrowIfCancellationRequested();
            return Report(run, receipt.State, inputs.Skip(1).Select(input => Path.GetFileName(input.Path)), recovered: true);

            OutputDirectory.OutputFile Open(CapturedFile expected)
            {
                cancel.ThrowIfCancellationRequested();
                var pin = run.OpenForBackup(Path.GetFileName(expected.Path));
                if (pin.State == expected.State && !originalIds.Contains(pin.State.Identity))
                    return pin;
                pin.Dispose();
                throw new IOException("A captured file is missing, changed or aliases an original input.");
            }
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException or JsonException or
            InvalidOperationException or KeyNotFoundException)
        {
            return new JsonObject
            {
                ["status"] = "partial",
                ["summary"] = "A verified study capture could not be recovered.",
                ["details"] = error.Message,
                ["runFolder"] = plan.RunFolder,
            };
        }
    }

    internal static void RequireOutsideDataRoot(DataRoot data, string runFolder)
    {
        const string message = "The study run folder must be outside the bridge's private data directory.";
        if (WritePreflight.Contains(data.Root, runFolder))
            throw new IOException(message);
        var dataIdentity = FileObjectIdentity.ReadDirectory(data.Root);
        for (var ancestor = Path.GetDirectoryName(runFolder); ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if (Directory.Exists(ancestor) && FileObjectIdentity.ReadDirectory(ancestor) == dataIdentity)
                throw new IOException(message);
    }

    private static void RequireOriginalLinks(ISldWorks app, string assembly, StudyCaptureEligibility.ChildSource[] children)
    {
        if (!ClosedPartReferenceGraph.ReadDirect(app, assembly).ToHashSet(Paths).SetEquals(children.Select(child => child.Path)))
            throw new IOException("The closed native copy does not have the two expected source references before remapping.");
    }

    private static void RequirePins(OutputDirectory run, string[] paths, OutputDirectory.OutputFile[] pins, string? extraLeaf = null)
    {
        run.RequireCurrent();
        for (var index = 0; index < paths.Length; index++)
            if (run.Find(Path.GetFileName(paths[index])) != pins[index].State.Identity ||
                pins[index].ReadCurrentState() != pins[index].State)
                throw new IOException("The captured native file set changed before publication.");
        var files = Directory.EnumerateFileSystemEntries(run.Path);
        if (files.Any(path => !paths.Contains(path, Paths) &&
            !Paths.Equals(Path.GetFileName(path), extraLeaf)))
            throw new IOException("An unexpected entry appeared in the study run folder.");
    }

    private static int VerifyResolvedAssembly(StudyCaptureEligibility.Source source, string[] paths,
        Action requireHeld, FrameInputHold hold, Action<JobFinding> report, CancellationToken cancel)
    {
        var app = source.App;
        var ui = source.Ui;
        var active = ui.Identify(source.Parent);
        int errors = 0, warnings = 0;
        const int flags = (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly |
            swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight);
        const int evidenceQualifiedWarnings = (int)(swFileLoadWarning_e.swFileLoadWarning_NeedsRegen |
            swFileLoadWarning_e.swFileLoadWarning_ReadOnly | swFileLoadWarning_e.swFileLoadWarning_SharingViolation);
        var custody = new Dictionary<string, AcquiredDocument>(Paths);
        var beforeOpen = ui.Inventory(app);
        if (beforeOpen.Any(doc => paths.Contains(doc.Path, Paths)))
            throw new IOException("A captured native document was already open before verification.");
        ModelDoc2? model = null;
        try
        {
            model = app.OpenDoc6(paths[0], (int)swDocumentTypes_e.swDocASSEMBLY, flags, "", ref errors, ref warnings);
            requireHeld();
            if (model is not AssemblyDoc assembly || !Acquire(model, paths[0]))
                throw new IOException($"The captured assembly did not reopen from the exact run directory ({errors}/{warnings}).");
            if (errors != 0 || (warnings & ~evidenceQualifiedWarnings) != 0)
                throw new IOException($"The captured assembly reported unexpected open diagnostics ({errors}/{warnings}).");
            var components = ComObjects.AsArray(assembly.GetComponents(false));
            try
            {
                var seen = new HashSet<int>();
                var names = new Dictionary<string, string>(StringComparer.Ordinal);
                if (components.Length != 2)
                    throw new IOException("The captured assembly did not reopen with exactly two resolved native parts.");
                foreach (var item in components)
                {
                    requireHeld();
                    if (item is not Component2 component)
                        throw new IOException("A captured component did not resolve.");
                    var path = component.GetPathName();
                    var index = Paths.Equals(path, paths[1]) ? 0 : Paths.Equals(path, paths[2]) ? 1 : -1;
                    var resolved = component.GetModelDoc2() as ModelDoc2;
                    try
                    {
                        if (index < 0 || !seen.Add(index) || resolved is not PartDoc part || !Acquire(resolved, paths[index + 1]) ||
                            component.GetSuppression() != (int)swComponentSuppressionState_e.swComponentFullyResolved)
                            throw new IOException($"A resolved component escaped the verified run scope or was unloaded: '{path}'.");
                        using var state = LivePartState.Capture(resolved, LoadedAssemblyRestoreEvidence.Dimension, cancel, compareStrict: true);
                        if (!source.Live[index].SameModel(state, part) || !names.TryAdd(component.Name2, source.Children[index].ComponentName))
                            throw new IOException($"The captured component does not reproduce the original live native model: '{path}'.");
                    }
                    finally { ComObjects.Release(resolved); }
                }
                var content = LoadedAssemblyRestoreEvidence.ReadParentContent(model,
                    ReadModelState.Capture(model, full: true, cancel), cancel, names);
                var mate = LoadedAssemblyMateEvidence.Read(model, paths[1], source.Live[0].Metres, paths[2], source.Live[1].Metres);
                var mappedFixedPath = source.Children[Paths.Equals(mate.FixedPath, paths[1]) ? 0 : 1].Path;
                if (content != source.Plan.Inputs[0].LiveSha256 || (mate with { FixedPath = mappedFixedPath }) != source.Mate)
                    throw new IOException("The captured assembly's native content, mate or placements differ from the original.");
            }
            finally
            {
                foreach (var item in components)
                    ComObjects.Release(item);
            }
            return warnings;
        }
        finally
        {
            ComObjects.Release(model);
            Cleanup();
        }

        bool Acquire(ModelDoc2 candidate, string expectedPath)
        {
            var identity = ui.Identify(candidate);
            if (!hold.IsHolding || !candidate.IsOpenedReadOnly() || !Paths.Equals(identity.Path, expectedPath) ||
                beforeOpen.Any(prior => prior.Identity == identity.Identity))
                return false;
            return custody.TryAdd(expectedPath, new(identity, candidate.Visible, candidate.GetSaveFlag(), candidate.GetUpdateStamp()));
        }

        void Cleanup()
        {
            foreach (var path in paths)
            {
                if (!hold.IsHolding)
                {
                    ReportPreserved(path, "Input was released during verification. A verification document may still be open.");
                    continue;
                }
                var current = app.GetOpenDocumentByName(path) as ModelDoc2;
                if (current is null)
                    continue;
                try
                {
                    // Reacquire by full path for every close. A same-path replacement is
                    // distinguished by the retained COM identity, even after the root closes.
                    if (!custody.TryGetValue(path, out var acquired) || !acquired.Matches(ui, current) ||
                        !hold.IsHolding)
                    {
                        ReportPreserved(path, "The verification document's original custody or unchanged state could not be established.");
                        continue;
                    }
                    app.QuitDoc(path);
                    if (ui.Inventory(app).Any(doc => doc.Identity == acquired.Document.Identity))
                        ReportPreserved(path, "SolidWorks kept the verification document open after cleanup.");
                }
                finally { ComObjects.Release(current); }
            }

            if (hold.IsHolding && ui.Active(app) != active && ui.Inventory(app).Contains(active) && hold.IsHolding)
            {
                var activateErrors = 0;
                var activated = app.ActivateDoc3(source.Parent.GetTitle(), false,
                    (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref activateErrors);
                ComObjects.Release(activated);
            }
        }

        void ReportPreserved(string path, string detail) => report(new JobFinding("verificationDocumentLeftOpen", path, detail));
    }

    private sealed record AcquiredDocument(UiDocument Document, bool Visible, bool Dirty, int Stamp)
    {
        internal bool Matches(UiDocumentScope ui, ModelDoc2 model) =>
            Document == ui.Identify(model) && model.IsOpenedReadOnly() &&
            model.Visible == Visible && model.GetSaveFlag() == Dirty && model.GetUpdateStamp() == Stamp;
    }

    private static bool AuthorizedVariants(JsonElement manifest) =>
        manifest.TryGetProperty("authorizeVariants", out var permission) && permission.GetBoolean();

    private static JsonObject Report(OutputDirectory run, OutputFileState receipt, IEnumerable<string> partLeaves, bool recovered) => new()
    {
        ["status"] = "ok",
        ["summary"] = "Captured and verified the live native assembly and both resolved parts.",
        ["runFolder"] = run.Path,
        ["runFolderIdentity"] = JsonSerializer.SerializeToNode(run.Identity, JsonSerializerOptions.Web),
        ["manifest"] = Path.Combine(run.Path, StudyCapturePublication.ManifestName),
        ["manifestIdentity"] = JsonSerializer.SerializeToNode(receipt.Identity, JsonSerializerOptions.Web),
        ["captureSha256"] = receipt.Sha256,
        ["capturedPartLeaves"] = new JsonArray([.. partLeaves.Select(leaf => (JsonNode?)JsonValue.Create(leaf))]),
        ["recovered"] = recovered,
        ["verification"] = new JsonObject
        {
            ["originalsPreserved"] = true,
            ["nativeContentsMatched"] = true,
            ["referenceClosureVerified"] = true,
        },
    };

    private sealed record PublicationAuthority(string ChangeId, string PlanHash, FileObjectIdentity Backup,
        FileObjectIdentity Run, OutputFileState Receipt);

    private sealed record CapturedFile(string Path, OutputFileState State);
}
