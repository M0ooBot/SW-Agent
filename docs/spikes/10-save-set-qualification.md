# SPEC/10 U2 first-save-set qualification

## Verified 2024 SP5 rerun

The rerun used tools `4369c35` with the same `951dec1` product binaries. The frozen provenance verified identical product source and installed app files. The pinned private SolidWorks `32.5.0` generation produced three verified originations, then one armed tray approval for save set `c_01M9038QS6GS15G228HAMH4HCX`. The pending plan, approval, durable ledger, and full owner receipt all record plan SHA-256 `28cb45748ab1ca32322a6efb17ce1827710cf821ad0e7fedbd728f9ef0735f1a`. The owner receipt exactly matches the full result linked by the abbreviated durable ledger. Each file row matches its approved destination and source document reference. The three approved Exact content digests match the earlier run and the corresponding rerun checkpoint manifests.

The product calculated an ordinary 376.913 s allowance for each worker phase from 21,682.0311 ms of originating capture. Preflight took 24.179 s (job `j_01M9038QSPASF6HMM5BRT6SJE7`) and act took 324.698 s (job `j_01M9039HC8N3KNWPGD21HQE6WG`). Both completed under their allowance, and the owner receipt reported `success` at `verified`.

| Member | Verified originating change | Rebased curves, checkpoint / saved reopen | Native bytes | Recorded native SHA-256 |
| --- | --- | --- | --- | --- |
| Layout | `c_01M9035N3MNHKTFENMFK1RVPB9` | 0 / 0 | 56,106 | `fcfdce56e05f8098ee565d7600f302b82cf91c26774e7e253c09ff1e2b8fed72` |
| Spur | `c_01M90360FX9SN0H5K9AF6NE3TJ` | 2 / 2 | 388,085 | `c76446260e53dfdfa65a450bb350fbdc4243541f71268674d5289c3728c529a7` |
| Helical | `c_01M90373ARPTBEMJ6W88ST97S6` | 2 / 2 | 703,304 | `e49c0b0b62275d27a0cf063bc5b7c0d17283ef05a469d5643847419811568582` |

All three files were saved and verified. The native part listing matched their names and byte lengths. The checkpoint and reopened verification copies existed at the reported paths. Independent owner readbacks found the same three document references at their saved paths, clean in `Default`, with their original stamps. The health read found no sketch edit, rollback, rebuild requirement, or document problems. Teardown exited zero, recorded the private CAD slot empty before and after, and confirmed all owned processes were gone while the Windows input desktop stayed `Default`.

The rerun archive is `C:\SwAgentBuild\spec10-save-set-run-4369c35339d7\e3saveset44e686eac81d45`.

| Rerun receipt | SHA-256 |
| --- | --- |
| `save-proofs/save-set-approval.json` | `45a60cc98e3b7abc1e01195e5283054c1276d275f001a8d6d2dea677cf46b75f` |
| `save-proofs/save-set-durable.json` | `1afa48832b269e6367eb3a0e20697cdbf8c8bed47618e723281b987bf90f9be7` |
| `save-proofs/save-set-owner-receipt.json` | `3ba2eb3f3a7134b158a7741b77dbaf61b5489bcaa78d321e8954d87850bfa1ab` |
| `save-proofs/save-set-pending-plan.json` | `c5f1aea9b1139e6d127c4a50eeafdf89488398089442caa4b9409c5756bd5714` |
| `results/j_01M9038QS6GS15G228HAMH4HCX.json` under the private data root | `4286e4985b57a8a2388b5a3999a12187aff8fc98aa730797c6455f43623dc7d6` |

## Verified 2026 SP0 run

The same sealed tools `4369c35` and product binaries `951dec1` ran `set_spline_parts` on a pinned private SolidWorks 2026 SP0 (`34.0.0`) generation. One armed tray review approved change `c_01M9045KAJ4HSD4EGTVCJBCG3F`. The pending plan, approval, durable ledger, and full owner receipt agree on plan SHA-256 `e342e60c1af64f80fb9159b37b84abe6fa4c78c3db6172f8890efc5ecba0a2f7`. The owner receipt exactly matches the full result linked by the abbreviated durable ledger. The three approved Exact content digests match the SP5 baseline and rerun and the corresponding SP0 checkpoint manifests.

The product calculated an ordinary 165.189 s allowance for each worker phase from 8,449.2821 ms of originating capture. Preflight took 8.270 s (job `j_01M9045KB3ZKX34YTENWBDNDXT`) and act took 127.967 s (job `j_01M9045XAQFKV74GAA9VXYGGCJ`). Both finished within their allowance. The owner receipt reported `success` at `verified`, with three of three native saves verified.

| Member | Verified originating change | Rebased curves, checkpoint / saved reopen | Native bytes | Recorded native SHA-256 |
| --- | --- | --- | --- | --- |
| Layout | `c_01M9043C27H05WTKKGRE2VDER4` | 0 / 0 | 58,350 | `51409ce2d299e3a4640bafe0124e638e186bbaf48c72941320e86cf33d506d24` |
| Spur | `c_01M9043VC1DGD0G33S1RP06VB4` | 2 / 2 | 432,624 | `b92421ca4403c0e84bf7fb19c0e6ebd800a443160c32e5a49096e73f1f29f4fa` |
| Helical | `c_01M9044JEVNDMMXTAV52NM9DME` | 2 / 2 | 697,782 | `1efc03dc178e3b40e7e64a63fa3eafb01a42e332aa77c5c6a1aa92b309004823` |

The listing under `C:\SwAgentSpikes\e3saveseta06ee643090c45-output` matched the approved file names and recorded byte lengths. Each native digest agrees with the worker's native file evidence in the matched receipts. The checkpoint and reopened verification copies existed at their reported paths. Independent owner readbacks found the same three references and original stamps at the saved paths, clean in `Default`. Health reported no sketch edit, rollback, rebuild requirement, or document problems. Teardown exited zero, confirmed the private CAD slot was empty before and after, and recorded all owned processes gone with the input desktop still `Default`. The output directory also contained three hidden SolidWorks lock files. This run qualifies the three-part save set on SP0.

The SP0 archive is `C:\SwAgentBuild\spec10-save-set-run-4369c35339d7\e3saveseta06ee643090c45`.

| SP0 receipt | SHA-256 |
| --- | --- |
| `save-proofs/save-set-approval.json` | `7156989772c158ab475cc11d72007f1d5d3500a9e53995fda003abe0a70ce962` |
| `save-proofs/save-set-durable.json` | `877b62fc5f8bfcccd4946996e42b4cb7e492f8c4150e280b3aef763286823086` |
| `save-proofs/save-set-owner-receipt.json` | `fe726bc17f6f7506eb2c213a89943f8880ac0023e3a3ae83a89f9e7f123713d3` |
| `save-proofs/save-set-pending-plan.json` | `cd80bf1becdc2bc42b0c1d1f26862a8bcf96ba542c2e9eef5b877b458ab2ba6a` |
| `results/j_01M9045KAJ4HSD4EGTVCJBCG3F.json` under the private data root | `1fa1e0d4f5de109a6ad4c12f3205935519a9fa343e85171b276432c6d45957a3` |

## Boolean proof on the reopened 25-tooth spur

Both `set_spline_parts` runs built their Spur member from the same `pq.load_fixture("spur_involute")` and `job_for` path as standalone `set_symmetric_body`. The pinned Gear Generator input `tests/fixtures/jobs/m1/spur_involute.job.json` has SHA-256 `70c1c367ecbbb32b3e12618402923ac56315f0f4774d5a5819c6090534328d0d`. It specifies the involute spur recipe A with 25 teeth, 1.5 mm module, 10 mm bore and face width, and a 20° pressure angle. The fixture loader checks the job against its trace, and the job constructor changes only the request key. The archived Spur build receipts report recipe A and one body on each revision. The SP5 and SP0 submitted job hashes are `08825199a8a64fd7f7f0563c42aece1d4a0357d4a8e1149584e28e6f700d1018` and `84e31fdf8da1121d6eee88ac149f6ae84422f37efbe2481496e10cc62ee2e0ba`, respectively.

