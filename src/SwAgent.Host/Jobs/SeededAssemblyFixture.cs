#if DEBUG
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Stages a saved empty assembly and declared standalone U2 parts in an isolated test generation.</summary>
internal sealed partial class SeededAssemblyFixture : IDisposable
{
    internal const string PrepareAction = "prepareSeededAssembly";
    internal const string CloseAction = "closeSeededAssembly";
    internal const string ObserveFrameAction = "observeSeededAssemblyFrame";

    private static readonly StringComparer Paths = PathIdentity.Comparer;
    private static SeededAssemblyFixture? _prepared;

    private readonly Authority _authority;
    private readonly string _revision;
    private readonly UiDocumentScope _ui = new();
    private readonly List<Seed> _seeds = [];
    private readonly List<Copy> _copies = [];
    private OutputDirectory? _scratch;
    private FileWriteObservation? _observer;
    private FileWriteObservation? _publishedObserver;
    private ClosedStepAct.SessionState? _session;
    private string? _blankFingerprint;
    private string? _parentFingerprint;
    private Copy? _retainedBlank;
    private JsonObject? _population;

    internal sealed record Authority(string Instance, FixtureGeneration Generation, Guid Lease);
    private sealed record Source(string Path, string Leaf, string Sha256);
    private sealed record Seed(OutputDirectory Directory, Source Source, OutputDirectory.OutputFile File);
    private sealed record Copy(string Path, FileFingerprint Fingerprint, SafeFileHandle Pin)
    {
        internal LiveModel? Live { get; set; }
        internal OpenStatus? NativeOpen { get; set; }
    }

    private sealed record OpenStatus(int Errors, int Warnings);
    private sealed record LiveModel(UiDocument Document, string Configuration, int UpdateStamp, bool Visible, bool ReadOnly);

    private SeededAssemblyFixture(Authority authority, string revision)
    {
        _authority = authority;
        _revision = revision;
    }

    internal static Authority RequireAuthority(ISldWorks app, string instance, JsonElement args)
    {
        var turn = Regex.IsMatch(instance, @"\Ae3seededturn[a-f0-9]{14}\z");
        var populated = turn || Regex.IsMatch(instance, @"\Ae3populatedasm[a-f0-9]{14}\z");
        var action = args.GetProperty("action").GetString();
        if (!(populated || Regex.IsMatch(instance, @"\Ae3seededassembly[a-f0-9]{14}\z")) ||
            (action is not (CloseAction or ObserveFrameAction) && action != (populated ? PreparePopulatedAction : PrepareAction) &&
                !(turn && action is (TurnAction or RebuildStudyAction)) &&
                !(populated && !turn && action is (PrepareSplineEditAction or VerifySplineEditAction))) ||
            args.EnumerateObject().Count() != 4 ||
            !Guid.TryParseExact(args.GetProperty("lease").GetString(), "N", out var lease) || lease == Guid.Empty)
            throw new IOException("The seeded assembly action requires its matching dedicated fixture instance.");
        var configured = new FixtureGeneration(args.GetProperty("pid").GetInt32(),
            DateTimeOffset.ParseExact(args.GetProperty("started").GetString()!, "O", CultureInfo.InvariantCulture));
        var running = FixtureGeneration.Read(app);
        if (configured != running)
            throw new IOException("The seeded fixture requires the exact private generation.");
        return new(instance, running, lease);
    }

    internal static JsonObject Run(ISldWorks app, Authority authority, string action,
        Func<bool> holding, Func<TimeSpan> remaining, CancellationToken cancel)
    {
        RequireHold(holding, cancel);
        return action switch
        {
            PrepareAction => Prepare(app, authority, holding, cancel),
            PreparePopulatedAction => PreparePopulated(app, authority, holding, cancel),
            PrepareSplineEditAction => PreparePopulated(app, authority, holding, cancel, includeGearMate: false),
            VerifySplineEditAction => VerifySplineEdit(app, authority, holding, cancel),
            TurnAction or RebuildStudyAction => Turn(app, authority, holding, remaining, action == RebuildStudyAction, cancel),
            CloseAction => Close(app, authority, holding, cancel),
            ObserveFrameAction => ObserveFrame(app, authority, holding, cancel),
            _ => throw new IOException("Unknown seeded assembly fixture action."),
        };
    }

