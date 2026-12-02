# Gear cleanup timing

SPEC/10 U3a measured 18 of 18 planned approved cleanup acts on SOLIDWORKS 2026 SP0. The 18 SOLIDWORKS 2024 SP5 measurements are pending because that installation was in active use.

The runs used SW-Agent Debug commit `a26c39e8004a60a622f96fe2e3573493d0cd454f` and the Gear Generator fixtures at `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. The bridge, worker and SOLIDWORKS shared an unswitched private desktop. The worker could attach only to the exact test process generation. The default input desktop and the pre-existing SOLIDWORKS 2024 process generation were preserved. The evidence checker stopped after the original involute spur because the close call site had been renamed. The first result was rechecked, and subsequent cases used a fresh private generation with identical binaries.

The portable evidence includes software digests, phase job IDs, completed call sites and SHA-256 for the raw journals and receipts. It records queue worker duration, journal worker duration and request wall time separately. Raw locators are relative to the Windows evidence root. The original run plans split the adjacent commit and tree hashes one character late. Both runs used the same pinned binary hashes, and the portable data records the commit and tree verified directly in Git. [SP0 timing data](10-gear-cleanup-timing-sp0.json)

## Current U1 baseline and historical comparison

Before enabling U3a timing, the installed U1 build closed three private SP0 control parts within the 120-second act deadline. The first setup attempt used the background launch option and produced an invisible part, so it did not reach cleanup. The rows below use the normal-window launch on the private desktop.

| Fixture | Preflight (s) | Act (s) | Request wall (s) | Cleanup change |
| --- | --- | --- | --- | --- |
| bevel-original | 10.939 | 100.261 | 113.333 | `c_01M8W71RDNP01P5WPE28J6T3X1` |
| bevel-edited | 9.123 | 86.071 | 97.236 | `c_01M8W79NBPAYFYN3MYB0ZR79D0` |
| crown-edited | 11.779 | 87.060 | 100.856 | `c_01M8W7F0VFE170J62EJT6P4FEM` |

The historical SP0 run reached 120 seconds during the act for both bevel and both crown parts. The historical SP5 run reached 120 seconds during backup for both bevel parts and during the act for both crown parts. Those observations use the earlier companion build. [SP0 issue record](https://github.com/M0ooBot/SW-Agent/issues/21#issuecomment-7328248466) · [SP5 issue record](https://github.com/M0ooBot/SW-Agent/issues/21#issuecomment-7329790558)

## SOLIDWORKS 2026 SP0 (34.0.0)

Each row uses the unchanged proof, tray approval, verified native recovery copy and exact-document closure. An independent read confirmed the listed tooth count. The Debug setting gave preflight and act separate 600-second compute deadlines. Capture content and geometry are child timings of the creation witness. Preflight and act use queue-recorded worker elapsed time. Request wall includes approval, dispatch and response. Journal I/O is shown separately in milliseconds.

| Fixture | Variant | Teeth | Capture content (s) | Capture geometry (s) | Preflight (s) | Act (s) | Request wall (s) | Journal I/O (capture / preflight / act, ms) | Cleanup change | Outcome |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| bevel | original | 20 | 8.943 | 0.014 | 8.026 | 79.885 | 89.925 | 3.292 / 1.214 / 5.960 | `c_01M8W83EXY1HKE4ZE52YRVATCE` | Verified closed |
| bevel | edited | 35 | 9.107 | 0.024 | 8.616 | 87.554 | 98.226 | 3.235 / 1.337 / 6.320 | `c_01M8W89RTSKANE62KVGJB8S7Z4` | Verified closed |
| crown | original | 40 | 8.383 | 0.015 | 9.565 | 66.004 | 77.605 | 3.268 / 1.161 / 5.725 | `c_01M8W8EAEMFF8HZ2Z09ZKFMBHQ` | Verified closed |
| crown | edited | 55 | 9.544 | 0.018 | 10.593 | 74.403 | 87.035 | 0.682 / 1.306 / 4.226 | `c_01M8W8JBY31J24VJ32PNFBJHQE` | Verified closed |
| helical | original | 25 | 4.496 | 0.013 | 4.012 | 36.176 | 42.101 | 0.723 / 1.095 / 3.288 | `c_01M8W8P5PZ3JD8TZ8XCDHN8Y6A` | Verified closed |
| helical | edited | 40 | 3.600 | 0.020 | 4.469 | 43.333 | 49.834 | 3.276 / 1.301 / 5.945 | `c_01M8W8RN81DWP3CYHQB9W12MEV` | Verified closed |
| herringbone_grooved | original | 25 | 4.771 | 0.031 | 5.629 | 44.965 | 52.628 | 3.318 / 3.850 / 3.351 | `c_01M8W8VKXXKY9HE9F4B6W5J4V4` | Verified closed |
| herringbone_grooved | edited | 40 | 4.193 | 0.024 | 6.785 | 52.582 | 61.406 | 3.342 / 1.113 / 2.836 | `c_01M8W8YQAMAYWBB92RRDT303KG` | Verified closed |
| printed_dflat | original | 25 | 3.634 | 0.013 | 3.065 | 30.302 | 35.395 | 0.716 / 0.939 / 5.202 | `c_01M8W91J801R3RPPD77H4Q15CB` | Verified closed |
| printed_dflat | edited | 40 | 3.203 | 0.016 | 4.252 | 38.042 | 44.211 | 3.248 / 1.107 / 3.156 | `c_01M8W93KWHNT4Q0SN9NRBSNJJP` | Verified closed |
| ring_internal | original | 60 | 3.407 | 0.023 | 7.152 | 42.259 | 51.432 | 3.523 / 1.123 / 6.204 | `c_01M8W95T5YJAP4Q4GHJXW0W67A` | Verified closed |
| ring_internal | edited | 75 | 3.361 | 0.026 | 6.166 | 45.638 | 53.821 | 3.173 / 1.049 / 6.082 | `c_01M8W98F71JQEB497KGPZTQZM3` | Verified closed |
| spur_arcs | original | 25 | 4.213 | 0.017 | 3.801 | 28.069 | 33.881 | 0.663 / 1.154 / 5.533 | `c_01M8W9B42KTPEA1JZTW0QYSE18` | Verified closed |
| spur_arcs | edited | 40 | 3.707 | 0.017 | 5.274 | 32.989 | 40.288 | 3.235 / 1.146 / 3.492 | `c_01M8W9D46ZKZ2FV4H2490JB9D6` | Verified closed |
| spur_involute | original | 25 | 3.768 | 0.016 | 3.568 | 34.887 | 40.419 | 3.512 / 1.463 / 4.099 | `c_01M8W7T8K5P6ZAC1QV5198YHGJ` | Verified closed |
| spur_involute | edited | 40 | 3.145 | 0.016 | 5.257 | 36.679 | 43.902 | 3.544 / 1.419 / 4.504 | `c_01M8W7YRVRD0AY0CJC9E47W3GE` | Verified closed |
| spur_shifted | original | 14 | 3.059 | 0.014 | 3.625 | 26.712 | 32.366 | 3.381 / 0.910 / 3.215 | `c_01M8W9F8BGA13BFSWR23C8QH63` | Verified closed |
| spur_shifted | edited | 29 | 3.072 | 0.012 | 3.845 | 32.722 | 38.572 | 3.353 / 3.667 / 3.095 | `c_01M8W9H7EZ523MSNV4BV0BMN8X` | Verified closed |

The longest preflight was 10.593 s (crown, edited). The longest act was 87.554 s (bevel, edited).

The full-support identity rereads appear in 13 of 18 checkpoint comparisons. The portable data records each reread.

The next table groups selected act call sites. Parent scopes overlap their children, including checkpoint, checkpoint validation and content reads. A dash indicates the call site did not run.

| Fixture | Variant | Checkpoint (s) | Save copy (s) | Reopen (s) | Content reads (s) | Checkpoint validation (s) | Coincidence (s) | Directed differences (s) | Intersection (s) | Close / verify (s) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| bevel | original | 45.309 | 0.250 | 1.927 | 74.561 | 9.572 | 0.553 | 1.131 | 0.571 | 0.172 / 0.071 |
| bevel | edited | 50.021 | 0.293 | 1.733 | 80.473 | 8.023 | 0.916 | 2.108 | 1.066 | 0.161 / 0.074 |
| crown | original | 30.190 | 0.272 | 0.130 | 59.395 | 7.853 | 0.705 | 3.044 | 1.569 | 0.134 / 0.057 |
| crown | edited | 31.284 | 0.279 | 0.125 | 60.703 | 9.446 | 1.177 | 5.480 | 5.587 | 0.181 / 0.077 |
| helical | original | 19.707 | 0.264 | 0.211 | 31.303 | 3.642 | 0.666 | 1.858 | 0.921 | 0.139 / 0.162 |
| helical | edited | 23.102 | 0.382 | 0.211 | 35.721 | 3.715 | 0.888 | 3.455 | 1.715 | 0.165 / 0.071 |
| herringbone_grooved | original | 23.733 | 0.327 | 0.235 | 36.209 | 4.309 | 1.283 | 3.966 | 1.952 | 0.227 / 0.071 |
| herringbone_grooved | edited | 26.932 | 0.450 | 0.247 | 37.294 | 3.910 | 1.796 | 7.810 | 3.819 | 0.179 / 0.091 |
| printed_dflat | original | 17.133 | 0.249 | 0.169 | 28.773 | 3.526 | 0.288 | — | — | 0.147 / 0.063 |
| printed_dflat | edited | 19.971 | 0.267 | 0.132 | 32.616 | 3.976 | 0.515 | 2.381 | 1.177 | 0.118 / 0.065 |
| ring_internal | original | 22.790 | 0.323 | 0.128 | 30.582 | 3.125 | 0.810 | 4.716 | 4.661 | 0.246 / 0.079 |
| ring_internal | edited | 23.505 | 0.304 | 0.142 | 29.415 | 3.117 | 0.937 | 7.002 | 6.888 | 0.143 / 0.070 |
| spur_arcs | original | 12.073 | 0.262 | 0.124 | 25.180 | 3.888 | 0.323 | 0.917 | 0.416 | 0.172 / 0.069 |
| spur_arcs | edited | 14.075 | 0.276 | 0.136 | 28.567 | 4.065 | 0.666 | 1.617 | 0.807 | 0.163 / 0.068 |
| spur_involute | original | 18.829 | 0.279 | 0.153 | 30.782 | 3.452 | 0.538 | 1.357 | 0.642 | 0.267 / 0.074 |
| spur_involute | edited | 20.398 | 0.257 | 0.300 | 29.628 | 3.178 | 0.533 | 2.431 | 2.442 | 0.182 / 0.071 |
| spur_shifted | original | 11.288 | 0.242 | 0.138 | 24.361 | 4.817 | 0.163 | 0.631 | 0.313 | 0.114 / 0.053 |
| spur_shifted | edited | 18.089 | 0.320 | 0.130 | 28.573 | 3.060 | 0.478 | 1.498 | 0.748 | 0.151 / 0.091 |


## What the 2026 measurements show

All 18 parts closed and passed verification. The 55-tooth crown had the longest preflight at 10.593 s. The 35-tooth bevel had the longest act at 87.554 s and the longest end-to-end request at 98.226 s. Its individual content reads took 80.473 s in total. The same reads took 74.561 s of the 79.885 s act on the 20-tooth bevel. Each fixture variant was measured once on this build.

An independent audit matched 1,580 call records to 54 raw journals and checked the receipt and reported tooth count for every closure. The records comprise 126 creation, 271 preflight and 1,183 act calls. Thirteen fixtures needed both extra content reads to compare a reopened copy after rebasing its support. The other five passed the initial comparison. The runs exercised the identity, directed difference and intersection paths. Journal writes totaled at most 10.892 ms across all three phases of a fixture.

The SP5 measurements remain open. SPEC/10 places the cleanup design decision after both revisions have been measured.

## Refusal and interrupted cleanup on 34.0.0

| Case | Cleanup change | Durable result |
| --- | --- | --- |
| Changed owned part | `c_01M8W9PS9P4XSA088KEXET7DBM` | The document's update stamp moved from 102 to 104. Preflight timed its inspection, refused the change and ended before dispatching an act. |
| Worker interrupted during an approved cleanup | `c_01M8W9NE6Y3ERQTBBJ3DMAYRFX` | The receipt retained 39 completed act timings, identified `beforeClose.readValidationContent` as in progress and recorded zero verified closures. The interrupted call has no elapsed duration. |

Both immediate responses agreed with the subsequent `sw_change` readbacks. The interruption targeted only the private worker. Teardown confirmed the prior CAD process generation and input desktop. Raw evidence hashes and phase job IDs are in the [failure timing data](10-gear-cleanup-failure-timing-sp0.json). Its raw paths are relative to the archived `failure-timing-u371452831` run.
