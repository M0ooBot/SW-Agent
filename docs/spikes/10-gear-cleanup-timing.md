# Gear cleanup timing

SPEC/10 U3a verified 18 of 18 approved cleanup acts on SOLIDWORKS 2026 SP0 and 18 of 18 on 2024 SP5. Each revision covers nine original and nine edited gear fixtures.

The SP0 runs used SW-Agent Debug commit `a26c39e8004a60a622f96fe2e3573493d0cd454f` and the Gear Generator fixtures at `8a2558daf2c869eec87fa159926f3ada30a1d8c8`. The bridge, worker and SOLIDWORKS shared an unswitched private desktop. The worker could attach only to the exact test process generation. The default input desktop and the pre-existing SOLIDWORKS 2024 process generation were preserved. The evidence checker stopped after the original involute spur because the close call site had been renamed. The first result was rechecked, and subsequent cases used a fresh private generation with identical binaries.

The portable evidence includes software digests, phase job IDs, completed call sites and SHA-256 for the raw journals and receipts. It records queue worker duration, journal worker duration and request wall time separately. Raw locators are relative to the Windows evidence root. The original SP0 run plans split the adjacent commit and tree hashes one character late. Both runs used the same pinned binary hashes, and the portable data records the commit and tree verified directly in Git. [SP0 timing data](10-gear-cleanup-timing-sp0.json)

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


## Refusal and interrupted cleanup on 34.0.0

| Case | Cleanup change | Durable result |
| --- | --- | --- |
| Changed owned part | `c_01M8W9PS9P4XSA088KEXET7DBM` | The document's update stamp moved from 102 to 104. Preflight timed its inspection, refused the change and ended before dispatching an act. |
| Worker interrupted during an approved cleanup | `c_01M8W9NE6Y3ERQTBBJ3DMAYRFX` | The receipt retained 39 completed act timings, identified `beforeClose.readValidationContent` as in progress and recorded zero verified closures. The interrupted call has no elapsed duration. |

Both immediate responses agreed with the subsequent `sw_change` readbacks. The interruption targeted only the private worker. Teardown confirmed the prior CAD process generation and input desktop. Raw evidence hashes and phase job IDs are in the [failure timing data](10-gear-cleanup-failure-timing-sp0.json). Its raw paths are relative to the archived `failure-timing-u371452831` run.

## SOLIDWORKS 2024 SP5 (32.5.0)

The installed U1 SP5 control used the edited crown at 55 teeth with its normal 120-second act deadline. Cleanup returned partial at acting (timeout). The preflight worker took 18.364 s, the act queue recorded 120.077 s, and the request wall time was 140.268 s. The private inventory still showed 1 open document before teardown. The raw receipt is indexed in the SP5 data.

The SP5 run used the same reviewed Debug binaries and Gear Generator fixtures as the SP0 run. An isolated worker attached to the pinned SP5 process on the unswitched private desktop. Each verified act used the actual tray approval, verified its recovery copy and closed the exact owned document. The worker and SolidWorks verification found an empty document inventory after each verified case. Preflight and act each had the 600-second Debug measurement deadline. Raw receipt and journal SHA-256, elapsed times and job identities are in the portable data. [SP5 timing data](10-gear-cleanup-timing-sp5.json)

| Fixture | Variant | Teeth | Capture content (s) | Capture geometry (s) | SP5 preflight (s) | SP0 act (s) | SP5 act (s) | Request wall (s) | Journal I/O (capture / preflight / act, ms) | Cleanup change | Outcome |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| bevel | original | 20 | 15.265 | 0.020 | 15.515 | 79.885 | 144.736 | 162.281 | 0.594 / 3.889 / 3.670 | `c_01M8YQ7G8P8BTRFP0YZR6CKKSS` | Verified closed |
| bevel | edited | 35 | 14.929 | 0.029 | 16.279 | 87.554 | 150.115 | 168.523 | 3.254 / 0.968 / 3.550 | `c_01M8YQFTD0C4R0CHXSQGGSK76A` | Verified closed |
| crown | original | 40 | 15.297 | 0.023 | 16.422 | 66.004 | 114.863 | 133.310 | 3.365 / 3.853 / 3.712 | `c_01M8YQPQKACEB65BEHGM6947J9` | Verified closed |
| crown | edited | 55 | 15.072 | 0.021 | 18.272 | 74.403 | 123.433 | 143.734 | 3.327 / 3.867 / 6.348 | `c_01M8YQWQXVM3C4FKN7S7TSDMT9` | Verified closed |
| helical | original | 25 | 7.627 | 0.022 | 7.647 | 36.176 | 68.990 | 78.660 | 0.728 / 0.682 / 3.301 | `c_01M8YR2F5RMCJV7ZW66C2SRAMK` | Verified closed |
| helical | edited | 40 | 7.275 | 0.027 | 7.423 | 43.333 | 66.100 | 75.541 | 0.234 / 0.659 / 2.783 | `c_01M8YR6CBFFQVARV19GJA3XD5N` | Verified closed |
| herringbone_grooved | original | 25 | 7.747 | 0.027 | 8.139 | 44.965 | 73.690 | 83.838 | 3.236 / 3.562 / 5.494 | `c_01M8YRA9HTG99P8P8JHMGFQR7M` | Verified closed |
| herringbone_grooved | edited | 40 | 7.449 | 0.035 | 7.527 | 52.582 | 70.314 | 79.879 | 3.346 / 3.530 / 5.416 | `c_01M8YREM98ZX92Z59N7022TC4J` | Verified closed |
| printed_dflat | original | 25 | 6.754 | 0.019 | 6.097 | 30.302 | 59.094 | 67.206 | 3.200 / 3.617 / 2.725 | `c_01M8YRJ7FNTNKADRXR2WQV36AZ` | Verified closed |
| printed_dflat | edited | 40 | 6.696 | 0.021 | 6.532 | 38.042 | 60.264 | 68.827 | 0.771 / 3.746 / 5.534 | `c_01M8YRNGBAG5B651GWT4NX6QRS` | Verified closed |
| ring_internal | original | 60 | 6.931 | 0.031 | 8.260 | 42.259 | 69.991 | 80.295 | 3.301 / 1.123 / 6.394 | `c_01M8YRRPG9KSWHV4T48Q2TNN0V` | Verified closed |
| ring_internal | edited | 75 | 6.693 | 0.029 | 9.074 | 45.638 | 75.606 | 86.701 | 0.673 / 1.396 / 6.768 | `c_01M8YRW9PS61GVK8MFTGS4EKE3` | Verified closed |
| spur_arcs | original | 25 | 7.787 | 0.021 | 7.159 | 28.069 | 51.613 | 60.786 | 3.218 / 1.087 / 5.369 | `c_01M8YS03ZDFS80P5KAFVQN0MZ9` | Verified closed |
| spur_arcs | edited | 40 | 7.066 | 0.024 | 7.297 | 32.989 | 51.838 | 61.046 | 3.337 / 3.557 / 5.166 | `c_01M8YS361JXEMNKGYZ00S70YHX` | Verified closed |
| spur_involute | original | 25 | 6.607 | 0.021 | 6.794 | 34.887 | 58.807 | 67.595 | 3.346 / 4.147 / 4.072 | `c_01M8YPZ7JSPG5BB4H64SGRV68N` | Verified closed |
| spur_involute | edited | 40 | 6.019 | 0.035 | 6.401 | 36.679 | 57.624 | 65.929 | 3.354 / 1.622 / 3.458 | `c_01M8YQ2C6CH26EM0JJM8R071WS` | Verified closed |
| spur_shifted | original | 14 | 6.467 | 0.026 | 5.887 | 26.712 | 43.831 | 51.631 | 3.333 / 3.679 / 5.665 | `c_01M8YS62Z369HWYVAN90P8DEQT` | Verified closed |
| spur_shifted | edited | 29 | 6.018 | 0.022 | 6.207 | 32.722 | 58.406 | 66.651 | 3.434 / 3.777 / 2.989 | `c_01M8YS8T8631MNYJMY66Y5JYX5` | Verified closed |

