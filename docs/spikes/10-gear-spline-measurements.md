# SPEC/10 U2 gear spline measurements

## SolidWorks 2024 SP5 baseline refusal

On 2026-12-04, a private SolidWorks `32.5.0` session started with zero open documents. The fixture driver built a layout, a spur involute gear, and a helical gear using the pinned Gear Generator source at `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. One armed tray review approved the ordered first-save set. Its plan hash matched the terminal owner receipt for change `c_01M8ZQH4Z3W81XVPFG3384NSY2`.

The `first-native-save-set` preflight succeeded. The act receipt reported `query_failed`, `outcome: partial`, and `requestedWriteCompleted: false`, with the message “Sketch 'Tooth Space Sketch' includes a spline segment whose live geometry cannot be verified.” Layout had been saved and verified against the reopened native file. Its receipt recorded a length of 55,868 bytes and SHA-256 `9136c34433b245d155a1d9650ba0c70e354037e5ac9ba8a6f7ebee59563e8424`. Layout was the sole native output present at inspection. The owner receipt marked Spur and Helical `not-saved`. Final inventory showed a clean saved Layout and two dirty untitled parts. All three health rows reported no sketch edit, rollback, rebuild requirement, or document problems. This reproduced [the Session A refusal](10-session-a-baseline.md) on an independent three-part fixture.

## SolidWorks 2026 SP0 baseline refusal

A private `34.0.0` run of the same baseline driver reproduced the failure. The armed tray approval and terminal owner receipt agreed on change `c_01M8ZQV7H4G47TNQF1ZFTJCPTS` and plan hash `cc99b77489b159b3cfba8c3ecd2600bcdc8abfd71c6044151aaabcf6f0b70d05`. Preflight succeeded. Act failed with the same `query_failed` verification message for `Tooth Space Sketch`, `outcome: partial`, and `requestedWriteCompleted: false`. Layout was saved, verified against the reopened native file, and the sole native output present (58,243 bytes, receipt SHA-256 `16b13f1ca4b0a28b0eefd693e9ca5e82c279771d4ce8091c4785e8e5182d2908`). The owner receipt marked Spur and Helical `not-saved`. The final inventory and health reads again showed Layout clean, both gears dirty and untitled, and all documents clear of sketch edit, rollback, rebuild requirements, and document problems.

## Exploratory non-copy save on SolidWorks 2024 SP5

A separate private `32.5.0` session built the same spur and helical fixtures. For each gear, the development diagnostic captured Exact live content and raw parameter endpoints, took a disposable native backup, and issued a non-copy `SaveAs` on the active owned part. Each receipt retained the same live document reference through the save, reported a clean saved part, and confirmed that bystanders were preserved. The four reported native paths, including the two backups, existed at inspection. Before/after content strings and the raw endpoint arrays, including their IEEE 754 bit patterns, matched exactly in both receipts. Each array contained repeated observations of `Tooth Space Sketch`.

| Fixture | Equation parameter pairs (observations) | Native curve parameter pairs (observations) |
| --- | --- | --- |
| Spur involute | `[0, 0]` (16) | `[0, 1]` (4), `[0.017463299453665874, 0.9106784868692028]` (12) |
| Helical | `[0, 0]` (16) | `[0, 1]` (4), `[0.03125237545012703, 0.9119320386501176]` (12) |

These preliminary observations are superseded by the identity-bound SP5 run below. U2.10 requires separate readings after the full assembly rebuild and the turn drive.

## Identity-bound non-copy save on SolidWorks 2026 SP0

On a separate `34.0.0` cohort, the U2.1 diagnostic compared the Exact live strings and the raw equation and native endpoint bit patterns before and after a non-copy `SaveAs`. The before/after arrays were identical for all eight unique observations per gear. The revised capture groups repeated visits by sketch, feature ID, segment ID pair, and range source, and requires observations within each group to agree. The exploratory SP5 counts are visits from the earlier capture and cannot be compared as segment counts. The numeric endpoints reported by both runs agree by fixture and range source.

| Fixture | Tooth Space Sketch feature ID | Segment ID pairs | Equation endpoints | Native endpoints |
| --- | --- | --- | --- | --- |
| Spur involute | `35` | `(0, 1), (2, 3)` | `[0, 0]` | `[0, 1]` |
| Spur involute | `35` | `(1, 2), (3, 4)` | `[0, 0]` | `[0.017463299453665874, 0.9106784868692028]` |
| Helical | `37` | `(0, 1), (2, 3)` | `[0, 0]` | `[0, 1]` |
| Helical | `37` | `(1, 2), (3, 4)` | `[0, 0]` | `[0.03125237545012703, 0.9119320386501176]` |

Both receipts preserved the live document reference (`document:cb1b53cd7d38497ca25aadebdf4e1b75` for Spur and `document:67d2112dbc71459da41ef1748e55b377` for Helical), stamp, and configuration while making the live part clean at its new path. Helical's receipt also matched the saved Spur bystander's reference, native digest, and 411,331-byte length to the preceding save. Both backups and both saved gear paths existed. Final inventory and health showed two clean saved, healthy parts. This completes the non-copy measurement on SP0. The assembly rebuild and turn measurements have separate acceptance criteria.

## Identity-bound non-copy save on SolidWorks 2024 SP5

The final `32.5.0` run repeated each measurement against the same live owned part in the Default configuration. Both the spur and the helical gear retained their full Exact content and all eight identified raw endpoint records after the checked backup and after the non-copy save. Each save returned zero native errors and warnings. Both receipts passed the backup, bystander, destination and hold audits. The driver completed with exit zero and its SHA-256 was `7653df08a4ecfc99490792d6c4d5da0c26993e3fd6bb56302c73967a7ac5908e`.

U2.1's native save measurement passed on both installed revisions. The public first-save set still reproduces #22 on both. The rebuild and turn measurements in U2.10 remain open.

## Assembly creation on 2024 SP5

Both 20/60-tooth test gears and their layout were saved in the private fixture. The public isolated assembly creation then ended in a native SolidWorks access violation (`0xc0000005`). The first attempt was change `c_01M8ZRAY78QSBYNH9X4FKA0Z3Q` in `e3saveset0984c795bcbb4e`. A no-op creation reproduced it in `e3saveset36cd9839df7d44`, change `c_01M8ZRXD0AXW88CZQHBZE8G549`. Its worker trace recorded a successful return from `NewDocument`, identification of the visible new assembly, and entry to ownership capture. It recorded no return from that call and no user snippet execution. Neither run reached a rebuild or a gear turn.

In the second archive, `allocation-stage-trace.log` has SHA-256 `7a84f19ef5d8d9fed4dbf1bdb880f80531df2fb8f9f985aaf61ffa3459b8ca94` and `native-crash-events.xml` has SHA-256 `fae6441c2471526c953028c489e4884ecb83f1562ec4f1d63241b5c73e6c3bc4`. The independent post-crash rechecks found that the private processes had exited.

## Separate disposable assembly fixture

The U2.10 measurement driver starts with an empty private SolidWorks generation and three previously verified fixture files in its exact output directory. It calls ordinary public zero-input assembly creation, then uses a separate tray approval to first-save the clean blank. The Debug fixture action checks the live owner, pins and backs up that saved blank and checks all three input files. It opens the inputs read-only, places the layout and 20/60 gears, applies axis-coincident and point-to-plane distance mates plus the external gear mate, and saves the designated disposable assembly. It independently reopens a byte-identical named copy and compares the resolved occurrences, native mate definitions and fixture hashes. The public edit negative case then names only the saved assembly, with both gears already mounted. The preparation stages have their own durable JSON receipt beside the checked copies. This is a separate measurement fixture.

## Assembly qualification on 2026 SP0

The `34.0.0` save-only run (`e3saveset1c48444cab9442`) produced the layout and both 20/60-tooth gear inputs. Each native gear save preserved Exact live content and its identity-matched raw ranges. A fresh assembly cohort ended after the launcher detected a second SolidWorks process whose identity it could not confirm.

The separate zero-input blank-creation path from `56f4a3f` was then exercised in an initially empty private cohort, `e3saveset05cf8ab734f842`. Change `c_01M8ZT8DDTCXATAYTAAWBT0M3K` passed preflight (`j_01M8ZT8DET0XG4GXH3Z2HA7MWC`) and dispatched its act (`j_01M8ZT8DK9XWTN8TZRS09RQVES`). The isolation guard stopped the run after another SolidWorks process appeared. There was no terminal act receipt. All three saved inputs retained their original hashes. The public protected edit, assembly rebuild and driven turn remain unmeasured on both installed revisions.

The launcher's teardown record could not verify that every private process had exited. A later independent process check found the CAD slot empty. Under `C:\SwAgentBuild\spec10-u2-baseline\e3saveset05cf8ab734f842`, the cohort's `blank-creation-ledger.json`, `isolation.json` and `seed-file-identities.json` have SHA-256 values `d83001b9d4d44d08b0cd8256245883618b2938c8a0bd8db2cf43df2274d3dd25`, `0f5a2843ed29ea5aa13f6f4a3e3f7fa728636d46edbfe3fc25756018b88af77e` and `0d8df8aa6841d874b5ba34ff0da70eb496fb60e51c9568aa31679eb1aafedbaa` respectively.

## Protected style-spline component refusal

Run the separate `edit_with_style_spline_component` suite from the isolated [staged save-set launcher](../../tools/stage-e3-save-set.py) on each revision. The Debug setup uses the qualified same-revision empty assembly and layout seeds. It retains independent backups, creates the known planar style spline on the disposable copy of the layout, saves that part, and inserts it in the disposable assembly. It then closes and reopens the saved assembly and verifies that its only native occurrence binds the exact clean saved part with the named style spline.

The public `sw_run_snippet` receipt must identify both the component part and sketch. Its gate job can run on the worker while the durable change remains at backup. The runner checks that the change never enters acting or verifying, the callback result is absent, and the same clean document inventory, occurrence, native curve parameters, control points, knots, file identities, hashes and write times survive the refusal. If the launcher cannot verify a clean fixture at runner exit, it keeps the private SolidWorks process available and records the path of its last native preparation stage. The native setup uses a separate Debug action so the product first-save boundary still refuses unsupported splines.

### Installed refusal on 2024 SP5 and 2026 SP0

Both runs of `edit_with_style_spline_component` completed with runner exit zero. The Debug fixture took independent backups of its scratch seeds, saved `U2StyleSpline.sldprt` and `U2StyleAssembly.sldasm`, and independently reopened the assembly. Its only resolved occurrence bound the exact clean saved part. The assembly was visible and active, and the loaded child remained hidden. The reopened sketch had feature ID `30`, style-spline segment ID `0:1`, and nine construction lines whose endpoints matched the native control polygon.

The ordinary public `sw_run_snippet` call selected `live-assembly-edit` and refused with `preflight_failed`. The message named `U2StyleSpline.sldprt` and `U2 Acceptance Style Spline`. The direct receipt and owner replay matched, and the persisted ledger recorded `queued → preflight → backup → done` in the bound SolidWorks generation. The queue recorded a successful preflight job and a worker-dispatched act job that rejected the request before the public acting boundary. Both receipts reported `actDispatched: false`, `requestedWriteCompleted: false`, and `recoveryGuarantee: no-act`. Neither receipt contained a callback result or checkpoint.

The post-refusal observation matched the live document references, resolved occurrence, assembly snapshot, native curve and control polygon. Both saved files and both backups kept their identities, lengths, SHA-256 digests and write times. Both health checks found no problems. The launchers verified a clean fixture, an unchanged `Default` input desktop, a vacant CAD slot before and after, and retirement of all owned processes.

| Revision | Runner / Windows binary commit | Private cohort | Public change | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- | --- | --- | --- |
| 2024 SP5 (`32.5.0`) | `9532f83` / `2b121ee` | `e3saveset9d12e4c4fb7e48` | `c_01M91HS3C3MKD0Y6KT09BMPVC8` | `0f88c50966e227198ce5b97ac668cc2e822c5610607dafa92e0a967fce1f79d6` | `1e8e1dcba53dfd6426296a10e716ba8f108ec1d241d44f45d05e48f9a25b3eb9` |
| 2026 SP0 (`34.0.0`) | `07b56a6` / `07b56a6` | `e3saveset9203b3a4f06b42` | `c_01M91JAPPS4KMSFSBPFEJ9P7A9` | `545abc94cf4e1845318eb4df07a30c0ceaa3b4272ba6c974d92e833329aee5e4` | `fd0b075a2e1c519f70889aad2bc63bb65d5a68efb8b5857bb7cb77feab1e8cb1` |

The archive roots are `C:\SwAgentBuild\spec10-assembly-style-stage-9532f83` and `C:\SwAgentBuild\spec10-assembly-style-stage-07b56a6`. The SP0 fixture exposed the initially hidden frame on its verified private non-input desktop before reopening. Its assembly-open visibility default was already enabled. The same visible parent and hidden child were observed before and after the presentation check. The scratch `style-progress.json` has SHA-256 `543f5011e6d0982dd53817abe75565d52079be09f4a9cd695abffc2781493677`.

The earlier SP5 cohort `e3saveset6dd342a7ae7748` reached the native refusal and clean teardown but its runner exited 1 because the validator expected the public `resource` field in the internal persisted queue rows. The separate offline adjudication verified that archived evidence after the validator was corrected. The original run remains exit 1. The SP5 row above is the fresh exit-zero run.

## Reproduction and receipts

Use the Windows Debug Smoke build with the production shim and the pinned Gear Generator source and development bundle. Launch the target revision on a private study desktop with an empty CAD session and ordinary compute settings. From Windows, run [the fixture driver](../../tools/e3-gear-spline-save-set.py) with `--mode baseline` or `--mode measure`, `--app <Smoke bin>`, `--instance <private instance>`, `--data-root <private data root>`, `--pid <CAD PID>`, `--ticks <CAD UTC start ticks>`, `--revision <API revision>`, `--gear <pinned source>`, `--evidence <new receipt directory>`, and `--disposable`. The modes require separate cohorts and fresh destinations. The baseline mode exit of zero means the expected refusal and surviving state matched its assertions.

The local evidence root is `C:\SwAgentBuild\spec10-u2-baseline`. The two baseline archives and exploratory SP5 archive record the driver SHA-256 `08e2228734837caebdbebb2cf02e472ab26db5cb4474026d2ebffbae91d2b732` in `proofs-summary.json`. The identity-bound SP0 archive records driver SHA-256 `453ab66edfa34790faf0e0eaadf0efbe5806768605d848621a0adebd0d1abffb`. The per-run `manifest.json` and hash manifests identify the process and inputs. The `isolation.json` files show the input desktop stayed `Default`, the private CAD slot was empty before and after, and the owned processes exited.

| Run | Receipt under `save-proofs` | SHA-256 |
| --- | --- | --- |
| `e3saveset96265f62511744` | `save-set-approval.json` | `a47d98be346335f36bc38ea90ea7f6c7bcb41b78a8e2b219e9ebc36e62e9b8df` |
| Same | `save-set-owner-receipt.json` | `82b87884b24d79f4db5a242a53a89c83f06c9cd0dabc1717512d068dab51c2d6` |
| Same | `summary.json` | `d121185691f4b19a245241454c279c6d79f42b5435a24ca6e58f1e5e29032e56` |
| `e3saveset303852e5888f4f` | `Spur-noncopy.json` | `357b2847b8bfa0deaefb751ddd6bd5b9964f953064c947fffea2715618c06cba` |
| Same | `Helical-noncopy.json` | `243e2476f113d9eb4a4f3bafce920135aa84ad09a9aa377a0b2f0b1693770945` |
| `e3saveset2a323c7b861248` | `save-set-approval.json` | `0aed2852c68fe0179813d3e49a51d8afd3f008488af694fabbd35a5f8b073de2` |
| Same | `save-set-owner-receipt.json` | `5a49b31f867b124ee496dcc1def3647f4c1c268bc158b5621765bf672f2660e5` |
| Same | `summary.json` | `7a8e82704d7fff8d8c35c41d4b96ae601a70d1fa9fa5c9a09822fcd1ddbe93c8` |
| `e3saveset745b5fd191e94d` | `Spur-noncopy.json` | `56805578f075dd31c1c808928e67c6af990788965ec8c442b0b609fe1ca1c758` |
| Same | `Helical-noncopy.json` | `86b87035e88ea4e03b6c248d6250236de95d6d02b89dbf497f84367a9ceca8b2` |
| `e3saveset296e1389bd9247` | `Spur-noncopy.json` | `a0522ab7b39a0bd1d48f01f85015e31673869e5b06a23a153675905fefe23732` |
| Same | `Helical-noncopy.json` | `f158ceceb9abadd92dce8512401b91fdcb69530c25f3319a82e92294e34b868d` |
