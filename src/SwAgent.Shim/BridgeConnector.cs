using System.IO.Pipes;
using SwAgent.Core.Ipc;

namespace SwAgent.Shim;

/// <summary>
/// Connects once to the bridge's agent pipe and does the hello exchange (SPEC/01 §11): a 2 s
/// connect timeout, then at most 5 s for the reply. Every failure becomes a
/// <see cref="BridgeUnavailable"/> reason for the no-bridge server; nothing is retried (the
/// reconnecting shim is Phase B).
/// </summary>
internal static class BridgeConnector
{
    /// <summary>How long to wait for the pipe.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait for the hello reply, the write of the hello included.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Connects to the pipe and does the hello exchange.</summary>
    /// <param name="pipeName">The agent pipe name (<see cref="Endpoints.AgentPipeName"/>).</param>
    /// <param name="hello">The hello to send.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The connected pipe, positioned at the first MCP byte; or why there is none.</returns>
    public static async Task<BridgeLink> ConnectAsync(string pipeName, AgentHello hello, CancellationToken cancellationToken)
    {
        // CurrentUserOnly on the client also checks that the pipe's owner is this user, so another
        // user's process cannot pose as the bridge.
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try
            {
                await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new BridgeLink(null, BridgeUnavailable.NotRunning());
            }
            catch (UnauthorizedAccessException ex)
            {
                return new BridgeLink(null, PipeNotOwned(ex.Message));
            }
            catch (IOException ex)
            {
                return new BridgeLink(null, BridgeUnavailable.Failed($"connecting to the SW-Agent pipe failed ({ex.Message})"));
            }

            var why = await HandshakeAsync(pipe, hello, HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            if (why is not null)
                return new BridgeLink(null, why);

            var link = new BridgeLink(pipe, null);
            pipe = null;
            return link;
        }
        finally
        {
            if (pipe is not null)
                await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The reason when the pipe's owner check fails. Besides another user's pipe, that happens when
    /// SW-Agent runs elevated and this agent does not (an elevated process's objects belong to
    /// Administrators), or the other way round.
    /// </summary>
    /// <param name="detail">The exception message.</param>
    /// <returns>The reason.</returns>
    public static BridgeUnavailable PipeNotOwned(string detail) => BridgeUnavailable.Failed(
        $"the SW-Agent pipe is not owned by this user ({detail}); this happens when SW-Agent and this agent run at different elevation (one as administrator): run both at the same level");

    /// <summary>
    /// Writes the hello and reads the reply, together within <paramref name="timeout"/>. The reply is
    /// read byte by byte (<see cref="HelloLine"/>), so the stream is left at the first MCP byte.
    /// </summary>
    /// <param name="pipe">The connected pipe.</param>
    /// <param name="hello">The hello.</param>
    /// <param name="timeout">The limit for the exchange.</param>
    /// <param name="cancellationToken">Cancels the exchange.</param>
    /// <returns>Null when the bridge accepted the session; else why not.</returns>
    public static async Task<BridgeUnavailable?> HandshakeAsync(Stream pipe, AgentHello hello, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(hello);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await HelloLine.WriteAsync(pipe, hello, limit.Token).ConfigureAwait(false);
            var reply = await HelloLine.ReadReplyAsync(pipe, limit.Token).ConfigureAwait(false);
            return reply.Ok ? null : BridgeUnavailable.Refused(reply.Reason!);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BridgeUnavailable.Failed($"the SW-Agent bridge did not answer the hello within {timeout.TotalSeconds:0} s");
        }
        catch (IpcProtocolException ex)
        {
            return BridgeUnavailable.Failed($"the SW-Agent bridge's answer to the hello was not understood ({ex.Message})");
        }
        catch (IOException ex)
        {
            return BridgeUnavailable.Failed($"the SW-Agent pipe broke during the hello ({ex.Message})");
        }
    }
}

/// <summary>The outcome of <see cref="BridgeConnector.ConnectAsync"/>: exactly one of a pipe and a reason.</summary>
/// <param name="Pipe">The connected pipe, after an accepted hello; the caller owns it.</param>
/// <param name="Unavailable">Why there is no bridge.</param>
internal sealed record BridgeLink(Stream? Pipe, BridgeUnavailable? Unavailable);