The longest SP5 preflight took 18.272 s (crown, edited). The longest SP5 act took 150.115 s (bevel, edited).

The selected act call sites below overlap their parent scopes. A dash indicates the call site did not run.

| Fixture | Variant | Checkpoint (s) | Save copy (s) | Reopen (s) | Content reads (s) | Checkpoint validation (s) | Coincidence (s) | Directed differences (s) | Intersection (s) | Close / verify (s) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| bevel | original | 82.185 | 0.206 | 1.250 | 139.463 | 15.278 | 0.638 | 1.211 | 0.623 | 0.156 / 0.064 |
| bevel | edited | 85.161 | 0.247 | 1.327 | 142.817 | 15.596 | 1.045 | 2.229 | 1.119 | 0.148 / 0.060 |
| crown | original | 49.599 | 0.220 | 0.101 | 107.232 | 15.271 | 0.946 | 3.320 | 1.712 | 0.152 / 0.063 |
| crown | edited | 52.633 | 0.245 | 0.109 | 108.007 | 15.211 | 1.666 | 5.975 | 6.094 | 0.144 / 0.061 |
| helical | original | 38.800 | 0.196 | 0.157 | 63.699 | 6.965 | 0.687 | 1.923 | 0.984 | 0.147 / 0.061 |
| helical | edited | 37.935 | 0.203 | 0.180 | 63.515 | 6.802 | 0.842 | — | — | 0.145 / 0.064 |
| herringbone_grooved | original | 41.730 | 0.299 | 0.184 | 70.478 | 7.617 | 1.320 | — | — | 0.183 / 0.063 |
| herringbone_grooved | edited | 40.304 | 0.320 | 0.223 | 66.677 | 7.109 | 1.672 | — | — | 0.156 / 0.068 |
| printed_dflat | original | 34.192 | 0.178 | 0.112 | 57.110 | 6.084 | 0.345 | — | — | 0.192 / 0.061 |
| printed_dflat | edited | 33.759 | 0.187 | 0.115 | 57.918 | 6.458 | 0.673 | — | — | 0.145 / 0.065 |
| ring_internal | original | 38.161 | 0.195 | 0.109 | 59.158 | 6.236 | 1.092 | 3.999 | 4.015 | 0.196 / 0.062 |
| ring_internal | edited | 40.399 | 0.204 | 0.129 | 60.198 | 6.702 | 1.404 | 6.177 | 6.043 | 0.166 / 0.064 |
| spur_arcs | original | 22.236 | 0.199 | 0.104 | 49.762 | 7.263 | 0.266 | — | — | 0.146 / 0.061 |
| spur_arcs | edited | 22.384 | 0.210 | 0.111 | 49.693 | 7.103 | 0.525 | — | — | 0.150 / 0.057 |
| spur_involute | original | 33.390 | 0.187 | 0.127 | 55.121 | 5.943 | 0.340 | 1.110 | 0.539 | 0.159 / 0.064 |
| spur_involute | edited | 32.703 | 0.180 | 0.114 | 52.094 | 5.626 | 0.621 | 2.171 | 1.065 | 0.149 / 0.064 |
| spur_shifted | original | 18.730 | 0.166 | 0.108 | 41.175 | 6.043 | 0.175 | 0.585 | 0.304 | 0.132 / 0.072 |
| spur_shifted | edited | 33.161 | 0.159 | 0.112 | 54.322 | 5.908 | 0.434 | 1.354 | 0.662 | 0.144 / 0.059 |

## Comparison across revisions

The maxima are taken independently for each column. Wall time includes approval and client response. Journal I/O sums capture, preflight and act for one fixture.

| Release | Verified acts | Longest preflight (s) | Longest act (s) | Longest request wall (s) | Peak journal I/O (ms) |
| --- | --- | --- | --- | --- | --- |
| 2026 SP0 | 18 | 10.593 | 87.554 | 98.226 | 10.892 |
| 2024 SP5 | 18 | 18.272 | 150.115 | 168.523 | 13.542 |

## Measurement scope

