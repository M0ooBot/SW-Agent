namespace SwAgent;

/// <summary>
/// Holds the <see cref="IKitRuntime"/> of the job running on the current thread. The worker
/// installs it on its STA thread for each job (visible to SwAgent.Host only). Thread-local, so a
/// <see cref="Kit"/> call from any other thread finds no runtime and fails instead of calling COM
/// off the STA thread.
/// </summary>
internal static class KitRuntime
{
    [ThreadStatic]
    private static IKitRuntime? _current;

    /// <summary>The current thread's runtime, or null outside a job.</summary>
    internal static IKitRuntime? Current => _current;

    /// <summary>The current thread's runtime.</summary>
    /// <exception cref="InvalidOperationException">No job runs on this thread.</exception>
    internal static IKitRuntime Required => _current ?? throw new InvalidOperationException(
        "Kit is available only inside a SW-Agent job (sw_query, a script or a snippet), on the thread the job runs on.");

    /// <summary>Installs <paramref name="runtime"/> for the current thread until the returned scope is disposed.</summary>
    /// <param name="runtime">The job's runtime.</param>
    /// <returns>A scope that restores the previous runtime; dispose it on the same thread.</returns>
    internal static Scope Install(IKitRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var previous = _current;
        _current = runtime;
        return new Scope(runtime, previous);
    }

    /// <summary>Restores the runtime that was installed before.</summary>
    internal readonly struct Scope : IDisposable
    {
        private readonly IKitRuntime _installed;
        private readonly IKitRuntime? _previous;

        internal Scope(IKitRuntime installed, IKitRuntime? previous)
        {
            _installed = installed;
            _previous = previous;
        }

        public void Dispose()
        {
            if (!ReferenceEquals(_current, _installed))
                throw new InvalidOperationException("A Kit runtime scope was disposed out of order or on another thread.");
            _current = _previous;
        }
    }
}