The second file row in each verified owner receipt contains these completed `reopenedPart.geometry` calls. These timings refer to the saved native part's reopened verification copy.

| Revision | Coincidence (ms) | Stored minus current (ms) | Current minus stored (ms) | Intersection (ms) |
| --- | --- | --- | --- | --- |
| 2024 SP5 | 69.4044 | 154.4490 | 123.7444 | 135.0548 |
| 2026 SP0 | 108.3662 | 126.6492 | 128.9530 | 133.6705 |

The committed `reopened_boolean_proof` predicate is true for both rows, and both files report `verified: true`. This covers the SPEC/10 `set_symmetric_body` scenario's saved-part Boolean proof inside a multi-file set on both revisions. The receipts do not record the coincidence transform, and the standalone single-member mode was not run.

## Partial publication on 2024 SP5

On SolidWorks `32.5.0`, the `set_partial_reported` fixture injected an equation edit in the third approved member at the start of its guarded save attempt. The real tray approval, pending plan, and owner result for `c_01M90566T0JN9Q5D9M64PNVQ0N` agreed on plan SHA-256 `46ca9a841e1bf2b9483a44be762d5c78ed464d20822a783ca66faef48a57e794`. The public result reported `partial` at `acting`, `requestedWriteCompleted: false`, and `stoppedAt.stage: beforeSaveAs` for `document:6b24cdf7c22f43f590b3001998874e6a`. The comparison named `U2 Acceptance Equation` and reported that the spline equation text differed. Layout and Spur were saved and verified. Equation was reported `not-saved` and the independent read found it open, dirty and untitled at the same document reference.

Cleanup `c_01M905C7VF18W6J1THQZEK3GNC` targeted that member's originating change `c_01M9055QK7GQ4W8WQGWKWHYNCM` and artifact `artifact:472b3e38e01c47f5b973c7234d29fb69`. It returned `preflight_failed` for a structural mismatch in sketch geometry and relations. Its durable stages were `queued`, `preflight`, and `done`. Before/after readbacks agreed on the inventory and all observed document fields. The fixture exited zero and confirmed the private CAD slot empty before and after, owned processes gone, and the input desktop still `Default`.

The original archive omitted the direct service response. Its public owner receipt exactly matches the durable ledger's linked full result. A stricter offline rejudge with runner `22446ac` passed on the archived inputs and explicitly records the missing direct service response. It rechecks the old run, with no additional live execution. The original archive is `C:\SwAgentBuild\spec10-save-set-run-4369c35339d7\e3saveset0606d542fe1949`.

| Receipt | SHA-256 |
| --- | --- |
| Original `save-proofs/save-set-owner-receipt.json` | `63757299f580b549cf0bcb174b52bd29a01879c48744797df16cb7fe83b0ba33` |
| Durable `changes/c_01M90566T0JN9Q5D9M64PNVQ0N.json` under the private data root | `6709d4494c1350e4524984210d975b4be2f14f43ebd139286c8377014f178aae` |
| Linked `results/j_01M90566T0JN9Q5D9M64PNVQ0N.json` under the private data root | `e2e6c5d0c9f3e0b6ac755cc645660ee6ab509a59005d8b36f7d78262c6017320` |
| `offline-replay-partial-e3saveset0606d542fe1949.json` under `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1` | `4741eb86894f0d9b64042d7a6e7d8ca8467eb65f534e834b0b0ecf933064c276` |

### Initial approved prepass attempt

The earlier SP5 `set_refuse_act` run `e3saveset4ff326c152ac4c` approved change `c_01M904PTJC5DSM5RTYGT8F52NN`. At `backup` the public receipt returned `set_refused` at the `prepass` boundary, named the second member and its changed spline equation text, flagged `actDispatched: false`, and reported all three files `not-saved`. The inherited runner expected `actDispatched: true` for every approved request and exited before checking cleanup. The initial run establishes the refusal. The stricter rerun below covers the follow-up cleanup.

### Verified approved prepass refusal and cleanup on 2024 SP5

The stricter runner `22446ac` completed `set_refuse_act` in `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1\e3saveset32df8ef55e194d`. Approval, pending plan, direct receipt, owner readback and terminal ledger agreed on change `c_01M905G1CASF6YCDYHZF90SQZA` and plan SHA-256 `ee27efdb632d8f931c8ae1236be9b155fcc0a2b3b54096f49190c6b104d746c2`. The direct receipt and owner readback were byte-identical. The result returned `set_refused` at `backup`, with `stoppedAt.stage: prepass` and `actDispatched: false`. It named document `document:476dd4ebea1949a4a60758732c947faf` and the changed equation text in `U2 Acceptance Equation`. All three file rows and the durable progress agreed on zero saves. The output folder was empty, and independent inventory found all three dirty and untitled before cleanup.

| Member | Cleanup change | Exact-origin disposition | Direct and replay receipt SHA-256 |
| --- | --- | --- | --- |
| Part1 | `c_01M905H38A3FC1ZQ1X58VMBQRV` | Closed and verified after its own tray approval | `acfe17bbe2ae1eab2f4af3d4afd10626373917c0e81c7a6cd81f8a5786cc062f` |
| Part2 | `c_01M905HFBVSVW634XB2514SM4E` | `preflight_failed` on changed sketch geometry and relations. No approval or act ran. | `007f16dc81b44ef16e51dccb94b5761d65ddfbda76934eff4f5e5386a5c88cf5` |
| Part3 | `c_01M905HH305XJD9GB55BJJTY0D` | Closed and verified after its own tray approval | `02925a0185fc09131366f1c4051e7a3554f557fcc56c88c21d82d01f361300e8` |

Both Close approvals matched their respective durable plans, and each direct cleanup response was byte-identical to its replay. The final inventory contained only Part2, with the same reference and stamp, dirty and untitled. Teardown exited zero, found the private CAD slot empty before and after, and confirmed its processes were gone with the input desktop still `Default`. The save-set direct and owner receipts each have SHA-256 `10cc7d0e96df178ceb3c2eaf1dd13c5bc927562d7f37186d620b3954a5e5f2b2`. The durable progress and terminal ledger digests are `5527997ba052e21746ba03c89dd9d7fccb95a810227a21a226c814567c04c56f` and `731e18c5243e6758d85ab8f00df346aeab37594fc2585cc5ec1caf178aa597f5`.

### Verified approved prepass refusal and cleanup on 2026 SP0

The `22446ac` runner completed `set_refuse_act` on SolidWorks `34.0.0` in `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1\e3savesetfd896c03f01048`. The approval, pending plan, byte-identical direct and owner receipts, durable progress and terminal ledger agreed on change `c_01M906R48W52D0PWS6PBFG8ZH9` and plan SHA-256 `7eff8dda272d2ec4f58bc82e78741a2d83f0aecb1a6080ca40bf6824a661cbf9`. The result returned `set_refused` at `backup`, with `stoppedAt.stage: prepass`, `actDispatched: false`, and `requestedWriteCompleted: false`. It identified Part2 (`document:34bcc74de978427ebb4ada4764d37349`) and the changed spline equation text in `U2 Acceptance Equation`. All three file rows reported `not-saved`, the output folder was empty, and all three documents were open, dirty, and untitled before cleanup.

