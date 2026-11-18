namespace SwAgent.Spikes;

/// <summary>
/// Where spikes keep their state, fixtures and logs: <c>C:\SwAgentSpikes</c> (SPEC/00), or the folder named by the
/// environment variable <c>SWAGENT_SPIKES_ROOT</c>. Child processes inherit the environment, so parent and child
/// always agree.
/// </summary>
public static class SpikePaths
{
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("SWAGENT_SPIKES_ROOT") is { Length: > 0 } root ? root : @"C:\SwAgentSpikes";

    /// <summary>Records of the SolidWorks instances the harness started (<see cref="OwnedInstances"/>).</summary>
    public static string OwnedFolder => Path.Combine(Root, "state", "owned");

    public static string FixturesFolder(string runId) => Path.Combine(Root, "fixtures", runId);

    public static string RunFolder(string runId) => Path.Combine(Root, "runs", runId);

    public static string NewRunId(string spike) =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{spike}";
}
