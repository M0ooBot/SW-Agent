using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>The internal STA action for a confirmed, single-leaf standalone STEP export.</summary>
internal static class ClosedStepAct
{
    internal static JsonObject Run(WriteActRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Action<ChangeBoundary> acknowledge, Action<IDocumentExportRuntime, ScriptParams> execute,
        Action<JobFinding> reportFinding, CancellationToken cancel, Action? beforeImport = null, Action? afterImport = null)
    {
        var plan = request.Plan;
        if (plan.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The approved SolidWorks process generation is no longer attached.");
        var app = (ISldWorks)instance.App;
        var revision = app.RevisionNumber();
        var service = plan.ServiceOpenStep;
        if (service is not null && (service.Revision != revision || plan.LiveSourceToken is null ||
                !service.Matches(request.ChangeId, request.OwnerSessionId)))
            throw new IOException("The attached SolidWorks revision or change does not match the recorded service STEP provenance.");
        foreach (var capability in StepRevisionQualification.ExportCapabilities(plan))
            if (StepRevisionQualification.Refusal(revision, capability) is { } refusal)
                throw SafetyRules.Attach(new IOException(refusal), StepRevisionQualification.RefusalRule(revision, capability)!);
        using var live = plan.LiveSourceToken is null ? null : LiveStepSource.Take(plan, instance);
#if DEBUG && HOLD_OFF_PROBE
        OpenStepRecoveryProbe.PauseBeforeStaleBackup(request, instance, cancel);
#endif
        Recheck(verifyClosedDependencies: !plan.ImportsPart, cancel);
        live?.RequireUnchanged(app, cancel);
        if (plan.OutputTree is null)
            RequireOutputTree(plan.OutputFolder, plan.FileName, plan.ExistingOutput is not null);

        using var backup = NewBackupDirectory(data, request.ChangeId);
        var work = backup.Path;
        using var output = OutputDirectory.Pin(plan.OutputFolder, Identity(plan.OutputIdentity));
        RequireSpace(work, plan);
        using var snapshot = ClosedPartSnapshot.Capture(plan.Source, Identity(plan.SourceState.Identity), work, cancel, neutral: plan.ImportsPart);
        if (snapshot.Baseline.Length != plan.SourceState.Length ||
            !snapshot.Baseline.Sha256.Equals(plan.SourceState.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The approved source bytes changed before backup.");
        using var tree = plan.OutputTree is null ? null : StepOutputBackup.Capture(output, backup, plan.FileName,
            new HashSet<FileObjectIdentity> { snapshot.Baseline.Identity }, plan.OutputTree, cancel);
        using var scriptObservation = RequireScriptOutputObservation(plan, cancel);
        var transaction = new StepOutputChange(output, backup, plan.FileName);
        var manifest = transaction.BackUp(request.ChangeId, plan.Source, snapshot.Baseline, snapshot.BackupState, snapshot.ModifiedUtc,
            ExistingState(plan.ExistingOutput), tree);

        using var ui = new UiDocumentScope();
        var before = CaptureSession(app, ui, cancel, journal: journal);
        if (plan.ImportsPart)
            ClosedNeutralImport.RequireEmpty(app);
        RequireOriginal(snapshot, cancel);
        live?.RequireUnchanged(app, cancel);
        CheckTree(plan.ExistingOutput is not null, requireApproved: true, cancel);
        acknowledge(ChangeBoundary.Acting);

        var runtime = new ExportRuntime(instance, caller, plan, snapshot, hidden, backup, journal,
            new JournaledPreferences(new SldWorksSettings(app), journal), beforeImport, afterImport, live, cancel);
        var scriptValues = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [plan.ImportsPart ? "source" : plan.ScriptRoles?.Targets ?? "targets"] = plan.ImportsPart || plan.ScriptRoles?.SingleTarget == true
                ? plan.Source : Array.AsReadOnly(new[] { plan.Source }),
            [plan.ScriptRoles?.Output ?? "output"] = plan.OutputFolder,
            ["fileName"] = plan.FileName,
        };
        if (plan.StepProtocol is { } protocol)
            scriptValues["stepProtocol"] = protocol;
        try
        {
            execute(runtime, new ScriptParams(scriptValues));
            if (runtime.Denied)
                throw new IOException("The C# body attempted a Kit operation outside its approved export grant.");
            if (!runtime.Staged)
                throw new IOException("The approved C# body did not stage its output.");
            snapshot.VerifyCopies();
            CheckSession(cancel);
            RequireOriginal(snapshot, cancel);
            if (scriptObservation is not null)
                RequireCompleteScriptObservation(scriptObservation.Verify(cancel), reportFinding);
        }
        catch
        {
            RecordFailedAct();
            throw;
        }
        var protectedFindings = new HashSet<JobFinding>();
        try
        {
            manifest = transaction.Publish(manifest,
                () => CheckBeforePublication(plan.ExistingOutput is not null),
                () => CheckBeforePublication(destinationPresent: false),
                expectedStage: runtime.StageState);
#if DEBUG && HOLD_OFF_PROBE
            OpenStepRecoveryProbe.PauseAfterPublication(request, instance, backup, manifest, cancel);
#endif
            acknowledge(ChangeBoundary.Verifying);
            RequirePublicationEvidence(plan.Source, snapshot.VerifyCopies, ReportProtectedFailure);
            RequirePublicationEvidence("(session)", () => CheckSession(CancellationToken.None), ReportProtectedFailure);
            manifest = transaction.Verify(manifest, () =>
            {
                tree?.VerifyArchive(CancellationToken.None);
                CheckTree(present: true, requireApproved: false, CancellationToken.None);
                RequirePublicationEvidence("(session)", () => CheckSession(CancellationToken.None), ReportProtectedFailure);
                RequirePublicationEvidence(plan.Source, () => RequireOriginal(snapshot, CancellationToken.None), ReportProtectedFailure);
            });
        }
        catch
        {
            InspectFailedWrite(plan.Source, () => RequireOriginal(snapshot, CancellationToken.None), ReportProtectedFailure);
            InspectFailedWrite("(session)", () => RequireSessionPreserved(CancellationToken.None), ReportProtectedFailure);
            throw;
        }
        var report = transaction.Report(manifest);
        AddPackageProvenance(report, plan.Package, request.PlanHash);
        report["verification"] = new JsonObject
        {
            ["sourceObservation"] = "continuous",
            ["sessionPreserved"] = true,
            ["stepHashMatched"] = true,
            ["geometryImported"] = plan.ImportsPart,
            ["outputTree"] = tree is null ? "selected leaf only" : "approved inventory, verified backups and final comparison",
            ["outputNamespaceCoverage"] = scriptObservation is null
                ? "sampled without checking transient unrelated names"
                : "continuous through body execution, sampled during gate publication",
        };
        if (live is not null)
        {
            report["summary"] = "Exported the open part's unsaved solid without saving the source.";
            report["verification"]!["sourceOpen"] = true;
            report["verification"]!["privateSolidMatchedLive"] = true;
        }
        if (runtime.ImportVolume is { } volume)
        {
            report["summary"] = "Created a verified independent native part from STEP.";
            report["verification"]!["volumeM3"] = volume;
        }
        return report;

        void RecordFailedAct()
        {
            var destination = Path.Combine(plan.OutputFolder, plan.FileName);
            InspectFailedWrite(plan.Source, () => RequireOriginal(snapshot, CancellationToken.None), reportFinding);
            InspectFailedWrite(destination, () =>
            {
                using var current = output.Find(plan.FileName) is null ? null : output.OpenForBackup(plan.FileName);
                if (current?.State != ExistingState(plan.ExistingOutput))
                    ReportUnreconciledOutput(new("changedDuringJob", destination,
                        "The selected output changed before the gate started publication."));
            }, reportFinding);
            if (tree is not null)
                InspectFailedWrite(plan.OutputFolder, () =>
                {
                    foreach (var finding in tree.FindChanges(CancellationToken.None))
                        ReportUnreconciledOutput(finding);
                }, reportFinding);
            if (scriptObservation is not null)
                InspectFailedWrite(plan.OutputFolder, () =>
                {
                    foreach (var finding in scriptObservation.Verify(CancellationToken.None))
                    {
                        ReportUnreconciledOutput(new(finding.Kind == FileObservationFindingKind.CoverageLost
                            ? "outputCoverageLost" : "changedDuringJob", finding.Path, finding.Evidence));
                    }
                }, reportFinding);
            InspectFailedWrite("(session)", () => CheckSession(CancellationToken.None), reportFinding);
        }

        void ReportUnreconciledOutput(JobFinding finding)
        {
            reportFinding(Unreconciled(finding.Path, finding.Detail));
            reportFinding(finding);
        }

        void ReportProtectedFailure(JobFinding finding)
        {
            if (protectedFindings.Add(finding))
                reportFinding(finding);
        }

        void Recheck(bool verifyClosedDependencies, CancellationToken token)
        {
            if (live is null)
                RecheckOwnership(plan.Instance, plan.ImportsPart ? [] : [plan.Source], plan.OutputFolder, instance, data,
                    verifyClosedDependencies, token, plan.ImportsPart ? plan.Source : null);
            else
                WritePreflight.RecheckLiveStepOwnership(plan, instance, data.Root, token);
        }

        void CheckBeforePublication(bool destinationPresent)
        {
            cancel.ThrowIfCancellationRequested();
            CheckTree(destinationPresent, requireApproved: true, cancel);
            RequirePublicationEvidence("(session)", () => CheckSession(cancel), ReportProtectedFailure);
            RequirePublicationEvidence(plan.Source, () => RequireOriginal(snapshot, cancel), ReportProtectedFailure);
            tree?.RequireCoverage(reportFinding, cancel);
            RequirePublicationEvidence("(session)", () =>
            {
                if (ui.Active(app) != before.Active ||
                    !ui.Inventory(app).Select(document => document.Identity).ToHashSet().SetEquals(before.Models.Keys))
                {
                    var changed = new JobFinding("changedDuringJob", "(session)", "The open documents or activation changed immediately before publication.");
                    reportFinding(changed);
                    throw new IOException(changed.Detail);
                }
            }, ReportProtectedFailure);
            // The source already passed dependency preflight and its continuous observer is still armed.
            RequirePublicationEvidence(plan.Source, () => Recheck(verifyClosedDependencies: false, cancel), ReportProtectedFailure);
        }
        void CheckTree(bool present, bool requireApproved, CancellationToken token) =>
            StepOutputBackup.Check(tree, plan.OutputFolder, plan.FileName, present, requireApproved, reportFinding, token);

        void CheckSession(CancellationToken token)
        {
            try { RequireSessionPreserved(token); }
            catch (SessionChangedException changed)
            {
                reportFinding(new JobFinding("changedDuringJob", changed.Model, changed.Message));
                throw;
            }
        }

        void RequireSessionPreserved(CancellationToken token)
        {
            RequireSession(app, ui, before, token, journal);
            live?.RequireUnchanged(app, token);
        }
    }

    internal static void InspectFailedWrite(string path, Action inspect, Action<JobFinding> report)
    {
        using var phase = JobMeasurements.PhaseUnlessInPhase("snapshotDiff");
#pragma warning disable CA1031 // Diagnostics during unwinding must not replace the original act failure.
        try { inspect(); }
        catch (Exception error)
        {
            var target = error is SessionChangedException changed ? changed.Model : path;
            report(Unreconciled(target, VerifiedReadFindings.Diagnosis(error)));
        }
#pragma warning restore CA1031
    }

    /// <summary>Records a protected-scope comparison failure before allowing output-only recovery.</summary>
    internal static void RequirePublicationEvidence(string path, Action require, Action<JobFinding> report)
    {
#pragma warning disable CA1031 // COM, file, and identity failures all leave protected evidence unverified.
        try { require(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var target = error is SessionChangedException changed ? changed.Model : path;
            report(Unreconciled(target, VerifiedReadFindings.Diagnosis(error)));
            throw;
        }
#pragma warning restore CA1031
    }

    private static JobFinding Unreconciled(string path, string detail) =>
        new("writeScopeUnreconciled", path, detail);

    private static FileWriteObservation? RequireScriptOutputObservation(ClosedStepPlan plan, CancellationToken cancel)
    {
        if (plan.ScriptRoles is null)
            return null;
        var tree = plan.OutputTree ?? throw new IOException("The scripted STEP grant requires a complete approved output inventory.");
        var paths = tree.Where(entry => !entry.IsDirectory).Select(entry => Path.Combine(plan.OutputFolder, entry.RelativePath));
        var folders = tree.Where(entry => entry.IsDirectory).Select(entry => Path.Combine(plan.OutputFolder, entry.RelativePath))
            .Prepend(plan.OutputFolder);
        var observer = FileWriteObservation.ArmTree(paths, folders, cancel);
        try
        {
            observer.CaptureBaseline(cancel);
            return observer;
        }
        catch
        {
            observer.Dispose();
            throw;
        }
    }

    internal static void RequireCompleteScriptObservation(IReadOnlyList<FileObservationFinding> findings, Action<JobFinding> report)
    {
        if (findings.Count == 0)
            return;
        foreach (var finding in findings)
            report(new(finding.Kind == FileObservationFindingKind.CoverageLost ? "outputCoverageLost" : "changedDuringJob",
                finding.Path, finding.Evidence));
        throw new IOException($"Required evidence of unchanged output scope at '{findings[0].Path}' was lost before publication. " +
            "The filesystem observation does not identify the writer.");
    }

    internal static void AddPackageProvenance(JsonObject report, PackagedFileProvenance? package, string planHash)
    {
        if (package is null)
            return;
        report["scriptId"] = package.Id;
        report["packageVersion"] = package.PackageVersion;
        report["manifestSha256"] = package.ManifestSha256;
        report["scriptSha256"] = package.ScriptSha256;
        report["planHash"] = planHash;
    }

    internal static OutputDirectory NewBackupDirectory(DataRoot data, string changeId)
    {
        using var root = OutputDirectory.Pin(data.Root, FileObjectIdentity.ReadDirectory(data.Root));
        using var backups = root.CreateChild(Path.GetFileName(data.BackupsDir), allowExisting: true);
        return backups.CreateChild(changeId);
    }

    internal static void RecheckOwnership(InstanceRef approved, IReadOnlyList<string> targets, string outputFolder,
        AttachedInstance instance, DataRoot data, bool verifyClosedDependencies, CancellationToken cancel, string? neutralSource = null)
    {
        if (approved != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The approved SolidWorks process generation is no longer attached.");
        var request = new WritePreflightRequest(approved, targets, outputFolder, NeutralSource: neutralSource);
        var current = WritePreflight.Inspect(request, instance, data.Root, verifyClosedDependencies, cancel);
        // The relaxed path of proof.export-ownership is the agent-v1 export's (SPEC/11 §6.3): these rechecks have none.
        if (current["unverifiedOwnership"] is not JsonArray unresolved)
            throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException("Write ownership has not been verified for the full scope."),
                SafetyRules.ProofExportOwnership));
        if (unresolved.Count > 0)
            throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException("Write ownership has not been verified for the full scope: " +
                string.Join("; ", unresolved.Select(item => item!.GetValue<string>()))), SafetyRules.ProofExportOwnership));
        if (!PathIdentity.Comparer.Equals(current["outputFolder"]?.GetValue<string>(), outputFolder))
            throw new IOException("The approved output root changed.");
    }

