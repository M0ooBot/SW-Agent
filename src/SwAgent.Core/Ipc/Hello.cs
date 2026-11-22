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
/// <param name="Resumed">True when the shim connects again after its pipe dropped (protocol 2, SPEC/02 §10.5); absent on a first connect.</param>
/// <param name="Service">Required registration for the app role.</param>
public sealed record AgentHello(
    ClientRole Role,
    int Protocol,
    string Client,
    string SessionId,
    CallerPlatform? Caller = null,
    string? Distro = null,
    string? Automount = null,
    bool? Resumed = null,
    ServiceClientRegistration? Service = null)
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

    /// <summary>Checks the hello: a defined role, a protocol version, a session id, and for an agent a complete caller.</summary>
    /// <exception cref="IpcProtocolException">The hello is not valid.</exception>
    public void Validate()
    {
        Wire.Defined(Role, "hello.role");
        Wire.Require(Protocol >= 1, "hello: protocol must be 1 or more.");
        Wire.Require(!string.IsNullOrWhiteSpace(Client), "hello: client is empty.");
        Wire.Require(!string.IsNullOrWhiteSpace(SessionId), "hello: sessionId is empty.");
        Wire.Require(Role is not (ClientRole.Agent or ClientRole.App) || Caller is not null,
            "hello: an agent or app names its caller.");
        Wire.Require((Role == ClientRole.App) == (Service is not null), "hello: service registration belongs to the app role.");
        Service?.Validate();
        Wire.Require(Caller == CallerPlatform.Wsl || (Distro is null && Automount is null), "hello: distro and automount belong to a WSL caller.");
        if (Caller is { } platform)
        {
            Wire.Defined(platform, "hello.caller");
            try
            {
                _ = ToCallerInfo();
            }
            catch (ArgumentException ex)
            {
                throw new IpcProtocolException("hello: " + ex.Message, ex);
            }
        }
    }
}

/// <summary>The bridge's answer to a hello: one JSON line.</summary>
/// <param name="Ok">Whether the connection is accepted.</param>
/// <param name="Reason">Why not, when refused.</param>
/// <param name="Service">Negotiated service capabilities for an accepted app connection.</param>
public sealed record HelloReply(bool Ok, string? Reason = null, ServiceClientAgreement? Service = null)
{
    /// <summary>Checks the reply: a refusal gives a reason, an acceptance none.</summary>
    /// <exception cref="IpcProtocolException">The reply is not valid.</exception>
    public void Validate()
    {
        Wire.Require(Ok ? Reason is null : !string.IsNullOrWhiteSpace(Reason), "hello reply: a refusal, and only a refusal, gives a reason.");
        Wire.Require(Ok || Service is null, "hello reply: a refusal has no service agreement.");
        Service?.Validate();
    }
}

/// <summary>Who connects to the agent pipe (DESIGN.md §6.2).</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ClientRole>))]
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

    /// <summary>
    /// A test driving a Debug bridge started with <c>--test-commands</c> (SPEC/02 §16): one command line,
    /// one answer line. Every other bridge refuses it.
    /// </summary>
    [JsonStringEnumMemberName("test")]
    Test,
}
