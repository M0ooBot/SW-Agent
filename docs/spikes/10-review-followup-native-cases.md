# SPEC/10 review follow-up native cases

## Assembly-only save on SOLIDWORKS 2024 SP5

The ordinary, uninstrumented `set_assembly_only` fixture ran on 32.5.0
with Debug build `f617a99c316580d3d18a2df65d69e3d9d5c037dc`. The
build-manifest SHA-256 is
`8147f4901fc7baa5a2ab9e6a22662d60f6761b4832a10b213fc8cbe106577d46`.
The run archive is
`C:\SwAgentBuild\spec10-reviewed-native-f617a99\e3saveset447885e0de304c`.

The first approved save, `c_01M92WVNNS3M1CG6DKNK0C7D0B`, saved and
verified Layout and Spur. The public creation change
`c_01M92WZJH66PXSHJ1BTT762C7S` verified an isolated, dirty, untitled
assembly with these saved inputs. A separate tray approval authorized
only the assembly save, `c_01M92WZXMF1Z6ST1ZJF3CCDQCD`. The direct
response and owner readback agree apart from queue metadata. They
report `success` at `verified` for one member, `Gearbox.sldasm`, and
the durable ledger records `done`. The assembly retained its exact live
document reference. The product verified its checkpoint and reopened
native copy. The source-session verification used the already loaded
parts. Worker preflight and act took 1.791 s and 26.506 s, respectively.

The fixture result is **partial evidence**. After the verified product
save, the fixture's live inventory readback differed from the expected
remaining fixtures and stopped before dispatching the independent
reopen. The fixture wrote no independent reopen receipt. The launcher
exited 1, then confirmed its private processes were gone, the CAD slot
was empty and the input desktop was still `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/part-save/save-set-owner-receipt.json` | `66bc37f228c0790614064538cda7bc04c698190dbb6b95cc74569232b0ed9943` |
| `save-proofs/assembly-creation.json` | `ef1454731e13bc5158b1dbec0c2ff7f7155696fe9234f9fed620e77572933bad` |
| `save-proofs/save-set-approval.json` | `2e259366495cff4e3070a8130e28d549fd1e191aecb490e32c23d1565ce82884` |
| `save-proofs/save-set-direct-receipt.json` | `3d37454f97d5442b8a00de2de0677de8217655bbbf24eb2997330c429a1a718d` |
| `save-proofs/save-set-owner-receipt.json` | `4340e4629fa2283570c1b155588755a6dc269670e35508d06000a0b929491331` |
| `save-proofs/save-set-terminal-ledger.json` | `f95f24be95d00d9be375dd3e3d7dcfe3ac47c0685180dcef4dfaa13c4ec95a90` |
| `save-proofs/owned-checkpoint-1.json` | `af6024257d1e8f70b34bfbc468006ae1f60baf683d4db22a1186bde7e78057b5` |
| `save-proofs/summary.json` | `0a50aa11019a0f6f7346eb1b5dc124bfb1c7cc7c864867a8622a7d99bd725610` |
| `isolation.json` | `9097c8b83b0d5d4a9747ec97226d3de7f04688e178008ff05c6d8cff4b9ec48c` |

## F3 assembly-only save and independent reopen on SOLIDWORKS 2024 SP5

The ordinary `set_assembly_only` rerun passed on 32.5.0 with sealed
Debug build `464af19fd5726cadec7b316b44a8e26bf8b5bbd7`. The archive is
`C:\SwAgentBuild\spec10-verified-members-native-464af19\e3savesete09fa64e559748`.

The approved input save `c_01M92Z5CG69JJ6Z41VN50DSNZS` verified both
Layout and Spur. Public creation change `c_01M92Z9BGCF9V8D7P81XHYPXDZ`
then verified their untitled assembly. A separate tray approval bound the
one-member save `c_01M92Z9PN36R55AABA7HFRKH7S` to `Gearbox.sldasm`.
The direct response and owner readback agreed apart from queue metadata,
and the terminal ledger recorded success. The saved assembly kept the
exact live document reference recorded in creation and in its verified
checkpoint.

Independent reopen job `j_01M92ZAN7W78BW8KVYM1ZNG99C` started with an
empty native inventory. The reopened assembly SHA-256 matched the
original save receipt
(`9A7A2DDDA0CA0885DA13EF4233B771E3D37455816993FE6EB282DEDE91B4EE76`).
The resolved Layout and Spur paths and each child SHA-256 matched the
input save receipt. The final inventory and health queries returned
zero documents. The launcher exited 0 and confirmed its private
processes had retired, the CAD slot was empty and the input desktop
remained `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/part-save/save-set-owner-receipt.json` | `a0b62865ea6fbf74b8703907072a0256e2ca83fa2b228c7a8b9610a6d832a0a7` |
| `save-proofs/assembly-creation.json` | `c46e73b6c9a6962310f81f0288bb707b7a317c771510e3007d30b536e29bf6fa` |
| `save-proofs/save-set-approval.json` | `463b52e680e5510b2da92082d833591e3637af02916783a48c328baf342e5f58` |
| `save-proofs/save-set-owner-receipt.json` | `3d878b89985053570850379a9f3845b1681b8177fc44b4704772aa4890ea4ad5` |
| `save-proofs/save-set-terminal-ledger.json` | `8dbaf9672fcf80b677bc5b9734202e49b1039c5c3f852e0d2eed6d7a83287b46` |
| `save-proofs/owned-checkpoint-1.json` | `94c416c3f569bbae1e1254ecdb24509274fdd627cc1d117ada209193d06c9d20` |
| `save-proofs/assembly-independent-native-reopen.json` | `9f3e8bec2c2d1d9c8a17ce9cf567a73e185cfc159b1efd1f026cd082661d22b4` |
| `save-proofs/summary.json` | `79ff88a4c846179f0be7a5efb879743d40ff5208d99d63024a07eb8f5c0610ae` |
| `isolation.json` | `8e527128225dac0219162f63cc91a5b52e83b0276be21a0a19a27cb674667d41` |

## R2 live edit and retained gear on SOLIDWORKS 2024 SP5

The ordinary `set_refuse_act` fixture passed on 32.5.0 with the same
`f617a99` Debug build. Its archive is
`C:\SwAgentBuild\spec10-reviewed-native-f617a99\e3savesetc6987a15e8e24d`.

The native Gear Generator plan built a 25-tooth spur. Public reads
before the approved save and after cleanup found the same one-body
gear, exact live document reference, and sketch `U2 Acceptance Equation`,
feature ID 66, segment ID `[1, 2]`. The retained sketch's X expression
changed from `10*t` to `t*10`. The Y expression, range, and other
captured fields matched. The retained document was visible, dirty and
untitled, and was the only document left open after cleanup.

Save-set change `c_01M92X6DBZK5JMPW5Y043MD93K` stopped in the backup
prepass at the changed member. The direct and owner receipts matched.
The durable ledger ended at `done` with outcome `failed` and the
receipt recorded `actDispatched: false` and
`requestedWriteCompleted: false`. All three destinations were marked
`not-saved` in both the public result and durable progress. The
unchanged first member's verified recovery checkpoint was retained.

Cleanup changes `c_01M92X7N4YRBN7EKJB7CERAW74` and
`c_01M92X86C0GV7G1TAKJ41EN38F` independently verified closure of the
unchanged Part1 and Part3. Cleanup change `c_01M92X7ZAH30QTCPQZP8JYV1Z8`
refused Part2 at preflight, named the sketch and reported that its
equation text differed. The public result told the operator that the
part “was left open for you to save or close.” All three cleanup
responses matched their owner replays and terminal ledgers. The
launcher exited 0 and confirmed scoped retirement, an empty CAD slot
and the input desktop still on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/retained-gear-native-plan.json` | `6f9910b0a84e04a8425820f491ac1087132e2762ed8a26de328a6ce9eb60d49c` |
| `save-proofs/retained-gear-before.json` | `3cfeaf731e4e5d7d89bcff071de67db85aa0891659019e9caedd55d0b6a72910` |
| `save-proofs/retained-gear-after.json` | `9934cc618f0b9d3f1165b87e88679cf4f067dda185bbd40bdf4ac882a9339157` |
| `save-proofs/save-set-owner-receipt.json` | `734194c053d42284e4aa4a9be55f333dea78f7fe6a509c5c98d86c4e1f7a0ccc` |
| `save-proofs/save-set-terminal-ledger.json` | `27a73fda0baf117ae9ccb4bd0b509a431c8e5dee4b5a753077a5d0a5734f4c10` |
| `save-proofs/save-set-durable-progress.json` | `3cc6a72abb607911055a1ad668548c2f0796301466bb48c1c359d5021664981c` |
| `save-proofs/cleanup-1-receipt.json` | `177ad5829460869de9adb6177becb5c06b3e850b758940dc39cd697a1f49763e` |
| `save-proofs/cleanup-2-changed-retained.json` | `5ecc4fe4d1d748d11b517eb4fe321a4dbe0d9e44d98ed699356b2640cfb05e61` |
| `save-proofs/cleanup-3-receipt.json` | `dcaac73d271d68a6569fb44fc9b919848f5ffd2d2a8c6aefb535ad7789f96efb` |
| `save-proofs/save-set-post-cleanup-inventory.json` | `f651c3ab5194f041d3b3b43d3189b1d9f9af54c65e7cd77314a9022c720db3f7` |
| `isolation.json` | `6e4e012e2efaca202cc952731ed4dfaa522e61664f59063b96385cbb31efface` |

## F3 cooperative Stop on SOLIDWORKS 2024 SP5

Cohort `e3saveset35382b0adb4e4e` passed on sealed Debug build
`464af19fd5726cadec7b316b44a8e26bf8b5bbd7` under ordinary deadlines.
The archive is under `C:\SwAgentBuild\spec10-verified-members-native-464af19`.

The WPF input-hold notification recorded Stop for approved change
`c_01M92ZQXZXQ81YJ105VGK312WJ` with 186 s shown remaining in the guard.
The act job returned `cancelled` and the ledger reached `done` 0.049 s
after invocation. The terminal interruption field was empty and the exact
bridge, CAD and worker process identities matched before Stop, after
Stop and after cleanup. This was a cooperative stop. The direct and
owner receipts agreed on `partial`; Layout and Spur had verified native
saves and the third member stopped before `SaveAs`.

A subsequent normal approved cleanup,
`c_01M92ZWBZA1Y79X4W5D36HX42F`, closed the exact retained untitled
Part3 and verified closure. Both saved parts remained healthy in the
final live inventory. The launcher exited 0 and scoped retirement
left the CAD slot empty and the input desktop on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-control-Stop.json` | `e1d5e43a6c6a884b6279715ebd61ae17e622bf02e1fb6a3e8089deeddb78b305` |
| `save-proofs/save-set-owner-receipt.json` | `c07836a3a13781afe328f8589c271769cda8bf205935b54e0550c6eea4190868` |
| `save-proofs/save-set-terminal-ledger.json` | `72a93e6b848c8bfb8c55f8e0fe0b5959c712a86ac3878ce883c27e35a1266a43` |
| `save-proofs/save-set-post-stop-cleanup-attachment.json` | `7fec22f198a193bbe7066f7cc48aeaa861f7d7e827cd135caaa3bf1c98ca47df` |
| `save-proofs/cleanup-3-receipt.json` | `3f56e4571afdc8c5d12cefc9f64efc5fd39c98926edb81aa717d3388edbcef0e` |
| `isolation.json` | `f33e082d5c03407dad63933c9df9c9adcf1193c08484eee98b11a6f6d7a103c2` |

