namespace SwAgent.Spikes;

/// <summary>The truthful last line of a run: whether any SolidWorks it started is still running, by PID.</summary>
public static class SessionReport
{
    public static string LeftRunning(string runId, JsonLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var left = OwnedInstances.Live().Where(i => i.RunId == runId).ToList();
        log.Event("run.solidWorksLeftRunning", new { pids = left.Select(i => i.Pid).ToArray() });
        return left.Count == 0
            ? "No SolidWorks started by this run is still running."
            : "Still running, started by this run: " + string.Join(", ", left.Select(i => $"SolidWorks {i.VersionYear} PID {i.Pid}")) +
              ". The log says why it was left; please look at it, save anything of yours, and close it yourself.";
    }
}
