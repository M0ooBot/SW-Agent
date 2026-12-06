namespace SwAgent.Core.Safety;

/// <summary>
/// The user's safety mode (SPEC/11 §0, §5): how the bridge treats a rule that would refuse. The user sets it in the tray;
/// no agent request, tool, environment variable or file an agent writes can raise it.
/// </summary>
public enum SafetyMode
{
    /// <summary>Every rule refuses as it always has. The default, and the value of any missing or unreadable setting.</summary>
    Guarded,

    /// <summary>A relaxable rule asks the user once in the tray instead of refusing.</summary>
    Ask,

    /// <summary>A relaxable rule becomes a recorded warning and the job runs.</summary>
    Auto,
}

/// <summary>Where the bridge reads the current safety mode. Part B of SPEC/11 S1 provides the tray-held setting.</summary>
public interface ISafetyModeSource
{
    /// <summary>The mode now in effect.</summary>
    SafetyMode Current { get; }
}

/// <summary>The mode source used until a setting exists: always <see cref="SafetyMode.Guarded"/>.</summary>
public sealed class GuardedSafetyModeSource : ISafetyModeSource
{
    /// <summary>The shared instance.</summary>
    public static GuardedSafetyModeSource Instance { get; } = new();

    private GuardedSafetyModeSource()
    {
    }

    /// <inheritdoc/>
    public SafetyMode Current => SafetyMode.Guarded;
}
