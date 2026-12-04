# SPEC/10 U3b ordinary gear cleanup qualification

The retired ordinary cohorts qualify **36 of 36 closures** for `cleanup_nine_kinds`, covering the original and edited variants of all nine gear kinds on SOLIDWORKS 2024 SP5 (32.5.0) and 2026 SP0 (34.0.0). All four heavy cases passed `cleanup_preflight_bevel`. The 35-tooth bevel and 55-tooth crown preflights took 27.663 s and 22.674 s on SP5 against deadlines of 453.797 s and 371.448 s. On SP0 they took 9.665 s and 11.351 s against deadlines of 162.492 s and 195.523 s. All four gears then closed within their act deadlines.

These runs used the ordinary approved-close route with the measurement override disabled. The [U3a timing study](10-gear-cleanup-timing.md) reports measurement-mode runs and establishes the calibration. The [owned-stop qualification](10-owned-stop.md) records the separate interruption cases.

## Evidence per ordinary case

The collector opens a scratch copy of the unrelated, saved SOLIDWORKS tutorial part `samples\tutorial\lesson1\tutor1f.sldprt` in the same CAD process. The gear is the active untitled document, and the bystander remains open through cleanup. Before and after the gear close, the bystander observations match for document identity, configuration, visibility, clean state, stamp, geometry (solid and sheet counts, volume and bounds), feature count, measured feature depth, and scratch disk SHA-256. The collector independently checks that the source bytes are unchanged. For all 36 cases the scratch and source hashes both matched `045f785073bbb2cb104bad153ec5b1c7d3ab9630777a00da5ea32229468321ca`. The collector then closes the scratch copy and checks for empty inventory and healthy status in the same worker and CAD process generations.

Each case exercised the real tray **Close** confirmation through the development approval driver. The driver waited for the armed dialog, and its change ID and plan hash matched the confirmation ledger and the direct cleanup receipt. The direct receipt, durable change and owner replay agreed on the phase timings. The verifier matched the exact owned artifact to its originating capture, the closed disposition and the retained native checkpoint. The journal records the final checkpoint byte validation before close. The result recorded normal input release.

Preflight did one structural-content read and zero native geometry matches. The four act geometry matches covered the initial originating recheck, the reopened native copy, the live part after checkpointing, and the originating comparison before close. The act journals include the native copy save and reopen, content comparisons, checkpoint byte validation, final reference checks, close and verified closure.

Each preflight and act had its own compute deadline. For one gear, the deadline in milliseconds is `min(600_000, ceil(16 × (readContent + captureGeometry) + 30_000))`, using the final complete originating ownership capture. The offline judge reconstructs that cost, checks it against the capture index and verifies both journal allowances. The tables show the capture sum, the independently applied allowance for each phase and actual worker time from each phase's journal. Times exclude queue and approval wait. Every listed phase finished within its allowance, and each act completed without a cooperative stop.

## Archive and receipts

Raw evidence is under `C:\SwAgentBuild\spec10-u3b-matrix-prep`. The ordinary runs used the frozen Windows Debug Smoke build from `06d8e3da6980700af330fda0bd4efbb9ff01e35d`. The binary and source pins are in `C:\SwAgentBuild\spec10-u3b4-force-live\pins.json` (SHA-256 `ca15b5e17e9817a9c67525cbe098509676025466ca5251dde30dad59bfbc9343`). The archived aggregate `ordinary-06d8e3d-36.json` (SHA-256 `d1027837eeb49da790262c4f5b4334ae35b6a9aa84a7b385d5db7f06a26618d5`) was reproduced byte for byte by rerunning `verify-multi-cohort.py` against all 18 retired roots with full coverage required and the same pins. It indexes each verdict SHA-256, artifact reference, creation and cleanup change IDs, and capture, preflight and act queue job IDs. Run plan, manifest, launch, teardown and, for complete cohorts, collector terminal hashes are indexed per cohort.

After retiring CAD, the stock Windows EndToEnd suite on the exact `06d8e3d` build passed all 26 tests with zero skipped (`test-EndToEnd-cad-free.log`, SHA-256 `6518db36bf9c06d2cecc381d68e9ce859669eaafd4a71ad072acf8335fed3fff`).

The first SP5 cohort retired after the free-physical-memory guard triggered during its sixth case, the edited crown. Its verified five-case prefix counts because the archive proves a clean teardown, identifies the first interrupted attempt and shows that later cases never launched. The interrupted crown earns no row from that cohort. A separately retired cohort completed it. The other 17 cohorts have successful collector terminal witnesses. Across all 18 roots, teardown reports empty tracked process sets before and after and the original `Default` input desktop restored. Each root used a distinct CAD process generation and private instance.