| Member | Cleanup change | Exact-origin result | Direct and replay receipt SHA-256 |
| --- | --- | --- | --- |
| Part1 | `c_01M906RP4WBEBY5HNZHYH143DZ` | Closed and verified after its own tray approval | `511319e8991b090eaebf826fab9d8f9807fe0ad763b7c0e317338db90711f0eb` |
| Part2 | `c_01M906RX20D1GW1CY5QPC9F1XV` | `preflight_failed` on changed sketch geometry and relations. No approval or act ran. | `3e03aecb83fd83aedb36f13a706c67205c611be867d8646f90d80c5abf28dc49` |
| Part3 | `c_01M906RXYR2PVVQ1HCXPV34YKT` | Closed and verified after its own tray approval | `d65baca1f63115c0480c65b8adf995cf86593a68a0ab87799a1ccd0e2ee8c99f` |

Each cleanup response matched its replay, and the Close approvals matched the durable plans. The final inventory contained only Part2 with the same reference and stamp, dirty and untitled. Health showed no sketch edit, rollback, rebuild requirement, or document problems. Teardown exited zero with owned processes gone, the private CAD slot empty before and after, and the input desktop still `Default`. The save-set direct and owner receipts each have SHA-256 `2fe58149fb631b869bfcf4f4c19f629be7cff656a9cf2bc8b3b7d652ec928059`. The durable progress and terminal ledger digests are `ffe5bdf0e93e8ae5461b127695bd386428b078e09616462d45f463bfb6a72197` and `9703b458a1f92912eea0767cc3eb0d218eda72c579c106f35d169b32e5e0101b`.

## Partial publication on 2026 SP0

The `22446ac` runner completed `set_partial_reported` on SolidWorks `34.0.0` in `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1\e3saveset0404e7da82d442`. The approval, pending plan, public results, durable progress and terminal ledger agreed on change `c_01M90763AH4CVXN3X9BMRYDVB7` and plan SHA-256 `112c13c3acf9a8038c44616c06895f3da28c26359730dd08d00ac503f44e05cd`. The direct result and owner readback matched the full result linked by the durable ledger apart from queue receipt metadata. The result was `partial` at `acting`, stopping at `beforeSaveAs` for Part3 (`document:1f4ec273ba394af09d2005bc8e3708ca`) because the spline equation text in `U2 Acceptance Equation` differed.

Layout and Spur were saved and verified. The two output files matched the receipt lengths (57,897 and 431,774 bytes). Their recorded native SHA-256 values are `a06207e213f5d786e2bca16b0e55167f48ab9b06204f7860d4fb375ab409ba36` and `23b1ed4328f5a0276cea4309612646bf1fe313463407f2a5fb5f7bb59155a8a5`, respectively. The output directory also contained their two lock entries. Equation was reported `not-saved`, and its destination was absent.

Cleanup `c_01M9078G5EQV92R7Y736JM7EJM` targeted Part3's exact origin `c_01M9075VNT7JBTFPW696MGSX1S` and artifact `artifact:01be98baa91f4a259d484370e9107ca1`. It returned `preflight_failed` for a structural mismatch in sketch geometry and relations. Its ledger records `queued`, `preflight`, and `done`. Before/after readbacks agreed on the inventory and document fields. Layout and Spur remained clean at the saved paths, and Part3 remained open, dirty and untitled with the same reference and stamp. Health found no document problems. Teardown exited zero, left the private CAD slot empty with its owned processes gone, and preserved the `Default` input desktop.

| SP0 receipt | SHA-256 |
| --- | --- |
| `save-proofs/save-set-direct-receipt.json` | `d9cd783029889dddbb33d6b43a4b4c43f012c1ec0988f6ce944b3cea500c14e6` |
| `save-proofs/save-set-owner-receipt.json` | `7fc09b73a426bfdfac715ec038c47fd4186e7f8f113f6b56b5bb51102573e224` |
| `save-proofs/save-set-durable-progress.json` | `cca3b4577331e888a046dbb38b5714f72ad8e8422a1e39b7ff490623f246786d` |
| `save-proofs/save-set-terminal-ledger.json` | `5b92fe7c7057a31494638a47be9fe2a71a7f5ca7d198e89598263e7fb3a71220` |
| Linked `results/j_01M90763AH4CVXN3X9BMRYDVB7.json` under the private data root | `377aaa5be6063cc7b47dfa708d9601f39795b16684b0bb37e32a705435bce9bd` |
| `save-proofs/cleanup-3-changed-retained.json` and matching `cleanup-3-replay.json` | `a3f97201518eae13e111597fde4ebb295499a28bb6a6d738f4f8c2d3c287238b` |

## Installed-path preflight refusals

The spline cases and the first two-body attempt used runner `22446ac` and product binaries `951dec1`. The corrected two-body cases used `ba3153d` for both runner and product binaries. The seven runs exercised the ordinary `first-native-save-set` request across SolidWorks 2024 SP5 (`32.5.0`) and 2026 SP0 (`34.0.0`). Each direct `preflight_failed` receipt was byte-identical to its owner replay. Each durable ledger recorded `queued`, `preflight`, and `done`, with no approval. All receipts reported `actDispatched: false` and `requestedWriteCompleted: false`. All output directories were empty, and the private desktops tore down with exit zero, their owned processes gone, and the input desktop still `Default`.

| Revision | Fixture and member | Change | Observed reason | Run | `save-proofs/save-set-preflight-refusal.json` SHA-256 |
| --- | --- | --- | --- | --- | --- |
| 2024 SP5 | `set_refuse_two_bodies`, Part2 `document:2ee004898e514c1fa94ed8483250950c` | `c_01M907P4BD2HHB1Q0T66CCT6TH` | Found 2 solids, both visible, and 0 sheets. The baseline refused the native save but incorrectly attributed the one-solid prerequisite to open STEP export. | `e3savesetab50942ec50545` | `60082cd7e4f4dd0e0418c7d3da27240fe063d00f6f718cb6352cd4c11a67aa10` |
| 2024 SP5 | `set_refuse_style_spline`, Part2 `document:9d6ad500ba0445fcb70009e127c4faef` | `c_01M907ZGVFY4MXWEVY32S0NVN7` | `U2 Acceptance Style Spline` contains a 2D style spline whose definition cannot be verified as an Equation Driven Curve. | `e3saveset8fc32294760143` | `9cf0c64c70db47cef6cbc2b99163a3ed6cdb3af54ae43f80d3dbf5a12644d90e` |
| 2026 SP0 | `set_refuse_style_spline`, Part2 `document:0f7ac6be69bd4a4ebc46c6cf2769fdc1` | `c_01M908ACKXACVG5MWFB3EMXZ92` | `U2 Acceptance Style Spline` contains a 2D style spline whose definition cannot be verified as an Equation Driven Curve. | `e3saveset4ca5e072d19541` | `f359ef8e2f059fb25ad772a480036106d6156b71d7ea0ccf0396ae725603f0b3` |
| 2024 SP5 | `set_refuse_3d_spline`, Part2 `document:eef05e84f4e34cf4845e86b12208273b` | `c_01M908C55BR1YX091JZ9M06CRD` | `U2 Acceptance 3D Spline` contains a 3D spline segment whose live geometry cannot be verified. | `e3saveseta9864aa888fa4e` | `7c2e3143a08fc5137d6286155c29cc02ebc423bfee8446800590cfcacb7ad6d8` |
| 2026 SP0 | `set_refuse_3d_spline`, Part2 `document:d529e3be430e4ab68768ab8e968fcff1` | `c_01M908DVQJT0KZSE61GYNHARWC` | `U2 Acceptance 3D Spline` contains a 3D spline segment whose live geometry cannot be verified. | `e3saveset070c873c55634a` | `3cafa8cf634a62e06c89fb9c60ffe2e9f3fdfad4247bf8d1543b466b663812cb` |
| 2024 SP5 | `set_refuse_two_bodies`, Part2 `document:14688088398b4a3a944ea7092275632a` | `c_01M908H3WZ6GQ76631FNAAD0SG` | Native geometry proof requires one visible solid and no sheets. Found 2 solids, both visible, and 0 sheets. | `e3savesetcb2c639ae56344` | `f75ca9b277f9ad08aa24e174c6d907a7a2026b5f52be3211b4d28dd047f15150` |
| 2026 SP0 | `set_refuse_two_bodies`, Part2 `document:22a9b2898015423c89a41dc0d0124f9a` | `c_01M908JW6NQCGKXWX0RX23P3Z0` | Native geometry proof requires one visible solid and no sheets. Found 2 solids, both visible, and 0 sheets. | `e3savesete715859176d448` | `d89b4fabc2b471b8fa2159773a581ab4384c87574a9162c8ed33cab1c19b7bbc` |