## F3 standalone symmetric body on SOLIDWORKS 2024 SP5

Cohort `e3savesetae01b03d490b42` passed under ordinary deadlines on the
same `464af19` build and archive root. Approved change
`c_01M92ZYHV659ZP8C7S226CHWC8` saved one `Symmetric-25.sldprt` and
verified the exact live remap and native reopen. The native coincidence
result was `OtherTransform`. Its finite transform, in the recorded
component order, was:

```text
[0.06279052641466185, 0.9980267279950822, 0,
 -0.9980267279950822, 0.06279052641466185, 0,
 0, 0, 1,
 0, 0, 0, 1, 0, 0, 0]
```

The rotation block is approximately 86.4° about Z in the recorded
ordering, with zero translation and unit scale. The reopened geometry
proof completed both directed differences and the stored/current
intersection. The verified receipt records matching part features,
sketches and body evidence. The independently replayed owner result
and terminal ledger agreed on success. The saved part appeared healthy
in the final inventory and scoped retirement exited 0 with an empty
CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/symmetric-body-proof.json` | `08459a25769cb684f254b1cd6df71d4846284295068c4a499e499db64a1bace1` |
| `save-proofs/save-set-owner-receipt.json` | `424f5e84c13248496c2ab3ecca1cfc24078856b88f4d5b5755f90669ccac4995` |
| `save-proofs/save-set-terminal-ledger.json` | `e0b185500e4912fdfe128d02812899289299e1d145df2233922911674579a5ba` |
| `isolation.json` | `4ff9100c0bde58bc991d55cc1461ef7994638d393b65bf778e556183098fae1b` |

## Partial-report trial on SOLIDWORKS 2024 SP5

Cohort `e3saveset045bf589e77847` used the same `464af19` build and
archive root. The product returned `partial` at `acting` for approved
change `c_01M92ZEMWF1BYDJXRA2JQTYF3W`. Both Layout and Spur had verified
native saves. The third member, a 25-tooth one-body Part3, was recorded
as `not-saved` with no native output identity. The durable result
stopped `beforeSaveAs` for the exact third document reference.

The before-read recorded `U2 Acceptance Equation`, feature 66,
segment `[1, 2]`, with X expression `10*t`. The approval-bound
`gear-equation` hook was configured to change that X expression to
`t*10`. The durable refusal identified the sketch and reported an
equation text difference. The fixture's exact member-and-title
assertion stopped the trial before a post-mutation read or cleanup
could independently confirm the edited part. The result supplies
partial evidence. The launcher exited 1 and confirmed scoped
retirement with an empty CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/retained-gear-before.json` | `69978f43cb3d20dd5ae868db3abc593370c9bb3f91c2447ef04a01e9f957a997` |
| `save-proofs/save-set-mutation-arm.json` | `676ebf8afb85ac465b482d1786cf47f06aaaa9f08950d556bf88fd43780a3337` |
| `save-proofs/save-set-owner-receipt.json` | `93d5fa73dd54fd0a717a5f0bd55ad7a6cf1772c5494a52a5b42924900f889ae9` |
| `save-proofs/save-set-durable-progress.json` | `087a657084dab2f442aa9eec95de78e4ad9113ce375060b0f703e5aa2643ac44` |
| `save-proofs/save-set-terminal-ledger.json` | `2e1772855296fcd02e039bf46a3d2d0cfc7667ae09b50c4dbece467e1136631c` |
| `save-proofs/summary.json` | `bbbf1e9a6b9c3149fd04d65f3cafbf9a8bbe62f9147741593a5d2a7fb001ca25` |
| `isolation.json` | `8d87a6fd38e753b220c60fc7689f31df80159c483dd2fd76b17f35e527954dcb` |

## F10 assembly edit and rebuild on SOLIDWORKS 2024 SP5

These ordinary runs used 32.5.0 and sealed Debug build
`464af19fd5726cadec7b316b44a8e26bf8b5bbd7`. The cohorts are under
`C:\SwAgentBuild\spec10-verified-members-native-464af19`.

- `e3saveset0d10660d983942` passed `edit_with_spline_components`.
  Public change `c_01M930BNFH7X74H52C1BQF6FNQ` created the 60:20
  gear mate between P-1 and W-1 from clean inputs. The separate
  public full-depth rebuild `c_01M930E6NKG7CHV5JH9M61FN6E` verified
  one native rebuild sample. Both public receipts matched durable
  readbacks. The final native query found the mate unsuppressed and
  error-free at 60:20. Live child content hashes and saved file
  identities and hashes matched their before records. The full-depth
  rebuild recorded all three child occurrences as dirty afterward.
- `e3savesetfd84dd3e5c8949` passed the style-spline refusal case.
  Public change `c_01M930K2RMVR2S9PT5X22V0NE2` refused the backup
  check before dispatching the edit. The receipt named
  `U2StyleSpline.sldprt` and sketch `U2 Acceptance Style Spline`,
  and explained the equation-driven spline prerequisite. The owner
  readback matched the direct result. Before and after reads matched
  both live document identities and stamps, the occurrence and
  transform, native style-spline geometry and control polygon hashes,
  and the identities and hashes of the assembly, part and both backups.
- `e3saveset1c17d94cdc1b40` stopped in `edit_rebuild_stable`.
  The native measurement verified rebuild stability, the 30° pinion
  turn and −10° wheel turn, restoration, and full-depth stability.
  Full-depth measurement marked both measured child gears dirty.
  The fixture reused that live state for the subsequent public
  restoring rebuild. Change `c_01M9306N5J092AFS634QFZR4S5` returned
  `partial` at verification because the edit changed protected
  `Layout.sldprt`. Its durable receipt matched and the checkpoint
  was retained. This run supplies native measurement evidence and
  does not qualify the paired public restore.

The passing edit and refusal runs exited 0. The combined
measurement and restore trial exited 1. All three scoped retirements
confirmed an empty CAD slot and the input desktop on `Default`.

| Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- |
| `e3saveset0d10660d983942` | `a731fce3aac029b726e1b1ce4b6db0ab19d823d7a3b5e2dd0d8ca7e76cd27863` | `7600447e081efdbdcde5ed4cd6a7f3082123083d29a63b953fa6d154c851525e` |
| `e3savesetfd84dd3e5c8949` | `3e6b5dee874555e4ce7131dc3017cb2833195737ab086ad16b12ae37357841c5` | `3a85cb5a029a995b3630c0d027376c7a637131419d46d48c47be3189a1886e44` |
| `e3saveset1c17d94cdc1b40` | `65297eebf28dbd6e3b8ba33006dd94f113c3f35952cd81e4affe62bf725e54e6` | `e6d172c1e85959ae3c5a7d155c453bfb9a0a45da165a0e43d77106c6e0c4bb82` |

## F5 release input during backup on SOLIDWORKS 2024 SP5

The private `cleanup_release_during_backup` case passed on 32.5.0
with sealed Debug build `464af19fd5726cadec7b316b44a8e26bf8b5bbd7`.
The archive is `C:\SwAgentBuild\u398ac983c`.

