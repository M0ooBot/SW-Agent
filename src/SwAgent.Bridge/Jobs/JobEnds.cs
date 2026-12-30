namespace SwAgent.Bridge.Jobs;

/// <summary>
/// Both ways a job that reached a worker ends: the worker's answer (<see cref="JobScheduler.WorkerCompleted"/>), and the worker's own
/// end, killed or died (<see cref="JobScheduler.WorkerLost"/>), which raises no completion.
/// </summary>
internal static class JobEnds
{
    /// <summary>Calls <paramref name="ended"/> for each such job; dispose to stop.</summary>
    internal static IDisposable Watch(JobScheduler scheduler, Action<Job> ended)
    {
        scheduler.WorkerCompleted += ended;
        scheduler.WorkerLost += Lost;
        return new Watching(() =>
        {
            scheduler.WorkerCompleted -= ended;
            scheduler.WorkerLost -= Lost;
        });

        void Lost(WorkerEnd end, Job? job, bool executing)
        {
            if (job is not null)
                ended(job);
        }
    }

    private sealed class Watching(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