    private static JsonObject ObserveFrame(ISldWorks app, Authority authority, Func<bool> holding, CancellationToken cancel)
    {
        if (_prepared is { } fixture && fixture._authority != authority)
            throw new IOException("The seeded fixture frame observation belongs to another runner.");
        var frame = LiveStepInputHold.ReadFrame(app);
        RequireHold(holding, cancel);
        if (frame == 0 || frame != LiveStepInputHold.ReadFrame(app))
            throw new IOException("SolidWorks did not report a stable interaction frame during the held observation.");
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        return new JsonObject
        {
            ["cadPid"] = authority.Generation.Pid,
            ["cadStartTicks"] = authority.Generation.Started.UtcTicks.ToString(CultureInfo.InvariantCulture),
            ["frame"] = frame.ToInt64().ToString(CultureInfo.InvariantCulture),
            ["workerPid"] = worker.Id,
            ["workerStartTicks"] = worker.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
            ["instance"] = authority.Instance,
        };
    }

    private static JsonObject PreparePopulated(ISldWorks app, Authority authority, Func<bool> holding,
        CancellationToken cancel, bool includeGearMate = true)
    {
        var path = Path.Combine(@"C:\SwAgentSpikes", authority.Instance, "evidence");
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        var generation = JsonSerializer.SerializeToNode(new
        {
            authority.Instance,
            CadPid = authority.Generation.Pid,
            CadStartTicks = authority.Generation.Started.UtcTicks.ToString(CultureInfo.InvariantCulture),
            WorkerPid = worker.Id,
            WorkerStartTicks = worker.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
        }, JsonSerializerOptions.Web)!.AsObject();
        var progressPath = Path.Combine(path, PopulationProgress.Leaf);
        var action = includeGearMate ? PreparePopulatedAction : PrepareSplineEditAction;
        try
        {
            using var directory = OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
            using var progress = new PopulationProgress(progressPath);
            progress.Record(action, "authority", generation);
            progress.Record(action, "started");
            var result = Prepare(app, authority, holding, cancel, progress, includeGearMate);
            if (result["verified"]?.GetValue<bool>() == true)
                return result;
            return DescribeRetained(result);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            return DescribeRetained(RetainedPopulation(error, action));
        }

        JsonObject DescribeRetained(JsonObject retained)
        {
            retained["generation"] = generation;
            retained["populationProgressPath"] = progressPath;
            return retained;
        }
    }

    private static JsonObject Prepare(ISldWorks app, Authority authority, Func<bool> holding,
        CancellationToken cancel, PopulationProgress? progress = null, bool includeGearMate = true)
    {
        if (_prepared is not null)
            throw new IOException("The private worker already has a seeded fixture.");
        var fixture = new SeededAssemblyFixture(authority, app.RevisionNumber());
        try
        {
            fixture.RequireInventory(app, []);
            if (progress is null)
                fixture.StageCopies(app, authority.Instance, holding, cancel);
            else
                progress.Run("stageScratchCopies", () => fixture.StageCopies(app, authority.Instance, holding, cancel, progress));
            if (progress is not null && fixture.IsTurnFixture)
                fixture.PrepareClosedTurnChildBackups(app, holding, progress, cancel);
            fixture.OpenCopies(app, holding, progress, cancel);
            if (progress is not null && fixture.Populate(app, holding, progress, includeGearMate, cancel) is { } failure)
                return failure;
            fixture._session = ClosedStepAct.CaptureSession(app, fixture._ui, cancel);
            if (fixture._observer is null)
            {
                fixture._observer = FileWriteObservation.Arm(fixture._copies.Select(copy => copy.Path), cancel);
                fixture._observer.CaptureBaseline(cancel);
            }
            var receipt = fixture.Report();
            if (progress is not null)
                progress.VerifyAndClose(includeGearMate ? PreparePopulatedAction : PrepareSplineEditAction, () =>
                {
                    RequireHold(holding, cancel);
                    fixture.RequireFiles();
                    fixture.RequireInventory(app, fixture.Loaded());
                    if (fixture._ui.Active(app) != fixture._copies[0].Live!.Document)
                        throw new IOException("Scratch authority escaped: The verified populated parent is no longer active.");
                });
            RequireHold(holding, cancel);
            _prepared = fixture;
            return receipt;
        }
        finally
        {
            if (_prepared != fixture)
                fixture.Dispose();
        }
    }