The actual WPF notification offered **Release input** or two Esc
presses in SolidWorks and showed 254 s remaining for backup. The
operator control invoked Release for approved cleanup
`c_01M930SEJZN5FCDJ2SY9S61KP1`. The result reported `user_busy`
with “SolidWorks input was released. Remaining artifacts were kept.”
The receipt recorded guard sequence 5 at `backup`, with an
acknowledged allowance of 268.632 s and the interrupted call
`backup.saveCopy`. It recorded the artifact as `not-closed` with
no verified checkpoint or live-open readback in that receipt. The
independent before and after inventory showed the same visible,
dirty, untitled 35-tooth bevel part. The durable ledger ended
`failed` about 84 ms after Release, and the owner replay matched.

A new tray approval authorized retry
`c_01M930V05VSMHWYAR7DQWT1VRQ`. The retry verified a new recovery
checkpoint and closed the same exact artifact and live document
reference. Its direct and owner receipts matched the successful
terminal ledger. The keeper exited 0 with an empty CAD slot and
the input desktop still `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `022f9ed82f61726718c3c9e7c7b8a5578adff9007a7a14b81b8301f12e8db0ee` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| Interrupted change ledger in the private data root | `84fe22c61abbe69d818eaa12f99a9ea7f998cf81c07ac6b7f65a7c92a06f1989` |
| Retry change ledger in the private data root | `9ee47fe218f955c91e67f960317659d570e3e2d530242bfe288dd4cd51c004ee` |

## R2 corrected partial-report run on SOLIDWORKS 2024 SP5

The ordinary `set_partial_reported` rerun passed on 32.5.0 with sealed
Debug build `a47c13aa769ba4a2383ec1e9b5baec00538d4c36`. Its archive is
`C:\SwAgentBuild\spec10-r2-f10-native-a47c13a\e3saveset20adcd51f0af49`.

The direct and owner results for approved change
`c_01M93166PXNJKNMR7BBDGGJBQ9` agreed on `partial` at `acting`,
and the terminal ledger and durable progress agreed. The two
verified saves retained their exact live document references. Paths
below are relative to `C:\SwAgentSpikes\e3saveset20adcd51f0af49-output`.

| Verified native path | Live document reference |
| --- | --- |
| `Layout.sldprt` | `document:d5c89d4bedac400a9a8237e43018bdb8` |
| `Spur.sldprt` | `document:a96d4e87f13b4f7ea997a78fcb71a8a9` |

The public result named `Part3` and its exact reference,
`document:0f9d9c10dce847d18fd6346c7b3cecb6`. It stopped
`beforeSaveAs` and marked `ChangedGear.sldprt` as `not-saved`.
Independent reads verified the same visible, dirty, untitled
25-tooth gear with one body. On sketch `U2 Acceptance Equation`,
feature 66, segment `[1, 2]`, the X expression changed from
`10*t` to `t*10`. The other captured fields matched.

Cleanup change `c_01M931CW1RVY8APE7TRH9NAH44` refused the changed
gear in preflight before dispatching an act. The direct result and
owner replay agreed that Part3 “was left open for you to save or
close.” Both inventories retained the exact edited Part3 and the
two clean, saved members. The keeper retired the disposable cohort
with exit 0, an empty CAD slot and input still on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-owner-receipt.json` | `9273fb5b4a55400d3907a16f636d98ad13cb4ed9e30d6206912d2714b6698040` |
| `save-proofs/save-set-durable-progress.json` | `aa123cc8042eb98dd41287c5a8db53493c5ec3612c347f26149981630d25d143` |
| `save-proofs/save-set-terminal-ledger.json` | `5d9f8c3defd2e96598694b1fe426eda3da6ae92d513acdc0dbba3ec37f0133be` |
| `save-proofs/retained-gear-before.json` | `79e0c6ed6a3613af20a9bf209ca5dea0627eb4c3250bcd6abd3bb1d759c9c7ae` |
| `save-proofs/retained-gear-after.json` | `c7cbf2dc358110b4f15487c812a48d3c43ef4c4d29b4f6615b26fa0c66c33c23` |
| `save-proofs/cleanup-3-changed-retained.json` | `45321a0c70a354a65911603d40de6a75e0d8c3bcb2e16708fab22162ec1f7904` |
| `save-proofs/save-set-post-cleanup-inventory.json` | `f091f19412e02e88ba3be2907388a0109ea66ab5c7b7b79dd2a354e59ad2dc01` |
| `isolation.json` | `c0b338faaaa87e30bb740eb0d8ec52ff8ba6ebc6a3380d7f196e99cc9cc41afa` |

## F10 corrected native and public rebuild pair on SOLIDWORKS 2024 SP5

Both ordinary cohorts passed on 32.5.0 with sealed Debug build
`a47c13aa769ba4a2383ec1e9b5baec00538d4c36`. The offline
`verify-rebuild-pair` command returned `passed: true`, binding
different private CAD generations to the same revision, build seal,
acceptance runner and Layout, P and W seed hashes. The archive root
is `C:\SwAgentBuild\spec10-r2-f10-native-a47c13a`.

- Native cohort `e3savesetd6ce6c96f72340` measured job
  `j_01M931F735AHPZBAP4H7NXX0GX`. It verified the stable rebuild and
  drive axes, the 30° pinion and −10° wheel turn, restoration, and
  the full-depth rebuild. Layout-1, P-1 and W-1 retained the same live
  document references, occurrence identities and content hashes across
  all five captured boundaries. The full-depth rebuild marked the three
  children dirty and the saved-family witnesses still verified.
- Public cohort `e3savesetd494b49ad75b4b` started from independently
  prepared clean inputs. Public edit `c_01M931N9256C7A8PGNGEWS7J2C`
  verified the 60:20 gear mate and public restore
  `c_01M931QP3YXJMSNFCXGK325T83` verified one native full-depth rebuild
  sample. Both direct results matched their owner readbacks. Layout-1,
  P-1 and W-1 preserved the exact live references, occurrence identities
  and content hashes. The full-depth rebuild marked the three children
  dirty, and saved file identities and hashes matched. The final live
  read found the gear mate unsuppressed and error-free at 60:20.

Both launchers exited 0 and confirmed scoped retirement with an
empty CAD slot and input still on `Default`. The paired receipts
satisfy the current SP5 F10 acceptance case.

| Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- |
| `e3savesetd6ce6c96f72340` | `e9e77ee739d91bbce7a3f98b1380e438d6a18b99328fa5a0bd2ca5e16c7b9442` | `b9876bf2f1f7bbe1e72d2f0420cf0b5f1f45300e508d5ad76c49d047544c6b7a` |
| `e3savesetd494b49ad75b4b` | `7c114c479cd2e2782f8c4657b00ce84c8e9c6b66286127fa471c247adda8e3ce` | `9bb5082c98d17642024bafc64c66c7493f9168416a16b284714dc6630d6c1782` |

## F4 cooperative cleanup preflight Stop on SOLIDWORKS 2024 SP5

The `cleanup_preflight_stop` case passed on 32.5.0 with
`a47c13aa769ba4a2383ec1e9b5baec00538d4c36`. The run archive is
`C:\SwAgentBuild\u3c3072a83` and the operator receipt is in
`C:\SwAgentBuild\spec10-keeper-operator-a47c13a-14d473a4\run-c3072a83`.

The actual tray **Stop now** action cancelled cleanup preflight
`c_01M932GDR4J2VB0C903YS8X4M2` at `inspectMember`, guard sequence 2,
for the first of two visible, dirty, untitled 35-tooth bevels. The
bridge logged a cooperative cancel for the exact preflight job. The
terminal receipt arrived 0.072 s after Stop and matched the owner
replay. The ledger recorded `cancelled` with no approval, interruption
or act job. The receipt reported no requested write completion.

A fresh tray approval authorized retry
`c_01M932GFAQ1B7BY9RHFBPRV8RW`. It verified a recovery checkpoint
and closure of the exact targeted artifact and live document.
The retry receipt, owner replay and terminal ledger agreed. The
driver and keeper exited 0 and the process census returned to an
empty CAD slot with the input desktop still on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `36f9fe71f8d95aaba65453c1e35e3d87760c18db13e28fd39db9c94c80fe4e6d` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| `operator-status.json` | `72dda5977624504eecc6e97a2f1808036b13114acfc0e349780d5390e675e700` |
| Retry change ledger in the private data root | `7c855d54bbf2a49aaa039c327283ec74de63714f07f81af6f13f863610fe3c33` |

## F3 historical release before close on SOLIDWORKS 2024 SP5

The `cleanup_release_input` control on `a47c13a` supplied partial
evidence. The run is under `C:\SwAgentBuild\u3baf95147`. The actual
WPF control released input at the acting boundary for cleanup
`c_01M93215JYS57MM6RYEQB2V2AS`. The direct and owner results agreed
on `partial` with “SolidWorks input was released. Remaining artifacts
were kept.” The interrupted artifact result reported `close` with a
checked checkpoint and `not-closed`. Both live inventories showed the
same retained 35-tooth bevel.

The fixture required the precise checked pre-close substage. The
receipt reported `lastObservedStage: null`, and the assertion stopped
the case. The driver exited 1 and the keeper exited 0. The private
teardown census confirmed an empty CAD slot and the input desktop on
`Default`. Commits `76edd2b` and `418dde6` track the correction.
A native rerun is pending.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `1995a63445b0c3047d982be09adf02c998de37723f330ad867c288fe8602608b` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| `run-baf95147/operator-status.json` | `400dfe07b1f5401f10ca52b036b3ceae526255b4da5e015f41c8af040c940d57` |

