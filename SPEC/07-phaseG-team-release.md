# Phase G — team release

Phase G release decisions agreed on 2026-11-22. See the [distribution design](../docs/DESIGN.md#18-distribution) and [Phase G acceptance](../docs/DESIGN.md#phase-g--team-release).

The [local candidate verification record](../docs/reviews/2026-11-22-phase-g-verification.md) tracks the evidence and outstanding release gates.

## G1. First-run client chooser

At the end of an interactive first install, start the tray and open **Agent setup**. SolidWorks may be closed. Show the available Claude Code and Codex installations grouped by Windows and by WSL distro. Let the teammate select each client and environment independently before registering the SW-Agent plugin. They can also close the chooser and return to it from the tray later.

Reuse the [Phase F tray setup](06-phaseF-front-end.md#f4-agent-setup-from-the-tray) for registration, per-target results, retry, refresh and removal. Phase F discovers distros and offers checkboxes for both clients on each platform. Phase G must also check client availability before offering a target for first-run setup. Windows targets must remain usable when WSL is absent or discovery fails. Show the existing hook-trust step for Codex where required.

**Acceptance**

- On a clean Windows profile with both clients, select only Codex. Open a fresh Codex session and call `sw_status` with SolidWorks closed. Start SolidWorks and verify that the same session reports the connection. Verify that Claude Code's configuration is unchanged.
- With a Windows client and the same client in a WSL distro, select just the distro installation. Verify that only that installation gains the plugin.
- Close the chooser without selecting anything. Open it from the tray and complete setup later. Repeat with a client installed after first launch.
- If one selected target fails, display its error, preserve successful registrations and allow retry. On a Windows-only machine, complete setup without installing WSL.

## Release requirements

| # | Decision | Requirement |
|---|---|---|
| 1 | Supported machines | First release for Windows x64. Qualify SolidWorks 2024 and 2026. Add Windows and SolidWorks versions actually used by the team to the test matrix before promising support. WSL is optional. |
| 2 | First install and repair | Per-user install with a bundled runtime and pinned knowledge package. The downloaded installer works offline. Permit installation before SolidWorks or a supported client is present. Show the missing prerequisite at the point it is needed and let the teammate rerun setup. |
| 3 | Feed and audience | Keep the source private and use a public releases-only GitHub repository, provisionally `M0ooBot/SW-Agent-Releases`. Anyone with the link can download the binaries. Publish the installer, updater assets, release notes, Kit reference assembly and matching wrapper. Creating the feed and publishing are later release actions. |
| 4 | Unsigned Windows release | Ship the installer and SW Agent binaries without Authenticode signing. Build on a controlled Windows machine with the 2024 interop. Check the packaged file list and record SHA-256 digests of the tested release assets. Source the SolidWorks interop from the teammate's installation unless redistribution rights are established. Prove loading on a 2026-only machine. |
| 5 | Rollout | Use one stable update channel. Test the unsigned candidate on the maintainer machine and a clean teammate-equivalent machine, then explicitly promote the exact tested artifacts. Give releases version numbers, notes and a link to the installer. |
| 6 | User-controlled app updates | Check release metadata at startup, daily, and on request from the tray. Announce a newer stable version in a Windows notification. Download and apply that version only after the user chooses **Update**. See **Update interaction and acceptance** below. |
| 7 | Update failure | Preserve the working release after a download or verification failure. If activation fails, restore the previous compatible release and prevent an automatic retry loop. Preserve data and recovery records across the swap. Test an interrupted update and recovery with an open chat. |
| 8 | Existing development installations | Offer an explicit one-time migration of the standard dev install. Preserve data, stable shim paths, selected clients and existing hooks. Keep named test instances independent. Exercise migration and failure recovery against a real dev install before enabling takeover. |
| 9 | Knowledge and client refresh | Reuse existing knowledge verification, compatibility, executable-script review and rollback rules. Preserve newer compatible knowledge and chosen client targets. Expose any client refresh, new-session or Codex hook-trust action through the tray. |
| 10 | Uninstall and cleanup | Offer **Remove agent setup** while the tray is still available. Let teammates proceed with ordinary uninstall if they skip it. Remove the startup entry and task and preserve backups, change history and recovery data. Keep explicit data cleanup separate. |
| 11 | Release evidence | Require live A–F acceptance on SolidWorks 2024, regression evidence on 2026, the outstanding floating-panel check, clean install and real next logon, session continuity, deferred updates during writes and recovery, failed update recovery, reinstall and uninstall. Exercise Windows-only and Windows + WSL setups using the packaged release. Record the exact tested versions and artifacts. |

## Running the SolidWorks fixture suites

Build the Debug Smoke project with the SolidWorks 2024 interop. Run the two
suites separately, from its build output, while SolidWorks is closed. Use
the ZIP that matches the compiled knowledge pin.

```powershell
.\SwAgent.Smoke.exe --acceptance --sw-year 2024 --knowledge-zip <pinned-knowledge-zip>
.\SwAgent.Smoke.exe --acceptance --sw-year 2026 --knowledge-zip <pinned-knowledge-zip>
```

`worker`, `query` and `phase-b` also take `--sw-year 2024` or
`--sw-year 2026`. The default is 2026. Smoke uses the selected release's
registered Windows install, verifies its executable and COM revision majors,
and builds disposable files with that release's standard part and assembly
templates. Keep the suite output for each release with its Windows build,
SolidWorks revision, and the identity of the code and assets tested.

The combined suite covers the scripted A–C fixture checks. Complete the
remaining A–F checks and packaged release scenarios in the qualification matrix,
including the floating-panel check and the separate 2026-only interop-load test.

## Update interaction and acceptance

- Show the version offered, a link to its release notes, **Update** and **Later**. Keep the offer available in the tray if Windows suppresses notifications. Dismissing or choosing **Later** leaves the installed version active. Suppress repeat pop-ups for that version while retaining the tray action.
- Bind the Update action to the version and release asset offered. Reject a stale action if that release has been replaced or withdrawn. A newer release requires its own choice. After consent, download from the configured release feed and verify the release asset digest before activation.
- Finish ongoing CAD work and check both slots before swapping the bridge. A pending confirmation, unresolved recovery or left-open write defers activation. Show the reason in the tray and allow cancellation while waiting. Coordinate the final idle check with admission of new work. Keep open client sessions attached through the reconnecting shim.
- Disable Velopack startup auto-apply. Check that dismissing the offer, idling, restarting the bridge, logging on again and finding a previously staged package all leave the installed version in place without a user-approved update. After an interrupted approval flow, require a fresh click before starting a new attempt. Preserve the existing recovery path for a swap that already began. [Velopack startup behavior](https://docs.velopack.io/integrating/overview)
- Exercise **Later**, notice dismissal, tray-initiated acceptance, disabled Windows notifications, a stale notice, deferral during a write, cancellation while deferred, reconnect with an open session and failure recovery. Verify the exact installed version and observe that the app package download starts only after approval. The independently versioned knowledge package continues to follow its Phase C review and rollback policy.

## Unsigned installer acceptance

Download the release candidate on a clean teammate-equivalent Windows machine and record what Windows displays when launched under the team's normal security settings. An unsigned download can trigger a SmartScreen warning, and application control can block it. Record any blocked configuration as a compatibility limit. Publish the release URL and file digests alongside the install instructions. [Windows SmartScreen reputation](https://learn.microsoft.com/windows/apps/package-and-deploy/smartscreen-reputation)

Collect the Windows and SolidWorks versions used by teammates to complete the qualification matrix.