SP5 archive root names begin with `ordinary-06d8e3d-2024`. SP0 archive root names begin with `ordinary-06d8e3d-2026`. The cohort column gives any suffix, and the case directory is `<fixture>-<variant>`. Within it, `judged-timing.json` ties the worker results to the change ID and the archived queue jobs.

### SOLIDWORKS 2024 SP5 (32.5.0)

| Fixture | Variant | Teeth | Cohort suffix | Capture (s) | Deadline each (s) | Preflight actual (s) | Act actual (s) | Cleanup change |
| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `bevel` | edited | 35 | — | 26.487 | 453.797 | 27.663 | 183.272 | `c_01M900H04RXHGS9Q6CBQCAYBVD` |
| `bevel` | original | 20 | — | 24.449 | 421.180 | 25.708 | 189.031 | `c_01M90173XB9VK8Y6E9NDWHKEAJ` |
| `crown` | edited | 55 | -crown-solo-a | 21.340 | 371.448 | 22.674 | 125.862 | `c_01M90275S03550SP0YABVFX2W6` |
| `crown` | original | 40 | — | 27.444 | 469.109 | 27.505 | 140.262 | `c_01M901GXP4FXRDHH8MN4T0AMN0` |
| `helical` | edited | 40 | -helical | 9.595 | 183.523 | 10.159 | 85.638 | `c_01M9031FERRT8CR6PYX1YF8HFP` |
| `helical` | original | 25 | -helical | 12.315 | 227.042 | 11.088 | 88.083 | `c_01M902VYQ9VTK1T13HE6ANCPD4` |
| `herringbone_grooved` | edited | 40 | -herringbone | 10.128 | 192.047 | 10.811 | 83.788 | `c_01M903YZZ41D49Z32VWPGFZPK8` |
| `herringbone_grooved` | original | 25 | -herringbone | 11.039 | 206.627 | 10.994 | 83.831 | `c_01M903SA47A9Y841E0XT79ZGFC` |
| `printed_dflat` | edited | 40 | -printed | 8.461 | 165.381 | 9.232 | 67.571 | `c_01M904H012R086Q61YM5JY5NRN` |
| `printed_dflat` | original | 25 | -printed | 8.969 | 173.497 | 9.263 | 70.114 | `c_01M904CK7NS1D726TP8T60NT7W` |
| `ring_internal` | edited | 75 | -ring | 8.630 | 168.088 | 8.824 | 84.289 | `c_01M905025MPNAE1MB772NFYN0R` |
| `ring_internal` | original | 60 | -ring | 10.886 | 204.183 | 9.754 | 79.049 | `c_01M904VC9ZQJEJM4W7ZD649E9T` |
| `spur_arcs` | edited | 40 | -arcs | 11.160 | 208.560 | 10.807 | 54.591 | `c_01M905W55VCWWWCG0B9056JFBY` |
| `spur_arcs` | original | 25 | -arcs | 11.240 | 209.835 | 12.894 | 63.122 | `c_01M905QF7H4WGQF833CGXTYX6Y` |
| `spur_involute` | edited | 40 | — | 10.591 | 199.457 | 10.012 | 97.465 | `c_01M900YRQV4AD2T9PC6FY3N052` |
| `spur_involute` | original | 25 | — | 9.842 | 187.468 | 10.550 | 73.537 | `c_01M900SEVWNCWNT8TDDG5ESCPG` |
| `spur_shifted` | edited | 29 | -shifted | 8.244 | 161.912 | 9.129 | 74.497 | `c_01M9065NJVKPCR5SDEB30Z77QG` |
| `spur_shifted` | original | 14 | -shifted | 9.575 | 183.199 | 9.766 | 48.661 | `c_01M9061WPHXR1D5TR6HTVSZ481` |

### SOLIDWORKS 2026 SP0 (34.0.0)

