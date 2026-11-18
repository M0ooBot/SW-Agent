using System.Text.Json.Nodes;

namespace SwAgent.Spikes;

/// <summary>
/// The child's side of <see cref="ChildProcess"/>: reads one JSON command per line from stdin and runs the commands
/// one after another, in order. Each ends with <c>cmd.done</c> (with the handler's result) or <c>cmd.failed</c>.
/// Reading stdin never waits for a command to finish, so the parent can always see the child is alive. A command
/// <c>exit</c> ends the loop after the commands before it; end of stdin (the parent died) ends it too.
/// </summary>
public static class ChildProtocol
{
    /// <summary>UTF-8 without a byte-order mark, both ways, whatever the console code page is.</summary>
    public static readonly System.Text.Encoding Utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The child's stdout as UTF-8: the sink for its <see cref="JsonLog"/>, which is the protocol.</summary>
    public static TextWriter OpenOutput() => new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };

    public static async Task Run(JsonLog log, Func<string, JsonObject, Task<object?>> handle)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(handle);
        var queue = System.Threading.Channels.Channel.CreateUnbounded<JsonObject>();

        var reader = Task.Run(async () =>
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), Utf8);
            while (await stdin.ReadLineAsync().ConfigureAwait(false) is { } text)
            {
                if (JsonLog.TryParse(text) is not { } cmd)
                {
                    log.Event("cmd.unreadable", new { text });
                    continue;
                }
                log.Event("cmd.received", new { cmd = cmd["cmd"]?.ToString(), id = ChildProcess.IdOf(cmd) });
                await queue.Writer.WriteAsync(cmd).ConfigureAwait(false);
            }
            queue.Writer.TryComplete();
            log.Event("stdin.closed");
        });

        await foreach (var cmd in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            string name = cmd["cmd"]?.ToString() ?? "";
            int? id = ChildProcess.IdOf(cmd);
            if (name == "exit")
            {
                log.Event("cmd.done", new { id, cmd = name });
                return;
            }
            try
            {
                object? result = await handle(name, cmd).ConfigureAwait(false);
                log.Event("cmd.done", new { id, cmd = name, result });
            }
            catch (Exception ex)
            {
                log.Event("cmd.failed", new
                {
                    id,
                    cmd = name,
                    error = ex.Message,
                    type = ex.GetType().Name,
                    hresult = ComErrors.Hex(ex.HResult),
                    stack = ex.StackTrace,
                });
            }
        }
        await reader.ConfigureAwait(false);
    }
}
