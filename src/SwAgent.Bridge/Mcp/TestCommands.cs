#if DEBUG
// Debug builds only (review B2 #13): a Release bridge has no pipe commands at all, not merely none switched on.
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SwAgent.Bridge.Mcp;

/// <summary>
/// The Debug pipe commands (SPEC/02 §16, <c>--test-commands</c>, Debug bridges only): a connection whose
/// hello has role <c>test</c> sends <b>one command line</b> (words separated by spaces); the bridge answers one
/// line, <c>{"ok": true}</c> (with <c>"message": "…"</c> when the command answers with words, as <c>knowledge-check</c>
/// and <c>knowledge-status</c> do, SPEC/03 §17) or <c>{"ok": false, "error": "…"}</c>, and closes. Each command calls the handler
/// the tray uses and answers when its action has finished, within <see cref="Limit"/>. Batch B2 has
/// <c>quit-by-user</c>; B3 adds the others.
/// </summary>
internal sealed class TestCommands
{
    /// <summary>The longest command line read, newline included.</summary>
    public const int MaxLineBytes = 4096;

    /// <summary>How long a command may take before it is answered as failed.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    private readonly Dictionary<string, Func<IReadOnlyList<string>, CancellationToken, Task<TestCommandOutcome>>> _handlers = new(StringComparer.Ordinal);

    /// <summary>The command names, sorted.</summary>
    public IEnumerable<string> Names => _handlers.Keys.Order(StringComparer.Ordinal);

    /// <summary>Adds a command.</summary>
    /// <param name="name">Its first word.</param>
    /// <param name="handler">Runs it with the other words; answers when its action has finished.</param>
    public void Add(string name, Func<IReadOnlyList<string>, CancellationToken, Task<TestCommandOutcome>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        _handlers.Add(name, handler);
    }

    /// <summary>Reads one command line from the connection, runs it, writes the answer line, then runs what the command does after answering.</summary>
    /// <param name="pipe">The connection, after the hello reply.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="cancellationToken">Stops the command (the bridge is stopping).</param>
    /// <returns>A task that ends when the answer is written.</returns>
    public async Task ServeAsync(Stream pipe, IBridgeLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(log);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        string line;
        try
        {
            line = await ReadLineAsync(pipe, limit.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            await AnswerAsync(pipe, TestCommandOutcome.Fail(ex.Message), cancellationToken).ConfigureAwait(false);
            return;
        }

        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var loggedCommand = words is ["approve-write" or "decline-write" or "inspect-write", ..] ? words[0] + " [arguments omitted]" : line;
        TestCommandOutcome outcome;
        if (words.Length == 0)
        {
            outcome = TestCommandOutcome.Fail("no command; the commands are: " + string.Join(", ", Names));
        }
        else if (!_handlers.TryGetValue(words[0], out var handler))
        {
            outcome = TestCommandOutcome.Fail($"unknown command '{words[0]}'; the commands are: " + string.Join(", ", Names));
        }
        else
        {
            log.Event("test.command", loggedCommand);
            try
            {
                outcome = await handler(words[1..], limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                outcome = TestCommandOutcome.Fail($"'{words[0]}' did not finish within {Limit.TotalSeconds:0} s");
            }
        }

        log.Event("test.answer", outcome.Error is null ? $"{loggedCommand}: ok" : $"{loggedCommand}: {outcome.Error}");
        await AnswerAsync(pipe, outcome, cancellationToken).ConfigureAwait(false);
        outcome.After?.Invoke();
    }

    /// <summary>The answer line for an outcome, without the newline.</summary>
    /// <param name="outcome">The outcome.</param>
    /// <returns>UTF-8 JSON.</returns>
    internal static byte[] AnswerJson(TestCommandOutcome outcome)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = Core.ResultJson.Options.Encoder }))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", outcome.Error is null);
            if (outcome.Error is { } error)
                w.WriteString("error", error);
            else if (outcome.Message is { } message)
                w.WriteString("message", message);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static async Task AnswerAsync(Stream pipe, TestCommandOutcome outcome, CancellationToken cancellationToken)
    {
        var json = AnswerJson(outcome);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        await pipe.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadLineAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await pipe.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
                throw new InvalidDataException("the connection ended before the command line did");
            if (one[0] == (byte)'\n')
                break;
            if (bytes.Count + 1 >= MaxLineBytes)
                throw new InvalidDataException($"the command line is longer than {MaxLineBytes} bytes");
            bytes.Add(one[0]);
        }
        return Encoding.UTF8.GetString([.. bytes]).TrimEnd('\r');
    }
}

/// <summary>How a Debug pipe command ended.</summary>
/// <param name="Error">Null when it worked; else why not.</param>
/// <param name="After">What to do once the answer is written (<c>quit-by-user</c> answers, then quits).</param>
/// <param name="Message">What it answers with when it worked, or null.</param>
internal sealed record TestCommandOutcome(string? Error, Action? After = null, string? Message = null)
{
    /// <summary>It worked.</summary>
    /// <param name="after">What to do once the answer is written.</param>
    /// <returns>The outcome.</returns>
    public static TestCommandOutcome Ok(Action? after = null) => new(null, after);

    /// <summary>It worked, and answers with words.</summary>
    /// <param name="message">The words.</param>
    /// <returns>The outcome.</returns>
    public static TestCommandOutcome Answer(string message) => new(null, null, message);

    /// <summary>It failed.</summary>
    /// <param name="error">Why.</param>
    /// <returns>The outcome.</returns>
    public static TestCommandOutcome Fail(string error) => new(error);
}
#endif
