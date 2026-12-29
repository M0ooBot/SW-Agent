using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What a checkpoint capture read of the live part before its copy, which the capture itself proved the part still held afterwards.
/// A first save compares its saved file against it instead of reading the part again (SPEC/12).
/// </summary>
internal sealed class CheckpointBaseline : IDisposable
{
    internal string? Content { get; private set; }
    internal LiveStepGeometry? Geometry { get; private set; }
    internal int BodyCount { get; private set; }

    internal void Retain(string content, LiveStepGeometry? geometry, int bodyCount) =>
        (Content, Geometry, BodyCount) = (content, geometry, bodyCount);

    public void Dispose() => Geometry?.Dispose();
}

internal static partial class AgentDocuments
{
    internal static AgentDocumentCheckpoint CaptureCheckpoint(ISldWorks app, AgentDocumentState expected,
        string checkpointRoot, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel) =>
        CaptureCheckpoint(app, expected, checkpointRoot, hidden, null, null, cancel);

    internal static AgentDocumentCheckpoint CaptureCheckpoint(ISldWorks app, AgentDocumentState expected,
        string checkpointRoot, HiddenDoc<ModelDoc2> hidden, Action<string>? requireHold, Action<string, Action>? saveCopy,
        CancellationToken cancel, bool ownedArtifact = false, StageTiming? timing = null,
        CleanupStageGuard? requireBudget = null, OwnedCleanupCheckpoint? staging = null,
        FirstSavePartProof? saveSetProof = null, string? diskPath = null, CheckpointBaseline? keep = null) =>
        CaptureCheckpointWithInput(requireHold, checkInput =>
        {
            using var phase = JobMeasurements.Phase("backup");
            // diskPath: where the saved file is read when the document's path goes through a waived reparse point (SPEC/11 §6.7).
            var disk = diskPath ?? expected.Path;
            using var elapsed = timing?.Measure("captureCheckpoint");
            checkInput("captureCheckpoint");

            // Owned cleanup and first-save sets compare Equation Driven Curves, can prove the solid through native
            // Booleans, and recognize an unchanged reopened curve's zero-origin full clamped knot support.
            using var document = Resolve(app, expected.DocumentRef);
            if (document.State != expected)
                throw new IOException("The live document changed after its scope was observed.");
            RequireCheckpointPart(document.Model, expected);
            var initialDisk = disk.Length == 0 ? null : LivePartWritePreflight.ReadFile(disk);
            var initialInventory = Inventory(app);
            var initialActive = ActiveReference(app);
            var baseline = CleanupStageBudget.ReadContent(timing, Guard, "readBaselineContent",
                () => ReadCaptureContent(document.Model, expected.Configuration!, cancel, ownedArtifact));
            var kind = BodyCount((PartDoc)document.Model);
            var baselineHash = ContentHash(baseline);
            saveSetProof?.RequireApproved(document.State, kind, baseline, baselineHash);
            using var baselineGeometry = new CheckpointGeometry(kind == 0 ? null :
                timing.Time("captureBaselineGeometry", () =>
                {
                    checkInput("captureBaselineGeometry");
                    return LiveStepGeometry.Capture((PartDoc)document.Model);
                }));
            var geometry = baselineGeometry.Value;

            var id = staging?.Id ?? "checkpoint-" + Guid.NewGuid().ToString("N");
            var directory = staging?.DirectoryPath ?? Path.Combine(checkpointRoot, id);
            if (staging is null)
                Directory.CreateDirectory(directory);
            var path = staging?.CopyPath ?? Path.Combine(directory, id + ".sldprt");
            if (Path.Exists(path))
                throw new IOException("The private native checkpoint destination is occupied.");
            checkInput("saveCopy");
            if (saveCopy is null)
                SaveCopy();
            else
                saveCopy(path, SaveCopy);

            checkInput("sealSavedCopy");
            var captured = staging?.SealSavedCopy() ?? FlushAndReadCopy();
            if (captured.Length == 0)
                throw new IOException("SolidWorks produced an empty native checkpoint.");
            checkInput("withHiddenCopy");
            var rebased = 0;
            using (timing?.Measure("withHiddenCopy"))
            {
                _ = hidden.With(path, copy =>
                {
                    checkInput("reopen");
                    var comparison = CompareCheckpointCopy(document.Model, copy, expected, kind, geometry, baseline, ownedArtifact,
                        cancel, timing?.At("compareCopy"), Guard);
                    checkInput("compareCopy");
                    if (comparison.Mismatches.Length != 0)
                        throw new IOException(CopyMismatchMessage(comparison.Mismatches));
                    rebased = comparison.Rebased;
                    return true;
                }, cancel, allowedOpenWarnings: 0, timing: timing?.At("hiddenCopy"),
                    beforeOpen: () => Guard("reopen", CleanupNativeOperation.Reopen));
            }

            checkInput("readFinalLiveContent");
            if (Observe(app, document.Model) != expected)
                throw new IOException($"The live document '{expected.Title}' changed during native capture verification.");
            var finalContent = CleanupStageBudget.ReadContent(timing, Guard, "readFinalLiveContent",
                () => ReadCheckpointContent(document.Model, expected.Configuration!, cancel, ownedArtifact));
            checkInput("readFinalLiveContent");
            if (finalContent != baseline)
                throw new IOException(LiveMismatchMessage(expected.Title,
                    ["content mismatch: " + FirstContentDifference(baseline, finalContent, includeSketchName: true)]));
            if (geometry?.Matches((PartDoc)document.Model, allowBooleanProof: ownedArtifact,
                    timing: timing?.At("finalLiveGeometry"), requireBudget: Guard) == false ||
                (initialDisk is not null && LivePartWritePreflight.ReadFile(disk) != initialDisk) ||
                ActiveReference(app) != initialActive ||
                !initialInventory.ToHashSet().SetEquals(Inventory(app)) ||
                (staging is null && LivePartWritePreflight.ReadFile(path) != captured))
                throw new IOException("The checkpoint or SolidWorks state changed during native capture verification.");

            checkInput("publishCheckpoint");
            var checkpoint = new AgentDocumentCheckpoint(id, expected, ManualRecovery, path, captured.Sha256,
                baselineHash, initialDisk,
                [
                    "native copy reopened with the source configuration",
                    "feature inventory, displayed dimensions, custom properties and supported sketch geometry and relations matched",
                    .. FullSupportObservation(rebased),
                    kind == 0 ? "both parts reported zero bodies" : ownedArtifact
                        ? "single solid topology matched with in-place coincidence or native Boolean proof"
                        : "single solid topology and in-place coincidence matched",
                    "live identity, stamp, dirty state, active document and inventory were preserved",
                    initialDisk is null ? "the source remained untitled" : "the source disk identity and bytes were unchanged",
                ],
                ["independent comparison covers the listed observations. Detailed definitions of arbitrary features and transient UI state are outside that coverage.",
                    .. SuppressedObservationGap(baseline), .. LivePartStructure.UnreadRelationGap(baseline)]);
            if (staging is null)
                AtomicFile.Write(Path.Combine(directory, "checkpoint.json"),
                    JsonSerializer.SerializeToUtf8Bytes(checkpoint, JsonSerializerOptions.Web), flushToDisk: true);
            else
                staging.Publish(checkpoint);
            if (saveSetProof is not null)
                saveSetProof.Retain(checkpoint, baseline, baselineGeometry.Take(), kind, rebased);
            else
                keep?.Retain(baseline, baselineGeometry.Take(), kind);
            return checkpoint;

            WriteFileState FlushAndReadCopy()
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                    file.Flush(flushToDisk: true);
                return LivePartWritePreflight.ReadFile(path);
            }

            void Guard(string stage, CleanupNativeOperation operation)
            {
                checkInput(stage);
                requireBudget?.Invoke(stage, operation);
            }

            void SaveCopy()
            {
                using var saveElapsed = timing?.Measure("saveCopy");
                var extension = document.Model.Extension;
                try
                {
                    int errors = 0, warnings = 0;
                    const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
                    // The timing start can write to disk. Recheck the hold before dispatching the save.
                    Guard("saveCopy", CleanupNativeOperation.Save);
                    var saved = extension.SaveAs3(path, 0, (int)options, null, null, ref errors, ref warnings);
                    checkInput("saveCopy");
                    if (!saved || errors != 0 || warnings != 0)
                        throw new IOException($"SolidWorks could not capture the private native checkpoint ({errors}/{warnings}).");
                }
                finally { ComObjects.Release(extension); }
            }
        }, cancel);

    /// <summary>The observation gap a checkpoint states for the suppressed features of its content; none without one.</summary>
    internal static string[] SuppressedObservationGap(string content)
    {
        var count = Items((JsonNode.Parse(content) as JsonObject)?["Structure"]?["Features"])
            .Count(row => Text(row).EndsWith(LivePartStructure.SuppressedMarker, StringComparison.Ordinal));
        return count == 0 ? [] :
        [
            FormattableString.Invariant($"suppressed features: {count}. Their definitions beyond name, type, order, dimensions and sketches were not compared."),
        ];
    }

    private static AgentDocumentCheckpoint CaptureCheckpointWithInput(Action<string>? requireHold,
        Func<Action<string>, AgentDocumentCheckpoint> capture, CancellationToken cancel)
    {
        var checkedStage = "captureCheckpoint";
        try
        {
            return capture(CheckInput);
        }
        catch (Exception failure) when (failure is not (CleanupStageInterrupted or CleanupBudgetStop) &&
            !ComErrors.IsDisconnect(failure) && !ComErrors.IsServerFault(failure))
        {
            // Native work may throw after the hold is released. Preserve a disconnect or server
            // fault even when input was released, and otherwise recheck the interrupted call site.
            CheckInput(checkedStage);
            throw;
        }

        void CheckInput(string stage)
        {
            checkedStage = stage;
            requireHold?.Invoke(stage);
            cancel.ThrowIfCancellationRequested();
        }
    }

    internal static void ValidateCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint, CancellationToken cancel = default) =>
        ValidateCheckpoint(app, checkpoint, ownedArtifact: false, cancel);

    /// <summary>Validates a checkpoint whose document's saved file is read at <paramref name="diskPath"/> (SPEC/11 §6.7 item 2).</summary>
    internal static void ValidateCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint, string? diskPath) =>
        ValidateCheckpoint(app, checkpoint, ownedArtifact: false, default, diskPath: diskPath);

    private sealed class CheckpointGeometry(LiveStepGeometry? value) : IDisposable
    {
        internal LiveStepGeometry? Value { get; private set; } = value;

        internal LiveStepGeometry? Take()
        {
            var retained = Value;
            Value = null;
            return retained;
        }

        public void Dispose() => Value?.Dispose();
    }

    /// <summary>Revalidates a checkpoint, opting into equation curves for owned cleanup and first-save sets.</summary>
    internal static void ValidateCheckpoint(ISldWorks app, AgentDocumentCheckpoint checkpoint, bool ownedArtifact,
        CancellationToken cancel, StageTiming? timing = null, FirstSavePartProof? saveSetProof = null, string? diskPath = null)
    {
        using var phase = JobMeasurements.Phase("reopenedCopy");
        using var reads = JobCommandScope.Reads();
        using var elapsed = timing?.Measure("validateCheckpoint");
        using var live = Resolve(app, checkpoint.Document.DocumentRef);
        if (live.State != checkpoint.Document ||
            LivePartWritePreflight.ReadFile(checkpoint.CopyPath).Sha256 != checkpoint.Sha256 ||
            (checkpoint.SourceDisk is not null && LivePartWritePreflight.ReadFile(diskPath ?? live.State.Path) != checkpoint.SourceDisk) ||
            !ContentMatches() || Observe(app, live.Model) != checkpoint.Document)
            throw new IOException("The checkpoint no longer matches the approved live identity, state or verified copy.");

        bool ContentMatches()
        {
            var content = timing.Time("readValidationContent",
                () => ReadCheckpointContent(live.Model, live.State.Configuration!, cancel, ownedArtifact));
            var matches = ContentHash(content) == checkpoint.LiveContentSha256;
            if (!matches)
                saveSetProof?.RefuseChangedContent(content);
            return matches;
        }
    }

    internal static void RequireCheckpointPart(ModelDoc2 model, AgentDocumentState state)
    {
        if (model is not PartDoc || !state.Visible || string.IsNullOrEmpty(state.Configuration) ||
            ComObjects.AsStrings(model.GetConfigurationNames()) is not [var config] || config != state.Configuration)
            throw SafetyRules.Attach(new IOException("The native checkpoint requires a visible part with one configuration."),
                SafetyRules.BackupCheckpointPreconditions);
        var extension = model.Extension;
        try
        {
            // Name the first unmet condition by kind and count only; the referenced paths stay private.
            var (unmet, rule) = extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt
                    ? ("it needs a rebuild", SafetyRules.BackupCheckpointPreconditions) :
                extension.GetWhatsWrongCount() is var whatsWrong and not 0
                    ? ($"it has {whatsWrong} What's Wrong entries", SafetyRules.BackupCheckpointPreconditions) :
                extension.ListExternalFileReferencesCount() is var external and not 0
                    ? ($"it has {external} external references", SafetyRules.BackupCheckpointExternalReferences) :
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length is var dependencies and not 0
                    ? ($"it reports {dependencies} file dependency entries", SafetyRules.BackupCheckpointExternalReferences) : (null, null);
            if (unmet is not null)
                throw SafetyRules.Attach(new IOException($"The native checkpoint needs a fully rebuilt part without diagnostics or external references: {unmet}."),
                    rule!);
        }
        finally { ComObjects.Release(extension); }
    }

    private static string? ActiveReference(ISldWorks app)
    {
        var active = app.ActiveDoc;
        try { return active is ModelDoc2 model ? Observe(app, model).DocumentRef : null; }
        finally { ComObjects.Release(active); }
    }

    internal static int BodyCount(PartDoc part)
    {
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swAllBodies, false));
        try { return bodies.Length; }
        finally
        {
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
    }

    /// <summary>
    /// <see cref="ReadCheckpointContent(ModelDoc2, string, CancellationToken, bool)"/> for a checkpoint capture: geometry the
    /// comparison cannot verify refuses as <see cref="SafetyRules.BackupCheckpointUnverifiableGeometry"/> (SPEC/11 §4.2). Verification,
    /// cleanup proof and restore use the untagged reader.
    /// </summary>
    internal static string ReadCaptureContent(ModelDoc2 model, string configuration, CancellationToken cancel, bool ownedArtifact = false)
    {
        try { return ReadCheckpointContent(model, configuration, cancel, ownedArtifact); }
        catch (IOException unverifiable) when (LivePartStructure.IsUnverifiableGeometry(unverifiable))
        {
            SafetyRules.Attach(unverifiable, SafetyRules.BackupCheckpointUnverifiableGeometry);
            throw;
        }
    }

    /// <summary>
    /// The geometry refusal for a caller that keeps no weaker copy (SPEC/11 §6.5 gives one to live edits, live saves and first saves
    /// only): no mode change gets past it, so it is not reported as overridable, and it says what would.
    /// </summary>
    internal static IOException WithoutWeakerCopy(IOException unverifiable, string next) =>
        SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException($"{unverifiable.Message} {next}", unverifiable),
            SafetyRules.BackupCheckpointUnverifiableGeometry));

    /// <summary>The compared feature, property, dimension and sketch content of a part. With <c>ownedArtifact</c> it also
    /// records 2D Equation Driven Curves for owned cleanup and first-save sets. The content of a part without splines
    /// is identical either way.</summary>
    internal static string ReadCheckpointContent(ModelDoc2 model, string configuration, CancellationToken cancel,
        bool ownedArtifact = false) =>
        ReadCheckpointContent(model, configuration, ownedArtifact ? SplineRecord.Exact : SplineRecord.Refused, cancel);

    private static string ReadCheckpointContent(ModelDoc2 model, string configuration, SplineRecord splines,
        CancellationToken cancel) => ReadCheckpointContent(model, configuration, splines, null, out _, cancel);