U3a stops at measurement. U3b owns the cleanup design decision, and issue #21 remains open pending U3b. [Issue #21](https://github.com/M0ooBot/SW-Agent/issues/21)

## U3b.1 proof coverage

- The approval preflight still compares part body count and exact structural content to the originating proof,
  checks the model's change notices and inspects incoming references. The act runs its own full originating
  comparison, including native geometry, before creating any checkpoint. No preflight observation carries into
  the act.
- Before closing an owned part, the full originating comparison reads exact structural content once. The same
  result is also hashed against the checkpoint's recorded live content hash, replacing the separate checkpoint
  validation read. The exact live identity and update stamp are observed on both sides of the comparison, and
  the witness checks for sticky model mutation notices and loss of notice coverage. The checkpoint SHA-256 is
  checked against the pinned backup at acquisition and the pinned bytes are checked again immediately before
  closing. The checkpoint is for an untitled source and has no source disk evidence to validate.
- After incoming-reference and checkpoint file inspection, a fresh observation must match the full live state,
  including exact document reference and update stamp, from the originating comparison earlier in that same
  act. The same witness must report no mutation or loss of notice coverage. Together these checks cover the
  removed second body count, native geometry comparison and structural content read. The close boundary still
  checks the hold and mutation notices after publishing the timing stage.
- The part checkpoint capture still reads its baseline and verifies the source again after the authorized Save As
  Copy and reopen. Save As Copy can emit temporarily exempted source notices, and the reopened copy needs its
  own native geometry and exact content comparison. The native curve traces on the live part and reopened copy
  still run when the full-support fallback is needed. Assembly cleanup and non-cleanup checkpoint routes still
  take their independent comparisons.

Run `python tools/e3-verify-gear-cleanup-timings.py RECEIPT.json` with the full direct
`sw_cleanup_change` receipt for a successful single-gear U3b.1 run. The checker verifies the retained
and removed stages for that exact artifact, including the native curve traces when the checkpoint records
the full-support fallback. Historical U3a receipts use the original evidence checks.

### Live U3b.1 smoke

The 14-tooth `spur_shifted` original ran through ordinary approved cleanup at `b2693c0` with the measurement override disabled. The direct receipt verifier checked the exact artifact, the retained native comparisons, and verified closure. The production deadline policy in this build predates U3b.2.

| SolidWorks | Cleanup change | Preflight / act worker time | Native geometry comparisons, preflight / act | Native cleanup receipt SHA-256 |
| --- | --- | --- | --- | --- |
| 2024 SP5 (32.5.0) | `c_01M8ZRN8C8KFDXR93WJTY1H06F` | 9.091 s / 44.569 s | 0 / 4 | `dd39928590236468f8c7a62b44bef9aefb12f002fa9d6bdc6ba98b4ab8081339` |
| 2026 SP0 (34.0.0) | `c_01M8ZS3VX1AWYFH9ZX2FGZM1B8` | 3.275 s / 18.272 s | 0 / 4 | `77b9b23cb15bb1bb77fe0d3d567101fa0e702efca73aef5a7afc5a037a118f81` |

The SP0 source receipt is `C:\SwAgentBuild\spec10-u3b-evidence-dev-prep\u3b-sp0-prod-spur-b\spur_shifted-original\build-cleanup.json`. The SP5 source receipt is `C:\SwAgentBuild\spec10-u3b-evidence-dev-prep\u3b-sp5-prod-spur-a\spur_shifted-original\build-cleanup.json`. U3b acceptance still requires all 36 runs under the final deadline rule.

## U3b.2 hang guard calibration

Each preflight and act receives a separate compute allowance in milliseconds. The rule is
`min(600_000, ceil(16 × sum of owned capture milliseconds + 30_000))`. An artifact's cost is the
sum of the final installed ownership witness's `readContent` and `captureGeometry` durations. The
earlier template witness and parent timing scopes overlap or describe different state. Queue time,
operator approval, and journal writes are outside that cost. The bridge records the originating
act's ownership capture journal and uses its current-generation index for preflight. The worker
reports the sum for the resolved preflight scope. Cleanup includes retained candidates whose
same-origin witness may be read again during the act. First-save sets take their allowance from the
resolved owned members. Cleanup with missing lookup evidence allows at least 120 seconds and
retains any larger measured allowance. First-save sets use the 600-second ceiling when evidence
is missing, including a title alias before the worker resolves it to a current document. The
bridge's lookup holds at most 2,048 recent captures in the attached worker generation. Ownership
still requires the existing worker checks.

Across all 36 U3a rows, the highest act-to-capture ratio from the final witness journal was 15.087
for the SP0 edited ring. Its measured act was 45.638 s and the formula gives 78.401 s, the smallest
act margin at 32.763 s. The longest SP5 act, the edited bevel at 150.115 s, gets 257.719 s. The
formula gives 71.699–177.275 s on SP0 and 115.356–263.471 s on SP5. All measured preflights and acts
fit. The ceiling is over twice the largest allowance in the sample and limits the wait after an
expensive capture or large set. The Debug-only measurement switch still gives 600 seconds as a
fixed collection allowance. Save-set coverage is qualified separately with `set_bevel_pair` and
`set_assembly_only`.

Study capture keeps its 120-second act deadline. Live assembly-edit cleanup keeps its 30-second
preflight and 60-second act deadlines because its recovery scope comes from an assembly-edit
receipt. Owned cleanup and save-set acts use the same input-hold notification with the countdown,
Esc twice, Release input, and Stop now.

### Live checks of the calculated deadlines

The Windows Debug build from `0c078b7` ran ordinary tray-approved cleanup with the measurement override disabled. Each preflight and act received the independently calculated budget. All three receipts verified closure, contained zero preflight and four act geometry comparisons, and ended the hold in the same worker generation.

