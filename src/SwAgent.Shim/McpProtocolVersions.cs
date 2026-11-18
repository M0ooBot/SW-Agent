namespace SwAgent.Shim;

/// <summary>
/// The MCP protocol versions the no-bridge server negotiates on <c>initialize</c> (SPEC/01 §11):
/// the versions the bridge's MCP SDK (ModelContextProtocol 2.4.0) accepts through the
/// <c>initialize</c> handshake, oldest first. A client asking for one of them gets it; any other
/// request gets <see cref="Newest"/>, as the SDK answers. Update it with the SDK pin.
/// </summary>
/// <remarks>
/// SDK 2.4.0 also speaks 2026-07-28, the revision without the <c>initialize</c> handshake
/// (per-request metadata, <c>server/discover</c>). The no-bridge server does not: a client on that
/// revision gets -32601 for <c>server/discover</c> and falls back to <c>initialize</c>.
/// </remarks>
internal static class McpProtocolVersions
{
    /// <summary>The versions, oldest first.</summary>
    public static IReadOnlyList<string> Supported { get; } = ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"];

    /// <summary>The newest version, answered to a request for any version not in <see cref="Supported"/>.</summary>
    public static string Newest => Supported[^1];

    /// <summary>The version to answer a client's <c>initialize</c> with.</summary>
    /// <param name="requested">The client's <c>protocolVersion</c>, or null when it gave none.</param>
    /// <returns>The requested version when supported, else <see cref="Newest"/>.</returns>
    public static string Negotiate(string? requested) =>
        requested is not null && Supported.Contains(requested, StringComparer.Ordinal) ? requested : Newest;
}
