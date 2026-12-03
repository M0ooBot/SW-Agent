# SPEC/10 U1 integration qualification

These runs used the Debug bridge, Host and shim built on Windows from `02bc333`. The product sources were unchanged through `ede5d5e` on PR #24. Each CAD run restricted the worker to the exact process ID and start time of a disposable SolidWorks instance on an unswitched private Windows desktop. The workers reported `34.0.0` for 2026 SP0 and `32.5.0` for 2024 SP5.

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

### 2024 SP5 replay

| Case | Observed result | Change IDs |
| --- | --- | --- |
| Gear Generator M0 | Both variants independently read 25 mm. The transport admitted the isolated part with the declared preference and batch capability. The dimension prompt and command flag returned to their initial values. | `c_01M8YGR8R21PERFAWDZAGK118D`, `c_01M8YGRJEDC1RSYKBFT8A7NP00` |
| X3.4 creation | Creation with and without the preference, the 25 mm dimension, negative cases and approved cleanup passed. The replacement worker restored both settings after an interrupted creation and emptied the journal. | 25 mm `c_01M8YGVJ0KS3C7PSCCC6DDFR0H`, interrupted creation `c_01M8YGWCVJ6BCQQYZPBR4TJN38` |
| X3.4 live part | The live edit without the toggle passed, and the scoped edit read 30 mm. After first save, a forced worker replacement restored both settings. The saved file retained its SHA-256. | scoped edit `c_01M8YGY00T59FVK2S2160JYFD6`, first save `c_01M8YGY6G3FN9A0A4NTCF9XDSH`, interrupted edit `c_01M8YGYKAVDMNGXMNN7F97X2MV` |
| X3.4 deadline | The product deadline killed the worker during the change. The replacement restored both settings and cleared the journal. The launcher verified process teardown. | change `c_01M8YGZVJ84JD9V69NJ0Z9DTYM`, deadline job `j_01M8YGZVSZQ13E8C8PCAJ2STFJ` |

The X3.4 runner temporarily enabled the dimension prompt on the disposable fixture to exercise suppression and recovery, then restored the original off setting. These paths are relative to `C:\SwAgentBuild\spec10-2024`.

| Receipt | SHA-256 |
| --- | --- |
| `spec10-private-d9bcb67c9522/dimension-trial.json` | `6a6c47e8e465d91289e325954a01efe62f404ce449bcce309e0afe01f52d1841` |
| `spec10-private-26a9d904f1ac/x34-acceptance.json` | `99a2269c26e2860ebf4cbc821284c7a048a55461a5de30ceb06f154c238ea317` |
| `spec10-private-b1d6d4f2ab5a/x34-live-part.json` | `13fd84b6b790615c4dd9d85aec03995f03cbce13d1b3cc62f178cb4907000978` |
| `spec10-private-96484a6f89a6/x34-deadline.json` | `2d7c552a13159c8b0563fe6e13a0d82c81c55d2be8738112bdfa2dcefe612b83` |
| `spec10-private-96484a6f89a6/teardown.json` | `963f8a0c8b8f290b0b46b2ee673057ed5b8da370fc1cb1cf105c2584aff6a01e` |

## M1 involute spur

Gear Generator's `8a2558d` production worker built the 25-tooth spur, and the isolated edit rebuilt a separate copy with 40 teeth. Independent reads passed all 27 checks against the committed 2026 SP0 reference. The pinned strict comparator counted 2,111 Python calls, 2,109 C# calls and 2,104 aligned calls for each build. Its ledger explained all seven differences. Both approved cleanups closed their parts. Final inventory and health were empty, and the prompt and command flags matched their initial values.

| Operation | Change ID |
| --- | --- |
| Production build | `c_01M8V23V2SBM3BVA6D81Y5TTBF` |
| Isolated edited build | `c_01M8V2588GDBY2E978FFFWPTEZ` |
| Production cleanup | `c_01M8V26JMTTBAJNEP88BEW7CBK` |
| Isolated cleanup | `c_01M8V28DW6Q67G89BQTQCX08RP` |

