# Session A baseline on SolidWorks 2024 SP5

The pinned Gear Generator Session A driver reproduced [issue #22](https://github.com/M0ooBot/SW-Agent/issues/22) on installed SolidWorks 2024 SP5 (API revision `32.5.0`). The driver used Gear Generator `8a2558daf2c869eec87fa159926f3ada30a1d8c8` and the integrated Windows Debug bridge, worker and shim built from `a26c39e`. The product source was unchanged at merged main `f325fa2f2c830e77df94f21c96c5be4d58f256ac`. The six-DLL development bundle was built in Release from the pinned Gear Generator source against that worker's references and SolidWorks 2024 interop. Its hashes and the complete binary input hashes are in `input-sha256.json` beside the receipts.

| Pinned input | SHA-256 |
| --- | --- |
| `m2_session_a.py` | `bf38fb7d70ec8d11ddf92d24dd984d627ae7187507f924ecec8f3da462ea3ecd` |
| `SwAgent.Bridge.dll` | `b0133ad0cd2550bb87cf280e379cf4924109750b3da34a77030c4baad7643118` |
| `SwAgent.Host.dll` | `a90d447bfbcfc256df398b1b2aec8d6ca7c7c3b983cd6308d9711015cd38dd0c` |
| `SwAgent.Shim.exe` | `dded582577c4db01932c4dcda9c9a5d4bdab2f72f9a9136a360fb3947d0c2470` |

## Approved first-save set

The private test started with zero open documents. The original driver built and independently described three distinct visible owned untitled parts. One WPF review approved their ordered native destinations with overwrite disabled. Its plan SHA-256 was `803f7553a93b199c71eafc3c98c94c4fc20f3abe590a38671f97ec73d9812aa5` and matched the terminal owner readback.

| Planned file | Originating change | Independent live-document readback |
| --- | --- | --- |
| `Layout.sldprt` | `c_01M8YSYQS4TPX4RR6WXF526R0A` | The worker verified the reopened file. The later live read found Layout clean and visible at its saved path. |
| `P.sldprt` | `c_01M8YSZ16DTSAY90J3MWZD3S11` | Unsaved, visible and still untitled under the same document reference. |
| `W.sldprt` | `c_01M8YSZY4F6781AMSF7XPWZF9P` | Unsaved, visible and still untitled under the same document reference. |

Change `c_01M8YT11QS0EE576V16H9EC4B2` reached `first-native-save-set` at `acting`. Preflight job `j_01M8YT11R5N65HQ3KXHG2SQX5K` passed. Act job `j_01M8YT14NY61RY1W774DPQ7VCT` returned `query_failed`, `outcome: partial`, and `requestedWriteCompleted: false`.

> Sketch 'Tooth Space Sketch' includes a spline segment whose live geometry cannot be verified.

The layout was the only native output present. The worker verified the saved layout as SHA-256 `498644b414f25c9b520002dd671af04fed98c2a8da636df346811f77be5ba85d`. The refusal occurred on the pinion before its native save. The wheel's save did not run. The driver stopped with exit code 1 and reached no assembly creation, mate, interference, turn, or assembly save stage.

The owning MCP session read back the change and all three artifact documents. The worker generation stayed stable, and the health read found no open sketch edit, rollback, rebuild requirement, or document problems. The prompt and command flags remained false. The private cohort used ordinary compute settings and remained off the Windows input desktop. Teardown verified that its CAD and worker processes had exited. Only disposable fixture documents were present.

## Evidence

Paths below are relative to `C:\SwAgentBuild\spec10-u2-baseline\u2a-102bccac`. The portable summary lists the raw receipt digests and document reference continuity. The temporary service credentials were removed and excluded from the archive.

| Receipt | SHA-256 |
| --- | --- |
| `portable-summary.json` | `c629b1892e02e81c5d5442a47129271dc3aee2e6d0ed3dffd45d3b75662ce862` |
| `session-a.jsonl` | `2c16f086aa57a45df0417d84a69dbdd78332cf579dc78d1fdcbe87fa8e26313d` |
| `pre-approval.json` | `17249d83290ee4dd6ceadb1df36dadd5eab652b110bf1bcb8d94524098d15bfd` |
| `approval.json` | `c1a85b434ba1cbb6b86908e7ca4001439ddb577abb2a0f00a39452e387da5908` |
| `owner-sw-change.json` | `6cced37d04ffce249adf6157ca2774c478e359241ce17436b4b1775b5a8770e4` |
| `terminal-ledger.json` | `d8f4c73de78e7f2ef070953dce8541ca7148e715bf9b134db088f673284ec6ad` |
| `retained-document-readback.json` | `e77336448ff14b0b56fb0d2c6aa487e3fd1c55dbcb8cb631486860c8887f48b5` |
| `retained-health.json` | `833131bb54b45a9faa923c13878df355d22bf4e28ca3ef28d785cb01f2c37e98` |
| `isolation.json` | `73e3076abc78104b8a27764ccd3b651aeb49a54c0e0922459ea5cdf655bb6009` |
