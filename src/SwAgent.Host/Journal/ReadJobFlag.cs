using SwAgent.Core;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Journal;

/// <summary>
/// The setting of the flag in read jobs (SPEC/12 "CommandInProgress in reads"): the file <see cref="FileName"/> in the data root
/// holding <c>on</c> or <c>off</c> (any case). No file is on; a file that cannot be read or holds anything else is off.
/// <see cref="CommandInProgressSetting"/> set to off turns this off too. Read once by each worker.
/// </summary>
internal static class ReadCommandFlagSetting
{
    internal const string FileName = "command-in-progress-reads.txt";

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DataRoot, System.Runtime.CompilerServices.StrongBox<bool>> Settings = [];

    internal static bool On(DataRoot data, Action<string, string> log) =>
        Settings.GetValue(data, root => new(Read(root, log))).Value;

    private static bool Read(DataRoot data, Action<string, string> log)
    {
        var path = Path.Combine(data.Root, FileName);
        string text;
        try
        {
            if (!File.Exists(path))
                return true;
            text = File.ReadAllText(path).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("job.commandInProgressSetting", $"{path} could not be read, so it is off: {error.Message}");
            return false;
        }
        if (text.Equals("on", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!text.Equals("off", StringComparison.OrdinalIgnoreCase))
            log("job.commandInProgressSetting", $"{path} must hold on or off, so it is off.");
        return false;
    }
}

/// <summary>
/// One read job's use of <see cref="CommandInProgressScope"/> on the STA. A read does not hold the user's input, so the owner may
/// be working in SolidWorks meanwhile: the flag is held only over SW-Agent's own reads, never over the script, a wait, a hidden
/// open or a setting change; it is not set while the user is busy (a command, a sketch, a dialog), and at each
/// <see cref="Between"/> it is given back if the user has become busy or it has been held for <see cref="Slice"/>.
/// The journal, the retries and the replay are the writes' own.
/// </summary>
/// <param name="settings">SolidWorks' application settings.</param>
/// <param name="journal">The worker journal.</param>
/// <param name="busy">Whether the user is busy; a check that fails counts as busy.</param>
/// <param name="time">The clock.</param>
internal sealed class ReadJobFlag(ISolidWorksSettings settings, WorkerJournal journal, Func<bool> busy, TimeProvider time)
{
    /// <summary>
    /// The longest the flag stays held between two <see cref="Between"/> calls that see it: one held this long is given back and
    /// taken again. A single SolidWorks call, or the work on one document or feature, can take a slice past it.
    /// </summary>
    internal static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(300);

    /// <summary>How often the user-busy check is repeated while the user is not busy.</summary>
    internal static readonly TimeSpan BusyCheckEvery = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long a user found busy is taken to stay so. The check asks SolidWorks several things, and without the flag each costs
    /// what the flag saves, so a busy user's read is not slowed by asking often.
    /// </summary>
    internal static readonly TimeSpan BusyRecheckAfter = TimeSpan.FromMilliseconds(750);

    private CommandInProgressScope? _held;
    private int _sections;
    private int _aside;
    private int _scripts;
    private long _since;
    private long _checked;
    private bool _wasBusy;

    /// <summary>How often the flag was taken.</summary>
    internal int Slices { get; private set; }

    /// <summary>The longest one hold lasted.</summary>
    internal TimeSpan Longest { get; private set; }

    /// <summary>All holds together.</summary>
    internal TimeSpan Total { get; private set; }

    /// <summary>How often the user was found busy.</summary>
    internal int Busy { get; private set; }

    /// <summary>A read section of SW-Agent's own; null inside the script or <see cref="Aside"/>.</summary>
    internal IDisposable? Reads() => _scripts > 0 ? null : Section();

    /// <summary>One of Kit's own walks, held also when the script asked for it.</summary>
    internal IDisposable? Walk() => Section();

    /// <summary>A safe point: no document, window or setting of ours is half changed. Cheap enough for every loop step.</summary>
    internal void Between()
    {
        if (_sections == 0 || _aside > 0)
            return;
        var now = time.GetTimestamp();
        var due = _held is not null && time.GetElapsedTime(_since, now) >= Slice;
        if (!due && time.GetElapsedTime(_checked, now) < (_wasBusy ? BusyRecheckAfter : BusyCheckEvery))
            return;
        var isBusy = UserBusy();
        if (isBusy && _held is not null)
            ReadStageTrace.Mark("flag.busy");
        if (isBusy || due)
            Give();
        if (!isBusy)
            Take();
    }

    /// <summary>Gives the flag back until disposed: for what is not a read (a setting, a hidden open, file work).</summary>
    internal IDisposable? Aside()
    {
        if (_sections == 0)
            return null;
        _aside++;
        Give();
        return new Done(() =>
        {
            if (--_aside == 0 && _sections > 0 && !UserBusy())
                Take();
        });
    }

    /// <summary>The agent's script: <see cref="Reads"/> holds nothing until disposed.</summary>
    internal IDisposable Script()
    {
        _scripts++;
        return new Done(() => _scripts--);
    }

    private Done? Section()
    {
        if (_aside > 0)
            return null;
        if (_sections == 0 && !UserBusy())
            Take();
        _sections++;
        return new Done(() =>
        {
            if (--_sections == 0)
                Give();
        });
    }

    private void Take()
    {
        if (_held is not null)
            return;
        _held = CommandInProgressScope.Enter(settings, journal);
        if (_held is null)
            return;
        _since = time.GetTimestamp();
        Slices++;
        ReadStageTrace.Mark("flag.taken");
    }

    private void Give()
    {
        if (_held is null)
            return;
        var lasted = time.GetElapsedTime(_since);
        _held.Dispose();
        _held = null;
        Total += lasted;
        if (lasted > Longest)
            Longest = lasted;
    }

    private bool UserBusy()
    {
        if (_wasBusy && time.GetElapsedTime(_checked) < BusyRecheckAfter)
            return true;
        _checked = time.GetTimestamp();
        bool isBusy;
        try
        {
            isBusy = busy();
        }
#pragma warning disable CA1031 // The flag is only a speed hint: a check that fails means it is not set, and the read goes on.
        catch (Exception error) when (error is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            isBusy = true;
        }
        if (isBusy)
            Busy++;
        _wasBusy = isBusy;
        return isBusy;
    }

    private sealed class Done(Action done) : IDisposable
    {
        private Action? _done = done;

        public void Dispose()
        {
            var once = _done;
            _done = null;
            once?.Invoke();
        }
    }
}
