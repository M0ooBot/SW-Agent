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

The next shared-gate implementation needs to bind that observation to the user approval and recheck it at dispatch. It must reserve a fresh output directory, retain original saved and live evidence, verify the entire remapped graph against the isolated run, and publish a commit manifest last. Interruption with no verified manifest must remain an incomplete capture, with any cleanup confined to files whose run and change identities are proven. The existing single-part STEP plan and recovery receipt cannot represent a native assembly bundle.
