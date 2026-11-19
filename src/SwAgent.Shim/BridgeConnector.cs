using System.IO.Pipes;
using SwAgent.Core.Ipc;

namespace SwAgent.Shim;

/// <summary>Why a connect gave no pipe.</summary>
internal enum ConnectFailure
{
    /// <summary>It worked.</summary>
    None,

    /// <summary>No instance of the pipe came free in time (gone again, or every instance busy): try again soon.</summary>
    Unavailable,

    /// <summary>The pipe belongs to another user or elevation: tried again every 30 s.</summary>
    NotOwned,

    /// <summary>The bridge refused the hello: not tried again in this session.</summary>
    Refused,

    /// <summary>Anything else (a broken pipe, a hello reply not understood, no reply in time): try again soon.</summary>
    Failed,
}

/// <summary>The outcome of a connect: a pipe after an accepted hello, or why not.</summary>
/// <param name="Pipe">The connected pipe, positioned at the first MCP byte; the caller owns it.</param>
/// <param name="Failure">Why there is none.</param>
/// <param name="Detail">The bridge's reason for a refusal, or what went wrong.</param>
internal sealed record ConnectResult(Stream? Pipe, ConnectFailure Failure, string Detail)
{
    /// <summary>A failure.</summary>
    /// <param name="failure">Why.</param>
    /// <param name="detail">The detail.</param>
    /// <returns>The result.</returns>
    public static ConnectResult Fail(ConnectFailure failure, string detail) => new(null, failure, detail);
}

/// <summary>Connects to the bridge and does the hello exchange.</summary>
internal interface IBridgeConnector
{
    /// <summary>Connects once.</summary>
    /// <param name="hello">The hello to send.</param>
    /// <param name="cancellationToken">Cancels the attempt.</param>
    /// <returns>The pipe, or why not.</returns>
    Task<ConnectResult> ConnectAsync(AgentHello hello, CancellationToken cancellationToken);
}

/// <summary>
/// Connects to the bridge's agent pipe and does the hello exchange (SPEC/01 §11, SPEC/02 §10.3): a 2 s connect
/// timeout, then at most 5 s for the reply.
/// </summary>
/// <param name="pipeName">The agent pipe name (<see cref="Endpoints.AgentPipeName"/>).</param>
internal sealed class BridgeConnector(string pipeName) : IBridgeConnector
{
    /// <summary>How long to wait for a pipe instance.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait for the hello reply, the write of the hello included.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

    /// <inheritdoc/>
    public async Task<ConnectResult> ConnectAsync(AgentHello hello, CancellationToken cancellationToken)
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
                return ConnectResult.Fail(ConnectFailure.Unavailable, "no pipe instance came free within 2 s");
            }
            catch (UnauthorizedAccessException ex)
            {
                return ConnectResult.Fail(ConnectFailure.NotOwned, ex.Message);
            }
            catch (IOException ex)
            {
                return ConnectResult.Fail(ConnectFailure.Failed, $"connecting to the SW-Agent pipe failed ({ex.Message})");
            }

            var outcome = await HandshakeAsync(pipe, hello, HandshakeTimeout, cancellationToken).ConfigureAwait(false);
            if (outcome.Failure != ConnectFailure.None)
                return outcome;

            var connected = new ConnectResult(pipe, ConnectFailure.None, "");
            pipe = null;
            return connected;
        }
        finally
        {
            if (pipe is not null)
                await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes the hello and reads the reply, together within <paramref name="timeout"/>. The reply is read byte by
    /// byte (<see cref="HelloLine"/>), so the stream is left at the first MCP byte.
    /// </summary>
    /// <param name="pipe">The connected pipe.</param>
    /// <param name="hello">The hello.</param>
    /// <param name="timeout">The limit for the exchange.</param>
    /// <param name="cancellationToken">Cancels the exchange.</param>
    /// <returns>No failure (and no pipe: the caller has it) when the bridge accepted the session; else why not.</returns>
    public static async Task<ConnectResult> HandshakeAsync(Stream pipe, AgentHello hello, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(hello);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await HelloLine.WriteAsync(pipe, hello, limit.Token).ConfigureAwait(false);
            var reply = await HelloLine.ReadReplyAsync(pipe, limit.Token).ConfigureAwait(false);
            return reply.Ok ? new ConnectResult(null, ConnectFailure.None, "") : ConnectResult.Fail(ConnectFailure.Refused, reply.Reason!);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConnectResult.Fail(ConnectFailure.Failed, $"the SW-Agent bridge did not answer the hello within {timeout.TotalSeconds:0} s");
        }
        catch (IpcProtocolException ex)
        {
            return ConnectResult.Fail(ConnectFailure.Failed, $"the SW-Agent bridge's answer to the hello was not understood ({ex.Message})");
        }
        catch (IOException ex)
        {
            return ConnectResult.Fail(ConnectFailure.Failed, $"the SW-Agent pipe broke during the hello ({ex.Message})");
        }
    }
}
