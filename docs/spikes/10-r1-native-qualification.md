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

## 32.5.0 population and driven-turn evidence

The staging-only population `e3populatedasm841c5f8a34564a` qualified with 187.065 seconds in the native preparation job `j_01M91VXJKKARW1533CXA62ZE32`. Guarded closure and empty inventory verified. The baseline SHA-256 is `8028699338b1f7e560b74c69031459039fa302ccc81830b012d9d4b6779da596`. Evidence is under `C:\SwAgentSpikes\e3populatedasm841c5f8a34564a\evidence`.

The fresh private turn cohort `e3seededturn3c110071c6b944` sealed and matched that population. Native turn job `j_01M91WD73SAGNXSF8M8FZZZ7DN` verified the driven turn and restoration, including removal of the temporary angle mate. After the full-depth rebuild all three Exact rows and native range identity inventories matched the baseline. The journal retained two raw endpoint differences for the pinion and two for the wheel. The assembly graph check accepted the restored poses and mate graph. The three child save flags became dirty at the recursive rebuild. An additional fixture guard ended the run at `fullDepthRebuild` before the final native inventory and disk checks. This run remains a failed acceptance cohort.

After the launcher revoked turn authority, scoped retirement verified the exact private CAD PID, start time, image, visible window and private desktop, plus the recorded post-rebuild family and complete journal with no pending mutation. The existing write observer found no writes to the fourteen native source, scratch and backup paths through retirement. The launcher verified the empty CAD slot and exit of its owned processes. These retirement observations cover the retirement window.

| Evidence for `e3seededturn3c110071c6b944` | SHA-256 |
| --- | --- |
| `evidence/baseline.json` | `e604bd005910ffa0cab2957ceb21bc448ed1efbf56cab2029bd1ab98f5fc242b` |
| `evidence/launcher.json` | `689b1aa3b702a3e73745b8cc2e9db9384a8daff0b9eb8fd690777db1c41aa183` |
| `evidence/scoped-retirement.json` | `b7fa799eef9cc21e18d223b4449c60cb6b7eca8888ec6a4813f8ff7cb6f26473` |
| `e3seededturn3c110071c6b944-output/seeded-turn.ndjson` | `8dd5d84064cbc2802e8e2a666903a315553f1a80db328e48ce0d7540a4064333` |

## 32.5.0 public gear mate and restoring rebuild

The `f2312e7c28` cohort `e3populatedasm13eefa55dcb14e` recorded successful immediate and durable receipts for the gear-mate edit `c_01M91X7ANJ8R2A4XDAXV94S9XQ` and the separate `expectNoNetChange` full-depth rebuild `c_01M91X9MNX7MZ0NNT3ZV8DP2RX`. The second change recorded one native rebuild sample, zero assembly deltas and moves, and three dirty child save flags. The independent post-edit worker verified Exact part rows, the original and scratch disk state, and the healthy gear mate's ordered native endpoints and ratio.

SolidWorks reported the active assembly path with uppercase `.SLDASM`; the original retained-inventory check used a case-sensitive comparison. The runner's recorded exit remains 1. The independent adjudication replayed both public receipts and the recorded native Exact/disk proof through the corrected `47c2f7f` oracle. It verified the retained inventory with all four scratch documents dirty and only the parent active. A fresh sealed passing launcher run is still required for the runner acceptance.

The scoped retirement re-attested the held process and visible private window. Twelve source, scratch, and checkpoint paths stayed under write observation through the retirement without a save. All owned processes exited and the CAD slot was empty.

| Evidence under `C:\SwAgentSpikes\e3populatedasm13eefa55dcb14e\evidence` | SHA-256 |
| --- | --- |
| `baseline.json` | `708745ea5819570ef88673644dfb695d51f6f988d6cdd639c0f609ddeef0daa6` |
| `launcher.json` | `fd46b50ee50c04603ad9d18347691822115b661c311d0be3da06283634fb6955` |
| `retained-inventory-adjudication-47c2f7f.json` | `76d4767e05f447230d47f4fc0cd002ef9583a604a8945d4d0820f85772eb5848` |
| `scoped-retirement.json` | `95eb555c18da63c497a02704efd8db4e19624b7cc85e5a0ccc5d0cea2fee617e` |

## Fresh 34.0.0 public qualification

The `47c2f7f1d8` Windows build manifest at `C:\SwAgentBuild\spec10-followups-r1-47c2f7f1d8\build-manifest.json` has SHA-256 `399c5fe627800c2e5d24e04c9b10fa9c7e33211389a0ee940ea176d40e408657`.

Private cohort `e3populatedasmb3a93514602047` passed the public acceptance runner. Change `c_01M91XQX46Z7KK2KP6QQQWZZBQ` added the gear mate. Change `c_01M91XS4YNWNY54HVQEMJTQ08S` verified the separate restoring full-depth rebuild with one native sample, no recorded assembly deltas or moves, and all three children initially protected. The independent post-edit worker confirmed Exact equality for all three parts, observed the wheel's two raw range shifts, and verified disk state and native mate endpoints. The launcher verified exact retained inventory and scoped retirement without saving, and returned 0 with the CAD slot empty.

Evidence under `C:\SwAgentSpikes\e3populatedasmb3a93514602047\evidence` has baseline SHA-256 `c0be08a1c8d675b22a7db4aea65c1e739ceae7ef5476a69f6595068595bd00e9` and launcher SHA-256 `d24b79dac99ceffe40488e80f2718b983939340660d3597659b8b8e2def849ca`.

