using System.Text.Json;

namespace SwAgent.Core.Ipc;

/// <summary>
/// JSON for the pipe messages, through the source-generated context. Every message is validated
/// on the way out and on the way in, so a peer can never hand over an undefined enum value or a
/// result that is both ok and failed.
/// </summary>
public static class IpcSerializer
{
    /// <summary>A message as UTF-8 JSON.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The JSON bytes.</returns>
    /// <exception cref="IpcProtocolException">The message is not valid.</exception>
    public static byte[] Serialize(IpcMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        message.Validate();
        return JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.IpcMessage);
    }

    /// <summary>A message from UTF-8 JSON.</summary>
    /// <param name="json">The JSON bytes.</param>
    /// <returns>The message.</returns>
    /// <exception cref="IpcProtocolException">The JSON is not a known, complete, valid message.</exception>
    public static IpcMessage Deserialize(ReadOnlySpan<byte> json)
    {
        var message = Read(json, static j => JsonSerializer.Deserialize(j, IpcJsonContext.Default.IpcMessage), "message");
        message.Validate();
        return message;
    }

    /// <summary>A hello as UTF-8 JSON (without the newline).</summary>
    /// <param name="hello">The hello.</param>
    /// <returns>The JSON bytes.</returns>
    /// <exception cref="IpcProtocolException">The hello is not valid.</exception>
    public static byte[] Serialize(AgentHello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        hello.Validate();
        return JsonSerializer.SerializeToUtf8Bytes(hello, IpcJsonContext.Default.AgentHello);
    }

    /// <summary>A hello reply as UTF-8 JSON (without the newline).</summary>
    /// <param name="reply">The reply.</param>
    /// <returns>The JSON bytes.</returns>
    /// <exception cref="IpcProtocolException">The reply is not valid.</exception>
    public static byte[] Serialize(HelloReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        reply.Validate();
        return JsonSerializer.SerializeToUtf8Bytes(reply, IpcJsonContext.Default.HelloReply);
    }

    /// <summary>A hello from UTF-8 JSON.</summary>
    /// <param name="json">The JSON bytes.</param>
    /// <returns>The hello.</returns>
    /// <exception cref="IpcProtocolException">The JSON is not a valid hello.</exception>
    public static AgentHello DeserializeHello(ReadOnlySpan<byte> json)
    {
        var hello = Read(json, static j => JsonSerializer.Deserialize(j, IpcJsonContext.Default.AgentHello), "hello");
        hello.Validate();
        return hello;
    }

    /// <summary>A hello reply from UTF-8 JSON.</summary>
    /// <param name="json">The JSON bytes.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="IpcProtocolException">The JSON is not a valid reply.</exception>
    public static HelloReply DeserializeHelloReply(ReadOnlySpan<byte> json)
    {
        var reply = Read(json, static j => JsonSerializer.Deserialize(j, IpcJsonContext.Default.HelloReply), "hello reply");
        reply.Validate();
        return reply;
    }

    private delegate T? SpanReader<T>(ReadOnlySpan<byte> json);

    private static T Read<T>(ReadOnlySpan<byte> json, SpanReader<T> read, string what)
        where T : class
    {
        try
        {
            return read(json) ?? throw new IpcProtocolException($"The {what} was JSON null.");
        }
        catch (JsonException ex)
        {
            throw new IpcProtocolException($"Invalid {what}: {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            // An unknown or missing "type" discriminator on the abstract message type.
            throw new IpcProtocolException($"Invalid {what}: {ex.Message}", ex);
        }
    }
}
