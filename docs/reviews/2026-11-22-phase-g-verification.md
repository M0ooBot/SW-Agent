# Phase G local candidate verification

Candidate 0.1.3 is an unsigned Windows x64 build of commit `8dc151b22ae1bea550d0492f9a766cb744a29c5c`. It was built from a clean checkout with .NET SDK 10.0.404 and Velopack 1.2.161. The source, installer and feed assets were built locally. Public release and standard dev-install migration are pending.

## Package

- Windows reports the installer as `NotSigned`. Its SHA-256 is `31bde63342a43eb315454ccd44b305282a5f1e2e7f86fd9673d82c27062d3f42`. All files in the generated checksum manifest verified.
- The bundled knowledge ZIP matches the pinned v2.1.0 digest. The runtime and exported Kit reference both identify as `0.6.0.0`. The packaging check compares the exported script wrapper with the worker's embedded resource.
- The archive excludes the SolidWorks interop assemblies. On the dual-install test host, two fresh CLR processes loaded the packaged worker assembly with isolated HKLM views. One exposed only the 2024 installation and one only 2026. The worker resolved all three references (`sldworks`, `swconst`, `swcommands`) to the corresponding installed files at versions 32.5.0.48 and 34.1.1.11. The packaged worker runtime check passed. An extracted bridge exited with installer guidance.

## User-facing behavior

| Scenario | Evidence |
|---|---|
| First-run chooser and real agent clients | An isolated interactive Debug install launched the chooser. Windows and Ubuntu each offered Claude Code and Codex independently. Four fresh real client sessions called `sw_status` through the bridge using disposable client homes. The Claude harness used a local model fixture. |
| Partial failure, retry and removal | Injected missing CLI and failed WSL registration. Other selected targets succeeded, and retry worked. Removing one of two WSL registrations retained the shared launcher. Removing the last registration cleaned up the owned launcher; repeating removal succeeded. The failure suite ran under both PowerShell 7 and Windows PowerShell 5.1. |
| Installer lifecycle | Disposable Windows startup registrations exercised migration refusal and opt-in, repair, interruption during provisioning, rollback and uninstall. Persistent and transient removal failures exercised independent cleanup and bounded retry. Windows can leave an item behind if the hook is terminated or access remains denied. |
| Choosing an update | Isolated tests checked offer identity, consent before download, dismissal, deferral and failed downloads. A refused service request could reuse its request key after admission reopened. |
| Applying and recovering | A disposable portable fixture ran the pinned native Velopack updater with two versions and a test bridge payload. It exercised activation and forced trial failure with rollback. Separate helper and worker tests covered identity mismatch, worker runtime failure, interrupted swaps, late provisioning writes and restoration of stable files. |

## Review and automated checks

Four Sol authors implemented packaging, application updates, the chooser and the SolidWorks test harness. Each had a separate fresh Sol reviewer. The reviewers rechecked fixes covering PIA and Kit version binding, lifecycle cleanup, worker readiness before commit, recovery while provisioning is in flight, service retry keys, client discovery and ownership, and exact identification of test dialogs.

The Release and Debug solution builds completed with zero warnings and errors. The Release suite passed 3,031 tests with 36 skips. The Debug suite passed 3,076 with 17 skips while the live SolidWorks runs were underway. After SolidWorks closed, all 26 Debug end-to-end tests passed with zero skips. These include the real shim preserving a client session across a killed and restarted test bridge.

## Live SolidWorks checks

The scripted A–C acceptance harness ran against fresh SolidWorks instances with disposable part and assembly fixtures on Windows 11 Home x64 build 26300. The test bridge and its worker were Debug builds.

| SolidWorks | Combined run | Corrected query suite |
|---|---:|---:|
| 2024, revision 32.5.0 | 209/210 | 42/42 |
| 2026, revision 34.1.1 | 209/210 | 42/42 |

Both combined runs passed the worker, knowledge, dialog, timeout, journal recovery, pinning and two-slot checks. The one failure on each release was the same test-fixture error. Opening an assembly also loaded its component invisibly. The query enumerated that component and the bridge correctly returned `sw_busy`. Test-only commit `173d847` targets the visible assembly and requires one materialized row with a positive configuration count. The full query suite then passed separately on each version. Each returned the fixture assembly with one configuration. Product code in the packaged candidate is identical before and after that test correction.

The Smoke DLL SHA-256 was `52c560a0da84fd297f10d08cc4a7743771e45be01900bdc40d0ac49098fbbb3a` for the combined runs and `9c12d955a192439dfeeabf6a634e6af099f4a99022b3892a8d26482b6cbfd7a5` for the query reruns.

## Outstanding release gates

Qualify an interactive install on a clean Windows profile under the team's normal application-control settings, next logon, reinstall and uninstall. Exercise an installed native update while an actual client session stays open, including a pending confirmation, both CAD slots, a recovery state and suppressed notifications. Qualify migration and recovery on a real standard development install before enabling takeover. Complete the remaining live A–F qualification matrix, including the floating-panel check, record the additional teammate Windows/SolidWorks versions, and promote the exact approved files to the public release feed.