The style and 3D spline archives and the first SP5 two-body archive are under `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1`. The two corrected runs are under `C:\SwAgentBuild\spec10-save-set-run-ba3153d19980`. The sole product change in `ba3153d` revised the diagnostic text in `LiveStepGeometry.cs`. The reruns confirmed that the two-solid fixture still refuses in preflight on both revisions and that the diagnostic now names the native geometry proof. Both revisions also refused the 2D style and 3D spline fixtures before approval.

## Approved prepass dimension and relation changes

In each qualifying case, the tray approved the set before a Debug fixture changed Part2. The public receipt and its byte-identical owner replay reported `set_refused` at `backup`, with `stoppedAt.stage: prepass` and `actDispatched: false`. The approval, pending plan, durable progress, and terminal ledger matched the public plan hash. All three destinations were `not-saved` and the output directory was empty.

| Revision and case | Affected Part2 | Save-set change | Observed difference | Run | Direct and owner receipt SHA-256 |
| --- | --- | --- | --- | --- | --- |
| 2024 SP5, `set_refuse_dimension` | `document:f18417d71033439ea300ae8717a18a2c` | `c_01M908ZV4CGP32TH5RNH9GWK93` | Dimension at position 0 differed by 0.002. Stamp 106 → 108. | `e3saveset75a404e5387d42` | `db31ef8810d098c3f65a64e436e46d3be8c8358a3efb2ffbac6b2b323f36af14` |
| 2026 SP0, `set_refuse_dimension` | `document:6fef0682c9b44d52b739966a9712a63c` | `c_01M90B50WYJ6HF70BWFZJ2Y962` | Dimension at position 0 differed by 0.002. Stamp 106 → 108. | `e3savesetc1c3dcbf542c41` | `b7af39584824197db22d14e4f0ee6a736dd785687257f97224d34eb05d818506` |
| 2024 SP5, `set_refuse_relation` | `document:9c518ce079514e1dbdc5453c78d4e9a5` | `c_01M90A1QBQYFJ3XGXZT2EMT63A` | Horizontal relation suppression differed in `U2 Acceptance Relation`. Stamp 104 → 106. | `e3savesetdfef30aae2f94e` | `150de78cb97d21a8ec7c87ba6dafb757d14f8d9e4b7b784faebe2ece33427b5e` |
| 2026 SP0, `set_refuse_relation` | `document:95eaccb14979425c916d840a0a570048` | `c_01M90A92KEQ0RYRNPPG2SG4302` | Horizontal relation suppression differed in `U2 Acceptance Relation`. Stamp 104 → 106. | `e3saveset1ddb9b0edd6443` | `8472dc5bf35f82f0a7cc64794b3814dfe3dd058e22a94d18cd2da2ccaa8634ec` |

For each qualifying run, separately approved exact-origin cleanups verified closure of untouched Parts 1 and 3. Part2's cleanup stopped at preflight because the live state had changed since origination. Each cleanup receipt matched its replay. Only Part2 remained, dirty and untitled under its original reference and with the post-edit stamp. Health found no document problems, and teardown exited zero with the private processes gone and the input desktop still `Default`.

| Case | Part1 closed | Part2 retained | Part3 closed |
| --- | --- | --- | --- |
| SP5 dimension | `c_01M90911ZAK6YQ4FRQ8NR5Y7TW` | `c_01M9091FE46ADM06RRAZ1R2SNN` | `c_01M9091FSC2CTJT59SYRTAFV2X` |
| SP0 dimension | `c_01M90B5HXM35313CYBZVP5BK0M` | `c_01M90B5RKW5DARXVPQBTBRKTWF` | `c_01M90B5RT76E05S7DZXTGSTZR3` |
| SP5 relation | `c_01M90A2XQ1N4R3DHGHEZ5WJQNF` | `c_01M90A3AQN33TY41CJJXC3SW15` | `c_01M90A3B37528CMT1MMQADDWNT` |
| SP0 relation | `c_01M90A9KEB3RG2R6MGA5B6ZB8V` | `c_01M90A9T3FWQFTDBYXYM0Y1EJF` | `c_01M90A9TASK5DEFK18MN3M33M6` |

The first SP5 relation attempt, `e3savesete5e8170c721b42`, stopped before publication. In change `c_01M9097MY2XPWMYT8SJ5G3BJ24` the public receipt identified Part2 (`document:ee73a7d623574fefaa61e6e632ac92dc`) and reported that the checkpoint needed a rebuild. The runner failed its expected structural-difference assertion before follow-up cleanup. The direct and owner receipts share SHA-256 `494804375d9189ba61f94135e9baec17af11f1f3d9c60eac6e8d123709a439cf`. This attempt and both qualifying dimension runs are under `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1`. The qualifying relation runs are under `C:\SwAgentBuild\spec10-save-set-run-ccadaa8a97b0`. The revised Debug fixture completes the relation edit, rebuilds, and verifies the horizontal relation is suppressed before allowing the prepass comparison to continue.

## Approved prepass title substitution

On both revisions, `set_refuse_substituted` used three independently identified, open, untitled native parts. The approved plan listed Part2 at the original reference and Part3 at a different reference. After approval, the Debug fixture changed the original title to `U2 Displaced Part2` and gave the existing Part3 the title `Part2`. The post-refusal inventory confirmed both titles under their respective original references, with stamps 104 and 144. This exercises title reuse by a different live document. The receipt specifically reports the approved member's title change under its original reference.

| Revision | Approved save set | Original now titled `U2 Displaced Part2` | Replacement title `Part2`, previously `Part3` | Run | Direct and owner receipt SHA-256 |
| --- | --- | --- | --- | --- | --- |
| 2024 SP5 | `c_01M90BAP9QYETD2MY569GNPZ7M` | `document:c64ff7bea0d84ec791a06e2ef06da8c8` | `document:bc7a4440e5334bd397b90dc9d16062e0` | `e3savesetd3ab9722d38448` | `9d108705dd64bfe4fa2b3fd3d06eb6bd5f453165da7375da0f8d4c2bc4c772ce` |
| 2026 SP0 | `c_01M90BK6CMQ82GTJNMX486TEQC` | `document:7869486c66194c249c4d917394875ee9` | `document:0b36b4c92f654b7cabbef075bbc21b38` | `e3saveseta68017c4605445` | `7a8128b8175b992b8ee79262e37fbd29e343d758820a4ed5bf64234c04f3c203` |

