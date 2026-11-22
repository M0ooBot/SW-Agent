#if HOLD_OFF_PROBE
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static class NeutralImportGateProbe
{
    internal static JsonObject Run(AttachedInstance instance, HiddenDoc<ModelDoc2> hidden, DataRoot data,
        WorkerJournal journal, CallerContext caller, JsonElement args, PackagedFileProvenance package,
        Action<IKitRuntime, ScriptParams> execute, Action<JobFinding> findings, CancellationToken cancel)
    {
        var root = args.GetProperty("root").GetString()!;
        var source = args.GetProperty("source").GetString()!;
        const string leaf = "converted.SLDPRT";
        if (instance.Pid != args.GetProperty("pid").GetInt32() ||
            instance.Started.UtcTicks != args.GetProperty("ticks").GetInt64() ||
            !WritePreflight.Contains(@"C:\SwAgentSpikes", root) || !WritePreflight.Contains(root, source))
            throw new ArgumentException("The probe requires the exact disposable SolidWorks generation and fixture root.");
        var generation = new InstanceRef(instance.Pid, instance.Started);
        var output = Path.Combine(root, "out");
        var created = new List<ChangeBoundary>();
        var scope = new WritePreflightRequest(generation, [], output, leaf, NeutralSource: source);
        var observed = ClosedStepInputs.Read(WritePreflight.Inspect(scope, instance, data.Root, cancel)["closedStepInputs"]!)!;
        var plan = new ClosedStepPlan(generation, PackagedFileProvenance.ImportPartSourceCode, observed.Source, observed.SourceState,
            output, observed.OutputIdentity, leaf, observed.ExistingOutput, "Default", observed.OutputTree, package);
        var act = new WriteActRequest(PrefixChangeId(), "test-private-step-import", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var mode = args.TryGetProperty("hold", out var hold) ? hold.GetString() : null;
        var report = ClosedStepAct.Run(WriteActRequest.Parse(act.ToPayload()), instance, data, caller, hidden, journal,
            created.Add, execute, findings, cancel, mode == "before" ? Stop : null, mode == "after" ? Stop : null);
        if (!created.SequenceEqual([ChangeBoundary.Acting, ChangeBoundary.Verifying]))
            throw new IOException("The private import did not traverse the write boundary.");
        var undo = Restore(act.ChangeId);
        var redo = Restore(undo.Id);
        var final = Restore(redo.Id);
        return new()
        {
            ["write"] = report,
            ["undo"] = undo.Report,
            ["redo"] = redo.Report,
            ["return"] = final.Report,
        };

        void Stop()
        {
            File.WriteAllText(Path.Combine(root, "hold.json"), JsonSerializer.Serialize(new
            {
                mode, host = System.Environment.ProcessId, id = act.ChangeId, solidWorks = instance.Pid
            }));
            if (cancel.WaitHandle.WaitOne(TimeSpan.FromMinutes(3)))
                cancel.ThrowIfCancellationRequested();
            throw new IOException("The private kill fixture expired.");
        }

        (string Id, JsonObject Report) Restore(string previous)
        {
            var locator = new WriteRecoveryRequest(previous, generation, output, observed.OutputIdentity, leaf, NativeOutput: true);
            var inputs = StepRestoreInputs.Read(StepRestorePreflight.Inspect(WriteRecoveryRequest.Parse(locator.ToPayload()), instance,
                data, cancel)["stepRestoreInputs"]!)!;
            var restorePlan = inputs.Plan with { Package = package };
            var undo = new WriteRestoreRequest(PrefixChangeId(), "test-private-step-import", Guid.NewGuid().ToString("N"),
                restorePlan.ComputeHash(), restorePlan);
            return (undo.ChangeId, StepRestoreAct.Run(WriteRestoreRequest.Parse(undo.ToPayload()), instance, data,
                _ => { }, findings, cancel));
        }
    }

    private static string PrefixChangeId() => "c_" + JobId.New().Value[2..];
}
#endif
