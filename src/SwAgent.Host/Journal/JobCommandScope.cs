using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SwAgent.Core;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Journal;

/// <summary>What of a write runs with <c>ISldWorks.CommandInProgress</c> held (SPEC/12).</summary>
internal enum CommandInProgressMode
{
    /// <summary>Only the open-session capture (#60) and <c>Kit.Batch</c> hold it.</summary>
    Off,

    /// <summary>Also SW-Agent's own reads around the write: its named read sections. The default.</summary>
    Reads,

    /// <summary>The reads and the snippet.</summary>
    ReadsAndSnippet,
}

/// <summary>
/// The setting of <see cref="CommandInProgressMode"/>: the file <see cref="FileName"/> in the data root holding <c>off</c>,
/// <c>reads</c> or, in a test instance (which only Debug builds have), <c>reads+snippet</c> (any case); a normal install treats
/// that last one as <c>reads</c>. No file is <see cref="CommandInProgressMode.Reads"/>; a file that cannot be
/// read or holds anything else is <see cref="CommandInProgressMode.Off"/>, since someone set out to change the default. The
/// worker reads it once, so a write's preflight and act, which run on one worker generation, cannot differ; restart the worker to
/// change it.
/// </summary>
internal static class CommandInProgressSetting
{
    internal const string FileName = "command-in-progress.txt";

    private static readonly ConditionalWeakTable<DataRoot, StrongBox<CommandInProgressMode>> Modes = [];

    internal static CommandInProgressMode For(DataRoot data, Action<string, string> log) =>
        Modes.GetValue(data, root => new(Read(root, log))).Value;

    private static CommandInProgressMode Read(DataRoot data, Action<string, string> log)
    {
        var path = Path.Combine(data.Root, FileName);
        string text;
        try
        {
            if (!File.Exists(path))
                return CommandInProgressMode.Reads;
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
        {
            if (data.Instance is not null)
                return CommandInProgressMode.ReadsAndSnippet;
            log("job.commandInProgressSetting", $"{path}: reads+snippet is for test instances only, so it is reads.");
            return CommandInProgressMode.Reads;
        }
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
/// (<see cref="Write"/>). A read job (<see cref="BeginRead"/>) holds by
/// <see cref="ReadJobFlag"/>'s rules instead. Without a job (the read settings off, tests of one function) all of these do nothing. A
/// job never spans a user confirmation.
/// </summary>
internal sealed class JobCommandScope : IDisposable
{
    [ThreadStatic]
    private static JobCommandScope? _current;

    // Set for a read job, which holds the flag by its own rules (see ReadJobFlag).
    private ReadJobFlag? _read;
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

    /// <summary>Makes this the read job of the current thread until disposed.</summary>
    /// <param name="settings">SolidWorks' application settings.</param>
    /// <param name="journal">The worker journal.</param>
    /// <param name="read">The job's flag.</param>
    internal static JobCommandScope BeginRead(ISolidWorksSettings settings, WorkerJournal journal, ReadJobFlag read)
    {
        var job = new JobCommandScope(settings, journal, CommandInProgressMode.Reads, null) { _read = read };
        _current = job;
        return job;
    }

    /// <summary>The flag of the read job of this thread, or null.</summary>
    internal static ReadJobFlag? Read => _current?._read;

    /// <summary>A safe point of a read job's own loop (<see cref="ReadJobFlag.Between"/>); nothing in a write.</summary>
    internal static void Between() => _current?._read?.Between();

    /// <summary>Gives a read job's flag back until disposed, for what is not a read; null in a write.</summary>
    internal static IDisposable? Aside() => _current?._read?.Aside();

    /// <summary>The agent's script of a read job: our read sections hold nothing inside it. Null in a write.</summary>
    internal static IDisposable? Script() => _current?._read?.Script();

    /// <summary>One of Kit's own walks in a read job; null in a write, whose read sections are named.</summary>
    internal static IDisposable? Walk() => _current?._read?.Walk();

    /// <summary>
    /// A read section: the flag held until the result is disposed. Null when the mode is off or it is already held. Put it only
    /// where nothing changes a document, a window or a setting.
    /// </summary>
    internal static IDisposable? Reads() =>
        _current?._read is { } read ? read.Reads() :
        _current is { _mode: not CommandInProgressMode.Off } job ? CommandInProgressScope.Enter(job._settings, job._journal) : null;

    /// <summary>Lifts the snippet's hold over a write SW-Agent makes from inside the snippet. Null when there is none.</summary>
    internal static IDisposable? Write() => _current is { _snippet: not null } job ? new Lifted(job) : Aside();

    /// <summary>
    /// Runs the snippet, with the flag held in <see cref="CommandInProgressMode.ReadsAndSnippet"/>. Only SW-Agent's own hold is
    /// given back: a <c>true</c> the snippet or an add-in set and left is theirs, and the job's result says it is on.
    /// </summary>
    internal static T Snippet<T>(Func<T> snippet) => _current is { } job ? job.Run(snippet) : snippet();

    public void Dispose() => _current = _previous;

    private T Run<T>(Func<T> snippet)
    {
        if (_mode == CommandInProgressMode.Off && _observed is null)
            return snippet();
        // One rejected call ends every further call here that is not needed to give the flag back.
        var rejected = false;
        if (_mode == CommandInProgressMode.ReadsAndSnippet)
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