#if DEBUG
    /// <summary>Debug only, for the comparison job and tests: how often the one walk on this thread gave way to the two.</summary>
    [ThreadStatic] internal static int OneWalkFallbacks;
#endif

    internal readonly record struct CheckpointContentVariants(string? Raw, string? TiltedCopy);

    private static string ReadCheckpointContent(ModelDoc2 model, string configuration, SplineRecord splines,
        LivePartStructure.NativeCurveEvidence? evidence, out CheckpointContentVariants variants, CancellationToken cancel,
        bool sketchArrays = false)
    {
        using var reads = JobCommandScope.Reads();
        var (content, structure) = (CheaperReads.Uses(CheaperRead.OneWalk) ? InOneWalk() : null) ?? InTwoWalks();
        var dimensions = content.Dimensions
            .Select(row => new ReadModelContent.ReadDimension(WithoutDocument(row.Name), LivePartStructure.Unsigned(row.Value)))
            .OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Value).ToArray();
        variants = new(
            evidence is { HasCurves: true, RawStructure: { } rawStructure } ? Serialize(rawStructure) : null,
            evidence?.TiltedCopyStructure is { } tiltedCopy ? Serialize(tiltedCopy) : null);
        return Serialize(structure);

        (ReadModelContent, LivePartStructure) InTwoWalks() => (ReadModelContent.Capture(model, configuration, cancel),
            LivePartStructure.Capture(model, cancel, compareRelations: true, splines: splines, evidence: evidence,
                recordSuppressed: true, sketchArrays: sketchArrays));

        // Both walks visit the same features in the same order, so one walk fills both.
        (ReadModelContent, LivePartStructure)? InOneWalk()
        {
            var forget = evidence?.Mark();
            try
            {
                using var collected = new ReadModelContent.Collector(cancel);
                var walked = LivePartStructure.Capture(model, cancel, compareRelations: true, splines: splines, evidence: evidence,
                    recordSuppressed: true, sketchArrays: sketchArrays, visited: collected.Visit);
                return (collected.Finish(model, configuration), walked);
            }
            catch (Exception refused) when (refused is IOException or InvalidOperationException)
            {
                // A refusal names what the two walks would have met first, and keeps their rules and limits: let them say it.
                // What this walk recorded of the curves is not used again.
                forget?.Invoke();
#if DEBUG
                OneWalkFallbacks++;
#endif
                return null;
            }
        }

        string Serialize(LivePartStructure captured) => JsonSerializer.Serialize(new
        {
            content.Features,
            content.Properties,
            Dimensions = dimensions,
            Structure = captured.Unsigned(),
        });
    }

    /// <summary>With <c>sketchArrays</c>, for two reads of the same live part only: the sketches are read from SolidWorks' arrays
    /// where those cover them, and their rows are in another form.</summary>
    internal static string ReadAssemblyPartContent(ModelDoc2 model, string configuration, string partName, SplineRecord splines,
        CancellationToken cancel, bool sketchArrays = false) =>
        ReadAssemblyPartContent(model, configuration, partName, splines, evidence: null, out _, cancel, sketchArrays);

    internal static string ReadAssemblyPartContent(ModelDoc2 model, string configuration, string partName, SplineRecord splines,
        LivePartStructure.NativeCurveEvidence? evidence, out CheckpointContentVariants variants, CancellationToken cancel,
        bool sketchArrays = false)
    {
        try
        {
            return ReadCheckpointContent(model, configuration, splines, evidence, out variants, cancel, sketchArrays);
        }
        catch (IOException error)
        {
            throw new IOException($"The assembly component part '{partName}' could not be verified. {error.Message}", error);
        }
    }

    private static string WithoutDocument(string name)
    {
        var separator = name.LastIndexOf('@');
        return separator > name.IndexOf('@') ? name[..separator] : name;
    }

    internal static string ContentHash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    // ---- Reopened copy comparison --------------------------------------------------------------------------------
    //
    // A refusal names each failed comparison and, for content, the first difference by section, row position, kind
    // and field. Numeric differences report only their size.

    internal const string CopyMismatchPrefix =
        "The reopened native checkpoint does not match the observed live feature, sketch and body evidence";

    private const int MaxDetailLength = 2000;

    /// <summary>The failed comparisons of a reopened copy. <c>Rebased</c> counts the Equation Driven Curves the copy
    /// matched only with its zero-origin full-support native range read at the absolute knot support
    /// (<see cref="LivePartStructure.FullSupportOrigin"/>); it is zero unless the copy matched.</summary>
    internal readonly record struct CopyComparison(string[] Mismatches, int Rebased);

    internal sealed class CheckpointLiveMismatch(string title, string detail)
        : IOException(LiveMismatchMessage(title, [detail]));

    internal static string CopyMismatchMessage(IReadOnlyList<string> mismatches) =>
        MismatchMessage(CopyMismatchPrefix, mismatches);

    internal static string LiveMismatchMessage(string title, IReadOnlyList<string> mismatches) =>
        MismatchMessage($"The live document '{title}' does not match the observed live feature, sketch and body evidence", mismatches);

    private static string MismatchMessage(string prefix, IReadOnlyList<string> mismatches)
    {
        var detail = string.Join("; ", mismatches);
        if (detail.Length > MaxDetailLength)
            detail = detail[..MaxDetailLength] + " ...";
        return $"{prefix}: {detail}.";
    }

    internal static CopyComparison CompareCheckpointCopy(ModelDoc2 live, ModelDoc2 copy, AgentDocumentState expected, int kind,
        LiveStepGeometry? geometry, string baseline, bool ownedArtifact, CancellationToken cancel, StageTiming? timing = null,
        CleanupStageGuard? requireBudget = null, Action<LiveStepGeometry.CoincidenceObservation>? observeCoincidence = null)
    {
        using var reads = JobCommandScope.Reads();
        if (copy is not PartDoc copiedPart)
            return new(["the copy did not reopen as a part"], 0);
        var mismatches = new List<string>();
        var configuration = KitReader.ActiveConfigurationOf(copy, DocType.Part);
        if (configuration != expected.Configuration)
            mismatches.Add("the copy reopened in a different configuration");
        var bodies = BodyCount(copiedPart);
        if (bodies != kind)
            mismatches.Add(FormattableString.Invariant($"body count {kind} in the live part but {bodies} in the copy"));
        else if (geometry is not null)
        {
            try
            {
                if (!geometry.Matches(copiedPart, allowBooleanProof: ownedArtifact, timing: timing?.At("geometry"),
                    requireBudget: requireBudget, observeCoincidence: observeCoincidence))
                    mismatches.Add("native geometry mismatch: the solids did not match in place");
            }
            catch (IOException)
            {
                mismatches.Add("native geometry comparison unavailable");
            }
        }
        if (configuration is null)
            return new([.. mismatches, "content was not compared because the copy reported no active configuration"], 0);

        var rebased = 0;
        try
        {
            var evidence = ownedArtifact ? new LivePartStructure.NativeCurveEvidence(copy: true, collectTrace: false) : null;
            CheckpointContentVariants copyVariants = default;
            var actual = CleanupStageBudget.ReadContent(timing, requireBudget, "readReopenedContent", () =>
                ReadCheckpointContent(copy, configuration, ownedArtifact ? SplineRecord.Exact : SplineRecord.Refused,
                    evidence, out copyVariants, cancel));
            var firstMatch = MatchReopenedContent(baseline, actual, copyVariants);
            if (firstMatch.Mismatch is { } mismatch)
            {
                mismatches.Add(mismatch);
            }
            else if (copyVariants.Raw is { } rawCopy)
            {
                var liveEvidence = new LivePartStructure.NativeCurveEvidence(copy: false, collectTrace: false);
                CheckpointContentVariants liveVariants = default;
                var liveContent = CleanupStageBudget.ReadContent(timing, requireBudget, "readLiveCopyBaselineContent", () =>
                    ReadCheckpointContent(live, expected.Configuration!, SplineRecord.Exact, liveEvidence, out liveVariants, cancel));
                RequireStableLiveReread(expected.Title, baseline, liveContent, changedRawRange: false);
                if (liveVariants.Raw is not { } rawLive)
                    throw new CheckpointLiveMismatch(expected.Title, "the raw native curve readings were unavailable");
                if (rawLive != rawCopy || firstMatch.UseTiltedCopy)
                {
                    // Either side can report a different raw origin. Check native traces and bind both first raw reads.
                    var identity = FullSupportIdentity(live, copy, expected.Configuration!, configuration, baseline,
                        rawLive, rawCopy, firstMatch.UseTiltedCopy, expected.Title, timing?.At("fullSupportIdentity"), requireBudget, cancel);
                    if (identity.Mismatch is null)
                        rebased = identity.Rebased;
                    else
                        mismatches.Add(identity.Mismatch);
                }
            }
        }
        catch (IOException error) when (error is not CheckpointLiveMismatch && !ComErrors.IsDisconnect(error) &&
            !ComErrors.IsServerFault(error))
        {
            mismatches.Add("the content could not be read for comparison");
        }
        return new([.. mismatches], mismatches.Count == 0 ? rebased : 0);
    }

    internal static (string? Mismatch, bool UseTiltedCopy) MatchReopenedContent(string baseline, string copyContent,
        CheckpointContentVariants copyVariants)
    {
        if (copyContent == baseline)
            return (null, false);
        if (copyVariants.TiltedCopy == baseline)
            return (null, true);
        return ("content mismatch: " + FirstContentDifference(baseline, copyContent, includeSketchName: true), false);
    }

    /// <summary>Checks a reopened copy whose canonical or tilted-copy candidate matched despite different raw ranges.
    /// Both parts are read again with their native traces, and the first raw reads bind the second reads.</summary>
    internal static (string? Mismatch, int Rebased) FullSupportIdentity(ModelDoc2 live, ModelDoc2 copy,
        string liveConfiguration, string copyConfiguration, string baseline, string firstRawLive, string firstRawCopy,
        bool useTiltedCopy, string liveTitle, StageTiming? timing, CleanupStageGuard? requireBudget, CancellationToken cancel)
    {
        var liveEvidence = new LivePartStructure.NativeCurveEvidence(copy: false);
        var copyEvidence = new LivePartStructure.NativeCurveEvidence(copy: true, useTiltedCopyRule: useTiltedCopy);
        CheckpointContentVariants liveVariants = default, copyVariants = default;
        var liveContent = CleanupStageBudget.ReadContent(timing, requireBudget, "readLiveContent",
            () => ReadCheckpointContent(live, liveConfiguration, SplineRecord.Exact, liveEvidence, out liveVariants, cancel));
        RequireStableLiveReread(liveTitle, baseline, liveContent, firstRawLive != liveVariants.Raw);
        var copyContent = CleanupStageBudget.ReadContent(timing, requireBudget, "readReopenedContent",
            () => ReadCheckpointContent(copy, copyConfiguration, SplineRecord.Exact, copyEvidence, out copyVariants, cancel));
        return ReopenedFullSupportVerdict(baseline, liveEvidence, firstRawCopy, copyVariants.Raw,
            useTiltedCopy ? copyVariants.TiltedCopy : copyContent, copyEvidence);
    }

    /// <summary>Accepts differing raw reads only when both remain stable, the canonical contents equal the baseline
    /// and the native length and points match. Counts only the reopened copy's rebased zero-origin ranges.</summary>
    internal static (string? Mismatch, int Rebased) FullSupportVerdict(string baseline, string liveContent,
        LivePartStructure.NativeCurveEvidence live, string firstRawLive, string? rawLive,
        string firstRawCopy, string? rawCopy, string? copyContent, LivePartStructure.NativeCurveEvidence copy) =>
        LiveRereadMismatch(baseline, liveContent, firstRawLive != rawLive) is { } liveMismatch
            ? (liveMismatch, 0)
            : ReopenedFullSupportVerdict(baseline, live, firstRawCopy, rawCopy, copyContent, copy);

    private static (string? Mismatch, int Rebased) ReopenedFullSupportVerdict(string baseline,
        LivePartStructure.NativeCurveEvidence live, string firstRawCopy, string? rawCopy, string? copyContent,
        LivePartStructure.NativeCurveEvidence copy)
    {
        const string canonical = "with the native ranges at their canonical full clamped knot support";
        if (firstRawCopy != rawCopy)
            return ("the reopened copy read differently when read again", 0);
        if (copyContent is null)
            return ("the reopened copy no longer reported the verified full-support range", 0);
        if (copyContent != baseline)
            return ($"{canonical}: {FirstContentDifference(baseline, copyContent)}", 0);
        if (LivePartStructure.NativeCurveEvidence.Difference(live, copy) is { } trace)
            return ($"{canonical}, native curve trace: {trace}", 0);
        return (null, copy.Rebased);
    }

    private static void RequireStableLiveReread(string title, string baseline, string liveContent, bool changedRawRange)
    {
        if (LiveRereadMismatch(baseline, liveContent, changedRawRange) is { } mismatch)
            throw new CheckpointLiveMismatch(title, mismatch);
    }

    private static string? LiveRereadMismatch(string baseline, string liveContent, bool changedRawRange) =>
        liveContent != baseline
            ? "the live part read differently when read again: " + FirstContentDifference(baseline, liveContent, includeSketchName: true)
            : changedRawRange ? "the live part reported different native ranges when read again" : null;

    /// <summary>The checkpoint observation for a copy that matched only with rebased curves; none when no curve was.</summary>
    internal static string[] FullSupportObservation(int curves) => curves == 0 ? [] :
    [
        FormattableString.Invariant($"the copy reported the native parameter range of {curves} Equation Driven Curve(s) as ") +
        "[0, last knot - first knot] of the full clamped knot support; each matched the live curve at the canonical " +
        "range [first knot, last knot] with matching equation definition and sketch end points, bitwise equal " +
        FormattableString.Invariant($"control points and knots, and the native length and {LivePartStructure.TraceSamples} ") +
        "evaluated points across each side's own range equal at 12 decimals",
    ];

    // ---- First content difference --------------------------------------------------------------------------------

    /// <summary>The first difference between two <see cref="ReadCheckpointContent(ModelDoc2, string, CancellationToken, bool)"/>
    /// contents: its section, row position, row kind and field, then the other sections that also differ.</summary>
    internal static string FirstContentDifference(string liveContent, string copyContent, bool includeSketchName = false)
    {
        JsonObject? live, copy;
        try
        {
            live = JsonNode.Parse(liveContent) as JsonObject;
            copy = JsonNode.Parse(copyContent) as JsonObject;
        }
        catch (JsonException)
        {
            return "unreadable content";
        }
        if (live is null || copy is null)
            return "unreadable content";
        (string Name, JsonNode? Live, JsonNode? Copy, Func<List<JsonNode?>, List<JsonNode?>, string> First)[] sections =
        [
            ("feature inventory", live["Features"], copy["Features"], ByPosition),
            ("custom properties", live["Properties"], copy["Properties"], PropertyDifference),
            ("dimensions", live["Dimensions"], copy["Dimensions"], DimensionDifference),
            ("feature tree", (live["Structure"] as JsonObject)?["Features"], (copy["Structure"] as JsonObject)?["Features"],
                ByPosition),
            ("sketch geometry and relations", (live["Structure"] as JsonObject)?["Sketches"],
                (copy["Structure"] as JsonObject)?["Sketches"], (a, b) =>
                    SketchDifference([.. a.Select(Text)], [.. b.Select(Text)], includeSketchName)),
        ];
        var differing = sections.Where(section => !JsonNode.DeepEquals(section.Live, section.Copy)).ToList();
        if (differing.Count == 0)
            return liveContent == copyContent ? "none" : "content layout";
        var (name, before, after, first) = differing[0];
        var text = $"{name}: {first(Items(before), Items(after))}";
        return differing.Count == 1 ? text : text + "; also differs: " + string.Join(", ", differing.Skip(1).Select(item =>
            includeSketchName && item.Name == "sketch geometry and relations"
                ? $"{item.Name}: {item.First(Items(item.Live), Items(item.Copy))}" : item.Name));
    }

    private static List<JsonNode?> Items(JsonNode? node) => node is JsonArray array ? [.. array] : [];

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? "null";

    private static string Text(JsonObject row, string name) => Text(row[name]);

    private static int FirstDifference(List<JsonNode?> live, List<JsonNode?> copy)
    {
        var index = 0;
        while (index < live.Count && index < copy.Count && JsonNode.DeepEquals(live[index], copy[index]))
            index++;
        return index;
    }

    private static string ByPosition(List<JsonNode?> live, List<JsonNode?> copy)
    {
        var index = FirstDifference(live, copy);
        return index == copy.Count ? FormattableString.Invariant($"position {index} only in the live part")
            : index == live.Count ? FormattableString.Invariant($"position {index} only in the copy")
            : FormattableString.Invariant($"position {index} differs") + (OnlySuppression(live[index], copy[index]) ? " in suppression" : "");
    }

    // Whether two differing feature rows, of either inventory, differ only in being suppressed.
    private static bool OnlySuppression(JsonNode? live, JsonNode? copy)
    {
        if (live is JsonObject before && copy is JsonObject after)
        {
            var (left, right) = (before.DeepClone().AsObject(), after.DeepClone().AsObject());
            return left.Remove("Suppressed") && right.Remove("Suppressed") && JsonNode.DeepEquals(left, right);
        }
        var (first, second) = (Text(live), Text(copy));
        return first == second + LivePartStructure.SuppressedMarker || second == first + LivePartStructure.SuppressedMarker;
    }

    private static string PropertyDifference(List<JsonNode?> live, List<JsonNode?> copy)
    {
        var index = FirstDifference(live, copy);
        if (index == live.Count || index == copy.Count || live[index] is not JsonObject before || copy[index] is not JsonObject after ||
            Text(before, "Configuration") != Text(after, "Configuration") || Text(before, "Name") != Text(after, "Name"))
            return ByPosition(live, copy);
        string[] fields = [.. PropertyFields.Where(field => !JsonNode.DeepEquals(before[field], after[field]))];
        return fields.Length == 0 ? ByPosition(live, copy)
            : FormattableString.Invariant($"position {index}: ") + string.Join(", ", fields).ToLowerInvariant() + " differs";
    }

    private static readonly string[] PropertyFields = ["Value", "Type", "Linked"];

    private static string DimensionDifference(List<JsonNode?> live, List<JsonNode?> copy)
    {
        var index = FirstDifference(live, copy);
        if (index == live.Count || index == copy.Count || live[index] is not JsonObject before || copy[index] is not JsonObject after ||
            Text(before, "Name") != Text(after, "Name"))
            return ByPosition(live, copy);
        return FormattableString.Invariant($"position {index} value differs by ") + Delta(Text(before, "Value"), Text(after, "Value"));
    }

    private static string SketchDifference(string[] live, string[] copy, bool includeSketchName)
    {
        var index = 0;
        while (index < live.Length && index < copy.Length && live[index] == copy[index])
            index++;
        // The sketch that holds the first difference is the last header of the common prefix.
        var header = index == 0 ? -1
            : Array.FindLastIndex(live, index - 1, index, row => row.StartsWith("sketch|", StringComparison.Ordinal));
        var where = header < 0 ? FormattableString.Invariant($"row {index}")
            : FormattableString.Invariant($"sketch row {index - header} (position {index})");
        if (includeSketchName)
        {
            const string prefix = "sketch|";
            var sketch = index < live.Length && live[index].StartsWith(prefix, StringComparison.Ordinal) ? live[index] :
                header >= 0 ? live[header] : index < copy.Length && copy[index].StartsWith(prefix, StringComparison.Ordinal)
                    ? copy[index] : null;
            if (sketch is not null)
                where = $"Sketch '{sketch[prefix.Length..]}', {where}";
        }
        if (index == live.Length && index == copy.Length)
            return "sketch row layout differs";
        if (index == copy.Length)
            return $"{where}: {RowKind(live[index])} row only in the live part";
        if (index == live.Length)
            return $"{where}: {RowKind(copy[index])} row only in the copy";
        var (before, after) = (live[index], copy[index]);
        if (RowKind(before) != RowKind(after))
            return $"{where}: live {RowKind(before)} row, copy {RowKind(after)} row";
        var left = before.Split('|', ';');
        var right = after.Split('|', ';');
        var field = 0;
        while (field < left.Length && field < right.Length && left[field] == right[field])
            field++;
        if (field == left.Length || field == right.Length)
            return $"{where} ({RowKind(before)}): a different number of fields";
        return $"{where} ({RowKind(before)}): {FieldName(left, field)} differs" +
            (IsNumber(left[field]) && IsNumber(right[field]) ? " by " + Delta(left[field], right[field]) : "");
    }

    /// <summary>The kind of a sketch row, with no captured names or values.</summary>
    private static string RowKind(string row)
    {
        var fields = row.Split('|');
        return fields[0] switch
        {
            "sketch" or "plane" or "line" or "arc" or "circle" or "spline" => fields[0],
            // The rows of a sketch read from SolidWorks' arrays.
            "ends" => "line",
            "curve" => "arc",
            "relation" when fields.Length > 1 && int.TryParse(fields[1], CultureInfo.InvariantCulture, out var type) =>
                $"relation ({LivePartStructure.RelationName(type)})",
            var head when IsNumber(head) => "point",
            _ => "unrecognized",
        };
    }

    // The fields that follow each keyword of a sketch row, as LivePartStructure writes them; the last name repeats.
    private static readonly Dictionary<string, string[]> RowFields = new(StringComparer.Ordinal)
    {
        ["sketch"] = ["sketch name"],
        ["plane"] = ["sketch plane transform"],
        ["line"] = ["construction flag", .. Repeat("start point", 3), "end point"],
        ["arc"] = ["construction flag", .. Repeat("centre", 3), "radius", "direction", .. Repeat("start point", 3), "end point"],
        ["circle"] = ["construction flag", .. Repeat("centre", 3), "radius"],
        ["spline"] = ["construction flag"],
        ["ends"] = ["construction flag", .. Repeat("start point", 3), "end point"],
        ["curve"] = ["construction flag", .. Repeat("centre", 3), .. Repeat("start point", 3), .. Repeat("end point", 3), "direction"],
        ["equation"] = ["equation text", "equation range start", "equation range end", "angle range flag", "equation rotation",
            "equation x offset", "equation y offset", "start lock", "end lock"],
        ["points"] = ["spline point coordinate"],
        ["handles"] = ["handle count"],
        ["bspline"] = ["native curve type", "native start parameter", "native end parameter", "native closure",
            "native dimension", "native order", "native control point count", "native knot count"],
        ["controls"] = ["native control points"],
        ["knots"] = ["native knots"],
        ["relation"] = ["relation type", "relation suppression"],
        ["segment"] = ["entity identifier"],
        ["point"] = ["entity identifier", "entity identifier", "point coordinate"],
    };

    private static string[] Repeat(string name, int count) => [.. Enumerable.Repeat(name, count)];

    /// <summary>Names a field of a tokenized sketch row by the nearest keyword before it. A relation field also names
    /// its entity.</summary>
    internal static string FieldName(string[] fields, int index)
    {
        var keyword = index;
        while (keyword >= 0 && !RowFields.ContainsKey(fields[keyword]))
            keyword--;
        if (keyword < 0)
            return "point coordinate";
        var names = RowFields[fields[keyword]];
        var offset = index - keyword;
        var name = offset == 0 ? fields[keyword] + " marker" : names[Math.Min(offset, names.Length) - 1];
        if (fields[0] != "relation" || index < 3)
            return name;
        var entity = fields.Take(index + 1).Skip(3).Count(field => field is "segment" or "point");
        return FormattableString.Invariant($"entity {entity} ") + name;
    }

    private static bool IsNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static string Delta(string live, string copy) =>
        double.TryParse(live, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
        double.TryParse(copy, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            ? FormattableString.Invariant($"{Math.Abs(a - b):G3}")
            : "of an unreadable size";
}
