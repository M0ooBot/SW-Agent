# SPEC/11 S2 live acceptance

Stage S2 (unrestricted snippet, Auto approval skip) on disposable SolidWorks sessions through the installed Debug test instance
`s11s2` (`--test-headless --test-commands --sw-pid --test-allow`), driven by `tools/s11-s2-acceptance.py` over the installed
shim. Fixtures were copies of the S0b veto parts and assembly saved by 2024 SP5. Run on 2026-12-06.

| Case | 2024 SP5 (32.5.0) | 2026 SP1.1 (34.1.1) |
| --- | --- | --- |
| #51 fresh session: first unrestricted job on an open assembly adds a second part and saves | pass, `c_01M952B94594QJ0ZNSQZEFBBAD` | pass, `c_01M95215Y4B48VFQEDRVTYQMMN` |
| auto_unrestricted_basic (#12: driving dimension of a part the assembly loads hidden) | pass, `c_01M952BTCMXPDZ7DJJ26AF53RV` | pass, `c_01M9521HQFWM0WS509JC1NFZK6` |
| auto_unrestricted_floor (save vetoed, close reported, live copy holds the unsaved value) | pass, `c_01M952DGPVQNPZ4WG10APDRZBN` | pass, `c_01M9522TR8XBQD1K9XKH39CPHF` |
| auto_approval_skip, closed native edit and its undo | pass, `c_01M952HNMB4KC1WNXA3NTEPB02`, undo `c_01M952JVZP1D6CEJDYXJV4A7J4` | route unavailable on SP1.1 in every mode (phaseE-service-step.md) |
| auto_approval_skip, live save | pass, `c_01M952FCKW91B69S74SXV8M1Z8` | pass, `c_01M95248WWP7RFRE5HFAN0D7JR` |
| auto_approval_skip, first save | pass, `c_01M952KR22WHFQJ3DEW3WHPGET` | pass, `c_01M9526TKA7RSTVFT0W8CA14Q9` |
| auto_unrestricted_interrupted (worker killed while acting) | pass, `c_01M952MZVR2VNNVXRWGXRVR9TR` | pass, `c_01M9527XW15SCENR8EKQR4Q9ER` |
| guarded_unrestricted | pass (refused before admission) | pass (refused before admission) |

What each case checks:

- **#51**: SolidWorks stays alive, and no Application Error or Application Hang event names its process.
- **basic**: the edited part is hidden (`Visible` false) and listed under `documents.dirtied`. The receipt has no `healthChanges`.
  No visible `#32770` window belongs to the SolidWorks process, and no new `watchdog.dialogText` line is in the bridge log.
  `Kit.Read.Health` reports no rollback state, and a follow-up rebuild of the assembly still sees its 2 components.
- **floor**: `Save3` on the dirty bystander returns false and the bystander stays dirty. The file's SHA-256 is unchanged.
  `vetoedSaves` has the `floor.save-writes-bystanders` row. The close is reported in `floorBreached` as
  `floor-ask.discard-unsaved`, and its `earlierState.liveCopy` names the live copy. `sw_status.floorBreaches` shows the breach
  once, then not again. Opening the live copy reads the unsaved dimension (0.024 m, against 0.020 m on disk).
- **approval skip**: every route reports `policy.consent` `mode-skipped` and shows no window, and the backups are verified. The
  undo restores the closed part byte for byte (SHA-256).
- **interrupted**: the outcome is `partial`, the copies are listed, and the write slot is free after the worker restarts. The next
  change is admitted and succeeds.
- **guarded**: the refusal is `preflight_failed` with `mode.unrestricted`, class `mode`, `overridable` true, and no change ID.

Notes:

- SolidWorks 2026 SP1.1's CAM add-in asks "Save changes to ...?" before a dirty document closes. While that prompt is open, an
  unrestricted snippet waits, `sw_status` names the prompt, and the bridge logs `watchdog.dialogText`. SW-Agent never answers
  it. The runner answers No on its own disposable session, and that answer is recorded in the evidence.
- Start-up boxes of a SolidWorks the runner started ("A journal file could not be created") are acknowledged and recorded.
- Evidence: `C:\SwAgentSpikes\s11s2\20261206-015708-2024\evidence.jsonl` and
  `C:\SwAgentSpikes\s11s2\20261206-015153-2026\evidence.jsonl`. Every MCP answer is recorded in full.
