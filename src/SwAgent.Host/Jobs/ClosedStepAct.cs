using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>The internal STA action for a confirmed, single-leaf, standalone closed STEP export.</summary>
internal static class ClosedStepAct
{
    internal static JsonObject Run(WriteActRequest request, AttachedInstance instance, DataRoot data, CallerContext caller,
        HiddenDoc<ModelDoc2> hidden, Action<ChangeBoundary> acknowledge, Action<IDocumentExportRuntime, ScriptParams> execute,
        CancellationToken cancel)
    {
        var plan = request.Plan;
        if (plan.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The approved SolidWorks process generation is no longer attached.");
        var app = (ISldWorks)instance.App;
        if (!string.Equals(app.RevisionNumber(), "34.0.0", StringComparison.Ordinal))
            throw new IOException("Closed STEP export is verified only on SolidWorks 2026 SP0.");
        RecheckOwnership(plan.Instance, [plan.Source], plan.OutputFolder, instance, data, cancel);
        RequireOutputTree(plan.OutputFolder, plan.FileName, plan.ExistingOutput is not null);

        var work = NewBackupDirectory(data, request.ChangeId);
        using var output = OutputDirectory.Pin(plan.OutputFolder, Identity(plan.OutputIdentity));
        using var backup = OutputDirectory.Pin(work, FileObjectIdentity.ReadDirectory(work));
        RequireSpace(work, plan);
        using var snapshot = ClosedPartSnapshot.Capture(plan.Source, Identity(plan.SourceState.Identity), work, cancel);
        if (snapshot.Baseline.Length != plan.SourceState.Length ||
            !snapshot.Baseline.Sha256.Equals(plan.SourceState.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The approved source bytes changed before backup.");
        var transaction = new StepOutputChange(output, backup, plan.FileName);
        var manifest = transaction.BackUp(request.ChangeId, plan.Source, snapshot.Baseline, snapshot.BackupState, snapshot.ModifiedUtc,
            ExistingState(plan.ExistingOutput));

        using var ui = new UiDocumentScope();
        var before = CaptureSession(app, ui, cancel);
        RequireOriginal(snapshot, cancel);
        acknowledge(ChangeBoundary.Acting);

        var runtime = new ExportRuntime(app, caller, plan, snapshot, hidden, work, cancel);
        var parameters = new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["targets"] = Array.AsReadOnly(new[] { plan.Source }),
            ["output"] = plan.OutputFolder,
            ["fileName"] = plan.FileName,
        });
        execute(runtime, parameters);
        if (!runtime.Exported)
            throw new IOException("The approved snippet did not stage its export.");
        snapshot.VerifyCopies();
        RequireSession(app, ui, before, cancel);
        RequireOriginal(snapshot, cancel);
        RequireOutputTree(plan.OutputFolder, plan.FileName, plan.ExistingOutput is not null);
        manifest = transaction.Publish(manifest, () =>
        {
            cancel.ThrowIfCancellationRequested();
            RequireOriginal(snapshot, cancel);
        });
        acknowledge(ChangeBoundary.Verifying);
        snapshot.VerifyCopies();
        RequireSession(app, ui, before, CancellationToken.None);
        manifest = transaction.Verify(manifest, () =>
        {
            RequireOutputTree(plan.OutputFolder, plan.FileName, present: true);
            RequireOriginal(snapshot, CancellationToken.None);
        });
        var report = transaction.Report(manifest);
        report["verification"] = new JsonObject
        {
            ["sourceObservation"] = "continuous",
            ["sessionPreserved"] = true,
            ["stepHashMatched"] = true,
            ["geometryImported"] = false,
        };
        return report;
    }

    internal static string NewBackupDirectory(DataRoot data, string changeId)
    {
        var work = Path.Combine(data.BackupsDir, changeId);
        if (Path.Exists(work))
            throw new IOException("A backup already exists for the change. Check its durable state before retrying.");
        Directory.CreateDirectory(work);
        return work;
    }

    internal static void RecheckOwnership(InstanceRef approved, IReadOnlyList<string> targets, string outputFolder,
        AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        if (approved != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The approved SolidWorks process generation is no longer attached.");
        var request = new WritePreflightRequest(approved, targets, outputFolder);
        var current = WritePreflight.Inspect(request, instance, data.Root, cancel);
        if (current["unverifiedOwnership"] is not JsonArray { Count: 0 })
            throw new IOException("Write ownership has not been verified for the full scope.");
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
        var backups = checked(plan.SourceState.Length + (plan.ExistingOutput?.Length ?? 0));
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

    private sealed record SessionModel(UiSelection Selection, bool Visible, ReadModelState State);
    private sealed record SessionState(UiDocument? Active, IReadOnlyDictionary<Guid, SessionModel> Models)
    {
        internal int Count => Models.Count;
    }

    private static SessionState CaptureSession(ISldWorks app, UiDocumentScope ui, CancellationToken cancel, SessionState? expected = null)
    {
        var active = ui.Active(app);
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            var models = new Dictionary<Guid, SessionModel>();
            foreach (var item in documents)
            {
                cancel.ThrowIfCancellationRequested();
                if (item is not ModelDoc2 model)
                    throw new IOException("An open SolidWorks model could not be inspected.");
                var selection = UiSelection.Capture(ui, model);
                var current = new SessionModel(selection, model.Visible, ReadModelState.Capture(model, full: true, cancel));
                if (expected is not null &&
                    (!expected.Models.TryGetValue(selection.Document.Identity, out var earlier) ||
                    !earlier.State.SameAs(current.State) || earlier.Visible != current.Visible ||
                    !earlier.Selection.Matches(ui, current.Selection, model)))
                    throw new IOException($"The open SolidWorks model '{selection.Document.Title}' changed during export.");
                models.Add(selection.Document.Identity, current);
            }
            if (active != ui.Active(app) || !ui.Inventory(app).Select(document => document.Identity).ToHashSet().SetEquals(models.Keys) ||
                (expected is not null && (active != expected.Active || models.Count != expected.Count)))
                throw new IOException("The SolidWorks session or its active document changed during export.");
            return new(active, models);
        }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
    }

    private static void RequireSession(ISldWorks app, UiDocumentScope ui, SessionState expected, CancellationToken cancel) =>
        _ = CaptureSession(app, ui, cancel, expected);

    private sealed class ExportRuntime(ISldWorks app, CallerContext caller, ClosedStepPlan plan,
        ClosedPartSnapshot snapshot, HiddenDoc<ModelDoc2> hidden, string work, CancellationToken cancel) : IDocumentExportRuntime
    {
        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;
        internal bool Exported { get; private set; }

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("This write grant only allows the approved export.");

        public void Export(SwPath source, SwPath destination)
        {
            cancel.ThrowIfCancellationRequested();
            if (Exported || !PathIdentity.Comparer.Equals(source.WindowsPath, plan.Source) ||
                !PathIdentity.Comparer.Equals(destination.WindowsPath, Path.Combine(plan.OutputFolder, plan.FileName)))
                throw new InvalidOperationException("The export arguments do not match the approved scope.");
            var staged = Path.Combine(work, StepOutputChange.StagedLeaf);
            var host = new SldWorksHiddenDocHost(app, plan.Instance.Pid, plan.Instance.Start);
            if (host.Dependencies(snapshot.Snapshot).Count != 0)
                throw new IOException("The private snapshot reports external file dependencies.");
            hidden.With(snapshot.Snapshot, model =>
            {
                RequireOriginal(snapshot, cancel);
                ClosedPartStepExport.Write(model, snapshot.Snapshot, staged, plan.Configuration);
                return 0;
            }, cancel);
            Exported = true;
        }

    }
}

internal enum ChangeBoundary { Acting, Verifying }
