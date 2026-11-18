using System.Text;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>The hello line is read byte by byte, so the MCP bytes after it stay in the pipe (SPEC/01 §11).</summary>
public sealed class HelloLineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hello_line_leaves_the_following_bytes_unread()
    {
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize"}""" + "\n";
        var hello = new AgentHello(ClientRole.Agent, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows);

        using var pipe = new MemoryStream();
        await HelloLine.WriteAsync(pipe, hello, Ct);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(initialize), Ct);
        pipe.Position = 0;

        Assert.Equal(hello, await HelloLine.ReadHelloAsync(pipe, Ct));
        using var rest = new StreamReader(pipe);
        Assert.Equal(initialize, await rest.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task Reply_round_trips_and_tolerates_crlf()
    {
        using var pipe = new MemoryStream();
        await HelloLine.WriteAsync(pipe, new HelloReply(false, "older shim"), Ct);
        Assert.Equal((byte)'\n', pipe.ToArray()[^1]);

        using var crlf = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}\r\n"));
        Assert.Equal(new HelloReply(true), await HelloLine.ReadReplyAsync(crlf, Ct));

        pipe.Position = 0;
        Assert.Equal(new HelloReply(false, "older shim"), await HelloLine.ReadReplyAsync(pipe, Ct));
    }

    [Fact]
    public async Task Stream_ending_before_the_newline_is_a_protocol_error()
    {
        using var pipe = new MemoryStream(Encoding.UTF8.GetBytes("""{"ok":true}"""));
        await Assert.ThrowsAsync<IpcProtocolException>(() => HelloLine.ReadReplyAsync(pipe, Ct));
    }

    [Fact]
    public async Task Overlong_line_is_a_protocol_error()
    {
        using var pipe = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', HelloLine.MaxLineBytes) + "\n"));
        await Assert.ThrowsAsync<IpcProtocolException>(() => HelloLine.ReadLineAsync(pipe, Ct));
    }

    [Fact]
    public async Task Line_at_the_limit_is_accepted()
    {
        var body = new string('x', HelloLine.MaxLineBytes - 1);
        using var pipe = new MemoryStream(Encoding.UTF8.GetBytes(body + "\n"));
        Assert.Equal(body.Length, (await HelloLine.ReadLineAsync(pipe, Ct)).Length);
    }

    [Fact]
    public async Task Invalid_hello_is_a_protocol_error()
    {
        using var pipe = new MemoryStream(Encoding.UTF8.GetBytes("""{"role":"agent"}""" + "\n"));
        await Assert.ThrowsAsync<IpcProtocolException>(() => HelloLine.ReadHelloAsync(pipe, Ct));
    }
}