    internal static void RequireOutputTree(string root, string name, bool present)
    {
        // This first executor changes one leaf and backs up every file in the declared output tree.
        var entries = Directory.GetFileSystemEntries(root);
        var expected = Path.Combine(root, name);
        if (!present ? entries.Length != 0 :
            entries is not [var selected] || !PathIdentity.Comparer.Equals(selected, expected))
            throw new IOException("The approved output tree changed or contains unsupported sibling entries.");
    }

    private static void RequireSpace(string work, ClosedStepPlan plan)
    {
        var backups = checked(plan.SourceState.Length + (plan.OutputTree?.Sum(entry => entry.Length ?? 0) ?? plan.ExistingOutput?.Length ?? 0));
        if (backups > new DriveInfo(Path.GetPathRoot(work)!).AvailableFreeSpace / 2)
            throw new IOException("There is insufficient free space for verified source and output backups.");
    }

    private static void RequireOriginal(ClosedPartSnapshot snapshot, CancellationToken cancel)
    {
        var evidence = snapshot.VerifySource(cancel);
        if (!evidence.IsUnchanged(snapshot.Baseline))
            throw new IOException($"Continuous source coverage failed for '{snapshot.Source}': " +
                string.Join(" ", evidence.Findings.Select(finding => finding.Evidence)));
    }