## Fresh 34.0.0 driven-turn qualification

The `47c2f7f1d8` staging-only population `e3populatedasm7f5c8a387f2542` passed with verified clean closure. Its preparation job `j_01M91XY2ATFFHDE08GTDRHK992` ran for 112.297 seconds and its baseline SHA-256 is `a74dce2b21390867127f6c7912a076bce29c56a58879116269353f96a5a9a96a`.

The separate paired cohort `e3seededturn5d63a7074f9943` passed the independent 24-boundary journal validator. Native job `j_01M91Y8TPEMJDC6WCTSHEA7N5Y` ran for 271.955 seconds. It verified the driven +30° pinion and −10° wheel turn, restored the original poses, removed the temporary drive, and verified the mate graph. Both gears and Layout kept equal Exact content across the top-only rebuild, turn and full-depth rebuild. The raw range witness retained the wheel's observed endpoint changes. The final graph and native and public inventories agreed on the dirty parent and all three dirty child save flags. The final check verified disk state.

The original launcher recorded `verifiedTurnRetained: true`, `runnerExit: 0`, `passed: false` and `cleanTeardownVerified: false`. It separately verified opt-in scoped retirement of the four disposable documents without saving, no writes to the fourteen observed native pins, retirement of all owned processes, and an empty CAD slot. The 34.0.0 public run above had the analogous `verifiedSplineAssemblyEditRetained: true` disposition and ten retirement pins. The launcher receipt correction is separate from these archived runs.

| Evidence for `e3seededturn5d63a7074f9943` | SHA-256 |
| --- | --- |
| `evidence/baseline.json` | `2f238f1a130a7ffb6b7a68de2e77f495144fdc96fef3e9278b1d2e6a2c937776` |
| `evidence/launcher.json` | `36744ef0e5c8713ecfb6b28fb36a7509d726d8f01edd2c6250c83f2409510c75` |
| `e3seededturn5d63a7074f9943-output/seeded-turn.ndjson` | `8201a4a1651e0367aa441fb1549e1db0b18e86e77ed209cccc8035eb70d70221` |

## Fresh 32.5.0 public qualification and turn retry

The clean `47c2f7f1d8` staging-only population `e3populatedasm2c5724c3aa8444` took 184.242 seconds in native job `j_01M91YM7RBHQXP0TANS6RXY8AN`. The launcher verified clean closure and the empty CAD slot. Its baseline SHA-256 is `b778c6191bb8ebb98a0db82c4e8f1c20d2e226c3ceeb38c68e8b92a69039c999`.

The first paired attempt `e3seededturn3361abb4634440` measured 32.079 seconds at its final setup boundary. The corresponding diagnostic estimate of 1,215 seconds exceeded the 1,200-second turn limit. The runner refused before native turn dispatch and verified clean closure and retirement. This was the turn diagnostic's timing admission. Its baseline SHA-256 is `275d1e59b7e1ffb3499298d7d7b65f09620a640105d3bdb8c000626aa836e082`, and its launcher SHA-256 is `da78c296c1faec53e9067fc02b4dab63a33e69462b55242d995827bd40ea635e`.

A fresh private public cohort `e3populatedasm1df498eb951641` passed with gear-mate change `c_01M91ZG9VYZ2QHNGPBYBJN4WMD` and restoring full-depth change `c_01M91ZJNEXPEN9DD1BA0PBEVM3`. The restoring change verified one native rebuild sample. The final public and native checks verified the mate, protected Exact content, precise save flags and disk state. The launcher reported `verifiedSplineAssemblyEditRetained: true` and runner exit 0, verified scoped retirement without saving and stable disk observation, and left the CAD slot empty. Its original fields `passed` and `cleanTeardownVerified` remained false under the archived clean-closure-only launcher semantics. Evidence under `C:\SwAgentSpikes\e3populatedasm1df498eb951641\evidence` has baseline SHA-256 `4c7f3c7d07c81456e81fde0f0b88d4c0ec3d346a949740954cc5ff2ec9556b0c` and launcher SHA-256 `c238dedb518198c7b8cf5e334a4834532cacc2a11a85c51f82bc5d9e7575065c`.

The fresh paired retry `e3seededturnb8f65ed13e3745` passed on the same sealed candidate. Its staging replay took 187.041 seconds. A maximum setup boundary of 21.182 seconds produced an 823-second turn admission under the original limit. The 24-boundary validator verified the driven +30° pinion and −10° wheel turn, restoration of the original graph and poses, protected Exact content at every boundary, the wheel raw range witness, the four exact final dirty-document flags, and all disk guards. The original launcher recorded `verifiedTurnRetained: true` and runner exit 0. It verified all thirteen disk pins and retired the scoped dirty fixture without saving, leaving no owned processes and an empty CAD slot. The launcher's original `passed` and `cleanTeardownVerified` fields were false under the archived clean-closure-only semantics.

| Evidence for `e3seededturnb8f65ed13e3745` | SHA-256 |
| --- | --- |
| `evidence/baseline.json` | `02537c0dd767bab6dc5f4db7c88cc6609b021addb557c796078d5173a7da79e6` |
| `evidence/launcher.json` | `8098eb19932b592ad1e391a70c049539c2d1d30325bf074bd9f6802b07d077ad` |
| `e3seededturnb8f65ed13e3745-output/seeded-turn.ndjson` | `e0909569b36ecd8ddf9b3171c0ac5e5204c90d6e883691c72a702cd1e57dbcdd` |
