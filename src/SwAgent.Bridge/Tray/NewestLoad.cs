namespace SwAgent.Bridge.Tray;

/// <summary>
/// Loads of which only the newest is applied. A load that another replaced ends when the newest one has, so whoever waits
/// for it then finds the newest applied. Used from one thread.
/// </summary>
internal sealed class NewestLoad
{
    private long _number;
    private Task _newest = Task.CompletedTask;

    /// <summary>Something newer than every load under way was applied without loading.</summary>
    internal void Replace()
    {
        _number++;
        _newest = Task.CompletedTask;
    }

    /// <summary>Starts a load. It applies its result only while its argument says it is still the newest.</summary>
    internal Task Start(Func<Func<bool>, Task> load) => _newest = RunAsync(++_number, load);

    private async Task RunAsync(long number, Func<Func<bool>, Task> load)
    {
        await load(() => number == _number).ConfigureAwait(true);
        if (number != _number)
            await _newest.ConfigureAwait(true);
    }
}