| Fixture (teeth) | Originating capture (s, rounded) | Budget per phase (s) | Preflight / act (s) | Cleanup change | Aggregate receipt SHA-256 |
| --- | --- | --- | --- | --- | --- |
| 2026 SP0, shifted spur (14) | 3.0299 | 78.478 | 3.088 / 17.103 | `c_01M8ZSRH1Z9PHH8T719XWS5N68` | `f97eab9e10c650d8616ff7d1528c849916ca6c6a05bc051a7ed6b835f359ddbc` |
| 2024 SP5, shifted spur (14) | 8.1665 | 160.664 | 8.611 / 45.573 | `c_01M8ZSVDPKE8DJGEZGKJKC0F3B` | `d4ca884570f4454b65846315ab181cb68c293767e1b25edbdc52d07dd448d399` |
| 2024 SP5, edited bevel (35) | 19.5684 | 343.095 | 21.471 / 161.628 | `c_01M8ZT1PZ6TAVJYKRN0RCGTJP7` | `5237e20bb1bb37264002507a2487375a97cfd275d60606dd9dba6e334e05a84c` |

The SP5 bevel act took 41.628 s longer than the former 120 s allowance. Raw receipts and source/binary provenance are under `C:\SwAgentBuild\spec10-u3b2-live` in the per-case folders. The final nine-kind matrix and cooperative-stop cases are separate acceptance items.

## U3b.3 cooperative stage checks

Owned cleanup estimates each expensive call from the originating artifact's final
`readContent` measurement. The ratios below are the maximum for an individual
call in the 36 portable U3a traces. They include historical reads since removed
by U3b.1.

| Call | Maximum measured ratio | Estimate multiplier |
| --- | ---: | ---: |
| One content read, including a full-support reread | 1.846 | 2.00 |
| Save native copy | 0.129 | 0.20 |
| Reopen native copy | 0.227 | 0.30 |
| Coincidence query | 0.107 | 0.15 |
| One directed cut or intersection | 0.245 | 0.35 |

The estimate adds three seconds to leave time to unwind and report a stop.
The originating geometry capture copies one body without running a Boolean.
Each native Boolean checks its own budget against the artifact's content cost,
using the calibrated Boolean multiplier. The same content-based estimates apply
to owned assemblies. U3a measured gear parts, so the assembly estimates still
need separate fixture evidence.

When a budget looks short or a clock sample remains paused after a native call
returns, the worker waits up to one second for the bridge's adjusted clock. The
watchdog samples every 500 ms during a job and the scheduler checks every 250 ms.
The remaining interval allows the clock message to arrive. For a running clock,
only the time above the unwind reserve is available for synchronization. Cancellation
and input release end this wait promptly. A stale lease or a dialog still reported
busy after this interval has its own interruption outcome. The hard deadline
continues to belong to the bridge.

A cooperative stop reports the artifact and stage as not closed. Each completed
native checkpoint appears in the stop finding after its pinned copy and durable
manifest are revalidated. The worker checks that SolidWorks released an incomplete copy and
retires only the staged file and its empty private directory by identity. If it
cannot verify safe retirement, the finding names the retained path and the
reason. Verified closes of earlier members remain in the receipt.

### Live cooperative stop and retry

The `cleanup_budget_retry` fixture ran one 14-tooth original shifted spur per revision on a private desktop with the measurement override disabled. The Debug fixture armed only the `readReopenedContent` budget check for the exact owned artifact and document. Each first attempt completed preflight and received a tray Close approval. During backup, the worker saved and reopened a staged copy, then stopped before the reopened-content read. The public receipt reported `preflight_failed` at `backup`, with `actDispatched: false` and `requestedWriteCompleted: false`. The worker queue records the dispatched backup work under the act job. The ledger recorded no interruption, and the fixture verified retirement of the incomplete checkpoint and its private directory.

| SolidWorks | Originating change | Approved stop change | Separately approved retry change | Budget per phase / stop estimate / remaining (ms) | Worker preflight / act (s), stop → retry |
| --- | --- | --- | --- | --- | --- |
| 2024 SP5 (32.5.0) | `c_01M8ZV06CTWGJ09D4XGH6EJYD3` | `c_01M8ZV1K72K5K86VMGRYHWBG45` | `c_01M8ZV2NX5Z5NWTFK8MCBC49CV` | 184084 / 160413 / 160412 | 8.877 / 23.935 → 8.113 / 47.459 |
| 2026 SP0 (34.0.0) | `c_01M8ZTX33WEZDV6CRB55V6H5VZ` | `c_01M8ZTY4ZR7ANYFYMK8QY62HET` | `c_01M8ZTYJ4ZFSB64T5YGW94DV43` | 96776 / 88968 / 88967 | 3.301 / 7.871 → 4.546 / 21.042 |

On each revision, the stop and retry approvals matched their respective durable plan hashes. Direct stop and retry responses each matched their owner `sw_change` replay byte for byte. The creation replay also matched before and after the stop. The part stayed dirty and untitled, with the same reference, stamp, configuration, state token and inventory. The stop released the input hold, and status confirmed the same healthy worker generation and CAD process generation through the unarmed retry. That retry revalidated the pinned checkpoint SHA-256 before close, verified the same exact artifact closed, released its hold, and left an empty document inventory. These two runs cover cooperative backup stop and retry for this fixture.

The raw evidence is under `C:\SwAgentBuild\spec10-u3b3-retry`, in each run's `spur_shifted-original` folder. The table gives the SHA-256 of each direct JSON receipt and the checked native checkpoint digest from the retry manifest.

| Run | `budget-stop/cleanup.json` | `unarmed-retry/cleanup.json` | Pinned retry checkpoint |
| --- | --- | --- | --- |
| `retry-32.5.0-545dbac0` | `6400a09dda232282b8a6d732ce37a5aff27bbed92826a5ebbd1315fb44aa90eb` | `25a06220bf0e0437ee32d7a237a61c312502e8607801f021539673ccd71b4420` | `56eaeef4e70019ad3678abc3de058a5b0a7a6046c6b37e7115ef08d9f60ff2ac` |
| `retry-34.0.0-266c067e` | `6df016e554d0a248174f8134b44a594a970604827f4728e694af9ed116ca8ca0` | `49f83f8af324bfeb8c43d3232ccced7f3199200c365c551e23eeabf503b71b96` | `da8cf6e0e6c335781a18a59e37ed7a43c869fb735fde61be24ab7175a15e6176` |