## F4 cooperative save-set preflight Stop on SOLIDWORKS 2024 SP5

The `set_preflight_stop` case passed on 32.5.0 and `a47c13a`.
The archive is `C:\SwAgentBuild\u3c509a0ff`, with the operator receipt
in `C:\SwAgentBuild\spec10-keeper-operator-a47c13a-14d473a4\run-c509a0ff`.

The actual tray **Stop now** action cancelled save-set change
`c_01M9331S9FVGYCFBTTM5EPGSHT` during preflight
`inspectMember`, sequence 2, target 1. The bridge logged the
cooperative cancel for the exact job and the terminal receipt
arrived 0.066 s after invocation. The owner replay matched. The
ledger recorded `cancelled` before any approval, act or forced
interruption. Post-stop queries found the three original visible,
dirty, untitled documents at their exact references.

A fresh tray approval authorized retry
`c_01M9331V4B3VG9XKJ7RS48VW2W`. It verified `First.sldprt` and
`Second.sldprt` and their exact live remaps from Part1 and Part2.
The direct and owner results matched the successful terminal ledger.
The driver and keeper exited 0 with an empty CAD slot and input still
on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `ca53145852c6c1cc94d8f12fd1f546ff6bfffc1fc5f5cb4506cff083417c3963` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| `operator-status.json` | `fee19526d20f4f588d8bc14d21f6e730542decf793788675bbcf05ee875e0d4f` |
| Retry change ledger in the private data root | `4b8320757093e0e9aad868ebffeca8f99d65bc39a9a524d8785f222d5f265e75` |

## F4 cleanup preflight Stop escalation on SOLIDWORKS 2024 SP5

The `cleanup_preflight_stop` timeout-mode case passed on 32.5.0 and
`a47c13a`. The archive is `C:\SwAgentBuild\u3fa4a3fa5`, with the
operator receipt in
`C:\SwAgentBuild\spec10-keeper-operator-a47c13a-14d473a4\run-fa4a3fa5`.

The tray's **Stop now** command sent cooperative cancellation for
cleanup `c_01M933VR47NKRN18TB5X4XVJA2` at preflight
`inspectMember`, guard sequence 2. The timeout path terminated the
worker and returned the cancelled receipt 30.396 s after invocation.
The receipt and owner replay agreed that SolidWorks stayed running,
input was free at termination, and no act was dispatched. The new
worker attached to the same CAD process generation.

The archived preflight inventory held the two exact original
untitled bevel artifacts. The terminal receipt reconciled both as
ownership proof lost, left to the user and `open-state-unconfirmed`.
It instructed the user to check whether each document was still open
and manage any survivors. The driver and keeper exited 0 and the
scoped teardown census returned to an empty CAD slot with input on
`Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `993e76d2b254c57ed9b5ef7ddedcf73df23f14f93fc3b5bec289954ed4faee29` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| `operator-status.json` | `5f5400b9af14551adb30917cb3b11b9eefa47de9507d17221d340d615918833e` |

## F4 save-set preflight Stop escalation on SOLIDWORKS 2024 SP5

The `set_preflight_stop` timeout-mode case passed on 32.5.0 and
`a47c13a`. The archive is `C:\SwAgentBuild\u37e40dc02`, with the
operator receipt in
`C:\SwAgentBuild\spec10-keeper-operator-a47c13a-14d473a4\run-7e40dc02`.

The actual tray **Stop now** action sent cooperative cancellation for
save-set change `c_01M93494ANSY9W66YCYT2GRMN9` at preflight
`inspectMember`, sequence 2, target 1. The timeout path terminated
the worker and returned `cancelled` after 30.409 s. The direct and
owner receipts agreed that SolidWorks stayed running, input was free
at termination and no act was dispatched. The replacement worker
attached to the same CAD generation.

The journal inventory matched all three original owned part references.
The receipt reported each as ownership proof lost, left to the user and
`open-state-unconfirmed`. It instructed the user to check whether the
documents were still open and manage any survivors. The driver and
keeper exited 0 and teardown showed an empty CAD slot with the input
desktop on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `f74f9a9571f5eeb133d23d0f2c12160f5f23c2bc03f356a9c16a78ec83a7af55` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| `operator-status.json` | `ad926d9df25bf8ac82449a070c98a110520f8399bd4af77d2848c1bd0e9389a3` |

## F4 explicit Force stop during preflight on SOLIDWORKS 2024 SP5

Both force-mode cases passed on 32.5.0 and `a47c13a`. The operator
first invoked tray **Stop now**, then **Force stop**, and confirmed
the WPF dialog. The dialog warned that Force stop ends the worker
and loses its ownership records. It told the user to check SolidWorks
and close any unsaved parts and assemblies left open.

| Route | Run under `C:\SwAgentBuild` | Change | Stop to receipt (s) | Owned artifacts reconciled |
| --- | --- | --- | ---: | ---: |
| Cleanup | `u3abd28b19` | `c_01M934HYTQY620ZNAWEPGVEKTV` | 0.642 | 2 |
| Save set | `u39fc1b612` | `c_01M934Y9GPX0XVWQHTTPBT6WQX` | 0.632 | 3 |

Both cancelled receipts matched their owner replays and located the
stop at preflight `setup`, sequence 1. The terminal ledgers recorded
no approval or act job. In both cases input was free at worker
termination and the replacement worker attached to the same
SolidWorks process generation. Reconciliation used the stopped
worker's generation inventory. The exact artifact, origin and
title tuples matched all original parts, and each was reported as
ownership proof lost, left to the user and `open-state-unconfirmed`.
Both drivers and keepers exited 0, with scoped teardown returning to
an empty CAD slot and the input desktop on `Default`.

| Run | `owned-stop-verdict.json` SHA-256 | Corresponding `operator-status.json` SHA-256 |
| --- | --- | --- |
| `u3abd28b19` | `1be9b48e437e091ca606625336ef623c8abb4aa101e59c0f9ddc6adc1571bb1f` | `e00b421acced56cda6922a1e17f9b01f8ed6b49be2e6f5d63b1c6632b1fd355f` |
| `u39fc1b612` | `fd7420018456f4af9d36f638e58b02411dcecea906ebb2bc7ad676a9a065f086` | `11d2eb5f015ca0a4f9ab7ff387eca6808fc786e5b0a1a2a186b0d00397dac9e0` |

The operator receipts are in
`C:\SwAgentBuild\spec10-keeper-operator-a47c13a-14d473a4\run-abd28b19`
and `run-9fc1b612` under the same operator root. Both
`teardown-processes.json` receipts have SHA-256
`3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5`.

## F3 corrected release before close on SOLIDWORKS 2024 SP5

The corrected `cleanup_release_input` control passed on 32.5.0 and
`418dde6`. The run is under `C:\SwAgentBuild\u38c37cd93`, with
operator status in `spec10-keeper-operator-418dde6-0d028000\run-8c37cd93`
under the same build root. The earlier `a47c13a` receipt identified
only the generic close stage. This run recorded the exact
`beforeClose.closeArtifact` boundary.

The actual WPF **Release input** control interrupted approved
cleanup `c_01M9357SABYJJ0YT91KR0CFMMD` at close guard sequence 8.
The terminal result was `partial` and reported `not-closed` with
“SolidWorks input was released. Remaining artifacts were kept.”
The retained recovery checkpoint SHA-256 matched the worker
readback and both post-edit observations
(`6E138C7490B13A24672273CB218BE19667C3F58DA816849B968EE9ADC5893853`).

The user-equivalent edit after Release changed the same dirty,
untitled Part1's `No. of Teeth` equation and native pattern from
35 to 20. The exact live reference stayed the same as its stamp
advanced from 168 to 192. The retry
`c_01M935D04JW2W5F03ZSCETRKV0` refused changed content at
preflight before approval or act dispatch. Its receipt told the
operator the part “was left open for you to save or close.” The
same healthy 20-tooth part and pinned checkpoint were verified
after the refusal. Both direct receipts matched their owner replays
and terminal ledgers. The driver and keeper exited 0 with an empty
CAD slot and the input desktop on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `f8e84d747bf9b319818a9c05a02ee36290bfa5e9d2aa3cdc79bbf16d689ffdb8` |
| `operator-status.json` | `1eab2b5ff4fbbad0fb90ab7b06fd9213b2ac5e12293335ec139e0c9b48dd7b59` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| Interrupted change ledger in the private data root | `4b43aff9ebf1a577c0f491193961e42697a2bb62db12ab0aba35bb245c9e6887` |
| Refused retry ledger in the private data root | `4762558f387eb27cf737b80e9a33d5df3b24058cf5a98af0ab301472eeb940a9` |

## F3 cooperative cleanup Stop before close on SOLIDWORKS 2024 SP5

The `cleanup_stop_now` control passed on 32.5.0 and `418dde6`.
The run is under `C:\SwAgentBuild\u31490d35a`, with operator status in
`spec10-keeper-operator-418dde6-0d028000\run-1490d35a` under the
same build root.

The WPF hold notification's **Stop now** control interrupted
approved change `c_01M935HP7DNRH9CKYSWZVCGZNY` at close guard
sequence 8, `beforeClose.closeArtifact`. The cooperative result
returned `partial` and `not-closed`; the ledger reached `done`
0.024 s after Stop without a forced interruption. The before and
after inventories matched for the visible, dirty, untitled
35-tooth bevel. The retained checkpoint matched the worker's
readback SHA-256
(`EF7C3A4448230B0CB5E8324ED161AF451E81A39B0F6513A166B342D437B516F2`).

A fresh tray approval authorized `c_01M935NWDTGRZTRZD4J8T2VR8P`.
The retry verified closure of the same exact artifact and live
document reference. Both direct receipts matched their owner
replays and terminal ledgers. The driver and keeper exited 0 with
an empty CAD slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `867689bd61953822a8596232769a84244e9c0ef490d9847e25da991f114a5376` |
| `operator-status.json` | `afec70efe0809c2612cf098f7e87ebddb83435a2b1660999d846637e268d1112` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| Interrupted change ledger in the private data root | `6f366397a0292a6ac43a1022dab5314d9d9f193accba59c6aa44920418d4885b` |
| Approved retry ledger in the private data root | `ef3b9b8408ab0eb1a475ec94d1865e2d06b1d26c828bd23ce9cef2126fc4352d` |

## F3 cleanup Stop escalation on SOLIDWORKS 2024 SP5

The `cleanup_stop_timeout` control passed on 32.5.0 and `418dde6`.
The run is under `C:\SwAgentBuild\u3a395c576`, with operator status in
`spec10-keeper-operator-418dde6-0d028000\run-a395c576` under the
same build root.

The WPF hold notification's **Stop now** sent a cooperative cancellation
for cleanup `c_01M935XM84J2H1JB4QDM1ZCN11` at close guard sequence 8.
The timeout path terminated the original worker and returned the
`partial` receipt after 30.384 s. Input was free at termination
and the replacement worker attached to the same SolidWorks generation.
The direct result, owner replay and terminal ledger agreed.

The act inventory bound both original 14-tooth shifted spur parts
to their respective creation changes. The terminal receipt reported
ownership proof lost for both and left their open state unconfirmed.
The replacement worker observed both dirty, untitled parts with
matching feature counts, bounds, configuration and stamps. It
returned fresh document references and refused both old ownership
requests in preflight. Driver and keeper exited 0 with an empty CAD
slot and input on `Default`.

| Record | SHA-256 |
| --- | --- |
| `owned-stop-verdict.json` | `ef5a43f7114a264d01afb3226c034b719fb0d47ded9e43e38db9b0d8f21fff2f` |
| `operator-status.json` | `ccd32b8cff8599cc1dcdb446c8e0fe4d8d4b1a7cc474085378404d4cddea4bca` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| Interrupted change ledger in the private data root | `6bc6930cf3fc19b4936cf727a3857a475ed5d6736996831c76a6851849a36bfa` |

## F3 notification and tray Force stop during cleanup on SOLIDWORKS 2024 SP5

Both Force controls passed on 32.5.0 and `418dde6`. The notification
path invoked **Stop now** and then **Force stop** from the WPF hold
notification. The tray path invoked its **Force stop** menu item
directly. Both used the WPF confirmation that warns of losing the
worker's ownership records and tells the operator to check SolidWorks.

| Control | Run under `C:\SwAgentBuild` | Change | Initial control to receipt (s) | Input held at termination | Receipt disposition |
| --- | --- | --- | ---: | --- | --- |
| WPF notification | `u31904c227` | `c_01M93633E90M8669BVTCRNFCH5` | 0.443 | No | `open-state-unconfirmed` |
| Tray Force | `u3be98f334` | `c_01M9367PS6W4JB1J3MMW91274R` | 0.445 | Yes | `left-open` |

Both direct and owner receipts reported `partial` at close guard
sequence 8 and agreed with their terminal ledgers. Each act inventory
accounted for both original 14-tooth shifted spur parts. Both
receipts reported ownership proof lost and assigned the parts to
the user. With input held at termination, the direct tray case also
confirmed that the untitled parts were left open.

Both replacement workers attached to the original CAD process
generation, observed the two surviving dirty, untitled parts with
matching feature counts and bounds, and refused cleanup under the old
ownership references before dispatching an act. Each driver and
keeper exited 0 and scoped teardown showed an empty CAD slot and
input on `Default`.

The operator records are in `run-1904c227` and `run-be98f334` under
`C:\SwAgentBuild\spec10-keeper-operator-418dde6-0d028000`.

| Record | Notification SHA-256 | Tray SHA-256 |
| --- | --- | --- |
| `owned-stop-verdict.json` | `b3a0225deb190e1fd0fe4504e1d4811259c259147ed06cc4ece1d3dd5da100ab` | `86aab994d037ac383d28b82032e616748c9885657a81b6110647fb61af912b5a` |
| `operator-status.json` | `010353c60bb9b0a2f201d026a909e0c2615f443cccaeaf96050e92c184be33a6` | `a576fce9b47de4f002b4b7035457cf8a3eef539f089d228a246b1cd5e2834130` |
| `teardown-processes.json` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` | `3d63aabd3c4a5a24511bb5f1f5f72a1e1ef6117cea25bbb4ef8b6e7b3a25a0b5` |
| Interrupted change ledger in private data root | `855278655a975fcaa9b3159a60953a9c4b7e7f6a15e5cd75cc5eb0c583aa80f3` | `8f4ff46cc82c22e7e3b41b26de0ff7acb121e5ed822e5df3ece1791eae594854` |

