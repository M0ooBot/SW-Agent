namespace SwAgent.Host.Documents;

internal enum CleanupNativeOperation
{
    Content,
    Save,
    Reopen,
    Coincidence,
    Boolean,
}

internal delegate void CleanupStageGuard(string stage, CleanupNativeOperation operation);
