using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SwAgent.Core.Processes;

namespace SwAgent.Bridge.Worker;

/// <summary>Where a started worker goes so it ends with the bridge (<see cref="WorkerJob"/>; a failing fake in tests).</summary>
internal interface IProcessJob
{
    /// <summary>Puts a process in the job.</summary>
    /// <param name="process">A started process.</param>
    /// <exception cref="Win32Exception">The process could not be assigned.</exception>
    void Assign(Process process);
}

/// <summary>
/// The bridge's <see cref="KillOnCloseJob"/> (SPEC/01 §5.1, DESIGN.md §4.1): every worker is assigned
/// to it, so the workers end with the bridge however the bridge ends. Held for the bridge's
/// lifetime; closing it ends every process still in it.
/// </summary>
internal sealed class WorkerJob : IProcessJob, IDisposable
{
    private readonly KillOnCloseJob _job = new();

    /// <inheritdoc/>
    public void Assign(Process process) => _job.Assign(process);

    internal T UseLaunchHandle<T>(Func<SafeHandle, T> launch) => _job.UseLaunchHandle(launch);

    /// <summary>Closes the job: every process still in it ends.</summary>
    public void Dispose() => _job.Dispose();
}