## R3 per-stage calibration after R1

### Historical SP5 bevel comparison

With the earlier job-wide guard, the 20/35-tooth bevel set on 32.5.0 reached the 600 s act ceiling during final verification. Both native members had been individually saved and verified, but the owner receipt for `c_01M90BXPWJGDTK4TBFA2VWQS6X` reported `partial`, `verify_incomplete` and `requestedWriteCompleted: false`. The bridge recorded 600.255 s for act job `j_01M90BZ5WPB70BNW54V3AJKHP3`. The worker was killed and did not return an act duration. A separate run under the same job-wide ceiling completed in 569.735 s on the bridge clock and 569.643 s on the worker clock. Its 277.088 s prepass included both members' checkpoint capture and validation. These historical measurements predate post-R1 stage calibration. [Historical save-set evidence](10-save-set-qualification.md#2024-sp5-bevel-pair-reached-the-final-verification-deadline)

### Post-R1 save-set measurement

The 20/35-tooth bevel run on SOLIDWORKS 2024 SP5 (32.5.0) used Windows Debug
build `0cc61fbd7bc9de4dabf6f5827db67263b0266923` and the 600 s per-stage
measurement override. The build manifest SHA-256 is
`095a753d64b4b16d1ad06de0fc38fc16dec60e1f4fa87d912f6b7cf7bf9a5e2d`.
The durable product result for `c_01M920PDJVZG4F94EB2FH19EAT` reports
`success` at `verified`. Both native saves verified their exact live
document remaps and recorded four rebased curves in each checkpoint and
reopened copy. The archive binds the tray approval, exact originating
artifacts, worker generation and phase jobs to 38 completed guard rows.
The fixture client was suspended to prevent its obsolete file-hashing
post-check. The worker completed and wrote the native product result and
terminal ledger. A separate owner readback confirmed the verified result,
final inventory and checkpoint record. This run supplies measurement evidence.

| Phase | Worker (s) | Bridge execution (s) | Guard wall sum (s) | Guard active sum (s) |
| --- | ---: | ---: | ---: | ---: |
| Preflight | 44.058 | 44.112 | 44.111 | 44.119 |
| Act | 649.716 | 649.720 | 649.716 | 649.712 |

The ledger recorded 695.734 s from queued to done, including tray review.
Guard wall time records elapsed time. Guard active compute comes from the
bridge clock and excludes its dialog pauses. Setup includes a lead sample
and can show a small difference between the clocks. The act surpassed the
previous 600 s job ceiling by 49.720 s on the bridge clock.

Capture cost sums `readContent` and `captureGeometry` from the final
ownership witness for the exact artifact. Each member stage uses its own
cost and each job-wide stage uses the sum of member costs. The fitted
multiplier is the smallest positive integer M for which
`2 × activeMs <= ceil(min(600_000, M × scopeCostMs + 30_000))` holds for
every sampled stage. This sample gives a minimum save-set multiplier of
13×. Every guarded stage finished within 300 s of active
compute. The 20-tooth capture set the minimum and had 8.397 s left before
half of its calculated 295.615 s allowance at 13×. The measurement run
itself acknowledged 600 s for every stage.

| Guard scope | Capture cost (s) | Longest stage | Raw wall (s) | Active compute (s) | Floor for scope |
| --- | ---: | --- | ---: | ---: | ---: |
| Bevel 20 | 20.432 | Act capture | 139.411 | 139.411 | 13× |
| Bevel 35 | 20.197 | Act capture | 135.470 | 135.470 | 12× |
| Job-wide | 40.629 | Workspace check after second save | 6.585 | 6.585 | 1× |

The enclosing diagnostic prepass took 317.309 s and spans both members'
capture and validation guards. The job-wide `prepass` guard itself took
0.0065 s active. The job-wide `restoreAndVerifyArchive` guard took
0.1084 s active. The workspace checks before and after restoration took
6.451 s and 6.396 s active.

The [R3 calibration data](10-r3-owned-stage-calibration.json) lists every
guard row, the original capture components, raw archive locators and
receipt and journal hashes.

### SP0 setup attempts

The first SP0 attempt with sealed Debug build `86d3b84` stopped in fixture
creation because SolidWorks did not establish a visible, untitled part.
A second attempt started SolidWorks visibly on the unswitched private
desktop and reached Part1. The isolation monitor aborted fixture setup
when an external SolidWorks process appeared. A third attempt ended during
SolidWorks startup when another external process appeared. All three attempts
stopped before the save-set preflight and contributed zero calibration stages.

| Archive under `C:\SwAgentBuild` | Record | SHA-256 |
| --- | --- | --- |
| `spec10-r3-native-calibration-86d3b84\e3savesete3a9c717b23d48` | `save-proofs/summary.json` | `9ca1886e4cd67d8f378cb98b415d181b48558dc520f2be44625fdacf30de0d60` |
| `spec10-r3-native-calibration-86d3b84-visible\e3savesetf25c4b3e84a94f` | `isolation.json` | `7cf480b0be77b657982d168fb15b7fbb45be70745f3e4b6251c79ac1b26e8001` |
| `spec10-r3-native-calibration-86d3b84-visible\e3saveset66108146290842` | `isolation.json` | `5400de70e0be2f985bf81799eec3f2bc0613f45fefeaf3fd9e5927bca34f85ad` |

### SP0 post-R1 bevel measurement

The 20/35-tooth set on SOLIDWORKS 2026 SP0 (34.0.0) verified on Windows Debug
build `53f9343950c0aad3db8b82a7222b02dfef1d14e0` under the 600 s per-stage
measurement override. The build manifest SHA-256 is
`2c3e7cdbf3c5ad6aaea5b12a5245003d5f654ce558cbf5a64aade73569b40d23`.
Save-set pricing, guards and the native save path matched the SP5 build.
Both member saves in `c_01M9239NZ3M86T1SDQBBA4J54S` verified their exact
live document references and recorded four rebased curves per checkpoint
and reopened copy. The owner readback agreed with the direct receipt apart
from queue metadata. The run finished with two healthy saved documents and
retired its private SOLIDWORKS generation. The input desktop stayed `Default`.

