using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// What the bridge log says about the tray icon (review of the tray diagnostics, findings 4, 5, 11): where it is, a
/// second look 30 s after an absent one, one more add when it is still absent, and nothing ever thrown.
/// </summary>
public sealed class TrayShownCheckTests
{
    private const string Title = "SW-Agent (traytest)";

    private readonly MemoryLog _log = new();
    private readonly Queue<TrayLookup> _answers = new();
    private readonly List<(TimeSpan Delay, Action Action)> _later = [];
    private int _finds;
    private int _addedAgain;

    private TrayShownCheck Check(Func<uint, bool?>? promoted = null, Action? addAgain = null) =>
        new(_log, Title, () =>
            {
                _finds++;
                return _answers.Dequeue();
            },
            promoted ?? (_ => false),
            addAgain ?? (() => _addedAgain++),
            (delay, action) => _later.Add((delay, action)));

    private void Answer(params TrayPlace[] places)
    {
        foreach (var place in places)
            _answers.Enqueue(new TrayLookup(place, place == TrayPlace.Unknown ? null : 1u));
    }

    [Fact]
    public void A_present_icon_is_logged_with_where_it_is_and_its_identity_is_read_once()
    {
        Answer(TrayPlace.Present);
        uint? asked = null;
        Check(promoted: id =>
        {
            asked = id;
            return true;
        }).Run();
        Assert.Equal(["tray.shown \"SW-Agent (traytest)\" on the taskbar"], _log.Lines);
        Assert.Equal(1u, asked); // the id Find read, not read again
        Assert.Equal(1, _finds);
        Assert.Empty(_later);
    }

    [Fact]
    public void A_present_icon_not_turned_on_is_said_to_be_under_the_caret()
    {
        Answer(TrayPlace.Present);
        Check(promoted: _ => null).Run();
        Assert.Equal(["tray.shown \"SW-Agent (traytest)\" in the notification area, under the taskbar's ^ (hidden icons) unless turned on in Settings > Personalization > Taskbar > Other system tray icons"],
            _log.Lines);
    }

    [Fact]
    public void An_absent_icon_is_checked_again_after_30_s_and_found_when_Explorer_has_started()
    {
        Answer(TrayPlace.Absent, TrayPlace.Present);
        Check().Run();
        Assert.Equal(["tray.notShown \"SW-Agent (traytest)\": not in the notification area yet (Explorer busy or not started yet); checking again in 30 s"], _log.Lines);
        var (delay, again) = Assert.Single(_later);
        Assert.Equal(TimeSpan.FromSeconds(30), delay);

        again();
        Assert.Equal("tray.shown \"SW-Agent (traytest)\" in the notification area, under the taskbar's ^ (hidden icons) unless turned on in Settings > Personalization > Taskbar > Other system tray icons (found when checked again after 30 s)",
            _log.Lines[^1]);
        Assert.Equal(0, _addedAgain);
        Assert.Single(_later);
    }

    [Fact]
    public void An_icon_still_absent_after_30_s_is_added_again_once()
    {
        Answer(TrayPlace.Absent, TrayPlace.Absent, TrayPlace.Present);
        Check().Run();
        Assert.Single(_later).Action();
        Assert.Equal(1, _addedAgain);
        Assert.Equal(
        [
            "tray.notShown \"SW-Agent (traytest)\": not in the notification area yet (Explorer busy or not started yet); checking again in 30 s",
            "tray.notShown \"SW-Agent (traytest)\": still not in the notification area after 30 s; adding it again",
            "tray.shown \"SW-Agent (traytest)\" in the notification area, under the taskbar's ^ (hidden icons) unless turned on in Settings > Personalization > Taskbar > Other system tray icons (after adding it again)",
        ], _log.Lines);
    }

    [Fact]
    public void An_icon_absent_after_adding_it_again_is_logged_and_left()
    {
        Answer(TrayPlace.Absent, TrayPlace.Absent, TrayPlace.Absent);
        Check().Run();
        Assert.Single(_later).Action();
        Assert.Equal(1, _addedAgain);
        Assert.Single(_later); // no third look, no loop
        Assert.Equal("tray.notShown \"SW-Agent (traytest)\": not in the notification area after adding it again; SW-Agent runs on without its tray icon", _log.Lines[^1]);
        Assert.Empty(_answers);
    }

    [Fact]
    public void An_icon_whose_identity_cannot_be_read_is_logged_as_unknown()
    {
        Answer(TrayPlace.Unknown);
        Check().Run();
        Assert.Equal(["tray.shown \"SW-Agent (traytest)\" added; whether the notification area has it could not be read"], _log.Lines);
    }

    [Fact]
    public void Whatever_fails_in_the_check_is_logged_never_thrown()
    {
        // The reflection read, the registry scan and the re-add, each failing in a way no catch named in them covers.
        var reading = new TrayShownCheck(_log, Title, () => throw new FieldAccessException("renamed"), _ => null, () => { }, (_, _) => { });
        reading.Run();
        Assert.Equal("tray.shown \"SW-Agent (traytest)\" added; whether the notification area has it could not be checked: FieldAccessException: renamed", _log.Lines[^1]);

        Answer(TrayPlace.Present);
        Check(promoted: _ => throw new ObjectDisposedException("key")).Run();
        Assert.StartsWith("tray.shown \"SW-Agent (traytest)\" added; whether the notification area has it could not be checked: ObjectDisposedException", _log.Lines[^1], StringComparison.Ordinal);

        Answer(TrayPlace.Absent, TrayPlace.Absent);
        Check(addAgain: () => throw new InvalidOperationException("gone")).Run();
        _later[^1].Action(); // as the timer would, on the icon's thread
        Assert.Equal("tray.shown \"SW-Agent (traytest)\" added; whether the notification area has it could not be checked: InvalidOperationException: gone", _log.Lines[^1]);
    }
}
