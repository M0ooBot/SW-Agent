namespace SwAgent.Shim;

/// <summary>Which side ended a relay.</summary>
internal enum RelayEnd
{
    /// <summary>The agent closed stdin (or stdout broke): the session is over.</summary>
    AgentClosed,

    /// <summary>The bridge's pipe ended or broke.</summary>
    BridgeClosed,
}

/// <summary>
/// The connected session (SPEC/01 §11): stdin to the pipe and the pipe to stdout, byte for byte,
/// with no parsing. It ends as soon as either side ends; the shim then exits, so a dropped pipe
/// ends the session and <c>/mcp</c> → reconnect starts a fresh shim (the reconnecting relay is
/// Phase B).
/// </summary>
internal static class Relay
{
    private const int BufferSize = 64 * 1024;

    /// <summary>Relays until one side ends.</summary>
    /// <param name="agentIn">The agent's requests (stdin).</param>
    /// <param name="agentOut">The agent's responses (stdout).</param>
    /// <param name="bridge">The connected pipe, after the hello.</param>
    /// <param name="cancellationToken">Stops the relay.</param>
    /// <returns>Which side ended it.</returns>
    /// <remarks>
    /// The pump that is still running when this returns is cancelled but not awaited: a read of a
    /// console or anonymous-pipe stdin cannot be cancelled, and the shim exits right after.
    /// </remarks>
    public static async Task<RelayEnd> RunAsync(Stream agentIn, Stream agentOut, Stream bridge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agentIn);
        ArgumentNullException.ThrowIfNull(agentOut);
        ArgumentNullException.ThrowIfNull(bridge);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var up = PumpAsync(agentIn, bridge, readEnd: RelayEnd.AgentClosed, writeEnd: RelayEnd.BridgeClosed, stop.Token);
        var down = PumpAsync(bridge, agentOut, readEnd: RelayEnd.BridgeClosed, writeEnd: RelayEnd.AgentClosed, stop.Token);
        var first = await Task.WhenAny(up, down).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        return await first.ConfigureAwait(false);
    }

    private static async Task<RelayEnd> PumpAsync(Stream from, Stream to, RelayEnd readEnd, RelayEnd writeEnd, CancellationToken cancellationToken)
    {
        // Run off the caller's thread at once: a synchronous stdin stream may block in ReadAsync.
        await Task.Yield();
        var buffer = new byte[BufferSize];
        while (true)
        {
            int read;
            try
            {
                read = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return readEnd;
            }
            if (read == 0)
                return readEnd;

            try
            {
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await to.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return writeEnd;
            }
        }
    }
}
