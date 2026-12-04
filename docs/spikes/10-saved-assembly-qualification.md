# SPEC/10 saved assembly qualification

## Historical external 20/40 pair on 2024 SP5

The first isolated attempt returned `query_failed` with Win32 access denied. A fresh attempt reached the native open of the disposable scratch assembly on revision `32.5.0`. SolidWorks returned error 0 and warning 32 (`NeedsRegen`), which failed the preparation check before the public assembly edit. The launcher's before/after source fingerprints matched. Its initial public inventory was empty. The runner recorded no post-failure public inventory, and the launcher marked that inventory uncertain. The launcher separately verified that the owned processes exited and the CAD slot was empty. Evidence under `C:\SwAgentSpikes\e3savedpairdde7a570de864b\evidence` includes `launcher.json` and `baseline.json` (SHA-256 `a2d7b1c39e6b579c2f8d4d4ed9fb4b9e7353af33478111a7d6e2de0641b71d85`). The access-denied receipt is under `C:\SwAgentSpikes\e3savedpairb7307cc3028b43\evidence`.

The closed-only diagnostic at `dcc2de5` examined both the originals and their disposable scratch family. The direct and transitive dependency results agreed within each mode.

| Closed file | Stored references | References with search enabled |
| --- | --- | --- |
| Source assembly | Both source parts | Both source parts |
| As-copied scratch assembly | Both source parts | Both scratch parts |
| Both source parts and both scratch parts | Empty | Empty |

The diagnostic stopped on the scratch assembly's stored paths. Its receipt recorded `nativeOpenAttempted: false` and empty public inventories before and after. The launcher's source fingerprints matched. Evidence is `C:\SwAgentSpikes\e3savedpairf21357d612c24f\evidence\baseline.json` (SHA-256 `c81a37b472efdf154f7383f9614fcbf3f5d2e8d1edb61601cb190261eac20692`). These attempts leave the strict public edit and rebuild/turn spline drift unmeasured.

## Retained U1 empty assemblies