    internal static FileObjectIdentity Identity(WriteFileIdentity id) => new(id.Volume, id.Low, id.High);

    internal static OutputFileState? ExistingState(WriteFileState? state) => state is null ? null :
        new(Identity(state.Identity), state.Length, state.Sha256.ToUpperInvariant());

    internal sealed class SessionChangedException(string model, string message) : IOException(message)
    {
        internal string Model { get; } = model;
    }

    internal sealed record SessionModel(UiSelection Selection, bool Visible, ReadModelState State);
    internal sealed record SessionState(UiDocument? Active, IReadOnlyDictionary<Guid, SessionModel> Models)
    {
        internal int Count => Models.Count;
    }

    // withoutContent: a document whose content the caller does not compare. Everything else about it is read as for any other.
    // only: the documents to read, for a caller that compares no others.
    internal static SessionState CaptureSession(ISldWorks app, UiDocumentScope ui, CancellationToken cancel,
        SessionState? expected = null, StageTiming? timing = null, WorkerJournal? journal = null, Guid? withoutContent = null,
        IReadOnlySet<Guid>? only = null, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        using var phase = JobMeasurements.PhaseUnlessInPhase("snapshot");
        var started = Stopwatch.GetTimestamp();
        double modelMs = 0, selectionMs = 0;
        var outcome = "failed";
        var (read, dirty) = (0, 0);
        // Every read below is the same with the flag set; only the cost of each call changes (#60).
        using var reads = CommandInProgressScope.Enter(new SldWorksSettings(app), journal);
        var active = ui.Active(app);
        var documents = ComObjects.AsArray(app.GetDocuments());
        JobMeasurements.SetOpenDocuments(documents.Length);
        // SPEC/12 "clean documents": asked about each document before its read. Only when that rule is on is a read left out.
        var rule = CleanDocuments.Current?.Begin(ui, active, documents, cancel);
        try
        {
            var models = new Dictionary<Guid, SessionModel>();
            foreach (var item in documents)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 model)
                    throw new IOException("An open SolidWorks model could not be inspected.");
                if (only is not null && !only.Contains(ui.Identify(model).Identity))
                    continue;
                var probe = rule?.Before(model);
                // The unit settings are read all the same: nothing here rests them on a change notice.
                if (rule?.Keep(probe) is { } unchanged)
                    Accept(model, unchanged.State.Units is { } held && DocumentUnits.Read(model) is var units && units != held
                        ? unchanged with { State = unchanged.State with { Units = units } } : unchanged);
                else
                    Read(model, probe);
            }
            // What was left unread is read after all where something no longer holds once every document has been looked at.
            foreach (var probe in rule?.Conclude() ?? [])
            {
                cancel.ThrowIfCancellationRequested();
                models.Remove(probe.Identity);
                Read(probe.Model, probe);
            }
            if (active != ui.Active(app) || !ui.Inventory(app).Select(document => document.Identity)
                    .Where(identity => only?.Contains(identity) != false).ToHashSet().SetEquals(models.Keys) ||
                (expected is not null && (active != expected.Active || models.Count != expected.Count)))
                throw new SessionChangedException("(session)", "The SolidWorks session or its active document changed during export.");
            outcome = expected is null ? "captured" : "compared";
            return new(active, models);