    private static Source[] Sources(string revision)
    {
        const string sp5Run = @"C:\SwAgentSpikes\e3saveset0984c795bcbb4e-output";
        const string sp5Blank = @"C:\SwAgentBuild\spec10-2024\x3\create-8d6546a1df07\p\AppData\Local\SwAgentData-e3assemblycreate01716d2d82\backups\c_01M8YHKN8HBY6RHGX3TC4J5JVX\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f\checkpoint-67b01e3d1eaa489c91b65211a26b0e8f.sldasm";
        const string sp0Run = @"C:\SwAgentSpikes\e3saveset1c48444cab9442-output";
        const string sp0Blank = @"C:\Users\M0obo\AppData\Local\SwAgentData-e3assemblycreatea8a95fac2e\backups\c_01M8V6FE9CCGCDA6GBFN7FZZN4\checkpoint-e19c97a809d74e9aa7e077277a1e5f64\checkpoint-e19c97a809d74e9aa7e077277a1e5f64.sldasm";
        return revision switch
        {
            // Native receipts: https://github.com/M0ooBot/SW-Agent/blob/c50f1060645313ab95bb77fbf8a07ae85292c46e/docs/spikes/10-saved-assembly-qualification.md.
            StepRevisionQualification.SolidWorks2024Sp5 =>
            [
                new(sp5Blank, "U2Drive.sldasm", "63615E2030DFFAA6F800F41998E32F8D002529BFF804AF1235D7FC2D22B6584A"),
                Part(sp5Run, "Layout.sldprt", "BCC5C4AB83F7C4AF5E85C6CF14AACA8AC9DCC4AFD2A87CCCA83F9875A0CA281D"),
                Part(sp5Run, "P.sldprt", "0E20866A0E1D941C28BBD7506D71E2D08AA02B32708716F5C02B007E4E685B0F"),
                Part(sp5Run, "W.sldprt", "B8F096B7B53AD999C64112943D457EFECE86D226517C04BA9AE00E646DB1EA2C"),
            ],
            StepRevisionQualification.SolidWorks2026Sp0 =>
            [
                new(sp0Blank, "U2Drive.sldasm", "36FE85F17792BA0895010D67966DAAADC366EF10FE09B9DCCEF308F0E6505F52"),
                Part(sp0Run, "Layout.sldprt", "04F92507D8C1703B05C9DBA1625579B48F11EA14F1A001092E18AE3E1E43FE24"),
                Part(sp0Run, "P.sldprt", "78BE9DB59C59C049961D416839DF13CC5619E4B67FA1FEA67F2FEE46BF0D9E08"),
                Part(sp0Run, "W.sldprt", "9920002B25D1C1D6270CF139189A00198E58D89A19172A6728EC85F808490262"),
            ],
            _ => throw new IOException("No verified empty assembly and Session A sources are pinned for this revision."),
        };

        static Source Part(string directory, string leaf, string digest) => new(Path.Combine(directory, leaf), leaf, digest);
    }

