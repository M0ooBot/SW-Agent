namespace SwAgent.Core.Ipc;

/// <summary>Names of the pipes, the mutex, the quit event and the scheduled task (DESIGN.md §4.1, §6.2, §6.4; SPEC/01 §5.1, §11; SPEC/02 §11).</summary>
public static class Endpoints
{
    /// <summary>The prefix of the bridge-to-worker pipe names.</summary>
    public const string WorkerPipePrefix = "SwAgent-worker-";

    /// <summary>
    /// The worker's command-line switch for a recovering start (SPEC/01 §5.4): the bridge adds it when
    /// the previous worker was killed or crashed while running a job or a replay. Every build takes it.
    /// </summary>
    public const string WorkerRecoveringSwitch = "--recovering";

    /// <summary>
    /// The worker's switch naming the SolidWorks its predecessor was attached to, given with
    /// <see cref="WorkerRecoveringSwitch"/> when the bridge knows it (SPEC/01 §5.4): the value is
    /// <see cref="FormatInstance"/>'s. Every build takes it.
    /// </summary>
    public const string WorkerRecoveringInstanceSwitch = "--recovering-instance";

    /// <summary>A SolidWorks instance on a command line: <c>&lt;pid&gt;@&lt;start time in UTC ticks&gt;</c>.</summary>
    /// <param name="pid">The process id.</param>
    /// <param name="start">The process start time.</param>
    /// <returns>The text.</returns>
    public static string FormatInstance(int pid, DateTimeOffset start) =>
        pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + "@" + start.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Reads <see cref="FormatInstance"/>'s text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="instance">The process id and start time (UTC).</param>
    /// <returns>Whether the text is one.</returns>
    public static bool TryParseInstance(string? text, out (int Pid, DateTimeOffset Start) instance)
    {
        instance = default;
        var at = text?.IndexOf('@', StringComparison.Ordinal) ?? -1;
        if (at <= 0
            || !int.TryParse(text.AsSpan(0, at), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0
            || !long.TryParse(text.AsSpan(at + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks)
            return false;
        instance = (pid, new DateTimeOffset(ticks, TimeSpan.Zero));
        return true;
    }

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

    /// <summary>
    /// The bridge's quit event, <c>Local\SwAgent.Bridge.Quit.&lt;SID&gt;[-&lt;instance&gt;]</c> (SPEC/02 §11.3): a named
    /// event of the user's session that the bridge waits on; setting it quits the bridge as tray Quit does,
    /// without writing <c>quit-by-user.json</c>.
    /// </summary>
    /// <param name="userSid">The user's SID.</param>
    /// <param name="instance">A test instance name, or null.</param>
    /// <returns>The event name.</returns>
    public static string BridgeQuitEventName(string userSid, string? instance = null) =>
        @"Local\SwAgent.Bridge.Quit." + CheckSid(userSid) + InstanceName.Suffix(instance);

    /// <summary>
    /// The scheduled task that starts the bridge on demand, <c>SwAgent-Bridge-&lt;SID&gt;[-&lt;instance&gt;]</c> at the
    /// root folder of Task Scheduler (SPEC/02 §11.1): task names are machine-wide, so the SID keeps two
    /// Windows users apart.
    /// </summary>
    /// <param name="userSid">The user's SID.</param>
    /// <param name="instance">A test instance name, or null.</param>
    /// <returns>The task name (without the leading backslash of its path).</returns>
    public static string BridgeTaskName(string userSid, string? instance = null) =>
        "SwAgent-Bridge-" + CheckSid(userSid) + InstanceName.Suffix(instance);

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
