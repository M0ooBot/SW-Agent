using System.Diagnostics;
using System.Text.Json.Nodes;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    // SPEC/11 §6.5: undo of a live edit kept at recovery level disk-backup, while the part is closed (AgentDiskRestore).
    private Outcome ExecuteDiskRestore(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        if (services.Connection.Instance is not { } instance)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), total.ElapsedMilliseconds);
        if (run.Tool == AgentDiskRestoreRequest.Tool)
        {
            var plan = AgentDiskRestore.Inspect(AgentDiskRestoreRequest.Parse(run.Payload), instance, services.DataRoot, cancel);
            return new Outcome(new JsonObject { [AgentDiskRestorePlan.Field] = plan.ToJson() }, null, total.ElapsedMilliseconds, 0, null);
        }
        var act = AgentDiskRestoreActRequest.Parse(run.Payload);
        var identity = new WriteBoundaryIdentity(run.JobId, act.ChangeId, act.OwnerSessionId, act.Plan.Request.Instance,
            Guid.ParseExact(act.Nonce, "N"), act.PlanHash);
        return ExecuteControlledWrite(run, identity, (process, boundary) =>
            AgentDiskRestore.Restore(act, process, services.DataRoot, boundary, findings.Add, cancel), findings, cancel);
    }
}