Both frozen `22446ac` runs are archived under `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1`. The direct and owner receipts were byte-identical, and their plan hashes matched the pending plan, tray approval, durable progress, and terminal ledger. Both returned `set_refused` at `backup`, with `stoppedAt.stage: prepass` on the displaced original, `actDispatched: false`, and `requestedWriteCompleted: false`. All three rows were `not-saved` and both output directories were empty. Only unchanged Part1 was separately approved for cleanup and verified closed (`c_01M90BBTZEZN017Y1NNNCGZB4Y` on SP5 and `c_01M90BKQ6GCMN9K4BF5YMDNJ2A` on SP0). Independent readbacks then found both title-changed parts still open, dirty, and untitled. Both private cohorts tore down with exit zero and the input desktop still `Default`.

## Initial 2024 SP5 run with ordinary compute budgets

The first integrated `set_spline_parts` attempt ran SW-Agent `951dec1` on SolidWorks 2024 SP5 (`32.5.0`), attached to the pinned private process generation. The service independently verified all three originations. The `first-native-save-set` preflight recorded one exact content digest per member and body counts of 0, 1, and 1. A single real tray review armed and approved the three ordered destinations with overwrite disabled. The pending plan, approval, and terminal worker result agree on change `c_01M902GDJHDR1W9GKGMV6PWCD1` and plan hash `b3fa2b5f4ea8bfde1263db5239661ca2c9101edfc672db793e64c937c33048ff`.

Each worker phase received the ordinary calculated allowance of 376.597 s. Preflight completed in 23.890 s (job `j_01M902GDK4JZXTZC5JA6048FMJ`). The fixture driver defaulted to 240 s for individual operations. The save set supplied its own 260 s service wait spanning preflight, approval, and act. It expired with the job still `acting`. The shim logged closed stdin on fixture exit. The act ended as `cancelled` after 238.529 s of worker time (job `j_01M902H6XXF7SH7FZ3HYFPPN5A`), inside its compute allowance. The durable outcome was `partial` at `acting`, with `actDispatched: true` and `requestedWriteCompleted: false`. The full result names Spur at `afterSaveAs`, where the recorded live content read did not finish verification. The input hold was released on cancellation.

| Member | Verified originating change | Checkpoint rebased curves | Native save disposition | Reopened native save rebased curves | Recorded native SHA-256 |
| --- | --- | --- | --- | --- | --- |
| Layout | `c_01M902D4YHWAGP27V9Q7D5XQKD` | 0 | Saved and verified, 55,731 bytes | 0 | `60ccf28ef3e9e9b8a77107a3e8b54561a8b2940509caa7eddc9553f7652ad3ec` |
| Spur | `c_01M902DGD4113V8K6V2V6XAC5P` | 2 | Saved before cancellation, 386,656 bytes, verification incomplete | 2 | `c36f8f0c0ec9d627ffbbd6dbe3111cc74f6ff26c01efeaed211a072eeca8c7fb` |
| Helical | `c_01M902EQ5CH64R0M24V7W92MRG` | 2 | No native save | — | — |

All three checkpoint manifests matched the approved live content digests. The respective checkpoint IDs were `checkpoint-dac0d18dfac2491db65b39274eda6652`, `checkpoint-021c9bc087854e7a808e8f5c75609c46`, and `checkpoint-2b8a2f96e70e422ab1167e0ea4bdc640`. The build reached one verified native save out of three and produced two native files. The terminal evidence came from the durable ledger and its full result path. The fixture never received the terminal owner response or ran its final live inventory and health assertions. Teardown recorded an empty private CAD slot before and after, owned processes gone, and the input desktop still `Default`.

The [fixture runner](../../tools/e3-gear-spline-save-set.py) now observes qualification preflight and act separately, each with a 600 s ceiling plus a 90 s observation margin, and follows the same approved job. That change is in the test runner and its [staging tool](../../tools/stage-e3-save-set.py). These waits leave the product's ordinary calculate-and-enforce budgets in place. The successful rerun above used a fresh cohort.

## Evidence

The initial archive is `C:\SwAgentBuild\spec10-save-set-run-951dec18c346\e3saveset4468da39609647`. The manifest and input hashes document the pinned build. The abbreviated ledger report points to the full result JSON in the private cohort's data root.

| Receipt | SHA-256 |
| --- | --- |
| `save-proofs/save-set-pending-plan.json` | `f8e39984e6360d3b56d7668855212a4d9f01a573ee42fee0f2244fa204834ca8` |
| `save-proofs/save-set-approval.json` | `de71fe8649640af679ee0bba06b0e1ad03761360d8aadbd73f4cc3bbe3ead968` |
| `save-proofs/save-set-durable-incomplete.json` | `9941842fdfb414b50263f0988b509d10255d452721e65717038545d5c43c4576` |
| `results/j_01M902GDJHDR1W9GKGMV6PWCD1.json` under the private data root | `61d1c31d983e4a2b533ca50d90a44bf77f18be7749a6d51df3eaa2fa64ac835c` |

## 2024 SP5 bevel pair reached the final verification deadline

The ordinary `set_bevel_pair` run on `32.5.0` used runner `22446ac` and product binaries `951dec1`. It approved one save set for the 20- and 35-tooth bevels, change `c_01M90BXPWJGDTK4TBFA2VWQS6X`. Its pending plan reported 41,933.9713 ms of originating capture. The budget formula gives 700,944 ms before the 600,000 ms ceiling. Preflight job `j_01M90BXPWZQRCKHTB1SX4HHKTH` completed in 46,328 ms on the bridge clock and 46,199 ms on the worker clock. The act job `j_01M90BZ5WPB70BNW54V3AJKHP3` reached its deadline at 600,255 ms on the bridge clock. The terminated worker returned no act duration.

| Native output | Saved and individually verified | Rebased curves, checkpoint / reopened | Native SHA-256 |
| --- | --- | --- | --- |
| `Bevel-20.sldprt` | Yes | 4 / 4 | `654345455921631f7174777e1eac9b218d69b3beff54edc1d7f72324b07c715b` |
| `Bevel-35.sldprt` | Yes | 4 / 4 | `594b604ef84d236f8cbccd8bba4d77daea2eeff38149627d3a4eaa2b032a6233` |

The script returned. The bridge terminated the worker during final verification and reported `partial`, `verify_incomplete`, and `requestedWriteCompleted: false`. The two durable member results establish individual saves. This run did not measure the time needed to finish final verification or qualify the complete set. The launcher exited 1, then verified that its private processes had exited, the CAD slot was empty, and the input desktop was still `Default`.

The archive is `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1\e3saveset3d8c8fba970547\save-proofs`. The owner receipt SHA-256 is `080da10a1837312bedb476c341186594dfa0f38b023e7ced51121da77390a565`. The terminal ledger SHA-256 is `9548933e3a91bb37f872f54c3ce8d09404f2fa2d92c426e766f9a88f2aeec3b9`.

## 2024 SP5 bevel pair saved and verified with integrity timings

The original `set_bevel_pair` fixture completed on `32.5.0` with both runner and binaries from `d05102dd468aa0d468c7d8504fc4c8a55dc4da47`. That commit instruments the existing save-set and session checks in `AgentWriteAct.SaveSet.cs` and `ClosedStepAct.cs`. The sealed Git source manifest SHA-256 is `3ee3ec9e638fa421ddad4544ad54c90af020b4a62e7ecf47f1f85985baec0cd9`. The worker binary SHA-256 is `4eb3661bdd565e17d341372dd5f2ff7cd36dd9de7c9a63fcb13e64b3bb17c356`.

One tray review approved change `c_01M91BFEV0M60WDTQ7SDSAJDH4`. Its plan hash `6ba04fd02b3a14196163a747b23cb45f11c6ad27b669be5f5b0e44e426a0044b` matched the pending plan, approval, public receipts, and terminal ledger. The direct and owner receipts agreed apart from queue metadata. Both recorded `success` at `verified`, including preserved bystanders and verified saved paths and live remaps.

