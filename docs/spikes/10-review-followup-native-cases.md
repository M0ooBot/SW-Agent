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
