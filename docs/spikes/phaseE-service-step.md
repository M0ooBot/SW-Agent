# E3 service read and dirty-part STEP experiment

On 2026-11-21 the Windows run used SOLIDWORKS Design Premium for Students 2026 SP1.1
(`RevisionNumber() = 34.1.1`, executable build `34.1.1.0011`), SW-Agent Bridge 0.1.0
and Kit 0.6.0. The fixture generator created the model through SolidWorks. An
isolated Debug bridge bound each run to one fresh process by PID and UTC start time.
The control build with the ordinary revision gate successfully read the dirty
document over the public service pipe, then refused export before preflight with
`bridge_unavailable`. The gate still qualifies SP0 (`34.0.0`) in ordinary builds.
The installed host could not test that SP0 path live.

## SP1.1 opt-in and result

Build Debug `src/SwAgent.Smoke/SwAgent.Smoke.csproj` with both
`-p:EnableHoldOffProbe=true` and `-p:EnableOpenStepSp11Probe=true`. Run
[the Windows acceptance client](../../tools/e3-live-service-proof.py) against that
output with the guarded fixture run, an isolated generation, and a Windows-local
copy of [the approval helper](../../tools/approve-dev-write.ps1). The client's
`--exercise-restore` adds an existing-output replacement and restore control.
`--cancel-only` runs the held-confirmation owner and source-preservation control.
The probe build allows SP1.1 only for the fixed service open-part STEP profile,
the corresponding retained output restore, and recovery of that exact approved
service export on the same SolidWorks process generation. The bridge
requires the explicit `--test-approve-writes` binding and checks the worker's
capability and generation at admission, confirmation and act. The Host checks the
revision at live-source capture, and again at act with the retained live-source
token. Existing closed and other write profiles retain their qualification.

Run `e3livef793d621b009` bound PID `28896` at UTC ticks `639309056031306428`.
The public service negotiated `listOpenDocuments` and `exportOpenPartStep` on the
same pipe as MCP. The read returned one dirty document in 77 ms of worker time.
The export's client, initiating-session metadata and study ID appeared in
`sw_status`, `status.json`, and durable change history. The client disconnected
and resubmitted with the same owner and key during the job and after completion.
It recovered the same job, change and terminal outcome. Three one-second polls
while waiting for approval added zero worker dispatches.

| Control | Result |
|---|---|
| Create | `j_01M80BXQNZ4SXB8WTM1BTNK7BG` / `c_01M80BXQNZ4SXB8WTM1BTNK7BG` completed preflight, real WPF approval, backup, act and verification. Worker preflight took 2.303 s and act took 24.976 s. |
| Replace | `c_01M80BYQVFQYEGXBB0M9JKE8C1` backed up a distinct 1,680 mm³ seed and replaced it with the unsaved part geometry. Worker preflight took 2.578 s and act took 28.473 s. |
| Restore | `c_01M80BZRQQE5MTKV9S762JX6M4` restored the exact seed bytes, SHA-256 `001687FCC155D62E479E3A85D548075038E8DEB33EF89814A18DBF397C200667`. Worker preflight and act took 120 ms and 421 ms. |
| Closed source | `c_01M80C01XSMW3EG8TPJHNF6A03` ended `preflight_failed` in 83 ms with no new STEP. The same saved part had already been closed under the fixture's identity guard. |

The live `Boss-Extrude1` stayed dirty at 22 mm in `Default`, stamp 158. Its
SolidWorks volume was **124,859.42477796083 mm³**. Open CASCADE imported a single
valid solid from the published STEP with volume **124,859.42477796077 mm³**.
The 67,694-byte published STEP hash
`25B5CB369DEEB7693D301DCC5506E1C75952818633225E5A10C6ECDD1889DCA8`
matched the worker's staged hash. The worker's original and backup fingerprints
matched the saved baseline
`945F7DA956277E640B5C14D000580781975DA0D96FD78298C8BFC5A69B4ADC1B`.
The guarded cleanup independently reopened that source clean at 25 mm. It closed
the document and verified an empty inventory before ending the disposable process.
The retained STEP and JSON trace are `work/e3-live-evidence/read-export-04.step`
and `work/e3-live-evidence/read-export-04.json` in the Windows run workspace.

