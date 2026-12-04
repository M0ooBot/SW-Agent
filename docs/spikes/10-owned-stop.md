# SPEC/10 U3b.4 owned cleanup stop qualification

The [owned-stop runner](../../tools/e3-owned-stop.py) runs through the installed bridge, the pinned private SolidWorks process generation, and the actual WPF hold notification. The private desktop launcher prepares the disposable cohort. The [Windows tray driver](../../tools/invoke-dev-owned-stop.ps1) invokes real WPF controls on that already launched cohort. The runner also has a Debug gate that can hold the worker at a chosen stage. A cooperative gate gives the runner a repeatable invocation point. A simulated-native gate models a call that does not return in time. An observation run invokes Stop during the timing interval of an ordinary SolidWorks work stage. A timing overlap alone cannot locate the invocation inside a blocking COM call.

The checked WPF render assets show the [hold notification](../reviews/assets/spec10-owned-stop/owned-act-hold-96.png), [stopping state](../reviews/assets/spec10-owned-stop/owned-act-stopping-96.png), and [force-stop confirmation](../reviews/assets/spec10-owned-stop/owned-act-force-confirmation-96.png).

## Reviewed build live qualification

The strict runs under `C:\SwAgentBuild\spec10-u3b4-final` use the reviewed `1814a18` Debug binaries and the pinned driver, helper, and Gear Generator inputs listed in each `run-plan.json`. The runner validates the public interruption fields and compares the reported checkpoint digest with the archived manifest and native checkpoint bytes. The table records only completed strict cases.

| SolidWorks and command | Origin | Interrupted cleanup | Separately approved retry | Public result |
| --- | --- | --- | --- | --- |
| 2026 SP0 (`34.0.0`), Release input | `c_01M8ZXGXY7MA3A8BM4TFTBB0XR` | `c_01M8ZXMATHQJDMRGSH1V5HDAZ7` | `c_01M8ZXPRE59JDKD6S1ZFJ75BMK` | `user_busy`, `partial` at `acting`. The exact artifact was `not-closed` at `beforeClose.closeArtifact`, with reason `input-released`. |
| 2026 SP0 (`34.0.0`), Stop now | `c_01M8ZXTCZK57Q9423XRBVFJJ3P` | `c_01M8ZXXVRNMQE38PCP2RQAC3S7` | `c_01M8ZXZWVX6T6K4YTKHBGG2SKE` | `cancelled`, `partial` at `acting`. The exact artifact was `not-closed` at `beforeClose.closeArtifact`, with reason `cooperative-stop`. |

Both cases invoked real WPF commands programmatically at the cooperative gate on an edited 35-tooth bevel. Each approval matched its durable plan hash, and each direct response agreed with its owner readback. The public receipts identified the artifact and document and carried the checked checkpoint. Both recorded `liveOpenVerified: false` at the interruption boundary. The runner independently observed the same dirty untitled document in the open inventory and checked that the worker generation survived. Each separately approved retry verified closure of the exact artifact.

| Strict run | `owned-stop.json` SHA-256 | Confirmed interrupted checkpoint SHA-256 |
| --- | --- | --- |
| `cleanup_release_input-34.0.0-f6607791` | `4f455ffde23671d5084d169ac2a62b38bcdddd1d1a26aa0488c27d29e9c6697e` | `80242cd36aad4ed7d0fc8c18b6acc3234a04899526cf721ce92abafb8250fffa` |
| `cleanup_stop_now-34.0.0-298e874d` | `040d4b285c1a425f426fce7d7105566bac5c5b50a1b09df6782eda6f89d236ef` | `c4eeadda3dad7aa231227ef34a5897e2031598193256bc49afc91dc360abed37` |

### Release followed by an attempted live edit

On 2026 SP0, run `cleanup_release_input-34.0.0-7b5d41d5` built and verified a 35-tooth edited bevel under `c_01M8ZY3KY8XX4MXCJQ3463CCQB`. The programmatic WPF Release during cleanup `c_01M8ZY6Q0SA62ZJYDSYP7ZYHRX` returned `user_busy` at `acting` with `outcome: partial`. Its owner readback agreed. The runner validated the `beforeClose.closeArtifact` interruption and preserved checkpoint (SHA-256 `9ecdf892055b08f9a5a615ae7cb0ab7c7e979e97480cf11e2ecf399ae561853a`) and observed the same worker and dirty untitled part after Release.

