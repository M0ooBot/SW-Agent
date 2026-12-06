# SolidWorks 2026 SP1.1 standard route qualification

On 2026-12-05 the installed SolidWorks 2026 reported `RevisionNumber() = 34.1.1` (executable file version 34.1.1.0011).
SolidWorks 2024 SP5 reported `32.5.0` (file version 32.5.0.0048).

## Reproduction of the refusal

Before this change, the qualification table gave the standard backup restore a known limit on `34.1.1`: "Standard backup
restore requires service STEP provenance on this revision". The limit linked to
[the stock Release service trial](phaseE-service-step.md#stock-release-on-exact-sp11).

A disposable SolidWorks 2026 SP1.1 process (PID 4692) was attached to an isolated Debug bridge built from `main`
(`e9c96eb`) and the installed `sp11` test instance's Native AOT shim. The fixture was a closed copy of the spike 02
box part. The bridge refused every closed route before approval:

- `sw_status.writeCapabilities` reported `export`, `closedNativeEdit` and `nativeSave.saveClosedToCurrentPath` as
  `unavailable` with the `knownLimit` above.
- The standard closed STEP snippet (`Kit.Docs.Export`) was refused at admission with `preflight_failed` on both the
  legacy contract and agent-v1. No change was created.
- An agent-v1 closed native edit (`modifies-models`) was refused by the worker before it inspected the file, as change
  `c_01M94B7CYG4PZ0WHZQMB282FB6`.

The receipt is `C:\SwAgentBuild\sp11-evidence\repro-34.1.1-main.json`.

## Recorded SP1.1 failures

No recorded failure of the standard restore, export or closed-edit path exists on SP1.1:

- The restriction entered with `42e970b` (2026-11-21). At that time the ordinary gate accepted only `34.0.0`, and the
  SP1.1 probe opened only the service route. `StepRestoreAct` therefore refused a restore without service provenance on
  `34.1.1`.
- `51bc925` (2026-11-25, SPEC/08 H1) carried that refusal into the table as a known limit. `f206803` and `66a8fe3`
  added its status and next-step text.
- The linked evidence records successful service exports, replacements and restores on SP1.1. Its one closed-source result
  (`c_01M80C01XSMW3EG8TPJHNF6A03`) is the service open-part route refusing a part that was not open. Its one timing
  failure is a 28.5 s service replacement stopped by the generic 30 s deadline. The service route keeps its 60 s act
  budget, which now follows the route rather than the revision literal.
- `docs/spikes` and `docs/reviews` record no other SP1.1 failure of these routes. The Phase G verification ran the
  A to C suites on `34.1.1` with the same results as on `32.5.0`.

## Installed 34.1.1 qualification

The runs used SolidWorks 2026 SP1.1 PID 19724, UTC start ticks 639321165740567202, started for these runs. The bridge
and worker were the Debug Smoke build of this branch (`d3bbc7e`, `EnableHoldOffProbe` and
`EnableLivePartWriteCandidate`). The client was the installed `sp11` test instance's Native AOT shim. The development
approval driver clicked the real tray confirmation for each displayed change and destination.

The STEP source was `C:\SwAgentSpikes\sp11-qual\src2026\Sample.SLDPRT`, a closed copy of the spike 02 box part.
Open CASCADE imported every published STEP as one valid solid of 114,835.18 mm³, the fixture's SolidWorks volume, with
bounds 100 × 60 × 35 mm. The legacy runs verified continuous source observation and source bytes equal to their backup. Each run
ended with the starting document inventory.

| Case | Export | Undo | Receipt |
|---|---|---|---|
| Legacy closed STEP | `c_01M94EX49DVWSBZZ6TYVNNDTZJ` | `c_01M94EXM6RXGNFVF967KAWT9R5` | `closed-step-34.1.1-1796519907000.json` |
| Replace an existing output | `c_01M94EXXEMCMMW5PKGB22SYBZB` then replace `c_01M94EY5YWTBAS5V5WK91HZ0AR` | `c_01M94EYCPMD9GQ0G75ZRHBXRKQ` restored the first export's bytes, then `c_01M94EYFM3ACBZ1PZ7TJFP2T5A` | `closed-step-overwrite-34.1.1-1796519943690.json` |
| AP214 variant (`AUTOMOTIVE_DESIGN` schema) | `c_01M94EYVP58RM56TD9BFER558N` | `c_01M94EZ5V9G58BNHQX2DCQBTER` | `closed-step-ap214-34.1.1-1796519972459.json` |
| Agent-v1 closed STEP | `c_01M94EZJ4M9RMENCMW4E8P656S` | `c_01M94F0V8YH3DBNGXZ6XBH00C4` | `closed-step-34.1.1-1796519996281.json` |
| Legacy closed STEP beside an open, unchanged bystander | `c_01M94F3YBWWN1NCZP1W9DYPTSF` | `c_01M94F4GBETHY39ZQ1TJWKBJQV` | `closed-step-bystander-34.1.1-1796520108218.json` |

The agent-v1 closed native edit (`tools/e2-agent-coordinate.py closed`) added a named coordinate system to a closed copy
of the spike 02 part in `c_01M94F1MG1GF24JQR6WHN0FTA8` (route `closed-native-edit`, recovery guarantee `backup-restore`).
An independent reopen found the feature, identity transform and unchanged 20 mm extrusion. It also verified the retained
original backup. Confirmed undo `c_01M94F2E7Z9B3YS1BQ63G2N80R` restored the original bytes and geometry. The receipt is
`coordinate-closed-34.1.1-final-1796520050804.json`.

An earlier run of the same matrix on `09b75df` passed the same cases on PID 4692. Its receipts carry the suffixes 1796517044816 through 1796517156398, and
`coordinate-closed-34.1.1-1796516395422.json`.

## 32.5.0 regression

The same cases passed on SolidWorks 2024 SP5 with the same build. The export cases ran on PID 44600, UTC start ticks
639321170102174853. The closed edit ran on a fresh process, PID 45400, UTC start ticks 639321173816433160. The STEP
source was `C:\SwAgentSpikes\sp11-qual\src2024\Sample.SLDPRT`, a copy of a 2024 assembly-qualification part.
Open CASCADE imported each STEP as one valid solid of 31,415.93 mm³.

| Case | Export | Undo | Receipt |
|---|---|---|---|
| Legacy closed STEP | `c_01M94FDCRB4MANX8KQWQAHRM3X` | `c_01M94FDHNY6MJ84J0JJ8KEF0P9` | `closed-step-32.5.0-1796520452524.json` |
| Replace an existing output | `c_01M94FDRZBTF00C3GEXRQ8AQBQ` then replace `c_01M94FDXS65K0Z67GWB3ZDMP7F` | `c_01M94FE1RRTQ7W1JCQ2B4YKBPC` restored the first export's bytes, then `c_01M94FE3ZRHQJQGR4NSN1N2ECY` | `closed-step-overwrite-32.5.0-1796520465755.json` |
| AP214 variant (`AUTOMOTIVE_DESIGN` schema) | `c_01M94FEC0AWDC1GK2C8B6J6B78` | `c_01M94FEGRW8MYW7914PGBQNXAP` | `closed-step-ap214-32.5.0-1796520483899.json` |
| Agent-v1 closed STEP | `c_01M94FEQG84MW4NCX9TYAQYTJ6` | `c_01M94FEYJ99BR498G4XEFR0869` | `closed-step-32.5.0-1796520496936.json` |
| Legacy closed STEP beside an open, unchanged bystander | `c_01M94FFEG9WE3M2Y1G7BCVNYKQ` | `c_01M94FFRP0F700NWEH2WS52XZX` | `closed-step-bystander-32.5.0-1796520514836.json` |

SW-Agent created the 2024 closed-edit fixture in the disposable process. The box part was made by isolated creation
`c_01M94F8NXYANV97TR24KGJ843Y` and first-saved by `c_01M94FA56F15SSFNAM6V7BAP6Z` as
`C:\SwAgentSpikes\fixtures\20261205-202459-spike02\part.SLDPRT`. The closed native edit `c_01M94FJX8X0F8VPRZ3H0T171MY`
and its confirmed undo `c_01M94FK6FE18S8FG0P9VX38RG6` passed the same checks as on `34.1.1`. The receipt is
`coordinate-closed-32.5.0-1796520619424.json`.

All receipts and runner logs are in `C:\SwAgentBuild\sp11-evidence`.

## Not covered

- No existing runner interrupts a closed STEP export through the standard route. `tools/e3-open-step-recovery.py` covers
  only the service route in a probe build. The recovery rows keep their earlier evidence.
- The legacy native closed edit (`NativeClosedPart`) was not rerun. The closed edit above is agent-v1.
- The standard legacy open-part STEP route (`OpenStepSource`, verified on `34.0.0`) is now allowed on `34.1.1` under the
  per-major rule but was not rerun there.
- Changes with 2026 SP0 service STEP provenance now follow the typed service profile: their undo and interrupted-restore
  recovery need the original SolidWorks process, and recovery after that process has exited ends as a terminal `sw_lost`
  conflict. They were previously restored by the ordinary backup actor on any process. No service client ran on SP0 while
  that path existed, so no such record is expected. `ServiceRestoreRestartTests` covers both cases.
- The client was the installed shim, but the bridge and worker were the Debug Smoke build with the probe flags, not the
  published test-instance layout.

## Reproduce

Build `src/SwAgent.Smoke` in Debug with `-p:EnableHoldOffProbe=true -p:EnableLivePartWriteCandidate=true`. Start a
disposable SolidWorks, then run each case separately from WSL:

```
tools/e2-agent-flows.py closed-step <smoke-bin> <pid> <utc-start-ticks> <output-root> <evidence.json> \
    --revision 34.1.1 --source <closed part> --shim-exe <installed shim> --ocp-python <python with OCP> \
    --approval-helper <Windows-local approve-dev-write.ps1>
```

The other cases are `closed-step-overwrite`, `closed-step-ap214`, `closed-step --agent-v1` and
`closed-step-bystander --bystander <part>`. The bystander case leaves its scratch part open, so run it last. The closed
edit is `tools/e2-agent-coordinate.py <smoke-bin> <pid> <ticks> <spike02 run> <evidence.json> closed`.