## Final-build F3 cooperative save-set Stop on SOLIDWORKS 2026 SP0

The ordinary `set_stop_now` cohort `e3saveset4f7a06873e964f` passed
on sealed Debug build `418dde6d857dbe8ff0751211c4a9d0cf532f881f`.
The archive is under
`C:\SwAgentBuild\spec10-final-418dde6-simulation-native\shared`.

The WPF hold notification invoked Stop during approved change
`c_01M948W8WCZYD76YGN5E4SFGHQ`. Act job
`j_01M948WFN5CXXHSJSAPW2KCAXG` returned `cancelled` and the ledger
reached `done` 0.054 s after invocation. The ledger recorded no forced
interruption. The direct and owner receipts agreed on `partial` with
Layout and Spur saved and verified, and the exact retained third
member stopped at `beforeSaveAs` with `stopReason: cancelled`.

Approved cleanup `c_01M948YFCRK5JCY03QZ5P8VG09` verified closure of
the retained part. The before, after-Stop and after-cleanup
attachments matched the same private CAD, bridge and worker
generation. The two verified parts remained in the final inventory.
The launcher exited 0 and verified an empty CAD slot, retired owned
processes and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-control-Stop.json` | `9a64fc7f53d38ad7b94199b3a96c2258979f222cd474ab061a2845f84ab16dca` |
| `save-proofs/save-set-owner-receipt.json` | `a8e03a8ab3397eb5b5c82baff5b247aec721fac4193000483b90f713e9df1d5e` |
| `save-proofs/save-set-terminal-ledger.json` | `a8cace397cd7dc95da4e98d564043dc2d9aedfa2e23676b01c2dc4b69621f256` |
| `save-proofs/save-set-post-stop-cleanup-attachment.json` | `a91487247043748c25186a49f80ec8c241e7a6ea516b5a9b44c3e8df7e73c609` |
| `save-proofs/cleanup-3-receipt.json` | `b1cebcec95111f3f8bcc728772c59574b49c57bb0882f464b9e399702c6c1ba7` |
| `isolation.json` | `5234ab67fe35f0d4de91bae70bd595d2bf8ca674963be7116a0de55063bfde9f` |

## Final-build F3 assembly-only save and independent reopen on SOLIDWORKS 2026 SP0

The ordinary `set_assembly_only` cohort `e3savesete8560b08dbf94f`
passed on sealed Debug build `418dde6d857dbe8ff0751211c4a9d0cf532f881f`.
The archive is under
`C:\SwAgentBuild\spec10-final-418dde6-simulation-native\shared`.

Approved input save `c_01M9490WXJMNXV5Q0BDBAXFJR9` verified Layout
and Spur. Public change `c_01M9492WVZX66FH1HZ2E35M729` then verified
an untitled assembly. A separate plan-bound tray approval authorized
`c_01M94935Z3C93R7MPFYPFN8DPH` for `Gearbox.sldasm` alone. The
direct result matched the owner readback apart from queue metadata.
The terminal ledger recorded success and the verified saved assembly
retained the live document reference of its creation and checkpoint.

Independent reopen job `j_01M9493NNBWTHBQ3MM23RHGZ0D` started with an
empty native inventory. The reopened assembly hash
`96B82F7CEB8271F3742A1DDDACA745A8611CCEEFEADC4D36B3EEDBFFCEFD2ADF`
matched the one-member save receipt. Both resolved child paths and
hashes matched the saved inputs. Final native inventory and health
queries returned zero documents. The launcher exited 0 and verified
owned process retirement, an empty CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/part-save/save-set-owner-receipt.json` | `88529b4aebe7882ad002df40f9905d5fb081e9d7c3d33e7199de038b79591994` |
| `save-proofs/assembly-creation.json` | `8ff70f55f0c2d61b5dcb3e1eb8c9d5217bc24eb05da2824d9ef851416dc1fdd3` |
| `save-proofs/save-set-approval.json` | `58068eda2d8077054caef31d0cc1528a951d11dde0f15a04d2ee2c62ddf46e31` |
| `save-proofs/save-set-owner-receipt.json` | `ce13228c9e378010f5f5c9294409cf7969534e56eca25e2fea744ace46f98ac7` |
| `save-proofs/save-set-terminal-ledger.json` | `492ac0de6f72c59c862127859a466cffff373e4553aafb1f96cc005b723c3cf8` |
| `save-proofs/owned-checkpoint-1.json` | `410844e625dac48595fcf51f64a6c7f11a758ac0da262d6949b81024f11d2007` |
| `save-proofs/assembly-independent-native-reopen.json` | `121dcc7ff1cc07912b8f5185d546ff032714b12949b2150ddeac58c4c105a48b` |
| `save-proofs/summary.json` | `873b8c0c4c64638e5dc923b4743b686dc44deb1c0f5c26beddf5b5d7d334fb92` |
| `isolation.json` | `9b59f8be382fd0447b248c2159ff0cfb68d415b9a213ef736ce558dfd909dd46` |

