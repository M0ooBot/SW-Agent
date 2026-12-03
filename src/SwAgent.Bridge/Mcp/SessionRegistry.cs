using System.Globalization;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The agent sessions the bridge knows (SPEC/02 §10.5, DESIGN.md §6.3 session grace): session id →
/// who, from which client, connected since when, and since when disconnected. A hello with a known id
/// <b>resumes</b> that entry (logged <c>session.resumed</c>); if that id is still connected on another pipe
/// (the drop not noticed yet), the old connection is closed first. After a drop the entry is kept for
/// <see cref="Grace"/>, then removed (<c>session.expired</c>). A new bridge starts empty: a hello that says
/// <c>resumed</c> for an id it never saw is a new entry, logged <c>session.resumed</c> too, since the
/// session itself is an old one.
/// </summary>
/// <remarks>
/// Jobs are owned by session id (SPEC/01), so grace changes nothing for them in Phase B; it gives the
/// identity in logs and <c>status.json</c>'s session counts, and in Phase E1 it decides when a waiting
/// confirmation is cancelled.
/// </remarks>
internal sealed class SessionRegistry : IDisposable
{
    /// <summary>How long a session is kept after its pipe drops (DESIGN.md §6.3).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(60);

    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly TimeSpan _grace;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>An empty registry.</summary>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock (its timers end the grace).</param>
    /// <param name="grace">The grace after a drop; <see cref="Grace"/> when null.</param>
    public SessionRegistry(IBridgeLog log, TimeProvider time, TimeSpan? grace = null)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _grace = grace ?? Grace;
    }

    /// <summary>Raised after a session opens, closes or expires (for <c>status.json</c>'s session counts), outside the lock.</summary>
    public event Action? Changed;

    /// <summary>Raised after a disconnected session's reconnect grace expires.</summary>
    public event Action<string>? Expired;

    /// <summary>How many agent sessions are connected now.</summary>
    public int ConnectedAgents
    {
        get
        {
            lock (_gate)
                return _entries.Values.Count(e => e.Current is not null && e.Info.Role == ClientRole.Agent);
        }
    }

    /// <summary>The sessions known now, connected or in their grace.</summary>
    /// <returns>A snapshot, in no particular order.</returns>
    public IReadOnlyList<SessionInfo> Snapshot()
    {
        lock (_gate)
            return [.. _entries.Values.Select(e => e.Info)];
    }

    /// <summary>Registers a connection that sent an accepted hello.</summary>
    /// <param name="hello">The hello.</param>
    /// <param name="close">Closes this connection; called when another connection takes over its session id.</param>
    /// <returns>The lease: dispose it when the connection ends.</returns>
    public SessionLease Open(AgentHello hello, Action close)
    {
        ArgumentNullException.ThrowIfNull(hello);
        ArgumentNullException.ThrowIfNull(close);
        Action? closeOld = null;
        SessionLease lease;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(hello.SessionId, out var entry))
            {
                entry.ExpiryTimer?.Dispose();
                entry.ExpiryTimer = null;
                entry.ExpiryLease = null;
                if (entry.Current is { } previous)
                {
                    closeOld = previous.Close;
                    _log.Event("session.replaced", $"{hello.SessionId}: a new connection took the session over; the old one is closed");
                }
                var since = entry.Info.DisconnectedAt is { } at ? " after " + (now - at).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "";
                _log.Event("session.resumed", $"{hello.SessionId} known=true{since} client={hello.Client}");
            }
            else
            {
                entry = new Entry();
                _entries.Add(hello.SessionId, entry);
                if (hello.Resumed == true)
                    _log.Event("session.resumed", $"{hello.SessionId} known=false (a session this bridge never saw: it restarted) client={hello.Client}");
            }
            entry.Info = new SessionInfo(hello.SessionId, hello.Caller?.ToString().ToLowerInvariant(), hello.Client, hello.Role, now, null)
            {
                Distro = hello.Distro,
                ClientName = entry.Info?.ClientName,
            };
            lease = new SessionLease(this, hello.SessionId, close, entry.Lifetime);
            entry.Current = lease;
        }
        closeOld?.Invoke();
        RaiseChanged();
        return lease;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _entries.Values)
                entry.ExpiryTimer?.Dispose();
            _entries.Clear();
        }
    }

    private void Closed(SessionLease lease)
    {
        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(lease.SessionId, out var entry) || !ReferenceEquals(entry.Current, lease))
                return; // a newer connection holds the session
            entry.Current = null;
            entry.Info = entry.Info with { DisconnectedAt = _time.GetUtcNow() };
            entry.ExpiryLease = lease;
            entry.ExpiryTimer = _time.CreateTimer(_ => Expire(lease), null, _grace, Timeout.InfiniteTimeSpan);
        }
        RaiseChanged();
    }

    private void Initialized(SessionLease lease, string? name)
    {
        var safe = AgentSession.SafeLabel(name);
        if (safe.Length == 0)
            return;
        lock (_gate)
        {
            if (!_entries.TryGetValue(lease.SessionId, out var entry) || !ReferenceEquals(entry.Current, lease) ||
                entry.Info.ClientName == safe)
                return;
            entry.Info = entry.Info with { ClientName = safe };
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
#pragma warning disable CA1031 // A listener must not break the registry.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("session.listenerFailed", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Expire(SessionLease lease)
    {
        var sessionId = lease.SessionId;
        lock (_gate)
        {
            if (_disposed || !_entries.TryGetValue(sessionId, out var entry) ||
                !ReferenceEquals(entry.ExpiryLease, lease) || entry.Current is not null)
                return;
            entry.ExpiryTimer?.Dispose();
            entry.Lifetime.Expire();
            _entries.Remove(sessionId);
        }
        _log.Event("session.expired", $"{sessionId}: not back within {_grace.TotalSeconds:0} s");
        try { Expired?.Invoke(sessionId); }
#pragma warning disable CA1031 // A timer listener must not bring down the bridge.
        catch (Exception ex) { _log.Event("session.listenerFailed", $"{ex.GetType().Name}: {ex.Message}"); }
#pragma warning restore CA1031
        RaiseChanged();
    }

    private sealed class Entry
    {
        public SessionLifetime Lifetime { get; } = new();

        public SessionInfo Info { get; set; } = null!;

        public SessionLease? Current { get; set; }

        public ITimer? ExpiryTimer { get; set; }

        public SessionLease? ExpiryLease { get; set; }
    }

    /// <summary>One connection's hold on its session; disposing it starts the grace.</summary>
    internal sealed class SessionLease : IDisposable
    {
        private readonly SessionRegistry _registry;
        private int _disposed;

        internal SessionLease(SessionRegistry registry, string sessionId, Action close, SessionLifetime lifetime)
        {
            _registry = registry;
            SessionId = sessionId;
            Close = close;
            Lifetime = lifetime;
        }

        internal SessionLifetime Lifetime { get; }

        /// <summary>The session id.</summary>
        public string SessionId { get; }

        /// <summary>Closes the connection.</summary>
        internal Action Close { get; }

        internal void Initialized(string? name) => _registry.Initialized(this, name);

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _registry.Closed(this);
        }
    }
}

/// <summary>What the registry knows about one session.</summary>
/// <param name="SessionId">The shim's session id.</param>
/// <param name="Caller">The caller platform (<c>windows</c>, <c>wsl</c>), or null.</param>
/// <param name="Client">The shim's version.</param>
/// <param name="Role">Who connected.</param>
/// <param name="ConnectedAt">When its current or last connection was made.</param>
/// <param name="DisconnectedAt">When its connection dropped; null while connected.</param>
internal sealed record SessionInfo(string SessionId, string? Caller, string Client, ClientRole Role, DateTimeOffset ConnectedAt, DateTimeOffset? DisconnectedAt)
{
    public string? Distro { get; init; }
    public string? ClientName { get; init; }
    public string Label => AgentSession.Label(SessionId, Distro, Caller, Client, ClientName);
}
