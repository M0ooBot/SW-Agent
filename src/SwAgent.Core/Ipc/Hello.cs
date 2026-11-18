using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>
/// The first line a client sends on the agent pipe, before any MCP traffic (DESIGN.md §6.2,
/// SPEC/01 §11): one JSON object ending in <c>\n</c>. Read and written by <see cref="HelloLine"/>.
/// </summary>
/// <param name="Role">Who is connecting.</param>
/// <param name="Protocol">The client's protocol version (<see cref="HelloLine.ProtocolVersion"/>).</param>
/// <param name="Client">The client's version, for example <c>0.1.0</c>.</param>
/// <param name="SessionId">A GUID the shim generates at start.</param>
/// <param name="Caller">The caller platform (agents).</param>
/// <param name="Distro">The WSL distro (WSL callers).</param>
/// <param name="Automount">The WSL automount root (WSL callers).</param>
public sealed record AgentHello(
    ClientRole Role,
    int Protocol,
    string Client,
    string SessionId,
    CallerPlatform? Caller = null,
    string? Distro = null,
    string? Automount = null)
{
    /// <summary>The caller described by this hello.</summary>
    /// <returns>The validated caller.</returns>
    /// <exception cref="ArgumentException">The hello has no caller, or an invalid WSL caller.</exception>
    public CallerInfo ToCallerInfo()
    {
        var caller = Caller switch
        {
            CallerPlatform.Windows => CallerInfo.Windows,
            CallerPlatform.Wsl => new CallerInfo(CallerPlatform.Wsl, Distro, Automount ?? CallerInfo.DefaultAutomount),
            _ => throw new ArgumentException("The hello names no caller."),
        };
        caller.Validate();
        return caller;
    }
}

/// <summary>The bridge's answer to a hello: one JSON line.</summary>
/// <param name="Ok">Whether the connection is accepted.</param>
/// <param name="Reason">Why not, when refused.</param>
public sealed record HelloReply(bool Ok, string? Reason = null);

/// <summary>Who connects to the agent pipe (DESIGN.md §6.2).</summary>
public enum ClientRole
{
    /// <summary>An agent session through the shim.</summary>
    [JsonStringEnumMemberName("agent")]
    Agent,

    /// <summary>A forwarded hook event.</summary>
    [JsonStringEnumMemberName("hook")]
    Hook,

    /// <summary>The live monitor.</summary>
    [JsonStringEnumMemberName("monitor")]
    Monitor,

    /// <summary>An application such as SW File Manager.</summary>
    [JsonStringEnumMemberName("app")]
    App,
}
