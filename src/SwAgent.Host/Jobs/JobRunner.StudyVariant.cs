using System.Diagnostics;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

internal sealed partial class JobRunner
{
    private Outcome ExecuteStudyVariant(RunMessage run, Stopwatch total, CancellationToken cancel)
    {
        if (services.Slot != SlotId.Study || !services.StudyVariants)
            return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The dedicated planar study variant worker is unavailable."), 0);
        var instance = services.Connection.Instance;
        try
        {
            if (run.Tool == StudyVariantRecoveryRequest.Tool)
            {
                var recovery = StudyVariantRecoveryRequest.Parse(run.Payload);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Verifying));
                return new Outcome(StudyVariantPublication.Recover(recovery.Approval, services.DataRoot, cancel),
                    null, total.ElapsedMilliseconds, 0, null);
            }

            var request = StudyVariantRequest.Parse(run.Payload);
            if (instance is null || request.Instance != new InstanceRef(instance.Pid, instance.Started) || instance.App is not ISldWorks app)
                return Outcome.Failed(new JobError(ErrorCode.SwLost, "The approved hidden SolidWorks generation is absent."), 0);

            if (StepRevisionQualification.Refusal(app.RevisionNumber(), StudyVariantRequest.Capability) is { } refusal)
                return Outcome.Failed(new JobError(ErrorCode.PreflightFailed, refusal)
                {
                    RuleId = StepRevisionQualification.RefusalRule(app.RevisionNumber(), StudyVariantRequest.Capability),
                }, 0);

            var result = StudyVariantAct.Run(app, request, services.DataRoot,
                phase => services.Send(new PhaseMessage(run.JobId, phase)), cancel);
            return new Outcome(result, null, total.ElapsedMilliseconds, 0, null);
        }
        catch (Exception error)
        {
            var lost = Lost(instance, error);
            var failure = JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, lost) ??
                new JobError(error is ArgumentException or JsonException ? ErrorCode.InvalidArgument : ErrorCode.PreflightFailed,
                    error.Message);
            return Outcome.Failed(failure, total.ElapsedMilliseconds, lost ? instance : null);
        }
    }
}