| Fixture | Variant | Teeth | Cohort suffix | Capture (s) | Deadline each (s) | Preflight actual (s) | Act actual (s) | Cleanup change |
| --- | --- | ---: | --- | ---: | ---: | ---: | ---: | --- |
| `bevel` | edited | 35 | -bevel-edited | 8.281 | 162.492 | 9.665 | 79.342 | `c_01M906YQB5BZZCQ73YP9VGW9MQ` |
| `bevel` | original | 20 | -heavy-originals | 8.593 | 167.490 | 9.312 | 72.141 | `c_01M907GG91GY6WE6SMDJAKDR55` |
| `crown` | edited | 55 | -crown-edited | 10.345 | 195.523 | 11.351 | 77.273 | `c_01M906JF0VD0ZMBQ415R46F5XT` |
| `crown` | original | 40 | -heavy-originals | 9.201 | 177.218 | 8.791 | 54.326 | `c_01M907BESPJ7W824KDXZ72AZ3A` |
| `helical` | edited | 40 | -helical | 3.602 | 87.629 | 4.307 | 37.637 | `c_01M9084X4SGAFTT3SXFT4S0B9Y` |
| `helical` | original | 25 | -helical | 4.418 | 100.691 | 3.879 | 32.836 | `c_01M908288ZJMAW8D3MJ917AXSJ` |
| `herringbone_grooved` | edited | 40 | -herringbone | 3.748 | 89.970 | 4.241 | 45.992 | `c_01M908TER4CGMES17C0BQWNP1W` |
| `herringbone_grooved` | original | 25 | -herringbone | 4.324 | 99.192 | 4.333 | 39.410 | `c_01M908QD8FZE6BM8QSDJWXEJP6` |
| `printed_dflat` | edited | 40 | -printed | 3.295 | 82.719 | 3.586 | 29.726 | `c_01M909HGN0J62411QC4D8C1WRC` |
| `printed_dflat` | original | 25 | -printed | 3.662 | 88.585 | 3.964 | 30.109 | `c_01M909F4MKW1J7JP94XKQ9BWVG` |
| `ring_internal` | edited | 75 | -ring | 3.229 | 81.663 | 3.458 | 40.752 | `c_01M909X11D1YGJTQY2JM9332E7` |
| `ring_internal` | original | 60 | -ring | 3.239 | 81.823 | 3.934 | 37.442 | `c_01M909TCAYH9NBPNQRM9XJ5GAS` |
| `spur_arcs` | edited | 40 | -arcs | 3.741 | 89.857 | 3.895 | 23.851 | `c_01M90AKC5CQYFFQW5KM1YWP76G` |
| `spur_arcs` | original | 25 | -arcs | 4.324 | 99.182 | 4.222 | 23.674 | `c_01M90AH7VWJSNEP22RGS9Q78RZ` |
| `spur_involute` | edited | 40 | -involute | 2.924 | 76.786 | 3.151 | 30.957 | `c_01M907WKDF0BFWCHZK8MKZQCVK` |
| `spur_involute` | original | 25 | -involute | 3.312 | 82.992 | 3.930 | 34.606 | `c_01M907T4PFGDGQ9PK0CWMGWG0P` |
| `spur_shifted` | edited | 29 | -shifted | 3.090 | 79.438 | 3.396 | 26.949 | `c_01M90AYDHY50A31K73R2D6M188` |
| `spur_shifted` | original | 14 | -shifted | 3.231 | 81.689 | 3.536 | 20.058 | `c_01M90AWEW01X0PDN7GQWYW9H0F` |

## Changed gear stays open

A separate ordinary-deadline SP5 control exercised `cleanup_changed_stays` on the reviewed Windows Debug rebuild `1814a18`. Its archive is `changed-tooth-25-to-40-sp5\spur_arcs-original` under the same evidence root. The original arcs spur creation was `c_01M8ZYXZHXHWRQWT0ZYE4DTF4F`. The live edit `c_01M8ZYZW2EBFSJPKDAXRYM7XNW` set the tooth-count equation from 25 to 40, rebuilt and verified the value. The durable live-edit plan and verified result bind the same dirty untitled part `document:8edd1693679343f881fd731a323e5add`. The observed document stamp changed from 138 to 158. Independent geometry showed that solid volume grew from approximately 9.7413 × 10⁻⁶ to 2.6687 × 10⁻⁵ m³, with changed XY bounds.

Cleanup `c_01M8ZZ1ATC08AMFGXN17KNKR78` refused in preflight and named the retained artifact `artifact:bac9d77808c747fa930b58728665a82f`, reporting that its live state had changed since creation. The only cleanup queue job, `j_01M8ZZ1ATRCC3H2A3BJ5BD95WT`, was the preflight. The durable cleanup stages were queued, preflight and done. No cleanup approval, backup or act occurred. The changed gear stayed open as the sole dirty untitled part, with identical native state and geometry before and after refusal. The edit's own checked backup belongs to the live edit.

The online collector stopped at its `after_refusal == modified` assertion because each observation carried its own queue job ID. Its final-inventory assertion also failed because the interrupted check had yet to populate the expected list. The archive contains neither a successful collector terminal nor the planned `mutation-after-refusal.json` and `mutation-verified.json` files.

An independent, offline review of the archived production refusal compared the native fields in `mutation-geometry-after-edit.json` and `mutation-geometry-after-refusal.json`. Both files contain the document state and geometry and are byte-identical (SHA-256 `047f495efdb2af407490f650ba2745777d54b7565190e5b6ecc76f25408c67d6`). The final native inventory corroborates the single retained part. The direct refusal and owner replay are byte-identical (SHA-256 `fc6f2043e0cae6eb04ba0b5b6939145858909e4bf434952e9d917c15bfd438fe`). This separate control contributes zero ordinary closures. A corrected online collector has yet to rerun this SP5 case.
