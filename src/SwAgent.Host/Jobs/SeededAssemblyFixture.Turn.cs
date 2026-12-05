#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal sealed partial class SeededAssemblyFixture
{
    internal const string TurnAction = "measurePopulatedSeededTurn";
    internal const string RebuildStudyAction = "measurePopulatedSeededRebuild";
    internal const int MaxTurnComputeMs = 1_200_000;
    private const int TurnObservationCount = 24;
    private const double TurnTolerance = 1e-7;
    private const string TurnReceipt = "seeded-turn.ndjson";
    private bool _turnStarted;
    private bool _turnVerified;
    private readonly List<IDisposable> _turnBackupPins = [];
    private readonly Dictionary<FileObjectIdentity, OutputDirectory.OutputFile> _turnBackups = [];
    private OutputDirectory? _turnBackupDirectory;
    private bool IsTurnFixture => _authority.Instance.StartsWith("e3seededturn", StringComparison.Ordinal);

    private void PrepareClosedTurnChildBackups(ISldWorks app, Func<bool> holding, PopulationProgress progress,
        CancellationToken cancel)
    {
        RequireClosed();
        var directory = _scratch!.CreateChild("turn-backup");
        _turnBackupPins.Add(directory);
        _turnBackupDirectory = directory;
        foreach (var child in _copies.Skip(1))
            CaptureClosedTurnBackup(child, "closed-before-initial-open", RequireClosed, progress, cancel);

        void RequireClosed()
        {
            RequireHold(holding, cancel);
            RequireFiles();
            RequireInventory(app, []);
            RequireHold(holding, cancel);
        }
    }

    private void CaptureClosedTurnBackup(Copy copy, string boundary, Action requireClosed, PopulationProgress progress,
        CancellationToken cancel)
    {
        var directory = _turnBackupDirectory ?? throw new IOException("The exact private turn backup directory is missing.");
        var leaf = Path.GetFileName(copy.Path);
        var destination = Path.Combine(directory.Path, leaf);
        var stage = $"turnBackup/{leaf}";
        var evidence = new JsonObject { ["source"] = copy.Path, ["path"] = destination, ["boundary"] = boundary };
        progress.Record(stage, "started", evidence);
        try
        {
            requireClosed();
            using var source = _scratch!.OpenForBackup(leaf, 32 * 1024 * 1024);
            if (!MatchesTurnBackupContent(copy, source.State) || source.State.Identity != copy.Fingerprint.Identity)
                throw new IOException("The exclusively opened scratch source does not match the exact published bytes and identity.");
            directory.RequireCurrent();
            cancel.ThrowIfCancellationRequested();
            requireClosed();
            source.CopyBackup(destination);
            var backup = directory.OpenForBackup(leaf, 32 * 1024 * 1024);
            _turnBackupPins.Add(backup);
            if (!MatchesTurnBackupContent(copy, backup.State) ||
                _copies.Any(item => item.Fingerprint.Identity == backup.State.Identity) ||
                _retainedBlank?.Fingerprint.Identity == backup.State.Identity ||
                _seeds.Any(seed => seed.File.State.Identity == backup.State.Identity) ||
                _turnBackups.Values.Any(item => item.State.Identity == backup.State.Identity) ||
                directory.Find(leaf) != backup.State.Identity || source.ReadCurrentState() != source.State)
                throw new IOException("The immutable backup is not independent or no longer matches the scratch file.");
            requireClosed();
            _turnBackups.Add(copy.Fingerprint.Identity, backup);
            evidence["sourceState"] = JsonSerializer.SerializeToNode(source.State, JsonSerializerOptions.Web);
            evidence["backupState"] = JsonSerializer.SerializeToNode(backup.State, JsonSerializerOptions.Web);
            progress.Record(stage, "verified", evidence);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            evidence["error"] = error.Message;
            if (error is System.ComponentModel.Win32Exception native)
                evidence["nativeError"] = native.NativeErrorCode;
            if (progress.Fault is null)
                progress.Record(stage, "failed", evidence);
            throw new IOException($"The closed turn backup of '{copy.Path}' could not be captured at '{boundary}': {error.Message}", error);
        }
    }

    private static bool MatchesTurnBackupContent(Copy source, OutputFileState backup) =>
        source.Fingerprint.Sha256 == backup.Sha256 && source.Fingerprint.Length == backup.Length;

    private void RequireTurnBackups()
    {
        if (_turnBackupDirectory is not { } directory || _turnBackups.Count != _copies.Count)
            throw new IOException("The exact closed-source turn backups are incomplete.");
        directory.RequireCurrent();
        foreach (var source in _copies)
        {
            var leaf = Path.GetFileName(source.Path);
            if (!_turnBackups.TryGetValue(source.Fingerprint.Identity, out var backup) ||
                directory.Find(leaf) != backup.State.Identity || backup.ReadCurrentState() != backup.State ||
                !MatchesTurnBackupContent(source, backup.State))
                throw new IOException($"The backup for the exact pinned scratch file '{source.Path}' changed.");
        }
    }

    private static JsonObject Turn(ISldWorks app, Authority authority, Func<bool> holding,
        Func<TimeSpan> remaining, bool rebuildOnly, CancellationToken cancel)
    {
        if (_prepared is not { } fixture || fixture._authority != authority ||
            fixture._populatedParts is null || fixture._population?["cleanReopenVerified"]?.GetValue<bool>() != true ||
            fixture._population?["publishedObservationReopenVerified"]?.GetValue<bool>() != true ||
            fixture._turnStarted)
            throw new IOException("The diagnostic requires the exact clean populated cohort and is single-use.");
        var qualification = fixture.RequirePriorPopulation(rebuildOnly);
        return fixture.MeasureTurn(app, qualification, holding, remaining, rebuildOnly, cancel);
    }

    private string RequirePriorPopulation(bool rebuildOnly)
    {
        var path = Path.Combine(Path.GetDirectoryName(_scratch!.Path)!, _authority.Instance, "evidence");
        using var evidence = OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
        using var launcher = evidence.OpenForBackup("launcher.json", 2 * 1024 * 1024);
        using var prior = evidence.OpenForBackup("qualified-population.json", 32 * 1024 * 1024);
        var launcherProof = ReadPinnedJson(launcher, Path.Combine(path, "launcher.json"));
        var priorProof = ReadPinnedJson(prior, Path.Combine(path, "qualified-population.json"));
        if (launcherProof["seededTurn"]?.GetValue<bool>() != true ||
            (launcherProof["rebuildOnlyStudy"]?.GetValue<bool>() == true) != rebuildOnly ||
            launcherProof["runnerMayOpenNativeDocuments"]?.GetValue<bool>() != true ||
            launcherProof["instance"]?.GetValue<string>() != _authority.Instance ||
            launcherProof["cad"]?["pid"]?.GetValue<int>() != _authority.Generation.Pid ||
            launcherProof["cad"]?["ticks"]?.GetValue<string>() !=
                _authority.Generation.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            launcherProof["revision"]?.GetValue<string>() != _revision ||
            !string.Equals(launcherProof["qualifiedPopulationSha256"]?.GetValue<string>(), prior.State.Sha256,
                StringComparison.OrdinalIgnoreCase) || priorProof["passed"]?.GetValue<bool>() != true ||
            priorProof["populationForTurnVerified"]?.GetValue<bool>() != true ||
            priorProof["scratchClosureVerified"]?.GetValue<bool>() != true ||
            priorProof["processProofAfterVerified"]?.GetValue<bool>() != true ||
            priorProof["revision"]?.GetValue<string>() != _revision ||
            priorProof["preparePopulatedSeededAssembly"]?["value"] is not JsonObject qualified ||
            qualified["verified"]?.GetValue<bool>() != true || qualified["population"] is not JsonObject population ||
            population["cleanReopenVerified"]?.GetValue<bool>() != true ||
            population["publishedObservationReopenVerified"]?.GetValue<bool>() != true ||
            qualified["originals"] is not JsonArray originals || originals.Count != _seeds.Count ||
            population["partMeasurements"]?["beforePublicEdit"] is not JsonObject parts ||
            parts.Count != _copies.Count - 1)
            throw new IOException("The turn did not bind the launcher-authorized passed population proof for the exact revision.");

        foreach (var seed in _seeds)
            if (!originals.Any(row => Paths.Equals(row?["path"]?.GetValue<string>(), seed.Source.Path) &&
                    row?["state"]?["sha256"]?.GetValue<string>() == seed.File.State.Sha256 &&
                    row?["state"]?["length"]?.GetValue<long>() == seed.File.State.Length))
                throw new IOException("The qualified population source files differ from the current pinned seeds.");

        foreach (var (currentPath, part) in _populatedParts!)
        {
            var row = parts.Single(item => Paths.Equals(Path.GetFileName(item.Key), Path.GetFileName(currentPath))).Value;
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(part.Exact)));
            var ranges = new JsonArray(part.Ranges.Select(RawRangeEvidence).ToArray());
            if (row is null || row["exactContentSha256"]?.GetValue<string>() != digest || !JsonNode.DeepEquals(row["rawRanges"], ranges))
                throw new IOException("The current native part differs from its qualified Exact or raw geometry evidence.");
        }
        return prior.State.Sha256;

        static JsonObject ReadPinnedJson(OutputDirectory.OutputFile file, string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (file.ReadCurrentState() != file.State || bytes.LongLength != file.State.Length ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), file.State.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("A pinned turn qualification receipt changed during the evidence read.");
            var json = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            return JsonNode.Parse(json) as JsonObject ?? throw new IOException("A turn qualification receipt is incomplete.");
        }
    }

    private JsonObject MeasureTurn(ISldWorks app, string qualification, Func<bool> holding,
        Func<TimeSpan> remaining, bool rebuildOnly, CancellationToken cancel)
    {
        var parent = _copies[0];
        var output = _scratch!;
        var receiptPath = Path.Combine(output.Path, TurnReceipt);
        var stages = new JsonObject();
        var receipt = new JsonObject
        {
            ["verified"] = false,
            ["preserveLiveForOperator"] = true,
            ["receiptPath"] = receiptPath,
            ["qualifiedPopulationSha256"] = qualification,
            ["stages"] = stages,
        };
        string stage = "verify private turn setup authority";
        using var reads = new AssemblyReads();
        FileStream? journal = null;
        var slowestObservation = TimeSpan.Zero;
        var observedBoundaries = 0;
        var observationCount = rebuildOnly ? 3 : TurnObservationCount;
        try
        {
            RequireActive();
            if (output.Find(TurnReceipt) is not null)
                throw new IOException("A previous turn receipt exists.");
            journal = new FileStream(receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            _turnStarted = true;
            Log("opened", new
            {
                revision = _revision, instance = _authority.Instance, parent = parent.Path,
                qualifiedPopulationSha256 = qualification, cadPid = _authority.Generation.Pid,
                cadStartTicks = _authority.Generation.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
            stage = "verify immutable closed-source backups";
            foreach (var copy in _copies)
                RequireUnchanged(app, copy, cancel);
            VerifyDiskObservation();
            receipt["backups"] = JsonSerializer.SerializeToNode(_copies.Select(source => new
            {
                source = source.Path,
                sourceFingerprint = source.Fingerprint,
                path = Path.Combine(_turnBackupDirectory!.Path, Path.GetFileName(source.Path)),
                _turnBackups[source.Fingerprint.Identity].State,
            }), JsonSerializerOptions.Web);
            Persist();
            if (rebuildOnly) Log("study", new { arm = "direct-full-depth-rebuild", schema = 1 });
            stage = "baseline";
            var model = reads.Keep(app.GetOpenDocumentByName(parent.Path) as ModelDoc2)
                ?? throw new IOException("The exact populated assembly is unavailable.");
            if (model is not AssemblyDoc assembly || _ui.Identify(model) != parent.Live!.Document)
                throw new IOException("The exact populated assembly changed identity.");
            var extension = reads.Keep(model.Extension);
            Observe(stage);
            var baseline = AgentAcceptanceFixture.ReadPopulatedU2Assembly(model, _copies.Skip(1).Select(copy => copy.Path),
                _revision, cancel);
            if (baseline.Configurations is not [var configuration] || configuration != baseline.Configuration)
                throw new IOException("The diagnostic requires exactly one parent configuration.");
            if (rebuildOnly)
            {
                MeasureRebuildOnly(model, baseline);
                return Summary();
            }
            var pinion = Gear(baseline, "P.sldprt");
            var wheel = Gear(baseline, "W.sldprt");
            var layout = Gear(baseline, "Layout.sldprt");
            RecordGraph("baseline", baseline);
            var datums = new JsonObject();
            receipt["nativeDatums"] = datums;
            var fixedPlane = Plane(layout, "Right Plane", 3);
            var movingPlane = Plane(pinion, "Top Plane", 2);
            string? driveDimensionName = null;
            bool? driveFlipDimension = null;
            var pinionAxis = Axis(pinion, "Gear Axis");
            var wheelAxis = Axis(wheel, "Gear Axis");
            var layoutPinionAxis = Axis(layout, "S1 Axis");
            var layoutWheelAxis = Axis(layout, "S2 Axis");
            var initialPinionAxis = WorldAxis(pinion, pinionAxis);
            var initialWheelAxis = WorldAxis(wheel, wheelAxis);
            var positiveZ = Vector(Frame(layout), 6).Unit();
            var layoutAxis1 = WorldAxis(layout, layoutPinionAxis);
            var layoutAxis2 = WorldAxis(layout, layoutWheelAxis);
            receipt["nativeAxisLines"] = JsonSerializer.SerializeToNode(new
            {
                initialPinionAxis, initialWheelAxis, layoutAxis1, layoutAxis2, positiveZ,
            }, JsonSerializerOptions.Web);
            Persist();
            if (!SameLine(initialPinionAxis, layoutAxis1) || !SameLine(initialWheelAxis, layoutAxis2) ||
                !Near(Dot(positiveZ, new TurnVector(0, 0, 1)), 1) ||
                !Near(Dot(layoutAxis1.Direction, positiveZ), 1) || !Near(Dot(layoutAxis2.Direction, positiveZ), 1))
                throw new IOException("The exact native gear axes do not bind to the fixed layout and assembly Z.");
            CheckGearEndpoints(baseline.Mates.Single(mate => mate.NativeType == (int)swMateType_e.swMateGEAR));
            var fixedNormal = TransformDirection(Frame(layout), fixedPlane.Normal).Unit();
            var movingNormal = TransformDirection(Frame(pinion), movingPlane.Normal).Unit();
            var signedAngle = Math.Atan2(Dot(positiveZ, Cross(fixedNormal, movingNormal)), Dot(fixedNormal, movingNormal));
            var initialAngle = Math.Abs(signedAngle);
            var targetAngle = initialAngle + Math.CopySign(Math.PI / 6, signedAngle);
            if (Math.Abs(Dot(fixedNormal, positiveZ)) > TurnTolerance ||
                Math.Abs(Dot(movingNormal, positiveZ)) > TurnTolerance ||
                initialAngle <= TurnTolerance || initialAngle >= Math.PI - TurnTolerance ||
                targetAngle <= TurnTolerance || targetAngle >= Math.PI - TurnTolerance)
                throw new IOException("The native plane pair does not admit an unambiguous positive 30 degree drive.");
            receipt["initialGeometry"] = JsonSerializer.SerializeToNode(new
            {
                fixedNormal, movingNormal, initialPinionAxis, initialWheelAxis, layoutAxis1, layoutAxis2, positiveZ, signedAngle, targetAngle,
            }, JsonSerializerOptions.Web);
            Rebuild("ordinaryRebuild", model.EditRebuild3);
            RequireGraph(HealthyGraph("ordinaryRebuild"), 0, 0);
            Rebuild("topOnlyRebuild", () => model.ForceRebuild3(true));
            RequireGraph(HealthyGraph("topOnlyRebuild"), 0, 0);

            var selection = reads.Keep(model.SelectionManager as SelectionMgr)
                ?? throw new IOException("The temporary drive selection could not be inspected.");
            Native("addTemporaryDrive", () =>
            {
                RequireActive();
                model.ClearSelection2(true);
                RequireActive();
                var fixedCurrent = RebindPlane(layout, fixedPlane);
                var movingCurrent = RebindPlane(pinion, movingPlane);
                if (!SelectPlane(layout, fixedCurrent, append: false) || !SelectPlane(pinion, movingCurrent, append: true) ||
                    selection.GetSelectedObjectCount2(-1) != 2 || selection.GetSelectedObjectCount2(1) != 2 ||
                    !MatchesSelection(1, layout, fixedCurrent) || !MatchesSelection(2, pinion, movingCurrent))
                    throw new IOException("The exact temporary drive plane selections could not be verified.");
                RequireActive();
                RequireNativeMutation();
                var mate = reads.Keep(assembly.AddMate5((int)swMateType_e.swMateANGLE,
                    (int)swMateAlign_e.swMateAlignCLOSEST, false, 0, 0, 0, 1, 1,
                    initialAngle, initialAngle, initialAngle, false, false, 0, out var status));
                if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
                    throw new IOException($"SolidWorks did not accept the measured temporary angle drive ({status}).");
            });

            var withDrive = AgentAssemblySnapshot.Read(model, cancel);
            RecordGraph("addTemporaryDrive", withDrive);
            var angleMate = withDrive.Mates.Single(mate => baseline.Mates.All(existing => existing.Name != mate.Name));
            RequireGraph(withDrive, 0, 0, angleMate);
            Rebuild("solveTemporaryDrive", model.EditRebuild3);
            RequireGraph(HealthyGraph("solveTemporaryDrive"), 0, 0, angleMate);
            var originalDriveValue = ReadDrive(angleMate, initialAngle).Dimension.SystemValue;
            SetAngle("setTurnAngle", originalDriveValue, targetAngle, 0, 0);
            Rebuild("solveTurnAngle", model.EditRebuild3);
            var driven = HealthyGraph("solveTurnAngle");
            RequireGraph(driven, Math.PI / 6, -Math.PI / 18, angleMate);
            _ = ReadDrive(angleMate, targetAngle);
            CheckAxis(pinion, pinionAxis, initialPinionAxis);
            CheckAxis(wheel, wheelAxis, initialWheelAxis);
            var pinionTurn = SignedTurn(pinion, driven, positiveZ);
            var wheelTurn = SignedTurn(wheel, driven, positiveZ);
            receipt["pinionTurnRadians"] = pinionTurn;
            receipt["wheelTurnRadians"] = wheelTurn;
            if (!Near(pinionTurn, Math.PI / 6) || !Near(wheelTurn, -Math.PI / 18))
                throw new IOException("The independently measured signed turns do not match the native 20:60 drive.");
            Persist();

            SetAngle("setOriginalAngle", targetAngle, originalDriveValue, Math.PI / 6, -Math.PI / 18);
            Rebuild("solveOriginalAngle", model.EditRebuild3);
            RequireGraph(HealthyGraph("solveOriginalAngle"), 0, 0, angleMate);
            Native("deleteTemporaryDrive", () =>
            {
                RequireGraph(AgentAssemblySnapshot.Read(model, cancel), 0, 0, angleMate);
                var exactDrive = ReadDrive(angleMate, originalDriveValue).Feature;
                RequireActive();
                model.ClearSelection2(true);
                RequireActive();
                if (!exactDrive.Select2(false, 0) || selection.GetSelectedObjectCount2(-1) != 1 ||
                    reads.Keep(selection.GetSelectedObject6(1, -1)) is not Feature selected ||
                    !AgentAssemblySnapshot.SameIdentity(extension, AgentAssemblySnapshot.Token(extension, selected), angleMate.Identity))
                    throw new IOException("The exact temporary angle mate did not bind for removal.");
                RequireActive();
                RequireNativeMutation();
                if (!extension.DeleteSelection2(0))
                    throw new IOException("The exact temporary angle mate could not be removed.");
            });
            Rebuild("solveAfterRemoval", model.EditRebuild3);
            RequireGraph(HealthyGraph("solveAfterRemoval"), 0, 0);
            receipt["turnAndRestorationVerified"] = true;
            Persist();

            // Run last so the recursive rebuild's child save-flag effect cannot be mistaken for a drive effect.
            Native("fullDepthRebuild", () =>
            {
                RequireNativeMutation();
                if (!model.ForceRebuild3(false))
                    throw new IOException("SolidWorks did not verify the recursive fixture rebuild.");
            }, requireCleanParts: false);
            var recursiveGraph = HealthyGraph("fullDepthRebuild");
            RequireGraph(recursiveGraph, 0, 0);
            if (recursiveGraph.Components.Any(occurrence => occurrence.DocumentDirty is null))
                throw new IOException("A protected child could not report its save flag after the recursive rebuild.");
            var dirtyChildren = recursiveGraph.Components.Where(occurrence => occurrence.DocumentDirty == true)
                .Select(occurrence => occurrence.Path).Order(Paths).ToArray();
            // A recursive rebuild can set child save flags even when the protected Exact content and poses match.
            Observe("fullDepthFinal", requireCleanParts: false);
            VerifyDiskObservation();
            RequireActive();
            var nativeInventory = FinalInventory(dirtyChildren.ToHashSet(Paths));
            var parentDirty = model.GetSaveFlag();
            var retainScratch = parentDirty || dirtyChildren.Length != 0;
            if (!retainScratch) RefreshCleanSession(model);
            receipt["verified"] = true;
            receipt["diskVerified"] = true;
            receipt["parentDirty"] = parentDirty;
            receipt["dirtyChildren"] = JsonSerializer.SerializeToNode(dirtyChildren, JsonSerializerOptions.Web);
            receipt["preserveLiveForOperator"] = retainScratch;
            Persist();
            var disposition = dirtyChildren.Length != 0 ? "restored-dirty-scratch" :
                parentDirty ? "restored-dirty-parent" : "restored-clean-parent";
            Log("terminal", new { disposition, qualifiedPopulationSha256 = qualification, parentDirty,
                dirtyChildren, nativeInventoryCount = nativeInventory.Count });
            _turnVerified = !retainScratch;

            JsonArray FinalInventory(IReadOnlySet<string>? expectedDirtyChildren)
            {
                RequireActive();
                var rows = _copies.Select(copy =>
                {
                    var document = reads.Keep(app.GetOpenDocumentByName(copy.Path) as ModelDoc2);
                    if (document is null || _ui.Identify(document) != copy.Live!.Document)
                        throw new IOException("The final native inventory did not bind the same scratch document.");
                    var config = reads.Keep(document.GetActiveConfiguration() as Configuration);
                    if (config is null || config.Name != copy.Live.Configuration || document.Visible != copy.Live.Visible ||
                        document.IsOpenedReadOnly() != copy.Live.ReadOnly)
                        throw new IOException("The final native inventory differs from the exact restored scratch family.");
                    if (copy != parent && expectedDirtyChildren is not null)
                    {
                        var expectedDirty = expectedDirtyChildren.Contains(copy.Path);
                        _ = Sample(document, allowDirty: expectedDirty);
                        if (document.GetSaveFlag() != expectedDirty)
                            throw new IOException("A protected child's save flag changed after the recursive graph observation.");
                    }
                    return new
                    {
                        copy.Path, copy.Live.Document, configuration = config.Name,
                        visible = document.Visible, readOnly = document.IsOpenedReadOnly(), dirty = document.GetSaveFlag(),
                        active = _ui.Active(app) == copy.Live.Document,
                    };
                }).ToArray();
                RequireActive();
                Log("finalNativeInventory", rows);
                return (JsonArray)JsonSerializer.SerializeToNode(rows, JsonSerializerOptions.Web)!;
            }

            void RefreshCleanSession(ModelDoc2 document)
            {
                parent.Live = Sample(document);
                _session = ClosedStepAct.CaptureSession(app, _ui, cancel);
            }

            void MeasureRebuildOnly(ModelDoc2 document, AgentAssemblySnapshot before)
            {
                const string boundary = "fullDepthRebuildOnly";
                RecordGraph("baseline", before);
                Native(boundary, () =>
                {
                    RequireNativeMutation();
                    var started = Stopwatch.GetTimestamp();
                    var returned = document.ForceRebuild3(false);
                    Log("rebuildCall", new { boundary, topOnly = false, returned, elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
                    if (!returned)
                        throw new IOException("SolidWorks did not verify the standalone recursive rebuild.");
                }, requireCleanParts: false);
                var after = AgentAssemblySnapshot.Read(document, cancel);
                RecordGraph(boundary, after);
                if (!before.Compare(document, after, TurnTolerance).IsEmpty)
                    throw new IOException("The standalone rebuild changed assembly graph or poses.");
                VerifyDiskObservation();
                var inventory = FinalInventory(expectedDirtyChildren: null);
                var dirty = inventory.Any(row => row!["dirty"]!.GetValue<bool>());
                if (!dirty) RefreshCleanSession(document);
                receipt["diskVerified"] = true;
                receipt["preserveLiveForOperator"] = dirty;
                receipt["rebuildStudyDisposition"] = "no-change";
                Persist();
                Log("terminal", new { disposition = "rebuild-study-no-change",
                    qualifiedPopulationSha256 = qualification, preserveLiveForOperator = dirty });
                _turnVerified = !dirty;
            }

            void SetAngle(string boundary, double priorAngle, double angle, double priorPinion, double priorWheel) => Native(boundary, () =>
            {
                RequireGraph(AgentAssemblySnapshot.Read(model, cancel), priorPinion, priorWheel, angleMate);
                var dimension = ReadDrive(angleMate, priorAngle).Dimension;
                RequireActive();
                RequireNativeMutation();
                if (dimension.SetSystemValue3(angle, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null) != 0)
                    throw new IOException("The temporary pinion angle could not be set in the exact configuration.");
            });

            void Rebuild(string boundary, Func<bool> rebuild) => Native(boundary, () =>
            {
                RequireNativeMutation();
                if (!rebuild())
                    throw new IOException("SolidWorks did not verify the requested rebuild.");
            }, requireCleanParts: true);

            AgentAssemblySnapshot HealthyGraph(string boundary)
            {
                RequireActive();
                var graph = AgentAssemblySnapshot.Read(model, cancel);
                RecordGraph(boundary, graph);
                if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                    extension.GetWhatsWrongCount() != 0 || graph.Mates.Any(mate => mate.Suppressed || mate.Error != 0 || mate.Warning))
                    throw new IOException($"The assembly solver reported an unhealthy state at '{boundary}'.");
                return graph;
            }

            void RequireGraph(AgentAssemblySnapshot current, double pinionTurn, double wheelTurn, AssemblyMate? temporary = null)
            {
                if (temporary is not null)
                {
                    var currentMate = current.Mates.Single(mate => mate.Name == temporary.Name);
                    _ = DriveFeature(currentMate);
                    if (!AgentAssemblySnapshot.SameIdentity(extension, currentMate.Identity, temporary.Identity))
                        throw new IOException("The temporary drive identity changed.");
                    current = current with { Mates = current.Mates.Where(mate => mate.Name != temporary.Name).ToArray() };
                }
                var expected = baseline with
                {
                    Components = baseline.Components.Select(item => item.Name == pinion.Name ? Rotated(item, pinionTurn) :
                        item.Name == wheel.Name ? Rotated(item, wheelTurn) : item).ToArray(),
                };
                if (!expected.Compare(model, current, TurnTolerance).IsEmpty)
                    throw new IOException($"The assembly graph, configurations or expected native poses changed at '{stage}'.");
            }

            Feature DriveFeature(AssemblyMate item)
            {
                if (item.NativeType != (int)swMateType_e.swMateANGLE || item.Suppressed || item.Error != 0 ||
                    item.Warning || item.Definition is null || item.Dimensions.Length != 1 || item.Endpoints.Length != 2 ||
                    !item.Endpoints.Any(endpoint => OnPlane(endpoint, layout, fixedPlane)) ||
                    !item.Endpoints.Any(endpoint => OnPlane(endpoint, pinion, movingPlane)) ||
                    AgentAssemblySnapshot.Resolve(extension, item.Identity, reads) is not Feature feature || feature.Name != item.Name)
                    throw new IOException("The temporary mate does not bind the exact two healthy drive datum planes.");
                return feature;
            }

            // The independent graph reader ties the actual mate object (Feature or RefPlane)
            // to a unique source plane using its native reference and occurrence.
            bool OnPlane(AssemblyMateEndpoint endpoint, AssemblyOccurrence occurrence, TurnPlane plane) =>
                endpoint.Component == occurrence.Name && endpoint.PortableEntity == plane.Portable;

            (Feature Feature, Dimension Dimension) ReadDrive(AssemblyMate expected, double angle)
            {
                RequireActive();
                var graph = AgentAssemblySnapshot.Read(model, cancel);
                var actual = graph.Mates.Single(mate => mate.Name == expected.Name);
                if (!AgentAssemblySnapshot.SameIdentity(extension, actual.Identity, expected.Identity) ||
                    actual.Alignment != expected.Alignment || actual.Flipped != expected.Flipped ||
                    actual.Endpoints.Length != expected.Endpoints.Length ||
                    !actual.Endpoints.Zip(expected.Endpoints).All(pair => pair.First.Component == pair.Second.Component &&
                        AgentAssemblySnapshot.SameIdentity(extension, pair.First.Entity, pair.Second.Entity)) ||
                    graph.Configuration != baseline.Configuration || graph.Configurations is not [var active] ||
                    active != baseline.Configuration)
                    throw new IOException("The temporary mate identity, alignment or exact configuration changed.");
                var fixedCurrent = RebindPlane(layout, fixedPlane);
                var movingCurrent = RebindPlane(pinion, movingPlane);
                if (!actual.Endpoints.Any(endpoint => OnPlane(endpoint, layout, fixedCurrent)) ||
                    !actual.Endpoints.Any(endpoint => OnPlane(endpoint, pinion, movingCurrent)))
                    throw new IOException("The native drive endpoint references no longer resolve to the exact datum planes.");
                var feature = DriveFeature(actual);
                var definition = reads.Keep(feature.GetDefinition() as AngleMateFeatureData);
                var display = reads.Keep(feature.GetFirstDisplayDimension() as DisplayDimension);
                var dimension = reads.Keep(display?.GetDimension2(0) as Dimension);
                if (definition is null || definition.IsAdvancedMate || reads.Keep(definition.ReferenceEntity) is not null ||
                    !Near(definition.Angle, angle) || dimension is null || !Near(dimension.SystemValue, angle))
                    throw new IOException("The native temporary mate definition or driving dimension differs from its attested angle.");
                var dimensionName = dimension.FullName;
                if (string.IsNullOrWhiteSpace(dimensionName) ||
                    (driveDimensionName is not null && driveDimensionName != dimensionName) ||
                    (driveFlipDimension is not null && driveFlipDimension != definition.FlipDimension))
                    throw new IOException("The exact native drive dimension or flip orientation changed.");
                driveDimensionName = dimensionName;
                driveFlipDimension = definition.FlipDimension;
                Log("drive", new
                {
                    boundary = stage, actual.Identity, dimension = dimensionName, actual.Endpoints, graph.Configuration,
                    actual.Alignment, flipDimension = definition.FlipDimension, dimensionValue = dimension.SystemValue,
                });
                return (feature, dimension);
            }

            TurnPlane RebindPlane(AssemblyOccurrence occurrence, TurnPlane expected)
            {
                var actual = Plane(occurrence, expected.Name, expected.Ordinal);
                if (actual.Portable != expected.Portable || (actual.Normal - expected.Normal).Length > TurnTolerance ||
                    !AgentAssemblySnapshot.SameIdentity(extension, actual.ContextToken, expected.ContextToken))
                    throw new IOException("A temporary drive datum plane changed identity or orientation.");
                return actual;
            }

            bool SelectPlane(AssemblyOccurrence item, TurnPlane plane, bool append)
            {
                var before = selection.GetSelectedObjectCount2(-1);
                if (plane.Context.Select2(append, 1))
                    return true;
                if (selection.GetSelectedObjectCount2(-1) != before)
                    return false;
                var title = Path.GetFileNameWithoutExtension(model.GetTitle());
                return extension.SelectByID2($"{plane.Name}@{item.Name}@{title}", "PLANE",
                    0, 0, 0, append, 1, null, 0);
            }

            bool MatchesSelection(int index, AssemblyOccurrence item, TurnPlane endpoint)
            {
                var owner = reads.Keep(selection.GetSelectedObjectsComponent4(index, 1) as Component2);
                var selectedObject = reads.Keep(selection.GetSelectedObject6(index, 1));
                if (owner is null || !AgentAssemblySnapshot.SameIdentity(extension, item.Identity,
                        AgentAssemblySnapshot.Token(extension, owner)) ||
                    selection.GetSelectedObjectType3(index, 1) != (int)swSelectType_e.swSelDATUMPLANES)
                    return false;
                object? expected = selectedObject switch
                {
                    Feature feature when feature.GetTypeName2() == "RefPlane" => endpoint.Context,
                    RefPlane => reads.Keep(owner.GetCorresponding(endpoint.SourcePlane)),
                    _ => null,
                };
                return expected is not null && selectedObject is not null &&
                    (ReferenceEquals(selectedObject, expected) || AgentAssemblySnapshot.SameIdentity(extension,
                        AgentAssemblySnapshot.Token(extension, selectedObject), AgentAssemblySnapshot.Token(extension, expected)));
            }

            Component2 Resolve(AssemblyOccurrence item) =>
                AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, item.Identity, reads)
                ?? throw new IOException($"Could not rebind '{item.Name}'.");

            TurnPlane Plane(AssemblyOccurrence item, string name, int ordinal)
            {
                var occurrence = Resolve(item);
                var part = RequirePart(item, occurrence);
                var source = SourceDatum(part, item, name, "RefPlane", ordinal);
                var plane = reads.Keep(source.GetSpecificFeature2() as RefPlane)
                    ?? throw new IOException($"Native source plane '{name}' on '{item.Name}' did not return RefPlane.");
                if (reads.Keep(plane.Transform)?.ArrayData is not double[] { Length: 16 } frame ||
                    frame.Any(value => !double.IsFinite(value)))
                    throw new IOException($"Native source plane '{name}' on '{item.Name}' has no finite local frame.");

                // Use the same occurrence feature API as the original gear turn driver.
                var context = reads.Keep(occurrence.FeatureByName(source.Name));
                if (context?.GetTypeName2() != "RefPlane" || context.Name != source.Name || context.IsSuppressed())
                    throw new IOException($"The exact occurrence '{item.Name}' did not return a selectable RefPlane '{name}'.");
                var contextToken = AgentAssemblySnapshot.Token(extension, context);
                var partExtension = reads.Keep(part.Extension);
                var sourceToken = AgentAssemblySnapshot.Token(partExtension, source);
                var mapped = reads.Keep(occurrence.GetCorresponding(source));
                var mappedToken = mapped is null ? null : OptionalDatumToken(extension, mapped);
                datums[$"{item.Name}/{name}"] = JsonSerializer.SerializeToNode(new
                {
                    item.Identity, item.Configuration, ordinal, sourceToken, contextToken, mappedToken, frame,
                }, JsonSerializerOptions.Web);
                Persist();
                if (!ReferenceEquals(context, mapped) && (mappedToken is null ||
                    !AgentAssemblySnapshot.SameIdentity(extension, contextToken, mappedToken)))
                    throw new IOException($"Occurrence plane '{name}' on '{item.Name}' does not map to the exact source feature.");
                return new(name, ordinal, context, plane, contextToken, "component-plane:" + sourceToken, Vector(frame, 6).Unit());
            }

            TurnAxis Axis(AssemblyOccurrence item, string name)
            {
                var occurrence = Resolve(item);
                var part = RequirePart(item, occurrence);
                var feature = SourceDatum(part, item, name, "RefAxis");
                var axis = reads.Keep(feature.GetSpecificFeature2() as RefAxis)
                    ?? throw new IOException($"Native source axis '{name}' on '{item.Name}' did not return RefAxis.");
                var partExtension = reads.Keep(part.Extension);
                var featureToken = AgentAssemblySnapshot.Token(partExtension, feature);
                var axisToken = OptionalDatumToken(partExtension, axis);
                var coordinates = axis.GetRefAxisParams() as double[];
                datums[$"{item.Name}/{name}"] = JsonSerializer.SerializeToNode(new
                {
                    item.Identity, item.Configuration, featureToken, axisToken, coordinateBits = coordinates?.Select(value =>
                        BitConverter.DoubleToInt64Bits(value).ToString("X16", System.Globalization.CultureInfo.InvariantCulture)),
                }, JsonSerializerOptions.Web);
                Persist();
                if (coordinates is not { Length: 6 } || coordinates.Any(value => !double.IsFinite(value)))
                    throw new IOException($"Native source axis '{name}' on '{item.Name}' has no finite endpoint coordinates.");
                var origin = Vector(coordinates, 0);
                return new(origin, (Vector(coordinates, 3) - origin).Unit(), featureToken, axisToken);
            }

            Feature SourceDatum(ModelDoc2 part, AssemblyOccurrence item, string name, string kind, int? ordinal = null)
            {
                var index = 0;
                var foundIndex = 0;
                var budget = 65_536;
                Feature? found = null;
                var node = reads.Keep(part.FirstFeature());
                while (node is not null)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (--budget == 0 || node is not Feature feature)
                        throw new IOException($"The native source feature inventory for '{item.Name}' is incomplete.");
                    node = reads.Keep(feature.GetNextFeature());
                    if (feature.GetTypeName2() != kind)
                        continue;
                    index++;
                    if (feature.Name != name)
                        continue;
                    if (found is not null || feature.IsSuppressed())
                        throw new IOException($"Native source {kind} '{name}' on '{item.Name}' is duplicate or suppressed.");
                    found = feature;
                    foundIndex = index;
                }
                if (found is null || (ordinal is not null && ordinal != foundIndex))
                    throw new IOException($"Native source {kind} '{name}' on '{item.Name}' did not match expected ordinal {ordinal?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(any)"} (found {foundIndex}).");
                return found;
            }

            ModelDoc2 RequirePart(AssemblyOccurrence item, Component2 occurrence)
            {
                var copy = _copies.Single(candidate => Paths.Equals(candidate.Path, item.Path));
                var part = reads.Keep(occurrence.GetModelDoc2() as ModelDoc2);
                if (part is not PartDoc || _ui.Identify(part) != copy.Live!.Document ||
                    occurrence.ReferencedConfiguration != copy.Live.Configuration ||
                    item.Configuration != copy.Live.Configuration ||
                    reads.Keep(part.GetActiveConfiguration() as Configuration)?.Name != copy.Live.Configuration ||
                    part.GetConfigurationCount() != 1)
                    throw new IOException($"The exact single-configuration part could not be verified for '{item.Name}'.");
                return part;
            }

            void CheckGearEndpoints(AssemblyMate gear)
            {
                if (gear.Endpoints.Length != 2 || !OnAxis(pinion, pinionAxis) || !OnAxis(wheel, wheelAxis))
                    throw new IOException("The 20:60 mate does not bind the attested native gear axes.");
                bool OnAxis(AssemblyOccurrence occurrence, TurnAxis axis)
                {
                    var part = RequirePart(occurrence, Resolve(occurrence));
                    var sourceExtension = reads.Keep(part.Extension);
                    const string prefix = "component-entity:";
                    return gear.Endpoints.Any(endpoint => endpoint.Component == occurrence.Name &&
                        endpoint.PortableEntity is { } portable && portable.StartsWith(prefix, StringComparison.Ordinal) &&
                        (AgentAssemblySnapshot.SameIdentity(sourceExtension, portable[prefix.Length..], axis.FeatureToken) ||
                            axis.SpecificToken is { } specific &&
                            AgentAssemblySnapshot.SameIdentity(sourceExtension, portable[prefix.Length..], specific)));
                }
            }

            void CheckAxis(AssemblyOccurrence saved, TurnAxis axis, TurnLine expected)
            {
                var current = driven.Components.Single(item => item.Name == saved.Name);
                if (!SameLine(expected, WorldAxis(current, axis)))
                    throw new IOException($"The exact shaft axis changed while driving '{saved.Name}'.");
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or COMException or
            OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            receipt["verified"] = false;
            receipt["preserveLiveForOperator"] = _turnStarted;
            receipt["failedStage"] = stage;
            receipt["error"] = error.Message;
            if (_turnStarted)
            {
                var observed = rebuildOnly && stage == "fullDepthRebuildOnly" &&
                    stages[stage]?["nativeState"]?.GetValue<string>() == "returned" &&
                    receipt["observedRawRangeDrift"]?.GetValue<bool>() == true;
                if (rebuildOnly)
                    receipt["rebuildStudyDisposition"] = observed ? "observed-drift" : "incomplete";
                Persist();
                Log("terminal", new { disposition = observed ? "rebuild-study-observed-drift" : "retained-unverified",
                    failedStage = stage, error = error.Message });
            }
        }
        finally
        {
            journal?.Dispose();
        }
        return Summary();

        JsonObject Summary()
        {
            var summary = (JsonObject)receipt.DeepClone();
            summary.Remove("stages");
            return summary;
        }

        void RequireActive()
        {
            RequireHold(holding, cancel);
            RequireFiles();
            RequireTurnBackups();
            RequireInventory(app, Loaded());
            if (_ui.Active(app) != parent.Live!.Document)
                throw new IOException("Scratch authority escaped: The exact populated scratch parent is no longer active.");
            RequireHold(holding, cancel);
        }

        void VerifyDiskObservation()
        {
            if (_observer is null || _publishedObserver is null)
                throw new IOException("The continuous protected turn file observers are unavailable.");
            var findings = _observer.Verify(cancel).Concat(_publishedObserver.Verify(cancel)).ToArray();
            if (findings.Length != 0)
                throw new IOException("The turn write observation found changes: " + JsonSerializer.Serialize(findings, JsonSerializerOptions.Web));
        }

        void Observe(string boundary, bool requireCleanParts = true)
        {
            var started = Stopwatch.GetTimestamp();
            var rows = new JsonObject();
            if (stages[boundary] is not JsonObject row)
                stages[boundary] = row = new JsonObject();
            row["parts"] = rows;
            try
            {
                _ = ReadProtectedParts(app, boundary, rows, _populatedParts, RequireActive, cancel,
                    preparing: true, verifyHealth: requireCleanParts, includeExact: true,
                    recordRange: (path, range) => Log("range", new { boundary, path, document = rows[path]!["document"],
                        configuration = rows[path]!["configuration"], range }),
                    recordPart: (path, part) => Log("part", new { boundary, path, part }),
                    requireRawRangeEquality: rebuildOnly);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException or OperationCanceledException)
            {
                Log("partBoundaryFailed", new { boundary, error = error.Message });
                throw;
            }
            finally
            {
                if (HasObservedRawDrift(rows))
                    receipt["observedRawRangeDrift"] = true;
                Log("partBoundary", new { boundary, rows });
            }
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed > slowestObservation)
                slowestObservation = elapsed;
            observedBoundaries++;
        }

        void Native(string boundary, Action mutate, bool requireCleanParts = true)
        {
            stage = boundary;
            Observe(boundary + "Before");
            var observationsLeft = observationCount - observedBoundaries;
            var millisecondsPerObservation = Math.Max(1000, 1.5 * slowestObservation.TotalMilliseconds);
            var minimumRemaining = TimeSpan.FromMilliseconds(observationsLeft * millisecondsPerObservation + 15_000);
            var holdBudget = remaining();
            Log("timingReserve", new { boundary, observationsLeft, remainingMs = holdBudget.TotalMilliseconds,
                minimumMs = minimumRemaining.TotalMilliseconds, slowestObservationMs = slowestObservation.TotalMilliseconds });
            RequireMutationTime();
            stages[boundary] = new JsonObject { ["nativeState"] = "pending" };
            Log("mutationPending", new { boundary });
            RequireActive();
            try
            {
                mutate();
                stages[boundary]!["nativeState"] = "returned";
                Log("mutationReturned", new { boundary });
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or COMException)
            {
                stages[boundary]!["nativeState"] = "failed";
                stages[boundary]!["nativeError"] = error.Message;
                Log("mutationFailed", new { boundary, error = error.Message });
                throw;
            }
            finally { Observe(boundary, requireCleanParts); }
        }

        void RequireNativeMutation()
        {
            VerifyDiskObservation();
            RequireMutationTime();
        }

        void RequireMutationTime()
        {
            RequireHold(holding, cancel);
            var minimumMs = (observationCount - observedBoundaries) *
                Math.Max(1000, 1.5 * slowestObservation.TotalMilliseconds) + 15_000;
            if (remaining().TotalMilliseconds < minimumMs)
            {
                receipt["turnTimingAdmission"] = observedBoundaries == 2 ? "refused-before-first-native-mutation" :
                    "stopped-before-next-native-mutation";
                throw new IOException("The remaining verified input-hold window cannot cover protected observation and restoration.");
            }
            RequireHold(holding, cancel);
        }

        void RecordGraph(string boundary, AgentAssemblySnapshot graph)
        {
            stages[boundary]!["assembly"] = JsonSerializer.SerializeToNode(graph, JsonSerializerOptions.Web);
            Log("assembly", new { boundary, graph });
        }

        void Persist()
        {
            var header = (JsonObject)receipt.DeepClone();
            header.Remove("stages");
            Log("status", header);
        }

        void Log<T>(string kind, T data)
        {
            output.RequireCurrent();
            var stream = journal ?? throw new IOException("The append-only receipt is unavailable.");
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(new { kind, data }, JsonSerializerOptions.Web));
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: true);
        }
    }

    private sealed record TurnPlane(string Name, int Ordinal, Feature Context, RefPlane SourcePlane, string ContextToken,
        string Portable, TurnVector Normal);
    private sealed record TurnLine(TurnVector Origin, TurnVector Direction);
    private sealed record TurnAxis(TurnVector Origin, TurnVector Direction, string FeatureToken, string? SpecificToken);

    private static string? OptionalDatumToken(ModelDocExtension extension, object datum) =>
        extension.GetPersistReference3(datum) is byte[] { Length: > 0 } bytes ? Convert.ToBase64String(bytes) : null;

    private readonly record struct TurnVector(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(Dot(this, this));
        public TurnVector Unit() => double.IsFinite(Length) && Length > 1e-12 ? this * (1 / Length) :
            throw new IOException("A native datum direction is non-finite or degenerate.");
        public static TurnVector operator +(TurnVector a, TurnVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static TurnVector operator -(TurnVector a, TurnVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static TurnVector operator *(TurnVector a, double b) => new(a.X * b, a.Y * b, a.Z * b);
    }

    private static double Dot(TurnVector a, TurnVector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static TurnVector Cross(TurnVector a, TurnVector b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static TurnVector Vector(double[] frame, int index) => new(frame[index], frame[index + 1], frame[index + 2]);
    private static TurnVector TransformDirection(double[] frame, TurnVector local) =>
        Vector(frame, 0) * local.X + Vector(frame, 3) * local.Y + Vector(frame, 6) * local.Z;
    private static double[] Frame(AssemblyOccurrence item) =>
        item.Transform ?? throw new IOException($"Occurrence '{item.Name}' has no measured transform.");
    private static TurnLine WorldAxis(AssemblyOccurrence item, TurnAxis axis) =>
        new(TransformDirection(Frame(item), axis.Origin) + Vector(Frame(item), 9),
            TransformDirection(Frame(item), axis.Direction).Unit());
    private static bool SameLine(TurnLine a, TurnLine b) =>
        Near(Dot(a.Direction, b.Direction), 1) && Cross(a.Origin - b.Origin, b.Direction).Length <= TurnTolerance;
    private static bool Near(double actual, double expected) => Math.Abs(actual - expected) <= TurnTolerance;
    private static AssemblyOccurrence Gear(AgentAssemblySnapshot snapshot, string leaf) =>
        snapshot.Components.Single(item => Paths.Equals(Path.GetFileName(item.Path), leaf));
    private static double SignedTurn(AssemblyOccurrence original, AgentAssemblySnapshot actual, TurnVector axis)
    {
        var start = Vector(Frame(original), 0);
        var end = Vector(Frame(actual.Components.Single(item => item.Name == original.Name)), 0);
        return Math.Atan2(Dot(axis, Cross(start, end)), Dot(start, end));
    }

    private static AssemblyOccurrence Rotated(AssemblyOccurrence original, double radians)
    {
        var expected = Frame(original).ToArray();
        var cosine = Math.Cos(radians);
        var sine = Math.Sin(radians);
        for (int i = 0; i < 9; i += 3)
        {
            (expected[i], expected[i + 1]) = (cosine * expected[i] - sine * expected[i + 1],
                sine * expected[i] + cosine * expected[i + 1]);
        }
        return original with { Transform = expected };
    }
}
#endif
