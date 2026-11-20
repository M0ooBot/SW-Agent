# Phase E1 closed-part STEP experiment

The experiment uses the existing Phase D NTFS read-handle oplock on the closed authoritative
source. The worker takes an opaque, flushed backup and a separate same-basename snapshot while
observation is armed. It requires matching SHA-256 and independent file identities. Only the
private snapshot enters the Phase D hidden, read-only SolidWorks open. The only supported
experiment input is the disposable spike 02 part with no external references and a known
whole-part volume of approximately 0.00011483517687777564 m³.

## Activation after hidden open

On 2026-11-20, the isolated Debug bridge pinned SolidWorks 2026 SP0 revision 34.0.0 to PID
14944, started at 2026-11-20T04:35:27.1954633Z. Initial open-document inventory was empty.
The fixture came from spike run `20261119-031926-spike02` and was prepared in
`C:\SwAgentSpikes\fixtures\phaseD-undo-9477fd6c03fa426b8ad21a01904d1800`.

The source passed the backup and observation checks, and remained continuously covered at
the checkpoint after the snapshot opened. The isolated snapshot's hidden OpenDoc6 call
returned zero errors and warnings. The worker could measure its expected volume.
Activating the snapshot with `ActivateDoc3` after Phase D restored the visibility defaults
made the document visible. The probe refused before calling SaveAs3. Phase D yielded the
visible document and made it writable, preserving it rather than closing it automatically.
No STEP artifact was produced.

The user confirmed that they had not edited the presented test copy and explicitly authorized
discarding that exact copy. A separately reviewed one-shot Host command checked the original
process generation and exact snapshot path, unchanged backup bytes, current document identity,
clean state, zero selection and idle background UI. It closed that snapshot without saving.
An independent inventory read returned zero. The one-shot command is outside the reusable
diagnostic.

## Direct export from the hidden model

A new disposable fixture in
`C:\SwAgentSpikes\fixtures\phaseD-undo-25db6ca5c1004eb8a84614413299ed4d` tested calling
`SaveAs3` directly on the returned invisible, read-only model. The Host did not call
`ActivateDoc3`. OpenDoc6 and SaveAs3 succeeded, and Phase D closed the private snapshot.
The authoritative source observer was clear after hidden cleanup. The preliminary
SolidWorks-only verifier then called `LoadFile4`, which produced an untitled, dirty
`export.SLDPRT` with a null path. The verifier could not safely close it by the STEP filename
and refused. That private import was preserved. Subsequent trials use an independent
neutral-file verifier to avoid creating such an import in SolidWorks.

Open CASCADE independently read the generated file
`closed-step-e579cf666d25446c8f97f8ec663e9fcd\export.step`. SHA-256 was
`ce5b9de330ae983e83ad5fcccb6204821781818c9b802109a7452982ea4e5cde`.
It was a valid single solid in millimetres with volume 114835.17687777565 mm³ and centroid
(-2.7019486317721606, -0.40278196994042276, 10.793706765996312) mm.

## Controlled runs with continuous observation

An independently launched SolidWorks 2026 SP0 process (PID 34128, started
2026-11-20T10:41:18.1516733Z) was bound by exact generation through the isolated Debug bridge.
The authoritative source was the closed `dimension.SLDPRT` under
`C:\SwAgentSpikes\fixtures\phaseD-undo-f449e285ded1416aa3eaa6f2fbc5d7d5`. Its SHA-256 was
`c3b2f9a6538feed6f737476ec20b1febcdc880e4a65921ba1d383963873ffd4b`. All native copies had
different file identities. The backup and snapshot identities and bytes still matched their
respective baselines after SolidWorks export and cleanup.

