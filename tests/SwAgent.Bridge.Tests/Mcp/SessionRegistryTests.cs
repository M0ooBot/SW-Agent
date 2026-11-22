using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>The session registry (SPEC/02 §10.5): resume, replace, and the 60 s grace on a fake clock.</summary>
public sealed class SessionRegistryTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
    private readonly MemoryLog _log = new();

    private SessionRegistry Registry() => new(_log, _time);

    [Fact]
    public void A_dropped_session_is_kept_for_60_s_then_expires()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello();
        var lease = registry.Open(hello, () => { });
        Assert.Null(Assert.Single(registry.Snapshot()).DisconnectedAt);

        lease.Dispose();
        Assert.Equal(_time.GetUtcNow(), Assert.Single(registry.Snapshot()).DisconnectedAt);
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Single(registry.Snapshot());
        Assert.False(_log.Has("session.expired"));

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(registry.Snapshot());
        Assert.Contains(_log.Lines, l => l.StartsWith("session.expired " + hello.SessionId, StringComparison.Ordinal));
    }

    [Fact]
    public void A_hello_with_a_known_id_within_the_grace_resumes_the_session()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello();
        registry.Open(hello, () => { }).Dispose();
        _time.Advance(TimeSpan.FromSeconds(30));

        using var again = registry.Open(hello with { Resumed = true }, () => { });
        Assert.Contains(_log.Lines, l => l.StartsWith("session.resumed " + hello.SessionId + " known=true after 30.0 s", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromMinutes(5));
        var entry = Assert.Single(registry.Snapshot());
        Assert.Null(entry.DisconnectedAt);
        Assert.False(_log.Has("session.expired"));
    }

    [Fact]
    public void A_hello_for_an_id_still_connected_closes_the_old_connection_first()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello();
        var closed = 0;
        var old = registry.Open(hello, () => closed++);
        using var replacement = registry.Open(hello, () => { });
        Assert.Equal(1, closed);
        Assert.True(_log.Has("session.replaced"));

        // The old connection ending afterwards changes nothing: the session is the new connection's.
        old.Dispose();
        Assert.Null(Assert.Single(registry.Snapshot()).DisconnectedAt);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Single(registry.Snapshot());
    }

    [Fact]
    public void Initialization_from_a_superseded_connection_cannot_replace_the_retained_client_label()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello("first-session");
        using var old = registry.Open(hello, () => { });
        old.Initialized("Claude\u202e Code");
        using var latest = registry.Open(hello with { Resumed = true }, () => { });
        old.Initialized("A stale client");
        Assert.Equal("Claude Code", Assert.Single(registry.Snapshot()).ClientName);
        latest.Initialized("Codex");
        Assert.StartsWith("Codex · Ubuntu · first-se/", Assert.Single(registry.Snapshot()).Label, StringComparison.Ordinal);
        using var samePrefix = registry.Open(FakeShim.Hello("first-something-else"), () => { });
        samePrefix.Initialized("Codex");
        Assert.Equal(2, registry.Snapshot().Select(session => session.Label).Distinct().Count());
    }

    [Fact]
    public void A_restarted_bridge_takes_a_resumed_hello_it_never_saw_as_a_new_entry()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello() with { Resumed = true };
        using var lease = registry.Open(hello, () => { });
        Assert.Single(registry.Snapshot());
        Assert.Contains(_log.Lines, l => l.StartsWith("session.resumed " + hello.SessionId + " known=false", StringComparison.Ordinal));

        using var fresh = registry.Open(FakeShim.Hello(), () => { });
        Assert.Single(_log.Lines, l => l.StartsWith("session.resumed", StringComparison.Ordinal));
        Assert.Equal(2, registry.Snapshot().Count);
        Assert.All(registry.Snapshot(), s => Assert.Equal(ClientRole.Agent, s.Role));
    }

    [Fact]
    public void A_session_that_comes_back_after_expiry_is_a_new_entry()
    {
        using var registry = Registry();
        var hello = FakeShim.Hello();
        registry.Open(hello, () => { }).Dispose();
        _time.Advance(TimeSpan.FromSeconds(61));
        using var later = registry.Open(hello with { Resumed = true }, () => { });
        Assert.Contains(_log.Lines, l => l.StartsWith("session.resumed " + hello.SessionId + " known=false", StringComparison.Ordinal));
    }
}
