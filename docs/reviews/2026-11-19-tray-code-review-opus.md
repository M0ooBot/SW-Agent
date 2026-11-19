# Code review — tray diagnostics (opus, 2026-11-19)

Branch phaseB-tray at f9c1a4e.

**Verdict: merge after fixes.** The branch does not merge cleanly: `git merge-tree main phaseB-tray` reports conflicts in `src/SwAgent.Bridge/Tray/TrayIcon.cs` and `tests/SwAgent.Bridge.Tests/Watchdog/HeldCallTests.cs`. Nothing here touches SolidWorks or COM, and there are no Release-only issues. I checked the findings by reading the code and the git history. I did not run `check.cmd`, because it would put a tray icon on the user's desktop and add another NotifyIconSettings record.

1. **Blocker: merge conflict in `src/SwAgent.Bridge/Tray/TrayIcon.cs` (around line 291, `Announce`).** On main, B6 changed the recovery-report balloon to `Fit(ReportBalloon(snapshot.State, report), 250)`, with a Warning icon for `LeftOpen`. This branch rewrote the same line to `Balloon(...)`.
   - **Fix:** rebase on main and resolve it as `Balloon(Fit(ReportBalloon(snapshot.State, report), 250), snapshot.State == BridgeState.LeftOpen ? ToolTipIcon.Warning : ToolTipIcon.Info);`.
   - Then check that no direct `_icon.ShowBalloonTip` call is left outside `Balloon`.

2. **Major: the HeldCallTests fix (commit f9c1a4e) repeats work already on main, and is weaker.** Main fixed the same race in 5deb2ea and 56c66dd with the shared `tests/Shared/StatusJsonFile.cs`, which `HeldCallTests` already uses at main lines 83 and 239. The branch's private `StatusText` (`HeldCallTests.cs:39`) catches only `IOException`. The shared helper also catches `UnauthorizedAccessException`, which the replace can raise too. This is the second conflict.
   - **Fix:** drop f9c1a4e when rebasing and keep main's version. The builder's report should not list it as a fix.

3. **Major: the new test locks in a spec violation (`tests/SwAgent.Bridge.Tests/Tray/TrayIconTests.cs:26`).** The test asserts `Assert.StartsWith("SW-Agent: ", icon.Text)`. That passes only because `Refresh()` overwrites the tooltip with `"SW-Agent: " + line`, dropping the instance name. SPEC/02 §14 says "Test instances keep their name in the icon text". The builder found this bug and then wrote a test that requires it.
   - **Fix:** keep a `_title` field (`"SW-Agent"` or `"SW-Agent (inst)"`), set `_icon.Text = Fit(_title + ": " + line, 127)` in `Refresh`, and assert `StartsWith("SW-Agent (traytest): ")`.
   - If the coordinator wants no behaviour change in this batch, at least remove the assertion and log the bug as a to-do. Do not encode it.

4. **Major: a diagnostic failure can crash the bridge at start (`TrayIcon.cs:77`, `LogShown()` in the constructor).**
   - `LogShown` → `TrayPresence.Find` / `Identity` / `Promoted` / `ExpandKnownFolder` runs reflection, two P/Invokes and a registry scan inside the `TrayIcon` constructor.
   - `Program.cs` builds the tray inside a `using (...)`, so anything thrown there takes the bridge down after the icon is already visible.
   - `Promoted` (`TrayPresence.cs:81`) catches only SecurityException, UnauthorizedAccessException and IOException. Reflection (`FieldAccessException`, a changed field type that throws on cast), `ObjectDisposedException` and P/Invoke failures are not covered.
   - The builder says "nothing breaks" if the fields are renamed. That holds for a rename, but not for every failure.
   - **Fix:** wrap the body of `LogShown` in `try { … } catch (Exception ex) { _log.Event("tray.shown", $"… could not be checked: {ex.GetType().Name}"); }`, with a CA1031 pragma and the reason "a diagnostic must never take the tray down".

5. **Major: the "Explorer refused the add" log line is misleading in the case it was built for (`TrayIcon.cs:102-120`).** The check runs once, right after `Visible = true`.
   - If the bridge starts before Explorer, for example from the scheduled task at logon, it logs `tray.notShown … (Explorer refused the add)`.
   - WinForms then re-adds the icon itself when `TaskbarCreated` arrives, so the icon appears but the log keeps saying it is missing.
   - If Explorer really refused a busy add, WinForms has already set `_added = true` and never retries, and nothing recovers.
   - **Fix:** on `Absent`, check again on a one-shot `DispatcherTimer` (about 30 s) and log the result. Change the wording to "not there (Explorer busy or not started yet)". Optionally, once the second check is also `Absent`, set `Visible = false` then `true` to re-add the icon. That last part changes behaviour, so it is the coordinator's decision.