The first fixture placed the native checkpoint at a 258-character path. SolidWorks returned `swFileSaveAsNameExceedsMaxPathLength` (2048). A fresh run used a 226-character checkpoint path. The strict comparator's production-receipt mode also rejected an isolated-edit receipt. The passing invocation used the pinned driver's raw-wire comparison for that receipt. All four judges exited zero on the final run. The commands and results are under `m1-sp0-prep/m1s5efa62/m1`. The pinned source-input digests are in `m1-sp0-prep/input-sha256.txt`.

On 2024 SP5, the same pinned production and in-gate edited builds matched the committed 32.5.0 reference on all 27 checks. On each build the strict judge aligned 2,104 of 2,111 Python and 2,109 C# calls, explained seven differences, and found zero additional differences or signed-zero mismatches. Both guarded cleanups closed their parts. Final inventory and health were empty, and both application flags matched their starting values.

| 2024 SP5 operation | Change ID |
| --- | --- |
| Production build | `c_01M8YH2J69YHFMDTK8XGVT46SR` |
| Isolated edited build | `c_01M8YH3N9D2AFYJQRCM13JQZAQ` |
| Production cleanup | `c_01M8YH4YA5101X9024X3SHZX6C` |
| Isolated cleanup | `c_01M8YH72V6MWMZ2D592YDRBXC4` |

The paths below are relative to `C:\SwAgentBuild\spec10-u1-evidence`.

