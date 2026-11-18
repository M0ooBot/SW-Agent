namespace SwAgent.Spikes;

/// <summary>
/// Where spikes keep their state, fixtures and logs: <c>C:\SwAgentSpikes</c> (SPEC/00), or the folder named by the
/// environment variable <c>SWAGENT_SPIKES_ROOT</c>. Child processes inherit the environment, so parent and child
/// always agree. The root must be the spikes' own: a folder that holds anything but the four the spikes make
/// (<see cref="Owned"/>) is refused, so the variable can never point the harness at a folder of the user's.
/// </summary>
public static class SpikePaths
{
    /// <summary>The only entries a spikes root may hold.</summary>
    public static readonly IReadOnlyList<string> Owned = ["state", "runs", "fixtures", "src"];

    private static readonly Lazy<string> ValidatedRoot = new(ValidateRoot);

    /// <summary>The spikes root. Throws <see cref="InvalidOperationException"/> if it holds anything else.</summary>
    public static string Root => ValidatedRoot.Value;

    /// <summary>Records of the SolidWorks instances the harness started (<see cref="OwnedInstances"/>).</summary>
    public static string OwnedFolder => Path.Combine(Root, "state", "owned");

    /// <summary>Where fixtures are made, one fresh folder per run: the only part of the root whose model files the
    /// harness counts as its own (OwnDocuments).</summary>
    public static string FixturesRoot => Path.Combine(Root, "fixtures");

    public static string FixturesFolder(string runId) => Path.Combine(FixturesRoot, runId);

    public static string RunFolder(string runId) => Path.Combine(Root, "runs", runId);

    public static string NewRunId(string spike) =>
        $"{DateTime.Now:yyyyMMdd-HHmmss}-{spike}";

    private static string ValidateRoot()
    {
        string root = Path.GetFullPath(
            Environment.GetEnvironmentVariable("SWAGENT_SPIKES_ROOT") is { Length: > 0 } fromEnv ? fromEnv : @"C:\SwAgentSpikes");
        if (Path.GetPathRoot(root) is { } drive && string.Equals(root.TrimEnd('\\'), drive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The spikes root '{root}' is a drive root; set SWAGENT_SPIKES_ROOT to a folder of its own.");
        if (Directory.Exists(root))
        {
            var foreign = Directory.EnumerateFileSystemEntries(root)
                .Select(Path.GetFileName)
                .Where(name => !Owned.Contains(name!, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (foreign.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The spikes root '{root}' holds {string.Join(", ", foreign.Take(5))}{(foreign.Count > 5 ? ", ..." : "")}, " +
                    $"which the spikes did not make (they make only {string.Join(", ", Owned)}). Point SWAGENT_SPIKES_ROOT at a " +
                    "new or empty folder, or leave it unset for C:\\SwAgentSpikes.");
            }
        }
        return root;
    }
}
