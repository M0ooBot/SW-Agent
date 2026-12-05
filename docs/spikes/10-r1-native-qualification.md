# SPEC/10 R1 native qualification

The 32.5.0 and 34.0.0 cohorts use disposable assemblies and parts from the pinned U2 source families. The SW-Agent runner stages each cohort on a private desktop, verifies the SolidWorks process generation, and submits all native operations to the attached worker.

## Archived reproduction and first candidate attempt

The [saved assembly study](10-saved-assembly-qualification.md) records the wheel range shift after a full-depth rebuild on both revisions. The reviewed R1 code was integrated at `a3f12e6f75d79ef71c32b6af22de23bc9bd88a77`. The candidate build manifest is `C:\SwAgentBuild\spec10-followups-r1-a3f12e6f75\build-manifest.json` (SHA-256 `7cfcaac3a9f1ff788f573cabf61e658266ec7794414d0a60281cf50a76a98689`).

The first 32.5.0 cohort `e3populatedasmef87057951ae4c` staged and reopened the protected three-part assembly. Population job `j_01M91V5N8D46XKX82GNWF7T3E0` took 196.359 seconds of worker time. The public no-op `c_01M91VBXXQ1P9HSS1C03JKD0GB` ran and returned its marker at `verified`. The durable ledger recorded a successful terminal outcome. The historical prerequisite expected a strict spline refusal before act dispatch, so the runner exited 1. The worker verified empty final inventory and guarded scratch closure, and the launcher verified complete scoped teardown. This cohort supplies neither a qualified population for the revised runner nor a driven turn, gear-mate edit, or full-depth edit result.

Evidence is under `C:\SwAgentSpikes\e3populatedasmef87057951ae4c\evidence`.

| Receipt | SHA-256 |
| --- | --- |
| `baseline.json` | `bc6438b2058bef1b663a4f7b9e804f4dba7a76ba5b24f16c5aad45b17eb1cba5` |
| `launcher.json` | `6ca8dccd6193a5fc47b684b977b45708cf3e7b46ef220bafc87b6bf94f86d746` |
| `population-progress.jsonl` | `fe6228721086ad922e1f4919739636184a433c7d68c9c690315e13def31e5933` |

## Gear-mate production result and old test-runner rejection

In the separate 32.5.0 cohort `e3populatedasmda5475783a4a44`, `c_01M91VQP5FYJC50A8WSTACFBTB` added `GearMate1` through the public live edit. The immediate and durable receipts reported `verified`, `success` and the `gear-mate-added` marker. The new mate used the ordered pinion and wheel axes with stored ratio 60/20 and Reverse false. The old Python oracle required `requestedWriteCompleted: true`, which successful changes omit. It rejected the receipt before the full-depth call, so the successful gear-mate change provides partial native evidence only.

The retained inventory contained four disposable scratch documents. Only the active parent was dirty. The scoped retirement revalidated the matching change and checkpoint, process identity and exact scratch inventory. An independent file observer found no writes to the eleven pinned fixture and checkpoint paths during retirement. The launcher confirmed the owned processes were gone, the CAD slot was empty, and the input desktop remained Default.

Evidence is under `C:\SwAgentSpikes\e3populatedasmda5475783a4a44\evidence`.

| Receipt | SHA-256 |
| --- | --- |
| `baseline.json` | `837aeb9ba07c724eccfc79bc3ed5fd3549c5f1b309f39a84b4f3bd9bd5ce635d` |
| `launcher.json` | `c45e0e38220c8f918d84f77d775e6a19cd2438bbb966afadbf9e1bb4d1aaf69c` |
| `scoped-retirement.json` | `470d895431400f3fd9f0eef2cde9b4e6dd445c60305531e3257cd588b4c0b200` |

The follow-up `f2312e7c28` qualifies the clean native staged population without a public write. It verifies public success from the actual terminal change and queue receipts. Its build manifest at `C:\SwAgentBuild\spec10-followups-r1-f2312e7c28\build-manifest.json` has SHA-256 `6d59457b3fcf255a6225cd9105d323752e35957ddc07b2e403dd607ceeed9098`.
