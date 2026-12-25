using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static partial class AgentDocuments
{
    internal static AgentCleanupPlan InspectCleanup(ISldWorks app, AgentCleanupRequest request, StageTiming? timing,
        CleanupStageBudget? budget, CancellationToken cancel, OwnedStageGuard? stages = null) =>
        InspectCleanup(app, request, timing, comparePartGeometry: false, budget, isHolding: null,
            wasInputReleased: null, interruption: null, stages, cancel);

    private static AgentCleanupPlan InspectCleanup(ISldWorks app, AgentCleanupRequest request, StageTiming? timing,
        bool comparePartGeometry, CleanupStageBudget? budget, Func<bool>? isHolding, Func<bool>? wasInputReleased,
        CleanupInterruptionEvidence? interruption, OwnedStageGuard? stages, CancellationToken cancel)
    {
        using var reads = JobCommandScope.Reads();
        using var elapsed = timing?.Measure("inspectCleanup");
        var recheck = interruption is not null;
        // SPEC/11 §6.6 item 1: with proof.cleanup-unproven waivable, an unproven artifact gets a disposition instead of being retained.
        var waivers = new WaiverCollector(request.Waivable);
        var dispositions = new List<AgentCleanupDisposition>();
        if (request.Inherited is { } inherited)
            AdoptInherited(app, inherited, request.InheritedOwnerSessionId!);
        var inventory = timing.Time("initialInventory", () => Inventory(app));
        var candidates = request.ArtifactRefs.Select(reference =>
            (Reference: reference, Witness: _registry?.Artifacts.GetValueOrDefault(reference)))
            .OrderByDescending(item => item.Witness?.Artifact.Document.Type).ToArray();
        var approved = new List<AgentDocumentArtifact>();
        var retained = new List<AgentCleanupRetention>();
        using var identities = new UiDocumentScope();
        var incoming = timing.Time("readIncomingReferences", () => IncomingReferenceMap.Build(app, identities, cancel));
        foreach (var (reference, witness) in candidates)
        {
            stages?.Start(recheck ? "recheckMember" : "inspectMember", reference);
            var artifactTiming = timing?.At(reference);
            using var inspected = artifactTiming?.Measure("inspectArtifact");
            cancel.ThrowIfCancellationRequested();
            try
            {
                var waivable = waivers.Allows(SafetyRules.ProofCleanupUnproven);
                AgentDocumentArtifact artifact;
                string? unproven = null;
                bool? mismatch = null;
                try
                {
                    artifact = RequireOwnedArtifact(request, witness?.Artifact, inventory, reference, waivable ? null : DescribeChangedPart);
                }
                catch (IOException drift) when (waivable && SafetyRules.RuleOf(drift) == SafetyRules.ProofCleanupUnproven &&
                    witness is not null && CurrentState(witness.Artifact.Document) is { } observed)
                {
                    // SPEC/11 §6.6: the artifact changed since it was recorded (an edit by hand or by a later job); it is still the
                    // same open, visible, untitled document, so it is closed in its current state once the user's mode allows it.
                    artifact = witness.Artifact with { Document = observed };
                    RequireUniqueCloseAlias(inventory, observed);
                    unproven = drift.Message;
                }
                using var live = Resolve(app, artifact.Document.DocumentRef);
                if (unproven is null)
                {
                    try
                    {
                        witness!.RequireUnchanged(live.Model, cancel, artifactTiming, comparePartGeometry, requireBudget: BudgetForWitness(),
                            describeChanges: !waivable);
                    }
                    catch (IOException failed) when (waivable && SafetyRules.RuleOf(failed) == SafetyRules.ProofCleanupUnproven)
                    {
                        unproven = failed.Message;
                        if (failed.Data.Contains(OwnedArtifact.ProofMismatchKey))
                            mismatch = true;
                    }
                }
                var disposition = new AgentCleanupDisposition(reference, AgentCleanupDisposition.Checked);
                if (unproven is not null)
                {
                    // SW-Agent's own edits re-captured the proof, so where nothing else explains a change, the content is compared once.
                    if (mismatch is null && witness!.NeedsContentComparison(artifact.Document))
                        mismatch = witness.ProofDiffers(live.Model, artifactTiming, BudgetForWitness(), cancel);
                    disposition = witness!.WaivedDisposition(artifact.Document, mismatch == true);
                    waivers.TryWaive(SafetyRules.ProofCleanupUnproven, [artifact.Document.Title],
                        $"'{artifact.Document.Title}' is closed without saving after {(disposition.Copy == AgentCleanupDisposition.NoCopy ? "no copy" : "an unverified copy")}: {unproven}");
                }
                artifactTiming.Time("inspectIncomingReferences", () =>
                    incoming.Require(identities.Identify(live.Model), approved.Select(item => item.Document.DocumentRef)));
                if (live.State != artifact.Document || Observe(app, live.Model) != artifact.Document)
                    throw new IOException($"Artifact '{reference}' changed during cleanup inspection and was retained.");
                approved.Add(artifact);
                dispositions.Add(disposition);
            }
            catch (IOException error) when (candidates.Length > 1)
            {
                retained.Add(new(reference, witness?.Artifact.Document.Title, error.Message));
            }

            AgentDocumentState? CurrentState(AgentDocumentState recorded) =>
                inventory.SingleOrDefault(item => item.DocumentRef == recorded.DocumentRef) is { Visible: true, Path.Length: 0 } current &&
                current.Type == recorded.Type ? current : null;

            CleanupStageGuard? BudgetForWitness()
            {
                var guard = budget?.For(witness!.Artifact, witness.CaptureContentMilliseconds, isHolding, wasInputReleased);
                return interruption?.TrackBudget(guard) ?? guard;
            }

            string? DescribeChangedPart(AgentDocumentState observed)
            {
                // Only diagnose the same open, untitled part in the original configuration. Drift
                // remains a hard refusal, even when the extra diagnostic finds equal content.
                var original = witness!.Artifact.Document;
                if (observed is not { Type: (int)swDocumentTypes_e.swDocPART, Visible: true, Path.Length: 0 } ||
                    observed.Type != original.Type || observed.Configuration != original.Configuration)
                    return null;

                using var live = Resolve(app, observed.DocumentRef);
                if (live.State != observed || live.Model is not PartDoc)
                    return null;
                var detail = witness.DescribeChangedPartContent(live.Model, artifactTiming, BudgetForWitness(), cancel);
                return Observe(app, live.Model) == observed ? detail : null;
            }
        }
        if (approved.Count == 0)
            throw new IOException(string.Join(" ", retained.Select(item => $"'{item.Title ?? item.ArtifactRef}': {item.Reason}")));
        stages?.Start(recheck ? "finishRecheck" : "finishInspection");
        if (!inventory.ToHashSet().SetEquals(timing.Time("finalInventory", () => Inventory(app))))
            throw new IOException("The open document inventory changed during cleanup inspection. The artifacts were retained.");
        // #66: a close that could only make SolidWorks activate and rebuild another open part refuses here, before anything closes.
        timing.Time("closeRoutes", () => RequireClosableWithoutRebuild(ReadCloseWindows(app, incoming), ActiveDocumentRef(app),
            [.. approved.Select(artifact => artifact.Document.DocumentRef)]));
        var captureCosts = candidates.Select(item => item.Witness is { } witness &&
            witness.Artifact.ChangeId == request.PriorChangeId ? (double?)witness.CaptureMilliseconds : null).ToArray();
        var waived = waivers.ToPlan();
        return new(request, approved[0], approved.Count > 1 ? approved.Skip(1).ToArray() : null,
            retained.Count == 0 ? null : [.. retained],
            CaptureMilliseconds: captureCosts.Any(cost => cost is null) ? null : captureCosts.Sum(),
            Waivers: waived, Dispositions: waived is null ? null : [.. dispositions]);
    }

    // Whether two cleanup plans give their artifacts the same copies and floor-ask reasons (SPEC/11 §6.6).
    private static bool SameDispositions(AgentCleanupPlan first, AgentCleanupPlan second) =>
        (first.Dispositions is null) == (second.Dispositions is null) &&
        (first.Dispositions ?? []).Zip(second.Dispositions ?? []).All(pair => pair.First.ArtifactRef == pair.Second.ArtifactRef &&
            pair.First.Copy == pair.Second.Copy && (pair.First.DiscardReasons ?? []).SequenceEqual(pair.Second.DiscardReasons ?? [])) &&
        (first.Dispositions ?? []).Length == (second.Dispositions ?? []).Length;

    internal static AgentDocumentArtifact RequireOwnedArtifact(AgentCleanupRequest request, AgentDocumentArtifact? artifact,
        AgentDocumentState[] inventory, string? reference = null, Func<AgentDocumentState, string?>? describeChange = null)
    {
        var artifactRef = reference ?? request.ArtifactRefs.Single();
        if (artifact is null || artifact.ArtifactRef != artifactRef || request.PriorChangeId is { } prior && artifact.ChangeId != prior)
            throw SafetyRules.Attach(new IOException($"Artifact '{artifactRef}' has stale or ambiguous ownership evidence and was retained."),
                SafetyRules.FloorCloseUnowned);
        if (!inventory.Contains(artifact.Document))
        {
            if (inventory.SingleOrDefault(item => item.DocumentRef == artifact.Document.DocumentRef) is
                { Visible: true, Path.Length: 0 } observed)
                throw SafetyRules.Attach(new IOException(CleanupRetainedMessage(artifact, observed.Title, describeChange?.Invoke(observed) ??
                    "Its live state changed after the originating change.")), SafetyRules.ProofCleanupUnproven);
            throw SafetyRules.Attach(new IOException($"Artifact '{artifactRef}' was retained because its live state changed after the originating change."),
                SafetyRules.ProofCleanupUnproven);
        }
        if (artifact.Document is not { Visible: true, Path.Length: 0,
            Type: (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY })
            throw SafetyRules.Attach(new IOException("Cleanup can close only an unchanged, visible owned untitled part or assembly. The artifact was retained."),
                SafetyRules.FloorCloseUnowned);
        RequireUniqueCloseAlias(inventory, artifact.Document);
        return artifact;
    }

    internal static string CleanupRetainedMessage(AgentDocumentArtifact artifact, string title, string reason) =>
        $"'{title}' ({artifact.ArtifactRef}) was left open for you to save or close. {reason}";

    internal static void RequireUniqueCloseAlias(AgentDocumentState[] inventory, AgentDocumentState document)
    {
        var alias = Path.GetFileNameWithoutExtension(document.Title);
        if (string.IsNullOrWhiteSpace(alias) || !inventory.Contains(document) || inventory.Any(item =>
            item.DocumentRef != document.DocumentRef &&
            (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Title), alias) ||
             StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(item.Path), alias))))
            throw new IOException("The owned document has an ambiguous close title. The artifact was retained.");
    }

    internal static IDisposable? BeginCleanupCloseCheck(StageTiming? timing, Action enterCloseStage, Action checkInput)
    {
        // The call-site timing can pause at its start in a Debug acceptance run.
        // Enter the acknowledged close stage first, then recheck the hold before any close work.
        enterCloseStage();
        var elapsed = timing?.Measure("closeArtifact");
        try
        {
            checkInput();
            return elapsed;
        }
        catch
        {
            elapsed?.Dispose();
            throw;
        }
    }

    internal static void CloseUnchangedArtifact(Action inspectReferences, Action requireUnchanged,
        Action requireNoMutationNotices, Action close, StageTiming? timing = null)
    {
        inspectReferences();
        requireUnchanged();
        using var closing = timing?.Measure("closeAfterFinalChecks");
        // The timing journal may synchronously publish the stage start, so run the final
        // interruption/mutation gate after that write and immediately before the native call.
        requireNoMutationNotices();
        close();
    }

    // The caller supplies the state tied to its full comparison in this act and a fresh observation of that model.
    internal static void RequireUnchangedSinceComparison(AgentDocumentState compared, AgentDocumentState observed,
        Action requireNoMutation)
    {
        if (observed != compared)
            throw new IOException($"'{compared.Title}' changed during cleanup verification and was retained.");
        requireNoMutation();
    }

    /// <summary>
    /// Every open document's references, read once per cleanup pass, so each artifact is checked against all holders without reading
    /// every holder again (the check was O(n) per artifact, O(n²) per cleanup). A holder that closes during the pass is skipped; any
    /// other change to a holder changes the open inventory, which the pass refuses.
    /// </summary>
    internal sealed class IncomingReferenceMap
    {
        private readonly (string DocumentRef, string Title, Guid Identity, UiDocument Document, AgentAssemblyReferences.HolderReferences References)[] _holders;

        private IncomingReferenceMap((string, string, Guid, UiDocument, AgentAssemblyReferences.HolderReferences)[] holders) => _holders = holders;

        /// <summary>Reads every open document's references.</summary>
        internal static IncomingReferenceMap Build(ISldWorks app, UiDocumentScope identities, CancellationToken cancel)
        {
            var docs = FindOpen(app);
            try
            {
                return new([.. docs.Select(doc =>
                {
                    cancel.ThrowIfCancellationRequested();
                    var identity = identities.Identify(doc.Model);
                    return (doc.State.DocumentRef, doc.State.Title, identity.Identity, identity,
                        AgentAssemblyReferences.ReadHolder(doc.Model, identities, cancel));
                })]);
            }
            finally
            {
                foreach (var doc in docs)
                    ComObjects.Release(doc.Model);
            }
        }

        /// <summary>Refuses when an open document other than the target, the excluded ones and closed ones could depend on it.</summary>
        /// <param name="target">The owned document.</param>
        /// <param name="exclude">Documents approved to close before it.</param>
        /// <param name="open">The documents still open, or null when none closed during the pass.</param>
        internal void Require(UiDocument target, IEnumerable<string> exclude, IReadOnlySet<string>? open = null)
        {
            var ignored = exclude.ToHashSet(StringComparer.Ordinal);
            foreach (var holder in _holders)
            {
                if (holder.Identity == target.Identity || ignored.Contains(holder.DocumentRef) || open?.Contains(holder.DocumentRef) == false)
                    continue;
                if (holder.References.BlockerFor(target) is { } why)
                    throw new IOException($"'{target.Title}' was retained because '{holder.Title}' could depend on it: {why}.");
            }
        }

        private Dictionary<string, HashSet<string>>? _dependents;
        private HashSet<string>? _blocking;

        /// <summary>
        /// The open documents that could depend on the target (#66): those whose references name it by its loaded model, its path or
        /// its title stem, exactly as <see cref="AgentAssemblyReferences.HolderReferences.BlockerFor"/> matches them. Holders with a
        /// reference they could not read depend on everything (<see cref="DependsOnAnything"/>) and are not listed here. The reverse
        /// edges are built once per map, in time linear in the references.
        /// </summary>
        internal IReadOnlyCollection<string> DependentsOf(string targetRef)
        {
            BuildEdges();
            return _dependents!.TryGetValue(targetRef, out var holders) ? holders : [];
        }

        /// <summary>Whether a document could depend on any other: it has a reference it could not read, or the map did not read it.</summary>
        internal bool DependsOnAnything(string documentRef)
        {
            BuildEdges();
            return _blocking!.Contains(documentRef) || Array.TrueForAll(_holders, holder => holder.DocumentRef != documentRef);
        }

        private void BuildEdges()
        {
            if (_dependents is not null)
                return;
            var byIdentity = _holders.ToDictionary(holder => holder.Identity, holder => holder.DocumentRef);
            var byPath = new Dictionary<string, List<string>>(PathIdentity.Comparer);
            var byStem = new Dictionary<string, List<string>>(PathIdentity.Comparer);
            foreach (var holder in _holders)
            {
                if (holder.Document.Path.Length != 0)
                    Add(byPath, holder.Document.Path, holder.DocumentRef);
                Add(byStem, Path.GetFileNameWithoutExtension(holder.Document.Title), holder.DocumentRef);
            }
            _dependents = new(StringComparer.Ordinal);
            _blocking = new(StringComparer.Ordinal);
            foreach (var holder in _holders)
            {
                foreach (var reference in holder.References.References)
                {
                    if (reference.Blocks)
                    {
                        _blocking.Add(holder.DocumentRef);
                        continue;
                    }
                    if (reference.Model is { } model && byIdentity.TryGetValue(model, out var loaded))
                        Depend(loaded, holder.DocumentRef);
                    foreach (var name in reference.Names.Where(name => name.Length != 0))
                    {
                        var index = Path.IsPathFullyQualified(name) ? byPath : byStem;
                        var key = Path.IsPathFullyQualified(name) ? name : Path.GetFileNameWithoutExtension(name);
                        if (index.TryGetValue(key, out var targets))
                            foreach (var target in targets)
                                Depend(target, holder.DocumentRef);
                    }
                }
            }

            static void Add(Dictionary<string, List<string>> index, string key, string documentRef)
            {
                if (!index.TryGetValue(key, out var list))
                    index[key] = list = [];
                list.Add(documentRef);
            }

            void Depend(string target, string holder)
            {
                if (target == holder)
                    return;
                if (!_dependents!.TryGetValue(target, out var holders))
                    _dependents[target] = holders = new(StringComparer.Ordinal);
                holders.Add(holder);
            }
        }
    }

    internal static void RequireNoIncomingReferences(ISldWorks app, ModelDoc2 model, UiDocumentScope identities,
        IEnumerable<string> exclude, CancellationToken cancel)
    {
        var target = identities.Identify(model);
        var ignored = exclude.ToHashSet(StringComparer.Ordinal);
        var docs = FindOpen(app);
        try
        {
            foreach (var doc in docs)
            {
                cancel.ThrowIfCancellationRequested();
                if (identities.Identify(doc.Model).Identity == target.Identity || ignored.Contains(doc.State.DocumentRef))
                    continue;
                if (AgentAssemblyReferences.CloseBlocker(doc.Model, target, identities, cancel) is { } why)
                    throw new IOException($"'{target.Title}' was retained because '{doc.State.Title}' could depend on it: {why}.");
            }
        }
        finally
        {
            foreach (var doc in docs)
                ComObjects.Release(doc.Model);
        }
    }

    internal static JsonObject Cleanup(ISldWorks app, AgentCleanupActRequest request, DataRoot data,
        Func<bool> isHolding, Action<ChangeBoundary> boundary, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel,
        Action<JobFinding>? report = null, StageTiming? timing = null, CleanupStageBudget? budget = null,
        CleanupTimingJournal? ownershipJournal = null, Func<bool>? wasInputReleased = null, OwnedStageGuard? stages = null,
        Func<string?>? findBusy = null)
    {
        JobMeasurements.SetRoute("cleanup");
        var interruption = new CleanupInterruptionEvidence(request.Plan.OrderedArtifacts());
        try
        {
            return RunCleanup(app, request, data, isHolding, boundary, hidden, report, timing, budget,
                ownershipJournal, interruption, wasInputReleased, stages, findBusy, cancel);
        }
        catch (Exception error) when (error is CleanupStageInterrupted { InputWasReleased: true } ||
            error is OperationCanceledException && cancel.IsCancellationRequested)
        {
            var reason = error is OperationCanceledException ? "cooperative-stop" : "input-released";
            foreach (var finding in interruption.Findings(timing?.LastStartedCallSite ?? "cleanup", reason, isHolding()))
                report?.Invoke(finding);
            throw;
        }
    }

    private static JsonObject RunCleanup(ISldWorks app, AgentCleanupActRequest request, DataRoot data,
        Func<bool> isHolding, Action<ChangeBoundary> boundary, HiddenDoc<ModelDoc2> hidden,
        Action<JobFinding>? report, StageTiming? timing, CleanupStageBudget? budget,
        CleanupTimingJournal? ownershipJournal, CleanupInterruptionEvidence interruption, Func<bool>? wasInputReleased,
        OwnedStageGuard? stages, Func<string?>? findBusy, CancellationToken cancel)
    {
        using var elapsed = timing?.Measure("cleanup");
        StartStage("recheck");
        RequireHold("cleanup");
        var ownershipInventory = OwnershipInventory(app);
        interruption.ObserveOpen(ownershipInventory.Select(artifact => artifact.Document));
        ownershipJournal?.RefreshOwnershipInventory(ownershipInventory);
        RequireHold("recheck.inspectCleanup");
        var rechecking = JobMeasurements.Phase("recheck");
        var current = InspectCleanup(app, request.Plan.Request, timing?.At("recheck"), comparePartGeometry: true, budget,
            isHolding, wasInputReleased, interruption, stages, cancel);
        rechecking.Dispose();
        if (!current.OrderedArtifacts().SequenceEqual(request.Plan.OrderedArtifacts()) ||
            !(current.RetainedArtifacts ?? []).SequenceEqual(request.Plan.RetainedArtifacts ?? []) ||
            !SameDispositions(current, request.Plan) || !SafetyWaivers.SameAs(current.Waivers, request.Plan.Waivers))
            throw new IOException("Cleanup ownership changed after approval. The artifacts were retained.");

        var scope = current.OrderedArtifacts().ToArray();
        var checkpoints = new List<AgentDocumentCheckpoint>();
        // SPEC/11 §6.6: checked checkpoints stay in close order among themselves; an artifact whose proof was waived gets an unverified
        // copy (or, after the user confirmed, none) instead.
        var checkedRefs = new List<string>();
        var unverified = new Dictionary<string, AgentUnverifiedCopy>(StringComparer.Ordinal);
        using var dataRoot = OutputDirectory.Pin(data.Root, FileObjectIdentity.ReadDirectory(data.Root));
        using var backupsRoot = dataRoot.CreateChild(Path.GetFileName(data.BackupsDir), allowExisting: true);
        using var backupDirectory = backupsRoot.CreateChild(request.ChangeId);
        var backupRoot = backupDirectory.Path;
        using var pinnedCheckpoints = new OwnedCleanupCheckpoint.Collection();
        try
        {
            for (var index = 0; index < scope.Length; index++)
                CaptureBackup(scope[index], index);
        }
        catch (CleanupBudgetStop stop)
        {
            stop.Checkpoints = VerifyCompletedCheckpoints(stop);
            if (checkpoints.Count == 0 && stop.IncompleteCheckpoint is null)
                OwnedCleanupCheckpoint.RetireDirectory(backupsRoot, backupDirectory, request.ChangeId, stop);
            throw;
        }
        catch
        {
            ReportVerifiedCheckpoints();
            throw;
        }

        CleanupBudgetCheckpoint[] VerifyCompletedCheckpoints(CleanupBudgetStop? stop = null)
        {
            var verified = new List<CleanupBudgetCheckpoint>();
            for (var index = 0; index < checkpoints.Count; index++)
            {
                var checkpoint = checkpoints[index];
                var pinned = pinnedCheckpoints.Items[index];
                var artifactRef = checkedRefs[index];
                try
                {
                    pinned.RequirePublished(checkpoint);
                    verified.Add(new(artifactRef, checkpoint.CheckpointId, checkpoint.CopyPath, pinned.ManifestPath, checkpoint.Sha256));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    var problem = new CleanupUnverifiedCheckpoint(artifactRef, pinned.DirectoryPath, error.Message);
                    stop?.UnverifiedCheckpoints.Add(problem);
                    ReportIncomplete(problem);
                }
            }
            return [.. verified];
        }

        void ReportVerifiedCheckpoints()
        {
            var verified = VerifyCompletedCheckpoints();
            interruption.VerifyCheckpoints(verified);
            foreach (var checkpoint in verified)
                report?.Invoke(new("cleanupCheckpointVerified", checkpoint.ManifestPath,
                    JsonSerializer.Serialize(checkpoint, JsonSerializerOptions.Web)));
        }

        void ReportIncomplete(CleanupUnverifiedCheckpoint checkpoint) =>
            report?.Invoke(new("cleanupCheckpointIncomplete", checkpoint.DirectoryPath,
                JsonSerializer.Serialize(checkpoint, JsonSerializerOptions.Web)));

        void CaptureBackup(AgentDocumentArtifact artifact, int position)
        {
            using var phase = JobMeasurements.Phase("backup");
            var artifactTiming = timing?.At(artifact.ArtifactRef).At("backup");
            using var backedUp = artifactTiming?.Measure("backupArtifact");
            StartStage("backup", artifact.ArtifactRef);
            RequireHold("backup.backupArtifact");
            var witness = _registry!.Artifacts[artifact.ArtifactRef];
            var disposition = current.DispositionOf(artifact.ArtifactRef);
            if (disposition.Copy == AgentCleanupDisposition.NoCopy)
                return;
            if (disposition.Copy == AgentCleanupDisposition.Unverified)
            {
                try
                {
                    var copy = UnverifiedLiveCopy.Save(app, artifact.Document, Path.Combine(backupRoot, AgentUnverifiedCopy.CleanupFolder(position)),
                        () => RequireHold("backup.unverifiedCopy"), witness.WithCheckpointCopy);
                    unverified[artifact.ArtifactRef] = copy;
                    report?.Invoke(new("cleanupCopyUnverified", copy.CopyPath,
                        $"An unverified copy of '{artifact.Document.Title}' was saved for manual recovery. It was not compared to the live document."));
                }
                catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException)
                {
                    // SPEC/11 §6.6 item 2: nothing is closed; the next cleanup of this artifact asks the user to close it without a copy.
                    witness.CopyFailed = true;
                    throw new IOException($"No copy of '{artifact.Document.Title}' could be saved, so nothing was closed. " +
                        "A new cleanup request asks the user to confirm closing it without a copy. " + error.Message, error);
                }
                return;
            }
            var requireBudget = interruption.TrackBudget(budget?.For(artifact, witness.CaptureContentMilliseconds, isHolding, wasInputReleased), "backup");
            var assembly = artifact.Document.Type == (int)swDocumentTypes_e.swDocASSEMBLY;
            var staging = new OwnedCleanupCheckpoint(backupDirectory, artifact.ArtifactRef, assembly);
            pinnedCheckpoints.Items.Add(staging);
            var checkedStage = "backup.captureCheckpoint";
            try
            {
                var checkpoint = assembly
                    ? CaptureAssemblyCleanupCheckpoint(app, artifact.Document, hidden, HoldForBackup, witness,
                        artifactTiming, requireBudget, staging, cancel)
                    : CaptureCheckpoint(app, artifact.Document, backupRoot, hidden, HoldForBackup, witness.WithCheckpointCopy, cancel,
                        ownedArtifact: true, timing: artifactTiming, requireBudget: requireBudget, staging: staging);
                checkpoints.Add(checkpoint);
                checkedRefs.Add(artifact.ArtifactRef);
            }
            catch (CleanupBudgetStop stop)
            {
                staging.Retire(stop, () => !Inventory(app).Any(item =>
                    PathIdentity.Comparer.Equals(item.Path, staging.CopyPath)));
                if (stop.IncompleteCheckpoint is { } incomplete)
                    ReportIncomplete(new(artifact.ArtifactRef, incomplete, stop.RetirementFailure ?? "Retirement was not verified."));
                throw;
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException && cancel.IsCancellationRequested)
                    interruption.RecordCheckedStage(checkedStage);
                ReportIncomplete(new(artifact.ArtifactRef, staging.DirectoryPath,
                    "The private native copy and manifest were not verified. " + error.Message));
                throw;
            }

            void HoldForBackup(string stage)
            {
                checkedStage = "backup." + stage;
                RequireHold(checkedStage);
            }
        }

        HashSet<AgentDocumentState> expectedInventory;
        IncomingReferenceMap incoming;
        var retainedInputs = new List<string>();
        using var ui = new UiDocumentScope();
        try
        {
            StartStage("writeManifest");
            RequireHold("writeManifest");
            if (VerifyCompletedCheckpoints().Length != checkpoints.Count)
                throw new IOException("A private checkpoint could not be verified before publishing the cleanup manifest.");
            AtomicFile.Write(Path.Combine(backupRoot, "cleanup.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.ChangeId,
                request.Plan,
                checkpoint = checkpoints.FirstOrDefault(),
                checkpoints,
                unverifiedCopies = unverified.Count == 0 ? null : unverified.Values.ToArray(),
            }, JsonSerializerOptions.Web), flushToDisk: true, overwrite: false);

            expectedInventory = Inventory(app).ToHashSet();
            interruption.ObserveOpen(expectedInventory);
            incoming = timing.Time("readIncomingReferences", () => IncomingReferenceMap.Build(app, ui, cancel));
            using (timing?.Measure("actingBoundary"))
            {
                StartStage("actingBoundary");
                RequireHold("actingBoundary");
                boundary(ChangeBoundary.Acting);
            }
            for (var index = 0; index < scope.Length; index++)
                CloseArtifact(index);
            StartStage("verifyingBoundary");
            timing.Time("verifyingBoundary", () => boundary(ChangeBoundary.Verifying));
        }
        catch (CleanupBudgetStop stop)
        {
            stop.Checkpoints = VerifyCompletedCheckpoints(stop);
            throw;
        }
        catch
        {
            ReportVerifiedCheckpoints();
            throw;
        }

        var closed = scope.Select(artifact => new { artifact.ArtifactRef, document = artifact.Document, disposition = "closed" });
        return JsonSerializer.SerializeToNode(new
        {
            outcome = "success",
            stage = "verified",
            actDispatched = true,
            request.ChangeId,
            request.PlanHash,
            current.Route,
            current.RecoveryGuarantee,
            checkpointId = checkpoints.FirstOrDefault()?.CheckpointId,
            checkpoint = checkpoints.FirstOrDefault(),
            // SPEC/11 §6.6: with proof waived, the copies are listed per artifact in close order, null where it has none of that kind.
            checkpoints = current.Dispositions is null ? (object)checkpoints
                : scope.Select(artifact => checkedRefs.IndexOf(artifact.ArtifactRef) is var at and >= 0 ? checkpoints[at] : null).ToArray(),
            unverifiedCopies = current.Dispositions is null ? null : scope.Select(artifact => unverified.GetValueOrDefault(artifact.ArtifactRef)).ToArray(),
            recoveryLevel = current.RecoveryLevel,
            artifacts = closed,
            current.RetainedArtifacts,
            retainedComponentInputs = retainedInputs,
        }, JsonSerializerOptions.Web)!.AsObject();

        void CloseArtifact(int index)
        {
            using var phase = JobMeasurements.Phase("close");
            var artifact = scope[index];
            var artifactTiming = timing?.At(artifact.ArtifactRef).At("beforeClose");
            using var checkedClose = BeginCleanupCloseCheck(artifactTiming,
                () => StartStage("close", artifact.ArtifactRef), () => RequireHold("beforeClose.closeArtifact"));
            var document = artifact.Document;
            var isAssembly = document.Type == (int)swDocumentTypes_e.swDocASSEMBLY;
            var witness = _registry!.Artifacts[artifact.ArtifactRef];
            string[] later = [.. scope.Skip(index + 1).Select(item => item.Document.DocumentRef)];
            if (current.DispositionOf(artifact.ArtifactRef).Copy != AgentCleanupDisposition.Checked)
            {
                CloseWaived(artifact, witness, artifactTiming, later);
                return;
            }
            var checkedAt = checkedRefs.IndexOf(artifact.ArtifactRef);
            var checkpoint = checkpoints[checkedAt];
            var pinned = pinnedCheckpoints.Items[checkedAt];
            var requireBudget = interruption.TrackBudget(budget?.For(artifact, witness.CaptureContentMilliseconds, isHolding, wasInputReleased));
            using (artifactTiming?.Measure("validateCheckpointBytes"))
            {
                if (checkpoint.Document != document || checkpoint.SourceDisk is not null)
                    throw new IOException("The checkpoint no longer matches the approved live identity or state.");
                pinned.RequirePublished(checkpoint);
            }
            if (isAssembly)
                ValidateAssemblyCleanupCheckpoint(app, checkpoint, artifactTiming, requireBudget, cancel);

            if (!expectedInventory.SetEquals(Inventory(app)))
                throw new IOException("The open inventory changed during cleanup. Remaining artifacts were kept.");
            RequireUniqueCloseAlias([.. expectedInventory], document);
            var workerInputs = witness.WorkerAssemblyInputs;
            using (var live = Resolve(app, document.DocumentRef))
            {
                if (!isAssembly && live.State != document)
                    throw new IOException("The checkpoint no longer matches the approved live identity, state or verified copy.");
                witness.RequireUnchanged(live.Model, cancel, artifactTiming?.At("beforeReferenceInspection"),
                    checkpointContentSha256: isAssembly ? null : checkpoint.LiveContentSha256, requireBudget: requireBudget);
                if (!isAssembly)
                    RequireUnchangedSinceComparison(document, Observe(app, live.Model), witness.RequireNoMutationBeforeClose);
                CloseSteer? steer = null;
                try
                {
                    CloseUnchangedArtifact(
                        inspectReferences: () =>
                        {
                            artifactTiming.Time("inspectIncomingReferences", () =>
                                incoming.Require(ui.Identify(live.Model), [], OpenDocuments()));
                            pinned.RequirePublished(checkpoint);
                        },
                        requireUnchanged: () =>
                        {
                            // #66: bring the close's landing and the artifact forward first, so every check below and the final hold and
                            // mutation gate run after the activations.
                            steer = artifactTiming.Time("steerClose", () =>
                                CloseSteer.Prepare(app, document, later, incoming, expectedInventory, findBusy,
                                    () => RequireHold("beforeClose.steerClose"), InputHeld, report));
                            if (isAssembly)
                                witness.RequireUnchanged(live.Model, cancel, artifactTiming?.At("afterReferenceInspection"),
                                    requireBudget: requireBudget);
                            RequireUnchangedSinceComparison(document, Observe(app, live.Model), witness.RequireNoMutationBeforeClose);
                            RequireHold("beforeClose.requireUnchanged");
                        },
                        requireNoMutationNotices: () =>
                        {
                            ownershipJournal?.RecordOwnershipMutation(document.DocumentRef);
                            RequireHold("beforeClose.closeAfterFinalChecks");
                            witness.RequireNoMutationBeforeClose();
                        },
                        close: () => steer!.Close(() => interruption.BeginClose(artifact.ArtifactRef)), timing: artifactTiming);
                }
                catch
                {
                    steer?.Restore();
                    throw;
                }
            }
            FinishClose(artifact, workerInputs, artifactTiming);
        }

        // SPEC/11 §6.6 item 1: an artifact whose proof was waived closes in the state the plan approved: the same identity, stamp and
        // save flag right before the close, still unreferenced, after its unverified copy (or, confirmed by the user, none).
        void CloseWaived(AgentDocumentArtifact artifact, OwnedArtifact witness, StageTiming? artifactTiming, string[] later)
        {
            var document = artifact.Document;
            if (unverified.GetValueOrDefault(artifact.ArtifactRef) is { } copy &&
                !string.Equals(FileFingerprint.Read(copy.CopyPath).Sha256, copy.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"The unverified copy of '{document.Title}' changed before the close. Remaining artifacts were kept.");
            if (!expectedInventory.SetEquals(Inventory(app)))
                throw new IOException("The open inventory changed during cleanup. Remaining artifacts were kept.");
            RequireUniqueCloseAlias([.. expectedInventory], document);
            using (var live = Resolve(app, document.DocumentRef))
            {
                if (live.State != document)
                    throw new IOException($"'{document.Title}' changed after the cleanup was approved. Remaining artifacts were kept.");
                artifactTiming.Time("inspectIncomingReferences", () => incoming.Require(ui.Identify(live.Model), [], OpenDocuments()));
                // #66: steer before the final hold and state checks, so they run after the activations.
                var steer = artifactTiming.Time("steerClose", () =>
                    CloseSteer.Prepare(app, document, later, incoming, expectedInventory, findBusy,
                        () => RequireHold("beforeClose.steerClose"), InputHeld, report));
                try
                {
                    RequireHold("beforeClose.closeAfterFinalChecks");
                    if (Observe(app, live.Model) != document)
                        throw new IOException($"'{document.Title}' changed after the cleanup was approved. Remaining artifacts were kept.");
                }
                catch
                {
                    steer.Restore();
                    throw;
                }
                ownershipJournal?.RecordOwnershipMutation(document.DocumentRef);
                steer.Close(() => interruption.BeginClose(artifact.ArtifactRef));
            }
            FinishClose(artifact, witness.WorkerAssemblyInputs, artifactTiming);
        }

        bool InputHeld() => isHolding() && wasInputReleased?.Invoke() != true;

        // The documents still open in this pass: holders that closed with an earlier artifact no longer hold anything.
        HashSet<string> OpenDocuments() => expectedInventory.Select(item => item.DocumentRef).ToHashSet(StringComparer.Ordinal);

        void FinishClose(AgentDocumentArtifact artifact, AgentDocumentState[] workerInputs, StageTiming? artifactTiming)
        {
            using var phase = JobMeasurements.Phase("snapshotDiff");
            var document = artifact.Document;
            using (artifactTiming?.Measure("verifyClosed"))
            {
                var observed = Inventory(app);
                expectedInventory.Remove(document);
                // SolidWorks may unload a read-only dependency when its last assembly closes.
                expectedInventory.ExceptWith(workerInputs.Where(input =>
                    observed.All(item => item.DocumentRef != input.DocumentRef)));
                if (!expectedInventory.SetEquals(observed))
                    throw new IOException($"SolidWorks could not prove it closed exactly '{document.Title}'. Remaining artifacts were kept.");
            }
            interruption.VerifyClosed(artifact.ArtifactRef);
            report?.Invoke(new("artifactClosed", artifact.ArtifactRef, document.Title));
            foreach (var input in workerInputs)
            {
                if (expectedInventory.Contains(input))
                    CloseReleasedInput(input, artifactTiming?.At(input.DocumentRef));
                else if (expectedInventory.Any(item => item.DocumentRef == input.DocumentRef))
                {
                    retainedInputs.Add(input.Path);
                    report?.Invoke(new("componentInputRetained", input.Path, "The worker-opened input is visible or its state changed."));
                }
            }
        }
        void CloseReleasedInput(AgentDocumentState expected, StageTiming? inputTiming)
        {
            try
            {
                RequireHold("beforeClose.releaseComponentInput");
                using var input = Resolve(app, expected.DocumentRef);
                if (input.State != expected || !input.Model.IsOpenedReadOnly())
                    throw new IOException("The original hidden read-only input state changed.");
                RequireNoIncomingReferences(app, input.Model, ui, [], cancel);
                using (inputTiming?.Measure("closeAfterFinalChecks"))
                {
                    RequireHold("beforeClose.releaseComponentInput.closeAfterFinalChecks");
                    var inventory = Inventory(app);
                    RequireUniqueCloseAlias(inventory, expected);
                    if (!expectedInventory.SetEquals(inventory) || Observe(app, input.Model) != expected ||
                        !input.Model.IsOpenedReadOnly())
                        throw new IOException("The original hidden read-only input state changed.");
                    RequireHold("beforeClose.releaseComponentInput.closeAfterFinalChecks");
                    app.CloseDoc(expected.Title);
                }
                using (inputTiming?.Measure("verifyClosed"))
                {
                    var after = Inventory(app);
                    if (expectedInventory.SetEquals(after))
                        throw new IOException("SolidWorks still holds this worker-opened input.");
                    expectedInventory.Remove(expected);
                    if (!expectedInventory.SetEquals(after))
                        throw new IOException("The open inventory changed beyond the worker-opened input.");
                }
                report?.Invoke(new("componentInputClosed", expected.Path, "Released the unchanged, unreferenced read-only input."));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (!expectedInventory.SetEquals(Inventory(app)))
                    throw;
                retainedInputs.Add(expected.Path);
                report?.Invoke(new("componentInputRetained", expected.Path, error.Message));
            }
        }

        void StartStage(string stage, string? memberRef = null)
        {
            try
            {
                stages?.Start(stage, memberRef);
            }
            catch (Exception error) when (error is CleanupStageInterrupted { InputWasReleased: true } or OperationCanceledException)
            {
                interruption.RecordCheckedStage(stage);
                throw;
            }
        }

        void RequireHold(string stage)
        {
            try
            {
                if (budget is not null)
                    budget.RequireAvailable(isHolding, wasInputReleased);
                else
                    CleanupStageBudget.RequireAvailable(null, isHolding, wasInputReleased, cancel);
            }
            catch (Exception error) when (error is CleanupStageInterrupted { InputWasReleased: true } or OperationCanceledException)
            {
                interruption.RecordCheckedStage(stage);
                throw;
            }
        }
    }
}
