using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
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
        var plan = request.Plan;
        var edit = plan.NativeEdit ?? throw new ArgumentException("A closed native edit grant is required.", nameof(request));
        var app = (ISldWorks)instance.App;
        if (app.RevisionNumber() != "34.0.0")
            throw new IOException("Closed native part editing is limited to SolidWorks 2026 SP0.");
        var approved = new WritePreflightRequest(plan.Instance, [plan.Source], plan.OutputFolder, plan.FileName, edit);
        var current = ClosedStepInputs.Read(WritePreflight.Inspect(approved, instance, data.Root, cancel)["closedStepInputs"]!)!;
        if (current.SourceState != plan.SourceState || current.OutputIdentity != plan.OutputIdentity ||
            !PathIdentity.Comparer.Equals(current.Source, plan.Source))
            throw new IOException($"Closed part '{plan.Source}' changed after approval.");

        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        using var parent = OutputDirectory.Pin(plan.OutputFolder, ClosedStepAct.Identity(plan.OutputIdentity));
        using var snapshot = ClosedPartSnapshot.Capture(plan.Source, ClosedStepAct.Identity(plan.SourceState.Identity), work.Path, cancel);
        var original = ClosedStepAct.ExistingState(plan.ExistingOutput) ?? throw new IOException("The approved native part is absent.");
        if (snapshot.Baseline.Length != original.Length || snapshot.Baseline.Sha256 != original.Sha256)
            throw new IOException("The native source bytes changed before backup.");
        var transaction = new StepOutputChange(parent, work, plan.FileName);
        var manifest = transaction.BackUp(request.ChangeId, plan.Source, snapshot.Baseline,
            snapshot.BackupState, snapshot.ModifiedUtc, original);
        var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
        var staged = Path.Combine(work.Path, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, plan.FileName));
        using var ui = new UiDocumentScope();
        var session = ClosedStepAct.CaptureSession(app, ui, cancel);
        RequireSourceAndSession();
        acknowledge(ChangeBoundary.Acting);

        var runtime = new Runtime(app, caller, plan, edit, snapshot.Snapshot, staged, hidden, journal,
            RequireSource, report, cancel);
        var rawParameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["targets"] = Array.AsReadOnly(new[] { plan.Source }),
        };
        if (edit.Feature is { } feature)
        {
            rawParameters["feature"] = feature.Name;
            rawParameters[feature.Operation == ClosedPartFeatureEdit.Rename ? "newName" : "folder"] = feature.Destination;
        }
        else
        {
            rawParameters["dimension"] = edit.Dimension;
            rawParameters["metres"] = edit.Metres;
        }
        var parameters = new ScriptParams(rawParameters);
        execute(runtime, parameters);
        if (!runtime.Saved || host.Dependencies(staged).Count != 0)
            throw new IOException("The independent native output was not saved or still has external references.");
        var stagedState = FileFingerprint.Read(staged);
        if (stagedState.Sha256 == snapshot.Baseline.Sha256 || stagedState.Identity == snapshot.Baseline.Identity ||
            stagedState.Identity == snapshot.BackupState.Identity || stagedState.Identity == snapshot.SnapshotState.Identity)
            throw new IOException("The native output is not an independent edited file.");
        var persisted = hidden.With(staged, reopened =>
        {
            RequirePrivatePart(reopened, staged, plan.Configuration);
            if (edit.Feature is { } approvedFeature)
            {
                if (approvedFeature.Operation == ClosedPartFeatureEdit.Rename)
                    ClosedPartFeatureEdits.RequireRenamed(reopened, approvedFeature.Name, approvedFeature.Destination, cancel);
                else
                    ClosedPartFeatureEdits.RequireFolder(reopened, approvedFeature.Name, approvedFeature.Destination, cancel);
                return (double?)null;
            }
            var dimension = FindDimension(reopened, edit.Dimension!);
            try { return DimensionValue(dimension); }
            finally { ComObjects.Release(dimension); }
        }, cancel);
        if ((edit.Metres is { } expected && (persisted is not { } value || !SameValue(value, expected))) ||
            FileFingerprint.Read(staged) != stagedState)
            throw new IOException("The staged native part did not persist the approved edit.");

        manifest = transaction.Publish(manifest, () =>
        {
            _ = WritePreflight.Inspect(approved with { StepFileName = null }, instance, data.Root,
                verifyClosedDependencies: false, cancel);
            RequireSourceAndSession();
        }, () =>
        {
            cancel.ThrowIfCancellationRequested();
            RequireSessionStillClosed(CancellationToken.None);
        });
        acknowledge(ChangeBoundary.Verifying);
        manifest = transaction.Verify(manifest, () =>
        {
            snapshot.VerifyCopies();
            RequireSessionStillClosed(CancellationToken.None);
            if (manifest.Staged is not { } published || published.Identity != stagedState.Identity ||
                published.Length != stagedState.Length || published.Sha256 != stagedState.Sha256)
                throw new IOException("The published native bytes were not the independently reopened and verified output.");
        });
        var result = transaction.Report(manifest);
        result["summary"] = "Verified the closed native part edit.";
        ClosedStepAct.AddPackageProvenance(result, plan.Package, request.PlanHash);
        if (edit.Feature is { } appliedFeature)
        {
            result["featureOperation"] = appliedFeature.Operation;
            result["feature"] = appliedFeature.Name;
            result[appliedFeature.Operation == ClosedPartFeatureEdit.Rename ? "newName" : "folder"] = appliedFeature.Destination;
        }
        else
        {
            result["dimension"] = edit.Dimension;
            result["beforeMetres"] = runtime.BeforeMetres;
            result["afterMetres"] = persisted;
        }
        return result;

        void RequireSource()
        {
            cancel.ThrowIfCancellationRequested();
            if (!snapshot.VerifySource(cancel).IsUnchanged(snapshot.Baseline))
                throw new IOException($"Continuous observation rejected a change to '{plan.Source}'.");
        }

        void RequireSourceAndSession()
        {
            snapshot.VerifyCopies();
            RequireSessionStillClosed(cancel);
            RequireSource();
        }

        void RequireSessionStillClosed(CancellationToken token)
        {
            WritePreflight.RequireOtherSessionsClear(instance, [plan.Source], plan.OutputFolder, token, inspectOutputFiles: false);
            ClosedStepAct.RequireSession(app, ui, session, token);
        }
    }

    private static void RequirePrivatePart(ModelDoc2 model, string path, string configuration)
    {
        ClosedPartStepExport.RequireOwnedPart(model, path);
        if (model.GetConfigurationNames() is not string[] { Length: 1 })
            throw new IOException("Native edits require one established configuration.");
        var extension = model.Extension;
        try { ClosedPartStepExport.RequireConfiguration(model, extension, configuration); }
        finally { ComObjects.Release(extension); }
    }

    private static Dimension FindDimension(ModelDoc2 model, string name) =>
        model.Parameter(name) as Dimension ?? throw new IOException($"Driving dimension '{name}' could not be found.");

    private static bool SameValue(double left, double right) => Math.Abs(left - right) <= 1e-10;

    private static double DimensionValue(Dimension dimension) =>
        dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null) is double[] { Length: 1 } value &&
        double.IsFinite(value[0]) ? value[0] : throw new IOException("The dimension did not provide an unambiguous value.");

    private sealed class Runtime(ISldWorks app, CallerContext caller, ClosedStepPlan plan, ClosedPartEdit intent,
        string snapshotPath, string stagedPath, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal,
        Action requireSource, Action<JobFinding> report, CancellationToken cancel) : IClosedPartEditRuntime, IClosedPartFeatureEditRuntime
    {
        private ModelDoc2? _model;
        private ClosedPartEditor? _editor;
        private bool _batchBegun;
        private bool _batchClosed;
        private bool _changed;
        private bool _begun;
        internal bool Saved { get; private set; }
        internal double BeforeMetres { get; private set; }

        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("The native write grants only the approved private editor.");

        public void EditClosedPart(SwPath source, Action<ClosedPartEditor> edit)
        {
            if (_begun || !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source))
                throw new InvalidOperationException("The editor arguments differ from the approved native target.");
            _begun = true;
            hidden.With(snapshotPath, model =>
            {
                requireSource();
                RequirePrivatePart(model, snapshotPath, plan.Configuration);
                _model = model;
                _editor = new ClosedPartEditor();
                try { edit(_editor); }
                finally { _model = null; _editor = null; }
                return 0;
            }, cancel);
        }

        public IDisposable BeginBatch(ClosedPartEditor document)
        {
            var model = Owned(document);
            if (_batchBegun)
                throw new InvalidOperationException("The native edit grants one batch.");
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
                throw new InvalidOperationException("The dimension edit differs from the approved batch.");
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
                throw new InvalidOperationException("The feature edit differs from the approved batch.");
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
                throw new InvalidOperationException("A finished approved edit and new private stage are required.");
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
            _ = Owned(document);
            Saved = true;
        }

        private ModelDoc2 Owned(ClosedPartEditor document)
        {
            cancel.ThrowIfCancellationRequested();
            if (_model is not { } model || !ReferenceEquals(document, _editor))
                throw new InvalidOperationException("This editor is outside its active native write callback.");
            requireSource();
            RequirePrivatePart(model, snapshotPath, plan.Configuration);
            return model;
        }
    }
}