The [U1 X3.1 fixture](10-extension-integration.md#assembly-editing-and-first-saves) threw before its snippet inserted any component. Its public cleanup retained a checked native copy of clean, untitled `Assem3` in `Default`. Both declared parts were closed as unchanged and unreferenced. The native reopen matched the feature, equation and active occurrence evidence. Both copies had the same live content digest, `eb9920543c1e4a10d7197449d5f9e2cbf7db6b9521227b8f30108e950799fba9`. The receipts establish the empty source and matching reopened copy. They do not include a standalone stored and searched dependency inventory.

| Revision | Originating change | Cleanup change | Native copy SHA-256 |
| --- | --- | --- | --- |
| 2024 SP5 (`32.5.0`) | `c_01M8YHK4E7172T7PW4JP1F700Y` | `c_01M8YHKN8HBY6RHGX3TC4J5JVX` | `63615e2030dffaa6f800f41998e32f8d002529bff804af1235d7fc2d22b6584a` |
| 2026 SP0 (`34.0.0`) | `c_01M8V6EXPMFEN36KJ9XK3Q9HEE` | `c_01M8V6FE9CCGCDA6GBFN7FZZN4` | `36fe85f17792ba0895010d67966daaadc366ef10fe09b9dccef308f0e6505f52` |

The `failureWithoutInsertionCleanup.checkpoint.copyPath` field gives the exact native path in each receipt. Both paths still existed at inspection. They remain recovery artifacts. The public live edit guard requires a visible, writable assembly and blocks targets inside its private data root. An archived copy also lacks the originating-document identity required by the Debug U2 population action.

- 2024 SP5 receipt `C:\SwAgentBuild\spec10-2024\x3\create-8d6546a1df07\assembly-create\assembly-create.json`, SHA-256 `7619fca68fa0ee32729d214404f466b9baff35109db4a4c9a2ec2d0f2ca1fb15`.
- 2026 SP0 receipt `C:\SwAgentBuild\spec10-u1-evidence\x3-private-harness\create-7f883553af6f\assembly-create\assembly-create.json`, SHA-256 `23e3652bcf4a6fb155f01bf5066b6f430356be6328b19f73ebd7f9f3701a2526`.

## Saved 20/60 fixture parts

The independent [U2 measurement driver](10-gear-spline-measurements.md) used the pinned Gear Generator `8a2558d` Session A fixture definition to build a layout and two printed module 1.5 spur gears with 20 and 60 teeth. These runs used public first save for the layout and diagnostic non-copy saves for the gears. Both gear saves preserved Exact live content and identity-bound native parameter ranges. Each run independently reported three clean, healthy saved parts. The 25-tooth spur and helical save-set fixture was a separate case, and the [original Session A baseline](10-session-a-baseline.md) stopped before either gear could be saved.

| Revision | Folder under `C:\SwAgentSpikes` | File | Native SHA-256 |
| --- | --- | --- | --- |
| 2024 SP5 | `e3saveset0984c795bcbb4e-output` | `Layout.sldprt` | `bcc5c4ab83f7c4af5e85c6cf14aaca8ac9dcc4afd2a87ccca83f9875a0ca281d` |
| 2024 SP5 | Same | `P.sldprt` | `0e20866a0e1d941c28bbd7506d71e2d08aa02b32708716f5c02b007e4e685b0f` |
| 2024 SP5 | Same | `W.sldprt` | `b8f096b7b53ad999c64112943d457efece86d226517c04ba9ae00e646db1ea2c` |
| 2026 SP0 | `e3saveset1c48444cab9442-output` | `Layout.sldprt` | `04f92507d8c1703b05c9dba1625579b48f11ea14f1a001092e18ae3e1e43fe24` |
| 2026 SP0 | Same | `P.sldprt` | `78be9db59c59c049961d416839df13cc5619e4b67fa1fea67f2fee46bf0d9e08` |
| 2026 SP0 | Same | `W.sldprt` | `9920002b25d1c1d6270cf139189a00198e58d89a19172a6728ec85f808490262` |

Each run's `save-proofs` directory under `C:\SwAgentBuild\spec10-u2-baseline` holds `save-set-owner-receipt.json` for Layout, `P-noncopy.json` and `W-noncopy.json` for the gears, and `summary.json` for the final readback.

| Run | Public Layout save | Summary SHA-256 |
| --- | --- | --- |
| `e3saveset0984c795bcbb4e` | `c_01M8ZR5A61XT49RYCYF0FDQYTG` | `d3fec175410270e29738d9a4ee5834ae94e98d3483fb4cfd52bb23a6b8ece25d` |
| `e3saveset1c48444cab9442` | `c_01M8ZSC6THZ501D8XBSDRGG6PG` | `8ef8b616f4a26e473eecb34d233f94b8535b07c224a98356913287f697d79a87` |

The SP0 `e3saveset05cf8ab734f842\seed-file-identities.json` additionally recorded matching before/after hashes for all three inputs during the subsequent blank-creation attempt. The part receipts do not include separate stored and searched dependency inventories for the three-file sets.

## First seeded 20/60 staging on 2024 SP5

Run `e3seededassemblyea547bf6a99c43` staged the saved empty assembly and all three standalone parts. The worker verified the closed dependency checks, native opens and four-file scratch identity. The harness stopped at its post-stage process continuity assertion before submitting a public assembly edit. The subsequent guarded close completed and the public inventory was empty. The before, staged and final public status agreed on the SolidWorks instance and worker generation. The operator separately confirmed matching CAD, bridge and worker process identities and then retired the cohort.

The runner saved its first window sample but discarded the process samples that failed comparison. The later operator sample came from the input desktop and reported HWND 0. That sample cannot establish which window the private runner saw after staging. The evidence remains a successful staging and closure. The strict public refusal and populated-assembly rebuild and drive checks remain pending.

Evidence under C:\SwAgentSpikes\e3seededassemblyea547bf6a99c43\evidence includes baseline.json (SHA-256 f040596191c22feab93974a1ab47b7266296c2ea5f800b89925e0790620e4755).

## Seeded declared-input refusal on 2024 SP5

Run `e3seededassemblyd6a4d5cd72f149` verified the native interaction frame and submitted the combined public edit on the saved empty assembly with Layout, P and W declared. Change `c_01M90APQTWK1FPW649VHRVKKTQ` returned `preflight_failed` at `backup` with the `Tooth Space Sketch` diagnostic. The worker preflight succeeded. The act worker refused at the protected-input gate, before marking act dispatch or running the callback. The direct reply and the independently polled durable reply agree on the plan hash, exact scope, and two queue jobs.

The harness expected the historical populated-assembly refusal stage and stopped before the individual gear calls. The scratch closure and final public inventory verified. The launcher marked the inventory uncertain because its Windows process records lacked executable paths. An independent operator check verified empty inventory and retired the private cohort. The combined attempt used an empty assembly. A populated assembly and its rebuild and driven turn still require separate evidence.

The archived baseline.json SHA-256 is 513cc17a191384c032d5119972315028f8f2115b4589e1e3919c592dba486ff3. The independent operator-empty-inventory.json SHA-256 is b0cc9d1d3c07b008c54d5b4f8147c88b69b7c9369b132777a851bed7f32b8c3c.

## Declared saved gear inputs on both revisions

At fixture commit `80ac15d`, both revisions ran three public `assembly.edit` requests against a disposable copy of the U1 empty assembly. The combined request declared the layout, pinion and wheel. The individual requests each declared one gear. In all six cases the immediate and durable receipts agreed on `backup`, `preflight_failed`, `actDispatched: false` and `requestedWriteCompleted: false`. The protected-input read named the spline in `Tooth Space Sketch`. Both workers confirmed guarded scratch closure and their final public inventories were empty.

| Revision | Combined change | Pinion change | Wheel change |
| --- | --- | --- | --- |
| 2024 SP5 | `c_01M90CS51WRMEMBV9EMAYH687N` | `c_01M90CSY4RTXSFY3B3TQK2T61S` | `c_01M90CTJVGC1PPSBH29302S0NP` |
| 2026 SP0 | `c_01M90CZPQFRJ5XF3QGECWYEHWB` | `c_01M90D07YP413V01TFFC5D7M66` | `c_01M90D0QG1C8179KSFZV74BSRE` |

The archives below are under `C:\SwAgentSpikes`. Digests are for `evidence\baseline.json`.

| Revision | Run | SHA-256 |
| --- | --- | --- |
| 32.5.0 | `e3seededassembly34a5374859974a` | `8d69187e510673ca156d6349f0ac7e120ec064efeecb2a9ffaaca0710aa5bfa4` |
| 34.0.0 | `e3seededassemblyc43870602d4d42` | `9767469d76bc0b435b144ec019c71e7436df9a9f48736cfef0b2e05211b4048d` |

## Populated assembly setup on 2024 SP5

At fixture commit `4743cd0`, Debug preparation job `j_01M90D3461W40YT95JC0FKM0MH` reached its 90-second deadline after 90,303 ms. The worker stopped before returning a range report or submitting a public edit. The replacement worker reported `not-staged`. The subsequent public inventory listed three clean scratch parts and one dirty scratch assembly, `U2Drive.sldasm`. This inventory contradicts the runner's `scratchClosureVerified: true` flag. The operator retained the private session. The on-disk assembly backup predates population. The receipt establishes neither closure nor a result for the rebuild or driven-turn range checks.

Run `e3populatedasmaeb62cc616374e` has baseline SHA-256 `bc974eebdab388f4cc148750a7919e75c706ad4144b5fa31b91bfb5133628692` and launcher SHA-256 `c8f91cdf22c90513e06d77881419c76b5cfdd6e87494910af5abd96e527c81a9`.

The operator later confirmed that only the disposable assembly had unsaved edits and that all four original inputs and the pre-test backup matched their pins. With permission to discard the scratch edits, the operator retired the private CAD instance and verified that its processes had exited and the slot was empty. The disposition receipt `evidence\operator-authorized-discard.json` has SHA-256 `2766b1bcf9e9181d7acca68dc975e70fc52e5262fa148700f0628b1e693c8d24`.

## SP5 top-only rebuild before native mate inspection

Run `e3populatedasm9d48cdc1c39343` used the sealed `2595d31` fixture on revision `32.5.0`. It captured the layout and both gears at four boundaries: before placement, after placement, immediately before the top-only assembly rebuild, and after it. The Exact content digest and all eight identity-keyed raw range records for each gear matched at every boundary, including both endpoint bit patterns. The layout had zero raw curve records throughout.

| Protected part | Exact content SHA-256 at all four boundaries |
| --- | --- |
| `P.sldprt` | `285248d5513ad69facf122fd49c92f50451a6318e3132ef2055f766872e20b3e` |
| `W.sldprt` | `df8345eb98a160775239aee3cdee0b1840a8683f8735679b1ebf8f42f91eeb05` |

After the rebuild, the native mate inspector could not verify that a type-25 endpoint on `P-1` belonged to its source document. Preparation returned a retained, unverified fixture after 94,121 ms. The run did not reach a verified populated save, public edit, or driven turn. The operator verified the originals, backup, private process identity and four-document scratch inventory before discarding the private assembly edits. The three scratch parts were clean. The slot was empty after retirement.

The archived `evidence\baseline.json` SHA-256 is `1b310a96a2d46fa1b9106db3bea7d6e34b175a21b59abe449128cca88309baef`. The flushed `population-progress.jsonl` SHA-256 is `88e45484f2fc5e4e3cee0a54dcae83c08e76c6657c10c8cdf9d0ca5dd66f3a4f`, and the operator disposition SHA-256 is `20ae69226bd753abfde934de601deacf3e6f856c265842cc5a819d72e0f823b2`.

## SP5 gear mate readback

Binding the component origin through its native source feature allowed run `e3populatedasmb6001e903ba343` at `78e620e` to inspect the five healthy mates on three resolved occurrences. It then refused the gear-ratio check. The refusal did not record the numeric values, so the next run retained the original check and captured them before comparison.

Run `e3populatedasmd64ff9de0eba4d` at `6aef543` recorded the following values on `32.5.0` after the top-only rebuild.

| Observation | Pinion / first endpoint | Wheel / second endpoint |
| --- | --- | --- |
| Tooth-count argument to native `AddMate5` | 20 | 60 |
| Endpoint occurrence and configuration | `P-1`, `Default` | `W-1`, `Default` |
| Native axis direction | +Z | +Z |

The native feature data reported numerator 60 (IEEE bits `404E000000000000`), denominator 20 (`4034000000000000`), `Reverse=false`, and alignment 2. The two native axes agreed with the requested directions and satisfied Gear Generator's external-mesh direction rule. The four measured content and raw-range boundaries remained equal. The fixture still expected the constructor values in the two feature-data fields and stopped before saving or turning. Gear Generator's pinned driver checks the constructor inputs, the native mesh direction, the actual +30° / −10° motion, and restoration. The native ratio readback alone does not establish that motion.

The diagnostic run's baseline SHA-256 is `56e4b5eb13e7810422d8d9edb5febbfe728995c584f77ded231e4a650714defd`. Its durable population journal SHA-256 is `17c44da76fc80aa1b71385f5b2012f564bcbe9a9f5faf41f255c65a32096d821`. The operator verified and retired both scratch sessions. The disposition SHA-256 values are `8d55e4e3ace8d90f3eacc4edc8331a0beace2bf4c3f8c20eda98479fc6a6c2e7` and `0fd6697d77094a82bd7ff56a0f7005bc8e5684bb77ea78ecd5363f42bbddd79d`, respectively.

## Point-to-plane distance mate readback across native save

On SP0, run `e3populatedasmf1506647a8464b` independently reproduced the 20/60 constructor inputs, stored 60/20 feature-data fields, ordered P/W axes, and external mesh direction seen on SP5. Its journal SHA-256 is `0144f5cac528edfceb88f03e5302d79b0b4b29015369dbc993cdb95b984a4713`.

The `bec4f3b` runs captured the complete assembly graph before and after the native save and retained the failing comparison. Each gear kept its Exact content and all eight raw curve records on both revisions. The two point-to-plane distance mates kept their 0.005 m dimensions, flip flags, endpoint order and portable identities. All three occurrences kept identical transform bits. The native mate alignment and the feature-data alignment getters returned the following values.

| SolidWorks revision | Mate | IMate2.Alignment before / after | IDistanceMateFeatureData.MateAlignment before / after |
| --- | --- | --- | --- |
| 32.5.0 | Distance1 | 2 / 2 | 0 / 262888 |
| 32.5.0 | Distance2 | 2 / 2 | 2 / 0 |
| 34.0.0 | Distance1 | 2 / 2 | 6553699 / -291133667 |
| 34.0.0 | Distance2 | 2 / 2 | -291133667 / -291133667 |

The stored values outside the alignment enum made the feature-data getter unsuitable as a comparison witness for these mates. The exact graph comparison refused on both revisions. A separate SP5 macro database entry also recorded an out-of-enum feature-data value alongside a valid native mate alignment. [Native mate API](https://help.solidworks.com/2023/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IMate2~Alignment.html) · [Macro database observation](https://github.com/M0ooBot/SW-Macro-Database/blob/2310638/entries/assemblies/06-read-every-mate.md)

The full-graph archives are `C:\SwAgentSpikes\e3populatedasm6fee223b51e245\evidence` on SP5 and `C:\SwAgentSpikes\e3populatedasmc3017975e2d64a\evidence` on SP0. Each contains the two graphs and the comparison result in `population-progress.jsonl`. The journal SHA-256 values are `f7badbf3bf2d855b73e5ab2359d1cda40b99a3d6020d49ba5db6aac99113240e` and `70324ff6482c41d2ab8c75b3189a6fd1170e56d6db8c5af9fc166b3b59639a8f`, respectively. Neither run proceeded to a drive.

## Native save and reopen on both revisions

On each revision at `bc8a510`, the protected gear geometry remained unchanged across eight samples: before placement, after placement, before and after top-only rebuild, after save, while the parent was closed, after reopen, and immediately before the intended public edit. Each gear retained its Exact content digest and eight identity-keyed raw interval records at every sample. Both strict graph comparisons verified three resolved occurrences and five mates, including the point-to-plane distance mates. The stored and searched dependency checks completed, and the native reopen returned zero errors and zero warnings.

| Revision | Run under `C:\SwAgentSpikes` | Baseline SHA-256 | Population journal SHA-256 |
| --- | --- | --- | --- |
| 32.5.0 | `e3populatedasma2a025f3115848` | `3b67154c60b29c682a1999234a099376bce1c1f95be16d2f678d914a3f327376` | `b3579a9ada96c2c603040008d6da38389edf2efb47d6080775894e00a101f3f1` |
| 34.0.0 | `e3populatedasma87e612d693241` | `a839f0ba4c1541a1c4e9fb7cf1df34b28965d17af94fd66d47295e596c1e5c7b` | `91fcfebb49bdb8af75762ae0366083ee50cfe957878fc839c8a12132e9924253` |

In both runs the fixture's final write observation reported an oplock break on the newly published scratch `Populated.sldasm`. The observation had been armed before the fixture closed and reopened that assembly writable. The records establish a break somewhere in that interval and do not identify the specific handle or operation responsible. Preparation stopped before the public edit. The eight matching gear observations and the clean reopen are independent evidence. Neither run supplies a driven-turn result. Each operator retirement receipt confirms a clean private inventory and an empty slot after retirement.


## SP5 populated assembly refusal after verified reopen

Run `e3populatedasm1bc1862bd79347` used the sealed `43bd68f38061b5776e10daa05dd9765d152df907` Windows candidate on revision `32.5.0`. The fixture saved the populated scratch assembly and reopened it writable with zero errors and warnings. The reopened graph verified three resolved occurrences and five mates. Both the stored and searched dependency inventories matched the exact private Layout, pinion and wheel paths. The parent file kept SHA-256 `fdb654f2699ce22a4b2ef4b8ae9de835783964e0776dc5b5e13e8138927db58e` through the final pre-edit observation.

The durable observation journal recorded the read-handle observer before the native reopen, its sealed transfer under the original scratch observation, and the restored read-handle coverage after reopen. The last pre-edit entry confirmed both observation sources with empty finding lists. Native preparation returned verified. Its worker ran for 188,397 ms and the journal recorded 294 entries.

The two gears retained their Exact content digests and all eight identity-keyed raw interval records at each of eight boundaries. The checks ran before and after placement, before and after the top-only rebuild, after save, after closing the parent, after reopen, and immediately before the public edit. Each gear preserved both endpoint bit patterns for every equation and native interval. Layout retained its Exact content digest and had no curve records.

The public request targeted only the physically populated scratch `Populated.sldasm`, with no declared extra files. Change `c_01M91CXM05NYVMW6VG3TESK6E8` reported `preflight_failed` at `backup` for the unverified spline in `Tooth Space Sketch`. The preflight worker succeeded. The worker handling the act transaction refused before dispatching the edit callback. The public receipt records `actDispatched: false` and `requestedWriteCompleted: false`, with no callback result or retained checkpoint. The plan hash is `f41416d6f212359df6939d8edac215082116b7881076579b9eb259a957f8d935`.

The populated runner expected an older `acting` and `query_failed` outcome with act dispatch. Its assertion stopped before the `sw_change` poll. The direct public reply remains in `baseline.json`. The separately archived original on-disk change ledger matches the public reply on plan, route, backup stage, error, no dispatch, no requested write, and both job IDs. The guarded closure verified, the final live inventory was empty, and the launcher verified private teardown with the input desktop preserved. The overall runner exited 1. This archive records the populated public refusal and does not qualify a driven turn or supply a passing run credential.

Evidence is under `C:\SwAgentSpikes\e3populatedasm1bc1862bd79347\evidence`.

| Evidence | SHA-256 |
| --- | --- |
| Native preparation and direct public receipt in `baseline.json` | `35c2e32eb23cdebac060f8105dad13e02566b3364256034a230294c8770a249c` |
| `population-progress.jsonl` | `17f7769fb2a0458291f7104e6216be99bcffb14596b6028d0e36d5e9e3008c9b` |
| Original durable change record in `operator-public-refusal-ledger.json` | `53a7b2ef89e1917e027ca84f3a3e2d69f9a658608b55dc88292606eca5722606` |
| `launcher.json` | `fa4ce829142e88aefceffa73bdb5d30554b0f990a567a919c8ece6f6708fd56e` |
| Frozen runner `e3-saved-gear-pair-baseline.py` | `89cebd72e5f2cd2738f73e896dda8bf9d79e1b2ca3f6862b7100fc131ae02cbb` |
| Candidate seal `candidate-sha256.json` | `82584101b8991c963a44dee236db68764bf718ebdb71b1d34d2b21f66de12161` |

## Populated assembly and strict public refusal on both revisions

The sealed Windows candidate `2d75714` passed the population and public-refusal runner on SOLIDWORKS 2024 SP5 (`32.5.0`) and SOLIDWORKS 2026 SP0 (`34.0.0`). Each run saved the scratch `Populated.sldasm`, closed it, independently checked all three stored and searched dependencies, and reopened it writable with zero errors and warnings. The reopened fixture had three occurrences and five mates. Both final pre-edit observations verified the published file after the writable reopen. Population returned after 226,681 ms on SP5 and 126,988 ms on SP0, with 294 journal records each.

Each journal contains 128 raw interval records across the two gears and eight sample boundaries. For each gear, the eight identity-keyed equation and native interval records had identical start and end bits throughout placement, top-only rebuild, save, close, reopen, and the final pre-edit observation. The post-refusal closure independently matched the Exact content and raw range inventories of Layout, pinion, and wheel. Strict reads verified Layout and refused both protected gear parts.

Both direct public replies targeted only the scratch parent. They returned `preflight_failed` at `backup` on the `live-assembly-edit` route because the spline in `Tooth Space Sketch` could not be verified. The preflight worker succeeded and the worker handling the act transaction refused before dispatching the edit callback. Both replies record `actDispatched: false` and `requestedWriteCompleted: false`. On each revision the full `sw_change` replay in `baseline.json` matched the direct terminal reply, including its queue jobs. The independent on-disk change ledger records `queued`, `preflight`, `backup`, and `done`, outcome `failed`, and no undo availability.

| Revision | Change ID | Plan hash |
| --- | --- | --- |
| 32.5.0 | `c_01M91FSW2SHQWKH3KX3W9T93BV` | `6d436f96c6233ef078a7549c6f6830e7b370f39f24dd724b262be787fca545b2` |
| 34.0.0 | `c_01M91G2MX34ZTEV8W1JR1FQWTQ` | `e30368270de981595a40e2b02394f56bec5ce4e12552f85cd70efa98800f93a8` |

The guarded closure verified the scratch write observation and closed the private documents. Both final public inventories were empty. Each launcher exited successfully, verified an empty CAD slot and no owned processes remaining, and recorded the input desktop as `Default` before and after.

The two runs used population mode with `seededTurn: false`. The private turn planner at `e33cd4d` derives 1,126 seconds for SP5 from its 29,586 ms maximum observed boundary and 599 seconds for SP0 from its 14,958 ms maximum. Both plans require 24 protected observations and a 2,500-second whole-cohort bound. The SP5 estimate exceeded the previous private 900-second ceiling. The authorized private ceiling is 1,200 seconds, leaving 74 seconds above that estimate. These are planning inputs from population measurements. A later candidate must supply its own qualifying population receipt before a turn can start. A successful physical turn remains outstanding.

The run roots under `C:\SwAgentSpikes` are `e3populatedasmdd2a9b5e14f146` on SP5 and `e3populatedasm4b5ff3025c1049` on SP0. The first three artifacts are in each run's `evidence` directory. The fourth is the original `p\AppData\Local\SwAgentData-<instance>\changes\<change-id>.json` file.

| Evidence SHA-256 | 32.5.0 | 34.0.0 |
| --- | --- | --- |
| `baseline.json` | `5030c791567388a6ae1efb80f24d0ea432c9f1594c33e4e99e1e5bb4fbf6fdca` | `fbce3d5adb5a8b5654b74ef714d7393f750f610199df7f299b3910ca9ba9931a` |
| `population-progress.jsonl` | `c221c42cd657461f17c25611b5a42b2191dc78dd0076e58f9fa25e848e4af510` | `219cd5b413ad9880fdb25816d53dbd61bdca7c6435d013dad140234bae4fca30` |
| `launcher.json` | `c1b148d3598684aa01c70dd1cb7d774a416e0d14ada60ebd66447ac442641c54` | `9a87f23bd74ea7dc5e91265470a97247992a0334c97a4e44557fd958e25f0cb2` |
| On-disk change ledger | `d68eb6abcda590af919d359b4f0f27c5d5a267673f616e718d128aaea54f9d1d` | `6de1d3f77edca70b591f733da9dbacf740301157ed53a23c8a6ea3d6a4478fba` |

## SP0 physical turn stopped at full-depth rebuild

On 2026-12-04, the private Debug run `e3seededturnefbed6feb00e4c` used candidate `01d6fc8460d9cbccbd80df85b4527fbf050381a0` on SOLIDWORKS revision `34.0.0`, PID 4980. Population job `j_01M91KAH45TQPX9WXV1RFKPPKY` took 111,074 ms of worker time. The turn plan allowed 536 seconds and called for 24 protected boundaries, using a maximum measured population boundary of 13,202 ms. Turn job `j_01M91KE7AEWW9WGZ3C5JTF36EF` returned after 253,335 ms of worker time. Its queue outcome was `succeeded` and its diagnostic verdict was `verified: false`.

The receipt records a signed pinion turn of `+0.5235987755982986` rad and wheel turn of `−0.17453292519943303` rad. The temporary drive read back `2.0943951023931953` rad after solving the turn and `1.5707963267948966` rad again before removal. The journal recorded removal and the subsequent solve, and the diagnostic reported `turnAndRestorationVerified: true`. That flag covers the measured turn and restoration of the drive. The later full-depth check still failed.

The ordinary and top-only rebuild boundaries and the sample immediately before full-depth rebuild matched the protected baseline. The first observed drift was in the sample after the private diagnostic's full-depth rebuild. This boundary is distinct from the production top-only rebuild. The changed records were the native intervals for these two segments in `W.sldprt`, `Tooth Space Sketch`, feature ID 35. Values are raw IEEE-754 endpoint bits.

| Segment IDs | Start before | End before | Start after | End after |
| --- | --- | --- | --- | --- |
| 1 / 2 | `0000000000000000` | `3FEB6F38A9A13A23` | `3FAD274E07856C96` | `3FED41AD8A1990EC` |
| 3 / 4 | `0000000000000000` | `3FEB6F38A9A13A23` | `3FAD274E07856C96` | `3FED41AD8A1990EC` |

The corresponding equation intervals stayed at zero for both endpoints. Wheel native segments 0 / 1 and 2 / 3 stayed at `0000000000000000` through `3FF0000000000000`. The wheel's curve identities still matched, while its Exact content digest changed from `df8345eb98a160775239aee3cdee0b1840a8683f8735679b1ebf8f42f91eeb05` to `d30da23e800407289ab6eaaaf44b4d9284d7559c89c3aa45b9ed36ad9d126e57`. Pinion raw ranges and Exact content still matched, and Layout's Exact content matched. These are live measurements. The file hashes below are the recorded pre-turn source and backup hashes.

| File | SHA-256 in the pre-turn receipt for both source and backup |
| --- | --- |
| `Populated.sldasm` | `93efcbd879937a3d2c0d0c88dc78f784b5fcd0dde6158edb6575928b0b909397` |
| `Layout.sldprt` | `04f92507d8c1703b05c9dba1625579b48f11ea14f1a001092e18ae3e1e43fe24` |
| `P.sldprt` | `78be9db59c59c049961d416839df13cc5619e4b67fa1fea67f2fee46bf0d9e08` |
| `W.sldprt` | `9920002b25d1c1d6270cf139189a00198e58d89a19172a6728ec85f808490262` |

The journal ended `retained-unverified` at `fullDepthRebuild` with 532 durable records, no partial tail, and no outstanding mutation marker. The runner exited 1, the launcher revoked turn authority, and the private session was preserved for the operator. Closure, empty final inventory, and clean teardown were unverified. U2.10 native qualification remains open.

Evidence is under `C:\SwAgentSpikes\e3seededturnefbed6feb00e4c\evidence`. The turn journal is in the sibling `e3seededturnefbed6feb00e4c-output` directory.

| Evidence | SHA-256 |
| --- | --- |
| `baseline.json` | `bc62d9a420c2f16acec8da51db60d0801d8c816291e1f19fa4c4f8a6a7460f99` |
| `launcher.json` | `851d9f97ccee7d5746823c3ef9b0fd9fe502769d9e7d203cf99b1c9c7713e156` |
| `population-progress.jsonl` | `e7ef03dff8202dc8756844b9f1205d0f30ae67d9cf1303884b607c600431166b` |
| `qualified-population.json` | `b2b385d6863cf3b1579685e5ef0dfbdfe9a1e70ad5d2bde13fcfe794133a862f` |
| `seeded-turn.ndjson` | `90ac08ed0e10632e16869381ca7b6241f5b2927dba6238217782c2edd39a1d9f` |

## Matched SP0 rebuild study

The study uses separate fresh private populations on SOLIDWORKS `34.0.0` with candidate `f0d9dc4b06ef665c2439917bdc8cc7a6568beaf9`. The earlier `01d6fc8` turn run is a separate lineage and supplies a corroborating observation.

### A. Full-depth rebuild without a drive

Run `e3seededturn8acc32db054640` recorded one diagnostic full-depth rebuild and zero drive records. Worker job `j_01M91MNNFB5RBWJ87Y25Y8QG8D` used 32,824 ms. The native rebuild call took 2,814.8901 ms. The journal contains 48 raw interval records, with 16 at each of `baseline`, `fullDepthRebuildOnlyBefore`, and `fullDepthRebuildOnly`. Native termination recorded `rebuild-study-observed-drift`. The original Python runner exited 1 with “The paired raw range inventory or Exact record is incomplete.” Its comparison treated records in a different order as incomplete.

A separate offline adjudication at `c307de97bfab69a9a1c8b9abdc607297c3628adf` checked unique identities before pairing and verified the complete pairs against the original journal. The native intervals for wheel `Tooth Space Sketch`, feature ID 35, segments 1 / 2 and 3 / 4, changed from `0000000000000000`–`3FEB6F38A9A13A23` to `3FAD274E07856C96`–`3FED41AD8A1990EC`. Those identities and bits match the earlier `01d6fc8` post-turn observation. The wheel's Exact digest changed as in that earlier run. Layout and pinion Exact digests matched, and curve identity inventories matched. The archive contains no post-drift native proof of graph and poses, inventory and save flags, resolved dependencies, file observers and disk, or worker-frame state. Geometry equivalence remains unknown. The adjudication explicitly records `passesAcceptance: false`. Exact guards remain unchanged.

The original A evidence is under `C:\SwAgentSpikes\e3seededturn8acc32db054640\evidence` and its turn journal is in the sibling `e3seededturn8acc32db054640-output` directory. The corrected sidecar is `C:\SwAgentBuild\spec10-rebuild-study-f0d9dc4\e3seededturn8acc32db054640-offline-adjudication-c307de9.json`.

| A evidence | SHA-256 |
| --- | --- |
| `baseline.json` | `e83cd6a28538fb0b2ebb4d7addb5102a56d09e6f805c9a3bf9fff07dcac1b9bc` |
| `launcher.json` | `5e8cad32d7e2d70d904e5402f4fb5b7ecfb19a58c045c61d06c6e0786c5204c0` |
| `qualified-population.json` | `cf5eceeaf2aa846d3dce46c8f4432ab9b04543e6df1b0238d3a294724ac3ea7c` |
| `seeded-turn.ndjson` | `22cc612b9b30d5ca3f361c063db43e7e8ff96367cb18e8d009c43ad70d8543df` |
| Corrected offline adjudication | `4245e427f4bb7c6e5ac061a840587884d4c821f793edac9d9c602366e0ca75c0` |

### B. Drive sequence before full-depth rebuild

Run `e3seededturn8d8fb0b1d8b843` used the same candidate and qualified-population input SHA-256 as A. The preliminary plan used the prior population alone and allowed 400 seconds from a 9,436 ms maximum. The runner admitted 405 seconds using both the prior and current population receipts, with a 9,565 ms maximum and 24 protected boundaries. Turn worker job `j_01M91MZYXH6QWDMBBTZFNW07C6` ran 126,373 ms. The ordinary and top-only rebuilds returned. The temporary drive was added and solved at its initial angle. The reserve check at `setTurnAngle` recorded 295,542.1556 ms remaining against 292,647.5772 ms required before the drive read back its initial `1.5707963267948966` rad. The next input-hold guard failed before `SetSystemValue3`, and the journal contains no returned angle change. The run did not reach a final pose measurement, restoration, or the full-depth rebuild.

The live Exact digests and raw interval records still matched at the final protected sample. The journal contains 259 durable records with no partial tail. It ended `retained-unverified`, the runner exited 1, and turn authority was revoked. The runner left the private scratch session for the operator, who later retired that scoped session without saving. The final launcher reports that the owned processes were gone and qualification teardown remained unverified. This arm provides no matched post-turn full-depth sample. The earlier `01d6fc8` run remains the separate post-turn comparison. U2.10 native qualification remains open.

B evidence is under `C:\SwAgentSpikes\e3seededturn8d8fb0b1d8b843\evidence` and its turn journal is in the sibling `e3seededturn8d8fb0b1d8b843-output` directory.

| B evidence | SHA-256 |
| --- | --- |
| `baseline.json` | `091f6284659584da7fe0efc649c884c2fbde815cba75d1a486065c97370b83a3` |
| `launcher.json` after operator retirement | `9aef28794791744098133afaeeda8b5752f11e7cc0e57d62ef9099ead8a91b82` |
| `qualified-population.json` | `cf5eceeaf2aa846d3dce46c8f4432ab9b04543e6df1b0238d3a294724ac3ea7c` |
| `seeded-turn.ndjson` | `56544dfa31677c3432d300d17a7324425d774f00fc7f9bae593bef6408fbbe61` |

## SP5 full-depth rebuild without a drive

Run `e3seededturn70c71b05368542` used source `c307de97bfab69a9a1c8b9abdc607297c3628adf` on SOLIDWORKS 2024 SP5 (`32.5.0`), PID 74184. The private study called `ForceRebuild3(false)` once. It returned true in 1,346.2863 ms. Worker job `j_01M91NPBQ14TXQBQHEMBW6WSB2` used 58,729 ms. The journal contains no drive records. Each of the three samples contains all 16 raw interval records. The initial and immediate pre-call samples matched.

At `fullDepthRebuildOnly`, four unique native interval rows differed in configuration `Default`, `Tooth Space Sketch`, feature ID 35. Each segment pair in the table identifies a separate curve. Endpoints are raw IEEE-754 bits.

| Part | Segment IDs | Start before | End before | Start after | End after |
| --- | --- | --- | --- | --- | --- |
| `P.sldprt` | 1 / 2 | `0000000000000000` | `3FED1745D4B41D7E` | `0000000000000000` | `3FED1745D4B41D7F` |
| `P.sldprt` | 3 / 4 | `0000000000000000` | `3FED1745D4B41D7E` | `0000000000000000` | `3FED1745D4B41D7F` |
| `W.sldprt` | 1 / 2 | `0000000000000000` | `3FEB6F38A9A13A23` | `3FAD274E07856C96` | `3FED41AD8A1990EC` |
| `W.sldprt` | 3 / 4 | `0000000000000000` | `3FEB6F38A9A13A23` | `3FAD274E07856C96` | `3FED41AD8A1990EC` |

SP0's no-drive study observed the same two wheel identities and identical endpoint changes. In SP0 the two pinion intervals started and ended at `0000000000000000`–`3FED1745D4B41D7F` throughout. In SP5 each pinion end increased by one ULP to that bit pattern. Its Exact content digest still matched, while the wheel's digest changed from `df8345eb98a160775239aee3cdee0b1840a8683f8735679b1ebf8f42f91eeb05` to `d30da23e800407289ab6eaaaf44b4d9284d7559c89c3aa45b9ed36ad9d126e57`. Layout's digest matched. Geometry equivalence remains unknown.

The direct Python study verified the journal with disposition `observed-drift`. The runner exited 0 with `rebuildStudyCompleted: true` and `passed: false`. The authority was revoked and the launcher retained the private session for the operator with teardown unverified. The native stop left graph and poses, inventory and save flags, dependency resolution, file observers, and worker-frame state unverified after drift. The baseline records matching source and backup hashes before rebuild. An independent OS-only archive sampled the saved scratch assembly, three parts, originals, blank backup, and turn backups after the stop. The four saved scratch files matched their pre-rebuild hashes. The operator then retired only the identified private diagnostic session and dropped the unsaved fixture. The retirement receipt confirms the owned processes were gone, the CAD slot was empty, the input desktop was Default, and all 13 disk pins remained stable. The byte comparison covers files on disk at those sampling times. The operator did not query the post-drift live document state. U2.10 remains open.

The SP5 evidence is under `C:\SwAgentSpikes\e3seededturn70c71b05368542\evidence`. Its journal is in the sibling `e3seededturn70c71b05368542-output` directory. The frozen source and candidate manifests are in `C:\SwAgentBuild\spec10-rebuild-study-c307de9\candidate-seal`. The independent archive is in `C:\SwAgentBuild\spec10-turn-drift-archive\e3seededturn70c71b05368542`.

| Evidence | SHA-256 |
| --- | --- |
| `build-source-sha256.json` | `dfaeb8f2c4f4954ab63a2f437f1503f27a9d05a7d98b2f224959a1ea44c80dd6` |
| `candidate-sha256.json` | `8c09261b0d0b6ebfb10cc259d67ab91e61cc9e0a29a4cc998c280e94d6d446f6` |
| `sealed-inputs.json` | `2c194b031b348fed1e6fa85585d58c5502e5fe84d2e3e75f6faf4829ed994412` |
| `baseline.json` | `6964e960e73198c5f5b6af692332f5feb3a723a1a4219cb1920ea5c62352c760` |
| `launcher.json` at retention | `219f9907c0538f32decaa358e9167cbf7c327116783353a0317ca9c31c150c65` |
| `qualified-population.json` | `a8a955a6f07ef532b1285836dea073cefc9c993777e2cc461af1aafe890f5004` |
| `seeded-turn.ndjson` | `047ef804921f122c739ab92af069237d5968f56fdc9eb2408df1e1fb3383024d` |
| `archive-map.json` | `9a8fa71b7ae60ff85529e75878035e4fe628b57a90584f44a2c6553e7f9635b9` |
| `native-file-pins.json` | `f332bf5f84278088fe8242e9d0168a29fd496c66ee5f0090f0a124f633b18552` |
| `authorized-retirement.json` | `28eb8bf4d0826f3087e11b0481fcdf2e4046a8f984673fb1dc50eec0ef279eff` |
| `launcher-retired.json` | `282c74b31f0f1db4b82dfaf9d893345bd95bdf3631fdce754044dc576408e57b` |

### SP5 drive arm and paired comparison

Fresh run `e3seededturn4b7a9672385640` used the same sealed `c307de9` candidate and qualified-population receipt as the SP5 no-drive arm. Its CAD PID was 72776. The runner admitted 783 seconds for 24 protected boundaries, using a 20,080 ms maximum measured population boundary. Turn worker job `j_01M91P588W8K5S2GKNRRSNF3ZQ` ran for 426,739 ms.

The diagnostic measured a signed pinion turn of +30° (`+0.5235987755982986` rad) and wheel turn of −10° (`−0.17453292519943303` rad). The temporary drive read `2.0943951023931953` rad after the turn solve and `1.5707963267948966` rad again before removal. The diagnostic verified the measured turn and restoration before the recursive rebuild. The preceding 22 completed boundary samples, including the baseline and immediate pre-rebuild sample, had identical Exact digests and raw interval records. The recursive `fullDepthRebuild` sample then showed exactly the four native interval changes in the SP5 no-drive table, with the same curve identities and before and after bits.

The no-drive arms on both revisions observed the wheel shifts after the recursive rebuild, so a preceding drive was unnecessary to observe them in these fixtures. Both revisions showed the same wheel bit transitions. The two one-ULP pinion end changes were observed only on SP5. The same-candidate SP0 drive arm stopped at its input-hold guard before applying the turn angle. The earlier SP0 drive on distinct source `01d6fc8` verified turn and restoration before observing both wheel shifts at the recursive rebuild. This is evidence about raw interval readback. Shape equivalence and the final live state after the recursive rebuild remain unverified.

The SP5 drive journal ended `retained-unverified` with 532 durable records and no partial tail. The runner exited 1 and the launcher revoked turn authority. The operator later retired only the identified private cohort without saving the fixture. The independent retirement receipt reports that the CAD slot was empty, the input desktop was `Default`, and all 13 disk pins were stable across the scoped retirement. These OS-level file samples provide no post-rebuild live-state or restoration verification. U2.10 remains open and the Exact guard remains in force.

The independent SP5 drive archive is in `C:\SwAgentBuild\spec10-turn-drift-archive\e3seededturn4b7a9672385640`.

| Evidence | SHA-256 |
| --- | --- |
| `baseline.json` | `2952f17381e4bb5e5d8d285e2472a2948b7a12acda3d9696b44c2fe9d3dd1795` |
| `seeded-turn.ndjson` | `7e6f5e63298cdb4008df366a3105d999449d04a30c38d357b1d9c5aaa672639c` |
| `sealed-inputs.json` | `fa1034cd8d0227828af4b12dc20e47b9900e638c3e5d058e73ee15ea06f0749a` |
| `qualified-population.json` | `a8a955a6f07ef532b1285836dea073cefc9c993777e2cc461af1aafe890f5004` |
| `archive-map.json` | `506e2a432b402f8d9eafe07ae2fbaa006edaa6df12bbb9b973206ca59805a9ad` |
| `native-file-pins.json` | `ce3e9c60cea81035e24a102cbcdc629d9537a19681f31c504ca6f030474b293d` |
| `authorized-retirement.json` | `b59202de6b537305d90677759f609584f0e5656c778630fefce21b589c0c0e93` |
| `launcher-retired.json` | `1f4c28c32883480a95c79047ee90f1160f627c36564eb380164d4a04dfd0b2a7` |