## Final-build F3 Release input trial on SOLIDWORKS 2026 SP0

Cohort `e3saveset18f0245432b145` ran on the same sealed `418dde6`
build under
`C:\SwAgentBuild\spec10-final-418dde6-simulation-native\shared`.
The reviewed change `c_01M9496C0205K2JMGPFGTMD4TF` reached act with
the Release input test marker armed at `beforeSaveAs` for the third
part. The fixture stopped before the notification action and wrote
no control receipt.

The original durable ledger reached `done` with `partial` and
`query_failed`. Its full result and progress record show Layout saved
and verified, with Spur and Retained marked `not-saved`. The product
stopped before Spur's `SaveAs` because the required unchanged-output
observation was lost. The result repeats the Windows oplock-break finding
for the output directory and leaves the writer unidentified. The fixture
reported that the set completed before its authorized stop point.
The launcher exited 1 and confirmed owned process retirement, an empty
CAD slot and input on `Default`. This trial leaves Release input
qualification pending.

| Record | SHA-256 |
| --- | --- |
| Fixture `save-proofs/save-set-mutation-arm.json` | `894359320668744cf39eb8e54ccfabc0c8b17fba3c83674d614606e916fa42f5` |
| Fixture `save-proofs/summary.json` | `aea7219b62ec16286cf35fef40a5d5124770785ec4977273584e0f884dd74305` |
| Private change ledger | `bc8dd7754928816cab158746db9a6f0490c221f4d9f0b67c0e9eb230895cc544` |
| Private full result linked from ledger | `d85cfb623619e639dabeba35d1184c01346c37387924334b66195410b618f634` |
| Private `agent-first-save-set.json` durable progress | `6435985556c52f3a33860d5126b095e409a2a6d464f3cc8579cac1c14ddb4bd3` |
| Fixture `isolation.json` | `fe9f35e49d9731e09c3c4c3cdad51e403478848ee2956cbb7c5212280918f461` |

## Final-build F3 Force stop trial on SOLIDWORKS 2026 SP0

The `set_worker_killed` cohort `e3saveset490ac9cb474c4c` used sealed
Debug build `418dde6d857dbe8ff0751211c4a9d0cf532f881f`. The archive is
under `C:\SwAgentBuild\spec10-final-418dde6-simulation-native\shared`.

The WPF hold notification invoked Stop during approved change
`c_01M949CAD47ET25FBKEJ13590E`. The durable ledger reached `done`
0.065 s later, with no interruption record. The full result reports
`cancelled` at the third member's `beforeSaveAs` boundary. Layout and
Spur were saved and verified. The third member was `not-saved`. The
fixture then reported that its Force stop notification action could
no longer verify the exact armed job. It recorded the Stop invocation
and no Force invocation. The launcher exited 1 with clean scoped
retirement, an empty CAD slot and input on `Default`. The trial
supplies a cooperative Stop result and leaves forced worker loss
and reconciliation unqualified.

| Record | SHA-256 |
| --- | --- |
| Fixture `save-proofs/save-set-mutation-arm.json` | `db9eee68d5fae771d242f864d2b03062f2a518097f041a19530eaff58c11a20b` |
| Fixture `save-proofs/save-set-control-Stop.json` | `7021ee85d7df7eff3b13af316300472fc6cef20acdb1075b68a8a3ef81f16559` |
| Fixture `save-proofs/summary.json` | `7b074cf0c921032c55ff33682ec226779a34394bddc5fa0873ff47f0b2b02909` |
| Private change ledger | `bba61298d77bc1316e1b365f1cee642f478f10eed063f9438be4ae3f8bb5d6df` |
| Private full result linked from ledger | `0cf2e78f63e88887d5eb1bfd76048e7f95bb342ab31c46bcf42f7fd153c3560d` |
| Fixture `isolation.json` | `529a9ebdd3eac8f5df9608b6a6dc6855fae7655fc1b0155802719ce54eef370a` |

## Final-build F3 Release input verified on SOLIDWORKS 2026 SP0

The ordinary `set_release_input` retry `e3savesetcba65ed79afa48`
passed on the same sealed `418dde6` build under
`C:\SwAgentBuild\spec10-final-418dde6-simulation-native\shared`.

The actual WPF hold notification invoked Release input for approved
change `c_01M949JNJE4YJ3WZ0XGVZXX4DF`, act job
`j_01M949JXGQN8KDXSJ3WYSRBCTT`. Direct and owner receipts agreed
on `partial`, with Layout and Spur saved and verified. The result
reported `user_busy` and `stopReason: input-released` before the
third member's `SaveAs`. The live attachment readback retained the
same bridge, CAD and worker generation.

Approved follow-up cleanup `c_01M949N4Z404TV6HT8BR7VT3P1` verified
closure of the unsaved member. Direct cleanup and replay matched.
The launcher exited 0 with owned processes retired, the CAD slot
empty and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-control-Release.json` | `c73f636cb2bba1b4c61ad8c6250cf2f39b9fee304514ce1b930a7ed405626cf8` |
| `save-proofs/save-set-owner-receipt.json` | `ce128dec920d17ecde9f483940ba66e4c40d7ede504724fbf7f64e7c553cc6f3` |
| `save-proofs/save-set-terminal-ledger.json` | `df9543ab57ecf1f61c8792ae7a5da98d5c64048df05078af35625ab196f7b9cd` |
| `save-proofs/save-set-release-attachment.json` | `078d4be63707a9604bc4f62fe66911b29076badb1a7223bdf9a9009ca9456c35` |
| `save-proofs/cleanup-3-receipt.json` | `f695d0e8bfddab5323ca0b1bf343bae7aea278745ed4f1f43386eeacc1dcc3c3` |
| `isolation.json` | `18f27e4c8c9bba73c2e90af77a9c2d98bfddbe832097d30d8cdfb9f264b8df76` |

## Final-build F3 Force stop and worker-loss reconciliation on SOLIDWORKS 2026 SP0

The `set_worker_killed` retry `e3saveset22d179a76c1442` passed on sealed
Debug build `4a1d9ea13f6ae33fa5102624a5a955e522981f3d`. Its debug-only
fixture held the worker at the between-members rendezvous long enough
to exercise the real notification and confirmation. The build manifest
SHA-256 is `c9431e73baa0534bdd85ffeb39c73fd4b2f7ea1cc958743c097f8cc68a1ec658`.
The archive is under `C:\SwAgentBuild\spec10-final-native-4a1d9ea`.

The WPF notification invoked Stop followed by Force stop while
stopping. The WPF confirmation named the loss of ownership and need
to close any retained unsaved documents. It then confirmed Force stop
for change `c_01M949WCX7FBVS7ZBBG0M5JEYY`, act job
`j_01M949WKY2KMZ89RD76H26XY82`. Direct and owner receipts agreed on
`partial` with Layout and Spur saved and verified. The third member
was `not-saved` and the only ownership loss, with terminal disposition
`open-state-unconfirmed` and `agentDisposition: left-to-user`.

Process evidence verified original worker 56196 exited. Replacement
worker 78700 attached to the same private bridge and CAD generation.
The fresh live read found the same dirty untitled Part3 under a new
reference and matched solid and sheet counts, features, volume and
bounds. The replacement worker refused ordinary first save and
cleanup at preflight on ownership grounds. The launcher exited 0,
retired its processes and verified an empty CAD slot and input on
`Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-control-Stop.json` | `786e0e50058c2586663a80d879523453c36799b3a805285caf2996dd021f692a` |
| `save-proofs/save-set-control-ForceNotification.json` | `f867d9b506f6d10c5f822690ce38484ac1c9e854b6314669cddfa6253327a7b8` |
| `save-proofs/save-set-control-ConfirmForce.json` | `7b5ae716bdb9dc3b5f36b1baeabb748c05436aa93ca23766f9e977425d8ac133` |
| `save-proofs/save-set-owner-receipt.json` | `3f150007eb6e3e0de1f73b10ba90fbd7a7c22ef936ebac691224f7d73f6b0303` |
| `save-proofs/save-set-terminal-ledger.json` | `f0fb571097d6eab88d86bb9b51aa0e78bbaa1ed34e40fb19a85b5dc8712119e8` |
| `save-proofs/save-set-worker-process-proof.json` | `ac66d1d02e22872fd57df0f1a781e14375b053f577f30d7b18bac25588d0131c` |
| `save-proofs/save-set-worker-geometry-before.json` | `8fe5ea83386b8cbe428cfc08e8ff8662c28de38fdb5946ddc290db3b63f92cb3` |
| `save-proofs/save-set-worker-geometry-after.json` | `35dbabbfb1a83d5f63cee38e5bc4878acee45ab3dae90d400599109d46ef1a48` |
| `save-proofs/save-set-worker-loss-readback.json` | `be516b9cd4eeec89c547a93aded8c865b405fa6e3078170ed51b61df0affe643` |
| `isolation.json` | `38d8a7ffa60cda01b8d557a45f96ab9896c760edf67c8084d3057b16736b3225` |

## Final-build F3 standalone symmetric body on SOLIDWORKS 2026 SP0

The ordinary `set_symmetric_body` cohort `e3saveset7e81865b4f8140`
passed on sealed Debug build `4a1d9ea13f6ae33fa5102624a5a955e522981f3d`.
The archive is under `C:\SwAgentBuild\spec10-final-native-4a1d9ea`.
Approved change `c_01M94A0PA56BBQXZ0W5XZCXNC4` saved and verified
`Symmetric-25.sldprt` with its exact live remap.

The native coincidence classification was `OtherTransform`.
The captured transform had a nonidentity rotation, nonzero
translation and unit scale. The reopened native verification
completed both directed differences and the intersection. The
owner readback agreed with the direct receipt and terminal ledger.
The launcher exited 0 with all owned processes retired, an empty
CAD slot and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/symmetric-body-proof.json` | `fdb05c8f73a21d59fabac659d5e2adc4ff704d2e594d7a608bff90a6da7a67a3` |
| `save-proofs/save-set-owner-receipt.json` | `54968c582462a75fb8a10bb8b4c6b4252e6e9986eae8e77183f8c32255c0cc05` |
| `save-proofs/save-set-terminal-ledger.json` | `70a251cac07bbe713ccbb056d42b3ddfed0904798a7c1329108ae47b97b95681` |
| `isolation.json` | `afcf292a0cf8819dad33c86d75fefef344fcf34bba2cf19eb19a3b2f03546739` |

