using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>One agent connection (one shim), from its hello (DESIGN.md §6.2, SPEC/01 §11).</summary>
/// <param name="SessionId">The shim's session id: it owns the jobs the session starts.</param>
/// <param name="Caller">Where the agent runs, for reading and rendering paths.</param>
/// <param name="Client">The shim's version.</param>
internal sealed record AgentSession(string SessionId, CallerInfo Caller, string Client);
