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

    // ---- steps the user does: instructions, Enter, and what they saw --------------------------------------

    private static readonly Lock LineGate = new();
    private static Task<string?>? _pendingLine;

    /// <summary>
    /// A <b>(user)</b> step (SPEC/00): prints <paramref name="instructions"/> to stderr, waits for Enter (as long as it
    /// takes), and returns the user's one-line account of what they saw when <paramref name="askWhatYouSaw"/> is set
    /// (empty when they just press Enter). Logged as <c>user.step</c> and <c>user.stepDone</c>. Throws
    /// <see cref="EndOfStreamException"/> if the terminal's input ends: an end of input is never taken for Enter.
    /// </summary>
    public static async Task<string> Step(JsonLog log, string what, string instructions, bool askWhatYouSaw, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(instructions);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        log.Event("user.step", new { what, instructions });
        await Console.Error.WriteLineAsync().ConfigureAwait(false);
        await Console.Error.WriteLineAsync($"*** SW-Agent spike: your step ({what}) ***").ConfigureAwait(false);
        await Console.Error.WriteLineAsync(instructions).ConfigureAwait(false);
        await Console.Error.WriteLineAsync("Press Enter here when done (Ctrl+C stops the spike).").ConfigureAwait(false);
        _ = await ReadLineOrThrow(log, what, ct).ConfigureAwait(false);
        string report = "";
        if (askWhatYouSaw)
        {
            await Console.Error.WriteLineAsync("What did you see? One line (messages, the title bar, windows that opened or closed), then Enter:")
                .ConfigureAwait(false);
            report = (await ReadLineOrThrow(log, what, ct).ConfigureAwait(false)).Trim();
        }
        log.Event("user.stepDone", new { what, report, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
        return report;
    }

    /// <summary>A yes/no question; true only for an answer starting with y. Throws <see cref="EndOfStreamException"/>
    /// if the terminal's input ends.</summary>
    public static async Task<bool> YesNo(JsonLog log, string what, string question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(log);
        await Console.Error.WriteLineAsync($"{question} [y/N]").ConfigureAwait(false);
        string answer = (await ReadLineOrThrow(log, what, ct).ConfigureAwait(false)).Trim();
        bool yes = answer.StartsWith('y') || answer.StartsWith('Y');
        log.Event("user.answer", new { what, question, answer, yes });
        return yes;
    }

    /// <summary>A question the user answers in one line (what they saw or tried), logged as <c>user.answer</c>. Throws
    /// <see cref="EndOfStreamException"/> if the terminal's input ends.</summary>
    public static async Task<string> Answer(JsonLog log, string what, string question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(question);
        await Console.Error.WriteLineAsync().ConfigureAwait(false);
        await Console.Error.WriteLineAsync($"*** SW-Agent spike: question ({what}) ***").ConfigureAwait(false);
        await Console.Error.WriteLineAsync(question).ConfigureAwait(false);
        await Console.Error.WriteLineAsync("Type one line, then Enter:").ConfigureAwait(false);
        string answer = (await ReadLineOrThrow(log, what, ct).ConfigureAwait(false)).Trim();
        log.Event("user.answer", new { what, question, answer });
        return answer;
    }

    /// <summary>
    /// Why a spike with (user) steps cannot run here, or null if it can: the steps need a person typing at the
    /// terminal, and redirected input (a pipe, a file, a script) would answer them with whatever it holds, or end.
    /// </summary>
    public static string? NotInteractiveReason() =>
        Console.IsInputRedirected
            ? "This spike has steps you do yourself and waits for you to press Enter in the terminal, but its input is " +
              "redirected (a pipe, a file or a script). Run it from an interactive Windows terminal (spikes/README.md)."
            : null;

    private static async Task<string> ReadLineOrThrow(JsonLog log, string what, CancellationToken ct)
    {
        string? line = await ReadLine(ct).ConfigureAwait(false);
        if (line is not null) return line;
        log.Event("user.inputEnded", new { what });
        throw new EndOfStreamException(
            $"The terminal's input ended during '{what}', so the spike cannot tell whether you did that step; it stops.");
    }

    /// <summary>
    /// One line from the console (null when its input has ended), abandoned (not lost: the next call picks it up) when <paramref name="ct"/> is
    /// cancelled. A single read is outstanding at a time, so two prompts never compete for the same line.
    /// </summary>
    public static async Task<string?> ReadLine(CancellationToken ct)
    {
        Task<string?> line;
        lock (LineGate) line = _pendingLine ??= Task.Run(Console.In.ReadLine, CancellationToken.None);
        await Task.WhenAny(line, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested(); // also when Ctrl+C itself ended the read with null
        lock (LineGate) _pendingLine = null;
        string? result = await line.ConfigureAwait(false);
        // Ctrl+C can end the read with null a moment before its handler cancels the token: give it half a second, so
        // a Ctrl+C is reported as one (OperationCanceledException), not as the end of the input.
        if (result is null) await Task.Delay(500, ct).ConfigureAwait(false);
        return result;
    }
}