## Final-build R2 prepass refusal and retained gear on SOLIDWORKS 2026 SP0

The ordinary `set_refuse_act` cohort `e3saveset285d5d95cc964a` passed
on sealed Debug build `4a1d9ea13f6ae33fa5102624a5a955e522981f3d`.
The archive is under `C:\SwAgentBuild\spec10-final-native-4a1d9ea`.

Approved change `c_01M94A5HGEZHTSWTN80JW2BQAH` refused the backup
prepass at the changed member and published zero files. The direct
and owner receipts matched exactly. The durable ledger ended
`failed`, with `actDispatched: false`, `requestedWriteCompleted: false`
and all three destinations `not-saved`.

Public reads before the test edit and after cleanup found the same
25-tooth, one-body live gear, sketch `U2 Acceptance Equation`, feature
66 and segment `[1, 2]`. Its X equation went from `10*t` to `t*10`.
The other recorded equation fields matched, and Part2 stayed visible,
dirty and untitled. Approved cleanups `c_01M94A679JV9FDWJFKXQ86E78E`
and `c_01M94A6GG3Q4K75ME70468B1FY` verified closure of the two
unchanged parts. Cleanup `c_01M94A6D13YQG9G0R80VFV3X5D` refused the
changed part at preflight and left it open. The launcher exited 0
with owned processes retired, the CAD slot empty and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/retained-gear-before.json` | `762495a367fb23d782916d2bb508d98677a8782be4ace0dba3ec879d2de0e332` |
| `save-proofs/retained-gear-after.json` | `65c2afbb52f46c139cd3a437c400f1d06e890ba4b21fc588905bc8a3244a0ace` |
| `save-proofs/save-set-owner-receipt.json` | `feef993be8ac1742e5836a6ff6b560aa9a46bf55cec60a50f04f08b73ef09273` |
| `save-proofs/save-set-terminal-ledger.json` | `21f3bc549ade85e246cc59c437277f586b52c328551b3a85a2981c9ac0cd17a4` |
| `save-proofs/save-set-durable-progress.json` | `5337e51e506996770a17cf0dbe561c9d91e06a03dc6d5812a8fc9b7e6e37397e` |
| `save-proofs/cleanup-1-receipt.json` | `69e40415a2017d1db351f02cc7ac54d15f9d3ffa1c38b930a46114d1b372e667` |
| `save-proofs/cleanup-2-changed-retained.json` | `f9e5a1010a992eeb8a34e7dd04506d9b83e5e11340319441024fd8255566ecb1` |
| `save-proofs/cleanup-3-receipt.json` | `3b61e8ab0c79c8e0cdb05b28615d38a5ca4b183c36ec01553476b69e9dd34dcb` |
| `isolation.json` | `732c54fcced895662e253ee9cb7001a999f0b87ac522ea58b08103ef51cc20b6` |

## Final-build R2 partial publication and retained gear on SOLIDWORKS 2026 SP0

The ordinary `set_partial_reported` cohort `e3saveset4bec53ad4b2940`
passed on the same sealed `4a1d9ea` build under
`C:\SwAgentBuild\spec10-final-native-4a1d9ea`.

Approved change `c_01M94AAP1AXJFQ0PXZGPCPKY0F` reported `partial` at
`acting`. Direct, owner, ledger and durable progress agreed that
Layout and Spur were saved and verified, and the third destination
`ChangedGear.sldprt` was `not-saved`. The receipt stopped at
`beforeSaveAs` for the exact third document reference after the
test changed its spline equation text.

Independent live reads matched the exact 25-tooth, one-body Part3
and its sketch, feature and segment identity. The X expression on
`U2 Acceptance Equation` changed from `10*t` to `t*10`. All other
captured equation fields matched. Cleanup
`c_01M94ADWVRAF93VEEFC0NZGBHY` refused that change at preflight and
left the visible, dirty, untitled gear open with both saved parts.
The launcher exited 0 and verified retirement, an empty CAD slot
and input on `Default`.

| Record relative to the run archive | SHA-256 |
| --- | --- |
| `save-proofs/save-set-owner-receipt.json` | `b60baa94c0477e504f1eb0f8d206bf213b6537e2c89b017614bc5cb88a3a8713` |
| `save-proofs/save-set-durable-progress.json` | `8517f9a367c3e588f80b92c0946d0670decb09f451a2de925e1ff783379c0052` |
| `save-proofs/save-set-terminal-ledger.json` | `b2e5190a015f4ad77704f4943d38cc76c2816aa927bed62519d8ca07419fb4c4` |
| `save-proofs/retained-gear-before.json` | `560a9e47417f6eb1eb9363e3ffa1d5bd34ea53903bcccb5ee478eadce755771f` |
| `save-proofs/retained-gear-after.json` | `2ce152e24f8164072bd9faff7007c06c5497b4247b244cdd11748145502299c4` |
| `save-proofs/cleanup-3-changed-retained.json` | `f15ce3f389a2f112076a3530318f485df9a32f4902b20b2da1d78c0b32c6500e` |
| `save-proofs/save-set-post-cleanup-inventory.json` | `9c659ddfeee42dccb213cce9dff124970612c0e0fa346ffc57dd59371d455967` |
| `isolation.json` | `430c14640d04fda0e6b7875fe0b533a24b38ad3326521351b965a6ff3e7e4631` |

## Final-build F10 native measurement and public rebuild pair

Both cases on SOLIDWORKS 2026 SP0 (`34.0.0`) ran on sealed Debug build
`4a1d9ea13f6ae33fa5102624a5a955e522981f3d`. The archive root is
`C:\SwAgentBuild\spec10-final-native-4a1d9ea`, and the staged build
manifest SHA-256 is
`c9431e73baa0534bdd85ffeb39c73fd4b2f7ea1cc958743c097f8cc68a1ec658`.

- Native `edit_rebuild_stable` in `e3saveset82d30f4432354e` verified
  job `j_01M94AFX43MD8ZHZXW5WG20MEF`. The Layout, pinion and wheel
  content digests matched before and after rebuild, during the
  verified +30°/−10° turn, after restoration, and after the full-depth
  rebuild. The measurement also verified original disk identities
  and hashes.
- Public `edit_with_spline_components` in `e3savesetb61039b3342145`
  verified gear mate change `c_01M94AKZN43JS9JG40YRNPGJ1R` and the
  separate full-depth restoring rebuild `c_01M94AN7NS2ENYD9ED8BK1B5SW`.
  Direct and durable results agreed. The native readback found an
  unsuppressed, error-free 60:20 gear mate between P-1 and W-1.
  The before and after child content hashes and saved file identities
  and hashes matched. The rebuild recorded one native sample and
  all three children as dirty.

Both launchers exited 0 with their processes retired, the CAD slot
empty and input on `Default`. The first offline `verify-rebuild-pair`
run rejected the manifest digest because Windows staging recorded it
in uppercase. The corrected reader at
`83cffb2bc7562c73441e0d59e2c5dc2ee5111c55` verified the untouched
archives and the same pinned manifest, and exited 0. Its result bound
the native measurement job to the public restoring rebuild above.


The same sealed build also passed both cases on SOLIDWORKS 2024 SP5
(`32.5.0`). Native measurement `j_01M94ASV3A2MQYMF50WYYB6MZP` verified
the +30°/−10° turn and exact content stability through restoration
and full-depth rebuild. Public edit `c_01M94AZQX8KJQ2Q2N1E8H1JSSW`
verified an unsuppressed, error-free 60:20 mate and separate restoring
rebuild `c_01M94B2484GFHMFXTAS4FC6E1W`. The before and after
protected child content and disk evidence matched. Both launchers
exited 0 with clean retirement. The corrected offline comparator
exited 0 against the same pinned build and bound the SP5
measurement and public rebuild. Both revision gates are verified.

| SOLIDWORKS | Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- | --- |
| 2026 SP0 measurement | `e3saveset82d30f4432354e` | `c33862cd2d00f410298d476d94230442b31a7f6ba70b081ebf1a29a9521b5bec` | `c6acdbc83af28bb130972feca4c35c87eded7ced58396265288c54f8f31112bc` |
| 2026 SP0 public edit | `e3savesetb61039b3342145` | `816cd00feed2ecc7a7e641228abb93437a1315d88c9e02de9fe4d7bd9576afb3` | `82d019b1a4c5be77c9a005f1d51bbdda2217d3309e9276611bf54f1e6af37902` |
| 2024 SP5 measurement | `e3saveset46eb2141889144` | `2bcc192908a6eabd83b972b1bce29e825ed6a4e52625ecb0339a736a692ad661` | `920f6b70163413a4b05e704a93dd6db2661b18d0dadd7908bc39c171c3aa9a71` |
| 2024 SP5 public edit | `e3saveset8a105d47e7f347` | `d21e9c7c49d5cecd69b81b4e3932432c63db583dfb49c7d66e4a22f8e32f7956` | `28b8d074558c93f92a6bb6531dbaf5ad92d81850111aafbd9674188cfa79b390` |

## Native measurement and public rebuild after the additive equation fix

Both native case pairs passed on sealed SW-Agent Debug build
`af6c6c61f34658e28504346ce73743b242676757`. The build manifest
SHA-256 is `886114e12284d0ad06c5ab2eb52f3343a57adeca39303ca0f17b1bea823484e5`.
Archives are under `C:\SwAgentBuild\spec10-final-native-af6c6c6`.

Each native measurement verified a +30°/−10° turn, restoration
and exact content stability through full-depth rebuild. Separate
public edits verified the 60:20 mate and the restoring full-depth
rebuild against the same approved input hashes for each revision.
The sealed `verify-rebuild-pair` command independently matched
the fixture, native job, public change and pinned provenance on
both revisions. All four launchers exited 0 with their processes
retired, the CAD slot empty and input on `Default`.

| SOLIDWORKS | Native measurement | Public gear mate | Public restoring rebuild |
| --- | --- | --- | --- |
| 2024 SP5 | `j_01M94GHGT8B3RFBAJWMMEG5SF2` | `c_01M94GQCKPZS8P9RS3N9AR00VY` | `c_01M94GSX7GSRPVNVDRMRYSEKMY` |
| 2026 SP0 | `j_01M94GZN4PNR4AXR692GXGXM44` | `c_01M94H3W4HA6YANEVDZD0506T2` | `c_01M94H55EWST4BGSV3JFCBRMXN` |

| SOLIDWORKS | Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- | --- |
| 2024 SP5 measurement | `e3saveset8e3c5e1a1a9244` | `db7c50f8fdebc56410dd9b740ccef756b4b5379440aed0b05f8f25b0f038e9de` | `307a2b38f03477616c40728cba7c06c8ff067e13de339923129402c6f51e8e56` |
| 2024 SP5 public edit | `e3savesetc683ee95343c43` | `375a90667b1494f28ed89c7ad68fcc34b6421f834b2542c96e1176ede1f034a7` | `8bb8be4fc92fb27496842a1595e5cb132b8fb73370866674c6ff5568762891c1` |
| 2026 SP0 measurement | `e3savesetc76b82474fb64e` | `fabc89271d3b9b2abace066f67b544c68d082f74f4d8d33022d031b325e37a38` | `17bcfaca1b6fee7ac83c51a4b1792b3f678915bec95725241fdd4a9446de5c0f` |
| 2026 SP0 public edit | `e3savesetee3f4ac258df41` | `6c3a49092646088816bb437532fca345b9b214f09c0e3f29f0dcd7bb734df996` | `2325cd8769585a0f330f884d510d1314280b8fea630421c3803ddef9dd901aea` |

## Native measurement and public rebuild after the active-equation fix

The final native pairs passed again on sealed SW-Agent Debug build
`eab78fdbd4e197f1129b7fb1512fdfb73d151361`, manifest SHA-256
`98036e57fbe05ab5e1f106ded91087625c635e329a7888cc4b3fbf6655e43114`.
The archive root is `C:\SwAgentBuild\spec10-final-native-eab78fd`.

The sealed `verify-rebuild-pair` command independently passed
both revisions. Each paired the native +30°/−10° turn, restoration
and full-depth content check with a separate verified public gear
mate and restoring rebuild. The verifier matched the fixture seed
hashes and candidate seal within each pair. All four launchers
exited 0 with clean private retirement, the CAD slot empty and
the input desktop on `Default`.

| SOLIDWORKS | Native measurement | Public gear mate | Public restoring rebuild |
| --- | --- | --- | --- |
| 2024 SP5 | `j_01M94JRBD6JZ19C9STZEW6XD7Q` | `c_01M94JY6D0MHEZSH3MX3GBH9WW` | `c_01M94K0M0KTSVR29CZR5XET940` |
| 2026 SP0 | `j_01M94K66X72895J3ZM4W6VE14W` | `c_01M94KAB8SC6Y6B61SE4C08FVS` | `c_01M94KBM97BS3CYPRQRJTVRYRG` |

| SOLIDWORKS | Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- | --- |
| 2024 SP5 measurement | `e3savesetc7dbd45a9b3f47` | `d78d16fef4cd47ca1d8d3eebcd37fdf7e6812cf35a3a5a51ed8fc07770bbb7a2` | `042f70fcbda0cd59514fb4a83d64cac8716fce6aab3343a03e1279858f2b0824` |
| 2024 SP5 public edit | `e3saveset148bb9c33fd24b` | `1dc546da6147db5f65562534457a19a63ab76f54aaba1a236a5b31f3aa1bb47f` | `963f3996da7a9abe65a96e1b415de3d79f0f0cbf7d90c328aacfc28903a951dd` |
| 2026 SP0 measurement | `e3savesetd6bba297deb444` | `499aa47cf46903cc9b4f4c92e45eecb74616e5f7911f8821c30f3cb89b1d8771` | `5d2222adbcb414037955daf9d71e80fd99477d6ba1bbc3733f174471ecfb6710` |
| 2026 SP0 public edit | `e3saveset012305861c9f4d` | `22bc229647752f2c0fa9b7ea76d22a21eee5a181b26926e68f56324612ed549b` | `644f7ef661e0ee3e67561a3c195d989a22e8df9a4cd6113bd9020933c2ce59ff` |

## Native edit gates for the pinned Session A equation receipt client

Both native pairs passed on sealed SW-Agent Debug build
`58c9db899d5e9df807f93ff848488fb861f4f090`, manifest SHA-256
`e4f8f4d6933e343e905cd272d3b5b3dc1f65490f2e727a9a4ea4ffaad3370604`.
The archive root is `C:\SwAgentBuild\spec10-final-native-58c9db8`.

Independent runs of the sealed `verify-rebuild-pair` command
matched each revision's seed identities and host provenance. Each
native case verified the +30°/−10° turn, restoration and
full-depth rebuild, and the corresponding public gate verified
the gear mate and restoring rebuild. All four launchers exited
0 with their processes retired, an empty CAD slot and input
on `Default`.

| SOLIDWORKS | Native measurement | Public gear mate | Public restoring rebuild |
| --- | --- | --- | --- |
| 2024 SP5 | `j_01M94MHQGYJXEHR6YGTEHGD11P` | `c_01M94MQGZJ4P544W6EKS2E16F9` | `c_01M94MSWKTEFV90A2VVQHX7RQ9` |
| 2026 SP0 | `j_01M94MZHRQPC80RJC9WFTQ1ZHC` | `c_01M94N3QR2ZRNXX13Y78VR40R1` | `c_01M94N4X81K9YD2M853WC2HW10` |

| SOLIDWORKS | Cohort | `assembly-proofs.json` SHA-256 | `isolation.json` SHA-256 |
| --- | --- | --- | --- |
| 2024 SP5 measurement | `e3savesetbe32a692c41142` | `7a087371e74dfc6d426a9b1a62bf2ba1bd66fb2988f929a630309fd73fed7069` | `8b7ebe49088536873bd97730452b3f417a06406e37ce9c6a07f6d300c397a18e` |
| 2024 SP5 public edit | `e3savesete6dbcbfc2df44e` | `fa43b98b515a2a8a3d3ae862736fbbce72cc9e22933ef232f0b7d23e6a3648ae` | `f49c4aef202474537dec8ad08c740b3da827ec9e964f0b4b0065bcd0c15d23c5` |
| 2026 SP0 measurement | `e3savesetd226438cb97946` | `7d1062b29ec5a6b4255015666496f746bdab18f60f3fe7a653bc8ef4b7ef2d3d` | `f22d9c9202e485878413f5551f79caa73e51aba99fc9b80635fe0302d10e49dd` |
| 2026 SP0 public edit | `e3saveset6061e4837f054e` | `a100572e0075b9b75835a65aaa4c4fe85b4c2e8a55dea0406b96fa38ccd71925` | `798792644bc1f1b950fa5cf3c41207cbcde7c311f5a30dd60680a5bc6f5fd431` |
