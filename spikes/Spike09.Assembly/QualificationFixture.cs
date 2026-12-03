using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal static partial class QualificationFixture
{
    private static readonly string[] PartNames = ["Anchor.SLDPRT", "Drive.SLDPRT", "Follower.SLDPRT"];

    private const string FollowerOccurrence = "Follower-1";
    private const string DirtyMarker = "X3QualificationUnsavedChild";

    private sealed record StageWitness(string Target, int Stamp, bool Dirty, string[] Features, int? RunningCommand = null);

    private sealed class StagingOwnership
    {
        internal bool BeganFromEmpty { get; set; }
        internal string? Source { get; set; }
        internal string? SourceHash { get; set; }
        internal OccurrenceWitness? Occurrence { get; set; }
    }

    internal static async Task Run(SwSession session, JsonLog log, string request, string fixtureState, string runFolder,
        bool generate, bool diagnoseMates, (int Pid, long StartTicks)? allowedExisting, string camMode, CancellationToken cancel)
    {
        string target = Path.GetFullPath(request);
        var match = FixturePath().Match(target);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var fixtureYear) || fixtureYear != (int)session.Version)
            throw new InvalidOperationException("The owned qualification assembly must be in its dedicated disposable directory.");
        var folder = Path.GetDirectoryName(target)!;
        var parts = PartNames
            .Select(name => Path.Combine(folder, name)).ToArray();
        var family = parts.Append(target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fixtureState == "virtual-saved" && !generate)
            throw new InvalidOperationException("A saved embedded fixture must generate its own previously absent native family.");
        var cam = await CamQualification.Prepare(session, log, camMode, cancel);
        if (generate)
        {
            var parent = Path.GetDirectoryName(folder)!;
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 || Directory.Exists(folder) || File.Exists(folder))
                throw new IOException("The qualification family must be generated at a new directory under the ordinary spikes root.");
            var reserved = Path.Combine(parent, ".x3-generation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(reserved);
            Directory.Move(reserved, folder); // Atomically reserve a previously absent destination directory.
            foreach (var path in family) OwnDocuments.ClaimFile(path);
            var builder = new Experiment(session, log, folder);
            await builder.GenerateQualificationFamily().WaitAsync(TimeSpan.FromMinutes(2), cancel);
            await session.Run(builder.CloseFixtures).WaitAsync(TimeSpan.FromSeconds(30), cancel);
            log.Event("qualificationFixture.generated", new { session.Pid, target, parts });
        }
        foreach (var path in family.Prepend(folder).Prepend(Path.GetDirectoryName(folder)!))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"A disposable qualification path is a reparse point: '{path}'.");
        if (!family.SetEquals(Directory.EnumerateFiles(folder)))
            throw new InvalidOperationException("The qualification directory must contain exactly the four designated native files.");
        var hashes = family.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);

        // These are the exact external disposable files this trial owns, not the directory at large.
        foreach (var path in family)
            OwnDocuments.ClaimFile(path);
        var staging = new StagingOwnership();
        var stage = session.Run(app =>
        {
            var before = Snap.Of(app);
            if (!before.Readable || before.Pid != session.Pid || before.Documents.Count != 0)
                throw new InvalidOperationException("Qualification must start in the empty, owned SolidWorks process.");
            staging.BeganFromEmpty = true;
            using var com = new ComScope();
            foreach (string part in parts)
                RequireDependencies(app, part, []);
            RequireDependencies(app, target, parts);
            foreach (string part in parts)
                CheckWritableOpen(Docs.Open(app, part, swOpenDocOptions_e.swOpenDocOptions_Silent));
            RequireDependencies(app, target, parts);
            var opened = Docs.Open(app, target, swOpenDocOptions_e.swOpenDocOptions_Silent);
            CheckWritableOpen(opened);
            var model = com.Add(Docs.Find(app, target)) ?? throw new InvalidOperationException("The qualification assembly is unavailable.");
            if (model is not AssemblyDoc assembly || model.GetSaveFlag() || !model.Visible || model.IsOpenedReadOnly())
                throw new InvalidOperationException("The qualification assembly did not open as a clean writable native model.");
            var occurrences = assembly.GetComponents(false) as object[] ??
                throw new InvalidOperationException("The qualification occurrence inventory is unreadable.");
            var referenced = occurrences.Select(item => com.Add((Component2)item).GetPathName()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!referenced.SetEquals(parts))
                throw new InvalidOperationException("The copied assembly did not resolve exactly the three local disposable part paths.");
            if (diagnoseMates)
                QualificationMateDiagnostics.Log(app, model, log);
            var after = Snap.Of(app);
            if (!after.Readable || !family.SetEquals(after.Documents.Select(document => document.Path)) ||
                after.Documents.Any(document => document.Dirty != false))
                throw new InvalidOperationException("The opened qualification document set does not match the disposable files.");
            var occurrence = StageOccurrence(app, model, assembly, session, fixtureState, runFolder, family, staging, com);
            StageWitness? witness = fixtureState switch
            {
                "busy" => EnterBusy(app, model, assembly, com),
                "unprotected" => DirtyChild(app, model, assembly, com),
                "clean" or "suppressed" or "lightweight" or "virtual" or "virtual-saved" => null,
                _ => throw new InvalidOperationException("Unknown qualification fixture stage."),
            };
            var staged = Snap.Of(app);
            if (!staged.Readable || !HasExactStagedFamily(staged.Documents, family, occurrence))
                throw new InvalidOperationException("Staging changed the exact disposable document inventory.");
            return (Inventory: staged.Documents, Witness: witness, Occurrence: occurrence);
        });
        (IReadOnlyList<DocState> Inventory, StageWitness? Witness, OccurrenceWitness? Occurrence) ready;
        try
        {
            ready = await stage.WaitAsync(TimeSpan.FromMinutes(2), cancel);
            if (fixtureState == "virtual-saved")
            {
                var initial = ready.Occurrence ?? throw new InvalidOperationException("The embedded draft has no staged identity.");
                var saved = await session.Run(app => SaveEmbeddedFixture(app, session, target, parts, family, hashes, staging, initial, log))
                    .WaitAsync(TimeSpan.FromSeconds(60), cancel);
                ready = await session.Run(app => ReopenSavedEmbeddedFixture(app, session, target, parts, family, hashes, staging, saved, log))
                    .WaitAsync(TimeSpan.FromSeconds(60), cancel);
            }
        }
        catch (Exception stagingError) when (staging.BeganFromEmpty && stage.IsCompleted &&
            stagingError is IOException or InvalidOperationException or COMException)
        {
            try
            {
                await session.Run(app =>
                {
                    var fingerprint = new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase);
                    if (staging.Source is { } source && staging.SourceHash is { } sourceHash)
                        fingerprint.Add(source, sourceHash);
                    RequireFixtureHashes(fingerprint);
                    var snapshot = Snap.Of(app);
                    var owned = fingerprint.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (!snapshot.Readable || snapshot.Pid != session.Pid ||
                        !HasOnlyStagedFamily(snapshot.Documents, owned, staging.Occurrence))
                        throw new InvalidOperationException("An open staging document has uncertain ownership.");
                    using var com = new ComScope();
                    if (staging.Occurrence is { Virtual: true } virtualOccurrence)
                        CloseOccurrenceFamily(app, target, parts, owned, virtualOccurrence, com);
                    else
                        CloseFamily(app, target, [.. parts, .. fingerprint.Keys.Except(family, StringComparer.OrdinalIgnoreCase)], owned);
                    RequireFixtureHashes(fingerprint);
                    log.Event("qualificationFixture.failedStageDiscarded", new { session.Pid, documentCount = 0, hashes = fingerprint });
                }).WaitAsync(TimeSpan.FromSeconds(45), CancellationToken.None);
            }
            catch (Exception discardError) when (discardError is IOException or InvalidOperationException or COMException or TimeoutException)
            {
                log.Event("qualificationFixture.failedStageNotDiscarded", new { session.Pid, error = discardError.Message });
            }
            throw;
        }

        if (staging.Source is { } extraPath && staging.SourceHash is { } extraHash)
            hashes.Add(extraPath, extraHash);

        string release = Path.Combine(runFolder, "release-fixture");
        log.Event("qualificationFixture.ready", new { session.Pid, session.Revision, target, parts, inventory = ready.Inventory, release, hashes,
            fixtureState, witness = ready.Witness, occurrence = ready.Occurrence, cam,
            preExisting = allowedExisting is { } priorInstance ? new { priorInstance.Pid, startTimeUtcTicks = priorInstance.StartTicks } : null,
            utcStartTicks = OwnedInstances.Require(session.Pid).StartTimeUtcTicks });
        var deadline = DateTime.UtcNow.AddMinutes(35);
        while (!File.Exists(release) && DateTime.UtcNow < deadline)
            await Task.Delay(400, cancel);
        if (!File.Exists(release))
            throw new TimeoutException("No release request arrived for the owned qualification fixture.");

        var changes = hashes.Where(pair => Hash(pair.Key) != pair.Value).Select(pair => pair.Key).ToArray();
        var final = await session.Run(app => Snap.Of(app)).WaitAsync(TimeSpan.FromSeconds(20), cancel);
        if (!final.Readable || !HasOnlyStagedFamily(final.Documents, family, ready.Occurrence))
            throw new InvalidOperationException("The owned qualification inventory became unreadable or contains an unknown document.");
        log.Event("qualificationFixture.finished", new { changedSavedFiles = changes, documents = final.Documents });
        var finalWitness = await session.Run(app =>
        {
            using var com = new ComScope();
            StageWitness? witness = fixtureState switch
            {
                "busy" => LeaveBusy(app, target, com),
                "unprotected" => ChildWitness(app, target, com),
                _ => null,
            };
            var finalOccurrence = ready.Occurrence is { } stagedOccurrence
                ? CloseOccurrenceFamily(app, target, parts, family, stagedOccurrence, com)
                : null;
            if (ready.Occurrence is null)
                CloseFamily(app, target, parts, family);
            return (Stage: witness, Occurrence: finalOccurrence);
        }).WaitAsync(TimeSpan.FromSeconds(45), cancel);
        CamQualification.Verify(cam);
        if (cam is not null)
        {
            if (Win32Windows.TopLevelOf(session.Pid, visibleOnly: true).Any(window =>
                    window.Title == "SOLIDWORKS CAM Warning"))
                throw new InvalidOperationException("A CAM data-loss warning appeared; the harness never answers it.");
            log.Event("qualificationFixture.camBeforeExit", new { witness = cam });
        }
        var afterDiscard = hashes.ToDictionary(pair => pair.Key, pair => Hash(pair.Key), StringComparer.OrdinalIgnoreCase);
        var changedAfterDiscard = hashes.Where(pair => afterDiscard[pair.Key] != pair.Value).Select(pair => pair.Key).ToArray();
        log.Event("qualificationFixture.discarded", new { session.Pid, documentCount = 0,
            hashes = afterDiscard, changedSavedFiles = changedAfterDiscard });
        log.Event("qualificationFixture.stageWitness", new { fixtureState, before = ready.Witness, after = finalWitness.Stage,
            occurrenceBefore = ready.Occurrence, occurrenceAfter = finalWitness.Occurrence });
        if (ready.Witness is { } prior && (finalWitness.Stage is not { } last ||
            prior.Target != last.Target || prior.Stamp != last.Stamp || prior.Dirty != last.Dirty ||
            prior.RunningCommand != last.RunningCommand ||
            !prior.Features.SequenceEqual(last.Features, StringComparer.Ordinal)))
            throw new InvalidOperationException("The disposable qualification stage changed during the installed checks.");
        if (changes.Length != 0 || changedAfterDiscard.Length != 0)
            throw new InvalidOperationException("The qualification or teardown changed saved fixture bytes.");

        static void CheckWritableOpen(OpenResult result)
        {
            if (!result.Ok || result.Errors != 0 || result.ReadOnly != false)
                throw new IOException($"Could not open the exact disposable file: {result}.");
        }
    }

    private static void RequireDependencies(ISldWorks app, string path, string[] expected)
    {
        var workingDirectory = app.GetCurrentWorkingDirectory();
        bool restored;
        try
        {
            foreach (bool search in new[] { false, true })
            {
                var raw = app.GetDocumentDependencies2(path, true, search, false);
                if (raw is null && expected.Length == 0)
                    continue;
                if (raw is not object[] rows || rows.Length % 2 != 0 ||
                    rows.Any(row => row is not string { Length: > 0 }))
                    throw new IOException($"The native dependency inventory for '{path}' is unreadable (search={search}).");
                var paths = rows.Cast<string>().Where((_, index) => index % 2 == 1).ToArray();
                if (paths.Any(item => !Path.IsPathFullyQualified(item)) ||
                    !expected.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(paths.Select(Path.GetFullPath)))
                    throw new IOException($"'{path}' references paths outside the disposable family (search={search}): {string.Join(", ", paths)}.");
            }
        }
        finally
        {
            restored = app.GetCurrentWorkingDirectory() == workingDirectory || app.SetCurrentWorkingDirectory(workingDirectory);
        }
        if (!restored)
            throw new IOException("SolidWorks could not restore its working directory after the dependency probe.");
    }

    private static StageWitness EnterBusy(ISldWorks app, ModelDoc2 model, AssemblyDoc assembly, ComScope com)
    {
        Activate(app, model, com);
        var follower = com.Add(assembly.GetComponentByName(FollowerOccurrence)) ??
            throw new InvalidOperationException("Missing editable fixture occurrence.");
        model.ClearSelection2(true);
        if (!follower.Select4(false, null, false))
            throw new InvalidOperationException("Could not select the exact disposable occurrence.");
        int info = 0;
        int status = assembly.EditPart2(true, false, ref info);
        model.ClearSelection2(true);
        var witness = BusyWitness(app, model, assembly, com);
        if (witness.Target != FollowerOccurrence)
        {
            assembly.EditAssembly();
            throw new InvalidOperationException($"Could not verify in-context edit ({status}/{info}).");
        }
        return witness;
    }

    private static StageWitness LeaveBusy(ISldWorks app, string target, ComScope com)
    {
        var model = com.Add(Docs.Find(app, target)) ??
            throw new InvalidOperationException("The in-context fixture assembly is unavailable.");
        var assembly = (AssemblyDoc)model;
        var witness = BusyWitness(app, model, assembly, com);
        if (witness.Target.Length > 0)
            assembly.EditAssembly();
        return witness;
    }

    private static StageWitness BusyWitness(ISldWorks app, ModelDoc2 model, AssemblyDoc assembly, ComScope com)
    {
        var editing = com.Add(assembly.GetEditTargetComponent());
        app.GetRunningCommandInfo(out int command, out _, out _);
        return new(!model.IsEditingSelf() ? editing?.Name2 ?? "" : "", model.GetUpdateStamp(), model.GetSaveFlag(),
            FeatureWitness(model), command);
    }

    private static StageWitness DirtyChild(ISldWorks app, ModelDoc2 model, AssemblyDoc assembly, ComScope com)
    {
        var child = Follower(assembly, com);
        Activate(app, child, com);
        string marker = ModelEdits.AddSketch(child, 27, 31, 10);
        if (!ModelEdits.Rename(child, marker, DirtyMarker))
            throw new InvalidOperationException("Could not name the unsaved child sketch.");
        Activate(app, model, com);
        if (!child.GetSaveFlag() ||
            !ModelReads.Tree(child).Any(feature => feature.Name == DirtyMarker && feature.Type == "ProfileFeature"))
            throw new InvalidOperationException("Staging did not leave the dirty child sketch in the pinned assembly.");
        return new(child.GetPathName(), child.GetUpdateStamp(), child.GetSaveFlag(), FeatureWitness(child));
    }

    private static StageWitness ChildWitness(ISldWorks app, string target, ComScope com)
    {
        var model = com.Add(Docs.Find(app, target)) ??
            throw new InvalidOperationException("The dirty-child fixture assembly is unavailable.");
        var child = Follower((AssemblyDoc)model, com);
        return new(child.GetPathName(), child.GetUpdateStamp(), child.GetSaveFlag(), FeatureWitness(child));
    }

    private static ModelDoc2 Follower(AssemblyDoc assembly, ComScope com)
    {
        var occurrence = com.Add(assembly.GetComponentByName(FollowerOccurrence));
        return com.Add(occurrence?.GetModelDoc2() as ModelDoc2) ??
            throw new InvalidOperationException("The disposable follower component is unresolved.");
    }

    private static string[] FeatureWitness(ModelDoc2 model) =>
        ModelReads.Tree(model).Select(feature => $"{feature.Type}:{feature.Name}").ToArray();

    private static void Activate(ISldWorks app, ModelDoc2 model, ComScope com)
    {
        int errors = 0;
        var active = com.Add(app.ActivateDoc3(model.GetTitle(), false,
            (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors));
        if (active is not ModelDoc2 current || current.GetPathName() != model.GetPathName())
            throw new InvalidOperationException($"Could not activate the exact disposable model ({errors}).");
    }

    private static void CloseFamily(ISldWorks app, string target, string[] parts, HashSet<string> family)
    {
        foreach (var path in parts.Prepend(target))
        {
            var before = Snap.Of(app);
            if (!before.Readable || !family.IsSupersetOf(before.Documents.Select(document => document.Path)))
                throw new InvalidOperationException("The qualification inventory changed during teardown.");
            if (before.Documents.SingleOrDefault(doc => string.Equals(doc.Path, path, StringComparison.OrdinalIgnoreCase)) is not { } owned)
                continue;
            if (before.Documents.Any(doc => doc != owned && string.Equals(doc.Title, owned.Title, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The disposable close title is ambiguous.");
            app.QuitDoc(owned.Title);
            var after = Snap.Of(app);
            if (!after.Readable || after.Documents.Any(doc => string.Equals(doc.Path, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("SolidWorks did not discard the designated qualification document.");
        }
        var empty = Snap.Of(app);
        if (!empty.Readable || empty.Documents.Count != 0)
            throw new InvalidOperationException("The exact owned qualification process did not reach an empty inventory.");
    }

    private static void RequireFixtureHashes(Dictionary<string, string> hashes)
    {
        foreach (var (path, digest) in hashes)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(Path.GetDirectoryName(path)!) & FileAttributes.ReparsePoint) != 0 ||
                !StringComparer.OrdinalIgnoreCase.Equals(Hash(path), digest))
                throw new InvalidOperationException($"The fixture no longer matches its original native bytes: '{path}'.");
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [GeneratedRegex(@"^C:\\SwAgentSpikes\\x3-live-assembly-(2024|2026)-[a-f0-9]{12}\\Drive\.SLDASM$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FixturePath();
}