| Phase | Worker (s) | Bridge execution (s) | Guard wall sum (s) | Guard active sum (s) |
| --- | ---: | ---: | ---: | ---: |
| Preflight | 18.044 | 18.096 | 18.094 | 18.100 |
| Act | 293.868 | 293.874 | 293.873 | 293.869 |

The ledger recorded 316.074 s from queued to done, including tray review.
The independent replay matched all 38 stage rows to their exact phase jobs
and the two final capture witnesses.

| Guard scope | Capture cost (s) | Longest stage | Raw wall (s) | Active compute (s) | Floor for scope |
| --- | ---: | --- | ---: | ---: | ---: |
| Bevel 20 | 9.620 | Act capture | 61.691 | 61.691 | 10× |
| Bevel 35 | 7.870 | Act capture | 58.687 | 58.686 | 12× |
| Job-wide | 17.490 | Workspace setup | 9.525 | 9.525 | 1× |

The diagnostic parent prepass took 140.130 s across both members' capture
and validation. The job-wide `prepass` guard used 0.0056 s active.
`restoreAndVerifyArchive` took 0.051 s active, with the workspace checks
before and after restoration using 2.891 s and 2.935 s active.

The 35-tooth capture determines the 12× floor for SP0 because its
originating capture cost was lower. Its 124.438 s allowance at 12× leaves
3.533 s of headroom before half the allowance. Across the two measured
bevel pairs, the minimum is 13×, with at least 7.468 s on SP0 and 8.397 s
on SP5 before half the calculated allowances. Both samples fit the
600 s per-stage ceiling with the required headroom.

### SP0 post-R1 spline save-set measurement

The Layout, Spur and Helical set verified on SOLIDWORKS 2026 SP0 under the
600 s per-stage measurement override on the same sealed `53f9343` build.
Change `c_01M923Q0GAT6VWG1RW1CBVZ4RY` saved all three members and retained their exact
live identities. The worker took 9.624 s in preflight and 136.653 s in act.
The bridge measured 136.656 s for the act and the ledger recorded
148.219 s from queued to done.

The final originating capture costs were 0.283 s for Layout, 3.597 s for
Spur and 4.309 s for Helical. The longest guard and the multiplier-binding
stage were both Helical checkpoint capture at 27.766 s active
(27.767 s raw wall). It requires 6×, with 0.161 s of headroom before
half its calculated allowance. At 13× that stage has 15.242 s of headroom.
The diagnostic parent prepass took 61.429 s raw wall. The job-wide
`prepass` and `restoreAndVerifyArchive` guards took 0.006 s and 0.051 s
active. The archive contains all 50 guard rows, the direct and owner
receipts, checked checkpoints and the clean isolation result.

### SP5 post-R1 spline save-set measurement

The same Layout, Spur and Helical fixture verified on SOLIDWORKS 2024
SP5 under the 600 s per-stage measurement override on sealed `53f9343`.
Change `c_01M923ZX8ABJV9CCGRZWZFMD7M` verified all three saves and exact live remaps.
Worker preflight and act took 17.626 s and 279.204 s. The bridge measured
279.208 s for the act, and the ledger recorded 298.758 s from queued to done.

The final originating capture costs were 0.552 s for Layout, 6.423 s for
Spur and 8.094 s for Helical. Helical checkpoint capture was the longest
guard at 55.873 s active and 55.873 s raw wall. Both gear checkpoint
captures required 11×. Spur used 47.581 s active with 2.744 s to half
its 100.650 s allowance at 11×. The diagnostic prepass took 124.257 s
raw wall across all three members. The guarded prepass and restoration
used 0.005 s and 0.113 s active. All 50 raw guard rows, the native
receipts and clean teardown are indexed in the portable data.

### Save-set multiplier selection

The observed floor across 176 guards in the four measurements is 13×.
The production sizing target of at most 45% measured utilization gives
14×. Each row shows the stage with the highest utilization in that
fixture, using the rounded allowance at each multiplier.

| Fixture | Highest-utilization stage | 13× | 14× | 15× | 16× |
| --- | --- | ---: | ---: | ---: | ---: |
| SP5 bevel | 20-tooth checkpoint capture | 47.16% | 44.11% | 41.43% | 39.06% |
| SP0 bevel | 35-tooth checkpoint capture | 44.36% | 41.87% | 39.64% | 37.64% |
| SP0 spline | Helical checkpoint capture | 32.28% | 30.74% | 29.34% | 28.06% |
| SP5 spline | Spur checkpoint capture | 41.92% | 39.68% | 37.66% | 35.84% |

The highest-use stage at 14× used 139.411 s of its 316.047 s allowance.
The smallest absolute margin to half at 14× was 11.403 s on the SP0
35-tooth capture, which used 58.686 s of 140.178 s. Normal deadline
repeats check every measured guard against half its acknowledged allowance.

Cleanup retains its separate 16× multiplier pending the four-heavy SP5
cleanup measurement.

### Normal save-set timing at 14×

