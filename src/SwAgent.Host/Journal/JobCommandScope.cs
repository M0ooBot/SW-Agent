using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SwAgent.Core;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Journal;

/// <summary>What of a write runs with <c>ISldWorks.CommandInProgress</c> held (SPEC/12).</summary>
internal enum CommandInProgressMode
{
    /// <summary>Only the open-session capture holds it (#60). The default until a live test passes.</summary>
    Off,

    /// <summary>SW-Agent's own reads around the write: its named read sections.</summary>
    Reads,

    /// <summary>The reads and the snippet.</summary>
    ReadsAndSnippet,
}

/// <summary>
/// The development switch for a live A/B of <see cref="CommandInProgressMode"/> on one build: the file <see cref="FileName"/> in
/// a test instance's data root holding <c>off</c>, <c>reads</c> or <c>reads+snippet</c> (any case). A normal install never reads
/// it, so a snippet cannot change what later jobs do. The worker reads it once, so a write's preflight and act, which run on one
/// worker generation, cannot differ; restart the worker to change it.
/// </summary>
internal static class CommandInProgressSetting
{
    internal const string FileName = "command-in-progress.txt";

    private static readonly ConditionalWeakTable<DataRoot, StrongBox<CommandInProgressMode>> Modes = [];

    internal static CommandInProgressMode For(DataRoot data, Action<string, string> log) =>
        Modes.GetValue(data, root => new(Read(root, log))).Value;

    private static CommandInProgressMode Read(DataRoot data, Action<string, string> log)
    {
        if (data.Instance is null)
            return CommandInProgressMode.Off;
        var path = Path.Combine(data.Root, FileName);
        string text;
        try
        {
            if (!File.Exists(path))
                return CommandInProgressMode.Off;
            text = File.ReadAllText(path).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("job.commandInProgressSetting", $"{path} could not be read, so it is off: {error.Message}");
            return CommandInProgressMode.Off;
        }
        if (text.Equals("reads", StringComparison.OrdinalIgnoreCase))
            return CommandInProgressMode.Reads;
        if (text.Equals("reads+snippet", StringComparison.OrdinalIgnoreCase))
            return CommandInProgressMode.ReadsAndSnippet;
        if (!text.Equals("off", StringComparison.OrdinalIgnoreCase))
            log("job.commandInProgressSetting", $"{path} must hold off, reads or reads+snippet, so it is off.");
        return CommandInProgressMode.Off;
    }
}

/// <summary>
/// One write job's use of <see cref="CommandInProgressScope"/> on the STA. The job itself holds nothing: the flag is held by the
/// named read sections (<see cref="Reads"/>, placed in the functions that only read) and, in
/// <see cref="CommandInProgressMode.ReadsAndSnippet"/>, around the snippet (<see cref="Snippet"/>), so a call SW-Agent adds later
/// is outside it unless it is put inside a read. A write SW-Agent makes from inside the snippet lifts the snippet's hold
/// (<see cref="Write"/>). Without a job (read-only queries, tests of one function) all of these do nothing. A job never spans a
/// user confirmation.
/// </summary>
internal sealed class JobCommandScope : IDisposable
{
    [ThreadStatic]
    private static JobCommandScope? _current;

    private readonly ISolidWorksSettings _settings;
    private readonly WorkerJournal _journal;
    private readonly CommandInProgressMode _mode;
    private readonly Action<string>? _observed;
    private readonly JobCommandScope? _previous;
    private CommandInProgressScope? _snippet;

    private JobCommandScope(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressMode mode, Action<string>? observed)
    {
        _settings = settings;
        _journal = journal;
        _mode = mode;
        _observed = observed;
        _previous = _current;
    }

    /// <summary>Makes this the job of the current thread until disposed.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal.</param>
    /// <param name="mode">What is held.</param>
    /// <param name="observed">Told what the flag really read around each snippet; null reads nothing for it.</param>
    internal static JobCommandScope Begin(ISolidWorksSettings settings, WorkerJournal journal, CommandInProgressMode mode,
        Action<string>? observed = null)
    {
        var job = new JobCommandScope(settings, journal, mode, observed);
        _current = job;
        return job;
    }

    /// <summary>
    /// A read section: the flag held until the result is disposed. Null when the mode is off or it is already held. Put it only
    /// where nothing changes a document, a window or a setting.
    /// </summary>
    internal static IDisposable? Reads() =>
        _current is { _mode: not CommandInProgressMode.Off } job ? CommandInProgressScope.Enter(job._settings, job._journal) : null;

    /// <summary>Lifts the snippet's hold over a write SW-Agent makes from inside the snippet. Null when there is none.</summary>
    internal static IDisposable? Write() => _current is { _snippet: not null } job ? new Lifted(job) : null;

    /// <summary>
    /// Runs the snippet, with the flag held in <see cref="CommandInProgressMode.ReadsAndSnippet"/>. When the job holds the flag at
    /// all, a flag that was off before the snippet is off after it, also when the snippet left it on.
    /// </summary>
    internal static T Snippet<T>(Func<T> snippet) => _current is { } job ? job.Run(snippet) : snippet();

    public void Dispose() => _current = _previous;

    private T Run<T>(Func<T> snippet)
    {
        if (_mode == CommandInProgressMode.Off && _observed is null)
            return snippet();
        // One rejected call ends every further call here that is not needed to give the flag back.
        var rejected = false;
        var before = Flag(ref rejected);
        if (_mode == CommandInProgressMode.ReadsAndSnippet && !rejected)
            _snippet = CommandInProgressScope.Enter(_settings, _journal);
        var start = _observed is null ? null : Flag(ref rejected);
        try
        {
            return snippet();
        }
        finally
        {
            var end = _observed is null ? null : Flag(ref rejected);
            _snippet?.Dispose();
            _snippet = null;
            rejected |= CommandInProgressScope.HasAbandoned(_journal);
            if (_mode != CommandInProgressMode.Off && before == false && !rejected)
                ClearLeftOn();
            _observed?.Invoke($"{_mode} start={Show(start)} end={Show(end)}");
        }

        static string Show(bool? value) => value?.ToString() ?? "unread";
    }

    private bool? Flag(ref bool rejected)
    {
        if (rejected)
            return null;
        using var phase = JobMeasurements.Phase(CommandInProgressScope.PhaseName);
        try
        {
            return _settings.CommandInProgress;
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            rejected = true;
            return null;
        }
    }

    // The snippet, or an add-in while it ran, left the flag on. It cannot be told apart, so the clear is logged.
    private void ClearLeftOn()
    {
        using var phase = JobMeasurements.Phase(CommandInProgressScope.PhaseName);
        try
        {
            if (!_settings.CommandInProgress)
                return;
            _settings.CommandInProgress = false;
            _journal.Log?.Event("journal.commandInProgressCleared",
                "CommandInProgress was off before the snippet and on after it (set by the snippet, or by an add-in meanwhile); it was set off.");
        }
        catch (Exception error) when (IsFlagFailure(error))
        {
            _journal.Log?.Event("journal.commandInProgressLeft", $"The flag left on after the snippet could not be set back: {error.Message}");
        }
    }

    private static bool IsFlagFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or COMException or InvalidComObjectException or InvalidCastException;

    private sealed class Lifted : IDisposable
    {
        private readonly JobCommandScope _job;

        internal Lifted(JobCommandScope job)
        {
            _job = job;
            job._snippet!.Dispose();
            job._snippet = null;
        }

        public void Dispose() => _job._snippet = CommandInProgressScope.Enter(_job._settings, _job._journal);
    }
}
