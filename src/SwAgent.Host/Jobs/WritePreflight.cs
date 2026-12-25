using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Internal;
using SwAgent.Core;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Inspect the supported closed export scope on the already attached SolidWorks STA.</summary>
internal static class WritePreflight
{
    internal sealed class BusyException(string message) : IOException(message);

    internal sealed record OutputEntry(string Path, bool Directory, FileObjectIdentity Identity, long? Length, DateTime LastWriteUtc);

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    internal static void RequireUpgradeTargetsClosed(IReadOnlyList<string> targets, AttachedInstance instance, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var paths = targets.Select(path => ResolveDeclaredPath(path, "Target")).ToHashSet(PathIdentity.Comparer);
        var identities = paths.Select(FileObjectIdentity.Read).ToHashSet();
        var ownership = WriteOwnership.Capture(instance, cancel);
        var unresolved = InspectOwnership(ownership, paths, identities, output: null, cancel);
        foreach (var path in paths)
            RequireFileAvailable(path);
        RequireUnambiguousOwnership(unresolved);
        RequireUnchangedOwnership(ownership, instance, cancel);
    }

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, CancellationToken cancel) => Inspect(request, instance, dataRoot, verifyClosedDependencies: true, cancel);

    internal static JsonObject InspectAgentLiveExport(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, string source, CancellationToken cancel, WaiverCollector? waivers = null) =>
        InspectFile(request, instance, dataRoot, WriteOwnership.Capture(instance, cancel, observeUntitledParts: true), verifyClosedDependencies: true,
            recursive: true, allowNativeClosure: false, cancel, source, waivers);

    /// <summary>
    /// The file scope of a STEP export from a part an open assembly loads (SPEC/11 §6.3 item 4): the output tree and the saved
    /// source's fingerprint, without requiring the source to be closed or visible. Exporting by a SaveAs3 copy reads the loaded
    /// model and writes only the new file, so its holders are not affected; every other document is still checked against the
    /// output tree and the source.
    /// </summary>
    internal static JsonObject InspectAgentLoadedExport(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, string source, WaiverCollector waivers, CancellationToken cancel) =>
        InspectFile(request, instance, dataRoot, WriteOwnership.Capture(instance, cancel, observeUntitledParts: true),
            verifyClosedDependencies: false, recursive: true, allowNativeClosure: false, cancel, waivers: waivers, loadedSource: source);

    /// <summary>Requires that no SolidWorks document holds <paramref name="path"/>.</summary>
    /// <param name="path">The file.</param>
    /// <param name="instance">The attached SolidWorks.</param>
    /// <param name="cancel">Stops the inspection.</param>
    /// <param name="observeUntitledParts">Whether untitled standalone parts are inventoried.</param>
    /// <param name="inspectedUntitledAssembly">An untitled assembly already inspected, which may stay open.</param>
    /// <param name="allowedGaps">The ownership gaps a waived proof.export-ownership covers (SPEC/11 §6.3), or null when it is not
    /// waived: those gaps do not refuse, a gap the preflight did not find does, and a document that holds the path still does.</param>
    internal static void RequireSplitOutputClosed(string path, AttachedInstance instance, CancellationToken cancel,
        bool observeUntitledParts = false, OpenDocument? inspectedUntitledAssembly = null, IReadOnlyCollection<string>? allowedGaps = null)
    {
        var paths = new HashSet<string>(PathIdentity.Comparer) { path };
        var identities = File.Exists(path) ? new HashSet<FileObjectIdentity> { FileObjectIdentity.Read(path) } : [];
        var ownership = WriteOwnership.Capture(instance, cancel, observeUntitledParts: observeUntitledParts);
        var gaps = new List<OwnershipGap>();
        var unresolved = InspectOwnership(ownership, paths, identities, output: null, cancel, attachedPid: instance.Pid,
            inspectedUntitledAssembly: inspectedUntitledAssembly, gaps: gaps);
        if (allowedGaps is null)
            RequireUnambiguousOwnership(unresolved);
        else if (OwnershipKeys(gaps).Where(key => !allowedGaps.Contains(key, PathIdentity.Comparer)).ToArray() is { Length: > 0 } fresh)
            throw SafetyRules.MarkNoRelaxedPath(Refusal(
                "Since preflight, SW-Agent can no longer inspect " + string.Join(", ", fresh.Select(key => $"'{key}'")) +
                ". The waiver covers only what the preflight found, so the file was not published. Submit the request again.",
                SafetyRules.ProofExportOwnership));
        RequireUnchangedOwnership(ownership, instance, cancel);
    }

    /// <summary>
    /// The destination check of a first native save, in preflight and again just before saving: the ownership check of
    /// <see cref="RequireSplitOutputClosed"/>, and only where that refuses for a file that does not exist, a proof in its place.
    /// Such a file cannot be loaded by any document, so open documents whose indirect references were not read do not have to
    /// refuse; <see cref="FirstSaveDestination.RequireUnheld"/> then proves that none holds the unsaved document or has the new
    /// file name. Where the ownership check passes, nothing refuses that did not before, and holders of the file name are only
    /// noted.
    /// </summary>
    /// <param name="path">The destination.</param>
    /// <param name="instance">The attached SolidWorks.</param>
    /// <param name="save">The document to be saved.</param>
    /// <param name="cancel">Stops the inspection.</param>
    /// <param name="inspectedUntitledAssembly">An untitled assembly already inspected, which may stay open.</param>
    /// <returns>What the receipt says about the destination.</returns>
    internal static FirstSaveDestinationResult RequireFirstSaveDestination(string path, AttachedInstance instance,
        FirstSaveSource save, CancellationToken cancel, OpenDocument? inspectedUntitledAssembly = null) =>
        RequireFirstSaveDestination(path, () => WriteOwnership.Capture(instance, cancel, observeUntitledParts: true),
            (ISldWorks)instance.App, instance.Pid, save, cancel, inspectedUntitledAssembly);

    /// <summary>The same check with the ownership reading supplied.</summary>
    /// <param name="path">The destination.</param>
    /// <param name="capture">Reads the document ownership now.</param>
    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="pid">Its process.</param>
    /// <param name="save">The document to be saved.</param>
    /// <param name="cancel">Stops the inspection.</param>
    /// <param name="inspectedUntitledAssembly">An untitled assembly already inspected, which may stay open.</param>
    /// <returns>As above.</returns>
    internal static FirstSaveDestinationResult RequireFirstSaveDestination(string path, Func<WriteOwnership> capture, ISldWorks app,
        int pid, FirstSaveSource save, CancellationToken cancel, OpenDocument? inspectedUntitledAssembly = null)
    {
        var vacant = !Path.Exists(path);
        var paths = new HashSet<string>(PathIdentity.Comparer) { path };
        var identities = vacant ? [] : new HashSet<FileObjectIdentity> { FileObjectIdentity.Read(path) };
        var ownership = capture();
        var unresolved = InspectOwnership(ownership, paths, identities, output: null, cancel, attachedPid: pid,
            inspectedUntitledAssembly: inspectedUntitledAssembly);
        FirstSaveDestinationResult result;
        if (!vacant)
        {
            if (unresolved.Count != 0)
                throw new IOException("Write preflight could not establish ownership: " + string.Join("; ", unresolved) +
                    ". The destination exists; save under a new file name instead.");
            result = new(Vacant: false, Unread: [], Notes: []);
        }
        else if (unresolved.Count == 0)
            result = new(Vacant: true, Unread: [], FirstSaveDestination.NameNotes(app, path, cancel));
        else
        {
            // Only what concerns documents that cannot have loaded a missing file is replaced; anything else still refuses.
            if (InspectOwnership(ownership, paths, identities, output: null, cancel, attachedPid: pid,
                    inspectedUntitledAssembly: inspectedUntitledAssembly, unread: [], firstSaveTitle: save.Source.GetTitle()).Count != 0)
                RequireUnambiguousOwnership(unresolved);
            result = new(Vacant: true, FirstSaveDestination.RequireUnheld(app, save, path, cancel), Notes: []);
        }
        if (!ownership.Matches(capture()))
            throw new IOException("The SolidWorks document or reference inventory changed during preflight.");
        return result;
    }

    /// <summary>What a first save's receipt says when a sub-assembly was not read.</summary>
    internal const string UnreadRisk = "A component below an unloaded sub-assembly of these documents was not read. One that has " +
        "this file name could bind to the new file when it is loaded.";

    /// <summary>The distinct keys of ownership gaps, in the order found.</summary>
    /// <param name="gaps">The gaps.</param>
    /// <returns>The keys.</returns>
    internal static string[] OwnershipKeys(IEnumerable<OwnershipGap> gaps) => [.. gaps.Select(gap => gap.Key).Distinct(PathIdentity.Comparer)];

    internal static JsonObject InspectOpenSplitOwnership(ConfigurationSplitInspection scope, AttachedInstance instance,
        string dataRoot, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel);
        var path = ResolveDeclaredPath(scope.Master, "Split master");
        var target = DocumentWritePreflight.Classify([path], instance.Pid, ownership.Instances, ownership.Problems).Single();
        var current = ownership.Instances.Single(value => value.Pid == instance.Pid);
        if (target.State != DocumentWritePreflight.State.Visible ||
            !PathIdentity.Comparer.Equals(path, target.SavedPath) ||
            !PathIdentity.Comparer.Equals(path, scope.Master) || ownership.Problems.Length != 0 ||
            DocumentWritePreflight.DescribeReferencingDocuments([target], current).Length != 0)
            throw new IOException($"The reviewed open master must be independently owned at its exact canonical saved path. Observed {target.Display}.");
        var request = new WritePreflightRequest(new(instance.Pid, instance.Started), [path], scope.OutputFolder);
        return InspectFile(request, instance, dataRoot, ownership, verifyClosedDependencies: false, recursive: true,
            allowNativeClosure: false, cancel, liveSource: path);
    }

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, bool verifyClosedDependencies, CancellationToken cancel, bool recursive = true, bool allowNativeClosure = true,
        bool observeUntitledParts = false, WaiverCollector? waivers = null)
    {
        var app = (ISldWorks)instance.App;
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel, observeUntitledParts: observeUntitledParts);
        var liveSource = request.AllowLiveSource
            ? FindVisibleLiveSource(request, instance, ownership)
            : null;
        if (liveSource is null && request.Targets.Count != 0)
            RequireFileOrSupportedLiveProfile(request, instance, ownership);
        if (request.NativeBatch)
            return InspectNativeBatch(request, instance, dataRoot, ownership, cancel);
        var report = InspectFile(request, instance, dataRoot, ownership, verifyClosedDependencies, recursive,
            allowNativeClosure, cancel, liveSource, waivers);
        if (request.AllowLiveSource)
            report["sourceOpen"] = liveSource is not null;
        if (liveSource is not null)
        {
            var inputs = ClosedStepInputs.Read(report["closedStepInputs"]!) ??
                throw new IOException("The live STEP file backup scope could not be established.");
            inputs = inputs with { ServiceOpenStep = request.ServiceOpenStep };
            var token = LiveStepSource.Offer(instance, inputs, cancel);
            report["closedStepInputs"] = (inputs with { LiveSourceToken = token }).ToJson();
            report["summary"] = "Inspected the active part and its STEP output scope.";
        }
        return report;
    }

    internal static void RecheckLiveStepOwnership(ClosedStepPlan plan, AttachedInstance instance, string dataRoot,
        CancellationToken cancel)
    {
        if (InteractivePrecheck.FindBusy((ISldWorks)instance.App, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel);
        var request = new WritePreflightRequest(plan.Instance, [plan.Source], plan.OutputFolder);
        var observed = InspectFile(request, instance, dataRoot, ownership, verifyClosedDependencies: false, recursive: true,
            allowNativeClosure: false, cancel, plan.Source);
        if (observed["unverifiedOwnership"] is not JsonArray unresolved ||
            !PathIdentity.Comparer.Equals(observed["outputFolder"]?.GetValue<string>(), plan.OutputFolder))
            throw new IOException("The live STEP ownership or output root could not be rechecked.");
        RequireUnambiguousOwnership(unresolved.Select(item => item!.GetValue<string>()).ToList());
    }

    private static string? FindVisibleLiveSource(WritePreflightRequest request, AttachedInstance instance,
        WriteOwnership ownership)
    {
        if (!request.SupportsLiveSource)
            throw new IOException("The live STEP source profile is unsupported for this request.");
        var classified = DocumentWritePreflight.Classify(request.Targets, instance.Pid, ownership.Instances, ownership.Problems);
        if (classified is not [{ State: DocumentWritePreflight.State.Visible, SavedPath: { } visible }])
            return null;
        var requested = ResolveDeclaredPath(request.Targets[0], "Target");
        if (!PathIdentity.Comparer.Equals(requested, Resolve(visible)))
            throw new IOException("The live source must use its canonical saved path.");
        return requested;
    }

    private static void RequireFileOrSupportedLiveProfile(WritePreflightRequest request, AttachedInstance instance, WriteOwnership ownership)
    {
        var effect = request.NativeEdit is null ? "writes-new-files" : "modifies-models";
        if (DocumentWritePreflight.ClassifyAndRefuse(effect, request.Targets, instance, ownership,
            closedTargetsOnly: request.ClosedTargetsOnly) is { } refusal)
            throw refusal.ToException();
    }

    // waivers: the agent-v1 export's preflight waivers (SPEC/11 §6.3); null for a route without relaxed paths, whose refusals
    // then say so. loadedSource: the saved path of a part an open assembly loads, exported from the loaded model.
    private static JsonObject InspectFile(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, WriteOwnership ownership, bool verifyClosedDependencies, bool recursive,
        bool allowNativeClosure, CancellationToken cancel, string? liveSource = null, WaiverCollector? waivers = null,
        string? loadedSource = null)
    {
        var export = request is { StepFileName: not null, NativeEdit: null, NeutralSource: null };
        var app = (ISldWorks)instance.App;
        cancel.ThrowIfCancellationRequested();
        var output = ResolveDeclaredPath(request.OutputFolder, "Output folder");
        var protectedRoot = Resolve(dataRoot);
        if (Contains(output, protectedRoot) || Contains(protectedRoot, output))
            throw Refusal($"Output folder '{output}' intersects the SW-Agent data root.", SafetyRules.FloorPrivateDataRoot);
        var outputIdentity = FileObjectIdentity.ReadDirectory(output);
        var targets = new JsonArray();
        var targetPaths = new HashSet<string>(PathIdentity.Comparer);
        var targetIdentities = new HashSet<FileObjectIdentity>();
        if (request.NeutralSource is not null)
            ClosedNeutralImport.RequireEmpty(app);
        foreach (var requested in request.NeutralSource is { } input ? [input] : request.Targets)
        {
            cancel.ThrowIfCancellationRequested();
            var path = ResolveDeclaredPath(requested, "Target");
            if (request.NeutralSource is null
                ? !ClosedStepPlan.IsPartLeaf(Path.GetFileName(path))
                : !ClosedStepPlan.IsStepLeaf(Path.GetFileName(path)))
                throw new IOException($"'{path}' did not resolve to the declared source file type.");
            if ((request.NativeEdit is null && Contains(output, path)) || Contains(protectedRoot, path))
                throw Refusal($"Target '{path}' intersects the output folder or SW-Agent data root.",
                    Contains(protectedRoot, path) ? SafetyRules.FloorPrivateDataRoot : SafetyRules.FloorPathIdentity);
            var identity = FileObjectIdentity.Read(path);
            targetPaths.Add(path);
            targetIdentities.Add(identity);
            if (request.NeutralSource is null)
                targets.Add(new JsonObject { ["path"] = path, ["identity"] = JsonSerializer.SerializeToNode(identity, Wire) });
        }

        var existingOutput = request.NativeEdit is null ? Inventory(output, targetIdentities, cancel, recursive) : [];
        var affectedFiles = existingOutput.Where(entry => !entry.Directory).Select(entry => entry.Identity)
            .Concat(targetIdentities).ToHashSet();
        var gaps = new List<OwnershipGap>();
        var unresolved = InspectOwnership(ownership, targetPaths, affectedFiles, output, cancel, liveSource, instance.Pid,
            exemptSource: loadedSource, gaps: gaps);

        WriteNativeClosure? closure = null;
        foreach (var path in targetPaths)
        {
            cancel.ThrowIfCancellationRequested();
            if (request.NeutralSource is not null)
                RequireFileAvailable(path);
            else if (verifyClosedDependencies && !PathIdentity.Comparer.Equals(path, liveSource))
            {
                if (allowNativeClosure && request is { NativeEdit: { Feature: null, UpgradeVersion: false }, StepFileName: not null })
                    closure = InspectClosure(app, ownership, path, protectedRoot, outputIdentity, cancel);
                else
                    RequireClosedIndependentPart(app, path, ownership, export ? waivers : null);
            }
            if (!targetIdentities.Contains(FileObjectIdentity.Read(path)))
                throw Refusal($"Target '{path}' changed its physical identity during preflight.", SafetyRules.FloorPathIdentity);
        }

        cancel.ThrowIfCancellationRequested();
        if (FileObjectIdentity.ReadDirectory(output) != outputIdentity)
            throw Refusal($"Output folder '{output}' changed its physical identity during preflight.", SafetyRules.FloorPathIdentity);
        if (request.StepFileName is null)
            RequireUnchangedOwnership(ownership, instance, cancel);
        var report = new JsonObject
        {
            ["summary"] = "Inspected the closed export scope.",
            ["outputFolder"] = output,
            ["outputIdentity"] = JsonSerializer.SerializeToNode(outputIdentity, Wire),
            ["targets"] = targets,
            ["existingOutput"] = JsonSerializer.SerializeToNode(existingOutput, Wire),
            ["unverifiedOwnership"] = new JsonArray([.. unresolved.Select(problem => JsonValue.Create(problem))]),
            ["ownershipGaps"] = new JsonArray([.. OwnershipKeys(gaps).Select(key => JsonValue.Create(key))]),
            ["solidWorksInspected"] = JsonSerializer.SerializeToNode(ownership.Instances.Select(value => new { value.Pid, value.Started }), Wire),
            ["solidWorksPid"] = instance.Pid,
            ["solidWorksStarted"] = instance.Started,
        };
        if (request.StepFileName is { } leaf)
        {
            var destination = Path.Combine(output, leaf);
            var replacing = !targetPaths.Contains(destination) &&
                existingOutput.Any(entry => !entry.Directory && PathIdentity.Comparer.Equals(entry.Path, destination));
            if ((verifyClosedDependencies || loadedSource is not null) && replacing)
                RequireFileAvailable(destination);
            if (export)
                RequireExportOwnership(unresolved, gaps, waivers, replacing);
            else
                RequireUnambiguousOwnership(unresolved);
            var source = targetPaths.Single();
            var stepInputs = request.NativeEdit is null
                ? ReadStepInputs(source, targetIdentities.Single(), output, outputIdentity, leaf, existingOutput, cancel, request.NeutralSource is not null)
                : ReadNativeInputs(source, targetIdentities.Single(), output, outputIdentity, leaf, cancel);
            if (request.NativeEdit?.UpgradeVersion == true)
            {
                var version = ReadVersion(app, source, cancel);
                if (LivePartWritePreflight.ReadFile(source) != stepInputs.SourceState)
                    throw new IOException("The part changed while its saved version was inspected.");
                stepInputs = stepInputs with { Version = version };
            }
            if (request.NeutralSource is not null && stepInputs.ExistingOutput is not null)
                throw new IOException("STEP import requires a new native output filename.");
            var backupBytes = request.NativeEdit is null
                ? checked(stepInputs.SourceState.Length * (liveSource is null ? 1 : 2) +
                    (stepInputs.OutputTree?.Sum(entry => entry.Length ?? 0) ?? stepInputs.ExistingOutput?.Length ?? 0))
                : checked(stepInputs.SourceState.Length * 3 + (closure is null ? 0 :
                    stepInputs.SourceState.Length + closure.Members.Skip(1).Sum(member => member.State.Length * 2)));
            if (closure is not null && closure.Members[0].State != stepInputs.SourceState)
                throw new IOException($"The root of the native dependency closure '{source}' changed during preflight.");
            stepInputs = stepInputs with { NativeClosure = closure };
            RequireBackupCapability(new DataRoot(dataRoot), outputIdentity, backupBytes);
            report["closedStepInputs"] = stepInputs.ToJson();
            RequireUnchangedOwnership(ownership, instance, cancel);
        }
        return report;
    }

    internal static NativePartVersion ReadVersion(ISldWorks app, string source, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var latest = app.GetLatestSupportedFileVersion();
        cancel.ThrowIfCancellationRequested();
        return NativePartVersion.Read(ComObjects.AsStrings(app.VersionHistory(source)), latest);
    }

    /// <summary>
    /// One thing an ownership inspection could not establish (SPEC/11 §6.3, <see cref="SafetyRules.ProofExportOwnership"/>): an open
    /// document whose indirect references were not inspected (<paramref name="Key"/> is its canonical path, or its title when it
    /// has none), or another SolidWorks process whose documents could not be inspected at all (<paramref name="OtherProcess"/>;
    /// the key is <c>SolidWorks PID n</c>).
    /// </summary>
    internal sealed record OwnershipGap(string Key, bool OtherProcess);

    internal static List<string> InspectOwnership(WriteOwnership ownership, HashSet<string> targets,
        HashSet<FileObjectIdentity> affectedFiles, string? output, CancellationToken cancel,
        string? liveSource = null, int attachedPid = 0, OpenDocument? inspectedUntitledAssembly = null, string? exemptSource = null,
        List<OwnershipGap>? gaps = null, List<string>? unread = null, string? firstSaveTitle = null)
    {
        // unread: set for a first save to a file that does not exist, which no document can have loaded. A document whose indirect
        // references were not read is then listed there and does not refuse, except the unsaved document itself.
        var unresolved = new List<string>(ownership.Problems);
        foreach (var pid in ownership.ProblemPids)
            gaps?.Add(new($"SolidWorks PID {pid}", OtherProcess: true));
        // The loaded source of a SPEC/11 §6.3 item 4 export: read through its loaded model, never written, so the documents that
        // load it do not hold an affected file. Every other document is still checked.
        var exemptIdentity = exemptSource is null ? (FileObjectIdentity?)null : FileObjectIdentity.Read(exemptSource);
        var matchedLiveSource = false;
        foreach (var inventory in ownership.Instances)
        {
            cancel.ThrowIfCancellationRequested();
            foreach (var reference in inventory.UnloadedReferences)
                CheckLoaded(reference.Path, reference.Path, reference.Holder, inventory.Pid, reference.State);
            foreach (var row in inventory.Documents.Where(row => row.Visible))
            {
                if (!matchedLiveSource && liveSource is not null && inventory.Pid == attachedPid && row.Path.Length != 0 &&
                    PathIdentity.Comparer.Equals(Resolve(row.Path), liveSource))
                    matchedLiveSource = true;
                else if ((inventory.Pid != attachedPid || row != inspectedUntitledAssembly) &&
                    inventory.StandaloneUntitledParts?.Contains(row) != true)
                    CheckLoaded(row.Path, row.Title, loadedBy: null, inventory.Pid);
            }
            foreach (var (held, holder) in inventory.References)
                CheckLoaded(held, held, holder, inventory.Pid);
            foreach (var row in inventory.Documents.Where(row => !row.Visible))
                CheckLoaded(row.Path, row.Title, loadedBy: null, inventory.Pid, closureKnown: inventory.StudyScoped);
        }
        if (liveSource is not null && !matchedLiveSource)
            throw new IOException("The approved live source is no longer a visible document in the attached SolidWorks process.");
        return unresolved;

        void CheckLoaded(string path, string title, string? loadedBy, int pid, string? unloadedState = null, bool closureKnown = false)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path))
            {
                if (unread is not null && (pid != attachedPid || title != firstSaveTitle))
                {
                    unread.Add(title);
                    return;
                }
                unresolved.Add($"SolidWorks PID {pid}: '{title}' has no saved path; its complete reference ownership was not inspected.");
                gaps?.Add(new($"SolidWorks PID {pid}: {title}", OtherProcess: false));
                return;
            }
            var canonical = Resolve(path);
            if (exemptSource is not null && PathIdentity.Comparer.Equals(canonical, exemptSource))
                return;
            var affected = targets.Contains(canonical) || (unloadedState is null && output is not null && Contains(output, canonical));
            if (!affected && File.Exists(canonical))
            {
                try
                {
                    var identity = FileObjectIdentity.Read(canonical);
                    if (identity == exemptIdentity)
                        return;
                    affected = affectedFiles.Contains(identity);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    unresolved.Add($"SolidWorks PID {pid}: '{canonical}': physical identity of the associated open document was not established.");
                    gaps?.Add(new(canonical, OtherProcess: false));
                }
            }
            if (affected)
            {
                if (unloadedState is not null)
                    throw new IOException($"'{canonical}' is a {unloadedState} component of '{loadedBy}' in SolidWorks (PID {pid}). Close the owning assembly first.");
                throw LoadedTarget(canonical, loadedBy, pid);
            }
            if (unloadedState is null && !closureKnown && !string.Equals(Path.GetExtension(canonical), ".sldprt", StringComparison.OrdinalIgnoreCase))
            {
                if (unread is not null)
                {
                    unread.Add(canonical);
                    return;
                }
                unresolved.Add($"SolidWorks PID {pid}: '{canonical}': suppressed, lightweight or other indirect ownership was not inspected.");
                gaps?.Add(new(canonical, OtherProcess: false));
            }
        }
    }

    private static IOException LoadedTarget(string candidate, string? holder, int pid) => new(holder is null
        ? $"'{candidate}' is open in SolidWorks (PID {pid}). Close it first."
        : $"'{candidate}' is loaded by '{holder}' in SolidWorks (PID {pid}). Close the owning document first.");

    private static void RequireUnchangedOwnership(WriteOwnership before, AttachedInstance instance, CancellationToken cancel)
    {
        if (!before.Matches(WriteOwnership.Capture(instance, cancel,
            observeUntitledParts: before.Instances.Any(inventory => inventory.StandaloneUntitledParts is not null))))
            throw new IOException("The SolidWorks document or reference inventory changed during preflight.");
    }

    private static void RequireUnambiguousOwnership(List<string> unresolved)
    {
        if (unresolved.Count != 0)
            throw new IOException("Write preflight could not establish ownership: " + string.Join("; ", unresolved));
    }

    /// <summary>
    /// The ownership check of a STEP export (SPEC/11 §6.3, <see cref="SafetyRules.ProofExportOwnership"/>): an open document whose
    /// indirect references were not inspected (an open assembly, an untitled document) could hold a file the export reads or
    /// replaces. With the rule waived the export continues; the destination is still checked against every document that visibly
    /// holds it when the output is published.
    /// </summary>
    /// <remarks>
    /// Another SolidWorks process that could not be inspected at all is named in the waiver on its own. When the export replaces an
    /// existing file, it is refused instead (<see cref="SafetyRules.FloorForeignInstance"/>): that process could hold the file.
    /// </remarks>
    /// <param name="unresolved">What the ownership inspection could not establish.</param>
    /// <param name="gaps">The same, by document or process.</param>
    /// <param name="waivers">The agent-v1 export's waivers, or null for a route without the relaxed path.</param>
    /// <param name="replacing">Whether the export replaces an existing file.</param>
    internal static void RequireExportOwnership(IReadOnlyList<string> unresolved, IReadOnlyList<OwnershipGap> gaps, WaiverCollector? waivers,
        bool replacing)
    {
        if (unresolved.Count == 0)
            return;
        var message = "Write preflight could not establish ownership: " + string.Join("; ", unresolved);
        var processes = OwnershipKeys(gaps.Where(gap => gap.OtherProcess));
        if (replacing && processes.Length != 0)
            throw Refusal($"Another SolidWorks process could not be inspected ({string.Join(", ", processes)}), and this export replaces an existing file, which that process could hold. " +
                "Let that SolidWorks finish starting or close it, or export to a new file name.", SafetyRules.FloorForeignInstance);
        var documents = OwnershipKeys(gaps.Where(gap => !gap.OtherProcess));
        var waived = (documents.Length == 0 ? "" : "Open documents whose indirect references were not inspected: " +
                string.Join(", ", documents.Select(key => $"'{key}'")) + ". ") +
            (processes.Length == 0 ? "" : "Other SolidWorks processes whose documents could not be inspected: " + string.Join(", ", processes) + ". ") +
            "The destination is still checked against every document that visibly holds it when the file is published.";
        if (waivers?.TryWaive(SafetyRules.ProofExportOwnership, [.. documents, .. processes], waived) == true)
            return;
        var refusal = Refusal(message, SafetyRules.ProofExportOwnership);
        throw waivers is null ? SafetyRules.MarkNoRelaxedPath(refusal) : refusal;
    }

    private static JsonObject InspectNativeBatch(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, WriteOwnership ownership, CancellationToken cancel)
    {
        var items = new JsonArray();
        var identities = new HashSet<WriteFileIdentity>();
        ulong? volume = null;
        long bytes = 0;
        foreach (var path in request.Targets)
        {
            cancel.ThrowIfCancellationRequested();
            if (InteractivePrecheck.FindBusy((ISldWorks)instance.App, instance.Pid) is { } busy)
                throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
            var single = new WritePreflightRequest(request.Instance, [path], Path.GetDirectoryName(path)!,
                Path.GetFileName(path), request.NativeEdit);
            var report = InspectFile(single, instance, dataRoot, ownership, verifyClosedDependencies: true,
                recursive: true, allowNativeClosure: false, cancel);
            var inputs = ClosedStepInputs.Read(report["closedStepInputs"]!)!;
            volume ??= inputs.OutputIdentity.Volume;
            if (volume != inputs.OutputIdentity.Volume || !identities.Add(inputs.SourceState.Identity))
                throw Refusal($"Batch target '{path}' is a physical alias or resides on a different volume.", SafetyRules.FloorPathIdentity);
            bytes = checked(bytes + inputs.SourceState.Length * 3);
            items.Add(inputs.ToJson());
        }
        var first = ClosedStepInputs.Read(items[0]!)!;
        RequireBackupCapability(new DataRoot(dataRoot), ClosedStepAct.Identity(first.OutputIdentity), bytes);
        return new JsonObject
        {
            ["summary"] = "Inspected all closed native part targets.",
            ["nativeBatchInputs"] = items,
        };
    }

    private static WriteNativeClosure? InspectClosure(ISldWorks app, WriteOwnership ownership, string root,
        string protectedRoot, FileObjectIdentity outputIdentity, CancellationToken cancel)
    {
        var graph = ClosedPartReferenceGraph.Inspect(app, root, cancel);
        if (graph.Count == 1)
        {
            RequireFileAvailable(root);
            return null;
        }

        var paths = graph.Select(node => node.Path).ToHashSet(PathIdentity.Comparer);
        var identities = new HashSet<FileObjectIdentity>();
        foreach (var path in paths)
        {
            cancel.ThrowIfCancellationRequested();
            var identity = FileObjectIdentity.Read(path);
            if (Contains(protectedRoot, path) || identity.Volume != outputIdentity.Volume || !identities.Add(identity))
                throw Refusal($"Native dependency '{path}' aliases an approved member, crosses the backup volume or intersects SW-Agent data.",
                    Contains(protectedRoot, path) ? SafetyRules.FloorPrivateDataRoot : SafetyRules.FloorPathIdentity);
        }

        foreach (var inventory in ownership.Instances)
            if (inventory.DirtyDocuments.FirstOrDefault(paths.Contains) is { } dirty)
                throw Refusal($"Target '{root}' depends on '{dirty}', which has unsaved changes in SolidWorks (PID {inventory.Pid}).",
                    SafetyRules.FloorSaveWritesBystanders);
        RequireUnambiguousOwnership(InspectOwnership(ownership, paths, identities, output: null, cancel));
        return ClosedPartReferenceGraph.Fingerprint(app, root, cancel, graph);
    }

    private static ClosedStepInputs ReadNativeInputs(string source, FileObjectIdentity expected,
        string parent, FileObjectIdentity parentIdentity, string leaf, CancellationToken cancel)
    {
        using var directory = OutputDirectory.Pin(parent, parentIdentity);
        using var observation = FileWriteObservation.Arm([source], cancel);
        observation.CaptureBaseline(cancel);
        using var file = directory.OpenForBackup(leaf);
        if (file.State.Identity != expected || observation.Verify(cancel).Count != 0)
            throw new IOException($"The closed model '{source}' changed during native write preflight.");
        var state = new WriteFileState(StepOutputInventory.Wire(expected), file.State.Length, file.State.Sha256);
        return new(source, state, parent, StepOutputInventory.Wire(parentIdentity), leaf, state, null);
    }

    internal static void RequireBackupCapability(DataRoot data, FileObjectIdentity output, long backupBytes)
    {
        using var root = PinBackupPath(data.Root);
        using var backups = BackupDirectoryExists(data.BackupsDir) ? PinBackupPath(data.BackupsDir) : null;
        var backupParent = backups ?? root;
        if (backupParent.Identity.Volume != output.Volume)
            throw new IOException("The STEP output and private backup root must identify locations on the same volume.");
        var drive = new DriveInfo(Path.GetPathRoot(backupParent.Path)!);
        if (backupBytes > drive.AvailableFreeSpace / 2)
            throw new IOException("The private backup volume does not have twice the expected backup size free.");
    }

    private static OutputDirectory PinBackupPath(string path)
    {
        try
        {
            return OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new IOException($"Cannot securely pin the private backup path '{path}': {error.Message}", error);
        }
    }

    private static bool BackupDirectoryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot inspect the private backup path '{path}': {error.Message}", error);
        }
    }

    private static ClosedStepInputs ReadStepInputs(string source, FileObjectIdentity sourceIdentity,
        string output, FileObjectIdentity outputIdentity, string leaf, IReadOnlyList<OutputEntry> inventory, CancellationToken cancel, bool neutral = false)
    {
        var destination = Path.Combine(output, leaf);
        if (inventory.Any(entry => entry.Directory && PathIdentity.Comparer.Equals(destination, entry.Path)))
            throw new IOException($"The selected STEP destination is an existing directory: {destination}");
        using var pinnedOutput = OutputDirectory.Pin(output, outputIdentity);
        using var observed = FileWriteObservation.Arm(inventory.Where(entry => !entry.Directory)
            .Select(entry => entry.Path).Prepend(source), cancel);
        observed.CaptureBaseline(cancel);
        if (neutral)
            StepPartInput.RequireStandalone(source, cancel);
        var sourceState = FileFingerprint.Read(source);
        if (sourceState.Identity != sourceIdentity)
            throw Refusal($"The source changed physical identity during preflight: {source}", SafetyRules.FloorPathIdentity);
        var protectedFiles = new HashSet<FileObjectIdentity> { sourceIdentity };
        var tree = StepOutputInventory.Read(pinnedOutput, protectedFiles, cancel);
        var existing = tree.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, leaf));
        if (!Inventory(output, protectedFiles, cancel).SequenceEqual(inventory))
            throw Refusal($"The output inventory changed before {destination} could be approved.", SafetyRules.FloorPathIdentity);
        var findings = observed.Verify(cancel);
        if (findings.Count != 0)
            throw new IOException("The approved file fingerprints could not be established: " +
                string.Join("; ", findings.Select(finding => $"{finding.Path} ({finding.Evidence})")));
        return new(source, new(StepOutputInventory.Wire(sourceIdentity), sourceState.Length, sourceState.Sha256),
            output, StepOutputInventory.Wire(outputIdentity), leaf,
            existing is null ? null : new(existing.Identity, existing.Length!.Value, existing.Sha256!), tree);
    }

    internal static IReadOnlyList<OutputEntry> Inventory(string root, IReadOnlySet<FileObjectIdentity> protectedFiles,
        CancellationToken cancel, bool recursive = true, Predicate<string>? includeFile = null)
    {
        var rootAttributes = File.GetAttributes(root);
        if ((rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw (rootAttributes & FileAttributes.ReparsePoint) != 0
                ? SafetyRules.MarkNoRelaxedPath(Refusal($"Output root '{root}' must be an existing ordinary directory, not a reparse point.", SafetyRules.ProofPathReparse))
                : Refusal($"Output root '{root}' must be an existing ordinary directory.", SafetyRules.ContractOutputFolder);
        var result = new List<OutputEntry>();
        var folders = new Stack<string>();
        var canonicalPaths = new HashSet<string>(PathIdentity.Comparer) { root };
        var fileObjects = new HashSet<FileObjectIdentity>();
        folders.Push(root);
        while (folders.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                cancel.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw SafetyRules.MarkNoRelaxedPath(Refusal($"Output entry '{path}' is a reparse point.", SafetyRules.ProofPathReparse));
                var canonical = Resolve(path);
                if (!Contains(root, canonical) || !PathIdentity.Comparer.Equals(canonical, path) || !canonicalPaths.Add(canonical))
                    throw Refusal($"Output entry '{path}' resolves to an unsupported alias or escapes its output root.", SafetyRules.FloorPathIdentity);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    result.Add(new(canonical, true, FileObjectIdentity.ReadDirectory(canonical), null, Directory.GetLastWriteTimeUtc(canonical)));
                    if (recursive)
                        folders.Push(canonical);
                }
                else if (includeFile?.Invoke(canonical) != false)
                {
                    var identity = FileObjectIdentity.Read(canonical);
                    if (protectedFiles.Contains(identity) || !fileObjects.Add(identity))
                        throw Refusal($"Output file '{canonical}' is a physical alias of a protected source or another output.", SafetyRules.FloorPathIdentity);
                    var file = new FileInfo(canonical);
                    var entry = new OutputEntry(canonical, false, identity, file.Length, file.LastWriteTimeUtc);
                    if (FileObjectIdentity.Read(canonical) != identity)
                        throw Refusal($"Output file '{canonical}' changed its physical identity during preflight.", SafetyRules.FloorPathIdentity);
                    result.Add(entry);
                }
            }
        }
        return [.. result.OrderBy(entry => entry.Path, PathIdentity.Comparer)];
    }

    /// <param name="app">The attached SolidWorks.</param>
    /// <param name="path">The closed part.</param>
    /// <param name="ownership">The ownership capture whose unsaved documents a dependency must not be, or null.</param>
    /// <param name="waivers">The agent-v1 export's waivers (SPEC/11 §6.3 item 3); null for a route without the relaxed path.</param>
    internal static void RequireClosedIndependentPart(ISldWorks app, string path, WriteOwnership? ownership = null,
        WaiverCollector? waivers = null)
    {
        RequireFileAvailable(path);
        foreach (var search in new[] { false, true })
        {
            var references = app.GetDocumentDependencies2(path, true, search, false);
            if (references is null or object[] { Length: 0 })
                continue;
            if (references is not object[] values || values.Length % 2 != 0 ||
                values.Any(value => value is not string { Length: > 0 }))
                throw new IOException($"Target '{path}' has an unreadable dependency inventory.");
            var dependencies = values.Cast<string>().Where((_, index) => index % 2 != 0).ToHashSet(PathIdentity.Comparer);
            if (ownership is not null)
            {
                foreach (var instance in ownership.Instances)
                {
                    foreach (var dirty in instance.DirtyDocuments.Where(dependencies.Contains))
                    {
                        // Measured on 34.1.1 and 32.5.0 (docs/spikes/spec11-s4a-acceptance.md): the private copy, opened in the attached
                        // SolidWorks, is updated from a reference open there, so the export has its unsaved changes. Another process's
                        // unsaved changes are not seen; that export reads the saved file.
                        var here = instance.Pid == app.GetProcessID();
                        var effect = here
                            ? $"which has unsaved changes in this SolidWorks (PID {instance.Pid}). SolidWorks updates the export from the open document, so the STEP file includes those unsaved changes, which the saved files do not have."
                            : $"which has unsaved changes in another SolidWorks (PID {instance.Pid}). The export reads its saved file, without those changes.";
                        if (waivers?.TryWaive(SafetyRules.ScopeExportDirtyDependency, [path, dirty], $"'{path}' depends on '{dirty}', {effect}") != true)
                            throw RefusalAt($"Target '{path}' depends on '{dirty}', which has unsaved changes in SolidWorks (PID {instance.Pid}).",
                                SafetyRules.ScopeExportDirtyDependency, waivers);
                    }
                }
            }
            if (waivers?.TryWaive(SafetyRules.ScopeStepExternalReferences, [path, .. dependencies],
                    $"'{path}' references {string.Join(", ", dependencies.Select(dependency => $"'{dependency}'"))}. The STEP file holds the geometry as SolidWorks rebuilds it when the part opens: from a referenced file open in this SolidWorks as it is open, otherwise from the saved file.") == true)
                return;
            throw RefusalAt($"Target '{path}' has external dependencies: {string.Join(", ", dependencies)}.", SafetyRules.ScopeStepExternalReferences,
                waivers);
        }
    }

    // A refusal of a rule whose relaxed path exists only where the caller passed waivers.
    private static IOException RefusalAt(string message, string ruleId, WaiverCollector? waivers)
    {
        var refusal = Refusal(message, ruleId);
        return waivers is null ? SafetyRules.MarkNoRelaxedPath(refusal) : refusal;
    }

    /// <summary>A preflight refusal that carries its classified safety rule (SPEC/11 §2.2).</summary>
    private static IOException Refusal(string message, string ruleId) => SafetyRules.Attach(new IOException(message), ruleId);

    internal static string Resolve(string path)
    {
        var resolved = PathCanonicalizer.Windows.ResolveForGate(path);
        if (!resolved.Complete)
            throw Refusal($"Cannot establish the identity of '{path}' at '{resolved.Unreachable}': {resolved.Problem}", SafetyRules.FloorPathIdentity);
        return Path.TrimEndingDirectorySeparator(resolved.Path);
    }

    internal static string ResolveDeclaredPath(string path, string role)
    {
        var resolved = Resolve(path);
        if (!PathIdentity.Comparer.Equals(resolved, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
        {
            // A reparse point (a junction, a symbolic link, a cloud folder) is proof.path-reparse, not the identity floor (SPEC/11
            // §3, §6.7 item 2). Only a route that resolves it through ReparsePaths has the relaxed path; here it still refuses.
            if (ReparsePaths.Through(path) is { } reparse)
                throw SafetyRules.MarkNoRelaxedPath(Refusal(
                    $"{role} '{path}' resolves through the reparse point '{reparse}' to '{resolved}'.", SafetyRules.ProofPathReparse));
            throw Refusal($"{role} '{path}' resolves through an unsupported alias to '{resolved}'.", SafetyRules.FloorPathIdentity);
        }
        return resolved;
    }

    internal static bool Contains(string directory, string path) => PathIdentity.Comparer.Equals(directory, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static void RequireFileAvailable(string path)
    {
        try
        {
            // The exclusive probe uses read access only, before opening our own observer handles.
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new IOException($"'{path}' could not be opened exclusively. Close it if another program is using it. {error.Message}", error);
        }
    }

    internal static void RequireOtherSessionsClear(AttachedInstance attached, IReadOnlyList<string> paths,
        string? output, CancellationToken cancel, bool inspectOutputFiles = true, bool recursive = true)
    {
        var targets = paths.ToHashSet(PathIdentity.Comparer);
        var identities = targets.Where(File.Exists).Select(FileObjectIdentity.Read).ToHashSet();
        if (inspectOutputFiles)
        {
            ArgumentNullException.ThrowIfNull(output);
            identities.UnionWith(Inventory(output, identities, cancel, recursive).Where(entry => !entry.Directory).Select(entry => entry.Identity));
        }
        var ownership = WriteOwnership.Capture(attached, cancel, includeAttached: false);
        RequireUnambiguousOwnership(InspectOwnership(ownership, targets, identities, output, cancel));
    }

    internal static void RequireNativeClosureClosed(AttachedInstance attached, WriteNativeClosure closure, CancellationToken cancel)
    {
        var ownership = WriteOwnership.Capture(attached, cancel);
        var paths = closure.Members.Select(member => member.Path).ToHashSet(PathIdentity.Comparer);
        var identities = closure.Members.Select(member => ClosedStepAct.Identity(member.State.Identity)).ToHashSet();
        identities.UnionWith(paths.Where(File.Exists).Select(FileObjectIdentity.Read));
        RequireUnambiguousOwnership(InspectOwnership(ownership, paths, identities, output: null, cancel));
        RequireUnchangedOwnership(ownership, attached, cancel);
    }
}