The development helper invoked the actual armed confirmation path, bound to the
recorded nonce, plan hash, action, destination and process generation. Windows
did not expose the input desktop cursor or foreground window to this run. Those
diagnostics are null. The probe establishes this service exchange and these
guarded operations on SP1.1.

The follow-up cancellation control
`j_01M80DH4A6FTA1CNE6ZF2R9EDK` / `c_01M80DH4A6FTA1CNE6ZF2R9EDK`
rejected a second service identity with `not_found`. The owner cancelled the
unapproved change, which ended `cancelled` before act without producing a STEP.
The exact live source remained unchanged, reopened clean at 25 mm on disk and
closed under the fixture guard. The trace is
`work/e3-live-evidence/service-cancel-06.json`.

## Restart recovery and stale approval

The isolated [restart trial](../../tools/e3-open-step-recovery.py) paused the
approved service export immediately after its output manifest reached Published
and before the worker acknowledged Verifying. The harness checked the output
hash, change ID, owner, plan digest, both process generations, and worker
executable and parent before ending its exact bridge. The owned worker exited
with it. SolidWorks itself kept running under the original PID and start time.

| Trace | Outcome |
|---|---|
| `step-recovery-02.json` | A fresh bridge reattached to SolidWorks PID 46468 and recovered the interrupted create. It moved the unverified STEP to its own recovery archive and left the original destination vacant. The owner resubmitted with the same key and received the same job, change and `bridge_restarted` outcome with recovery stage `restored`. Durable history has one act and no verification boundary. |
| `step-recovery-03.json` | A later writer claimed the output after the exact bridge and worker exited. Restart recovery reported `conflict`, retained the later file at SHA-256 `26BC00AAB228090C3200C04BADB0B00620DF848F2FEF515CD61DFF8A07E85A7C`, and replayed the same terminal outcome to the owner without another act. |
| `step-recovery-04.json` | A later writer claimed a vacant destination after the actual Create confirmation and the durable Backup boundary. The normal worker guard returned `preflight_failed` with “The output tree no longer matches the approved inventory.” The change advanced from Backup directly to Done. The competing bytes remained unchanged. |

The final typed candidate also passed Create, Replace and the first linked
Restore in `typed-service-step-01.json`. The separate
`typed-service-step-approved-lineage.json` records each approved plan hash and
the exact service origin. The linked Restore records the Replace change ID and
its service job and revision, under the Restore's own plan hash.
`typed-step-recovery-05.json` repeats the actual bridge interruption and
successful forward recovery with the typed service provenance in the signed
approval.

The live source in each trial still measured an unsaved 22 mm. The worker
independently reopened saved 25 mm geometry, matched its original file identity
and hash, and verified an empty inventory after cleanup. The Windows run
workspace holds the JSON traces under `work/e3-live-evidence`.

An interrupted first linked restore has its own recovery change ID and retains
the original export's signed service identity. The bridge revalidates the
original approval, precise output scope and same SolidWorks generation before
dispatching that recovery. Wire tests cover the distinct original and restore
identities. A restarted bridge with a fake worker dispatched recovery exactly
once for a matching original approval. Changing the original path or the
directory identity in separate trials kept the restore pending with zero
recovery dispatches.
[Interrupted restore regression](../../tests/SwAgent.Bridge.Tests/Jobs/ServiceRestoreRestartTests.cs)
The live restart trials above interrupt the forward export. The corresponding
interrupted-restore fault trial remains open. A first linked restore retains
its backups without offering an unsupported automatic redo on SP1.1.

SP1.1 remains an explicit Debug qualification. The live tests used the guarded
Debug approval path. The ordinary Release executable refused the isolated
instance switch, and its service admission tests refused SP1.1 and SP1.2.
Qualifying SP1.1 for Release still requires an isolated ordinary-build run
through approval, restore and recovery. Native, closed-source, package and
other E2 writes retain their established qualification. The installed Sim
workflow and [study-slot experiments](phaseE-study-slot.md) have separate
acceptance cases.
