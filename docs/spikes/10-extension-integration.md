# SPEC/10 U1 integration qualification

These runs used the Debug bridge, Host and shim built on Windows from `02bc333`. Each CAD run pinned its isolated test bridge to the process ID and start time of a disposable SolidWorks 2026 SP0 instance. The worker reported revision `34.0.0`. SolidWorks and the bridge ran on the same private Windows desktop. The input desktop stayed available to the separate 2024 assembly session.

## Part creation and live part edits

| Case | Observed result | Change IDs |
| --- | --- | --- |
| Gear Generator M0 | Both variants created and independently read one 25 mm dimension. The prompt was enabled before and after each trial. Only the batch variant set `CommandInProgress`. | `c_01M8V0XB9QNFZYV68XMPF6M0JP`, `c_01M8V0XX4RHZWCKRGFZQF4PQAB` |
| X3.4 creation | The 25 mm check passed. Creation with and without a declared preference, negative cases and cleanup approvals passed. Killing the worker with both settings journaled restored the prompt, cleared the command flag and emptied the journal. | `c_01M8V1MTKA96Z819JR1AXX4B8E`, `c_01M8V1NHXK3WZ7KQG86PHSW4HS` |
| X3.4 live part | The 30 mm live edit passed. After an approved first save, the worker was killed inside the live edit. The replacement restored both settings. The saved file retained its SHA-256. | `c_01M8V1QWJPQGKNTA0CKJDXQRJS`, `c_01M8V1R6QPVP34DS1A315TZWD3` |
| X3.4 deadline | The product deadline killed the worker. The receipt recorded a partial outcome, the replacement replayed both journal entries and the clean untitled part remained open. | `c_01M8V1SNRH72EWJ25M94G7Q0XS` |

The initial launch with SolidWorks' background switch refused the visible-part check. A fresh generation with ordinary startup on the same kind of private desktop passed. The WPF approval driver operated on SW-Agent's own disposable-fixture confirmations.

The M0 driver was `probe/csharp/dimension_trial.py` at Gear Generator commit `8a2558d`, with both variants and live execution enabled. The integrated X3.4 runner was `tools/e3-created-part-settings.py` in creation, live-part and deadline modes. Local evidence under `C:\SwAgentBuild\spec10-u1-evidence` includes the raw receipt files. Their SHA-256 values identify the exact records.

| Receipt | SHA-256 |
| --- | --- |
| `spec10-private-99bd0ed56ba6/dimension-trial.json` | `5e1a0d7c40852b2d063fc25d6a39c97343b8b3d426c84dfe9edf50023da4b51e` |
| `spec10-private-eb524f2c2392/x34-acceptance-relayed.json` | `cd45651bfa55f3334bdd84316029f1fc14209347370b7ba3d84a95a5a7ff9ee4` |
| `spec10-private-917b5d9e46ce/x34-live-part.json` | `7c8d4cfe92c81345d3a01fa44839e1fbcf4672d12d55fe58e97f2213e7a70c7b` |
| `spec10-private-48b2201965ce/x34-deadline.json` | `7245c1ebd69a164b342107cba45f07f79a5634de926a05e19f295086f8ada935` |

## M1 involute spur

Gear Generator's `8a2558d` production worker built the 25-tooth spur, and the isolated edit rebuilt a separate copy with 40 teeth. Independent reads passed all 27 checks against the committed 2026 SP0 reference. The pinned strict comparator counted 2,111 Python calls, 2,109 C# calls and 2,104 aligned calls for each build. Its ledger explained all seven differences. Both approved cleanups closed their parts. Final inventory and health were empty, and the prompt and command flags matched their initial values.

| Operation | Change ID |
| --- | --- |
| Production build | `c_01M8V23V2SBM3BVA6D81Y5TTBF` |
| Isolated edited build | `c_01M8V2588GDBY2E978FFFWPTEZ` |
| Production cleanup | `c_01M8V26JMTTBAJNEP88BEW7CBK` |
| Isolated cleanup | `c_01M8V28DW6Q67G89BQTQCX08RP` |

The first fixture placed the native checkpoint at a 258-character path. SolidWorks returned `swFileSaveAsNameExceedsMaxPathLength` (2048). A fresh run used a 226-character checkpoint path. The strict comparator's production-receipt mode also rejected an isolated-edit receipt. The passing invocation used the pinned driver's raw-wire comparison for that receipt. All four judges exited zero on the final run. The commands and results are under `m1-sp0-prep/m1s5efa62/m1`. The pinned source-input digests are in `m1-sp0-prep/input-sha256.txt`.

## Assembly editing and first saves

X3.1 created a two-component assembly with one healthy mate, preserved dirty bystanders, reconciled injected failures before and after insertion, and finished with an empty inventory. Creation was `c_01M8V6EA0G22FZG283T9KGCSCY` and cleanup was `c_01M8V6EPJ46SDX0KD40E2AF1CF`. The original runner mistook the last finding on an artifact for its document token. The corrected runner uses the exact artifact and document references. A regression test covers a cleanup-proof finding that follows the retained-artifact finding. The receipt and the replay of the final helper are in `x3-private-harness/create-7f883553af6f` and `x3-private-harness/staged-cleanup-witness-replay.json`.

