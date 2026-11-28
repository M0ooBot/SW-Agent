#if DEBUG && HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static class OpenStepRecoveryProbe
{
    internal const string OutputLeaf = "interrupted.step";
    private const string ProofLeaf = "recovery-source-proof.json";
    private const string CheckpointLeaf = "service-step-published.json";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    [ThreadStatic] private static Fixture? _armed;

    internal static JsonObject Arm(ISldWorks app, string source, string output, FileFingerprint file, bool staleApproval)
    {
        RequireRevision(app);
        if (app.GetDocumentCount() != 1 || FileFingerprint.Read(source) != file ||
            Path.Exists(Path.Combine(output, OutputLeaf)) || !Directory.Exists(output))
            throw new IOException("The disposable open STEP source or vacant output changed.");
        var trial = Path.GetDirectoryName(output)!;
        using var parent = OutputDirectory.Pin(trial, FileObjectIdentity.ReadDirectory(trial));
        using var folder = OutputDirectory.Pin(output, FileObjectIdentity.ReadDirectory(output));
        var fixture = new Fixture(FixtureGeneration.Read(app), source, file, output, parent.Identity, folder.Identity, staleApproval);
        var proof = Path.Combine(trial, ProofLeaf);
        if (Path.Exists(proof))
            throw new IOException("This disposable source already has an armed recovery proof.");
        AtomicFile.Write(proof, JsonSerializer.SerializeToUtf8Bytes(fixture, JsonSerializerOptions.Web), flushToDisk: true);
        _armed = fixture;
        return new JsonObject { ["sourceProof"] = proof, ["outputLeaf"] = OutputLeaf, ["destination"] = Path.Combine(output, OutputLeaf) };
    }

    internal static void PauseAfterPublication(WriteActRequest request, AttachedInstance instance, OutputDirectory backup,
        StepOutputManifest manifest, CancellationToken cancel)
    {
        if (_armed is not { StaleApproval: false } expected)
            return;
        if (!Matches(request, instance, expected) || manifest.Stage != OutputChangeStage.Published || manifest.Staged is null)
            return;
        _armed = null;
        var app = (ISldWorks)instance.App;
        RequireRevision(app);
        backup.RequireCurrent();
        using var output = OutputDirectory.Pin(expected.Output, expected.OutputIdentity);
        using var published = output.OpenForBackup(OutputLeaf);
        if (published.State != manifest.Staged || FixtureGeneration.Read(app) != expected.Generation)
            throw new IOException("Cannot establish the guarded published STEP checkpoint.");
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        var checkpoint = new
        {
            request.ChangeId,
            request.OwnerSessionId,
            request.PlanHash,
            workerPid = worker.Id,
            workerStartUtcTicks = worker.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            solidWorksPid = instance.Pid,
            solidWorksStartUtcTicks = instance.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            manifest.Destination,
            manifest.Staged,
        };
        AtomicFile.Write(Path.Combine(backup.Path, CheckpointLeaf), JsonSerializer.SerializeToUtf8Bytes(checkpoint, JsonSerializerOptions.Web),
            flushToDisk: true);
        if (!cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(25)))
            throw new IOException("The disposable interruption trial reached its checkpoint but the bridge was not stopped in time.");
        cancel.ThrowIfCancellationRequested();
    }

    internal static void PauseBeforeStaleBackup(WriteActRequest request, AttachedInstance instance, CancellationToken cancel)
    {
        if (_armed is not { StaleApproval: true } expected || !Matches(request, instance, expected))
            return;
        _armed = null;
        RequireRevision((ISldWorks)instance.App);
        using var control = OutputDirectory.Pin(Path.GetDirectoryName(expected.Output)!, expected.TrialIdentity);
        using var output = OutputDirectory.Pin(expected.Output, expected.OutputIdentity);
        if (output.Find(OutputLeaf) is not null)
            throw new IOException("The approved disposable create was no longer fresh at the stale control checkpoint.");
        var marker = new
        {
            request.ChangeId,
            request.PlanHash,
            destination = Path.Combine(expected.Output, OutputLeaf),
            solidWorksPid = instance.Pid,
            solidWorksStartUtcTicks = instance.Started.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        AtomicFile.Write(Path.Combine(control.Path, "service-step-approved.json"), JsonSerializer.SerializeToUtf8Bytes(marker, JsonSerializerOptions.Web),
            flushToDisk: true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (control.Find("stale-control-ready.signal") is null)
        {
            cancel.ThrowIfCancellationRequested();
            if (clock.Elapsed > TimeSpan.FromSeconds(25))
                throw new IOException("The disposable stale approval control was not released in time.");
            cancel.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
        }
        control.RequireCurrent();
        output.RequireCurrent();
    }

    private static bool Matches(WriteActRequest request, AttachedInstance instance, Fixture expected)
    {
        var plan = request.Plan;
        return request.OwnerSessionId.StartsWith("service:j_", StringComparison.Ordinal) &&
            plan.Code == ClosedStepPlan.SupportedCode && plan.Package is null && plan.LiveSourceToken is not null &&
            plan.FileName == OutputLeaf && plan.ExistingOutput is null && Paths.Equals(plan.Source, expected.Source) &&
            Paths.Equals(plan.OutputFolder, expected.Output) &&
            expected.Generation == new FixtureGeneration(instance.Pid, instance.Started) &&
            StepOutputInventory.Wire(expected.OutputIdentity) == plan.OutputIdentity &&
            Paths.Equals(expected.File.Sha256, plan.SourceState.Sha256);
    }

    internal static JsonObject Finish(ISldWorks app, string proof, CancellationToken cancel)
    {
        RequireRevision(app);
        var trial = Path.GetDirectoryName(proof);
        var fixtureFolder = trial is null ? null : Path.GetDirectoryName(trial);
        if (!Path.IsPathFullyQualified(proof) || !Paths.Equals(proof, Path.GetFullPath(proof)) ||
            Path.GetFileName(proof) != ProofLeaf || trial is null || fixtureFolder is null ||
            !Path.GetFileName(trial).StartsWith("attended-step-", StringComparison.Ordinal) ||
            !fixtureFolder.StartsWith(@"C:\SwAgentSpikes\fixtures\", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The source proof must be in the disposable STEP fixture directory.");
        using var folder = OutputDirectory.Pin(trial, FileObjectIdentity.ReadDirectory(trial));
        using var proofFile = folder.OpenForBackup(ProofLeaf);
        var expected = JsonSerializer.Deserialize<Fixture>(File.ReadAllBytes(proof), JsonSerializerOptions.Web)
            ?? throw new IOException("The disposable source proof is missing.");
        var source = Path.Combine(fixtureFolder, "dimension.SLDPRT");
        if (FixtureGeneration.Read(app) != expected.Generation || folder.Identity != expected.TrialIdentity ||
            !Paths.Equals(expected.Source, source) || !Paths.Equals(expected.Output, Path.Combine(trial, "output")) ||
            FileObjectIdentity.ReadDirectory(expected.Output) != expected.OutputIdentity ||
            FileFingerprint.Read(source) != expected.File || app.GetDocumentCount() != 1)
            throw new IOException("The exact disposable source generation or file fingerprints no longer match.");
        using var ui = new UiDocumentScope();
        var open = app.ActiveDoc as ModelDoc2;
        try
        {
            if (open is not PartDoc || !open.Visible || !open.GetSaveFlag() ||
                !Paths.Equals(open.GetPathName(), source) || ui.Inventory(app) is not [var only] ||
                only != ui.Identify(open) || !LivePartDimension.SameValue(LivePartDimension.Read(open, LoadedAssemblyRestoreEvidence.Dimension), .022))
                throw new IOException("The exact dirty fixture was no longer visible after recovery.");
            cancel.ThrowIfCancellationRequested();
            app.QuitDoc(source);
        }
        finally { ComObjects.Release(open); }
        if (app.GetDocumentCount() != 0 || FileFingerprint.Read(source) != expected.File)
            throw new IOException("The original saved fixture did not remain intact during recovery and cleanup.");
        int errors = 0, warnings = 0;
        var saved = app.OpenDoc6(source, (int)SolidWorks.Interop.swconst.swDocumentTypes_e.swDocPART,
            (int)(SolidWorks.Interop.swconst.swOpenDocOptions_e.swOpenDocOptions_ReadOnly |
                SolidWorks.Interop.swconst.swOpenDocOptions_e.swOpenDocOptions_Silent), "", ref errors, ref warnings);
        try
        {
            if (saved is not PartDoc || !saved.IsOpenedReadOnly() || saved.GetSaveFlag() || !Paths.Equals(saved.GetPathName(), source) ||
                errors != 0 || !LivePartDimension.SameValue(LivePartDimension.Read(saved, LoadedAssemblyRestoreEvidence.Dimension), .025))
                throw new IOException($"The saved fixture did not reopen at its recorded 25 mm baseline ({errors}/{warnings}).");
            app.QuitDoc(source);
        }
        finally { ComObjects.Release(saved); }
        if (app.GetDocumentCount() != 0 || FileFingerprint.Read(source) != expected.File)
            throw new IOException("The exact verified source did not close cleanly after read-only verification.");
        return new JsonObject { ["savedDepthMetres"] = .025, ["observedDirtyDepthMetres"] = .022, ["originalDiskPreserved"] = true,
            ["remainingDocuments"] = 0, ["sourceSha256"] = expected.File.Sha256 };
    }

    private static void RequireRevision(ISldWorks app)
    {
        var revision = app.RevisionNumber();
        if (!StepRevisionQualification.AllowsCapability(revision, StepRevisionQualification.ServiceOpenStep) || !StepRevisionQualification.AllowsLegacyProbe)
            throw new IOException("The SP1.1 recovery fixture requires the explicit Debug qualification build.");
    }

    private sealed record Fixture(FixtureGeneration Generation, string Source, FileFingerprint File, string Output,
        FileObjectIdentity TrialIdentity, FileObjectIdentity OutputIdentity, bool StaleApproval);
}
#endif
