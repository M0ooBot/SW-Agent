# E3 study capture evidence

SolidWorks 2026 SP1.1 (revision `34.1.1`) on Windows reproduced the native study-copy mechanism for one visible, resolved assembly with exactly two standalone native parts. The host ran the opt-in `HOLD_OFF_PROBE` test job on its STA in an explicitly allow-listed disposable process. The test assembled and edited synthetic fixtures. This evidence qualifies the measured copy and verification sequence. Public assembly capture still needs its own typed write admission, confirmation, backup, publication and recovery in the shared change gate.

| Run | Positive capture | Read-only reopen | Cleanup |
| --- | --- | --- | --- |
| `study-capture-03.json` | 12.150 s | Verified the remapped components and native geometry after reopen. Directory pinned, file fingerprints checked before and after the reopen. | Closed all three original fixture documents. |
| `study-capture-04.json` | Refused | File pins that deny competing writes caused open warning `4` (`swFileLoadWarning_SharingViolation`). The capture published no manifest. | Stopped the separately identified disposable process after the owning job ended. |
| `study-capture-05.json` | 12.379 s | Held read pins on all three files through reopen and verification. With warning `4`, required each model to be read-only and match its exact checked path, native identity and content. Rechecked all captured fingerprints afterward. | Retained the exact original generation for the subsequent study-slot trial. The dedicated release action later verified its inventory and closed the three fixture documents. |
| `study-capture-06.json` | 12.107 s | Repeated the pinned reopen and measured the separately called setup-free preflight from the concrete retained live assembly. It produced a typed inspection and digest for a vacant folder without creating it, then refused the existing capture folder. | Retained for the follow-on study-slot experiment. |

The saved child was 20 mm. The original child had an unsaved 30 mm extrusion when capture began. The privately reopened child measured 30 mm and matched the original live solid and native content. The independently reopened parent matched the live parent's native content after mapping component names and matched its solved mate and component positions. The original saved file hashes and live model states matched across copy and verification. Continuous file observation corroborated saved-source preservation.

The closed graph originally produced by plain Save As Copy retained both original component paths and was refused. The verified run replaced both edges and independently resolved both parts under the run directory. A control dropped a referenced file after verifying its remap and was refused. A second control created an NTFS hard link inside an isolated control directory pointing to the original child. File identity exposed the alias and the control was refused. Neither control was opened as a study. Releasing the host's input hold at the simulated takeover boundary after staging and before remap published no capture manifest. The source live and saved evidence still matched and the disposable inventory closed. This exercised the worker release state machine with an injected takeover. A person's interaction with the tray remains separate evidence.

The retained run manifest binds its producer PID and UTC start ticks, the run directory identity, all three original saved fingerprints, all three private file fingerprints, the remapped references and the measured child and parent content. It is written only after verification. The test-only continuation checks the exact retained instance and original inventory against the manifest. The native files remain in private Windows scratch storage. The test harness and evidence readers use JSON and leave all native CAD access with the worker.

The capture writer stages and flushes the manifest in a private directory. It rechecks the source and its hold, then publishes the verified receipt without replacing an existing file. In the restart trial a fresh worker rejected a wrong digest. A second fresh worker accepted the producer's digest and closed the retained fixture. The exact digest and observed timings are recorded with the [handoff evidence](phaseE-step-region-handoff.md).

## Reproduce

Build matching Windows Debug bridge, shim and worker binaries with `EnableHoldOffProbe=true`. Use the 2026 executable, a separate empty disposable instance, and its exact PID and UTC start ticks.

```sh
python3 tools/e3-study-capture.py <debug-app> <pid> <utc-start-ticks> <new-evidence.json> --disposable
```

Use `--retain` for the same-source study-slot trial. Use `--retain --inspect` to also measure the setup-free preflight on that concrete live assembly and a specified fresh run path. The latter returns the typed inspection and its digest, checks that preflight creates no destination, and refuses an occupied run. Use `--release-manifest <Windows capture.json path>` for guarded cleanup of the exact retained fixture. The typed inspection covers process identity, source file identities and hashes, live hashes, dirty flags and update stamps, the solved mate and the pinned destination parent. The current profile requires the measured two-part native assembly shape with its supported mate and driving dimensions. It does not execute a write.

## Confirmed capture on the public pipe

On SolidWorks 2026 SP1.1 (34.1.1), the Debug qualification build accepted `captureStudy` from an authenticated service. Job `j_01M80GZJNSQF0QQBK73AD71JAN` produced change `c_01M80GZJNSQF0QQBK73AD71JAN`. Reconnecting while the confirmation was open returned the original job. The destination was still vacant. The development driver invoked the real tray confirmation for the three source files and the requested run.

The worker published `capture.json` with SHA-256 `D94F556892579420D0974DD035121D2695B9576564AF28A5ECFB7BA581B7387F`. The receipt identified the initiating session, study, approved plan and both remapped component paths. Separate preflight observations before and after the public operation matched for the three original files, the dirty 30 mm child, its 20 mm saved baseline and the solved mate. A second reconnect returned the same outcome. The fixture released with zero open documents.

Run `tools/e3-public-study-capture.py <debug-app> <pid> <utc-start-ticks> <new-evidence.json> --approval-helper <local-copy-of-approve-dev-write.ps1>` against a new empty fixture generation. Build the Debug fixture with `EnableHoldOffProbe=true`. Stock builds provide the qualified capture operation.

A separate candidate Release build ran with the ordinary default pipe, ordinary settings, and the real WPF confirmation. Job `j_01M80HG0PJ9K7ZB2J1FYJ2C8K5` returned capture SHA-256 `A21509301E3717BB873AAD647F67339B2BD67BAEDBCDDC7BCDD6431E74EE7072`. Windows UI Automation matched the exact fixture destination, displayed change and approved plan hash, then invoked the enabled Capture study copy button. Reconnect returned the same result. The fixture worker released all three documents. This run used the capture candidate build property.

## Takeover through the Release tray

On SolidWorks 34.1.1 the test invoked the stock WPF **Release input** button while change `c_01M80HZXFRSJP0435Z8QS0JENM` was acting. The bridge returned `partial`, withheld the manifest and listed the three verification documents that might still be open. Native inventory subsequently identified the visible verification assembly, its two loaded children, and the original assembly with both original children.

The operator closed the verification assembly and left the original open. Its copied children unloaded with it. A fresh worker matched all three original file identities, saved and live fingerprints, update stamps and the solved mate against the approved preflight. The fixture then released with zero documents open. The run had no committed capture manifest.

## Recovery after native publication

Stock Release capture `j_01M80N9SDZMJ3T8XE3J0P4ZYTG` reached its durable Verifying stage. The fixture suspended the exact bridge process, verified the worker had published the authorized manifest, then terminated that bridge. The worker exited with it. A successor received the same request key and returned the original job and change with `recovered: true`. The recovered receipt authorized the subsequent private variant and identified the original three captured file objects. Read-only fixture checks of those file identities, lengths and hashes matched before and after the private rebuild.
