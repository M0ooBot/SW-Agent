# SPEC/11 S5 live acceptance

This records the live acceptance of stage S5: Ask mode's override review (§8.1, §8.2) and session allowances (§8.3).

- **Setup**: disposable SolidWorks sessions started by `spikes/Spike11.Safety` (`s4a-export`: an open assembly that loads eight parts
  hidden; four have equations, one an in-context reference, one two solids, one unsaved changes), through the installed Debug test
  instance `s11s5` (`tools/dev-install.ps1 -Instance s11s5`). The bridge ran with `--test-commands`, `--test-approve-writes`,
  `--sw-pid`, `--test-allow` and `SW_AGENT_TEST_WRITE_EVIDENCE=1`, in Ask set through the Debug `safety-mode` command.
- **Driver**: `tools/s11-s5-acceptance.py` over the installed shim. Every review was answered through its real window by
  `tools/approve-dev-override.ps1` (the Debug `approve-override`, `decline-override` and `inspect-override` commands), bound to the
  change's plan hash or the read's code hash and to every waived rule. Revoke used the Debug `revoke-allowance` command, which calls
  the tray's handler.
- **Run**: 2026-12-06 on `d464276` (`spec11/s5-ask`). The 2026 install reports 34.1.1 (SP1.1), so the 34.1.1 limits apply.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| S4a batch export in Ask, Cancel: `not_confirmed`, `declined`, reason `declined`, no STEP written, no act | `c_01M969JS1VFZ6QEHE1KZW063WQ` | `c_01M96979WYJPCDGZADNX4XBN2D` |
| The same requestKey asks again; Allow once: 8 parts exported, six waivers `asked`, consent `user` | `c_01M969KEC90PVTESVA25T4ZXBS` | `c_01M9697ZTDN806K1GYEX3DBG4C` |
| Unrestricted snippet, Cancel: `declined`, stages queued, preflight, confirming, done | `c_01M969QWJCBF2DZ0PERW33SQRV` | `c_01M969AWCYNCV3QNCETZGQ44NA` |
| Same key asks again; Allow for this session: runs, allowance `a1` for `mode.unrestricted` in `sw_status` | `c_01M969RH7S4P6PPBPCWQ3CSHHC` | `c_01M969BH1PB2SVE14TCHXZ4P9X` |
| Next unrestricted snippet: no window (no `confirming` stage), consent and decision `allowance` | `c_01M969S7S4YZQJ9ZZGGABK9RHF` | `c_01M969C6SWDXNTJREBXER68RGR` |
| After Revoke: the next one asks again (declined) and `allowances` is empty | `c_01M969SB3EKPW6R7C11RE24NAX` | `c_01M969C9A3173DMTQV58YJWQZJ` |
| Observed read in Ask: `pending` with an `r_` read id, no write slot held; Allow once: `verification: "observed"`, decision `asked` | `r_01M969SZ9YNT9WWVDCB48JEGBK` | `r_01M969CXBGCSB5V4VPFQJ017T2` |
| An unrestricted snippet submitted while that read waited was admitted and asked in its own window | `c_01M969TJVQNYJWBEBMEQC3NHMG` | `c_01M969DGWTTNSJVEQRR0C95RCN` |
| Observed read, Cancel: `not_confirmed`, `declined` | `r_01M969V9XN8C0NKZC6512KSX9E` | `r_01M969E6BM8D5JKBN6NZ64T2BX` |
| Switching to Guarded while a review was open: `not_confirmed`, `withdrawn`, no act | `c_01M969VXY9SF7REVR8ZHAJX2EY` | `c_01M969ETB1H73J9RKAB1HPG1QE` |

Every case passed on both revisions. The evidence logs are `docs/assets/spec11-s5/live/evidence-*.jsonl`.

## Review round (2026-12-06, after PR #61 review)

The window was reorganised so the essentials come before the fold, and the verb arms only once the whole review has been in view
(1.5 s and the details scrolled to their end; again after the session box is ticked for unrestricted snippets). The consent races
were closed (an answer after a stricter mode counts for nothing; the confirmation of an allowed change follows the same withdrawal).
Re-checked live on 2026 SP1.1 (34.1.1) on `7b41de4` with the installed `s11s5` instance:

| Case | Change | Result |
| --- | --- | --- |
| The batch export window as it opens at the laptop's native 144 DPI (`live/recheck-batch-34.1.1-144.png`) | `c_01M96C7QZXVTPWGA8A7PQHY25V` | Heading "Export 8 parts, skipping 6 safety checks?", what it does, the six rule ids, the first six targets with Show 11 more, recovery, verification and the code in view without scrolling; the verb disabled with "Scroll to the end of the review to allow it." Declined. |
| I1 race: Guarded set while the unrestricted review was open, then `approve-override` | `c_01M96C8CZRP86FJYYYZPGEV779` | The window had closed (the driver found no change in confirmation); `not_confirmed`, `withdrawn`, `overridable: false`, `reason: "withdrawn"`, no act, no allowance. The narrower race (an answer already given when the switch lands) is covered by the gate and bridge tests. |

## Windows

- **Live**: `docs/assets/spec11-s5/live/` holds each review as `inspect-override` captured it from the live window (WPF content
  rendered at 96 and 144 DPI): the batch export with its six waivers and the write review inside, the unrestricted snippet with the
  allowance warning, and the observed read. Each capture reports `showActivated: false` and `topmost: true`; the window's own DPI was
  144 on this laptop.
- **Native** (after the review round): `docs/assets/spec11-s5/native/` holds screen captures from a disposable Windows Server 2025
  runner, at native 96 DPI and again at native 144 DPI after the runner's display was set to 150 percent (`hosted-display-144.json`),
  by `SafetyModeDesktopTests.Capture_the_override_review_in_the_real_tray`: a two-part write and an eight-part batch, each as it opens
  (`*-arming`, the top, verb not armed) and read to its end and armed; the unrestricted snippet with the session box ticked and its
  warning; the observed read; and the Safety mode menu with a session allowance and its Revoke item (with the session reference).
  Every window frame was proven in front (`capture-s5-*.json`); the pointer is parked first. [Hosted capture run](https://github.com/M0ooBot/SW-Agent/actions/runs/47689958746),
  workflow on the disposable branch `spec11/s5-capture`.

## Gaps stated plainly

- **Act-time stop.** As in the S4a record, no live route reaches an unprobed act-time rule: the act's recheck refuses a newly
  unobservable document as scope drift first. The Ask stop, the `priorChangeId` resubmission and its single review (with the carried
  waiver shown as found by the earlier change) are covered by the fake-worker bridge tests (`AskModeTests`, `SafetyWaiverTests`).
- **Long batch waivers.** A batch merges one rule's messages across its targets within the wire bound (S4a), so a long message ends in
  "…" in the review. The rule, its summary and the targets list are complete.
