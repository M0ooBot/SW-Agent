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
/// most the timeout and then gets <see cref="FinalPathOutcome.Unresponsive"/>. A probe thread whose
/// current probe has run longer than the timeout is stuck: the next caller that notices (before
/// queueing, or after its own wait timed out) gives the queue a fresh thread and leaves the stuck
/// one to the operating system.</para>
/// <para>What timed out is remembered for a while, so later probes answer at once instead of
/// waiting again: a UNC root (<c>\\server\share</c>, the unit an SMB timeout blocks), or, for a
/// drive path, the parent folder of the prefix that hung and everything below it, but never the
/// drive root: a path one level down (<c>C:\Vault</c>) is its own key (a junction on <c>C:</c>
/// that leads to a dead share must not make all of <c>C:\</c> unresponsive, nor cost the timeout
/// once per file in the folder).</para>
/// <para><see cref="ProbeFresh"/> is the gate's probe (DESIGN.md §12.3): it ignores and does not
/// feed that skip list.</para>
/// <para>The caller's wait does not pump messages (it spins briefly, then on Windows calls
/// <c>WaitForSingleObject</c>), so no COM call can re-enter the worker's STA thread inside a path
/// comparison. <see cref="GetSubstTarget"/> and <see cref="GetNetworkDriveTarget"/> are local
/// lookups and pass straight through.</para>
/// </remarks>
public sealed partial class TimeBoundedPathSystem : IBoundedPathSystem, IDisposable
{
    /// <summary>The default probe limit.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>How long a root or folder that timed out is skipped by default.</summary>
    public static readonly TimeSpan DefaultUnresponsiveFor = TimeSpan.FromMinutes(1);

    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 0x102;
    private static readonly long SpinTicks = Stopwatch.Frequency / 10_000; // 100 µs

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
        CheckTimeout(_timeout, nameof(timeout));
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
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsSkipped(path))
                return FinalPathProbe.Unresponsive;
        }

        var (probe, hung) = Run(windowsPath, _timeout);
        if (hung)
        {
            lock (_lock)
                _unresponsiveUntil[SkipKey(path)] = _time.GetUtcNow() + _unresponsiveFor;
        }
        return probe;
    }

    /// <inheritdoc/>
    public FinalPathProbe ProbeFresh(string windowsPath, TimeSpan timeout)
    {
        _ = WindowsPath.Parse(windowsPath);
        CheckTimeout(timeout, nameof(timeout));
        lock (_lock)
            ObjectDisposedException.ThrowIf(_disposed, this);
        return Run(windowsPath, timeout).Probe;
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

    private static void CheckTimeout(TimeSpan timeout, string name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero, name);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, TimeSpan.FromMilliseconds(int.MaxValue - 1), name);
    }

    // The skip key: a UNC root; on a drive, the parent folder of the path that hung, but never the
    // drive root (C:\Vault hanging must not skip all of C:), so a path one level down keys itself.
    private static string SkipKey(WindowsPath path) =>
        path.IsUnc ? path.Root : path.Take(Math.Max(Math.Min(1, path.Segments.Length), path.Segments.Length - 1)).PlainForm;

    /// <summary>Runs one probe on the probe thread; Hung is true when it started and did not finish in time.</summary>
    private (FinalPathProbe Probe, bool Hung) Run(string windowsPath, TimeSpan timeout)
    {
        using var request = new ProbeRequest(windowsPath);
        if (!Enqueue(request))
            return (FinalPathProbe.Unresponsive, false);

        bool done;
        try
        {
            done = WaitNoPump(request.Done, timeout);
        }
        catch
        {
            _ = AbandonAndReplaceIfStuck(request, out _);
            throw;
        }
        if (done)
            return (request.Result, false);

        var startedBy = AbandonAndReplaceIfStuck(request, out var lateResult);
        if (lateResult is { } result)
            return (result, false); // finished between the timeout and the abandon
        return (FinalPathProbe.Unresponsive, startedBy is not null);
    }

    private bool Enqueue(ProbeRequest request)
    {
        // Twice: the thread read may have been replaced (and closed) just before the add.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ProbeThread thread;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_probeThread.IsStuck(_timeout))
                    _probeThread = _probeThread.Replace();
                thread = _probeThread;
            }
            if (thread.TryEnqueue(request))
                return true;
        }
        return false;
    }

    // After a wait that timed out (or failed). Abandoning first means no thread can start the
    // request afterwards, so the thread that started it (if any) is known for certain. That thread,
    // or the current thread if its probe has run past the timeout, is stuck: give the queue a new one.
    private ProbeThread? AbandonAndReplaceIfStuck(ProbeRequest request, out FinalPathProbe? lateResult)
    {
        var startedBy = request.Abandon(out lateResult);
        if (lateResult is not null)
            return startedBy;
        lock (_lock)
        {
            if (!_disposed && (ReferenceEquals(startedBy, _probeThread) || _probeThread.IsStuck(_timeout)))
                _probeThread = _probeThread.Replace();
        }
        return startedBy;
    }

    private bool IsSkipped(WindowsPath path)
    {
        var now = _time.GetUtcNow();
        foreach (var expired in _unresponsiveUntil.Where(e => e.Value <= now).Select(e => e.Key).ToList())
            _unresponsiveUntil.Remove(expired);

        if (path.IsUnc)
            return _unresponsiveUntil.ContainsKey(path.Root);
        var key = path.PlainForm;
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    /// <summary>One probe: its path, its result, which thread started it, and who gives up first.</summary>
    private sealed class ProbeRequest(string path) : IDisposable
    {
        private readonly Lock _gate = new();
        private ProbeThread? _startedBy;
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

        /// <summary>Called by a probe thread before probing; false when the caller already gave up.</summary>
        public bool TryStart(ProbeThread thread)
        {
            lock (_gate)
            {
                if (_abandoned)
                    return false;
                _startedBy = thread;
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

        /// <summary>Called by the caller after its wait timed out: returns the thread that started the probe (null if none did), and the result if it finished just in time.</summary>
        public ProbeThread? Abandon(out FinalPathProbe? result)
        {
            lock (_gate)
            {
                result = _completed ? _result : null;
                if (!_completed)
                    _abandoned = true;
                return _startedBy;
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
        private long _busySince; // Stopwatch timestamp of the probe in progress; 0 when idle

        public ProbeThread(IPathSystem inner)
        {
            _inner = inner;
            var thread = new Thread(Run) { IsBackground = true, Name = "SwAgent path probe" };
            thread.Start();
        }

        /// <summary>Whether the probe in progress has run longer than <paramref name="timeout"/>.</summary>
        public bool IsStuck(TimeSpan timeout)
        {
            var since = Interlocked.Read(ref _busySince);
            return since != 0 && Stopwatch.GetElapsedTime(since) > timeout;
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
                if (!request.TryStart(this))
                    continue;
                Interlocked.Exchange(ref _busySince, Stopwatch.GetTimestamp());
                FinalPathProbe result;
                try
                {
                    result = _inner.ProbeFinalPath(request.Path);
                }
#pragma warning disable CA1031 // A failing probe must not end the probe thread; it is an Error, never Missing.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    result = FinalPathProbe.Error(ex.HResult);
                }
                finally
                {
                    Interlocked.Exchange(ref _busySince, 0);
                }
                request.Complete(result);
            }
        }
    }
}
