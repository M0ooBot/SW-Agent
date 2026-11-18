namespace SwAgent.Spikes;

/// <summary>
/// Where spikes keep their state, fixtures and logs: <c>C:\SwAgentSpikes</c> (SPEC/00), or the folder named by the
/// environment variable <c>SWAGENT_SPIKES_ROOT</c>. Child processes inherit the environment, so parent and child
/// always agree. The root must provably be the spikes' own: it carries <see cref="MarkerFile"/>, written only into a
/// root that was missing or empty (or held only run.ps1's mirror), and holds nothing but the four folders the spikes
/// make (<see cref="Owned"/>). Anything else is refused, so the variable can never point the harness at a folder of
/// the user's. Every process checks this before using the root, workers included (OwnedInstances, OwnDocuments).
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

    /// <summary>
    /// The marker that proves a root is the spikes' own. It is written only into a root that is missing, empty, or
    /// holds nothing but <c>src</c> as run.ps1 mirrors it (run.ps1 writes it under the same rule). A non-empty root
    /// without it is refused: a <c>fixtures</c> folder found there may be the user's, and everything under
    /// <c>fixtures</c> counts as the spike's (OwnDocuments).
    /// </summary>
    public const string MarkerFile = ".swagent-spikes-root";

    private static string ValidateRoot()
    {
        string root = Path.GetFullPath(
            Environment.GetEnvironmentVariable("SWAGENT_SPIKES_ROOT") is { Length: > 0 } fromEnv ? fromEnv : @"C:\SwAgentSpikes");
        if (Path.GetPathRoot(root) is { } drive && string.Equals(root.TrimEnd('\\'), drive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The spikes root '{root}' is a drive root; set SWAGENT_SPIKES_ROOT to a folder of its own.");

        string marker = Path.Combine(root, MarkerFile);
        var entries = Directory.Exists(root)
            ? Directory.EnumerateFileSystemEntries(root).Select(e => Path.GetFileName(e)!).ToList()
            : [];
        if (!File.Exists(marker))
        {
            bool onlyOurMirror = entries.Count == 1
                && string.Equals(entries[0], "src", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(root, "src", "SwAgent.Spikes.slnx"));
            if (entries.Count > 0 && !onlyOurMirror)
            {
                throw new InvalidOperationException(
                    $"The spikes root '{root}' is not empty and has no {MarkerFile}, so the spikes cannot tell it is theirs " +
                    $"(it holds {Describe(entries)}). {WhatToDo(root)}");
            }
            Directory.CreateDirectory(root);
            try
            {
                using var w = new StreamWriter(new FileStream(marker, FileMode.CreateNew, FileAccess.Write));
                w.WriteLine($"SW-Agent spikes root, claimed {DateTime.UtcNow:O} by process {Environment.ProcessId}.");
            }
            catch (IOException) when (File.Exists(marker)) { /* another spike process wrote it first */ }
            entries = Directory.EnumerateFileSystemEntries(root).Select(e => Path.GetFileName(e)!).ToList();
        }

        var foreign = entries
            .Where(name => !name.Equals(MarkerFile, StringComparison.OrdinalIgnoreCase)
                           && !Owned.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (foreign.Count > 0)
        {
            throw new InvalidOperationException(
                $"The spikes root '{root}' holds {Describe(foreign)}, which the spikes did not make (they make only " +
                $"{string.Join(", ", Owned)}). {WhatToDo(root)}");
        }
        return root;
    }

    /// <summary>What the user can do about a refused root. Deleting or emptying it is safe only once no SolidWorks a
    /// spike started is still running (its record is in state\owned); pointing elsewhere is offered only when the
    /// variable is what chose this folder.</summary>
    private static string WhatToDo(string root)
    {
        string mine = $"If '{root}' is an old spikes folder of yours, delete or empty it yourself once no SolidWorks a spike " +
                      "started is still running (close those first), and run the spike again.";
        return Environment.GetEnvironmentVariable("SWAGENT_SPIKES_ROOT") is { Length: > 0 }
            ? mine + " Or point SWAGENT_SPIKES_ROOT at a new or empty folder, or unset it to use C:\\SwAgentSpikes."
            : mine + " Or set SWAGENT_SPIKES_ROOT to a new or empty folder.";
    }

    private static string Describe(List<string> names) =>
        string.Join(", ", names.Take(5)) + (names.Count > 5 ? ", ..." : "");
}
