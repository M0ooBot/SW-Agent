namespace SwAgent.Bridge;

/// <summary>
/// The bridge's single-instance mutex (SPEC/01 §5.1): <c>Local\SwAgent.Bridge.&lt;SID&gt;[-&lt;instance&gt;]</c>,
/// held for the bridge's lifetime. A second bridge of the same user and instance finds it taken and exits.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private bool _owned;

    private SingleInstance(Mutex mutex)
    {
        _mutex = mutex;
        _owned = true;
    }

    /// <summary>Takes the mutex, or answers null when another bridge holds it.</summary>
    /// <param name="name">The mutex name (<see cref="Core.Ipc.Endpoints.BridgeMutexName"/>).</param>
    /// <returns>The held instance, or null.</returns>
    public static SingleInstance? TryAcquire(string name)
    {
        var mutex = new Mutex(initiallyOwned: false, name);
        try
        {
            if (mutex.WaitOne(TimeSpan.Zero))
                return new SingleInstance(mutex);
        }
        catch (AbandonedMutexException)
        {
            // A bridge that crashed left it: it is ours now.
            return new SingleInstance(mutex);
        }
        mutex.Dispose();
        return null;
    }

    /// <summary>Releases the mutex (on the thread that took it).</summary>
    public void Dispose()
    {
        if (_owned)
        {
            _owned = false;
            _mutex.ReleaseMutex();
        }
        _mutex.Dispose();
    }
}
