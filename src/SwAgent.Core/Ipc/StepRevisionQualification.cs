namespace SwAgent.Core.Ipc;

/// <summary>SolidWorks revisions qualified for the fixed standalone STEP routes.</summary>
public static class StepRevisionQualification
{
    /// <summary>Whether the established STEP gate or the fixed service open-part route accepts this revision.</summary>
    public static bool Allows(string? revision, bool serviceOpenStep) =>
        revision == "34.0.0" || (serviceOpenStep && revision == "34.1.1");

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