The recorded originating capture cost was 40,780.0097 ms. The formula produced 682,481 ms before the ceiling set both ordinary worker phases to 600,000 ms. Preflight job `j_01M91BFEVFQQAZRAY06MPG0XHA` took 42,386 ms on the bridge clock and 42,246 ms on the worker clock. Act job `j_01M91BGT1K94WE672N1Q1Q45X9` took 569,735 ms and 569,643 ms respectively. On this run the act finished 30,265 ms below the ceiling on the bridge clock and 30,357 ms below it on the worker clock. The earlier deadline failure shows that this margin varied across the observed runs.

| Native output | Bytes | Rebased curves, checkpoint / reopened | Per-member timing entries | Verified native SHA-256 |
| --- | --- | --- | --- | --- |
| `Bevel-20.sldprt` | 458,619 | 4 / 4 | 91 | `096d61733f1c2ab26c8c531bde71a5bab66044c6f4eb957b06765c0f7933aeed` |
| `Bevel-35.sldprt` | 697,444 | 4 / 4 | 91 | `26ae89b252f6a583e6731c4af30e54b4a1aa56d766d385eeb64fcb8867c56cb2` |

The prepass took 277.088 s. It includes checkpoint capture and validation for both members. The two save-member scopes took 135.610 s and 136.663 s. Their largest measured stages were reopened-copy verification, at 71.363 s and 71.785 s. The native SaveAs calls took 0.354 s and 0.357 s. The timings below are nested within their enclosing scopes.

| Measured stage | Bevel-20 (s) | Bevel-35 (s) |
| --- | ---: | ---: |
| Capture checkpoint | 115.259 | 118.885 |
| Validate checkpoint | 21.572 | 21.274 |
| Compare before SaveAs | 21.798 | 22.084 |
| Verify reopened copy | 71.363 | 71.785 |
| Compare live state after SaveAs | 21.720 | 22.297 |
| Workspace integrity before resolving member / before save / after save | 6.456 / 6.505 / 6.344 | 6.380 / 6.243 / 6.441 |

The two final workspace integrity checks took 6.236 s and 6.427 s. The session captures accounted for 6.150 s and 6.353 s of those totals. The disk-observation and output-tree checks remained in the verified route. Independent readback matched the two original document references at their saved paths, clean in `Default`, with no health problems or rebuild requirement. The runner and launcher exited zero. Teardown found the CAD slot empty, the owned processes gone, and the input desktop still `Default`.

The successful archive is `C:\SwAgentBuild\spec10-bevel-timing-stage\e3saveset7f873792abbb4b`.

| Receipt | SHA-256 |
| --- | --- |
| `binary-and-tool-provenance.json` | `04d5f90f5e2d0ca184bd7ef69bc054a6133c0017b2a89529c304a19bc1cbb833` |
| `save-proofs/save-set-pending-plan.json` | `936f094c39635aab061295268e29eabe4e1e7074775ca1ae94eb0c780dd5e2b7` |
| `save-proofs/save-set-approval.json` | `50d1c21735700c7fe20a277735be5df0d1f5a6e618322c79a7ceecf1c6b8ac2c` |
| `save-proofs/save-set-direct-receipt.json` | `ef042584991c4c770c1314b06de6541cc6ddac4b595df92f373f8349bfa9ca9d` |
| `save-proofs/save-set-owner-receipt.json` | `70af66378049029a9e7e3a70d942ac6aecf0317f9e74e9f1297fdce67ffbbe22` |
| `save-proofs/save-set-terminal-ledger.json` | `423f045fb510cd8caca4a5833956905ef1d5fe7dedfff85f98058b317f5f733f` |
| `save-proofs/bevel-deadline-proof.json` | `71c7ba839d3c278010f486126ee976ca4dc8620dc7ba837c7fbb1ce32c475b2c` |
| `results/j_01M91BFEV0M60WDTQ7SDSAJDH4.json` under the private data root | `1e44437e50873e20eeaeb9d3219bb33d91ff8742b3a6054b5c618513e2fcb090` |
| `isolation.json` | `abce7de7ff7eeff9acfa1570f6783e5e7d451df95ed40989560a53bbc93af304` |

## 2026 SP0 bevel pair saved and verified

The original `set_bevel_pair` fixture on `34.0.0` completed change `c_01M91AGAD4DFXBXXH6JBCA2M9T` at `verified`. The measured capture cost of 15,774.3109 ms produced an ordinary allowance of 282,389 ms for each phase. Preflight and act took 16,691 ms and 212,158 ms respectively on the bridge execution clock. The worker measured 16,604 ms and 212,125 ms. The 600,000 ms ceiling remained in effect.

| Native file | Saved and verified | Rebased curves, checkpoint / reopened | Per-member stage timings | Recorded native SHA-256 |
| --- | --- | --- | --- | --- |
| `Bevel-20.sldprt` | Yes | 4 / 4 | 54 | `585fcac777ee0259ba5c9f0c5cd48daf3128d73dd08ad510ade77abdd4f940e4` |
| `Bevel-35.sldprt` | Yes | 4 / 4 | 54 | `cacb36703afa0562987315bf44b56d74d6672f1fd004ab5e8b94adbe48d38b36` |

The archived result is `C:\SwAgentBuild\spec10-save-set-run-22446acbd8d1\e3saveset55fae30edc114e\save-proofs`. The owner receipt SHA-256 is `507a4c95059b809c0d72d2be14922d84c719eab9a048921c024343c9c0bac44b`. The terminal ledger SHA-256 is `c8f6d0cd08d54c3c38a93e2e90f3d9ead53851c5e75ab3fdf838a12bec842d72`. The full fixture passed and the private session retired cleanly.

## 2024 SP5 Release input between save-set members

The sealed Debug candidate `89fcd5a47886db96c14292e30e3a7a995a168643` passed `set_release_input` on private SolidWorks `32.5.0`. The launcher verified seal `47fcbbb621d9bf10cc134a07c8e006697966de357e36b457c3d0b0d2d12133ca` against the copied cohort binaries before launching. The archive is `C:\SwAgentBuild\spec10-release-control-stage-20261204\e3saveset1dd9f31990b545`.

One WPF **Save** approval bound change `c_01M91GFXS77VMGATFFDPSSKVQB` to all three ordered destinations and plan SHA-256 `a74c2fd0c157bb4fd2335827c64dd1d9fe5da3e944aef15af37f29a39b8fe9c7`. The authenticated Debug driver invoked the WPF **Release input** control at 21:52:06.044 UTC on the notification for act job `j_01M91GGG9GZ3GZVM7R52E2KF6G`. The bridge logged `off release-input` for that job at 21:52:06.050 UTC, and the public receipt's `inputHoldOff` finding reported release from the tray. The before and after attachment proofs were byte-identical. Both identify bridge PID 57400, SolidWorks PID 71836, and worker PID 59576 in generation `SwAgent-worker-61de13f0a2c846978532b890f848f9bb`.

The direct service result, authenticated owner `sw_change` readback, and the full result linked by the terminal ledger agree on the result body. The owner readback adds the queue receipt. The save set reported `partial` at `acting`, with `actDispatched: true`, `requestedWriteCompleted: false`, `stopReason: input-released`, and error `query_failed`. The stop was at `beforeSaveAs` for the third source, `document:691697bbb8f34e83a6d56dd9d1a013d5`. The durable change ended after `queued → preflight → confirming → backup → acting → done`.

| Approved destination | Disposition | Recorded native SHA-256 |
| --- | --- | --- |
| `Layout.sldprt` | Saved and verified by reopen | `20ce7cb8181f2338913b5b3d0e2b11c7afbbcf4ca417e0d05af62605f415245e` |
| `Spur.sldprt` | Saved and verified by reopen | `c2dc26ff338fddc5ac0968867c2de7389e3c3813b119d491e3244bcec9b6b567` |
| `Retained.sldprt` | `not-saved`, destination absent | |

