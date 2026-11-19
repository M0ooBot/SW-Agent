namespace SwAgent.Bridge.Tray;

/// <summary>
/// Logs what Windows did with the tray icon, once it is added: `tray.shown` with where it is, or `tray.notShown` when
/// the notification area does not have it. Absent at first is not final: the bridge may start before Explorer (the
/// scheduled task at logon), and WinForms adds the icon again when the taskbar is created; so the check runs again after
/// <see cref="RecheckAfter"/>, and when the icon is still absent it is added once more (Explorer refused a busy add, and
/// WinForms never retries one) and checked a last time. A diagnostic: whatever fails in it is logged, never thrown.
/// </summary>
internal sealed class TrayShownCheck
{
    /// <summary>How long after an absent icon it is checked again.</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromSeconds(30);

    private const string RecheckText = "30 s";

    private readonly IBridgeLog _log;
    private readonly string _title;
    private readonly Func<TrayLookup> _find;
    private readonly Func<uint, bool?> _promoted;
    private readonly Action _addAgain;
    private readonly Action<TimeSpan, Action> _later;

    /// <summary>Makes the check; <see cref="Run"/> starts it.</summary>
    /// <param name="log">The bridge log.</param>
    /// <param name="title">The icon's name in the log ("SW-Agent", or "SW-Agent (inst)" for a test instance).</param>
    /// <param name="find">Whether the notification area has the icon (<see cref="TrayPresence.Find"/>).</param>
    /// <param name="promoted">Whether the user turned the icon with this id on for the taskbar (<see cref="TrayPresence.Promoted"/>).</param>
    /// <param name="addAgain">Adds the icon again (hide, then show).</param>
    /// <param name="later">Runs an action once, on the icon's thread, after a delay.</param>
    public TrayShownCheck(IBridgeLog log, string title, Func<TrayLookup> find, Func<uint, bool?> promoted, Action addAgain, Action<TimeSpan, Action> later)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _title = title ?? throw new ArgumentNullException(nameof(title));
        _find = find ?? throw new ArgumentNullException(nameof(find));
        _promoted = promoted ?? throw new ArgumentNullException(nameof(promoted));
        _addAgain = addAgain ?? throw new ArgumentNullException(nameof(addAgain));
        _later = later ?? throw new ArgumentNullException(nameof(later));
    }

    private enum Attempt
    {
        First,
        Rechecked,
        AddedAgain,
    }

    /// <summary>Checks now; call right after the icon is made visible.</summary>
    public void Run() => Check(Attempt.First);

    private void Check(Attempt attempt)
    {
        try
        {
            var found = _find();
            switch (found.Place)
            {
                case TrayPlace.Absent when attempt == Attempt.First:
                    _log.Event("tray.notShown", $"\"{_title}\": not in the notification area yet (Explorer busy or not started yet); checking again in {RecheckText}");
                    _later(RecheckAfter, () => Check(Attempt.Rechecked));
                    break;
                case TrayPlace.Absent when attempt == Attempt.Rechecked:
                    _log.Event("tray.notShown", $"\"{_title}\": still not in the notification area after {RecheckText}; adding it again");
                    _addAgain();
                    Check(Attempt.AddedAgain);
                    break;
                case TrayPlace.Absent:
                    _log.Event("tray.notShown", $"\"{_title}\": not in the notification area after adding it again; SW-Agent runs on without its tray icon");
                    break;
                case TrayPlace.Unknown:
                    _log.Event("tray.shown", $"\"{_title}\" added; whether the notification area has it could not be read");
                    break;
                default:
                    var where = found.Id is { } id && _promoted(id) == true
                        ? "on the taskbar"
                        : "in the notification area, under the taskbar's ^ (hidden icons) unless turned on in Settings > Personalization > Taskbar > Other system tray icons";
                    var when = attempt switch
                    {
                        Attempt.Rechecked => $" (found when checked again after {RecheckText})",
                        Attempt.AddedAgain => " (after adding it again)",
                        _ => "",
                    };
                    _log.Event("tray.shown", $"\"{_title}\" {where}{when}");
                    break;
            }
        }
#pragma warning disable CA1031 // A diagnostic must never take the tray down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("tray.shown", $"\"{_title}\" added; whether the notification area has it could not be checked: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
