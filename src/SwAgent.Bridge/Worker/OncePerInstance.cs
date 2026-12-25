using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Worker;

/// <summary>A tray line said once for each SolidWorks session (process id and start time).</summary>
internal sealed class OncePerInstance
{
    private readonly HashSet<InstanceRef?> _told = [];

    /// <summary>True the first time for this SolidWorks; an unknown one counts as one of its own.</summary>
    public bool First(InstanceRef? instance)
    {
        lock (_told)
            return _told.Add(instance);
    }
}
