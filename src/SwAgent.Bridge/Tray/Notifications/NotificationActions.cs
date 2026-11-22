namespace SwAgent.Bridge.Tray;

/// <summary>Single-use actions tied to the lifetime of one bridge and scoped to one validated subject.</summary>
internal sealed class NotificationActions(TimeProvider time)
{
    private static readonly TimeSpan Expiration = TimeSpan.FromDays(1);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (DateTimeOffset Expires, Func<Task<bool>> Apply)> _entries = [];

    public Guid Add(Func<Task<bool>> apply)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var existing in _entries)
            {
                if (existing.Value.Expires <= now)
                    _entries.Remove(existing.Key);
            }
            if (_entries.Count >= 256)
                _entries.Remove(_entries.MinBy(entry => entry.Value.Expires).Key);
            var token = Guid.NewGuid();
            _entries.Add(token, (now + Expiration, apply));
            return token;
        }
    }

    public Func<Task<bool>>? Take(Guid token)
    {
        lock (_gate)
            return _entries.Remove(token, out var entry) && entry.Expires > time.GetUtcNow() ? entry.Apply : null;
    }
}
