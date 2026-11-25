namespace SwAgent.Core.Ipc;

/// <summary>SolidWorks revisions qualified for the fixed standalone STEP routes.</summary>
public static class StepRevisionQualification
{
    /// <summary>Whether the established STEP gate or the fixed service open-part route accepts this revision.</summary>
    public static bool Allows(string? revision, bool serviceOpenStep) =>
        revision == "34.0.0" || (serviceOpenStep && revision == "34.1.1");

    /// <summary>Qualification of the named boundary on the attached revision.</summary>
    public static bool AllowsCapability(string? revision, string capability, bool serviceOpenStep = false) =>
        revision == "32.5.0"
            ? !serviceOpenStep && capability is (WriteCapabilities.ClosedStep or WriteCapabilities.ClosedStepRestore or
                WriteCapabilities.ClosedStepRecovery)
            : Allows(revision, serviceOpenStep && capability is (WriteCapabilities.ClosedStep or WriteCapabilities.OpenStepSource or
                WriteCapabilities.ClosedStepRestore or WriteCapabilities.ClosedStepRecovery));

    /// <summary>Apply the same qualification to the concrete plan at execution time.</summary>
    public static bool AllowsExport(string? revision, ClosedStepPlan plan) =>
        revision == "32.5.0"
            ? plan.LiveSourceToken is null && plan.ServiceOpenStep is null && plan.Package is null &&
                plan.NativeEdit is null && plan.ScriptRoles is null && plan.Code.Trim() == ClosedStepPlan.SupportedCode
            : Allows(revision, plan.ServiceOpenStep is not null);

    /// <summary>Whether this build may recover legacy, untyped SP1.1 experiment approvals.</summary>
    public static bool AllowsLegacyProbe
    {
        get
        {
#if OPEN_STEP_SP11_PROBE
            return true;
#else
            return false;
#endif
        }
    }
}