| Case | Host file observation | Independently read STEP |
|---|---|---|
| Empty instance | Clear through hidden open, export, close and final comparison. Source identity 8444249305070111 and SHA-256 matched. No Phase D findings. | `closed-step-b311d13d7d644097a7344451fa879ed8/export.step`, SHA-256 `2ba82fe0741cef728dc1734094de24bd06afd078f0f4aa6945325ef6622426fa` |
| Distinct active visible part | Clear. Source identity and hash matched. The other part remained active with volume 9,000 mm³, stamp 112, clear save flag, zero selections and unchanged file hash. It was the only open document after snapshot cleanup. | `closed-step-2e3b1ff97cd3444a80ab3e2b230704fd/export.step`, SHA-256 `ec26ca308941d359d2f5c846b5a94f0325baf9e04bb690ab1315a4d14cbc7479` |
| Same-byte replacement while the snapshot remained open | Refused verified outcome. Windows broke the oplock and source identity changed from 8444249305070111 to 3096224747568282 even though SHA-256 matched. The displaced original retained its original identity and bytes in the private run directory. The decoy remained unchanged. | Diagnostic artifact only, `closed-step-2d0d842fad83433f8110e52d016cab38/export.step`, SHA-256 `31576e4a17c3d3b60c9e812d6f8e0bece9a02f90417fda56e106b2d07e6186cd` |

Open CASCADE independently matched the Host's hashes and read one valid solid in all three
files. The measured volume was 114835.17687777565 mm³ and the centroid was
(-2.7019486317721606, -0.40278196994042276, 10.793706765996312) mm. The negative trial stayed
failed despite producing the right geometry. The Host closed the owned decoy and confirmed an
empty final inventory.

The [SolidWorks SaveAs3 documentation](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDocExtension~SaveAs3.html)
specifies an active source for STEP. The tested SolidWorks build nevertheless exported the
hidden returned model directly with a different model active. This proves a single native
standalone fixture on revision 34.0.0. Assemblies, external references, path-sensitive models,
arbitrary raw COM or file I/O, output publication, restore and other revisions require their
own evidence. Product write entry points were disabled for this experiment.

## Reproduce

Build the Windows Smoke application with `-c Debug -p:EnableHoldOffProbe=true`. Start a
dedicated empty SolidWorks 2026 generation. Use the matching output and exact PID/start ticks
with `python3 -i tools/e2-holdoff-probe.py APP PID UTC_START_TICKS 20261119-031926-spike02` in WSL.
The Debug bridge exposes `closedStepProbe` only with the opt-in build and test jobs enabled.

1. Run `fixture("prepare")` and leave both copies closed. Run
   `tool("test_job", what="closedStepProbe", args={}, timeoutSeconds=75)`.
2. Create the decoy with `measurementFixture` action `prepare`, supplying this process's
   `pid`, its `started` value from status, and the installed `solidworks materials.sldmat`
   library path. Leave this clean visible measurement part active. Repeat with
   `args={"withDecoy": True}`.
3. Run `args={"withDecoy": True, "replaceDuringExport": True}` last. The probe runs its
   authorized same-byte replacement only against the disposable prepared source. Its prior
   file identity is stale afterward. The original and verified backup remain in scratch.
4. Close the decoy through `measurementFixture` action `close` with the same process
   identification and verify the empty inventory. Read the neutral STEP artifacts in a
   standalone acceptance verifier. With Open CASCADE Python bindings 8.0.1.1.0, use
   `STEPControl_Reader.ReadFile`, `FileUnits`, `SetSystemLengthUnit(1.0)`, `TransferRoots`,
   then `TopExp.MapShapes_s` with `TopAbs_SOLID`, `BRepCheck_Analyzer.IsValid`, and closed
   solid `BRepGProp.VolumeProperties_s`. Compare the SHA-256 and measured geometry to the
   Host result. No runtime geometry-verifier dependency is needed in the bridge.

## First worker activation slice

