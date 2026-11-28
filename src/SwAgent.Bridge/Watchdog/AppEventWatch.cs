using System.Globalization;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Watchdog;

/// <summary>
/// One slot's reader of the Application log for crash (1000) and hang (1002) reports about the SolidWorks the slot's
/// watchdog watches (issue #12). Its own thread, apart from the watchdog's, so a slow or stuck Event Log service never
/// delays dialog and hang detection (SPEC/02 §5.1 rows 4 and 10, held calls, kill decisions): every
/// <see cref="Interval"/> it reads, from the process's start time the first time and only records past the newest one
/// seen afterwards (from the start time again when the log was cleared), and waits at most <see cref="ReadTimeout"/>; a
/// read still running then is left to finish and taken at a later turn, and no second read starts meanwhile, until it
/// runs <see cref="AbandonAfter"/> and is abandoned. Win32 (the event log API), never COM. A failure is logged once
/// per kind, until a read succeeds again.
/// </summary>
internal sealed class AppEventWatch : IDisposable
{
    /// <summary>How often the log is read.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>How long one turn waits for a read.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A read still running this long is abandoned (left to end on its own, its answer unused) and a fresh one starts, so
    /// one read the Event Log service never answers does not stop the watch for good. At most <see cref="MaxAbandoned"/>
    /// abandoned reads may still be running; past that the watch waits for them, logged once.
    /// </summary>
    public static readonly TimeSpan AbandonAfter = TimeSpan.FromSeconds(60);

    /// <summary>The most abandoned reads left running (each holds a thread-pool thread).</summary>
    public const int MaxAbandoned = 2;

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
    private (InstanceRef For, DateTimeOffset Started, Task<Read> Read)? _pending;
    private readonly List<Task> _abandoned = [];
    private long? _oldest; // the log's oldest record number at the last read: lower now means it was cleared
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

    /// <summary>
    /// Whether a read should drop its record-number filter: the log was cleared (its newest record is below the cursor, or
    /// its oldest went down), so numbering started again. The read's time filter (the process start) keeps it correct, and
    /// the history drops what it saw already (record id and time).
    /// </summary>
    /// <param name="afterRecord">The cursor.</param>
    /// <param name="range">The log's records now, or null when unknown.</param>
    /// <param name="previousOldest">The log's oldest record at the last read, or null.</param>
    /// <returns>True when the log restarted its numbering.</returns>
    internal static bool Restarted(long afterRecord, AppLogRange? range, long? previousOldest) =>
        afterRecord > 0 && range is { } now && (now.Newest < afterRecord || previousOldest is { } before && now.Oldest < before);

    /// <summary>One turn: takes a read that finished, or starts one when due and waits for it up to the timeout.</summary>
    /// <returns>The reports published by this turn.</returns>
    internal IReadOnlyList<AppEvent> Poll()
    {
        var target = _target();
        var watched = target is null ? null : new InstanceRef(target.Pid, target.Start);
        _abandoned.RemoveAll(t => t.IsCompleted);
        if (_pending is { } pending)
        {
            if (pending.Read.IsCompleted && pending.For == watched)
            {
                _pending = null;
                return Take(pending.For, pending.Read);
            }
            if (pending.For != watched)
                Abandon(pending.Read, "another SolidWorks is watched");
            else if (_time.GetUtcNow() - pending.Started >= AbandonAfter && _abandoned.Count < MaxAbandoned)
                Abandon(pending.Read, string.Create(CultureInfo.InvariantCulture, $"it ran {AbandonAfter.TotalSeconds} s"));
            else
            {
                if (!_slowLogged)
                    _log.Event("appEvents.slow", $"{_slot}: an Application-log read has not finished; no new one starts until it does");
                _slowLogged = true;
                return [];
            }
        }
        if (target is null || watched is null)
            return [];
        var instance = watched;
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
        var (since, after, oldest) = (target.Start, _afterRecord, _oldest);
        var read = Task.Run(() =>
        {
            var range = _source.Range();
            var restarted = Restarted(after, range, oldest);
            return new Read(_source.SolidWorksEvents(since, restarted ? 0 : after), range, restarted);
        });
        try
        {
            if (!read.Wait(_readTimeout))
            {
                _pending = (instance, now, read);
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

    private void Abandon(Task read, string why)
    {
        _pending = null;
        if (!read.IsCompleted)
            _abandoned.Add(read);
        _slowLogged = false;
        _log.Event("appEvents.abandoned", $"{_slot}: an Application-log read was abandoned ({why}); a fresh one starts");
    }

    private List<AppEvent> Take(InstanceRef instance, Task<Read> read)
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
        var answer = read.Result;
        if (answer.Range is { } range)
            _oldest = range.Oldest;
        if (answer.Restarted)
        {
            _afterRecord = 0; // numbering started again; the newest record read below sets the cursor
            _log.Event("appEvents.logCleared", $"{_slot}: the Application log was cleared; read again from the SolidWorks start time");
        }
        var fresh = new List<AppEvent>();
        foreach (var report in answer.Events)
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

    // One read's answer: the reports, the log's record range then, and whether the record filter was dropped for a cleared log.
    private sealed record Read(IReadOnlyList<AppEvent> Events, AppLogRange? Range, bool Restarted);
}
