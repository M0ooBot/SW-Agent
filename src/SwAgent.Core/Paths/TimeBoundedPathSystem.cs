using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Core.Paths;

/// <summary>
/// Puts a time limit on the one <see cref="IPathSystem"/> question that touches the file system,
/// <see cref="ProbeFinalPath"/>: opening a handle on a share that does not answer can block for
/// tens of seconds (an SMB connect timeout), and path identity is computed inside queries that
/// have a deadline, on the worker's STA thread.
/// </summary>
/// <remarks>
/// <para>Probes run one at a time on a long-lived probe thread fed by a queue; the caller waits at
/// most the timeout and then gets <see cref="FinalPathOutcome.Unresponsive"/>. When a probe that
/// had started times out, its thread is left to the operating system and a fresh probe thread
/// takes over the queue.</para>
/// <para>What timed out is remembered for a while, so later probes answer at once instead of
/// waiting again: a UNC root (<c>\\server\share</c>, the unit an SMB timeout blocks), or, for a
/// drive path, the exact prefix that hung and everything below it (a junction on <c>C:</c> that
/// leads to a dead share must not make all of <c>C:\</c> unresponsive).</para>
/// <para>The caller's wait does not pump messages (on Windows it is a plain
/// <c>WaitForSingleObject</c>), so no COM call can re-enter the worker's STA thread inside a path
/// comparison. <see cref="GetSubstTarget"/> and <see cref="GetNetworkDriveTarget"/> are local
/// lookups and pass straight through.</para>
/// </remarks>
public sealed partial class TimeBoundedPathSystem : IPathSystem, IDisposable
{
    /// <summary>The default probe limit.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a root or prefix that timed out is skipped by default.</summary>
    public static readonly TimeSpan DefaultUnresponsiveFor = TimeSpan.FromMinutes(1);

    private readonly IPathSystem _inner;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _unresponsiveFor;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _unresponsiveUntil = new(PathIdentity.Comparer);
    private ProbeThread _probeThread;
    private bool _disposed;

    /// <summary>Bounds <paramref name="inner"/>.</summary>
    /// <param name="inner">The resolver to bound.</param>
    /// <param name="timeout">The longest a final-path probe may take; <see cref="DefaultTimeout"/> when null.</param>
    /// <param name="unresponsiveFor">How long what timed out is skipped; <see cref="DefaultUnresponsiveFor"/> when null.</param>
    /// <param name="time">The clock for the skip list; the system clock when null.</param>
    public TimeBoundedPathSystem(IPathSystem inner, TimeSpan? timeout = null, TimeSpan? unresponsiveFor = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _timeout = timeout ?? DefaultTimeout;
        _unresponsiveFor = unresponsiveFor ?? DefaultUnresponsiveFor;
        _time = time ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_timeout, TimeSpan.Zero, nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(_timeout, TimeSpan.FromMilliseconds(int.MaxValue), nameof(timeout));
        _probeThread = new ProbeThread(inner);
    }

    /// <inheritdoc/>
    public string? GetSubstTarget(char driveLetter) => _inner.GetSubstTarget(driveLetter);

    /// <inheritdoc/>
    public string? GetNetworkDriveTarget(char driveLetter) => _inner.GetNetworkDriveTarget(driveLetter);

