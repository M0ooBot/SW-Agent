using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The saved-file watch of the parts a live assembly edit opens itself. SolidWorks' own read-only open of a part breaks the
/// part's oplock, so one observation cannot span it. Each such file is observed up to the open, compared across it (identity,
/// length, content hash and modification time against what the preflight and the start of the act recorded), and observed again
/// from the moment the part is loaded until the act ends, also after the worker closed it because the assembly does not keep it.
/// </summary>
/// <remarks>A file is not observed from the end of its first observation just before SolidWorks' <c>OpenDoc6</c> until it is
/// observed again just after the call returned (SPEC/05 §3, accepted by the owner). That is not the only span: during a repeated
/// checkpoint capture (<see cref="Suspend"/> to <see cref="Resume"/>) no watched file is observed (awaiting the owner's
/// acceptance). A change in either is noticed by the comparison, which a writer would pass only by restoring the bytes, the
/// identity and the modification time within that span.</remarks>
internal sealed class OpenedInputWatch : IDisposable
{
    private readonly Dictionary<string, Watched> _watched = new(PathIdentity.Comparer);

    private sealed class Watched(WriteFileState approved, DateTime modified, FileWriteObservation observation)
    {
        internal WriteFileState Approved { get; } = approved;
        internal DateTime Modified { get; } = modified;
        internal FileWriteObservation? Observation { get; set; } = observation;
    }

    /// <summary>Observes each file from now, before anything is opened.</summary>
    /// <param name="files">The files and the state the preflight recorded.</param>
    /// <param name="cancel">Cancels the arming.</param>
    internal static OpenedInputWatch Arm(IEnumerable<AssemblyEditFile> files, CancellationToken cancel)
    {
        var watch = new OpenedInputWatch();
        try
        {
            foreach (var file in files)
            {
                var observation = Observe(file.Path, cancel);
                watch._watched.Add(file.Path, new(file.State, File.GetLastWriteTimeUtc(file.Path), observation));
            }
            return watch;
        }
        catch
        {
            watch.Dispose();
            throw;
        }
    }

    /// <summary>Ends the first observation just before SolidWorks opens the file: nothing may have touched it until now.</summary>
    internal void BeforeOpen(string path, Action<JobFinding> report) => Close(path, report);

    /// <summary>Observes the loaded part's file again, and requires it to be what it was before the open.</summary>
    internal void AfterOpen(string path, Action<JobFinding> report, CancellationToken cancel)
    {
        if (!_watched.TryGetValue(path, out var watched))
            return;
        // Armed first: a change after this is observed, and one before it shows in the comparison.
        watched.Observation = Observe(path, cancel);
        if (LivePartWritePreflight.ReadFile(path) != watched.Approved || File.GetLastWriteTimeUtc(path) != watched.Modified)
            LiveEditDiskVerification.RequireUnchanged([path], [], report);
    }

    /// <summary>
    /// Requires every observed file to be unchanged so far. A file whose observation has ended keeps its modification time: the
    /// act's saved-file check compares the rest, and a rewrite of the same bytes would pass that.
    /// </summary>
    internal void Verify(Action<JobFinding> report)
    {
        foreach (var (path, watched) in _watched)
            if (watched.Observation is { } observation)
                LiveEditDiskVerification.RequireUnchanged([], observation.Verify(CancellationToken.None), report);
            else if (File.GetLastWriteTimeUtc(path) != watched.Modified)
                LiveEditDiskVerification.RequireUnchanged([path], [], report);
    }

    /// <summary>Verifies and ends the observation of one file, just before something that would break it.</summary>
    internal void Close(string path, Action<JobFinding> report)
    {
        if (!_watched.TryGetValue(path, out var watched) || watched.Observation is not { } observation)
            return;
        watched.Observation = null;
        using (observation)
            LiveEditDiskVerification.RequireUnchanged([], observation.Verify(CancellationToken.None), report);
    }

    /// <summary>
    /// Verifies and ends every observation, for a span in which the files are read in ways that would break it. The approved
    /// states and the modification times stay, so <see cref="Resume"/> compares with what was first observed.
    /// </summary>
    internal void Suspend(Action<JobFinding> report)
    {
        foreach (var path in _watched.Keys)
            Close(path, report);
    }

    /// <summary>Observes every file again after <see cref="Suspend"/>, and requires each to be what it was.</summary>
    internal void Resume(Action<JobFinding> report, CancellationToken cancel)
    {
        foreach (var path in _watched.Keys)
            AfterOpen(path, report, cancel);
    }

    public void Dispose()
    {
        foreach (var watched in _watched.Values)
            watched.Observation?.Dispose();
        _watched.Clear();
    }

    private static FileWriteObservation Observe(string path, CancellationToken cancel)
    {
        var observation = FileWriteObservation.Arm([path], cancel);
        try
        {
            observation.CaptureBaseline(cancel);
            return observation;
        }
        catch
        {
            observation.Dispose();
            throw;
        }
    }
}