    private void StageCopies(ISldWorks app, string instance, Func<bool> holding, CancellationToken cancel,
        PopulationProgress? progress = null)
    {
        var identities = new HashSet<FileObjectIdentity>();
        foreach (var source in Sources(_revision))
        {
            RequireHold(holding, cancel);
            var canonical = WritePreflight.ResolveDeclaredPath(source.Path, "Verified seeded fixture source");
            if (!Paths.Equals(source.Path, canonical))
                throw new IOException("A seeded fixture source did not resolve to its exact path.");
            var folder = Path.GetDirectoryName(canonical)!;
            var directory = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
            OutputDirectory.OutputFile file;
            try { file = directory.OpenForBackup(Path.GetFileName(canonical), 32 * 1024 * 1024); }
            catch { directory.Dispose(); throw; }
            _seeds.Add(new(directory, source, file));
            if (file.State.Sha256 != source.Sha256 || !identities.Add(file.State.Identity))
                throw new IOException($"Seed '{source.Leaf}' did not match the pinned original bytes or aliases another seed.");
        }

        RequireReferencesEmpty(app, _seeds.Select(seed => seed.Source.Path), holding, progress, cancel);
        RequireInventory(app, []);
        RequireFiles();

        var root = WritePreflight.ResolveDeclaredPath(@"C:\SwAgentSpikes", "Disposable fixture root");
        using var parent = OutputDirectory.Pin(root, FileObjectIdentity.ReadDirectory(root));
        _scratch = parent.CreateChild(instance + "-output");
        foreach (var seed in _seeds)
        {
            RequireHold(holding, cancel);
            _scratch.RequireCurrent();
            var path = Path.Combine(_scratch.Path, seed.Source.Leaf);
            seed.File.CopyBackup(path);
            var fingerprint = FileFingerprint.Read(path);
            if (!identities.Add(fingerprint.Identity) || fingerprint.Length != seed.File.State.Length ||
                fingerprint.Sha256 != seed.File.State.Sha256)
                throw new IOException($"Scratch '{seed.Source.Leaf}' did not match its independent original.");
            var pin = _scratch.PinAgainstReplacement(seed.Source.Leaf, out var pinned);
            _copies.Add(new(path, fingerprint, pin));
            if (fingerprint.Identity != pinned)
                throw new IOException($"Scratch '{seed.Source.Leaf}' changed before pinning.");
        }

        RequireReferencesEmpty(app, _copies.Select(copy => copy.Path), holding, progress, cancel);
        RequireInventory(app, []);
        RequireFiles();
    }

    private void RequireReferencesEmpty(ISldWorks app, IEnumerable<string> paths, Func<bool> holding,
        PopulationProgress? progress, CancellationToken cancel)
    {
        var workingDirectory = app.GetCurrentWorkingDirectory();
        if (progress is null)
        {
            try { VerifyReferences(); }
            finally { AgentAssemblyCreate.RestoreWorkingDirectory(app, workingDirectory); }
        }
        else
        {
            progress.Record("verifyEmptyReferences", "started", new JsonObject { ["priorWorkingDirectory"] = workingDirectory });
            VerifyReferences();
            RestoreVerifiedWorkingDirectory(workingDirectory, app.GetCurrentWorkingDirectory, app.SetCurrentWorkingDirectory, () =>
            {
                RequireInventory(app, []);
                RequireFiles();
                RequireHold(holding, cancel);
            });
        }

        void VerifyReferences()
        {
            foreach (var path in paths)
                foreach (var search in new[] { false, true })
                {
                    RequireHold(holding, cancel);
                    var rows = app.GetDocumentDependencies2(path, false, search, false);
                    if (rows is not (null or object[] { Length: 0 }))
                        throw new IOException($"Seeded fixture '{path}' has dependencies or an invalid dependency inventory (search={search}).");
                }
        }
    }

