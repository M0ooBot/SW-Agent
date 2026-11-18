namespace SwAgent.Spikes;

/// <summary>
/// Asks the person at the terminal to do something only they may do (close their own documents, close a SolidWorks
/// that does not answer) and waits until it is done. The request goes to stderr, so it stands apart from the JSON
/// log on stdout, and to the log as <c>user.asked</c> / <c>user.resolved</c>. It is repeated every minute.
/// </summary>
public static class UserPrompt
{
    /// <summary>Repeats <paramref name="request"/> (read afresh each time, so it can name what is still wrong) until
    /// <paramref name="resolved"/> returns true.</summary>
    public static async Task WaitUntil(JsonLog log, string what, Func<string> request, Func<Task<bool>> resolved)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolved);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastSaid = TimeSpan.MinValue;
        bool asked = false;
        while (!await resolved().ConfigureAwait(false))
        {
            if (!asked || clock.Elapsed - lastSaid >= TimeSpan.FromMinutes(1))
            {
                await Console.Error.WriteLineAsync().ConfigureAwait(false);
                await Console.Error.WriteLineAsync("*** SW-Agent spike: please act ***").ConfigureAwait(false);
                string text = request();
                await Console.Error.WriteLineAsync(text).ConfigureAwait(false);
                await Console.Error.WriteLineAsync("The spike waits until this is done.").ConfigureAwait(false);
                log.Event("user.asked", new { what, request = text, repeated = asked });
                asked = true;
                lastSaid = clock.Elapsed;
            }
            await Task.Delay(3000).ConfigureAwait(false);
        }
        if (asked)
        {
            log.Event("user.resolved", new { what, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
            await Console.Error.WriteLineAsync("Thank you; the spike goes on.").ConfigureAwait(false);
        }
    }
}
