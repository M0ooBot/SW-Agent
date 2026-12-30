namespace SwAgent.Host.Query;

/// <summary>Whether a compiled script's SolidWorks and Kit calls are timed, and if not, why.</summary>
internal enum CallTimingMode : byte
{
    /// <summary>Switched off (<c>DataRoot.ScriptCallTimingOffPath</c>): the script runs as compiled.</summary>
    Off,

    /// <summary>The calls are timed.</summary>
    Timed,

    /// <summary>The script has no call to time.</summary>
    NothingToTime,

    /// <summary>The compile server could not rewrite it.</summary>
    RewriteFailed,

    /// <summary>The rewritten image would pass the size limit.</summary>
    TooLarge,

    /// <summary>The worker's runtime could not compile a rewritten method, so the script was compiled again without timing.</summary>
    Rejected,
}
