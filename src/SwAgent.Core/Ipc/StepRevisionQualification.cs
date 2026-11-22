namespace SwAgent.Core.Ipc;

/// <summary>SolidWorks revisions qualified for the fixed standalone STEP routes.</summary>
public static class StepRevisionQualification
{
    /// <summary>Whether the established STEP gate or the opt-in live-source experiment accepts this revision.</summary>
    public static bool Allows(string? revision, bool openSourceProbe)
    {
#if OPEN_STEP_SP11_PROBE
        if (openSourceProbe && revision == "34.1.1")
            return true;
#endif
        return revision == "34.0.0";
    }
}
