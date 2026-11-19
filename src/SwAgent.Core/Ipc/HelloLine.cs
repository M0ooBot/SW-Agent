namespace SwAgent.Core.Ipc;

/// <summary>
/// The hello exchange on the agent pipe (SPEC/01 §11): the client writes one JSON line, the
/// bridge answers with one JSON line, then the pipe carries MCP. Lines are read one byte at a time,
/// never through a buffered reader, so not a byte of the MCP traffic after the line is consumed.
/// </summary>
public static class HelloLine
{
    /// <summary>
    /// The protocol version this build speaks. The bridge also accepts the previous one (DESIGN.md §6.2).
    /// 2 (SPEC/02 §10.5): the hello may say <c>resumed</c>, and the <c>test</c> role exists.
    /// </summary>
    public const int ProtocolVersion = 2;

    /// <summary>The longest hello or reply line accepted, newline included.</summary>
    public const int MaxLineBytes = 4096;

    /// <summary>Writes a hello line.</summary>
    /// <param name="stream">The pipe.</param>
    /// <param name="hello">The hello.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the line is written and flushed.</returns>
    public static Task WriteAsync(Stream stream, AgentHello hello, CancellationToken cancellationToken = default) =>
        WriteLineAsync(stream, IpcSerializer.Serialize(hello), cancellationToken);

    /// <summary>Writes a reply line.</summary>
    /// <param name="stream">The pipe.</param>
    /// <param name="reply">The reply.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the line is written and flushed.</returns>
    public static Task WriteAsync(Stream stream, HelloReply reply, CancellationToken cancellationToken = default) =>
        WriteLineAsync(stream, IpcSerializer.Serialize(reply), cancellationToken);

    /// <summary>Reads a hello line.</summary>
    /// <param name="stream">The pipe.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The hello.</returns>
    /// <exception cref="IpcProtocolException">No complete line within the limit, or not a valid hello.</exception>
    public static async Task<AgentHello> ReadHelloAsync(Stream stream, CancellationToken cancellationToken = default) =>
        IpcSerializer.DeserializeHello(await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false));

    /// <summary>Reads a reply line.</summary>
    /// <param name="stream">The pipe.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="IpcProtocolException">No complete line within the limit, or not a valid reply.</exception>
    public static async Task<HelloReply> ReadReplyAsync(Stream stream, CancellationToken cancellationToken = default) =>
        IpcSerializer.DeserializeHelloReply(await ReadLineAsync(stream, cancellationToken).ConfigureAwait(false));

    /// <summary>Reads bytes up to and including <c>\n</c>, one at a time; returns the line without it (and without a trailing <c>\r</c>).</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The line's bytes.</returns>
    /// <exception cref="IpcProtocolException">The stream ended first, or the line is longer than <see cref="MaxLineBytes"/>.</exception>
    public static async Task<byte[]> ReadLineAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var line = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new IpcProtocolException("The stream ended before the end of the hello line.");
            if (one[0] == (byte)'\n')
                break;
            if (line.Length + 1 >= MaxLineBytes)
                throw new IpcProtocolException($"The hello line is longer than {MaxLineBytes} bytes.");
            line.WriteByte(one[0]);
        }

        var bytes = line.ToArray();
        return bytes.Length > 0 && bytes[^1] == (byte)'\r' ? bytes[..^1] : bytes;
    }

    private static async Task WriteLineAsync(Stream stream, byte[] json, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
