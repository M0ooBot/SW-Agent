# Safety mode desktop evidence (SPEC/11 S1b)

Native screenshots of the safety mode in the real tray at 96 and 144 DPI: the notification-area badge in Ask and Auto
(`badge-*`), the tray menu with the Safety mode submenu open (`menu-*`), Auto's first-time window while its verb is
still arming and once armed (`auto-window-*`), the first-run setup window with its Safety mode group (`setup-window-*`), and
the start-up notifications in Ask and Auto and the report of a mode change over an unreadable settings.json
(`notice-*-centre-*`). `SafetyModeDesktopTests` shows each window programmatically over a bridge of fake workers
and captures it from the screen at the desktop's DPI; `capture-96.json` and `capture-144.json` record each frame's
window DPI and screen bounds. Each window is put in front while it is captured, and the test fails unless the centre and
four corners of its frame belong to that window's own top-level window (`inFront` and `topLevelWindow` in the frame).

Both sequences ran on a disposable Windows Server 2025 runner, at its native 96 DPI and then at native 144 DPI after the
runner's display was switched to 1920 × 1080 at 150 percent (`hosted-display-144.json`). [Hosted capture run](https://github.com/M0ooBot/SW-Agent/actions/runs/47603709801),
workflow on the disposable branch `spec11/s1b-capture`. The test turns the new icon on for the taskbar the way Settings
does, since Windows puts a new icon under the ^.

The runner's Do not disturb held the notifications back as banners, so they are captured as Windows' notification centre
lists them (Windows+N): the titles and bodies are the product's, delivered through the real toast path. The centre cuts
a long body short; the full text of each notification is in the manifests' `notes` (`tray.toast`). The banner's
**Switch to Guarded** button is not in these images. `badge-*-px-magnified.png` show the badges' pixels at 16 and 24 px
(8 × each pixel), rendered by `SafetyModeTrayTests`.

`live-mode-persistence.txt` is the transcript of the live checks with the Debug bridge of test instance `s11b` (no
SolidWorks attached): the mode set through the Debug `safety-mode` command (the tray's handler, without the Auto window)
survives restarts; a hand edit of settings.json while the bridge runs has no effect, and the next settings write puts the
held mode back; a hand edit is taken at the next start, dated by the file's last write and logged as changed outside the
tray, once; Auto set without the Auto window starts Guarded; and a change over an unreadable settings.json is refused.

## Reproduce

Run on a dedicated, unlocked Windows desktop (it shows real windows and notifications, and writes Explorer's record of
the test host's icon). Start a fresh test process for each scale, from a Windows PowerShell prompt at the repository root:

```powershell
dotnet build tests/SwAgent.Bridge.Tests/SwAgent.Bridge.Tests.csproj -c Debug
$env:SWAGENT_SAFETY_MODE_CAPTURE = Join-Path $env:TEMP ("swagent-s11-" + [guid]::NewGuid().ToString("N"))
$env:SWAGENT_SAFETY_MODE_NATIVE_DPI = "96"
dotnet test --project tests/SwAgent.Bridge.Tests/SwAgent.Bridge.Tests.csproj -c Debug --no-build -- --filter-class "*SafetyModeDesktopTests"
```

Repeat with `144` on a desktop scaled to 150 percent; the test fails when a window's DPI differs from the one set.
