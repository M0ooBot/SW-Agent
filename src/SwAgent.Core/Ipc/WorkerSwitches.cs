namespace SwAgent.Core.Ipc;

/// <summary>The worker's command-line switches added in Phase B (SPEC/02 §4.1), shared by every place that starts a worker.</summary>
public static class WorkerSwitches
{
    /// <summary><c>--slot &lt;id&gt;</c>, required: the instance slot the worker serves (its journal file, SPEC/02 §7.1).</summary>
    public const string Slot = "--slot";

    /// <summary>
    /// <c>--selection &lt;json&gt;</c>: the slot's instance choice at start (<see cref="SelectionMessage.ToCommandLine"/>),
    /// applied before the worker's first ranking, bind or replay; absent means <see cref="SelectionMessage.None"/>.
    /// </summary>
    public const string Selection = "--selection";
}