The owner found the third source still dirty and untitled as `Part3`. A separate WPF **Close** approval authorized cleanup `c_01M91GP5P2A8XFKC3NYP4RR62J` for artifact `artifact:1651b6aeeb5d4b4f94f7535cac9d6f43` from creation change `c_01M91GFCD3AMJHVAGR5Z66E86C`. Cleanup returned `closed` at `verified` and retained the checked native recovery copy `checkpoint-90e10b6a56c443e2b823a587ae5ee60e` with SHA-256 `5acaa4b74d6a2f8883c4c9631cc2bdd0eff472ea30dbcf4010e19a8a1557c856`. The cleanup receipt and its owner replay were byte-identical. The final inventory and health read found only Layout and Spur, both clean in Default and without rebuild issues. The launcher exited zero, recorded all cohort processes gone and the private CAD slot empty, and recorded the input desktop as `Default` before and after.

| Evidence | SHA-256 |
| --- | --- |
| `pre-launch-frozen-verification.json` | `a70f3928e0f2f813658bf9df24c0fef87d9e4a1aac5f5dff3c64feef0d5653d5` |
| `save-proofs/save-set-pending-plan.json` | `786402d832d136a5d044b878c1004b1566a4b08c0a4ce2ffeb2da72e65808d31` |
| `save-proofs/save-set-approval.json` | `1b0c9ab569a884464f9255f80c0c2e966702370b98de93d9782f572c8140fc38` |
| `save-proofs/save-set-control-Release.json` | `4150b439087e3898a09d20710c65dbb0b53c27ea57e180f234fe063283beb2b8` |
| `save-proofs/save-set-initial-attachment.json` and `save-set-release-attachment.json` | `933cb020c74a5b27e27f6b13c020f2b35a9db227275dccc230c492d4f195688c` |
| `save-proofs/save-set-direct-receipt.json` | `1e1d4ca263bd87766c0148a4726593a1be319e1ffd4bc680669321a50f9f77f5` |
| `save-proofs/save-set-owner-receipt.json` | `098ab0fe72b69362fb18875a9942b5f5981025b04f9a0499042c6ad4efe7a1d1` |
| `save-proofs/save-set-terminal-ledger.json` | `99d5e9ff4fc289f39b10155fcac08d5591d2f961ef99347d14179fdaca53e742` |
| `results/j_01M91GFXS77VMGATFFDPSSKVQB.json` under the private data root | `1921e4f25551d456f469ef2fc6d46311543aebf2727396f3a917744f4b08a51d` |
| `logs/bridge-2026-12-04.log` under the private data root | `f7a1a99fc5ff9f5134df02f1f4f23ed07a892568bfc7fbe9085ad80dfa42917f` |
| `save-proofs/save-set-inventory.json` | `5d4b8569d42dcff04ed3c3e1ff6b898ca6c0c6da4970cefcc91b13a16f341367` |
| `save-proofs/cleanup-3-approval.json` | `b7630596a5510cecc812656947713042367b5afba6246b337bf4bb41e7a6aced` |
| `save-proofs/cleanup-3-origin-receipt.json` | `6f9f746d24e24d1c78d1cf3fb786548af6eb85486b667069d085d139422792f2` |
| `save-proofs/cleanup-3-receipt.json` and `cleanup-3-replay.json` | `3a70ec06440aba90e62f426817ebae95c1833afa11dc9ec8fbc42fe04f488838` |
| `save-proofs/cleanup-3-terminal-ledger.json` | `1629e51242be464cc25d7a02f7ef8d38a68a608030eb0f262bd741317fb2b71f` |
| `save-proofs/save-set-post-cleanup-inventory.json` | `3052a952bd9784f1db6d1e549a745c42ee4b609dcaf6f69440e4068fe7514214` |
| `isolation.json` | `b1bf3c80faaef1d7b75569ef7108a05121f23463efcd3954be96fd563ee4040a` |

The earlier `79fba7c` SP5 run in `C:\SwAgentBuild\spec10-set-control-stage-20261204\e3saveset9fb8c3d4e72f4a` failed the Release scenario. The worker's Debug fixture kept a delete-share-only handle open across the rename to `.entered`, so the tray's read of the armed marker failed during the pause. The actual WPF action could not be verified. The bridge cancelled act job `j_01M91CFG0CV1NRNQZYSEHQXD43` when it quit, and change `c_01M91CF0RBJPS89G41M2JYSM99` recorded a partial save with `stopReason: cancelled`. The archive preserves `operator-durable-progress.json` (SHA-256 `6e32825456cffa7280956429aaf849c831ef6b567c67578f1293a0837c44cc1b`) and `operator-durable-ledger.json` (SHA-256 `f7a674635467cc14370549179e2a452a1efd75509c8cc278eb201e0718097e0b`).

## 2024 SP5 Force stop between save-set members

The same sealed Debug candidate `89fcd5a` passed `set_worker_killed` in a fresh private SolidWorks `32.5.0` cohort. One WPF **Save** approval bound change `c_01M91HF7ZDNZ0Z6MBW9B0HWBH0` and plan SHA-256 `3c267d60680ab30b4990663047abda860313aa6048e5baae897cdc70fb97a48f`. The authenticated driver invoked **Stop now** on the WPF hold notification, **Force stop** on the ensuing **Stopping…** notification, and **Force stop** in the WPF confirmation warning about lost worker ownership records. All three controls named act job `j_01M91HFQFKV7Z0CVSQC6JZ23GE` and original worker PID 68572. The bridge logged `off cancelled` after **Stop now** and accepted both subsequent Force actions.

The direct service result, authenticated owner readback and terminal ledger's linked full result agree on the result body. The owner queue receipt reports a successful preflight and a cancelled act. The result was `partial` at `acting`, with `actDispatched: true`, `requestedWriteCompleted: false`, `stopReason: cancelled`, `workerTerminated: true`, and `solidWorksExited: false`. Layout and Spur were `saved` and verified. `Retained.sldprt` was `not-saved`, with the stop recorded at `beforeSaveAs` for `document:8e8658ddee6d4109861bcd8d8ff62d7f`. The receipt recorded loss of ownership proof for `artifact:b47c3389b3d3480d944e1673a5fbf47f` from creation `c_01M91HEPVYYWA0NG4RTKX5DHG4`, with `lastVerifiedOpen: true`, `open-state-unconfirmed` and `left-to-user` at reconciliation.

Process proof recorded the original worker's exit and attachment by replacement PID 71184 with a new worker generation. Bridge PID 83984 and the SolidWorks generation, PID 54564 with the same start time, survived the stop. The replacement observed visible, dirty, untitled `Part3` under new reference `document:38b8d00d00ae42d59478fe6022937be3`. Its observed solid and sheet counts, volume, bounds, and feature count matched the pre-stop sample. The original ownership claim remained unverified. First-save probe `c_01M91HMTT4VXQPYD34RYX0ZTYC` and cleanup probe `c_01M91HMV81THJ6P3FT7HBF88W1` both refused on ownership grounds at preflight with `actDispatched: false`. The launcher exited zero after retiring the private cohort and recorded the CAD slot empty, all cohort processes gone, and the input desktop still `Default`.

The archive is `C:\SwAgentBuild\spec10-release-control-stage-20261204\e3saveset1bc6211de14943`.

