namespace SwAgent.Core.Ipc;

/// <summary>How a read-only snippet is observed (SPEC/11 §6.1).</summary>
public enum ReadVerification
{
    /// <summary>Through the verified read: the dependency walk, disk observation and a full comparison. Every mode runs it.</summary>
    Verified,

    /// <summary>
    /// An observed read: no verified read scope (<c>ReadScope</c>), no document events, no disk observation; before-and-after
    /// snapshots of the open documents, with differences as findings. A closed target's hidden open still lists its dependencies
    /// (to keep what is already loaded and refuse lightweight ones), and <c>auto</c> looks at visible assemblies' components to
    /// decide. Only a mode that lets <c>mode.observed-read</c> through runs it.
    /// </summary>
    Observed,

    /// <summary>The worker chooses: observed for an assembly or drawing target, a target an open assembly loads, or a closed one; verified otherwise.</summary>
    Auto,
}

/// <summary>The wire names of <see cref="ReadVerification"/> and the worker capability that runs observed reads.</summary>
public static class ReadVerifications
{
    /// <summary>The request field.</summary>
    public const string Field = "verification";

    /// <summary>The worker capability: the attached worker runs observed reads (SPEC/11 §6.1).</summary>
    public const string ObservedReadCapability = "observed-read-v1";

    /// <summary>The wire name: <c>verified</c>, <c>observed</c> or <c>auto</c>.</summary>
    /// <param name="verification">The value.</param>
    /// <returns>The name.</returns>
    public static string ToWire(this ReadVerification verification) => verification switch
    {
        ReadVerification.Verified => "verified",
        ReadVerification.Observed => "observed",
        ReadVerification.Auto => "auto",
        _ => throw new ArgumentOutOfRangeException(nameof(verification), verification, "Not a read verification."),
    };

    /// <summary>A wire name as a value, exactly as written; null for anything else.</summary>
    /// <param name="value">The name.</param>
    /// <returns>The value, or null.</returns>
    public static ReadVerification? Parse(string? value) => value switch
    {
        "verified" => ReadVerification.Verified,
        "observed" => ReadVerification.Observed,
        "auto" => ReadVerification.Auto,
        _ => null,
    };
}
