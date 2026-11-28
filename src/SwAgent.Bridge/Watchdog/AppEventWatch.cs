using System.Globalization;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Watchdog;

/// <summary>
/// One slot's reader of the Application log for crash (1000) and hang (1002) reports about the SolidWorks the slot's
/// watchdog watches (issue #12). Its own thread, apart from the watchdog's, so a slow or stuck Event Log service never
/// delays dialog and hang detection (SPEC/02 §5.1 rows 4 and 10, held calls, kill decisions): every
/// <see cref="Interval"/> it reads, from the process's start time the first time and only records past the newest one
/// seen afterwards, and waits at most <see cref="ReadTimeout"/>; a read still running then is left to finish and taken
/// at a later turn, and no second read starts meanwhile. Win32 (the event log API), never COM. A failure is logged once
/// per kind, until a read succeeds again.
/// </summary>
internal sealed class AppEventWatch : IDisposable
{
    /// <summary>How often the log is read.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>How long one turn waits for a read.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private readonly SlotId _slot;
    private readonly Func<WatchTarget?> _target;
    private readonly IAppEventSource _source;
    private readonly TimeProvider _time;
    private readonly IBridgeLog _log;
    private readonly TimeSpan _readTimeout;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _stopping;

    // On this watch's thread only (tests call Poll instead).
    private InstanceRef? _for;
    private long _afterRecord;
    private DateTimeOffset? _readAt;
    private (InstanceRef For, Task<IReadOnlyList<AppEvent>> Read)? _pending;
    private string? _lastFailure;
    private bool _slowLogged;
    private string? _lastTurnFailure;

    /// <summary>A watch; <see cref="Start"/> starts its thread.</summary>
    /// <param name="slot">The slot, for the log.</param>
    /// <param name="target">What the slot's watchdog watches now.</param>
    /// <param name="source">The Application log.</param>
    /// <param name="time">The clock.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="readTimeout">How long one turn waits for a read; <see cref="ReadTimeout"/> when null (tests shorten it).</param>
    public AppEventWatch(SlotId slot, Func<WatchTarget?> target, IAppEventSource source, TimeProvider time, IBridgeLog log, TimeSpan? readTimeout = null)
    {
        _slot = slot;
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _readTimeout = readTimeout ?? ReadTimeout;
    }

    /// <summary>Raised, on the watch's thread, with the reports about the watched SolidWorks not published before.</summary>
    public event Action<IReadOnlyList<AppEvent>>? Seen;

    /// <summary>Starts the watch's thread.</summary>
    public void Start()
    {
        if (_thread is not null)
            throw new InvalidOperationException("The watch is already started.");
        _thread = new Thread(Run) { IsBackground = true, Name = $"SW-Agent event log ({_slot})" };
        _thread.Start();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        if (_thread is null || _thread.Join(TimeSpan.FromSeconds(2)))
            _wake.Dispose();
    }

    /// <summary>One turn: takes a read that finished, or starts one when due and waits for it up to the timeout.</summary>
    /// <returns>The reports published by this turn.</returns>
    internal IReadOnlyList<AppEvent> Poll()
    {
        if (_pending is { } pending)
        {
            if (!pending.Read.IsCompleted)
            {
                if (!_slowLogged)
                    _log.Event("appEvents.slow", $"{_slot}: an Application-log read has not finished; no new one starts until it does");
                _slowLogged = true;
                return [];
            }
            _pending = null;
            return Take(pending.For, pending.Read);
        }
        if (_target() is not { } target)
            return [];
        var instance = new InstanceRef(target.Pid, target.Start);
        if (instance != _for)
        {
            _for = instance;
            _afterRecord = 0;
            _readAt = null;
        }
        var now = _time.GetUtcNow();
        if (_readAt is { } last && now - last < Interval)
            return [];
        _readAt = now;
        var (since, after) = (target.Start, _afterRecord);
        var read = Task.Run(() => _source.SolidWorksEvents(since, after));
        try
        {
            if (!read.Wait(_readTimeout))
            {
                _pending = (instance, read);
                if (!_slowLogged)
                    _log.Event("appEvents.slow", string.Create(CultureInfo.InvariantCulture, $"{_slot}: an Application-log read took longer than {_readTimeout.TotalSeconds} s; it is taken when it finishes"));
                _slowLogged = true;
                return [];
            }
        }
        catch (AggregateException)
        {
            // Read.Wait rethrows the read's failure: Take reports it.
        }
        return Take(instance, read);
    }

    private List<AppEvent> Take(InstanceRef instance, Task<IReadOnlyList<AppEvent>> read)
    {
        _slowLogged = false;
        if (read.Exception is { } failed)
        {
            var error = failed.InnerException ?? failed;
            var failure = $"{error.GetType().Name}: {error.Message}";
            if (failure != _lastFailure)
                _log.Event("appEvents.failed", $"{_slot}: {failure}");
            _lastFailure = failure;
            return [];
        }
        _lastFailure = null; // a read ran and succeeded: the next failure is told again
        if (instance != _for)
            return []; // a slow read for a process no longer watched
        var fresh = new List<AppEvent>();
        foreach (var report in read.Result)
        {
            _afterRecord = Math.Max(_afterRecord, report.RecordId);
            if (!report.Of(instance.Pid, instance.Start))
                continue;
            fresh.Add(report);
            var detail = string.Create(CultureInfo.InvariantCulture, $"{_slot}: SolidWorks PID {report.Pid}: event {report.EventId} at {report.At:O} {report.ExceptionCode} {report.Module}");
            _log.Event("appEvents.seen", detail.TrimEnd());
        }
        if (fresh.Count == 0)
            return fresh;
        try
        {
            Seen?.Invoke(fresh);
        }
#pragma warning disable CA1031 // A listener must not stop the watch.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("appEvents.listenerFailed", $"{_slot}: {ex.GetType().Name}: {ex.Message}");
        }
        return fresh;
    }

    private void Run()
    {
        while (!_stopping)
        {
            try
            {
                Poll();
                _lastTurnFailure = null;
            }
#pragma warning disable CA1031 // The watch outlives a turn that fails for another reason than the read (that is Take's); logged once per kind.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                var failure = $"{ex.GetType().Name}: {ex.Message}";
                if (failure != _lastTurnFailure)
                    _log.Event("appEvents.failed", $"{_slot}: {failure}");
                _lastTurnFailure = failure;
            }
            try
            {
                _wake.WaitOne(Interval);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }
}
