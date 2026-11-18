namespace SwAgent.Spikes.Spike07;

/// <summary>The names spike 7's stand-ins and scripts agree on.</summary>
public static class Spike07Names
{
    /// <summary>The on-demand scheduled task (root folder of Task Scheduler), registered and removed only by
    /// <c>spikes/Spike07/spike07.ps1 -Action Register|Unregister</c>.</summary>
    public const string TaskName = "SwAgentSpike07";

    /// <summary>Held by every running stand-in bridge: a second holder means the task started a second instance
    /// although its settings say <c>IgnoreNew</c>.</summary>
    public const string InstanceMutex = @"Local\SwAgentSpike07.Bridge.Instance";

    /// <summary>Set by <c>Spike07.Shim stop-bridge</c>; the stand-in bridge exits when it is set.</summary>
    public const string StopEvent = @"Local\SwAgentSpike07.Bridge.Stop";

    /// <summary>The spikes' root from this process's environment (as <c>SpikePaths.Root</c> in spikes/Common, which
    /// this library does not reference because Common uses the built-in COM interop): <c>C:\SwAgentSpikes</c> or
    /// <c>SWAGENT_SPIKES_ROOT</c>. The shim uses it. The bridge is started by Task Scheduler, whose environment is the
    /// user's and not the caller's, so it is given the root on its command line instead (<c>--root</c>, filled in by
    /// spike07.ps1 -Action Register).</summary>
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("SWAGENT_SPIKES_ROOT") is { Length: > 0 } root ? root : @"C:\SwAgentSpikes";

    /// <summary>Where the shim writes its logs, one file per process.</summary>
    public static string LogFolder => LogFolderIn(Root);

    /// <summary>Where both stand-ins write their logs under the spikes root <paramref name="root"/>.</summary>
    public static string LogFolderIn(string root) => Path.Combine(root, "runs", "spike07");

    /// <summary>The marker that proves the root is the spikes' own (SpikePaths.MarkerFile in spikes/Common).</summary>
    public const string MarkerFile = ".swagent-spikes-root";

    /// <summary>
    /// Whether the root exists and carries the marker. The stand-ins never make the root themselves: a root created by
    /// their log folder would hold "runs" without the marker, and every other spike would then refuse it. run.ps1
    /// (through spike07.ps1 -Action Build) makes and marks it.
    /// </summary>
    public static bool RootIsMarked => IsMarked(Root);

    /// <summary>Whether the spikes root <paramref name="root"/> exists and carries the marker (see
    /// <see cref="RootIsMarked"/>).</summary>
    public static bool IsMarked(string root) => File.Exists(Path.Combine(root, MarkerFile));
}
