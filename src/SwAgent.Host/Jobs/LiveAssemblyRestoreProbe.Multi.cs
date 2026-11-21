#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class LiveAssemblyRestoreProbe
{
    [ThreadStatic] private static MultiRetry? _multiRetry;
    private const double FollowerBaseline = .010;
    private const double FollowerEdited = .014;

    private bool RunMulti(string mode, JsonObject evidence, Func<ModelDoc2> parentModel, Action checkDirectory,
        Action checkInventory, Action<string, ModelDoc2> requireCurrent,
        string targetName, string target, string edited, FileFingerprint targetFile,
        string followerName, string follower, string editedFollower, FileFingerprint followerFile,
        string parent, FileFingerprint parentFile, Func<string, double, bool> verifyMate,
        MultiRetry? retry = null)
    {
        var members = retry?.Members ?? new[]
        {
            new RestoreFixtureMember(targetName, target, edited, targetFile, Baseline, Edited),
            new RestoreFixtureMember(followerName, follower, editedFollower, followerFile, FollowerBaseline, FollowerEdited),
        };
        using var inventory = new UiDocumentScope();
        var sourceParent = parentModel();
        var parentIdentity = inventory.Identify(sourceParent);
        var savedInventory = inventory.Inventory(app);
        var stages = new JsonArray();
        evidence["multiStages"] = stages;
        var stage = "preflight";
        bool beganDisplacement = false;
        try
        {
            RequireParent();
            Require(savedInventory.Length == 3, "The multi-target fixture requires the visible parent and both loaded components.");
            if (retry is not null)
            {
                stage = "confirmed-recovery";
                foreach (var member in members)
                {
                    var observed = FileFingerprint.Read(member.Path);
                    var isPublished = member.ReplacementFile is { } replacement &&
                        observed == replacement with { Identity = member.Original.Identity };
                    Require(observed == member.Original || isPublished, "A retained component has unrecognized disk bytes.");
                    Require(isPublished == member.Published, "The observed disk no longer matches the interrupted step.");
                    RequirePartState(member, member.PreviousDepth, readOnly: isPublished);
                    Require(retry.ObservedLive[member.Path] == ReadCurrent(member),
                        "The component live state changed since the interrupted trial: " + member.Path);
                }
                RequireFiles();
                beganDisplacement = true;
                Compensate();
                Require(VerifyFinal(restored: false), "The confirmed recovery did not restore the original assembly.");
                evidence["outcome"] = "recovered";
                evidence["verified"] = true;
                Report();
                return true;
            }
            foreach (var member in members)
            {
                RequirePartState(member, member.PreviousDepth, readOnly: false);
                member.Backup = Path.Combine(Path.GetDirectoryName(member.Path)!, Path.GetFileNameWithoutExtension(member.Path) +
                    "-pre-restore" + Path.GetExtension(member.Path));
                ClosedPartSnapshot.Copy(member.Path, member.Backup);
                member.BackupFile = FileFingerprint.Read(member.Backup);
                member.ReplacementFile = FileFingerprint.Read(member.Replacement);
                Require(member.BackupFile.Identity != member.Original.Identity &&
                    SameBytes(member.BackupFile, member.Original) && !SameBytes(member.ReplacementFile, member.Original) &&
                    member.ReplacementFile.Identity != member.Original.Identity,
                    "The restore inputs are not independent verified fixture files.");
                Inspect(member, member.Backup, member.BackupFile, member.PreviousDepth, "before");
                Inspect(member, member.Replacement, member.ReplacementFile, member.NextDepth, "desired");
            }
            RequireParent();
            RequireFiles();
            if (mode == "multi-refuse-parent-close")
            {
                evidence["outcome"] = "preflight_failed";
                evidence["reason"] = $"The non-target parent '{parent}' is dirty and its unsaved mate and plane rename would be lost by closing it.";
                Report();
                evidence["verified"] = verifyMate("multiBeforeRefusedClose", Baseline) &&
                    inventory.Inventory(app).SequenceEqual(savedInventory);
                return evidence["verified"]!.GetValue<bool>();
            }

            foreach (var member in members)
            {
                cancel.ThrowIfCancellationRequested();
                stage = "release:" + member.Name;
                RequireParent();
                RequireFiles();
                beganDisplacement = true;
                WithPart(member, (_, model, _) =>
                {
                    Require(model.SetReadOnlyState(true), "SolidWorks refused the component read-only transition.");
                });
                RequirePartState(member, member.PreviousDepth, readOnly: true);
                stages.Add(stage);
                if (member == members[0] && mode == "multi-release-failure")
                    throw new IOException("Injected failure after the first component release.");
            }
            foreach (var member in members)
            {
                cancel.ThrowIfCancellationRequested();
                stage = "replace:" + member.Name;
                RequireParent();
                RequireFiles();
                Replace(member, member.Original, member.Replacement, member.ReplacementFile!);
                member.Published = true;
                stages.Add(stage);
                if (member == members[0] && mode is "multi-replace-failure" or "multi-compensation-interrupted")
                    throw new IOException("Injected failure after the first component replacement.");
            }
            foreach (var member in members)
            {
                cancel.ThrowIfCancellationRequested();
                stage = "reload:" + member.Name;
                Reload(member);
                stages.Add(stage);
            }
            stage = "verify";
            Require(VerifyFinal(restored: true), "The two-component restore could not be verified.");
            evidence["outcome"] = "restored";
            evidence["verified"] = true;
            Report();
            return true;
        }
        catch (Exception error) when (IsProbeFailure(error) || error is OperationCanceledException && beganDisplacement)
        {
            evidence["failureStage"] = stage;
            evidence["error"] = error.Message;
            if (!beganDisplacement)
            {
                evidence["outcome"] = "preflight_failed";
                Report();
                return false;
            }
            if (retry is not null)
            {
                evidence["outcome"] = "partial";
                Report();
                return false;
            }
            try
            {
                Compensate();
                Require(VerifyFinal(restored: false), "The compensated assembly did not return to its pre-restore state.");
                evidence["outcome"] = "compensated";
                evidence["verified"] = true;
                Report();
                return true;
            }
            catch (Exception compensation) when (IsProbeFailure(compensation) || compensation is OperationCanceledException)
            {
                evidence["outcome"] = "partial";
                evidence["compensationError"] = compensation.Message;
                Report();
                return false;
            }
        }

        void Compensate()
        {
            foreach (var member in members.Reverse())
            {
                RequireParent();
                RequireFiles();
                if (member.Published)
                {
                    if (!IsReadOnly(member))
                    {
                        WithPart(member, (_, model, _) =>
                            Require(model.SetReadOnlyState(true), "SolidWorks refused to release the component during compensation."));
                        RequirePartState(member, member.NextDepth, readOnly: true);
                    }
                    Replace(member, CurrentExpected(member), member.Backup!, member.BackupFile!);
                    member.Published = false;
                    member.Compensated = true;
                    stages.Add("put-back:" + member.Name);
                }
                if (IsReadOnly(member))
                {
                    Reload(member);
                    stages.Add("reloaded-writable:" + member.Name);
                }
                if (member == members[1] && mode == "multi-compensation-interrupted")
                {
                    RetainRetry();
                    throw new IOException("Injected interruption during compensation before the published first file was put back.");
                }
            }
        }

        PartState ReadCurrent(RestoreFixtureMember member)
        {
            PartState? state = null;
            WithPart(member, (_, model, _) => state = ReadPart(model));
            return state!;
        }

        void RetainRetry()
        {
            RequireParent();
            RequireFiles();
            var scope = new UiDocumentScope();
            try
            {
                var retained = new MultiRetry(Guid.NewGuid(), generation, scope, scope.Inventory(app),
                    scope.Identify(sourceParent), parentFile, FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(parent)!),
                    sourceParent.GetUpdateStamp(), JsonSerializer.SerializeToNode(Read(sourceParent, targetName, target, followerName, follower))!,
                    members, members.ToDictionary(member => member.Path, ReadCurrent, Paths));
                _multiRetry?.Identity.Dispose();
                _multiRetry = retained;
                evidence["retryToken"] = retained.Token.ToString("D");
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }

        void RequireParent()
        {
            checkInventory();
            Require(inventory.Active(app) == parentIdentity && inventory.Identify(parentModel()) == parentIdentity &&
                FileFingerprint.Read(parent) == parentFile && sourceParent.GetSaveFlag(),
                "The exact active dirty parent or its saved file changed.");
            using var reads = new ComReads();
            Require(reads.Add(((AssemblyDoc)sourceParent).FeatureByName(ParentEdit)) is not null,
                "The unsaved parent plane rename disappeared.");
        }

        void RequireFiles()
        {
            checkDirectory();
            foreach (var member in members)
                Require(FileFingerprint.Read(member.Path) == CurrentExpected(member) &&
                    FileFingerprint.Read(member.Backup!) == member.BackupFile &&
                    FileFingerprint.Read(member.Replacement) == member.ReplacementFile,
                    "A component or retained copy changed before displacement: " + member.Path);
        }

        static FileFingerprint CurrentExpected(RestoreFixtureMember member) =>
            member.Published ? member.ReplacementFile! with { Identity = member.Original.Identity } : member.Original;

        void Replace(RestoreFixtureMember member, FileFingerprint expected, string source, FileFingerprint sourceFile)
        {
            RequirePartReadOnly(member);
            using (var input = ClosedPartSnapshot.OpenForBackup(source))
            using (var output = new FileStream(member.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                Require(MatchesOpenFile(input, sourceFile) && MatchesOpenFile(output, expected),
                    "The opened archive or original component no longer matches its approved file.");
                input.Position = 0;
                output.Position = 0;
                input.CopyTo(output);
                output.SetLength(input.Length);
                output.Flush(flushToDisk: true);
            }
            Require(FileFingerprint.Read(member.Path) == sourceFile with { Identity = member.Original.Identity },
                "The exact component file did not acquire the expected archive bytes.");
        }

        void Reload(RestoreFixtureMember member)
        {
            RequireParent();
            RequireFiles();
            WithPart(member, (reads, model, _) =>
            {
                Require(model.IsOpenedReadOnly(), "The known component is no longer released.");
                int reload = reads.Add(model.Extension)!.ReloadOrReplace(false, member.Path, true, true);
                Require(reload == 0, $"SolidWorks reload failed for '{member.Path}' with status {reload}.");
            });
            WithPart(member, (_, model, _) =>
            {
                var live = ReadPart(model);
                Require(!model.IsOpenedReadOnly() && !live.Dirty &&
                    Near(live.Depth, member.Published ? member.NextDepth : member.PreviousDepth),
                    "Reload did not open the expected writable native component.");
            });
        }

        bool VerifyFinal(bool restored)
        {
            RequireParent();
            RequireFiles();
            Require(sourceParent.EditRebuild3() && sourceParent.ForceRebuild3(true), "The same parent did not rebuild.");
            RequireParent();
            RequireFiles();
            Require(inventory.Inventory(app).Length == savedInventory.Length, "The rebuilt fixture has a different inventory count.");
            foreach (var member in members)
                RequirePartState(member, restored ? member.NextDepth : member.PreviousDepth, readOnly: false);
            return verifyMate(restored ? "multiAfterRestore" : "multiAfterCompensation", restored ? Edited : Baseline);
        }

        bool IsReadOnly(RestoreFixtureMember member)
        {
            bool readOnly = false;
            WithPart(member, (_, model, _) => readOnly = model.IsOpenedReadOnly());
            return readOnly;
        }

        void RequirePartReadOnly(RestoreFixtureMember member) =>
            Require(IsReadOnly(member), "The component is not released for replacement: " + member.Path);

        void RequirePartState(RestoreFixtureMember member, double depth, bool readOnly) =>
            WithPart(member, (reads, model, component) =>
            {
                var state = ReadPart(model);
                var body = reads.Add(component.GetBody() as Body2);
                Require(Healthy(state, depth, dirty: false) && model.IsOpenedReadOnly() == readOnly &&
                    body is not null && FaceAt(body, depth, reads) is not null,
                    "The component did not retain its exact expected live extrusion, body and access state: " + member.Path);
            });

        void WithPart(RestoreFixtureMember member, Action<ComReads, ModelDoc2, Component2> work)
        {
            using var reads = new ComReads();
            var component = Component((AssemblyDoc)parentModel(), member.Name, member.Path, reads);
            var model = reads.Add(component.GetModelDoc2() as ModelDoc2);
            Require(model is not null && !model.Visible && IsResolved((swComponentSuppressionState_e)component.GetSuppression()),
                "The component is no longer a fully resolved component-only target: " + member.Path);
            requireCurrent(member.Path, model!);
            work(reads, model!, component);
        }

        void Inspect(RestoreFixtureMember member, string path, FileFingerprint file, double depth, string role)
        {
            InspectArtifact(path, file, depth, rebuild: false, evidence, role + ":" + member.Name,
                checkInventory, (archive, model) =>
                {
                    var id = inventory.Identify(model);
                    Require(Paths.Equals(id.Path, archive) && !model.Visible &&
                        inventory.Inventory(app).Length == savedInventory.Length + 1,
                        "The independent copy cannot be closed without proving its identity.");
                    using var loaded = new ComReads();
                    var byPath = loaded.Add(app.GetOpenDocumentByName(archive) as ModelDoc2);
                    Require(byPath is not null && UndoProbeJob.SameDocument(model, byPath),
                        "The independently opened verification object changed.");
                    app.QuitDoc(archive);
                },
                () => Require(inventory.Active(app) == parentIdentity && FileFingerprint.Read(parent) == parentFile &&
                    FileFingerprint.Read(member.Path) == member.Original,
                    "The independent verification changed the active parent or the source component."));
        }

        void Report()
        {
            var files = new JsonArray();
            evidence["files"] = files;
            foreach (var member in members)
            {
                var item = new JsonObject
                {
                    ["path"] = member.Path,
                    ["preRestoreDiskCopy"] = member.Backup,
                    ["replacementCopy"] = member.Replacement,
                    ["observedDisk"] = ObserveFile(member.Path),
                };
                files.Add(item);
                try
                {
                    var actual = FileFingerprint.Read(member.Path);
                    item["diskOutcome"] = actual == member.Original ? (member.Compensated ? "put_back" : "untouched") :
                        member.ReplacementFile is { } replacement &&
                        actual == replacement with { Identity = member.Original.Identity } ? "replaced" : "unresolved";
                    WithPart(member, (_, model, _) =>
                    {
                        item["readOnly"] = model.IsOpenedReadOnly();
                        item["live"] = JsonSerializer.SerializeToNode(ReadPart(model));
                    });
                }
                catch (Exception observation) when (IsProbeFailure(observation) || observation is OperationCanceledException)
                {
                    item["observationError"] = observation.Message;
                }
            }
            evidence["parentDisk"] = ObserveFile(parent);
            try
            {
                evidence["documentInventory"] = JsonSerializer.SerializeToNode(inventory.Inventory(app));
                evidence["parentStillActive"] = inventory.Active(app) == parentIdentity;
                if (inventory.Identify(parentModel()) == parentIdentity)
                    evidence["parentLive"] = JsonSerializer.SerializeToNode(Read(sourceParent, targetName, target, followerName, follower));
            }
            catch (Exception observation) when (IsProbeFailure(observation) || observation is OperationCanceledException)
            {
                evidence["inventoryError"] = observation.Message;
            }
        }
    }

    internal static JsonObject RetryMulti(ISldWorks app, FixtureGeneration generation, Guid token, CancellationToken cancel)
    {
        if (_multiRetry is not { } retained || retained.Generation != generation || retained.Token != token)
            throw new IOException("The exact interrupted multi-target test lease is not available.");
        _multiRetry = null;
        using var identity = retained.Identity;
        using var reads = new ComReads();
        var probe = new LiveAssemblyRestoreProbe(app, generation, cancel);
        var folder = Path.GetDirectoryName(retained.Parent.Path)!;
        var folderIdentity = retained.Directory;
        var target = retained.Members[0];
        var follower = retained.Members[1];
        var model = reads.Add(app.GetOpenDocumentByName(retained.Parent.Path) as ModelDoc2);
        Require(model is AssemblyDoc && identity.Identify(model) == retained.Parent, "The bound parent window changed.");
        CheckInventory();
        Require(model!.GetUpdateStamp() == retained.ParentStamp && JsonNode.DeepEquals(retained.ParentLive,
            JsonSerializer.SerializeToNode(probe.Read(model, target.Name, target.Path, follower.Name, follower.Path))),
            "The retained test parent changed since compensation was interrupted.");
        var evidence = new JsonObject { ["mode"] = "multi-confirmed-recovery", ["folder"] = folder, ["verified"] = false };
        var recovered = probe.RunMulti("multi-confirmed-recovery", evidence, () => model!,
            CheckDirectory, CheckInventory, RequireCurrent, target.Name, target.Path, target.Replacement, target.Original,
            follower.Name, follower.Path, follower.Replacement, follower.Original, retained.Parent.Path, retained.ParentFile,
            VerifyMate, retained);
        if (recovered)
        {
            CheckInventory();
            Require(model!.GetSaveFlag() && FileFingerprint.Read(retained.Parent.Path) == retained.ParentFile &&
                VerifyMate("multiBeforeCleanup", Baseline), "The recovered parent changed before fixture cleanup.");
            app.QuitDoc(retained.Parent.Path);
            foreach (var member in retained.Members)
            {
                var remaining = reads.Add(app.GetOpenDocumentByName(member.Path) as ModelDoc2);
                if (remaining is null)
                    continue;
                RequireCurrent(member.Path, remaining);
                Require(!remaining.Visible && !remaining.IsOpenedReadOnly() && Healthy(ReadPart(remaining), member.PreviousDepth, dirty: false) &&
                    FileFingerprint.Read(member.Path) == member.Original, "A recovered child window cannot be safely closed.");
                app.QuitDoc(member.Path);
            }
            Require(app.GetDocumentCount() == 0, "The recovered disposable fixture did not fully close.");
            evidence["closedOwnedFixtures"] = true;
        }
        evidence["remainingDocuments"] = app.GetDocumentCount();
        return evidence;

        void CheckDirectory()
        {
            Require(FixtureGeneration.Read(app) == generation && FileObjectIdentity.ReadDirectory(folder) == folderIdentity,
                "The test generation or retained fixture directory changed.");
        }

        void CheckInventory()
        {
            CheckDirectory();
            var actual = identity.Inventory(app);
            Require(actual.Length == retained.Documents.Length && actual.All(retained.Documents.Contains) &&
                identity.Active(app) == retained.Parent, "A retained fixture window is missing or replaced.");
        }

        void RequireCurrent(string path, ModelDoc2 expected) =>
            Require(retained.Documents.Contains(identity.Identify(expected)) && Paths.Equals(expected.GetPathName(), path),
                "A fixture document changed identity: " + path);

        bool VerifyMate(string role, double depth)
        {
            var sample = probe.Read(model!, target.Name, target.Path, follower.Name, follower.Path);
            var plane = TargetPose[11] + depth;
            evidence[role] = JsonSerializer.SerializeToNode(sample);
            return Near(sample.PartDepth, depth) && SameFrame(sample.TargetPose, TargetPose) &&
                sample.FacePoints is [var face] && SameFrame(face, [TargetPose[9] + .02, TargetPose[10] + .01, plane]) &&
                Near(sample.FollowerPose[11], plane) && sample.MateHealthy && sample.AssemblyDiagnostics == 0 &&
                sample.MateEntities.TryGetValue(target.Name, out var a) && MatePlaneMatches(a, TargetPose[9], TargetPose[10], plane) &&
                sample.MateEntities.TryGetValue(follower.Name, out var b) && MatePlaneMatches(b, sample.FollowerPose[9], sample.FollowerPose[10], plane) &&
                sample.UnrelatedParentEdit && sample.ParentDirty;
        }
    }

    private sealed record MultiRetry(Guid Token, FixtureGeneration Generation, UiDocumentScope Identity, UiDocument[] Documents,
        UiDocument Parent, FileFingerprint ParentFile, FileObjectIdentity Directory, int ParentStamp, JsonNode ParentLive,
        RestoreFixtureMember[] Members, Dictionary<string, PartState> ObservedLive);

    private sealed class RestoreFixtureMember(string name, string path, string replacement, FileFingerprint original,
        double previousDepth, double nextDepth)
    {
        internal string Name { get; } = name;
        internal string Path { get; } = path;
        internal string Replacement { get; } = replacement;
        internal FileFingerprint Original { get; } = original;
        internal double PreviousDepth { get; } = previousDepth;
        internal double NextDepth { get; } = nextDepth;
        internal string? Backup { get; set; }
        internal FileFingerprint? BackupFile { get; set; }
        internal FileFingerprint? ReplacementFile { get; set; }
        internal bool Published { get; set; }
        internal bool Compensated { get; set; }
    }
}
#endif