            void Read(ModelDoc2 model, CleanDocuments.Probe? probe)
            {
                var mark = Stopwatch.GetTimestamp();
                var selection = timing.Time("readSelection", () => UiSelection.Capture(ui, model));
                selectionMs += Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
                var visible = model.Visible;
                CleanDocuments.Current?.Reading(selection.Document.Identity);
                mark = Stopwatch.GetTimestamp();
                var state = timing.Time("readModel", () => ReadModelState.Capture(model, full: true, cancel,
                    content: selection.Document.Identity != withoutContent));
                var readMs = Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
                modelMs += readMs;
                var current = new SessionModel(selection, visible, state);
                rule?.After(probe, current, readMs);
                read++;
                if (state.Dirty)
                    dirty++;
                Accept(model, current);
            }

            void Accept(ModelDoc2 model, SessionModel current)
            {
                var document = current.Selection.Document;
                if (expected is not null &&
                    (!expected.Models.TryGetValue(document.Identity, out var earlier) ||
                    !earlier.State.SameAs(current.State) || earlier.Visible != current.Visible ||
                    !earlier.Selection.Matches(ui, current.Selection, model)))
                    throw new SessionChangedException(document.Title, $"The open SolidWorks model '{document.Title}' changed during export.");
                models.Add(document.Identity, current);
            }
        }
        finally
        {
            rule?.End();
            foreach (var document in documents)
                ComObjects.Release(document);
            JobMeasurements.RecordCapture(Stopwatch.GetElapsedTime(started).TotalMilliseconds, read, dirty);
            SessionTrace.Record("captureSession", Stopwatch.GetElapsedTime(started).TotalMilliseconds, new()
            {
                ["caller"] = $"{Path.GetFileName(callerFile)}:{callerLine}",
                ["documents"] = documents.Length,
                ["outcome"] = outcome,
                ["readModelMs"] = Math.Round(modelMs, 1),
                ["readSelectionMs"] = Math.Round(selectionMs, 1),
                ["readBatch"] = reads is not null,
            });
        }
    }

    internal static void RequireSession(ISldWorks app, UiDocumentScope ui, SessionState expected, CancellationToken cancel,
        WorkerJournal? journal = null, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0)
    {
        using var phase = JobMeasurements.Phase("snapshotDiff");
        _ = CaptureSession(app, ui, cancel, expected, journal: journal, callerFile: callerFile, callerLine: callerLine);
    }

    private sealed class ExportRuntime(AttachedInstance instance, CallerContext caller, ClosedStepPlan plan,
        ClosedPartSnapshot snapshot, HiddenDoc<ModelDoc2> hidden, OutputDirectory work, WorkerJournal journal,
        JournaledPreferences preferences, Action? beforeImport, Action? afterImport, LiveStepSource? live,
        CancellationToken cancel)
        : IDocumentExportRuntime, IDocumentImportRuntime, IPreferenceRuntime
    {
        public ISldWorks App => (ISldWorks)instance.App;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        internal bool Staged => StageState is not null;
        internal OutputFileState? StageState { get; private set; }
        internal double? ImportVolume { get; private set; }
        internal bool Denied { get; private set; }
        private bool _preferenceActive;
        private bool _usedPreference;

        public void ImportStepPart(SwPath source, SwPath destination)
        {
            cancel.ThrowIfCancellationRequested();
            if (!plan.ImportsPart || Staged || !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source) ||
                !PathIdentity.Comparer.Equals(destination.WindowsPath, Path.Combine(plan.OutputFolder, plan.FileName)))
                throw Reject("The STEP import arguments do not match the approved scope.");
            RequireOriginal(snapshot, cancel);
            var leaf = StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, plan.FileName);
            var stage = Path.Combine(work.Path, leaf);
            ImportVolume = ClosedNeutralImport.Stage(instance, journal, hidden, snapshot.Snapshot, stage, cancel, beforeImport, afterImport);
            CaptureStage(leaf);
        }

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw Reject("This write grant only allows the approved file operation.");

        public void WithPreference(PreferenceType type, int id, JsonElement value, Action action)
        {
            if (plan.StepProtocol is not { } approved || _usedPreference || type != PreferenceType.IntegerValue ||
                id != (int)swUserPreferenceIntegerValue_e.swStepAP || !value.TryGetInt32(out var protocol) || protocol != approved)
                throw Reject("This write grant does not allow the requested application preference.");
            _usedPreference = true;
            preferences.With(type, id, value, () =>
            {
                _preferenceActive = true;
                try { action(); }
                finally { _preferenceActive = false; }
            }, cancel);
        }

        public void Export(SwPath source, SwPath destination)
        {
            cancel.ThrowIfCancellationRequested();
            if (plan.ImportsPart || Staged || (plan.StepProtocol is not null && !_preferenceActive) ||
                !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source) ||
                !PathIdentity.Comparer.Equals(destination.WindowsPath, Path.Combine(plan.OutputFolder, plan.FileName)))
                throw Reject("The export arguments or preference scope do not match the approved grant.");
            var staged = Path.Combine(work.Path, StepOutputChange.StagedLeaf);
            var host = new SldWorksHiddenDocHost(App, plan.Instance.Pid, plan.Instance.Start);
            var privateSource = snapshot.Snapshot;
            FileFingerprint? liveCopy = null;
            if (live is not null)
            {
                privateSource = Path.Combine(work.Path, $"live-{Guid.NewGuid():N}.SLDPRT");
                RequireOriginal(snapshot, cancel);
                live.RequireUnchanged(App, cancel);
                liveCopy = live.CaptureNativeCopy(App, privateSource);
                live.RequireUnchanged(App, cancel);
            }
            if (host.Dependencies(privateSource).Count != 0)
                throw SafetyRules.Attach(new IOException("The private snapshot reports external file dependencies."),
                    SafetyRules.ScopeStepExternalReferences);
            hidden.With(privateSource, model =>
            {
                RequireOriginal(snapshot, cancel);
                if (live is not null)
                    live.RequireCopiedGeometry(model, privateSource);
                ClosedPartStepExport.Write(model, privateSource, staged, plan.Configuration);
                CaptureStage(StepOutputChange.StagedLeaf);
                return 0;
            }, cancel);
            if (liveCopy is not null && FileFingerprint.Read(privateSource) != liveCopy)
                throw new IOException("The private live copy changed during export.");
        }

        private void CaptureStage(string leaf)
        {
            using var staged = work.OpenForBackup(leaf);
            StageState = staged.State;
        }

        private InvalidOperationException Reject(string message)
        {
            Denied = true;
            return new(message);
        }

    }
}

internal enum ChangeBoundary { Acting, Verifying }