    private void OpenCopies(ISldWorks app, Func<bool> holding, PopulationProgress? progress, CancellationToken cancel)
    {
        // Open the read-only declared inputs first so the writable parent becomes active last.
        foreach (var index in new[] { 1, 2, 3, 0 })
        {
            if (progress is null)
                OpenCopy(app, index, holding, cancel);
            else
                progress.Run($"openScratchCopy/{Path.GetFileName(_copies[index].Path)}",
                    () => OpenCopy(app, index, holding, cancel, progress: progress));
        }
        using var reads = new AssemblyReads();
        var parent = reads.Keep(app.GetOpenDocumentByName(_copies[0].Path) as ModelDoc2);
        if (parent is null || AgentAssemblySnapshot.Read(parent, cancel) is not { Components.Length: 0, Mates.Length: 0 } blank)
            throw new IOException("The exact scratch parent does not contain an empty assembly.");
        _parentFingerprint = _blankFingerprint = blank.Fingerprint();
    }

    private void OpenCopy(ISldWorks app, int index, Func<bool> holding, CancellationToken cancel,
        Action<int, int, Exception?>? afterNativeOpen = null, PopulationProgress? progress = null, Action? beforeNativeOpen = null)
    {
        RequireHold(holding, cancel);
        RequireFiles();
        RequireInventory(app, Loaded());
        var copy = _copies[index];
        var assembly = index == 0;
        var type = assembly ? swDocumentTypes_e.swDocASSEMBLY : swDocumentTypes_e.swDocPART;
        var options = swOpenDocOptions_e.swOpenDocOptions_Silent | (assembly ?
            swOpenDocOptions_e.swOpenDocOptions_OverrideDefaultLoadLightweight : swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        int errors = 0, warnings = 0;
        using var reads = new AssemblyReads();
        var workingDirectory = app.GetCurrentWorkingDirectory();
        ModelDoc2? model = null;
        if (progress is null)
        {
            try { OpenNative(); }
            finally { AgentAssemblyCreate.RestoreWorkingDirectory(app, workingDirectory); }
        }
        else
        {
            progress.Record($"openNative/{Path.GetFileName(copy.Path)}", "started",
                new JsonObject { ["priorWorkingDirectory"] = workingDirectory });
            RequireFiles();
            RequireInventory(app, Loaded());
            RequireHold(holding, cancel);
            OpenNative();
        }
        if (model is null || (assembly ? model is not AssemblyDoc : model is not PartDoc) ||
            errors != 0 || warnings != 0 || !Paths.Equals(model.GetPathName(), copy.Path) ||
            model.IsOpenedReadOnly() == assembly)
            throw new IOException($"The exact scratch '{copy.Path}' did not open cleanly ({errors}/{warnings}).");
        copy.NativeOpen = new(errors, warnings);
        copy.Live = Sample(model);
        RequireInventory(app, Loaded());
        RequireFiles();
        RequireHold(holding, cancel);
        if (assembly && (copy.Live is not { Visible: true, Configuration: "Default" } || _ui.Active(app) != copy.Live.Document))
            throw new IOException("The exact scratch parent did not open as the active visible assembly.");
        if (progress is not null)
            RestoreVerifiedWorkingDirectory(workingDirectory, app.GetCurrentWorkingDirectory, app.SetCurrentWorkingDirectory, () =>
            {
                RequireFiles();
                RequireInventory(app, Loaded());
                if (assembly && _ui.Active(app) != copy.Live.Document)
                    throw new IOException("Scratch authority escaped: The opened assembly is no longer active.");
                RequireHold(holding, cancel);
            });

        void OpenNative()
        {
            beforeNativeOpen?.Invoke();
            RequireHold(holding, cancel);
            Exception? nativeError = null;
            try { model = reads.Keep(app.OpenDoc6(copy.Path, (int)type, (int)options, "", ref errors, ref warnings)); }
            catch (System.Runtime.InteropServices.COMException error) { nativeError = error; throw; }
            finally { afterNativeOpen?.Invoke(errors, warnings, nativeError); }
        }
    }

    internal static void RestoreVerifiedWorkingDirectory(string original, Func<string> read, Func<string, bool> set,
        Action requireAuthority)
    {
        requireAuthority();
        if (Paths.Equals(original, read()))
            return;
        requireAuthority();
        if (string.IsNullOrEmpty(original) || !set(original) || !Paths.Equals(original, read()))
            throw new IOException("The verified SolidWorks working directory could not be restored.");
    }

    private LiveModel Sample(ModelDoc2 model, bool allowDirty = false)
    {
        using var reads = new AssemblyReads();
        var extension = reads.Keep(model.Extension);
        var configuration = reads.Keep(model.GetActiveConfiguration() as Configuration);
        var sketch = reads.Keep(model.GetActiveSketch2());
        if (extension is null || extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
            extension.GetWhatsWrongCount() != 0 || extension.ListExternalFileReferencesCount() != 0 ||
            sketch is not null || (!allowDirty && model.GetSaveFlag()) || string.IsNullOrEmpty(configuration?.Name))
            throw new IOException($"The scratch model '{model.GetPathName()}' is not a clean rebuilt document with a configuration.");
        return new(_ui.Identify(model), configuration.Name, model.GetUpdateStamp(), model.Visible, model.IsOpenedReadOnly());
    }

    private static JsonObject Close(ISldWorks app, Authority authority, Func<bool> holding, CancellationToken cancel)
    {
        if (_prepared is not { } fixture)
            return new JsonObject { ["disposition"] = "not-staged" };
        if (fixture._authority != authority)
            throw new IOException("The seeded fixture belongs to a different private generation or runner.");
        if (fixture._turnStarted && !fixture._turnVerified)
            return new JsonObject { ["verified"] = false, ["preserveLiveForOperator"] = true };
        try
        {
            var receipt = fixture.Report();
            if (fixture._populatedParts is { } parts)
            {
                var rows = new JsonObject();
                receipt["postPublicPartMeasurements"] = rows;
                try
                {
                    _ = fixture.ReadProtectedParts(app, "afterPublicEdit", rows, parts, RequireMeasurementAuthority, cancel);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or
                    System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
                {
                    if (HasObservedRawDrift(rows))
                    {
                        receipt["preserveLiveForOperator"] = true;
                        receipt["rawRangeDriftObserved"] = true;
                    }
                    receipt["verificationFailure"] = error.Message;
                    receipt["verified"] = false;
                    return receipt;
                }
            }
            var remaining = fixture.Loaded().ToHashSet();
            fixture.RequireInventory(app, remaining);
            if (fixture._ui.Active(app) != fixture._copies[0].Live!.Document)
                throw new IOException("The verified assembly was no longer active. All scratch documents were retained.");
            ClosedStepAct.RequireSession(app, fixture._ui, fixture._session!, cancel);
            foreach (var copy in fixture._copies)
                fixture.RequireUnchanged(app, copy, cancel);
            var findings = fixture._observer!.Verify(cancel)
                .Concat(fixture._publishedObserver?.Verify(cancel) ?? []).ToArray();
            if (findings.Length != 0)
                throw new IOException("The scratch write observation did not remain clean: " + JsonSerializer.Serialize(findings, JsonSerializerOptions.Web));
            fixture._observer.Dispose();
            fixture._observer = null;
            fixture._publishedObserver?.Dispose();
            fixture._publishedObserver = null;
            foreach (var copy in fixture._copies)
            {
                RequireHold(holding, cancel);
                fixture.RequireFiles();
                fixture.RequireInventory(app, remaining);
                fixture.RequireUnchanged(app, copy, cancel);
                RequireHold(holding, cancel);
                app.QuitDoc(copy.Path);
                remaining.Remove(copy.Live!.Document);
                fixture.RequireInventory(app, remaining);
            }
            RequireHold(holding, cancel);
            receipt["closed"] = true;
            receipt["scratchWriteObservationVerified"] = true;
            fixture.RequireFiles();
            fixture._turnStarted = false;
            return receipt;
        }
        finally { Release(authority); }

        void RequireMeasurementAuthority() => fixture.RequireDiagnosticInventory(app, holding,
            candidate => candidate == fixture._copies[0].Live!.Document, cancel);
    }

    internal static void Release(Authority authority)
    {
        if (_prepared is not { } fixture || fixture._authority != authority || fixture._turnStarted)
            return;
        _prepared = null;
        fixture.Dispose();
    }

    private void RequireUnchanged(ISldWorks app, Copy copy, CancellationToken cancel)
    {
        using var reads = new AssemblyReads();
        var model = reads.Keep(app.GetOpenDocumentByName(copy.Path) as ModelDoc2);
        if (model is null || Sample(model) != copy.Live ||
            (copy == _copies[0] && AgentAssemblySnapshot.Read(model, cancel).Fingerprint() != _parentFingerprint))
            throw new IOException($"The exact scratch model '{copy.Path}' changed and was retained.");
    }

    private IEnumerable<UiDocument> Loaded() => _copies.Select(copy => copy.Live?.Document).OfType<UiDocument>();

    private void RequireInventory(ISldWorks app, IEnumerable<UiDocument> expected)
    {
        var actual = _ui.Inventory(app);
        if (!actual.ToHashSet().SetEquals(expected) || app.GetDocumentCount() != actual.Length)
            throw new IOException("Scratch authority escaped: The native open inventory differs from the exact seeded fixture inventory.");
    }

    private void RequireFiles()
    {
        _scratch?.RequireCurrent();
        foreach (var seed in _seeds)
        {
            seed.Directory.RequireCurrent();
            if (seed.Directory.Find(Path.GetFileName(seed.Source.Path)) != seed.File.State.Identity ||
                seed.File.ReadCurrentState() != seed.File.State)
                throw new IOException($"Original seed '{seed.Source.Path}' changed while leased.");
        }
        foreach (var copy in _retainedBlank is null ? _copies : _copies.Append(_retainedBlank))
            if (_scratch!.Find(Path.GetFileName(copy.Path)) != copy.Fingerprint.Identity ||
                FileFingerprint.Read(copy.Path) != copy.Fingerprint)
                throw new IOException($"The pinned scratch fixture '{copy.Path}' changed.");
    }

    private JsonObject Report()
    {
        RequireFiles();
        var json = JsonSerializerOptions.Web;
        return new JsonObject
        {
            ["verified"] = true,
            ["revision"] = _revision,
            ["assembly"] = _copies[0].Path,
            ["blankOccurrences"] = 0,
            ["blankMates"] = 0,
            ["originalClosedDependencies"] = new JsonObject { ["stored"] = new JsonArray(), ["searched"] = new JsonArray() },
            ["scratchClosedDependencies"] = new JsonObject { ["stored"] = new JsonArray(), ["searched"] = new JsonArray() },
            ["blankSnapshotSha256"] = _blankFingerprint,
            ["parentSnapshotSha256"] = _parentFingerprint,
            ["population"] = _population?.DeepClone(),
            ["declaredInputs"] = JsonSerializer.SerializeToNode(_copies.Skip(1).Select(copy => copy.Path), json),
            ["originals"] = JsonSerializer.SerializeToNode(_seeds.Select(seed => new { seed.Source.Path, seed.File.State }), json),
            ["scratch"] = JsonSerializer.SerializeToNode(_copies.Select(copy => new { copy.Path, copy.Fingerprint, copy.Live, copy.NativeOpen }), json),
        };
    }

    private static void RequireHold(Func<bool> holding, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!holding())
            throw new IOException("The exact private CAD selection or input hold was released.");
    }

    public void Dispose()
    {
        _observer?.Dispose();
        _publishedObserver?.Dispose();
        for (var index = _turnBackupPins.Count - 1; index >= 0; index--)
            _turnBackupPins[index].Dispose();
        _ui.Dispose();
        foreach (var copy in _copies)
            copy.Pin.Dispose();
        _retainedBlank?.Pin.Dispose();
        _scratch?.Dispose();
        foreach (var seed in _seeds)
        {
            seed.File.Dispose();
            seed.Directory.Dispose();
        }
    }
}
#endif
