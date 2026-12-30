using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Query;

/// <summary>
/// A query compiled and loaded into its own collectible <see cref="QueryLoadContext"/>.
/// </summary>
/// <remarks>
/// <para>
/// Lifetime is counted in holds: the <see cref="QueryCompileResult"/> that returned it holds it
/// until disposed, and <see cref="QueryCache"/> holds it while cached. When the last hold is
/// released the context is unloaded and this object drops its delegate, so a stale reference
/// to it does not keep the context alive (the context is collected once nothing else, no running
/// code and no object of the query's types, refers to it).
/// </para>
/// <para>Thread-safe; <see cref="Execute"/> runs on the calling thread.</para>
/// </remarks>
internal sealed class CompiledQuery
{
    private readonly Lock _gate = new();
    private QueryLoadContext? _context;
    private Delegate? _run;
    private int _holds = 1;
    private readonly CompileContract _contract;

    internal CompiledQuery(string key, QueryLoadContext context, Delegate run, long imageBytes)
    {
        Key = key;
        _contract = run is Action<SwAgent.ScriptContext> ? CompileContract.Script : CompileContract.Query;
        ImageBytes = imageBytes;
        _context = context;
        _run = run;
    }

    /// <summary>Whether this is a script or a query.</summary>
    internal CompileContract Contract => _contract;

    /// <summary>Whether a script's SolidWorks and Kit calls are timed.</summary>
    internal CallTimingMode Calls { get; set; }

    /// <summary>How long preparing a timed script's methods took.</summary>
    internal TimeSpan PrepareTime { get; set; }

    /// <summary>The script's loaded assembly.</summary>
    internal System.Reflection.Assembly Assembly
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_run is null, this);
                return _run.Method.Module.Assembly;
            }
        }
    }

    /// <summary>The cache key: SHA-256 (hex) of the Kit version and the code.</summary>
    internal string Key { get; }

    /// <summary>The size of the emitted assembly and its PDB, which the cache's byte limits count.</summary>
    internal long ImageBytes { get; }

    /// <summary>Whether the last hold was released and the context unloaded.</summary>
    internal bool IsUnloaded
    {
        get
        {
            lock (_gate)
                return _holds == 0;
        }
    }

    /// <summary>
    /// Runs the query with <paramref name="runtime"/> installed as the thread's Kit runtime, and
    /// <paramref name="materialize"/> on its value inside the same scope, so lazy sequences that
    /// call <c>Kit.Read</c> while being enumerated still find the job's runtime (DESIGN.md §11.1:
    /// the query, the materialisation and the serialisation run on the STA thread, inside the
    /// deadline). Call it on the job's (STA) thread. Exceptions from the query or from
    /// <paramref name="materialize"/> propagate unchanged; map them with
    /// <see cref="QueryFailures.FromException"/>. A job cancelled while it ran ends in
    /// <see cref="OperationCanceledException"/> even if the query caught the one Kit threw.
    /// </summary>
    /// <typeparam name="T">What <paramref name="materialize"/> makes of the value; it must not refer to the query's own types (anonymous types, lambdas), or it keeps the context alive.</typeparam>
    /// <param name="runtime">The job's runtime.</param>
    /// <param name="materialize">Turns the query's value into plain data (the JSON walker).</param>
    /// <returns>What <paramref name="materialize"/> returned.</returns>
    /// <exception cref="ObjectDisposedException">The query was unloaded (every hold released).</exception>
    internal T Execute<T>(IKitRuntime runtime, Func<object?, T> materialize)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(materialize);
        Func<object?> run;
        lock (_gate)
            run = GetRun<Func<object?>>();
        T value;
        using (KitRuntime.Install(runtime))
            value = materialize(run());
        runtime.Cancel.ThrowIfCancellationRequested();
        return value;
    }

    /// <summary>Runs the query with no Kit runtime installed (the worker's warm-up, which calls no Kit).</summary>
    /// <returns>The query's value.</returns>
    internal object? RunWithoutRuntime()
    {
        Func<object?> run;
        lock (_gate)
            run = GetRun<Func<object?>>();
        return run();
    }

    /// <summary>Executes a trusted script on the worker's STA with its per-job Kit runtime.</summary>
    internal void ExecuteScript(IKitRuntime runtime, ScriptContext scriptContext)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(scriptContext);
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("A script must run on the worker's STA thread.");
        Action<ScriptContext> run;
        lock (_gate)
            run = GetRun<Action<ScriptContext>>();
        runtime.Cancel.ThrowIfCancellationRequested();
        SnippetOptionWatch.Around(() =>
        {
            using (KitRuntime.Install(runtime))
            using (JobMeasurements.Snippet())
                run(scriptContext);
        }, runtime.Cancel);
        scriptContext.ValidateResult();
    }

    private T GetRun<T>() where T : Delegate
    {
        ObjectDisposedException.ThrowIf(_run is null, this);
        return _run as T ?? throw new InvalidOperationException("The compiled body uses the other execution contract.");
    }

    /// <summary>Adds a hold (the cache's, or a further result's).</summary>
    /// <exception cref="InvalidOperationException">Every hold was already released.</exception>
    internal void AddHold()
    {
        lock (_gate)
        {
            if (_holds == 0)
                throw new InvalidOperationException("The compiled query was already unloaded.");
            _holds++;
        }
    }

    /// <summary>Releases a hold; the last one unloads the context.</summary>
    internal void ReleaseHold()
    {
        QueryLoadContext? unload = null;
        lock (_gate)
        {
            if (_holds == 0)
                throw new InvalidOperationException("A compiled query's hold was released twice.");
            if (--_holds == 0)
            {
                unload = _context;
                _context = null;
                _run = null;
            }
        }
        unload?.Unload();
    }

    /// <summary>A weak reference to the load context, for tests that prove it is collected.</summary>
    /// <returns>The reference.</returns>
    /// <exception cref="InvalidOperationException">The context was already released.</exception>
    internal WeakReference ContextReference()
    {
        lock (_gate)
            return new WeakReference(_context ?? throw new InvalidOperationException("The compiled query was already unloaded."));
    }
}
