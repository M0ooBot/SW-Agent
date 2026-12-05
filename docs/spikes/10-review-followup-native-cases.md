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