| Receipt | SHA-256 |
| --- | --- |
| `m1-sp5-prep/m1q328d9e/m1/comparison.json` | `68e8d4711e2a018738e1f431414fabb7bb98b2139c475416763ad16f5f84e6ba` |
| `m1-sp5-prep/m1q328d9e/m1/strict-call-parity.json` | `c393c722523bf49f5a71172a902fe2d6f6dabeca35fc093c503d4a90e8e4c77f` |
| `m1-sp5-prep/m1q328d9e/m1/strict-wire-command.json` | `d97b6c8f26039409f20eac72dacb140c1b42fb7f7232d672f5035012a6cb2f54` |
| `m1-sp5-prep/m1q328d9e/teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |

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

### 2024 SP5 replay

X3.1 created a two-component assembly with one healthy mate from the exact saved X3.3 inputs. It preserved dirty bystanders, reconciled failures before and after insertion, and verified an empty final inventory. X3.2 passed the pilot, all 15 standard matrix cases, the whole-restore case, and four staged occurrence cases. The staged cases covered suppressed and lightweight occurrences, a dirty virtual child, and a saved virtual child in a separate native family. Each passing case verified its saved files and gracefully closed its exact disposable generation.

The live assembly pilot verified edits with and without the dimension preference, refused duplicate declarations, and proved cleanup after worker replacement. The settings interruption restored the seeded prompt and cleared the command flag. The fixture driver then restored the original prompt setting. The initial assembly launcher watched the prior SP0 evidence root and was stopped through its fixture's normal release marker. During a later run, the external 50-minute guard stopped the in-progress scope-throws fixture. A fresh family and a longer outer guard let that case and all remaining cases finish. The installed product deadlines were unchanged.

X3.3 used the verified 32.5.0 first-save-set route. The independent reopen began with an empty inventory and resolved both saved children. The runner also verified declined and cross-session refusals, the partial receipt after a deliberate script failure, occupied-path refusal, and explicit overwrite with original backup.

| Operation | Change ID |
| --- | --- |
| X3.1 assembly creation and cleanup | `c_01M8YHJ8BBN63W4JYMP5P1462Z`, `c_01M8YHJW00WG48Q7G9GQ4SZTHG` |
| X3.1 failure before and after insertion | `c_01M8YHK4E7172T7PW4JP1F700Y`, `c_01M8YHKVQBJ1V39YD385TKZ8MP` |
| X3.2 recycled-worker cleanup | `c_01M8YJ59M5NXE3D0RA91NC3AA6` |
| X3.2 live assembly settings edit and interruption | `c_01M8YJAM5KE1SM5H7T3RAQASS5`, `c_01M8YJBRG3JYP2C40YTCBRWP05` |
| X3.3 two-part and assembly saves | `c_01M8YHD9CZKEYZQ510X3YE3QE2`, `c_01M8YHEE72DG9XE8N1Q3YAAPVR` |
| X3.3 partial outcome and overwrite | `c_01M8YHFATDNJG35WKH96NPVYNT`, `c_01M8YHFQPQRZGP6M0HJWC63HT3` |

The paths are relative to `C:\SwAgentBuild\spec10-2024`. The summary links each passing case to its raw receipt and native exit journal with SHA-256 digests. The raw receipts carry the change and job IDs.

| Receipt | SHA-256 |
| --- | --- |
| `x3/create-8d6546a1df07/assembly-create/assembly-create.json` | `7619fca68fa0ee32729d214404f466b9baff35109db4a4c9a2ec2d0f2ca1fb15` |
| `x3/matrix-4f9d5e0049f7/matrix/pilot.json` | `f89d7e723cad94a4cc7633582f11221caeedbd8a4f430499dbab601518ea4974` |
| `x3/saveset-5b88b07e3d55/save-set/save-set.json` | `82e782710e6c96e3cfe86ae95df49f258ffa88dff01eb8c6759a5d6b0e1dea25` |
| `assembly-summary.json` | `fc19d07135976f601ac9bd5a14ac7eaf5c420552d403b77a448276745e813702` |

## Extensions and Windows suites

- **X4 and X7.** On an unswitched private desktop, 52 targeted Windows tests passed using real WPF windows and a fake worker. The tests exercised install, enable, disable, declined and accepted updates, rollback, removal with data preserved, and attribution in approval, monitor and history views. The reviewer checked 12 extension-specific renders at 96 and 144 DPI. The run directory is `x4-x7-private-wpf-final`.
- **X5.** Two installed shims called the verified Echo package concurrently. The front end completed a 40.02 s wait, acknowledged cancellation, timed out at 60.14 s on the timeout request and served another call from the same process. The receipt is `x5-installed-echo.json` (SHA-256 `41a396a3f5e72ca4620ec013afa06cd5253a976469f5c5bb8e602cedc634b84c`).
- **X5 front-end loss during a native job.** The installed Echo fixture's front end was terminated after the pinned worker entered the routed native read. On both revisions the routed call returned `extension_unavailable` while the native job was still `acting`. The read then completed with the expected native revision and dependency. A fresh front end handled the next call and returned 37. The owner recovered the same value and job hash after bridge restart, and an independent session could neither list nor read the job. Both private cohorts exited with the input desktop still on Default. The focused routing and observation suites passed 25 tests, including five actual exits disabling the package before a sixth launch. The log is `x5-routing-observation-tests-verified.log` (SHA-256 `c46a7e7ef20bf73f8a9a8b87a251fbdc1aed5ac1af7bc30b3d79891d101f03d2`).

| Revision | Approved first save | Surviving native job | Receipt under `C:\SwAgentSpikes` | SHA-256 |
| --- | --- | --- | --- | --- |
| 32.5.0 | `c_01M8YPGMHKHSS7F1PG8JS78PQX` | `j_01M8YPHJ8R8M5JQ098MT6B0DFR` | `spec10x7-ac845fa34a/x7.json` | `93586021b078b1887e315d2ecb849cf102b029affde1248c96f63736aee2d8b5` |
| 34.0.0 | `c_01M8YPKP28K83XDCRK7CP3KHMF` | `j_01M8YPMF8CAMWX65G0AG157NFR` | `spec10x7-186c6a1e16/x7.json` | `0d6604f18ba59b125d04e172ab4dbb502334af344bf5731a86f51c7f0b5227df` |

The corresponding `isolation-Live.json` teardown hashes are `daabcaf3c0abe47a4e8041fc97c2f3f9cdcdd78de93a9543c90b5aeec3598d51` for 32.5.0 and `75700422bfeef9693ca04c4aea5f4ec37d26713b91623a0761abc39086159d7f` for 34.0.0.

- **X6.** Scripted native Windows and WSL shims passed session isolation, fallback routing and a direct call to a 32-character tool name against 12 fixtures. The transcripts are in `x6-wire-windows-native` and `x6-wire-wsl`. A separate WSL installed-shim run passed `reconnect`, `no_bridge`, `none_enabled` and `disable_while_open`. Disabling Echo preserved all 19 shared tools. The wire evidence is in `x6-lifecycle-wsl-verified`. These four cases ran at the shim level.
- **X6 real clients.** The discovery prompt passed in three fresh sessions each on native Windows Codex 0.171.0-alpha.13.2, native WSL Codex 0.161.0, and WSL Claude Code (2.1.334 and 2.1.335). Codex used `extension_call`. Claude used `echo_add` directly. Native Windows Codex and WSL Claude 2.1.335 also called the 32-character name directly with twelve fixtures enabled. The installed WSL Codex 0.161.0 rejected the experimental refresh flag. A temporary copy of the official 0.172.0 Linux package, verified against the registry SHA-512, called the 32-character tool directly and got 5 with front-end receipt `8dcb273c9a0545c78b787e679ca17242`. The first attempt extracted only the main executable and lacked its tool host. The complete package passed. The transcript and package digest are in `x6-now-codex-wsl-0172-full-long`. Native Windows Claude remained signed out, and no trusted empty directory or invocation-local trust option was available for the WSL Claude interactive and permission cases. The corresponding past observations are in [X6 production client qualification](09-extension-client-production.md). Current client routes, receipts and teardown are in `x6-real-current-expanded.json` (SHA-256 `81cbe23a081e7ff7bf8ddee62a836f23ca12c9c3486c7a22344245f2aee24471`).
- **X7 installed first save.** Both altered-library cases failed preflight before act dispatch. With the verified release-shaped Echo package restored, a real WPF approval saved a native part under change `c_01M8V6NB1GS89VN01YA2RFMGGF`. Status and the monitor attributed it to Echo, unrelated history stayed filtered, and its receipt, attribution and job hash survived a bridge restart. The 96 and 144 DPI approval captures and raw receipt are in `C:\SwAgentSpikes\spec10x7-a9f8be45e7`. The SHA-256 of `x7.json` is `357d3102345564be541555198bcdb6f3e4f576a5b89f51d6b734d3f4de9e24aa`.
- **X7 installed first save on 2024 SP5.** The verified Echo package reached WPF approval and saved a native part under `c_01M8YHA98ACY16TYQ61JQ81C6M`. The monitor and status agreed on attribution. The receipt, entry, digest and job hash survived a bridge restart and the saved file retained its SHA-256. Both tamper cases refused before act dispatch (`c_01M8YHA8YTEYMWY4MHPJPE2PSX`, `c_01M8YHA93VAQRC6JABE5Q1NQW9`). The driver exited zero. The wrapper reported a teardown failure because its PowerShell comparison of two empty process arrays returned a false result. The independent check confirmed the exact CAD and runner processes exited, no owned bridge, shim or Host remained, and the input desktop stayed unchanged. The receipts are relative to `C:\SwAgentSpikes\spec10x7-10349ffae9`. The SHA-256 of `x7.json` is `30c3060204bfc3b20e4a4e110d953d67b57667b6c7482528f15871c027f4ed87`. The SHA-256 of `isolation-Live-verified.json` is `16cc291c7bd4502a48c19f33fb0fd6743d00faaec15774c214aca2d0da3c6911`.
- **Build and tests.** Windows `check.cmd` built the Debug solution with zero warnings and zero errors. Across Core, Win32, Host, Bridge, Shim and EndToEnd, 3,877 tests passed, 32 skipped and none failed. The portable fixture-driver suite passed all 32 tests after the assembly-runner fix.