| Evidence | SHA-256 |
| --- | --- |
| `save-proofs/save-set-approval.json` | `df422586806cf4b3cf24ec847fe1acbb9c49b544ac33d485a3027f0768164b53` |
| `save-proofs/save-set-control-Stop.json` | `203a569e43a401ace16461b0c745693968207710afc4d1871feae2b6e0fa1bfe` |
| `save-proofs/save-set-control-ForceNotification.json` | `a349685e00a7a0e628ab02e51199a9920f4993a21d3e80136a1a73d44f64a0a0` |
| `save-proofs/save-set-control-ConfirmForce.json` | `e11a058d28c39c3f78c2d4c7addcdd39dd8650e9806a169e79dea0fcba441071` |
| `save-proofs/save-set-direct-receipt.json` | `348bd8a4706aa37e00907935b5f61815da76eaf3688e184e275044d1c91bc9a1` |
| `save-proofs/save-set-owner-receipt.json` | `63923472348acbdeebb4e6e49272518e141ef74eeb80f0cebd088ede6519f147` |
| `save-proofs/save-set-terminal-ledger.json` | `60d6d987021f5d33ca2720b64c2dd460285342343bc6c27f0fdb35a720ac5cca` |
| `results/j_01M91HF7ZDNZ0Z6MBW9B0HWBH0.json` under the private data root | `996e9a1e1dfdfc35390287580aa4b850b17fde23310fbe4f77c4fd03ef3c9a40` |
| `logs/bridge-2026-12-04.log` under the private data root | `065ad940b366ad9235f85f397cc33e31a30f4fd1301d7a17344f2fb75ce32408` |
| `save-proofs/save-set-worker-process-proof.json` | `7b478c22ed8a5be8b1d2b681f5fb2fdde046a91351ef6c054f744f8e274bee63` |
| `save-proofs/save-set-initial-attachment.json` | `180358fb06cdaec6e507a70ee895fdd7190f5e1890b8f78227c0802aad5cf4ae` |
| `save-proofs/save-set-replacement-attachment.json` | `824d7f99e8186fc73bfcbe57eb5462a41a247c220439492b41d42844eebf7a30` |
| `save-proofs/save-set-worker-geometry-before.json` | `c6eaab72095c897bf9f115f7709b3071ce4d6a4ac3c3d94ecfa5941a0840f6d0` |
| `save-proofs/save-set-worker-geometry-after.json` | `595c0afaa15ce066ee70a0fc3af8e9a18c594ba6c204d7563ca49434d4a88e2b` |
| `save-proofs/save-set-worker-loss-readback.json` | `4d28a91b2bfd8590cc87be54a17bc03acbfddfe713c60eceecc3af7bfe878d7b` |
| `isolation.json` | `43c9567c80e5c0a4ae740ae874974758b963e8bc300ad8c28e92c77e802854cf` |

## 2024 SP5 save-set review declined and expired

Two fresh `32.5.0` private cohorts using sealed candidate `89fcd5a` reached the real WPF save-set review for one untitled Layout part. In the decline case, the authenticated Debug command verified the exact instance, change, nonce, plan, action and destination before closing the armed WPF review. In the expiry case the fixture left the review unanswered. The durable ledger recorded `confirming` at 22:23:17.6817493 UTC and `done` at 22:33:17.6990872 UTC, an observed 600.017 s for the configured 600 s review.

| Case | Change and successful preflight job | Public `not_confirmed` reason | Plan SHA-256 |
| --- | --- | --- | --- |
| `set_preflight_decline` | `c_01M91JDRJGTT0XJCJXRM7FPTDE`, `j_01M91JDRK1FJQRGF2PBP0ZHB7J` | The agent-directed write was declined. | `7f9620c9d3c07f123d2edf1b25ff50decc184700120ca58b3ba3538b9e49705d` |
| `set_preflight_expiry` | `c_01M91JF3FFKFBK3AZRND2287QF`, `j_01M91JF3FZEWSJTA5YETR90GDC` | The agent-directed write confirmation expired. | `c449968ef9340578c129576e7eb27774b2e07ec056fbe3fd45f46e3ec3ead2e5` |

Within each run, the direct service receipt and authenticated owner `sw_change` readback were byte-identical. The terminal ledger matched the result body and recorded `queued → preflight → confirming → done`. Each queue contained only its dispatched, successful preflight job. Both public receipts reported `failed` at `confirming`, with `actDispatched: false` and `requestedWriteCompleted: false`.

During each review, the sealed driver required the change's private `save-set-preflight/<change>/part-content.json` to exist and matched the stored content digest to the pending plan. Both plans recorded zero bodies and content SHA-256 `c14467d7ec72d157153e08cbe86f68116858453e1b5b363f81513af0e3f0d1ac`. Before teardown, the driver required the entire change-specific private preflight directory to be gone and the output directory to be empty. Both runs passed this check. The archived state still has neither preflight directory nor a change backup directory, and both output directories are empty. Public document readback matched each plan's original document reference, visibility, type, configuration, and stamp 121. The only open document in each cohort was the dirty, visible, untitled `Part1`. The launcher then retired the private cohorts and reported exit zero, all owned processes gone, a vacant CAD slot and input desktop `Default`. The fixture did not request an artifact close.

The archives are `e3savesetdd4fcb91a0864b` (decline) and `e3savesetdac7f052e25b48` (expiry) under `C:\SwAgentBuild\spec10-release-control-stage-20261204`.

| Evidence | Decline SHA-256 | Expiry SHA-256 |
| --- | --- | --- |
| `pre-launch-frozen-verification.json` | `62d1f68709993ab5b9abfdcdf627f9e604492eebe16bc1e6c51b90bcff9d01ce` | `19d43cf7fc8e68e4b7da65b20fb032c7984fd893f73c836f1f01669ae862f398` |
| `save-proofs/save-set-pending-plan.json` | `34c0169479466fd4a5dca616b0cb8895468c5b72a8b8300b1317d491de6e38ab` | `104a0306f45aa8cd2d63ecbe117a0f0c455a159479416dbdf21c93fc03cdb07a` |
| `save-proofs/save-set-decline.json` | `5f88bc71e6ab1040250f97ec16af8d1cda79ca42f8ebfcbb950a6bb9e06e3b55` | |
| `save-proofs/save-set-direct-receipt.json` and `save-set-owner-receipt.json` | `38c0ffae0d9b45f8e1dc54df69869196fee6e5780a9184dcfd0a4ae5da3d451f` | `01d8d931bba6207343911439ec5d99257a43b937f5b7983fc1542d5d779bfd6d` |
| `save-proofs/save-set-terminal-ledger.json` | `40f6b2da1b53623bfc2d031ffd8284b7d42e7e012122c030b3b1013fc18e77b7` | `278912c60d9eb40d1132ef7cfed93d074ddf8abfe6de60317bab5f1dd80b39a5` |
| `save-proofs/save-set-inventory.json` | `458e8dfef1ed5448668817e74909c60d10f8eac3d9251d4c5d0417fbced44bb6` | `f667482a2fc4ce7952d3be8791582df69b4b583ca5dc78f8495494cb1e66655e` |
| `save-proofs/summary.json` | `ba2ce26dc212fb63a689934480d7d80e4191e7017206144c27a059399fa4eb1c` | `6783ec433df456b87aa66ebfe2bda53f0fc2d953d1dcf4ca0c4b47a675c3ee99` |
| `logs/bridge-2026-12-04.log` under the private data root | `76f1acab6a7c4f95d4104cfd62b345466c9e6b0d6be02b9f6fa866f5a36224e3` | `9654ef98df3c476432f31a6790ffbc1696d2368d4aecdffbfeae8bc947247a74` |
| `isolation.json` | `360d819c2914fafbabb4df758383ad5af95ede114ee3b2cc46fc6acb58af3735` | `9836dafc6f9ff2661d53bdcb18720b1b2e28c3e53890eb12e525aafe17d8eef9` |
