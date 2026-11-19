namespace SwAgent.Shim;

/// <summary>
/// The one writer to stdout (SPEC/02 §10.1): relayed lines, the shim's own answers and its notifications go
/// through it, a whole line at a time. A write that fails means the client has gone: <see cref="Broken"/> is
/// raised once, and later writes are dropped.
/// </summary>
/// <param name="output">The client's side (stdout).</param>
internal sealed class ShimWriter(Stream output) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _broken;

    /// <summary>Raised once when stdout breaks.</summary>
    public event Action? Broken;

    /// <summary>Whether stdout broke.</summary>
    public bool IsBroken => Volatile.Read(ref _broken) != 0;

    /// <summary>Writes one line (a newline is added) and flushes.</summary>
    /// <param name="line">The line, without its newline.</param>
    /// <returns>A task that ends when it is written, or dropped.</returns>
    public async Task WriteLineAsync(byte[] line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (IsBroken)
            return;
        var framed = new byte[line.Length + 1];
        line.CopyTo(framed, 0);
        framed[^1] = (byte)'\n';
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsBroken)
                return;
            await output.WriteAsync(framed).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            if (Interlocked.Exchange(ref _broken, 1) == 0)
                Broken?.Invoke();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes lines in order.</summary>
    /// <param name="lines">The lines.</param>
    /// <returns>A task that ends when they are written.</returns>
    public async Task WriteLinesAsync(IEnumerable<byte[]> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        foreach (var line in lines)
            await WriteLineAsync(line).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose() => _gate.Dispose();
}