    /// <inheritdoc/>
    public FinalPathProbe ProbeFinalPath(string windowsPath)
    {
        var path = WindowsPath.Parse(windowsPath);
        var key = path.PlainForm;
        var skipKey = path.IsUnc ? path.Root : key;
        ProbeThread thread;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsUnresponsive(path, key))
                return FinalPathProbe.Unresponsive;
            thread = _probeThread;
        }

        using var request = new ProbeRequest(windowsPath);
        if (!thread.TryEnqueue(request))
            return FinalPathProbe.Unresponsive; // the thread was just replaced; a rare race, answered safely

        if (WaitNoPump(request.Done, _timeout))
            return request.Result;

        var started = request.Abandon(out var lateResult);
        if (lateResult is { } result)
            return result; // finished between the timeout and the abandon

        if (started)
        {
            // This probe hung: remember what it hung on and give the queue a fresh thread.
            lock (_lock)
            {
                _unresponsiveUntil[skipKey] = _time.GetUtcNow() + _unresponsiveFor;
                if (ReferenceEquals(_probeThread, thread) && !_disposed)
                    _probeThread = thread.Replace();
            }
        }
        return FinalPathProbe.Unresponsive;
    }

    /// <summary>Stops the probe thread once its queue is empty.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _probeThread.Complete();
        }
    }

    private bool IsUnresponsive(WindowsPath path, string key)
    {
        var now = _time.GetUtcNow();
        foreach (var expired in _unresponsiveUntil.Where(e => e.Value <= now).Select(e => e.Key).ToList())
            _unresponsiveUntil.Remove(expired);

        if (path.IsUnc)
            return _unresponsiveUntil.ContainsKey(path.Root);
        foreach (var prefix in _unresponsiveUntil.Keys)
        {
            if (key.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || (key.Length > prefix.Length && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && (prefix.EndsWith('\\') || key[prefix.Length] == '\\')))
                return true;
        }
        return false;
    }

    // A local probe takes tens of microseconds, so spin briefly before blocking: most probes finish
    // inside the spin, which avoids creating and waiting on a kernel event. Neither part pumps.
    private static bool WaitNoPump(ManualResetEventSlim done, TimeSpan timeout)
    {
        var spinUntil = Stopwatch.GetTimestamp() + SpinTicks;
        var spinner = default(SpinWait);
        while (Stopwatch.GetTimestamp() < spinUntil)
        {
            if (done.IsSet)
                return true;
            spinner.SpinOnce(sleep1Threshold: -1);
        }

        if (!OperatingSystem.IsWindows())
            return done.Wait(timeout);
        var result = WaitForSingleObject(done.WaitHandle.SafeWaitHandle, (uint)timeout.TotalMilliseconds);
        return result switch
        {
            WaitObject0 => true,
            WaitTimeout => false,
            _ => throw new InvalidOperationException($"WaitForSingleObject failed (0x{result:X8}, error {Marshal.GetLastPInvokeError()})."),
        };
    }

    private static readonly long SpinTicks = Stopwatch.Frequency / 10_000; // 100 µs

    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    /// <summary>One probe: its path, its result, and who gives up first.</summary>
    private sealed class ProbeRequest(string path) : IDisposable
    {
        private readonly Lock _gate = new();
        private bool _started;
        private bool _completed;
        private bool _abandoned;
        private FinalPathProbe _result;

        public string Path { get; } = path;

        public ManualResetEventSlim Done { get; } = new(false);

        public FinalPathProbe Result
        {
            get
            {
                lock (_gate)
                    return _result;
            }
        }

        /// <summary>Called by the probe thread before probing; false when the caller already gave up.</summary>
        public bool TryStart()
        {
            lock (_gate)
            {
                if (_abandoned)
                    return false;
                _started = true;
                return true;
            }
        }

        public void Complete(FinalPathProbe result)
        {
            lock (_gate)
            {
                if (_abandoned)
                    return;
                _result = result;
                _completed = true;
                Done.Set();
            }
        }

        /// <summary>Called by the caller after its wait timed out. Returns whether the probe had started; gives the result if it finished just in time.</summary>
        public bool Abandon(out FinalPathProbe? result)
        {
            lock (_gate)
            {
                result = _completed ? _result : null;
                if (!_completed)
                    _abandoned = true;
                return _started;
            }
        }

        // The event is only touched under the gate, and never after the caller has given up, so the
        // caller can dispose it once it has a result or has abandoned the request.
        public void Dispose()
        {
            lock (_gate)
            {
                _abandoned = true;
                Done.Dispose();
            }
        }
    }

    /// <summary>A background thread that runs queued probes one at a time.</summary>
    private sealed class ProbeThread
    {
        private readonly IPathSystem _inner;
        private readonly BlockingCollection<ProbeRequest> _queue = [];

        public ProbeThread(IPathSystem inner)
        {
            _inner = inner;
            var thread = new Thread(Run) { IsBackground = true, Name = "SwAgent path probe" };
            thread.Start();
        }

        public bool TryEnqueue(ProbeRequest request)
        {
            try
            {
                return _queue.TryAdd(request);
            }
            catch (InvalidOperationException)
            {
                return false; // completed: replaced or disposed
            }
        }

        /// <summary>Stops taking work and hands what is still queued to a new thread.</summary>
        public ProbeThread Replace()
        {
            var next = new ProbeThread(_inner);
            _queue.CompleteAdding();
            while (_queue.TryTake(out var pending))
                next.TryEnqueue(pending);
            return next;
        }

        public void Complete() => _queue.CompleteAdding();

        private void Run()
        {
            foreach (var request in _queue.GetConsumingEnumerable())
            {
                if (!request.TryStart())
                    continue;
                FinalPathProbe result;
                try
                {
                    result = _inner.ProbeFinalPath(request.Path);
                }
#pragma warning disable CA1031 // A failing probe must not end the probe thread; it means "not resolvable".
                catch (Exception)
#pragma warning restore CA1031
                {
                    result = FinalPathProbe.Missing;
                }
                request.Complete(result);
            }
        }
    }
}
