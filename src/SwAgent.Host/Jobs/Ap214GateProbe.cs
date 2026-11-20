#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>Runs the exact reviewed AP214 package body through the actor using only private output and backup directories.</summary>
internal static class Ap214GateProbe
{
    internal static JsonObject Run(AttachedInstance instance, SldWorksHiddenDocHost host, HiddenDoc<ModelDoc2> hidden,
        WorkerJournal journal, CallerContext caller, PackagedFileProvenance? package,
        Action<IDocumentExportRuntime, ScriptParams> execute, Action<JobFinding> findings, CancellationToken cancel)
    {
        const string leaf = "private-ap214.step";
        var code = package is null ? ClosedStepPlan.PreferenceCode : PackagedFileProvenance.PreferenceSourceCode;
        _ = package?.Validate(code);
        var app = (ISldWorks)instance.App;
        var source = UndoProbeJob.PreparedPath(app, "dimension.SLDPRT");
        var sourceState = FileFingerprint.Read(source);
        if (host.OpenDocuments().Count != 0)
            throw new IOException("The private AP214 probe requires an empty SolidWorks instance.");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(source)!, "ap214-gate-" + Guid.NewGuid().ToString("N")));
        var output = root.CreateSubdirectory("output").FullName;
        var data = new DataRoot(root.CreateSubdirectory("data").FullName);
        var generation = new InstanceRef(instance.Pid, instance.Started);
        var scope = new WritePreflightRequest(generation, [source], output, leaf);
        var observed = ClosedStepInputs.Read(WritePreflight.Inspect(scope, instance, data.Root, cancel)["closedStepInputs"]!)!;
        var plan = new ClosedStepPlan(generation, code, observed.Source, observed.SourceState,
            output, observed.OutputIdentity, leaf, observed.ExistingOutput, "Default", observed.OutputTree, package);
        var act = new WriteActRequest("c_" + JobId.New().Value[2..], "test-private-ap214", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        var stages = new List<ChangeBoundary>();
        var before = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
        var report = ClosedStepAct.Run(WriteActRequest.Parse(act.ToPayload()), instance, data, caller, hidden, journal,
            stages.Add, execute, findings, cancel);
        var after = app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swStepAP);
        if (before != after || !stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]) ||
            FileFingerprint.Read(source) != sourceState || host.OpenDocuments().Count != 0)
            throw new IOException("The private AP214 run did not preserve the original preference, fixture and session.");
        return new()
        {
            ["summary"] = "Published the exact packaged AP214 STEP through the real worker actor in a private output folder.",
            ["preferenceBefore"] = before,
            ["preferenceAfter"] = after,
            ["write"] = report,
        };
    }
}
#endif
