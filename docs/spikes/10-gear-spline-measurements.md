# SPEC/10 U2 gear spline measurements

## SolidWorks 2024 SP5 baseline refusal

On 2026-12-04, a private SolidWorks `32.5.0` session started with zero open documents. The fixture driver built a layout, a spur involute gear, and a helical gear using the pinned Gear Generator source at `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. One armed tray review approved the ordered first-save set. Its plan hash matched the terminal owner receipt for change `c_01M8ZQH4Z3W81XVPFG3384NSY2`.

The `first-native-save-set` preflight succeeded. The act receipt reported `query_failed`, `outcome: partial`, and `requestedWriteCompleted: false`, with the message “Sketch 'Tooth Space Sketch' includes a spline segment whose live geometry cannot be verified.” Layout had been saved and verified against the reopened native file. Its receipt recorded a length of 55,868 bytes and SHA-256 `9136c34433b245d155a1d9650ba0c70e354037e5ac9ba8a6f7ebee59563e8424`. Layout was the sole native output present at inspection. The owner receipt marked Spur and Helical `not-saved`. Final inventory showed a clean saved Layout and two dirty untitled parts. All three health rows reported no sketch edit, rollback, rebuild requirement, or document problems. This reproduced [the Session A refusal](10-session-a-baseline.md) on an independent three-part fixture.

## Exploratory non-copy save on SolidWorks 2024 SP5

A separate private `32.5.0` session built the same spur and helical fixtures. For each gear, the development diagnostic captured Exact live content and raw parameter endpoints, took a disposable native backup, and issued a non-copy `SaveAs` on the active owned part. Each receipt retained the same live document reference through the save, reported a clean saved part, and confirmed that bystanders were preserved. The four reported native paths, including the two backups, existed at inspection. Before/after content strings and the raw endpoint arrays, including their IEEE 754 bit patterns, matched exactly in both receipts. Each array contained repeated observations of `Tooth Space Sketch`.

| Fixture | Equation parameter pairs (observations) | Native curve parameter pairs (observations) |
| --- | --- | --- |
| Spur involute | `[0, 0]` (16) | `[0, 1]` (4), `[0.017463299453665874, 0.9106784868692028]` (12) |
| Helical | `[0, 0]` (16) | `[0, 1]` (4), `[0.03125237545012703, 0.9119320386501176]` (12) |

These measurements are exploratory pending the identity-bound runs for U2.1. U2.10 requires separate readings after the full assembly rebuild and the turn drive.

## Reproduction and receipts

Use the Windows Debug Smoke build with the production shim and the pinned Gear Generator source and development bundle. Launch the target revision on a private study desktop with an empty CAD session and ordinary compute settings. From Windows, run [the fixture driver](../../tools/e3-gear-spline-save-set.py) with `--mode baseline` or `--mode measure`, `--app <Smoke bin>`, `--instance <private instance>`, `--data-root <private data root>`, `--pid <CAD PID>`, `--ticks <CAD UTC start ticks>`, `--revision <API revision>`, `--gear <pinned source>`, `--evidence <new receipt directory>`, and `--disposable`. The modes require separate cohorts and fresh destinations. The baseline mode exit of zero means the expected refusal and surviving state matched its assertions.

The local evidence root is `C:\SwAgentBuild\spec10-u2-baseline`. Both archives record the driver SHA-256 `08e2228734837caebdbebb2cf02e472ab26db5cb4474026d2ebffbae91d2b732` in `proofs-summary.json`. The per-run `manifest.json` and hash manifests identify the process and inputs. Both `isolation.json` files show the input desktop stayed `Default`, the private CAD slot was empty before and after, and the owned processes exited.

| Run | Receipt under `save-proofs` | SHA-256 |
| --- | --- | --- |
| `e3saveset96265f62511744` | `save-set-approval.json` | `a47d98be346335f36bc38ea90ea7f6c7bcb41b78a8e2b219e9ebc36e62e9b8df` |
| Same | `save-set-owner-receipt.json` | `82b87884b24d79f4db5a242a53a89c83f06c9cd0dabc1717512d068dab51c2d6` |
| Same | `summary.json` | `d121185691f4b19a245241454c279c6d79f42b5435a24ca6e58f1e5e29032e56` |
| `e3saveset303852e5888f4f` | `Spur-noncopy.json` | `357b2847b8bfa0deaefb751ddd6bd5b9964f953064c947fffea2715618c06cba` |
| Same | `Helical-noncopy.json` | `243e2476f113d9eb4a4f3bafce920135aa84ad09a9aa377a0b2f0b1693770945` |
