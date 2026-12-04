#if DEBUG
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private static readonly string[] U2AssemblyInputs = ["Layout.sldprt", "P.sldprt", "W.sldprt"];

    private static JsonObject MeasureProtectedAssembly(ISldWorks app, string fixtureInstance, string path,
        string assemblyHash, string inputManifest, FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireSaveSetFixturePath(fixtureInstance, path, assembly: true);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        if (!string.Equals(Path.GetFileName(path), "U2Drive.sldasm", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The U2 probe accepts only its designated disposable assembly.");
        var supplied = JsonSerializer.Deserialize<Dictionary<string, string>>(inputManifest);
        if (supplied is not { Count: 3 } || U2AssemblyInputs.Any(name =>
                !supplied.TryGetValue(name, out var hash) || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))
            throw new IOException("Supply the checked saved layout and both Session A gears.");
        var expected = supplied.ToDictionary(entry => Path.Combine(folder, entry.Key), entry => entry.Value, PathIdentity.Comparer);
        expected.Add(path, assemblyHash);
        var inventory = AgentDocuments.Inventory(app);
        if (inventory.Length != expected.Count || inventory.Any(entry => !expected.ContainsKey(entry.Path) || entry.Dirty))
            throw new IOException("The U2 probe requires only the exact clean saved fixture family.");
        var original = expected.Keys.ToDictionary(file => file, LivePartWritePreflight.ReadFile, PathIdentity.Comparer);
        foreach (var file in expected)
            if (!StringComparer.OrdinalIgnoreCase.Equals(original[file.Key].Sha256, file.Value))
                throw new IOException($"The saved U2 fixture '{file.Key}' does not match its declared hash.");
        using var document = AgentDocuments.Resolve(app, path);
        if (document.Model is not AssemblyDoc assembly || !document.State.Visible ||
            !AgentDocuments.IsOriginatingDocument(document.State.DocumentRef))
            throw new IOException("The exact live assembly is not a visible worker-owned fixture.");
        var model = document.Model;
        var active = app.ActiveDoc as ModelDoc2;
        try
        {
            if (active is null || !PathIdentity.Comparer.Equals(active.GetPathName(), path))
                throw new IOException("Activate the exact disposable assembly before measuring it.");
        }
        finally { ComObjects.Release(active); }

        RequireHold();
        var backupLeaf = "u2-drive-backup-" + Guid.NewGuid().ToString("N")[..8];
        using var backupFolder = output.CreateChild(backupLeaf);
        using var assemblyBackup = Backup(path);
        using var layoutBackup = Backup(Path.Combine(folder, "Layout.sldprt"));
        using var pinionBackup = Backup(Path.Combine(folder, "P.sldprt"));
        using var wheelBackup = Backup(Path.Combine(folder, "W.sldprt"));
        var backups = new Dictionary<string, OutputDirectory.OutputFile>(PathIdentity.Comparer)
        {
            [path] = assemblyBackup,
            [Path.Combine(folder, "Layout.sldprt")] = layoutBackup,
            [Path.Combine(folder, "P.sldprt")] = pinionBackup,
            [Path.Combine(folder, "W.sldprt")] = wheelBackup,
        };
        var backupEvidence = new JsonObject();
        foreach (var (source, backup) in backups)
        {
            var leaf = Path.GetFileName(source);
            backupEvidence[leaf] = JsonSerializer.SerializeToNode(new
            {
                path = Path.Combine(backupFolder.Path, leaf),
                backup.State.Identity,
                backup.State.Sha256,
            });
        }
        var result = new JsonObject { ["backups"] = backupEvidence, ["sessionARebuildTopOnly"] = true };
        var errors = new JsonArray();
        result["errors"] = errors;
        var rawDrift = new JsonArray();
        result["observedRawDrift"] = rawDrift;
        var stage = "read fixture occurrences";
        object? components = null;
        try
        {
            components = assembly.GetComponents(true);
            var byPath = ComObjects.AsArray(components).OfType<Component2>()
                .ToDictionary(component => component.GetPathName(), PathIdentity.Comparer);
            if (byPath.Count != 3 || !expected.Keys.Where(file => file != path).ToHashSet(PathIdentity.Comparer).SetEquals(byPath.Keys))
                throw new IOException("The loaded U2 assembly does not contain exactly the three saved fixture occurrences.");
            var pinion = byPath[Path.Combine(folder, "P.sldprt")];
            var wheel = byPath[Path.Combine(folder, "W.sldprt")];
            RequireHold();
            var originalAssembly = AgentAssemblySnapshot.Read(model, cancel);
            var originalPoses = new[] { Pose(pinion), Pose(wheel) };
            stage = "capture baseline";
            var before = Capture("before", null, pinion, wheel);
            stage = "top-only rebuild";
            Rebuild(topOnly: true);
            stage = "capture after top-only rebuild";
            var rebuilt = Capture("afterRebuild", before, pinion, wheel);
            var rebuildStable = SameProtectedParts(before, rebuilt);
            result["rebuildStable"] = rebuildStable;
            if (!rebuildStable)
                return result;

            stage = "make the native angle drive";
            // The public creation fixture installs one real gear mate. Drive its linked pinion and
            // measure the native follower instead of assigning the wheel's pose independently.
            if (pinion.IsFixed() || wheel.IsFixed())
                throw new IOException("A U2 gear is fixed and cannot witness a driven turn.");
            RequireHold();
            model.ClearSelection2(true);
            var fixedPlane = assembly.FeatureByName("Top Plane") as Feature;
            var movingPlane = pinion.FeatureByName("Top Plane") as Feature;
            RequireHold();
            if (fixedPlane is null || movingPlane is null || !fixedPlane.Select2(false, 1))
                throw new IOException("Could not select the first endpoint of the exact U2 drive plane pair.");
            RequireHold();
            if (!movingPlane.Select2(true, 1))
                throw new IOException("Could not select the exact U2 drive plane pair.");
            var matesBeforeDrive = ReadMateNames(model);
            object? mate = null;
            Feature? drive = null;
            DisplayDimension? display = null;
            Dimension? dimension = null;
            var removed = false;
            try
            {
                RequireHold();
                mate = assembly.AddMate5((int)swMateType_e.swMateANGLE, (int)swMateAlign_e.swMateAlignCLOSEST, false,
                    0, 0, 0, 1, 1, Math.PI / 6, Math.PI / 6, Math.PI / 6, false, false, 0, out var status);
                if (status != (int)swAddMateError_e.swAddMateError_NoError || mate is null)
                    throw new IOException($"SolidWorks did not create the exact U2 angle drive ({status}).");
                RequireHold();
                model.ClearSelection2(true);
                var newName = ReadMateNames(model).Except(matesBeforeDrive, StringComparer.Ordinal).Single();
                drive = assembly.FeatureByName(newName) as Feature;
                display = drive?.GetFirstDisplayDimension() as DisplayDimension;
                dimension = display?.GetDimension2(0) as Dimension;
                if (dimension is null)
                    throw new IOException("The temporary angle drive has no native dimension.");
                Rebuild(topOnly: true);
                var pinionStart = Pose(pinion);
                var wheelStart = Pose(wheel);
                stage = "drive the native gear mate";
                SetDrive(dimension, Math.PI / 3);
                var pinionEnd = Pose(pinion);
                var wheelEnd = Pose(wheel);
                double pinionTurn = Math.IEEERemainder(Phase(pinionEnd) - Phase(pinionStart), Math.Tau);
                double wheelTurn = Math.IEEERemainder(Phase(wheelEnd) - Phase(wheelStart), Math.Tau);
                var stableAxes = StableAxis(pinionStart, pinionEnd) && StableAxis(wheelStart, wheelEnd);
                result["stableDriveAxes"] = stableAxes;
                result["pinionTurnRadians"] = pinionTurn;
                result["wheelTurnRadians"] = wheelTurn;
                var turnVerified = stableAxes && Math.Abs(Math.Abs(pinionTurn) - Math.PI / 6) <= 1e-5 &&
                    Math.Abs(Math.Abs(wheelTurn) - Math.Abs(pinionTurn) / 3) <= 1e-5 && pinionTurn * wheelTurn < 0;
                result["turnVerified"] = turnVerified;
                stage = "capture after gear turn";
                var turned = Capture("afterTurn", before, pinion, wheel);
                var turnStable = SameProtectedParts(before, turned);
                result["turnStable"] = turnStable;

                stage = "restore the temporary angle drive";
                RestoreDrive();
                var restored = originalAssembly.EquivalentCopy(AgentAssemblySnapshot.Read(model, cancel),
                    AgentAssemblySnapshot.DefaultTolerance);
                result["restored"] = restored;
                stage = "capture after restoration";
                var afterRestoration = Capture("afterRestoration", before, pinion, wheel);
                var restorationStable = SameProtectedParts(before, afterRestoration);
                result["restorationStable"] = restorationStable;
                if (turnVerified && turnStable && restored && restorationStable)
                {
                    stage = "full-depth rebuild";
                    Rebuild(topOnly: false);
                    stage = "capture after full-depth rebuild";
                    var full = Capture("afterFullDepthRebuild", before, pinion, wheel);
                    result["fullDepthRebuildTopOnly"] = false;
                    result["fullDepthStable"] = SameProtectedParts(before, full);
                }
            }
            catch (Exception error)
            {
                AddError(stage, error);
                if (mate is not null && !removed)
                {
                    try
                    {
                        RestoreDrive();
                        result["restored"] = originalAssembly.EquivalentCopy(AgentAssemblySnapshot.Read(model, cancel),
                            AgentAssemblySnapshot.DefaultTolerance);
                    }
                    catch (Exception restoration)
                    {
                        AddError("recovery of the exact temporary angle drive", restoration);
                    }
                }
            }
            finally
            {
                ComObjects.Release(dimension);
                ComObjects.Release(display);
                ComObjects.Release(drive);
                ComObjects.Release(mate);
                ComObjects.Release(movingPlane);
                ComObjects.Release(fixedPlane);
            }

            void RestoreDrive()
            {
                RequireHold();
                var activeModel = app.ActiveDoc as ModelDoc2;
                try
                {
                    if (activeModel is null || AgentDocuments.Observe(app, activeModel).DocumentRef != document.State.DocumentRef ||
                        dimension is null || drive is null)
                        throw new IOException("No exact active fixture and temporary drive are available for recovery.");
                }
                finally { ComObjects.Release(activeModel); }
                SetDrive(dimension, Math.Abs(Phase(originalPoses[0])));
                RequireHold();
                model.ClearSelection2(true);
                RequireHold();
                if (!drive.Select2(false, 0))
                    throw new IOException("The exact temporary drive could not be selected for teardown.");
                var extension = model.Extension;
                try
                {
                    RequireHold();
                    if (!extension.DeleteSelection2(0))
                        throw new IOException("The exact temporary drive could not be removed.");
                    removed = true;
                }
                finally { ComObjects.Release(extension); }
                RequireHold();
                model.ClearSelection2(true);
                Rebuild(topOnly: true);
            }
            return result;
        }
        catch (Exception error)
        {
            AddError(stage, error);
            return result;
        }
        finally
        {
            try
            {
                VerifyDisk();
                result["diskVerified"] = true;
            }
            catch (Exception audit)
            {
                AddError("verify saved inputs and pinned backups", audit);
                result["diskVerified"] = false;
            }
            foreach (var component in ComObjects.AsArray(components))
                ComObjects.Release(component);
            result["measurementCompleted"] = errors.Count == 0 && result["fullDepthStable"]?.GetValue<bool>() == true;
        }

        void AddError(string phase, Exception error)
        {
            _ = LivePartStructure.IsComFailure(error);
            errors.Add(new JsonObject { ["stage"] = phase, ["type"] = error.GetType().Name, ["message"] = error.Message });
        }

        void VerifyDisk()
        {
            foreach (var file in original)
                if (LivePartWritePreflight.ReadFile(file.Key) != file.Value ||
                        backups[file.Key].ReadCurrentState() != backups[file.Key].State ||
                    backupFolder.Find(Path.GetFileName(file.Key)) != backups[file.Key].State.Identity)
                    throw new IOException($"The U2 diagnostic changed the saved file or verified backup for '{file.Key}'.");
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released during the disposable U2 observation.");
        }

        void Rebuild(bool topOnly)
        {
            RequireHold();
            if (!model.ForceRebuild3(topOnly))
                throw new IOException($"SolidWorks refused ForceRebuild3({topOnly}).");
        }

        void SetDrive(Dimension dimension, double radians)
        {
            RequireHold();
            if (dimension.SetSystemValue3(radians, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) != 0)
                throw new IOException("SolidWorks refused the exact disposable angle drive value.");
            Rebuild(topOnly: true);
            if (Math.Abs(dimension.SystemValue - radians) > 1e-8)
                throw new IOException("SolidWorks did not reach the commanded disposable angle drive value.");
        }

        OutputDirectory.OutputFile Backup(string file)
        {
            RequireHold();
            output.RequireCurrent();
            backupFolder.RequireCurrent();
            var leaf = Path.GetFileName(file);
            var backup = Path.Combine(backupFolder.Path, leaf);
            FileObjectIdentity created;
            using (var source = ClosedPartSnapshot.OpenForBackup(file))
            {
                _ = FileObjectIdentity.ReadSingleStream(source.SafeFileHandle);
                using var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                source.CopyTo(copy);
                copy.Flush(flushToDisk: true);
                created = FileObjectIdentity.ReadSingleStream(copy.SafeFileHandle);
            }
            var pin = backupFolder.OpenForBackup(leaf);
            if (pin.State.Identity == created && pin.State.Sha256 == original[file].Sha256 &&
                LivePartWritePreflight.ReadFile(file) == original[file])
                return pin;
            pin.Dispose();
            throw new IOException($"The pinned U2 fixture backup does not match '{file}'.");
        }

        string OccurrenceToken(Component2 gear)
        {
            var extension = model.Extension;
            try
            {
                return extension.GetPersistReference3(gear) is byte[] { Length: > 0 } token
                    ? Convert.ToBase64String(token)
                    : throw new IOException("The protected occurrence has no stable native identity.");
            }
            finally { ComObjects.Release(extension); }
        }

        ProtectedPart[] Capture(string observation, ProtectedPart[]? reference, params Component2[] gears)
        {
            var rows = new JsonArray();
            result[observation] = rows;
            var parts = new List<ProtectedPart>(gears.Length);
            foreach (var gear in gears)
            {
                RequireHold();
                var child = gear.GetModelDoc2();
                try
                {
                    if (child is not ModelDoc2 part || part is not PartDoc ||
                        !PathIdentity.Comparer.Equals(gear.GetPathName(), part.GetPathName()))
                        throw new IOException("The U2 gear occurrence no longer resolves its exact component part.");
                    var observed = AgentDocuments.Observe(app, part);
                    if (observed.Configuration != gear.ReferencedConfiguration)
                        throw new IOException("The protected gear's active configuration differs from its occurrence reference.");
                    var (content, ranges) = LivePartStructure.MeasureFixtureRanges(() =>
                        AgentDocuments.ReadCheckpointContent(part, gear.ReferencedConfiguration, cancel, ownedArtifact: true));
                    if (ranges.Length == 0)
                        throw new IOException("The protected fixture gear supplied no measured equation-driven spline.");
                    var current = new ProtectedPart(gear.Name2, OccurrenceToken(gear), observed, content, ranges);
                    parts.Add(current);
                    rows.Add(Evidence(current));
                    var prior = reference?.SingleOrDefault(candidate => SameIdentity(candidate, current));
                    if (prior is null)
                        continue;
                    foreach (var pair in prior.Ranges.Join(current.Ranges, RangeSelector, RangeSelector,
                                 (before, after) => (Before: before, After: after)))
                        if (pair.Before.StartBits != pair.After.StartBits || pair.Before.EndBits != pair.After.EndBits)
                            rawDrift.Add(JsonSerializer.SerializeToNode(new
                            {
                                observation,
                                current.Occurrence,
                                current.Document.DocumentRef,
                                pair.Before,
                                pair.After,
                            }, JsonSerializerOptions.Web));
                }
                finally { ComObjects.Release(child); }
            }
            return [.. parts];
        }
    }

    private static (string Sketch, int FeatureId, int SegmentId0, int SegmentId1, string Range)
        RangeSelector(LivePartStructure.FixtureRawRange row) =>
        (row.Sketch, row.FeatureId, row.SegmentId0, row.SegmentId1, row.Range);

    private sealed record ProtectedPart(string Occurrence, string OccurrenceId, AgentDocumentState Document,
        string Content, LivePartStructure.FixtureRawRange[] Ranges);

    private static bool SameIdentity(ProtectedPart before, ProtectedPart after) =>
        before.Occurrence == after.Occurrence && before.OccurrenceId == after.OccurrenceId &&
        before.Document.DocumentRef == after.Document.DocumentRef &&
        PathIdentity.Comparer.Equals(before.Document.Path, after.Document.Path) &&
        before.Document.Configuration == after.Document.Configuration;

    private static bool SameProtectedParts(ProtectedPart[] before, ProtectedPart[] after) =>
        before.Length == after.Length && before.Zip(after).All(pair =>
            SameIdentity(pair.First, pair.Second) && pair.First.Content == pair.Second.Content &&
            pair.First.Ranges.SequenceEqual(pair.Second.Ranges));

    private static JsonObject Evidence(ProtectedPart part) => new()
    {
        ["document"] = JsonSerializer.SerializeToNode(part.Document, JsonSerializerOptions.Web),
        ["occurrence"] = part.Occurrence,
        ["occurrenceId"] = part.OccurrenceId,
        ["contentSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(part.Content))),
        ["rawRanges"] = JsonSerializer.SerializeToNode(part.Ranges, JsonSerializerOptions.Web),
    };

    private static string[] ReadMateNames(ModelDoc2 model)
    {
        for (var feature = model.FirstFeature() as Feature; feature is not null;)
        {
            Feature? next = null;
            try
            {
                if (feature.GetTypeName2() == "MateGroup")
                {
                    var names = new List<string>();
                    for (var mate = feature.GetFirstSubFeature() as Feature; mate is not null;)
                    {
                        Feature? following = null;
                        try
                        {
                            names.Add(mate.Name);
                            following = mate.GetNextSubFeature() as Feature;
                        }
                        finally { ComObjects.Release(mate); }
                        mate = following;
                    }
                    return names.ToArray();
                }
                next = feature.GetNextFeature() as Feature;
            }
            finally { ComObjects.Release(feature); }
            feature = next;
        }
        throw new IOException("The U2 assembly did not report its native mate group.");
    }

    private static double Phase(double[] pose) => Math.Atan2(pose[1], pose[0]);

    private static bool StableAxis(double[] before, double[] after) =>
        Math.Abs(Math.Abs(before[8]) - 1) < 1e-6 &&
        Enumerable.Range(6, 6).All(index => Math.Abs(before[index] - after[index]) < 1e-6);

    private static double[] Pose(Component2 gear)
    {
        var transform = gear.Transform2;
        try
        {
            if (transform?.ArrayData is not double[] { Length: 16 } values ||
                !values.All(double.IsFinite))
                throw new IOException("The driven occurrence did not report a native XY phase.");
            return values;
        }
        finally { ComObjects.Release(transform); }
    }
}
#endif
