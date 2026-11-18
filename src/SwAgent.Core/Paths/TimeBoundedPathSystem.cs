namespace SwAgent.Core.Paths;

/// <summary>
/// Puts a time limit on the one <see cref="IPathSystem"/> question that touches the file system,
/// <see cref="TryGetFinalPath"/>: opening a handle on an unreachable share can block for tens of
/// seconds (an SMB connect timeout), and path identity is computed inside queries with a deadline.
/// </summary>
/// <remarks>
/// Each probe runs on its own thread; the caller waits at most the timeout and then gets null (the
/// canonicalizer falls back to the lexical form). A share or drive whose probe timed out is
/// remembered as unresponsive for a while, so later probes under it answer null at once instead
/// of waiting again. A probe that timed out keeps its thread until the operating system gives up.
/// <see cref="GetSubstTarget"/> and <see cref="GetNetworkDriveTarget"/> are local lookups and pass
/// straight through.
/// </remarks>
public sealed class TimeBoundedPathSystem : IPathSystem
{
    /// <summary>The default probe limit.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a root that timed out is skipped by default.</summary>
    public static readonly TimeSpan DefaultUnresponsiveFor = TimeSpan.FromMinutes(1);

    private readonly IPathSystem _inner;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _unresponsiveFor;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, DateTimeOffset> _unresponsiveUntil = new(PathIdentity.Comparer);

    /// <summary>Bounds <paramref name="inner"/>.</summary>
    /// <param name="inner">The resolver to bound.</param>
    /// <param name="timeout">The longest a final-path probe may take; <see cref="DefaultTimeout"/> when null.</param>
    /// <param name="unresponsiveFor">How long a root whose probe timed out is skipped; <see cref="DefaultUnresponsiveFor"/> when null.</param>
    /// <param name="time">The clock; the system clock when null.</param>
    public TimeBoundedPathSystem(IPathSystem inner, TimeSpan? timeout = null, TimeSpan? unresponsiveFor = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _timeout = timeout ?? DefaultTimeout;
        _unresponsiveFor = unresponsiveFor ?? DefaultUnresponsiveFor;
        _time = time ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero, nameof(timeout));
    }

    /// <inheritdoc/>
    public string? GetSubstTarget(char driveLetter) => _inner.GetSubstTarget(driveLetter);

    /// <inheritdoc/>
    public string? GetNetworkDriveTarget(char driveLetter) => _inner.GetNetworkDriveTarget(driveLetter);

    /// <inheritdoc/>
    public string? TryGetFinalPath(string windowsPath)
    {
        var root = WindowsPath.Parse(windowsPath).Root;
        lock (_unresponsiveUntil)
        {
            if (_unresponsiveUntil.TryGetValue(root, out var until))
            {
                if (_time.GetUtcNow() < until)
                    return null;
                _unresponsiveUntil.Remove(root);
            }
        }

        var probe = Task.Factory.StartNew(
            () => _inner.TryGetFinalPath(windowsPath),
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);

        bool finished;
        try
        {
            finished = probe.Wait(_timeout);
        }
        catch (AggregateException)
        {
            return null; // the probe failed: treat the path as not resolvable
        }

        if (finished)
            return probe.Result;

        lock (_unresponsiveUntil)
            _unresponsiveUntil[root] = _time.GetUtcNow() + _unresponsiveFor;
        _ = probe.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return null;
    }
}