The 20/35-tooth bevel sets used the same sealed Windows Debug build
`74ecca3256d85451ba851f6a57df20cef765c19f` and ordinary compute deadlines.
The replay used the final ownership capture for each member, summing
`readContent` and `captureGeometry` for the exact artifact. For every
guard, the acknowledged allowance matched
`min(600_000, ceil(14 × scopeCostMs + 30_000))`. A member guard used its
own capture cost. A job-wide guard used the sum of both member costs.
The source archive, receipt hashes and retirement records are indexed in
the [native qualification report](10-r3-native-qualification.md#normal-bevel-save-sets).

| SOLIDWORKS | Cohort | Guard rows | Worker preflight / act (s) | Queued to done (s) | Highest-use guard | Active / allowance (s) | Peak use |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| 2024 SP5, first | `e3savesetf0f04a3582194f` | 38 | 34.620 / 540.367 | 576.926 | 20-tooth capture | 110.590 / 246.550 | 44.8549% |
| 2024 SP5, second | `e3saveset2b53aa85a24447` | 38 | 38.577 / 561.845 | 602.389 | 35-tooth capture | 120.430 / 251.014 | 47.9774% |
| 2024 SP5, third | `e3saveset0f8adb3c0f7f4c` | 38 | 35.207 / 537.705 | 574.819 | 35-tooth capture | 117.038 / 262.956 | 44.5085% |
| 2026 SP0 | `e3savesetb0f2d54fe0b441` | 38 | 17.302 / 337.279 | 356.499 | 35-tooth verify | 81.016 / 137.679 | 58.8439% |

The second SP5 run exceeded the 45% sizing target from the measurement
samples and passed the normal qualification threshold of half the
acknowledged allowance. Its 35-tooth capture had 5.077 s to half the
allowance and was the longest active guard in the SP5 repeats. The
602.389 s queued-to-done interval includes preflight, review and act.
The enclosing act prepass diagnostic in that run recorded 277.109 s
across both member captures and validations.

SP0 saved and verified both parts in the owner receipt and terminal ledger.
The 35-tooth verify guard exceeded half its allowance by 12.176 s and the
fixture failed the normal headroom check. The smallest multiplier that
would put every observed SP0 guard at or below half its calculated
allowance is 18× for this sample. The retired private cohort left the CAD
slot empty and the input desktop at `Default`. Across all four cohorts,
the longest guarded active compute was 120.430 s.

### Save-set multiplier after the normal runs

Repricing all 328 completed guards joined the 176 post-R1 measurements
with the 152 ordinary guards, including the SP0 headroom failure. The
calculation retains the 600,000 ms stage ceiling, the 30,000 ms fixed
allowance and the same member or job-wide capture costs. The same two
guards had the highest use on their respective revisions from 14×
through 20×.

| SOLIDWORKS | Binding guard | Capture cost (ms) | Active (ms) | Raw wall (ms) |
| --- | --- | ---: | ---: | ---: |
| 2024 SP5, second | Act 7, 35-tooth capture | 15786.6832 | 120429.9219 | 120430.2354 |
| 2026 SP0 | Act 25, 35-tooth verify | 7691.295 | 81015.6367 | 81015.8229 |

| Save multiplier | SP5 allowance (ms) | SP5 peak | SP0 allowance (ms) | SP0 peak |
| ---: | ---: | ---: | ---: | ---: |
| 17× | 298374 | 40.3621% | 160753 | 50.3976% |
| 18× | 314161 | 38.3338% | 168444 | 48.0965% |
| 19× | 329947 | 36.4998% | 176135 | 45.9963% |
| 20× | 345734 | 34.8331% | 183826 | 44.0719% |

18× is the smallest multiplier that puts every observed guard at or
below 50%. The 45% sizing target selects 20×, the smallest multiplier
that satisfies the target across all 328 guards. The qualification plan
at 20× required a new streak of three consecutive SP5 bevel sets and an SP0
bevel set under ordinary deadlines, with every guard using at most half
its acknowledged allowance.

### Normal save-set timing at 20×

The ordinary bevel runs use `min(600_000, ceil(20 × scopeCostMs + 30_000))`
for each guard. Replay checks the exact originating captures, phase jobs,
worker generation and the allowance acknowledged in each journal. The
qualification report indexes the sealed binaries, native receipts and
retirement evidence. [Native qualification at 20×](10-r3-native-qualification.md#3250-consecutive-normal-bevel-saves-at-20)

| SOLIDWORKS | Cohort | Guard rows | Worker preflight / act (s) | Queued to done (s) | Highest-use guard | Active / allowance (s) | Peak use |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| 2024 SP5, before interruption | `e3saveset2c2efc07f87d4b` | 38 | 37.893 / 561.749 | 601.581 | 20-tooth capture | 119.326 / 364.853 | 32.7052% |
| 2024 SP5, restarted streak 1 | `e3saveset6e7eaad0785443` | 38 | 36.734 / 547.344 | 586.051 | 20-tooth capture | 116.134 / 368.918 | 31.4797% |
| 2024 SP5, restarted streak 2 | `e3savesetbb467fb4635843` | 38 | 34.282 / 534.591 | 570.707 | 35-tooth capture | 114.434 / 354.095 | 32.3173% |
| 2024 SP5, restarted streak 3 | `e3saveset19cad0d9cf7b4e` | 38 | 35.745 / 536.579 | 574.245 | 35-tooth capture | 113.898 / 355.842 | 32.0079% |

All completed cohorts used sealed Debug build `106ed46b7af0f10eac9ddd09ca67d16417a6b81a`.
Each verified both saves and retired with the CAD slot empty.

After the first completed cohort, a second CAD generation interrupted
`e3saveset17fb99ddfe2e49`. Its guard journal records the start of the
second member's verify at act sequence 25 with a 385.831 s allowance.
The guard has no end record or elapsed time. The ledger remained at
`acting` with no terminal outcome. The earlier successful cohort remains
a timing measurement. The consecutive qualification count starts over
with `e3saveset6e7eaad0785443`.

In the restarted streak, all 114 guards across three consecutive SP5
runs used less than half their acknowledged allowance. The highest
fraction was 32.3173% in the second run. The longest guard used
116.134 s active in the first run.

### Final-build SP0 bevel save timing at 20×

SOLIDWORKS 2026 SP0 cohort `e3saveset4bf3e74bbde142` passed on sealed
Debug build `418dde6d857dbe8ff0751211c4a9d0cf532f881f`. Independent
replay matched all 38 raw guards to their phase jobs, originating
capture costs and acknowledged ordinary 20× allowances. Every guard used
less than half its allowance. Worker preflight and act took 15.646 s
and 247.039 s, and the ledger recorded 264.618 s from queued to done.
The 35-tooth capture used the highest fraction at 31.1506%, with
51.069522 s active against 163.944 s. The 20-tooth capture was longest
at 51.629939 s active against 184.048 s. Together with the three
consecutive SP5 saves, this completes the ordinary 20× bevel timing
qualification. [Verified guard rows and native receipts](10-r3-native-qualification.md#3400-final-build-normal-bevel-save-at-20)

### Normal four-heavy cleanup timing at 16×

SOLIDWORKS 2024 SP5 cohort `e3savesetc45a05c789f749` completed one
approved cleanup of four template-derived native gears under ordinary
deadlines. Replay matched all 24 raw guard rows to their phase jobs and
final originating captures. For each guard, the acknowledged allowance
matched `min(600_000, ceil(16 × scopeCostMs + 30_000))` using the member
cost or the sum for a job-wide stage. [Native cleanup receipts](10-r3-native-qualification.md#3250-normal-four-heavy-cleanup-at-16)

| Phase | Completed guards | Worker (s) | Bridge execution (s) | Guard active sum (s) | Guard wall sum (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Preflight | 6 | 72.826 | 72.826 | 72.831 | 72.825 |
| Act | 18 | 502.782 | 502.948 | 502.946 | 502.948 |

The 577.751 s from queued to done includes the tray approval. The
600 s ceiling applies per guard. Template preparation took 590.787 s
of worker time and grouped creation took 148.533 s in its act, both
before the production cleanup request.

| Member | Final capture cost (s) | Member allowance (s) | Backup active (s) | Close and verification active (s) | Peak use |
| --- | ---: | ---: | ---: | ---: | ---: |
| Bevel, 20 teeth | 15.454 | 277.268 | 118.712 | 19.428 | 42.8150% |
| Bevel, 35 teeth | 16.384 | 292.149 | 115.187 | 18.244 | 39.4274% |
| Crown, 40 teeth | 16.787 | 298.585 | 56.770 | 17.547 | 19.0131% |
| Crown, 55 teeth | 17.553 | 310.854 | 60.517 | 18.792 | 19.4681% |

The 20-tooth backup guard was both the longest and the highest-use
guard, at 118712.4147 ms active and 118712.5928 ms raw wall. It had
19.922 s to half of its 277.268 s allowance. Every observed guard
finished within 300 s of active compute and used less than half its
allowance. The observed 50% floor for this sample was 14×. The ordinary
SP5 result confirms the existing 16× cleanup setting on this fixture.

### Final-build SP5 four-heavy cleanup at 16×

The ordinary repeat `e3savesetd8b84c6e568f46` passed on
`418dde6d857dbe8ff0751211c4a9d0cf532f881f` after the close guard
change. Independent replay matched every acknowledged allowance to
the same 16× formula and the released build's originating ownership
capture. [Final-build cleanup receipts](10-r3-native-qualification.md#3250-final-build-normal-four-heavy-cleanup-at-16)

| Phase | Worker (s) | Bridge execution (s) | Guard active sum (s) | Guard wall sum (s) |
| --- | ---: | ---: | ---: | ---: |
| Preflight | 73.073 | 73.074 | 73.076 | 73.073 |
| Act | 507.537 | 507.679 | 507.677 | 507.679 |

The cleanup ledger recorded 582.504 s from queued to done, including
the tray approval. Template preparation took 588.389 s of worker
time and grouped creation took 149.799 s in its act before cleanup.

| Phase / sequence | Guard | Member | Active (s) | Raw wall (s) | Allowance (s) |
| --- | --- | --- | ---: | ---: | ---: |
| Preflight 1 | `setup` | Job-wide | 0.305 | 0.297 | 600.000 |
| Preflight 2 | `inspectMember` | Bevel 20 | 18.049 | 18.049 | 282.164 |
| Preflight 3 | `inspectMember` | Bevel 35 | 18.392 | 18.395 | 302.172 |
| Preflight 4 | `inspectMember` | Crown 40 | 18.156 | 18.156 | 297.613 |
| Preflight 5 | `inspectMember` | Crown 55 | 18.031 | 18.032 | 314.583 |
| Preflight 6 | `finishInspection` | Job-wide | 0.143 | 0.143 | 600.000 |
| Act 1 | `setup` | Job-wide | 0.182 | 0.180 | 600.000 |
| Act 2 | `recheck` | Job-wide | 0.283 | 0.283 | 600.000 |
| Act 3 | `recheckMember` | Bevel 20 | 18.505 | 18.505 | 282.164 |
| Act 4 | `recheckMember` | Bevel 35 | 19.283 | 19.284 | 302.172 |
| Act 5 | `recheckMember` | Crown 40 | 19.518 | 19.518 | 297.613 |
| Act 6 | `recheckMember` | Crown 55 | 21.095 | 21.096 | 314.583 |
| Act 7 | `finishRecheck` | Job-wide | 0.149 | 0.149 | 600.000 |
| Act 8 | `backup` | Bevel 20 | 117.355 | 117.355 | 282.164 |
| Act 9 | `backup` | Bevel 35 | 119.259 | 119.259 | 302.172 |
| Act 10 | `backup` | Crown 40 | 57.098 | 57.098 | 297.613 |
| Act 11 | `backup` | Crown 55 | 60.014 | 60.014 | 314.583 |
| Act 12 | `writeManifest` | Job-wide | 0.145 | 0.145 | 600.000 |
| Act 13 | `actingBoundary` | Job-wide | 0.008 | 0.008 | 600.000 |
| Act 14 | `close` | Bevel 20 | 19.527 | 19.527 | 282.164 |
| Act 15 | `close` | Bevel 35 | 18.879 | 18.880 | 302.172 |
| Act 16 | `close` | Crown 40 | 17.773 | 17.773 | 297.613 |
| Act 17 | `close` | Crown 55 | 18.591 | 18.591 | 314.583 |
| Act 18 | `verifyingBoundary` | Job-wide | 0.013 | 0.013 | 600.000 |

All 24 guards used less than half their acknowledged allowance
and less than 300 s active. Bevel 20 backup used the highest
fraction at 41.5909%, taking 117354.6480 ms active against
282164 ms. Bevel 35 backup was the longest guard, taking
119259.1182 ms active against 302172 ms. This repeat's observed
50% floor was 13×. The two ordinary SP5 four-heavy runs support
retaining the 16× cleanup setting.
