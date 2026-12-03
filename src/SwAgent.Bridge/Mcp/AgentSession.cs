using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>One agent connection (one shim), from its hello (DESIGN.md §6.2, SPEC/01 §11).</summary>
/// <param name="SessionId">The shim's session id: it owns the jobs the session starts.</param>
/// <param name="Caller">Where the agent runs, for reading and rendering paths.</param>
/// <param name="Client">The shim's version.</param>
/// <param name="McpClientName">Optional name from the initialized MCP client. It is a display label.</param>
internal sealed record AgentSession(string SessionId, CallerInfo Caller, string Client, string? McpClientName = null)
{
    internal ServiceDispatch? ServiceDispatch { get; init; }

    internal SessionLifetime? Lifetime { get; init; }

    internal bool IsExpired => Lifetime?.IsExpired == true;

    public Action<string?>? Initialized { get; init; }

    public string MonitorLabel => Label(SessionId, Caller.Distro, Caller.Kind.ToString().ToLowerInvariant(), Client, SafeLabel(McpClientName));

    internal static string Label(string session, string? distro, string? caller, string shim, string? client)
    {
        var prefix = SafeLabel(session);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)).AsSpan(0, 4));
        return $"{(string.IsNullOrEmpty(client) ? $"SW-Agent shim {SafeLabel(shim)}" : client)} · " +
            $"{(string.IsNullOrEmpty(distro) ? SafeLabel(caller) : SafeLabel(distro))} · {prefix[..Math.Min(8, prefix.Length)]}/{digest}";
    }

    public string DisplayClient => SafeLabel(McpClientName) is { Length: > 0 } name ? name :
        $"SW-Agent shim {SafeLabel(Client)} · session {SessionRef(SessionId)}";

    /// <summary>
    /// A stable label for a session that other clients may see. A session id authenticates its session (a hello with
    /// the same id resumes it), so results shown to other sessions carry this SHA-256 prefix instead of the id.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns><c>s-</c> and twelve hex digits.</returns>
    internal static string SessionRef(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return "s-" + SessionDigest(sessionId)[..12];
    }

    internal static string SessionDigest(string sessionId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));

    internal static string SafeLabel(string? value) => value is null ? string.Empty :
        new string(value.Where(character => !char.IsControl(character) &&
            char.GetUnicodeCategory(character) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            .Take(120).ToArray()).Trim();
}

// A reconnect within grace shares the lifetime. A reconnect after grace starts a new lifetime.
internal sealed class SessionLifetime
{
    private volatile bool _expired;

    internal bool IsExpired => _expired;

    internal void Expire() => _expired = true;
}
