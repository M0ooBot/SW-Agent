using System.Buffers;

namespace SwAgent.Shim;

/// <summary>What <see cref="LineReader.ReadAsync"/> found.</summary>
internal enum LineKind
{
    /// <summary>A complete line, its newline arrived.</summary>
    Line,

    /// <summary>A line longer than the limit, skipped up to its newline.</summary>
    Overlong,

    /// <summary>The stream ended.</summary>
    End,
}

/// <summary>One read: a line's bytes without <c>\n</c> (and without a trailing <c>\r</c>), or what happened instead.</summary>
/// <param name="Kind">What was read.</param>
/// <param name="Bytes">The line, for <see cref="LineKind.Line"/>; else empty.</param>
internal readonly record struct LineRead(LineKind Kind, byte[] Bytes);

/// <summary>
/// Splits a byte stream into newline-delimited lines, the framing of MCP's stdio transport. A line
/// longer than the limit is skipped rather than buffered, so a runaway client cannot exhaust memory.
/// A line is only ever returned once its <c>\n</c> has arrived (SPEC/02 §10.1): a partial line left when the
/// stream ends is dropped, never passed on.
/// </summary>
/// <param name="stream">The stream.</param>
/// <param name="maxLineBytes">The longest line kept, in bytes, newline excluded.</param>
internal sealed class LineReader(Stream stream, int maxLineBytes)
{
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly ArrayBufferWriter<byte> _line = new();
    private int _start;
    private int _end;
    private bool _overlong;
    private bool _ended;

    /// <summary>Reads the next line.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The line, an overlong line skipped, or the end of the stream.</returns>
    public async Task<LineRead> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newline >= 0)
            {
                Append(newline - _start);
                _start = newline + 1;
                return TakeLine();
            }

            Append(_end - _start);
            _start = _end = 0;
            if (_ended)
                return new LineRead(LineKind.End, []);

            var read = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                // A partial line at the end is dropped.
                _ended = true;
                _overlong = false;
                _line.ResetWrittenCount();
                return new LineRead(LineKind.End, []);
            }
            _end = read;
        }
    }

    private void Append(int count)
    {
        if (_overlong)
            return;
        if (_line.WrittenCount + count > maxLineBytes)
        {
            _overlong = true;
            _line.ResetWrittenCount();
            return;
        }
        _line.Write(_buffer.AsSpan(_start, count));
    }

    private LineRead TakeLine()
    {
        if (_overlong)
        {
            _overlong = false;
            return new LineRead(LineKind.Overlong, []);
        }
        var bytes = _line.WrittenSpan.ToArray();
        _line.ResetWrittenCount();
        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
            bytes = bytes[..^1];
        return new LineRead(LineKind.Line, bytes);
    }
}
