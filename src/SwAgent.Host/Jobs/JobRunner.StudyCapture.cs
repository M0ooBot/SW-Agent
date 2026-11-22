using System.Diagnostics;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    private Outcome ExecuteStudyCapture(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        if (services.Slot != SlotId.User || (run.Tool != StudyCaptureRecoveryRequest.Tool && !services.StudyCaptures))
            return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "Native study capture is unavailable in this worker."), 0);
        var instance = services.Connection.Instance;
        try
        {
            if (run.Tool == StudyCaptureRecoveryRequest.Tool)
            {
                var request = StudyCaptureRecoveryRequest.Parse(run.Payload);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Verifying));
                return new Outcome(StudyCaptureAct.Recover(request, services.DataRoot, cancel), null, total.ElapsedMilliseconds, 0, null);
            }

            if (run.Tool == StudyCaptureActRequest.Tool)
            {
                var request = StudyCaptureActRequest.Parse(run.Payload);
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (attached, boundary) =>
                {
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    return LiveStepInputHold.Run((ISldWorks)attached.App, attached.Pid, request.Plan.Inputs[0].Path, run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                        hold => StudyCaptureAct.Run(request, attached, services.DataRoot, hold, boundary, findings.Add, cancel),
                        services.ReleaseInput, cancel);
                }, findings, cancel);
            }

            var preflight = StudyCapturePreflightRequest.Parse(run.Payload);
            if (instance is null || preflight.Instance != new InstanceRef(instance.Pid, instance.Started))
                return Outcome.Failed(new JobError(ErrorCode.SwLost, "The approved SolidWorks process generation is no longer attached."), 0);
            StudyCaptureAct.RequireOutsideDataRoot(services.DataRoot, preflight.RunFolder);
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
            var inspection = StudyCaptureEligibility.Inspect(instance, preflight.Source, preflight.RunFolder, cancel);
            return new Outcome(inspection, null, total.ElapsedMilliseconds, 0, null);
        }
        catch (Exception error)
        {
            var lost = Lost(instance, error);
            var failure = JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, lost) ??
                new JobError(error is ArgumentException or JsonException ? ErrorCode.InvalidArgument : ErrorCode.PreflightFailed, error.Message);
            return Outcome.Failed(failure, total.ElapsedMilliseconds, lost ? instance : null);
        }
    }
}