The subsequent ordinary `live-edit` request `c_01M8ZY8ZS343HCWMBSP947P70X` passed its preflight worker job. The next worker job failed during backup with `preflight_failed`: “Sketch 'Heel Section Sketch' includes a spline segment whose live geometry cannot be verified.” The public response and durable ledger agree that the request ended at `backup`, with `actDispatched: false` and `requestedWriteCompleted: false`. The test therefore did not change the bevel or exercise cleanup refusal of a changed source. The runner marked the attempt failed at the edit step. The teardown recorded empty before/after SolidWorks process inventories and retained the `Default` input desktop. The aggregate `owned-stop.json` SHA-256 is `65caa6f0c5d3f21b367c3eff880af3434b5d7eb7b433079487bb82702fed1b3c`.

## Initial live runs on `b492619`

Both SolidWorks 2026 SP0 (`34.0.0`) runs built and verified a disposable edited 35-tooth bevel. Each approved cleanup reached the cooperative gate at `beforeClose.closeArtifact` and the runner invoked the actual WPF command. The first act returned `partial` at `acting` with `requestedWriteCompleted: false`. The hold ended, the open inventory still contained the same dirty untitled part, and the runner checked that the worker PID and start time survived. A fresh Close approval then verified closure of the exact artifact and an empty inventory. The two approvals per run matched the durable plan hashes, and the interrupted and retry responses matched their owner readbacks.

| WPF command | Origin | Interrupted cleanup | Approved retry | Interrupted result |
| --- | --- | --- | --- | --- |
| Release input | `c_01M8ZW6VZA20EK1HYVF8EKQFHC` | `c_01M8ZWAB10EWQ5VCN9GXQRQKEZ` | `c_01M8ZWD4W38S5NFYTSFPK2Q2ET` | `query_failed`, reported that SolidWorks input had been released |
| Stop now | `c_01M8ZWGW0DJD3B50YYRH28GWGJ` | `c_01M8ZWMJP4WRAJMDG1X7KWKCKD` | `c_01M8ZWQ7HNJT52K5CSWTMPXDRH` | `cancelled`, reported that the job had been cancelled |

Each interrupted response included a verified checkpoint finding. The archived manifests named the preserved dirty source with the same document reference and stamp later observed on retry. The earlier public response left `retainedArtifacts` empty and lacked the structured stop stage and checkpoint digest. Commit `1814a18` added those public receipt fields. The initial runs establish tray command behavior and worker survival on that build.

The initial archive root is `C:\SwAgentBuild\spec10-u3b4-live`. Digests below identify the aggregate evidence and the interrupted native checkpoint digest recorded in the archived manifest.

| Run | `owned-stop.json` SHA-256 | Interrupted checkpoint SHA-256 |
| --- | --- | --- |
| `cleanup_release_input-34.0.0-e905298b` | `e9f68372c74929a3a400b857c9fd4004b6c62a357429ba86de7fa8c451acacba` | `dd11f42d265be5d5efa4ec3d9a0a8fe9b8ea51c8cc287f77a8fb8d66b6753476` |
| `cleanup_stop_now-34.0.0-327e4c3c` | `30352574ccb85910ba08cc20a4430f281a0df2054fb683f23933a988c8b0e4ad` | `c6fe9972cd42e3d4aa22a4d33d3aa1d2f57cee5298ece7108ffbef83d8ebf968` |

The separate 2024 SP5 (`32.5.0`) observation run `cleanup_stop_native_stage-32.5.0-cecf93c8` used the edited 35-tooth bevel and invoked Stop now through the actual WPF notification. The observation gate marked `beforeClose.beforeReferenceInspection.readPartContent`. The marked interval finished after invocation and the worker recorded 57.727 ms for that timing scope. This establishes overlap with the scope. The scope includes instrumentation and does not measure a blocked native call. Cleanup `c_01M8ZWYWFBDY4V536NNRFC2W86` returned `cancelled` at `acting` with `outcome: partial`, released the hold, preserved the source inventory, and matched its owner readback. The runner passed its same-worker check and then timed out waiting for the retry confirmation. A separate programmatic tray driver approved the pending retry `c_01M8ZX4CR5XFAXQJVEQZ837JRP`. Its durable ledger matched the approval and verified closure of the same document reference. The aggregate run remains marked failed because its automatic retry approval did not complete. Its `owned-stop.json` SHA-256 is `4eacbec913918d94dd0996c2aefa9db46f1b3d2ce6fe9fa4c59ba388cdebc3bf`.