6. **Major: the real-icon test runs on CI (GitHub `windows-latest`) unverified, and its detection is a guess (`TrayIconTests.cs:29`, `:53-55`).**
   - `ci.yml` runs `SwAgent.Bridge.Tests`, so this test runs there.
   - `HasNotificationArea()` checks for "an explorer.exe in my session && UserInteractive". On a hosted runner Explorer may be present with no ready tray, which would give `Absent` and fail line 31. The `tray.notShown` branch has never actually been run.
   - **Fix:**
     - Detect the notification area directly: `FindWindow("Shell_TrayWnd", null) != 0`, plus `FindWindowEx(tray, 0, "TrayNotifyWnd", null)`.
     - Push a PR and see the CI run before merging.

7. **Minor: every `check.cmd` run creates a real icon on the user's desktop and leaves a permanent registry record per build folder.**
   - The icon belongs to the test host (`testhost.exe` in each worktree's `bin`). Windows writes one `HKCU\Control Panel\NotifyIconSettings` record per (exe path, uID) and never removes them.
   - Each new folder (`C:\SwAgentBuild\review-*`, `main-*`, `phaseB-*`) adds an entry, which also appears in Settings > Other system tray icons. The builder saw these and left them.
   - It does not take focus, but it is a lasting side effect of an automated test on the user's settings.
   - **Fix:** make the live test opt-in, for example skip unless `SWAGENT_TRAY_LIVE=1`, run in CI and by hand. Or keep it in one fixed place (a separate exe in a fixed path) so it reuses one record. Do not have tests clean up the records: that would be writing to user settings.

8. **Minor: on the reflection question (`TrayPresence.cs:31-32, 37-42`), there is no supported way to get the icon's identity from WinForms.** `NotifyIcon` exposes neither its HWND nor its uID. The alternatives:
   - **Find the hidden window with `EnumThreadWindows`:** this still needs the uID, which comes from WinForms' private counter (`++s_nextId`). That is the same kind of internal detail as the field names.
   - **`NOTIFYICONIDENTIFIER` with `guidItem`:** WinForms cannot use it, and Windows ties the GUID to the exe path, so a second build folder makes `NIM_ADD` fail. Wrong for this project's many-worktree workflow.
   - **The fully supported route:** own the icon with a small `Shell_NotifyIcon` wrapper (own `NativeWindow`, own uID, `NIM_SETVERSION`, `TaskbarCreated`, `WM_CONTEXTMENU` → `ContextMenuStrip.Show`). That also returns the BOOL from `NIM_ADD`, which is the signal actually wanted, and allows a retry. It is a bigger change and changes tray behaviour.
   - **Recommendation:** keep the reflection for this diagnostic-only batch, given the fail-soft path (with finding 4 fixed) and the canary assertion at test line 28. Record "own NotifyIcon wrapper" as the real fix if `tray.notShown` ever shows up in the field. The Bridge project is not trimmed, so the reflection is safe in published Release builds.

9. **Minor: `CompileServerTests.Failed_starts_leak_no_handles` failed once (21 extra handles) and was rerun, not looked into.** AGENTS.md says flaky tests get fixed even when unrelated. Main has an earlier fix for this exact leak (32714f4), so a failure means either a regression or a measurement that varies under load.
   - **Fix:** log it as a to-do with the failing log from the builder's first `check.cmd` run, or assign an investigation. Don't let "probably load" stand.

10. **Minor: `TrayPresence.Promoted` can report the wrong icon when two bridges run from the same exe (`TrayPresence.cs:63-85`).** It matches on path and uID only. The product bridge and a test instance started from the same exe both get uID 1 (WinForms' per-process counter), so they share one record. Explorer does the same, so the answer is consistent with what the user sees. The log text should not claim more than that.
   - **Fix:** a comment is enough.

11. **Nit: identity is read twice in `LogShown` (`TrayIcon.cs:105` and `:114`).** `Find` reads it, then `Identity(_icon)` reads it again.
    - **Fix:** have `Find` return `(TrayPlace, (nint, uint)?)`, or call `Identity` once and pass it in. That also takes the reflection off the second path.

12. **Nit: all balloon timeouts are now 10 s (`TrayIcon.cs:127`).** The quit-report and elevated balloons used 15 s, and the data-folder balloon used 5 s. Windows 10 and later ignore the value, so nothing changes in practice. The commit message should say so, or keep a comment.

13. **Nit: `tray.balloon` is logged before `ShowBalloonTip` (`TrayIcon.cs:124-127`).** It is logged even when Windows drops the balloon (icon absent, Focus on). That is fine as "asked to show". Name it that way in the class doc comment ("each balloon asked for is logged"), so nobody reads it as "was shown".

Builder deviations:
- Leaving the tooltip bug unfixed is acceptable only if the test stops asserting it (finding 3).
- The elevation-mismatch warning existing only as a balloon is a fair open decision. It belongs with the coordinator, not in this batch.
- The proposed icon left in the scratchpad is fine as an open proposal. That folder is temporary, so it should be moved somewhere durable if the user wants it.

## Coordinator decisions

- All findings fixed before merge (8: keep the reflection, fail-soft; 5: re-check after 30 s and re-add once; 7: the live test opt-in through SWAGENT_TRAY_LIVE=1).
- User decisions the same day: fix the tooltip (instance name kept, SPEC/02 §14); the tray status line also shows an elevation mismatch; a proper icon (proposals on a Design canvas); persistent toast notifications go to Phase F.

## Verification of the fix pass (5b686a8)

**Verdict: merge.** The four findings below are all minor or nits and can go in a follow-up.

I rebuilt and tested on Windows with the default `check.cmd`. The build and all six test projects passed, with exit 0.

**Fixes verified:**
- **Merge:** the branch merges into `origin/main` with no conflicts (`merge-tree` is clean).
- **Review finding 1:** `Announce` is resolved as asked, and the only `ShowBalloonTip` is inside `Balloon`.
- **Review finding 2:** `HeldCallTests.cs` is identical to main.
- **Review finding 3:** the tooltip keeps the instance name, and the test asserts `"SW-Agent (traytest): "`.
- **Review finding 4:** every error in the shown-check is caught and logged, including inside the 30 s timer's callback.
- **Review finding 5:** the timer runs on the UI dispatcher, is stopped in `Dispose`, and only one later check is ever scheduled.
- **Review finding 11:** the identity is read once.
- **Review finding 7:** the default run creates no tray icon. No `NotifyIconSettings` record appeared for my build folder.
- **Icon:**
  - Running `tools/make-bridge-icon.ps1` again produces a .ico byte-identical to the committed `SwAgent.ico`.
  - `ApplicationIcon` and the embedded resource are wired, and `*.ico` is marked binary.
  - I ran a small program that does what the bridge does at start (`new Application`, then read the small icon size). The process becomes system-DPI-aware, so `SystemInformation.SmallIconSize` scales with display scaling and the 20/24 px frames will be used.
- **dev-install:** it only adds a line to the summary and writes no Windows setting. Windows' own records show the product icon under its first tooltip, "SW-Agent", so the name in that line is right.
- **Release:** nothing in the fix is Debug-only.

**Findings**

1. **Minor: the last log line can be wrong when there is no taskbar yet** (`src/SwAgent.Bridge/Tray/TrayShownCheck.cs:62-68`).
   - **Problem:** if Explorer is still not up 30 s after the bridge starts (slow logon, or Explorer restarting), the check adds the icon again for nothing. It then logs "SW-Agent runs on without its tray icon".
   - **Evidence:** WinForms adds the icon itself when the taskbar appears (its `TaskbarCreated` handling resets `_added` and adds again). So the icon shows up while the log says it never will. This is the same kind of wrong log line as review finding 5, just less often.
   - **Fix:** pass in `BridgeNative.HasNotificationArea` as a check.
     - On `Absent` with no taskbar, log "no taskbar yet; Windows adds the icon when it starts" and skip `AddAgain`.
     - Keep the re-add only for "taskbar present, icon absent".
     - Add a test case for this.

2. **Minor: a new test asserts a status line that is wrong** (`tests/SwAgent.Bridge.Tests/Tray/TrayStatusLineTests.cs:74-75`).
   - **Problem:** the "mixed" case has two SolidWorks running (one at another elevation, one not registered), and the test asserts the menu says "Ready; no SolidWorks running". `sw_status` lists both.
   - **Evidence:** the wording comes from older code, but this test now locks it in. That is the same pattern as review finding 3.
   - **Fix:** when the instances report has entries and none is reachable, say so (for example "2 SolidWorks running, none reachable yet"). Otherwise drop the assertion and log a to-do.

3. **Nit: the elevation line loses its instruction when it is shortened** (`src/SwAgent.Bridge/Tray/TrayIcon.cs:255-256`, text in `src/SwAgent.Bridge/Worker/ElevationNotes.cs`).
   - **Problem:** with two PIDs the line is 121 characters, but the menu shows at most 120 (`Fit(line, 120)`), so it ends "…restart SolidWorks normall…". The tooltip has the same problem: "SW-Agent: " plus 121 is 131 characters, over its 127 limit. With one PID, a test instance's tooltip is cut too.
   - **Evidence:** the two-PID test checks the line before it is shortened, so it doesn't catch this.
   - **Fix:** put the instruction first ("Restart SolidWorks normally: PID 6161, 6262 runs at a different elevation…") or shorten the text. Test the text after shortening.

4. **Nit: we still don't know which path the live test took on CI** (`tests/SwAgent.Bridge.Tests/Tray/TrayIconTests.cs:34-44`).
   - **Problem:** CI passed, but the test has two paths (notification area present, or none), and nothing records which one ran. The fixer's report says the same.
   - **Fix:** have the test report the path it took (for example with `TestContext.Current.SendDiagnosticMessage`), or have `ci.yml` set the expected path and assert it.

The handle-leak test change is sound: a leak would grow every round, so judging on the smallest of three rounds still catches it, and the fixer showed it fails when a leak is injected. I deleted my mirror (`C:\SwAgentBuild\review-phaseB-tray`) and the DPI test program folder. `C:\SwAgentBuild\review-phaseB-b6` is left over from an earlier review, not mine; I left it alone. I didn't touch SolidWorks or the Phase C folders.

Coordinator: merged; the four minor findings go to HANDOFF's follow-ups.
