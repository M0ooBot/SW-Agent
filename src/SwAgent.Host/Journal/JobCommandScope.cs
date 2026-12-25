using System.Runtime.InteropServices;

namespace SwAgent.Host.Journal;

/// <summary>What of a write runs with <c>ISldWorks.CommandInProgress</c> held (SPEC/12).</summary>
internal enum CommandInProgressMode
{
    /// <summary>Only the open-session capture holds it (#60).</summary>
    Off,

    /// <summary>SW-Agent's own reads around the write. The default.</summary>
    Reads,

    /// <summary>The reads and the snippet. A development setting until a live test proves it.</summary>
    ReadsAndSnippet,
}

/// <summary>
/// The development switch for a live A/B of <see cref="CommandInProgressMode"/> on one build: the file <see cref="FileName"/> in
/// the data root holding <c>off</c>, <c>reads</c> or <c>reads+snippet</c>. It is read at the start of each job.
/// </summary>
internal static class CommandInProgressSetting
{
    internal const string FileName = "command-in-progress.txt";

    internal static CommandInProgressMode Read(string dataRoot, Action<string, string> log)
    {
        var path = Path.Combine(dataRoot, FileName);
        string text;
        try
        {
            if (!File.Exists(path))
                return CommandInProgressMode.Reads;
            text = File.ReadAllText(path).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("job.commandInProgressSetting", $"{path} could not be read, so the default applies: {error.Message}");
            return CommandInProgressMode.Reads;
        }
        switch (text)
        {
            case "off":
                return CommandInProgressMode.Off;
            case "reads":
                return CommandInProgressMode.Reads;
            case "reads+snippet":
                return CommandInProgressMode.ReadsAndSnippet;
            default:
                log("job.commandInProgressSetting", $"{path} must hold off, reads or reads+snippet; the default applies.");
                return CommandInProgressMode.Reads;
        }
    }
}

/// <summary>
/// One worker job's use of <see cref="CommandInProgressScope"/>: held over SW-Agent's reads from <see cref="HoldReads"/> to the
/// end of the job, and over the snippet or not as the mode says. It lives inside the job, on the STA, so no user confirmation
/// falls within it.
/// </summary>
internal sealed class JobCommandScope(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressMode mode) : IDisposable
{
    private CommandInProgressScope? _held;
    private bool _reading;

    /// <summary>Holds the flag from here over the job's reads, when the mode asks for it.</summary>
    internal void HoldReads()
    {
        if (mode == CommandInProgressMode.Off)
            return;
        _reading = true;
        _held ??= CommandInProgressScope.Enter(settings, journal);
    }

    /// <summary>
    /// Runs the snippet with the flag held only in <see cref="CommandInProgressMode.ReadsAndSnippet"/>, then holds it for the
    /// reads again. A flag that was off before the job is off again afterwards, also when the snippet set it and left it on.
    /// </summary>
    internal void RunSnippet(Action snippet)
    {
        var heldBefore = _held is not null;
        Release();
        try
        {
            using var held = mode == CommandInProgressMode.ReadsAndSnippet ? CommandInProgressScope.Enter(settings, journal) : null;
            snippet();
        }
        finally
        {
            if (heldBefore)
                ClearLeftOn();
            if (_reading)
                HoldReads();
        }
    }

    /// <summary>
    /// The flag over a read SW-Agent makes from inside the snippet (a checked save's validation). Null when the mode is off or the
    /// flag is already held.
    /// </summary>
    internal IDisposable? OwnReads() => mode == CommandInProgressMode.Off ? null : CommandInProgressScope.Enter(settings, journal);

    public void Dispose()
    {
        _reading = false;
        Release();
    }

    private void Release()
    {
        _held?.Dispose();
        _held = null;
    }

    private void ClearLeftOn()
    {
        try
        {
            if (settings.CommandInProgress)
                settings.CommandInProgress = false;
        }
        catch (Exception error) when (error is COMException or InvalidComObjectException or InvalidCastException)
        {
            journal.Log?.Event("journal.commandInProgressLeft", $"The flag the snippet left on could not be set back: {error.Message}");
        }
    }
}