The live assembly pilot exercised edits with and without the toggle, duplicate preference rejection, expected verification failures, and cleanup after a worker replacement and mate rename. The successful scoped edit was `c_01M8V2RA6AJFJAB6T11KGSXCBZ`, the recycled-worker cleanup was `c_01M8V2MVQ5F2KM5VKADDRY7ESH`, and the interrupted edit was `c_01M8V2RRJ8X3DNNH648SSV557B`. The replacement restored the settings. The saved files kept their original hashes. The pilot receipt is `x3-private-harness/pilot-253449e26ef3/matrix/pilot.json`.

All 15 standard X3.2 matrix cases passed. Each successful case closed its disposable CAD generation and verified the saved files. The tests also passed for suppressed and lightweight occurrences, a dirty virtual child, and a saved virtual child in a separately generated assembly family. The local raw receipts are under `x3-private-harness/matrix-617d74de32b3`, `matrix-87593786df0a` and `occurrence-e3b529c4e494`. During an earlier attempt the external desktop monitor stopped its fixture on a transient native child process. The corrected monitor recorded the child and continued to check the identity of each live CAD session. The remaining cases ran against a fresh family after the interrupted run left lock files.

The X3.3 fixture used ordinary component parts. This build still disclosed `unverified-revision` for the SP0 save-set route. The independent native reopen started from an empty inventory and resolved both saved children. The suite also verified a declined set, cross-session refusal, a partial outcome after the injected script exception, occupied-path refusal, explicit overwrite with the original backup, and an empty final inventory. The receipt is `x3-private-harness/saveset-79a485e064e9/save-set/save-set.json` (SHA-256 `cb45ce0465f38b88e7e415543c700fc756b2c908dd6dab93604921dca50ac202`).

| Operation | Change ID |
| --- | --- |
| Two-part save | `c_01M8V4F85MJ3RV6TASHVNPXZ7X` |
| Assembly save | `c_01M8V4G6YA4JWEKYW0834HC6AA` |
| Partial outcome | `c_01M8V4GRRXAPRWVQ605WTM3ZTG` |
| Explicit overwrite | `c_01M8V4H2Q384G6RHS3YB1MG82X` |

## Extensions and Windows suites

- **X4 and X7.** On an unswitched private desktop, 52 targeted Windows tests passed using real WPF windows and a fake worker. The tests exercised install, enable, disable, declined and accepted updates, rollback, removal with data preserved, and attribution in approval, monitor and history views. The reviewer checked 12 extension-specific renders at 96 and 144 DPI. The run directory is `x4-x7-private-wpf-final`.
- **X5.** Two installed shims called the verified Echo package concurrently. The front end completed a 40.02 s wait, acknowledged cancellation, timed out at 60.14 s on the timeout request and served another call from the same process. The receipt is `x5-installed-echo.json` (SHA-256 `41a396a3f5e72ca4620ec013afa06cd5253a976469f5c5bb8e602cedc634b84c`).
- **X6.** Scripted native Windows and WSL shims passed session isolation, fallback routing and a direct call to a 32-character tool name against 12 fixtures. The transcripts are in `x6-wire-windows-native` and `x6-wire-wsl`. Native Windows and WSL Codex completed the call using `extension_call`. WSL Claude Code called `echo_add` directly. Each returned 5 with a matching front-end receipt. Native Windows Claude Code was installed and signed out, so its real-client check remains open. See `x6-real-summary.json`. A separate WSL installed-shim run passed `reconnect`, `no_bridge`, `none_enabled` and `disable_while_open`. Disabling Echo preserved all 19 shared tools. The wire evidence is in `x6-lifecycle-wsl-verified`. These four cases ran at the shim level.
- **X7 installed first save.** Both altered-library cases failed preflight before act dispatch. With the verified release-shaped Echo package restored, a real WPF approval saved a native part under change `c_01M8V6NB1GS89VN01YA2RFMGGF`. Status and the monitor attributed it to Echo, unrelated history stayed filtered, and its receipt, attribution and job hash survived a bridge restart. The 96 and 144 DPI approval captures and raw receipt are in `C:\SwAgentSpikes\spec10x7-a9f8be45e7`. The SHA-256 of `x7.json` is `357d3102345564be541555198bcdb6f3e4f576a5b89f51d6b734d3f4de9e24aa`.
- **Build and tests.** Windows `check.cmd` built the Debug solution with zero warnings and zero errors. Across Core, Win32, Host, Bridge, Shim and EndToEnd, 3,877 tests passed, 32 skipped and none failed. The portable fixture-driver suite passed all 32 tests after the assembly-runner fix.
