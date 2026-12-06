using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Stages an approved native part edit privately before replacing one unchanged closed part.</summary>
internal static class ClosedPartEditAct
{
    internal static JsonObject Run(WriteActRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Action<ChangeBoundary> acknowledge,
        Action<IKitRuntime, ScriptParams> execute, Action<JobFinding> report, CancellationToken cancel)
    {
        if (request.Plan.NativeBatch is { } batch)
            return RunBatch(request, batch, instance, data, caller, hidden, journal, acknowledge, execute, report, cancel);
        using var prepared = Prepare(request, instance, data,
            () => ClosedStepAct.NewBackupDirectory(data, request.ChangeId), cancel);
        prepared.CheckBeforeAct();
        acknowledge(ChangeBoundary.Acting);
        var runtime = prepared.Start(caller, hidden, journal, report);
        try
        {
            execute(runtime, Parameters(request.Plan, [request.Plan.Source]));
            prepared.CheckStage(runtime, hidden);
        }
        catch
        {
            prepared.RecordFailedAct(report);
            throw;
        }
        prepared.Publish();
        acknowledge(ChangeBoundary.Verifying);
        return prepared.Verify();
    }

    private static JsonObject RunBatch(WriteActRequest request, IReadOnlyList<ClosedStepInputs> batch,
        AttachedInstance instance, DataRoot data, CallerContext caller, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, Action<ChangeBoundary> acknowledge, Action<IKitRuntime, ScriptParams> execute,
        Action<JobFinding> report, CancellationToken cancel)
    {
        var scope = new WritePreflightRequest(request.Plan.Instance, batch.Select(item => item.Source).ToArray(),
            request.Plan.OutputFolder, request.Plan.FileName, request.Plan.NativeEdit, NativeBatch: true);
        var observed = (JsonArray)WritePreflight.Inspect(scope, instance, data.Root, cancel)["nativeBatchInputs"]!;
        if (!observed.Select(row => ClosedStepInputs.Read(row!)).SequenceEqual(batch))
            throw new IOException("The approved native batch scope changed before any backup.");
        using var group = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var entries = new List<Prepared>(batch.Count);
        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                var leaf = ClosedFileSetRecovery.BackupLeaf(i);
                var itemPlan = request.Plan with
                {
                    Source = item.Source,
                    SourceState = item.SourceState,
                    OutputFolder = item.OutputFolder,
                    OutputIdentity = item.OutputIdentity,
                    FileName = item.FileName,
                    ExistingOutput = item.ExistingOutput,
                    NativeBatch = null,
                };
                entries.Add(Prepare(request with { Plan = itemPlan }, instance, data, () => group.CreateChild(leaf), cancel,
                    allowNativeClosure: false));
            }
            ClosedFileSetRecovery.Commit(group, request.ChangeId, request.PlanHash,
                entries.Select(item => item.RecoveryEntry).ToArray());
            foreach (var item in entries)
                item.CheckBeforeAct();
            acknowledge(ChangeBoundary.Acting);
            var runtimes = entries.Select(item => item.Start(caller, hidden, journal, report)).ToArray();
            var batchRuntime = new BatchRuntime(caller, runtimes);
            try
            {
                execute(batchRuntime, Parameters(request.Plan, scope.Targets.ToArray()));
                if (batchRuntime.Denied)
                    throw new IOException("The C# body attempted a Kit operation outside its approved native batch.");
                for (var i = 0; i < entries.Count; i++)
                    entries[i].CheckStage(runtimes[i], hidden);
            }
            catch
            {
                foreach (var item in entries)
                    item.RecordFailedAct(report);
                throw;
            }
            foreach (var item in entries)
                item.Publish();
            acknowledge(ChangeBoundary.Verifying);
            var verified = new JsonArray();
            foreach (var item in entries)
                verified.Add(item.Verify());
            ClosedFileSetRecovery.VerifyPublishedSet(entries.Select(item => (item.RecoveryEntry.Target, item.Published)).ToArray());
            return new JsonObject
            {
                ["summary"] = "Verified every closed native part edit.",
                ["changeId"] = request.ChangeId,
                ["stage"] = "verified",
                ["planHash"] = request.PlanHash,
                ["backupDir"] = group.Path,
                ["items"] = verified,
            };
        }
        finally
        {
            for (var i = entries.Count - 1; i >= 0; i--)
                entries[i].Dispose();
        }
    }

    private static ScriptParams Parameters(ClosedStepPlan plan, string[] sources)
    {
        var edit = plan.NativeEdit!;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [plan.ScriptRoles?.Targets ?? "targets"] = plan.ScriptRoles?.SingleTarget == true
                ? sources.Single() : Array.AsReadOnly(sources),
        };
        if (edit.Feature is { } feature)
        {
            values["feature"] = feature.Name;
            values[feature.Operation == ClosedPartFeatureEdit.Rename ? "newName" : "folder"] = feature.Destination;
        }
        else if (!edit.UpgradeVersion)
        {
            values["dimension"] = edit.Dimension;
            values["metres"] = edit.Metres;
        }
        return new(values);
    }

    private static Prepared Prepare(WriteActRequest request, AttachedInstance instance, DataRoot data,
        Func<OutputDirectory> createWork, CancellationToken cancel, bool allowNativeClosure = true)
    {
        var plan = request.Plan;
        var edit = plan.NativeEdit ?? throw new ArgumentException("A closed native edit grant is required.", nameof(request));
        var app = (ISldWorks)instance.App;
        var revision = app.RevisionNumber();
        foreach (var capability in StepRevisionQualification.ExportCapabilities(plan))
            if (StepRevisionQualification.Refusal(revision, capability) is { } refusal)
                throw SafetyRules.Attach(new IOException(refusal), StepRevisionQualification.RefusalRule(revision, capability)!);
        var approved = new WritePreflightRequest(plan.Instance, [plan.Source], plan.OutputFolder, plan.FileName, edit);
        var current = ClosedStepInputs.Read(WritePreflight.Inspect(approved, instance, data.Root, verifyClosedDependencies: true,
            cancel, allowNativeClosure: allowNativeClosure)["closedStepInputs"]!)!;
        if (current.SourceState != plan.SourceState || current.OutputIdentity != plan.OutputIdentity || current.Version != plan.Version ||
            !PathIdentity.Comparer.Equals(current.Source, plan.Source) ||
            !WriteNativeClosure.Matches(current.NativeClosure, plan.NativeClosure))
            throw new IOException($"Closed part '{plan.Source}' changed after approval.");

        var parent = OutputDirectory.Pin(plan.OutputFolder, ClosedStepAct.Identity(plan.OutputIdentity));
        OutputDirectory? work = null;
        ClosedPartSnapshot? snapshot = null;
        UiDocumentScope? ui = null;
        NativeClosureCopies? closure = null;
        try
        {
            work = createWork();
            snapshot = ClosedPartSnapshot.Capture(plan.Source, ClosedStepAct.Identity(plan.SourceState.Identity), work.Path, cancel);
            var original = ClosedStepAct.ExistingState(plan.ExistingOutput) ?? throw new IOException("The approved native part is absent.");
            if (snapshot.Baseline.Length != original.Length || snapshot.Baseline.Sha256 != original.Sha256)
                throw new IOException("The native source bytes changed before backup.");
            var transaction = new StepOutputChange(parent, work, plan.FileName);
            var manifest = transaction.BackUp(request.ChangeId, plan.Source, snapshot.Baseline,
                snapshot.BackupState, snapshot.ModifiedUtc, original);
            var staged = Path.Combine(work.Path, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, plan.FileName));
            ui = new UiDocumentScope();
            var session = ClosedStepAct.CaptureSession(app, ui, cancel);
            if (plan.NativeClosure is { } scope)
                closure = NativeClosureCopies.Capture(app, scope, work, snapshot, cancel);
            return new(request, instance, data, approved, work, parent, snapshot, ui, session, transaction, manifest, staged, closure, cancel);
        }
        catch
        {
            closure?.Dispose();
            ui?.Dispose();
            snapshot?.Dispose();
            work?.Dispose();
            parent.Dispose();
            throw;
        }
    }

    private sealed class Prepared(WriteActRequest request, AttachedInstance instance, DataRoot data,
        WritePreflightRequest approved, OutputDirectory work, OutputDirectory parent, ClosedPartSnapshot snapshot,
        UiDocumentScope ui, ClosedStepAct.SessionState session, StepOutputChange transaction,
        StepOutputManifest backup, string staged, NativeClosureCopies? closure, CancellationToken cancel) : IDisposable
    {
        private readonly ClosedStepPlan _plan = request.Plan;
        private readonly ClosedPartEdit _edit = request.Plan.NativeEdit!;
        private readonly ISldWorks _app = (ISldWorks)instance.App;
        private readonly SldWorksHiddenDocHost _host = new((ISldWorks)instance.App, instance.Pid, instance.Started);
        private StepOutputManifest _manifest = backup;
        private FileFingerprint? _stage;
        private double? _persisted;
        private double? _before;

        internal ClosedFileSetRecovery.Entry RecoveryEntry => new(
            new(parent.Path, parent.Identity, _plan.FileName), work.Identity);
        internal OutputFileState? Published => _manifest.Staged;

        internal Runtime Start(CallerContext caller, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal, Action<JobFinding> report)
        {
            var prior = closure is null ? null : _host.OpenDocuments();
            var path = closure?.Root ?? snapshot.Snapshot;
            return new(_app, caller, _plan, _edit, path, staged, hidden, journal,
                () =>
                {
                    RequireInputs();
                    if (prior is not null)
                        closure!.RequirePrivateDocuments(_host, path, prior);
                }, report, cancel);
        }

        internal void CheckStage(Runtime runtime, HiddenDoc<ModelDoc2> hidden)
        {
            if (runtime.Denied)
                throw new IOException($"The C# body attempted a Kit operation outside the approved edit of '{_plan.Source}'.");
            if (!runtime.Saved || (closure is null && _host.Dependencies(staged).Count != 0))
                throw new IOException($"The native output for '{_plan.Source}' was not saved under its approved reference scope.");
            closure?.RequirePrivateGraph(_app, staged, cancel);
            var stagedState = FileFingerprint.Read(staged);
            if (stagedState.Sha256 == snapshot.Baseline.Sha256 || stagedState.Identity == snapshot.Baseline.Identity ||
                stagedState.Identity == snapshot.BackupState.Identity || stagedState.Identity == snapshot.SnapshotState.Identity)
                throw new IOException("The native output is not an independent edited file.");
            var prior = closure is null ? null : _host.OpenDocuments();
            _persisted = hidden.With(staged, reopened =>
            {
                RequirePrivatePart(reopened, staged, _plan);
                if (prior is not null)
                    closure!.RequirePrivateDocuments(_host, staged, prior);
                if (_edit.UpgradeVersion)
                {
                    if (runtime.BeforeUpgrade is not { } before || !before.SameAs(UpgradeContent(reopened, cancel)))
                        throw new IOException("The independently reopened part differs from the pre-upgrade content.");
                    return (double?)null;
                }
                if (_edit.Feature is { } feature)
                {
                    if (feature.Operation == ClosedPartFeatureEdit.Rename)
                        ClosedPartFeatureEdits.RequireRenamed(reopened, feature.Name, feature.Destination, cancel);
                    else
                        ClosedPartFeatureEdits.RequireFolder(reopened, feature.Name, feature.Destination, cancel);
                    return (double?)null;
                }
                var dimension = FindDimension(reopened, _edit.Dimension!);
                try { return DimensionValue(dimension); }
                finally { ComObjects.Release(dimension); }
            }, cancel, allowedOpenWarnings: _edit.UpgradeVersion ? 0 : null);
            if ((_edit.Metres is { } expected && (_persisted is not { } value || !SameValue(value, expected))) ||
                (_plan.Version is { } version && WritePreflight.ReadVersion(_app, staged, cancel) != new NativePartVersion(version.Latest, version.Latest)) ||
                FileFingerprint.Read(staged) != stagedState)
                throw new IOException($"The staged native part '{_plan.Source}' did not persist the approved edit.");
            closure?.RestoreOriginalLinks(_app, work, staged, stagedState.Identity, cancel);
            _stage = closure is null ? stagedState : FileFingerprint.Read(staged);
            _before = runtime.BeforeMetres;
        }

        internal void Publish()
        {
            if (_stage is not { } stage)
                throw new InvalidOperationException("The native edit has no independently checked stage.");
            _manifest = transaction.Publish(_manifest, () =>
            {
                _ = WritePreflight.Inspect(approved with { StepFileName = null }, instance, data.Root,
                    verifyClosedDependencies: false, cancel);
                CheckBeforeAct();
            }, () =>
            {
                cancel.ThrowIfCancellationRequested();
                RequireSessionStillClosed(CancellationToken.None);
                closure?.VerifyProtectedFiles(CancellationToken.None);
            }, expectedStage: new(stage.Identity, stage.Length, stage.Sha256));
        }

        internal JsonObject Verify()
        {
            if (_plan.NativeClosure is { } publishedScope)
                ClosedPartReferenceGraph.RequireRootReferences(_app, _plan.Source, publishedScope, CancellationToken.None);
            _manifest = transaction.Verify(_manifest, () =>
            {
                snapshot.VerifyCopies();
                RequireSessionStillClosed(CancellationToken.None);
                closure?.VerifyProtectedFiles(CancellationToken.None);
                if (_manifest.Staged is not { } published || _stage is not { } stage ||
                    published.Identity != stage.Identity || published.Length != stage.Length || published.Sha256 != stage.Sha256)
                    throw new IOException("The published native bytes were not the independently reopened and verified output.");
            });
            var result = transaction.Report(_manifest);
            result["summary"] = _edit.UpgradeVersion ? "Verified the closed part file-version upgrade." : "Verified the closed native part edit.";
            ClosedStepAct.AddPackageProvenance(result, _plan.Package, request.PlanHash);
            if (_edit.Feature is { } appliedFeature)
            {
                result["featureOperation"] = appliedFeature.Operation;
                result["feature"] = appliedFeature.Name;
                result[appliedFeature.Operation == ClosedPartFeatureEdit.Rename ? "newName" : "folder"] = appliedFeature.Destination;
            }
            else if (_plan.Version is { } version)
            {
                result["beforeVersion"] = version.Saved;
                result["afterVersion"] = version.Latest;
            }
            else
            {
                result["dimension"] = _edit.Dimension;
                result["beforeMetres"] = _before;
                result["afterMetres"] = _persisted;
            }
            if (closure is not null)
            {
                result["nativeClosure"] = closure.Report();
                result["planHash"] = request.PlanHash;
            }
            return result;
        }

        private void RequireSource(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!snapshot.VerifySource(token).IsUnchanged(snapshot.Baseline))
                throw new IOException($"Continuous observation rejected a change to '{_plan.Source}'.");
        }

        private void RequireInputs()
        {
            RequireSource(cancel);
            closure?.VerifyProtectedFiles(cancel);
        }

        internal void RecordFailedAct(Action<JobFinding> report)
        {
            ClosedStepAct.InspectFailedWrite(_plan.Source, () => RequireSource(CancellationToken.None), report);
            if (closure is not null)
                ClosedStepAct.InspectFailedWrite(_plan.Source, () => closure.VerifyProtectedFiles(CancellationToken.None), report);
            ClosedStepAct.InspectFailedWrite("(session)", () => RequireSessionStillClosed(CancellationToken.None), report);
        }

        internal void CheckBeforeAct()
        {
            snapshot.VerifyCopies();
            RequireSessionStillClosed(cancel);
            RequireInputs();
        }

        private void RequireSessionStillClosed(CancellationToken token)
        {
            var paths = _plan.NativeClosure?.Members.Select(member => member.Path).ToArray() ?? [_plan.Source];
            WritePreflight.RequireOtherSessionsClear(instance, paths, _plan.OutputFolder, token, inspectOutputFiles: false);
            ClosedStepAct.RequireSession(_app, ui, session, token);
        }

        public void Dispose()
        {
            closure?.Dispose();
            ui.Dispose();
            snapshot.Dispose();
            parent.Dispose();
            work.Dispose();
        }
    }

    private sealed class BatchRuntime(CallerContext caller, Runtime[] items) : IClosedPartEditRuntime
    {
        private Runtime? _active;
        internal bool Denied { get; private set; }

        public ISldWorks App => items[0].App;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => items[0].Cancel;
        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw Reject("The native batch grants only approved private part editors.");

        public void EditClosedPart(SwPath source, Action<ClosedPartEditor> edit)
        {
            if (_active is not null)
                throw Reject("The native batch cannot nest editor callbacks.");
            _active = items.SingleOrDefault(item => PathIdentity.Comparer.Equals(source.WindowsPath, item.Source))
                ?? throw Reject("The native batch target did not match the approved files.");
            try { _active.EditClosedPart(source, edit); }
            finally { _active = null; }
        }

        private Runtime Active => _active ?? throw Reject("The editor callback is not active.");
        public IDisposable BeginBatch(ClosedPartEditor document) => Active.BeginBatch(document);
        public void SetDrivingDimension(ClosedPartEditor document, string name, double metres) =>
            Active.SetDrivingDimension(document, name, metres);
        public void Save(ClosedPartEditor document) => Active.Save(document);

        private InvalidOperationException Reject(string message)
        {
            Denied = true;
            return new(message);
        }
    }

    private static void RequirePrivatePart(ModelDoc2 model, string path, ClosedStepPlan plan)
    {
        if (plan.NativeClosure is null)
            ClosedPartStepExport.RequireOwnedPart(model, path);
        else
            ClosedPartStepExport.RequireHiddenPart(model, path);
        if (model.GetConfigurationNames() is not string[] { Length: 1 })
            throw new IOException("Native edits require one established configuration.");
        var extension = model.Extension;
        try { ClosedPartStepExport.RequireConfiguration(model, extension, plan.Configuration); }
        finally { ComObjects.Release(extension); }
    }

    private static Dimension FindDimension(ModelDoc2 model, string name) =>
        model.Parameter(name) as Dimension ?? throw new IOException($"Driving dimension '{name}' could not be found.");

    private static bool SameValue(double left, double right) => Math.Abs(left - right) <= 1e-10;

    private static double DimensionValue(Dimension dimension) =>
        dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: 1 } value &&
        double.IsFinite(value[0]) ? value[0] : throw new IOException("The dimension did not provide an unambiguous value.");

    private static VersionUpgradeContent UpgradeContent(ModelDoc2 model, CancellationToken cancel)
    {
        var state = ReadModelState.Capture(model, full: true, cancel);
        var content = state.Content!;
        var dimensions = content.Dimensions.Select(item =>
        {
            var suffix = item.Name.LastIndexOf('@');
            return suffix > item.Name.IndexOf('@') ? item with { Name = item.Name[..suffix] } : item;
        }).ToArray();
        var extension = model.Extension;
        try
        {
            var values = extension.GetMassProperties2(1, out var status, false);
            if (status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK ||
                values is not double[] { Length: >= 6 } mass || mass[3] <= 0 || !mass.All(double.IsFinite) ||
                state.Stamp != model.GetUpdateStamp() || state.Dirty != model.GetSaveFlag())
                throw new IOException("The closed part does not have a stable solid-body measurement for version verification.");
            return new(content with { Dimensions = dimensions }, mass);
        }
        finally { ComObjects.Release(extension); }
    }

    private sealed record VersionUpgradeContent(ReadModelContent Content, double[] Mass)
    {
        internal bool SameAs(VersionUpgradeContent other) => Content.SameAs(other.Content) && Mass.SequenceEqual(other.Mass);
    }

    internal static string ReadSolidContentHash(ModelDoc2 model, CancellationToken cancel) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(UpgradeContent(model, cancel))));

    private sealed class Runtime(ISldWorks app, CallerContext caller, ClosedStepPlan plan, ClosedPartEdit intent,
        string snapshotPath, string stagedPath, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal,
        Action requireSource, Action<JobFinding> report, CancellationToken cancel) : IClosedPartEditRuntime, IClosedPartFeatureEditRuntime, IClosedPartUpgradeRuntime
    {
        private ModelDoc2? _model;
        private ClosedPartEditor? _editor;
        private bool _batchBegun;
        private bool _batchClosed;
        private bool _changed;
        private bool _begun;
        internal bool Saved { get; private set; }
        internal bool Denied { get; private set; }
        internal double BeforeMetres { get; private set; }
        internal VersionUpgradeContent? BeforeUpgrade { get; private set; }
        internal string Source => plan.Source;

        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw Reject("The native write grants only the approved private editor.");

        public void EditClosedPart(SwPath source, Action<ClosedPartEditor> edit)
        {
            if (_begun || !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source))
                throw Reject("The editor arguments differ from the approved native target.");
            _begun = true;
            hidden.With(snapshotPath, model =>
            {
                requireSource();
                RequirePrivatePart(model, snapshotPath, plan);
                _model = model;
                _editor = new ClosedPartEditor();
                try { edit(_editor); }
                finally { _model = null; _editor = null; }
                return 0;
            }, cancel);
        }

        public void UpgradeClosedPart(SwPath source)
        {
            if (!intent.UpgradeVersion || plan.Version is not { } version || _begun ||
                !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source))
                throw Reject("The version upgrade differs from the approved closed part.");
            _begun = true;
            hidden.With(snapshotPath, model =>
            {
                requireSource();
                RequirePrivatePart(model, snapshotPath, plan);
                if (WritePreflight.ReadVersion(app, snapshotPath, cancel) != version)
                    throw new IOException("The approved source's saved version changed.");
                BeforeUpgrade = UpgradeContent(model, cancel);
                SaveCopy(model);
                RequirePrivatePart(model, snapshotPath, plan);
                return 0;
            }, cancel, allowedOpenWarnings: 0);
        }

        public IDisposable BeginBatch(ClosedPartEditor document)
        {
            var model = Owned(document);
            if (_batchBegun)
                throw Reject("The native edit grants one batch.");
            _batchBegun = true;
            return JournaledPartBatch.Begin(app, model, snapshotPath, journal, () => _ = Owned(document), warnings =>
            {
                foreach (var finding in warnings)
                    report(new("rebuildWarning", plan.Source, $"{finding.Feature} ({finding.Type}): {finding.Code}"));
                _batchClosed = true;
            }, cancel);
        }

        public void SetDrivingDimension(ClosedPartEditor document, string name, double metres)
        {
            var model = Owned(document);
            if (!_batchBegun || _batchClosed || _changed || name != intent.Dimension || metres != intent.Metres)
                throw Reject("The dimension edit differs from the approved batch.");
            var dimension = FindDimension(model, name);
            try
            {
                if (dimension.ReadOnly || dimension.DrivenState != (int)swDimensionDrivenState_e.swDimensionDriving ||
                    ((IDimension)dimension).GetType() != (int)swDimensionParamType_e.swDimensionParamTypeDoubleLinear)
                    throw new IOException($"Dimension '{name}' is not an established editable driving length.");
                BeforeMetres = DimensionValue(dimension);
                if (SameValue(BeforeMetres, metres))
                    throw new IOException($"Dimension '{name}' already has the requested value.");
                var status = dimension.SetSystemValue3(metres, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                if (status != 0 || !SameValue(DimensionValue(dimension), metres))
                    throw new IOException($"Setting driving dimension '{name}' failed (status {status}).");
                _changed = true;
            }
            finally { ComObjects.Release(dimension); }
        }

        public void Rename(ClosedPartEditor document, string source, string destination) =>
            EditFeature(document, new(ClosedPartFeatureEdit.Rename, source, destination));

        public void GroupInFolder(ClosedPartEditor document, string source, string destination) =>
            EditFeature(document, new(ClosedPartFeatureEdit.Group, source, destination));

        private void EditFeature(ClosedPartEditor document, ClosedPartFeatureEdit requested)
        {
            var model = Owned(document);
            if (!_batchBegun || _batchClosed || _changed || intent.Feature != requested)
                throw Reject("The feature edit differs from the approved batch.");
            if (requested.Operation == ClosedPartFeatureEdit.Rename)
                ClosedPartFeatureEdits.Rename(model, requested.Name, requested.Destination, () => _ = Owned(document), cancel);
            else
                ClosedPartFeatureEdits.GroupInFolder(model, requested.Name, requested.Destination, () => _ = Owned(document), cancel);
            _changed = true;
        }

        public void Save(ClosedPartEditor document)
        {
            var model = Owned(document);
            if (!_changed || !_batchClosed || Saved || Path.Exists(stagedPath))
                throw Reject("A finished approved edit and new private stage are required.");
            SaveCopy(model);
            _ = Owned(document);
        }

        private void SaveCopy(ModelDoc2 model)
        {
            requireSource();
            if (Saved || Path.Exists(stagedPath))
                throw Reject("A new private native stage is required.");
            var extension = model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                var saved = extension.SaveAs3(stagedPath, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy),
                    null, null, ref errors, ref warnings);
                if (!saved || errors != 0 || warnings != 0 || !File.Exists(stagedPath))
                    throw new IOException($"The isolated native SaveAs copy failed (errors {errors}, warnings {warnings}).");
            }
            finally { ComObjects.Release(extension); }
            Saved = true;
        }

        private ModelDoc2 Owned(ClosedPartEditor document)
        {
            cancel.ThrowIfCancellationRequested();
            if (_model is not { } model || !ReferenceEquals(document, _editor))
                throw Reject("This editor is outside its active native write callback.");
            requireSource();
            RequirePrivatePart(model, snapshotPath, plan);
            return model;
        }

        private InvalidOperationException Reject(string message)
        {
            Denied = true;
            return new(message);
        }
    }
}
