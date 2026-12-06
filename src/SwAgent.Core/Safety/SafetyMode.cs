namespace SwAgent.Core.Safety;

/// <summary>The user's safety mode (SPEC/11 §5): how a rule that would refuse is treated.</summary>
public enum SafetyMode
{
    /// <summary>Every rule refuses as it always has.</summary>
    Guarded,

    /// <summary>A relaxable rule asks the user once in the tray.</summary>
    Ask,

    /// <summary>A rule that only guards against uncertainty becomes a recorded warning.</summary>
    Auto,
}

/// <summary>Where the current safety mode is read from; only the user's tray setting changes it.</summary>
public interface ISafetyModeSource
{
    /// <summary>The mode now.</summary>
    SafetyMode Current { get; }
}
