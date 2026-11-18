namespace SwAgent.Core.Ipc;

/// <summary>Names of the pipes and the mutex (DESIGN.md §4.1, §6.2; SPEC/01 §5.1, §11).</summary>
public static class Endpoints
{
    /// <summary>The prefix of the bridge-to-worker pipe names.</summary>
    public const string WorkerPipePrefix = "SwAgent-worker-";

    /// <summary>
    /// The worker's command-line switch for a recovering start (SPEC/01 §5.4): the bridge adds it when
    /// the previous worker was killed or crashed while running a job or a replay. Every build takes it.
    /// </summary>
    public const string WorkerRecoveringSwitch = "--recovering";

    /// <summary>The agent pipe, <c>\\.\pipe\SwAgent-&lt;SID&gt;[-&lt;instance&gt;]</c>, as the name .NET pipe classes take (without <c>\\.\pipe\</c>).</summary>
    /// <param name="userSid">The user's SID, for example <c>S-1-5-21-…</c>.</param>
    /// <param name="instance">A test instance name, or null.</param>
    /// <returns>The pipe name.</returns>
    public static string AgentPipeName(string userSid, string? instance = null) =>
        "SwAgent-" + CheckSid(userSid) + InstanceName.Suffix(instance);

    /// <summary>The bridge's single-instance mutex, <c>Local\SwAgent.Bridge.&lt;SID&gt;[-&lt;instance&gt;]</c>.</summary>
    /// <param name="userSid">The user's SID.</param>
    /// <param name="instance">A test instance name, or null.</param>
    /// <returns>The mutex name.</returns>
    public static string BridgeMutexName(string userSid, string? instance = null) =>
        @"Local\SwAgent.Bridge." + CheckSid(userSid) + InstanceName.Suffix(instance);

    /// <summary>A fresh private worker pipe name, <c>SwAgent-worker-&lt;guid&gt;</c>.</summary>
    /// <returns>The pipe name.</returns>
    public static string NewWorkerPipeName() => WorkerPipePrefix + Guid.NewGuid().ToString("N");

    private static string CheckSid(string sid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sid);
        if (!sid.StartsWith("S-", StringComparison.Ordinal) || sid.AsSpan().IndexOfAny('\\', '/') >= 0)
            throw new ArgumentException($"'{sid}' is not a SID string.", nameof(sid));
        return sid;
    }
}