The attended run on 2026-11-20 is recorded under [Attended public STEP export and restore](#attended-public-step-export-and-restore).

At `c401f29` the combined Windows solution built in Debug and Release with zero warnings. The six Debug test projects passed 2,621 tests and skipped 23. Eighteen skips were end-to-end cases that require SolidWorks to be closed. On a separate bridge instance with an empty SolidWorks allowlist, the real shim discovered 16 tools. Both `sw_run_snippet` and `sw_undo_change` advertised write capability. Requesting `route: "undo"` returned `invalid_argument`, named the supported backup route, and left change history empty. Approval layout was checked at 100% and 150% display scaling.

The scoped worker executes the compiled Kit.Docs.Export snippet through the private write runtime. It backs up the observed source and any prior destination under the change ID, stages the STEP inside that backup directory, and publishes with handle-relative no-replace renames. The worker verifies the final source observation, open model state, output identity and hash before recording a verified manifest. Neutral geometry import is part of the disposable acceptance experiment and is outside this worker verification.

The first slice covered standalone closed parts on 2026 SP0 using the Default configuration, with no references, design table or equations, and a verified ownership scope. It initially required an empty output directory or one containing only the chosen STEP file. The next section describes support for existing siblings. The output and backup roots must be on the same fixed NTFS volume. Files with named NTFS data streams are refused before publication. Other configurations, SolidWorks revisions and cross-volume backup/publication remain open.

An explicit restore backs up the current file shown during approval, even if it differs from the original exported file. Restoring that restore reinstates those backed-up bytes or absence. If a later process replaces the destination after approval, the worker preserves that file. Interrupted Acting can recover when the manifest and live file IDs establish ownership. A Verifying interruption retains the destination and backups for inspection.

Native Windows tests cover publication to an unused name, replacement, restore and undo of restore, edits before and after restore approval, a later competing name, and recovery with an unrelated sibling.

## Output trees with existing siblings

The broader worker scope binds a deterministic inventory of existing directories and files in approval. The worker checks the approved directory identities, file identities, and timestamps, and hashes every existing ordinary file. It verifies independent sibling copies under the private `output-tree` directory and commits their original relative paths, metadata, and backup fingerprints in the durable change manifest before acting. It grants publication and restore for one STEP leaf. Restore takes a fresh backup of the current tree and does not replay sibling backups over it.

Windows tests cover nested backups, same-byte replacement after approval, and publication followed by restore while a user edit to a sibling survives. Existing sibling file streams are observed with NTFS oplocks. The worker compares the namespace at preflight, publication, and verification and reports surviving unrelated entries and observable sibling changes as `changedDuringJob`. Transient names created and removed between comparisons are outside the namespace evidence. This remains on the same fixed NTFS volume and refuses ambiguous aliases and additional streams.

## Attended public STEP export and restore

On 2026-11-20 the user approved changes in the actual tray dialog. An isolated Windows stdio client called the public MCP tools through the real shim, bridge and worker in the installed layout. The combined build was `77961e4`. SolidWorks 2026 SP0 revision 34.0.0, PID 14944, had zero open documents at start. The closed source was the standalone fixture from the controlled runs above. Its file ID was 3096224747568282 and its SHA-256 was `c3b2f9a6538feed6f737476ec20b1febcdc880e4a65921ba1d383963873ffd4b`. The worker reported continuous source observation and preserved session state for both exports.

| Operation | Public change ID | Independent observation |
|---|---|---|
| Create `dimension.step` | `c_01M7X2S6DCKR6FKXK6J2F0Z6XM` | One valid solid, volume 114835.17687777565 mm³. Output SHA-256 began `32a24b3f`. |
| Overwrite a seeded `overwrite.step` | `c_01M7X2TKBK4YG5MGP9QP5KPDWW` | The replacement differed byte-for-byte from the seed. Its SHA-256 began `e38e4245`. The sibling `dimension.step` retained its hash. |
| Undo the overwrite | `c_01M7X2W1ZAYDTQW5YCZC6XNM4B` | The restored file matched the complete seed bytes, SHA-256 beginning `ce5b9de3`. |
| Undo that restore | `c_01M7X2X280C2HH59G7J3GHE88X` | Reinstated the replacement bytes. |
| Undo the original create | `c_01M7X2ZK118QJMWCWZR7GZJ6YQ` | Removed `dimension.step`. The surviving `overwrite.step` matched the replacement bytes. |

Pressing Enter and Space in the first dialog left it open. When the last dialog opened, keyboard focus stayed on the same window in another process. A status read for the final change reached its client deadline after 60.095 seconds. The durable record for `c_01M7X2ZK118QJMWCWZR7GZJ6YQ` shows 132.247 seconds between confirmation opening and backup starting. After the user clicked **Remove STEP**, the client retrieved the verified final record for the same change. The bridge released the slot. The same SolidWorks process finished with zero open documents.

The local evidence is under `C:\SwAgentSpikes\e1-attended-20261120b\checked`. It includes the MCP transcript, durable records, independent STEP geometry and byte comparisons, deadline measurements, and final inventory. This run used an isolated Windows MCP client. Installed Codex and Claude Code profile checks and a live negative fixture with equations remain open.

Two earlier attempts exposed defects. A bridge launched inside the Codex Windows app container encountered a redirected backup path after approval. The worker refused during backup. Preflight now pins the configured backup path before prompting. On the normal Windows launch, SolidWorks supplied a design-table object even though `HasDesignTable()` was false and the equation count was zero. The worker now checks the explicit presence flag. That failed attempt also exposed a recovery reporting error. After restarting the repaired bridge on the same data root, the original change `c_01M7X2DS76AWCX2AEACCQMV57K` reported restored absence, kept its original failure code and released the write slot. The next export used that same slot.

## Scope and worker interruption under the packaged exporter

The verified package on SolidWorks 2026 SP0 exposed a path discrepancy. On `6d719a5`, change `c_01M7X7215YV2DK5PC4R0A88HXK` accepted an output folder reached through an NTFS junction and published at its resolved destination. The corrected worker refused the same request before backup, naming the supplied path and resolved location, as change `c_01M7X75YJZE3BGWFJYSFZT19SN`. A separate call with a visible, test-owned source part, `c_01M7X77GBB5H8210XQMYJ00M66`, named the open file in its refusal. The part remained active and clean. Test cleanup then closed it.

Two runs terminated the actual isolated worker after the durable `acting` transition and verified recovery through the restarted worker. The private backup was complete at termination, before STEP publication. The attached SolidWorks process survived.

| Case | Change ID | Observed result |
|---|---|---|
| Destination still absent | `c_01M7X7BMRMDA0W23B6JP05QN92` | Verified original absence, recorded `restored` and retained the original interruption. |
| Another writer created the destination | `c_01M7X7CCQR5G1BMZM68Y3PWQ0X` | Recorded terminal `partial`, named the conflicting destination and preserved the other writer's bytes. |

Both runs released the write slot and finished with zero documents open. The terminal MCP replies, process identities, stage observations and competing file digest are under `C:\SwAgentSpikes\e1-package-auto-6d719a5\crash`.

Two additional cases on `c67f625` distinguished recovery during act from interruption during verification.

| Fault injected on the real installation | Change ID | Durable result |
|---|---|---|
| Terminated the test-owned bridge during `acting` after backup, then started a fresh bridge on the same data root | `c_01M7X7WBM8NDHFVZ2TRK6SGFN9` | The new process advanced the original ID through `needs_recovery` and `restore_pending` to `done`. It verified original absence, retained the backup and released the slot. |
| Terminated the actual child worker after `sw_change` reported `verifying` and the published STEP was present | `c_01M7X7YHMFBZTKJQE3K4PSVXKS` | The report was `verify_incomplete`. The published STEP and backup undo route survived. The 192 MiB sibling retained its complete SHA-256. |

Both isolated process groups exited. The user's SolidWorks process survived both tests. The transcripts and durable records are under `C:\SwAgentSpikes\e1-real-bridge-restart` and `C:\SwAgentSpikes\e1-worker-verify-interruption`. SolidWorks process loss is a separate case.

On `5a00905`, a second bridge interruption exercised the other side of the durable act boundary. Once `sw_change` reported `verifying` and the STEP existed, the test terminated its bridge (PID 95084). The replacement bridge (PID 72436) returned change `c_01M7X8R168ZMYYE9EMAMQ1KM5W` as `verify_incomplete`, retained the backup undo route and released the write slot. The published STEP had SHA-256 `f80ed38b6985f2250df0100c0b277eddcc27dc138ec7adabcd0ed451439ffae2`. The 192 MiB unrelated file matched its original hash. The transcript and final record are under `C:\SwAgentSpikes\e1-bridge-verify-interruption`.

## Multi-file recovery and SolidWorks process loss

These checks used SolidWorks 2026 SP0 and disposable files. The regular interactive SolidWorks process was PID 14944. The tested closed-file worker code was integrated through `82f6da0`. Two later changes to the MCP tool descriptions are included in `2022f74`.

| Case | Observed result |
|---|---|
| Two closed parts | The private fixture ran the production batch actor on two independent parts. Both dimensions changed from 20 to 25 mm. Change `c_01M7XCE1EN9M74X7892N0RZCRS`, backup undo `c_01M7XCE43WJY3Y6T7JFBSAQC77` and undo-of-undo `c_01M7XCE5DPBF438H97WVS1T7TW` recovered both original and both edited file hashes. |
| Public batch cancelled | The installed MCP route showed one approval for both paths. Owner cancellation of `c_01M7XB47W8WMDQ4CDZTPY7WGGX` completed before backup or act. |
| Public batch approved | The user clicked **Edit parts** once for `c_01M7XFHA0TTE4W74HKQPBDDGCR` at the real Windows tray. The durable stages included confirmation, backup, act and verify. The worker verified both selected dimensions changed from 0.020 to 0.025 m. Independent measurements on each part increased from 114835.1769 to 139895.7966 mm³. The two retained backups matched their respective originals. The transcript is under `C:\SwAgentSpikes\e1-attended-native-batch-2022f74`. |
| Worker terminated between two recoveries | PID 93776 stopped with item one durably restored and item two published. A later writer replaced item one. The replacement worker preserved that file, named the conflict, and restored item two byte for byte. Repeat recovery converged. A separate explicit restore from the partial batch backed up the later writer's state and restored both originals (`c_01M7XBGP1C4PZWJ9G2WK09P3ME`). |
| Ownership in a second process | With an unrelated part open in test-owned PID 64636, public export `c_01M7XA701114ZRBBNG6CJAWXEQ` succeeded. Opening the actual source in that process made `c_01M7XA748BKSGCJMBQWNDV7R7Q` refuse before acting and name its path and PID. The worker also named the PID of a starting instance whose ownership could not yet be observed. |
| SolidWorks exited during act | The fixture terminated only its own process, PID 88456, after change `c_01M7XC7ZRV8Z81EKQ3F33M9X5S` durably entered act. The replacement attached to PID 14944. The report retained `sw_lost`, verified the original absence of the output and recorded the recovery outcome `restored`. |
| Target opened after admission | A second worker opened the disposable target after `c_01M7XCHYETWYCEACY5M23CDY9F` entered act. The actor refused to save. The open target stayed clean at 20 mm, and the diagnostic named the path and its owning PID. |

The durable records, process identities, hash comparisons and independent reads are under `C:\SwAgentSpikes\e1-native-batch-live` and `C:\SwAgentSpikes\e1-owned-rot`. The final cumulative Windows runs had 2,706 passing tests, 23 skips and zero failures. Debug and Release built without warnings. Eighteen end-to-end tests require an environment without a running SolidWorks process.

## Tray Stop now during an export

During change `c_01M7XFPJWJX4VJZAVCG72HCS4D` the user opened the notification-area menu and could not see **Stop now**. The worker's quiet write stage ran for 120 seconds. A Windows regression reproduced that the supervisor did not notify the tray when the job started. The fix refreshes the menu at dispatch and completion, and shows the instance name on the menu of a named bridge. The combined build at `a143b50` passed 2,707 Windows tests, with 23 skips and zero failures. Debug and Release each built without warnings.

The first attempt and a five-minute run after the fix (`c_01M7XG86GB96WGT0S8N8M00R0Z`) completed their exports normally. Neither recorded a stop event. Their public change histories, timings and bridge logs are under `C:\SwAgentSpikes\e1-attended-stop-now-2022f74` and `C:\SwAgentSpikes\e1-attended-stop-retry-2022f74`.

The opt-in Windows integration test exercised the enabled WinForms **Stop now** menu item using `PerformClick`. A real shim had dispatched the verified AP214 package to a real Host on SolidWorks 34.0.0. Change `c_01M7XH1NYYTPZ9PDDR64HFYR82` reached durable act with its backup complete. The menu action produced the `worker.stopNow` event. The replacement Host (PID 83612, following 92508) reported the tray cancellation and a verified `restored` outcome. Source geometry and backup bytes matched the baseline, and the intended output was absent. The next public export `c_01M7XH26SY825Q3EBVXQV2Z4AH` completed successfully. The final status had zero open documents and a free write slot. The test activated the actual menu item programmatically. The transcript and bridge log are under `C:\SwAgentSpikes\e1-stop-programmatic-package-e`.

## Closed linked native part

Public change `c_01M7XJD8AR8SMV52D6HCB256VE` on the baseline refused a clean, closed derived part and named its resolved native dependency. The linked actor now requires the saved and resolved reference graphs to agree, backs up every member on the same volume, and relinks only private copies before it opens them. It reopens the staged edit against the private graph, restores the staged file's original links, and verifies the published object and unchanged dependencies. Ownership, paths, fingerprints and links are checked before publishing or restoring.

On SolidWorks 2026 SP0, the exact linked package `2.2.0-e1.10` completed public change `c_01M7XKB45XHZFKR0YRHGVAG9VQ` through the real Windows shim, bridge and worker under the normal verified-package policy. The independent read found the local dimension at 25 mm instead of 20 mm and a volume of 28 instead of 24 cm³. It independently resolved the original dependency and confirmed its unchanged hash. The durable record lists both parts and their retained backups, offers undo, and has no confirmation stage. The independent-only script refused the same linked target as `c_01M7XKB3YE4XQ9FZEBJHEDDJXA`. The public transcript, independent reads, change record and backup manifests are under `C:\SwAgentSpikes\e1-clean-closure-public`.

A separate private worker proof using disposable files and the exact executable script body exercised the native edit and confirmed-restore actors directly. The first restore recovered the original native hash, reference, dimension and volume. Undo of that restore republished the edited hash and geometry. A final restore returned the original. The dependency retained its identity and bytes throughout. The worker finished with zero documents open and no hidden-document findings. Evidence is under `C:\SwAgentSpikes\e1-clean-closure-transaction3`. Explicit public restore still requires confirmation.

## Scoped C# file claims

A public MCP regression used the Windows bridge, real worker and an isolated
SolidWorks 34.0.0 generation. The test's approval presenter grants only the
synthetic regression request. It stages a STEP via Kit and then calls
`ctx.Failed`. Before reconciliation, change `c_01M7XN79GHBREDTZPVPTKSWK34`
published the output and reported verified success.

The same regression after the fix exercised the following cases.

| Claim | Change | Observation |
|---|---|---|
| Explicit failure after private staging | `c_01M7XNBBV2FZEF2ATFMYQ818YW` | Failed with the supplied path and detail. Recovery verified the original absence. |
| Creation of a different, undeclared name | `c_01M7XNBCS9AQPW0WH5VC3S2YWK` | Named the claim and verified the selected output was still absent. |
| Approved creation and an independent skip note | `c_01M7XNBDDDT38NANVK3MSB22TF` | Published the verified STEP and retained the skip as a script report. |
| Creation claimed for an occupied approved leaf | `c_01M7XNBE1JFNE0G0XEPS1GM4Y9` | Failed and preserved the existing output byte for byte. |
| Modification claimed for the approved existing leaf | `c_01M7XNBEPJMS0Z13YH912J0V0J` | Verified replacement and retained the matching claim. |

A claim records what the script reported. The actor independently establishes
the actual file outcome before reporting success. On an early failure it
retains the first error and checks the armed source, output and session
observations before releasing them. An outstanding change or unavailable
required comparison is named in the final report. A selected-file restore
with unresolved watched state is a terminal partial result.

One further regression wrote `independent.txt` from the test process while
the actor was running, then made the script report a failure. Before this
fix the report claimed a full restore. After the fix, change
`c_01M7XNNZK6BPDSYDPP6YQ7Y9ME` retained the original script error, named the
sibling under `changedDuringJob`, and reported `partial` with a verified
restore of the selected destination's absence. The sibling kept the
independent writer's exact contents. The before and after logs are
`C:\SwAgentSpikes\e1-scoped-claims-watched-red.log` and
`C:\SwAgentSpikes\e1-scoped-claims-watched-final.log`.

The source and all outputs were disposable. The test ended with zero
documents open. The red and green logs are at
`C:\SwAgentSpikes\e1-scoped-claims-red3.log` and
`C:\SwAgentSpikes\e1-scoped-claims-final.log`.

## Scoped file scripts

An installed baseline call refused a native snippet variant with only an explanatory comment. The identical request with the historical body reached the attachment gate. The two responses are under `C:\SwAgentSpikes\e1-general-profile-baseline`. Equivalent and distinct C# bodies now use a grant for the declared operation. This covers closed STEP export and the supported native dimension, rename and grouping operations. Declared package roles become the names passed to `ctx.Params`, and the approval or reviewed installation binds the exact executable bytes and their arguments.

Package `2.2.0-e1.12` ran the separately verified `project-step-delivery` script through the real shim in change `c_01M7XMXZQRAV9VM6JJDTVFQKM4`. The code uses local variables, a scalar `model` target role, a `deliverables` folder role and an explicit AP214 parameter. Open CASCADE independently reopened one valid solid of 114835.17687777565 mm³. The AP214 file SHA-256 was `c1ac9983929f1a127935a3390c5b7b8bd9d7b9d0cc46b67f278c16deab8cef56`. The transcript, durable change and independent geometry are under `C:\SwAgentSpikes\e1-general-file-public`.

On the real worker, a one-off C# rename using a local variable and callback persisted the feature name with unchanged volume. The restore recovered the exact original native bytes. A claimed export without a stage and a caught attempt to use an extra Kit destination both failed before publication. A temporary output-tree change during the body invalidated the required observation. A file claimed before publication remained untouched and was reported as a recovery conflict. Private fixture evidence is under `C:\SwAgentSpikes\e1-general-file-native-pass` and `C:\SwAgentSpikes\e1-general-file-actor`. Explicit public undo still requires approval.

The STEP actor checks the approved output tree continuously through the trusted body, including temporary entries during that interval. A filesystem observation alone cannot identify the writer. During publication the gate uses its pinned, fingerprinted destinations and samples siblings again. Verification does not cover arbitrary paths outside the watched set. The separately reviewed neutral import retains its own AP214 subset, and only the existing `convert-step` route implements a packaged dry run.

In public change `c_01M7XNER5Q5BTQB2YAQA3C1JM8`, an independent PowerShell process created and deleted an unrelated directory after the durable act boundary. The exact reviewed package ran while the Windows filesystem observer recorded the change. Its terminal record reports `changedDuringJob` without naming the script as the writer. Required observation of unchanged output scope could no longer be proved, so the selected STEP was never published. Recovery verified original absence, retained the backup and preserved the sibling hash. The worker finished with no open documents or held write slot. Evidence is under `C:\SwAgentSpikes\e1-general-file-external-verified`.
