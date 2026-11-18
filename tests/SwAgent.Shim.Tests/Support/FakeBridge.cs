using System.IO.Pipes;
using SwAgent.Core.Ipc;

namespace SwAgent.Shim.Tests.Support;

/// <summary>
/// A stand-in for the bridge's agent pipe of a test instance (<c>--instance</c>): accepts one
/// connection, reads the hello and answers it; after that the test speaks on <see cref="Pipe"/>.
/// </summary>
internal sealed class FakeBridge : IAsyncDisposable
{
    private readonly NamedPipeServerStream _server;

    /// <summary>Listens on the agent pipe of <paramref name="instance"/> for the current user.</summary>
    public FakeBridge(string instance)
    {
        _server = new NamedPipeServerStream(
            Endpoints.AgentPipeName(CurrentUser.Sid(), instance),
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    /// <summary>The connected pipe, at the first MCP byte after <see cref="AcceptAsync"/>.</summary>
    public Stream Pipe => _server;

    /// <summary>Waits for the shim, reads its hello and answers.</summary>
    /// <returns>The hello.</returns>
    public async Task<AgentHello> AcceptAsync(HelloReply reply, CancellationToken cancellationToken)
    {
        await _server.WaitForConnectionAsync(cancellationToken);
        var hello = await HelloLine.ReadHelloAsync(_server, cancellationToken);
        await HelloLine.WriteAsync(_server, reply, cancellationToken);
        return hello;
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
