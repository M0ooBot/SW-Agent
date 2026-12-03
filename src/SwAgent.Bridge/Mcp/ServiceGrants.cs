using System.Security.Cryptography;
using System.Text.Json;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>Ephemeral authority for service jobs. Tokens never enter job arguments or records.</summary>
internal sealed class ServiceGrants(TimeProvider time)
{
    internal const string ToolName = "sw_grant_service";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _connected = [];
    private volatile bool _enabled;

    internal Lock AdmissionGate => _gate;

    internal event Action? ToolListChanged;

    internal bool DeveloperEnabled
    {
        get => _enabled;
        set
        {
            lock (_gate)
            {
                if (_enabled == value)
                    return;
                _enabled = value;
                if (!value)
                    foreach (var grant in _grants.Values.Where(grant => grant.Connection is null && grant.Track is null))
                        grant.Revoked = true;
            }
            ToolListChanged?.Invoke();
        }
    }

    internal void Connect(Guid connection, string name)
    {
        lock (_gate)
            _connected.Add(connection, name);
    }

    internal void Disconnect(Guid connection)
    {
        lock (_gate)
        {
            _connected.Remove(connection);
            foreach (var grant in _grants.Values.Where(grant => grant.Connection == connection))
                grant.Revoked = true;
        }
    }

    internal ToolResult Ask(AgentSession session, string service, string effects, int minutes)
    {
        lock (_gate)
        {
            if (!_enabled)
                return ToolResult.Failure(ErrorCode.NotFound, $"SW-Agent has no tool '{ToolName}'.");
            if (session.IsExpired)
                return ToolResult.Failure(ErrorCode.Cancelled, "The owning session expired before the grant was created.");
            if (!_connected.ContainsValue(service))
                return ToolResult.Failure(ErrorCode.InvalidArgument, "The named service must be connected using service version 2.");
            var token = Mint(session, service, effects, time.GetUtcNow().AddMinutes(minutes), null);
            return ToolResult.Success("Service grant minted.", ("grant", token));
        }
    }

    internal string Inject(AgentSession session, string service, string effects, DateTimeOffset expiry, Guid connection,
        Action<RoutedServiceJob>? track = null)
    {
        lock (_gate)
        {
            if (session.IsExpired)
                throw new ExtensionUnavailableException(ErrorCode.Cancelled, "The owning session expired before the routed grant was created.");
            return Mint(session, service, effects, expiry, connection, track);
        }
    }

    internal void Track(string token, RoutedServiceJob job)
    {
        lock (_gate)
            if (_grants.TryGetValue(token, out var grant))
                grant.Track?.Invoke(job);
    }

    internal bool ContainsGrant(ServiceSubmitMessage submission)
    {
        string[] tokens;
        lock (_gate)
            tokens = [.. _grants.Keys];
        return tokens.Length > 0 && (ContainsText(submission.RequestKey) ||
            ContainsText(submission.InitiatingSessionId) || ContainsText(submission.StudyId) || ContainsElement(submission.Input));

        bool ContainsText(string? value) => value is { Length: >= 64 } &&
            tokens.Any(token => value.Contains(token, StringComparison.OrdinalIgnoreCase));

        bool ContainsElement(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => ContainsText(value.GetString()),
            JsonValueKind.Object => value.EnumerateObject().Any(property => ContainsText(property.Name) || ContainsElement(property.Value)),
            JsonValueKind.Array => value.EnumerateArray().Any(ContainsElement),
            _ => false,
        };
    }

#if DEBUG
    internal string? InjectForTest(AgentSession session, string service)
    {
        lock (_gate)
        {
            var connections = _connected.Where(pair => pair.Value == service).Select(pair => pair.Key).ToArray();
            return connections is [var connection] ? Mint(session, service, "read-only", time.GetUtcNow().AddMinutes(1), connection) : null;
        }
    }
#endif

    internal void Revoke(string token)
    {
        lock (_gate)
            if (_grants.TryGetValue(token, out var grant))
            {
                grant.Revoked = true;
                grant.Track = null;
            }
    }

    internal void RevokeSession(string sessionId)
    {
        lock (_gate)
            foreach (var grant in _grants.Values.Where(grant => grant.Session.SessionId == sessionId &&
                (grant.Session.Lifetime is null || grant.Session.IsExpired)))
                grant.Revoked = true;
    }

    internal (AgentSession? Session, ToolResult? Error) Authorize(string token, string service, string owner, Guid connection,
        string effects, bool requireRouted = false)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(token, out var grant))
                return Refused("The grant is unknown. Grants do not outlive the bridge. Request a new grant.");
            if (grant.Service != service)
                return Refused("The grant belongs to another service.");
            if (requireRouted && grant.Track is null && !grant.Revoked)
                return Refused("A launched extension needs the grant injected for its routed tool call.");
            if (grant.Connection is { } bound && bound != connection)
                return Refused("The grant is bound to another service connection.");
            if (grant.Owner is { } first && first != owner)
                return Refused("The grant belongs to another service owner.");
            if (grant.Revoked || grant.Session.IsExpired)
                return Refused("The grant was revoked.");
            if (time.GetUtcNow() >= grant.Expiry)
                return Refused("The grant expired.");
            // Bind the first presenting owner even if this request exceeds the ceiling.
            grant.Owner ??= owner;
            if (!Covers(grant.Effects, effects))
                return Refused("The requested effect exceeds the grant's effect ceiling.");
            return (grant.Session, null);
        }
    }

    private string Mint(AgentSession session, string service, string effects, DateTimeOffset expiry, Guid? connection,
        Action<RoutedServiceJob>? track = null)
    {
        var now = time.GetUtcNow();
        foreach (var expired in _grants.Where(pair => pair.Value.Expiry < now.AddHours(-1)).Select(pair => pair.Key).ToArray())
            _grants.Remove(expired);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _grants.Add(token, new(session with { Initialized = null }, service, effects, expiry, connection) { Track = track });
        return token;
    }

    private static (AgentSession?, ToolResult) Refused(string message) => (null, ToolResult.Failure(ErrorCode.InvalidArgument, message));

    private static bool Covers(string ceiling, string effects) => effects == "read-only" || effects == ceiling ||
        ceiling == "modifies-models" && effects is "edits-open-document" or "writes-new-files";

    private sealed record Grant(AgentSession Session, string Service, string Effects, DateTimeOffset Expiry, Guid? Connection)
    {
        internal string? Owner { get; set; }
        internal bool Revoked { get; set; }
        internal Action<RoutedServiceJob>? Track { get; set; }
    }
}

internal sealed record RoutedServiceJob(Func<ClientJobReceipt?> Poll, Func<ToolResult> Cancel);

internal sealed record ServiceDispatch(JobId JobId, string? ChangeId, string Name, string? SessionId, CallerInfo SessionCaller,
    Action<Job> Track, CancellationToken Cancellation = default)
{
    internal string? Extension { get; init; }

    internal ServiceJobAttribution Attribution => new(Name, SessionId, null, JobId.Value)
    {
        SessionOwned = SessionId is not null,
        Extension = Extension,
    };
}
