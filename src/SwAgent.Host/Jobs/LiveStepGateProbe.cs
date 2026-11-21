#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>Runs production preflight and act on the probe's owned live source and isolated output.</summary>
internal sealed class LiveStepGateProbe(AttachedInstance instance, HiddenDoc<ModelDoc2> hidden, WorkerJournal journal,
    CallerContext caller, Action<JobFinding> findings, CancellationToken cancel)
{
    internal JsonObject Run(string source, string folder, Action? changeBeforeAct = null)
    {
        const string leaf = "live.step";
        var output = Directory.CreateDirectory(Path.Combine(folder, "output")).FullName;
        var data = new DataRoot(Directory.CreateDirectory(Path.Combine(folder, "data")).FullName);
        var generation = new InstanceRef(instance.Pid, instance.Started);
        var scope = new WritePreflightRequest(generation, [source], output, leaf, AllowLiveSource: true);
        var observation = WritePreflight.Inspect(scope, instance, data.Root, cancel);
        if (observation["sourceOpen"]?.GetValue<bool>() != true ||
            ClosedStepInputs.Read(observation["closedStepInputs"]!) is not { LiveSourceToken: { } token } observed)
            throw new IOException("The production actor did not capture the live source for approval.");
        try
        {
            var plan = new ClosedStepPlan(generation, ClosedStepPlan.SupportedCode, observed.Source, observed.SourceState,
                observed.OutputFolder, observed.OutputIdentity, leaf, observed.ExistingOutput, "Default", observed.OutputTree,
                LiveSourceToken: token);
            var act = new WriteActRequest("c_" + JobId.New().Value[2..], "test-private-live-step", Guid.NewGuid().ToString("N"),
                plan.ComputeHash(), plan);
            var stages = new List<ChangeBoundary>();
            JsonObject Execute() => ClosedStepAct.Run(WriteActRequest.Parse(act.ToPayload()), instance, data, caller, hidden, journal,
                    stages.Add, (runtime, _) => runtime.Export(SwPath.From(observed.Source, caller),
                        SwPath.From(Path.Combine(output, leaf), caller)),
                    findings, cancel);
            if (changeBeforeAct is not null)
            {
                changeBeforeAct();
                try { _ = Execute(); }
                catch (ClosedStepAct.SessionChangedException error) when (stages.Count == 0 &&
                    Directory.GetFileSystemEntries(output).Length == 0)
                {
                    return new JsonObject { ["summary"] = error.Message, ["refusedBeforeAct"] = true };
                }
                throw new IOException("The actor did not refuse an intervening live change before acting.");
            }
            var report = Execute();
            if (!stages.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]))
                throw new IOException("The private act did not cross the expected write boundaries.");
            return report;
        }
        finally { LiveStepSource.Expire(token); }
    }
}
#endif
