# X3 assembly experiments

The disposable STA spike is `spikes/Spike09.Assembly`. It uses the shared spike process ownership rules and requires COM revision `32.5.0` or `34.1.1`, according to the selected year. With another SolidWorks open, its explicit run-beside flag allows a new process. It binds through the launched PID's ROT moniker and checks the process ID before operating on fixtures.

```powershell
$env:SWAGENT_SPIKES_ROOT = 'C:\SwAgentBuild\x3-assembly-spike-data'
& <repo>\tools\e3-assembly-experiments.ps1 -Year 2024 -Cases '1,2,3,4,5,6,7'
```

The run logs JSON lines under `runs\<run>\spike09.jsonl`. An untitled-component insertion can raise the native Save As dialog. To observe whether the call can insert the part without a saved file, cancel only the dialog in the spike-owned window and confirm the offered filename is the fixture's untitled part. The two insertion API attempts can each raise the dialog. When starting beside another session of the same release, SolidWorks can also show its second-session journal warning before startup completes. Acknowledge that warning only in the spike-owned window. The spike never proceeds through an unrecognized startup dialog.

For the development machine with the separate CAD slot available, [the guarded runner](../../tools/e3-assembly-experiments.ps1) checks the registry executable's version, the launched PID generation, the native COM revision and the case log before handling an exact owned dialog. It posts only the native acknowledgement for the second-session journal warning or Cancel for the exact fixture Save As. It writes each handled dialog to a receipt beside the spike logs.

## Scope of the checked copy

The copy contains the assembly document and keeps references to the original child paths. The fixture measures two resolved direct occurrences. It does not archive or qualify a general assembly dependency closure. The original 32.5.0 trial captured clean and dirty sources but independently reopened only the dirty copy, after closing every open document in the same owned process. The revised harness reopens both copies from an empty inventory and checks exact original child paths, child sketch and dirty-state witnesses, and the expected mate inventory. The live-session reopen of the dirty copy intentionally tests binding to the already-loaded child. The empty-session reopen tests what the assembly copy actually preserves from disk. It is not a fresh process or a study-slot verification.

The [E3 separate study-slot trial](phaseE-study-slot.md) used a retained assembly capture with a copied dependency. It demonstrated isolation from the loaded original child in a distinct SolidWorks process on 34.1.1. It did not test X3's assembly-only copies or qualify that recovery mechanism on both revisions. The [private desktop study trial](phaseE-private-study-desktop.md) covers the later study startup approach.

## Measurements

The 32.5.0 entries combine the original run and the follow-up runs identified below. The revised hold-off case verifies that the owned frame and overlay are visible throughout the native mate call and checks the command flag and healthy rebuilt mate. The interference case requires one positive-volume result for the expected occurrences and classifies the operation by comparing complete open-document inventory, active configurations, persistent identities and marks for selections, update stamps, feature trees and saved file hashes before and after.

| Experiment | 32.5.0 | 34.1.1 |
|---|---|---|
| 1. Insert an owned untitled part | `AddComponent5` followed by `AddComponent4` with the untitled source title each showed Save As for `Part1.SLDPRT`. Both dialogs were cancelled. The result was null, and `Part1` still had an empty path. Neither call permits the desired no-save insertion in this fixture. No assembly referencing this part existed to save. | Both API attempts opened Save As for `Part1.SLDPRT`. Both were cancelled. The result was null and no occurrence or saved part remained. |
| 2. Checked copy | Copy succeeded with errors and warnings 0. The clean source stayed clean at stamp 106; the dirty source stayed dirty at stamp 107, and its dirty child stayed at stamp 104. The original file hashes matched. In both the loaded-session and empty-session reopen the dirty copy held the unsaved mate with native error 0. While the original child was loaded, the copy bound to its unsaved sketch. After closing every document and reopening, the copy kept its original child path and the child opened clean without the unsaved sketch. Earlier [Spike 3](03-saveas-copy-replace.md) likewise found that an assembly-only `SaveAs3(Copy \| Silent)` retained the original component paths and carried the assembly's unsaved state. A dirty component's own unsaved state required a separate part copy. | Clean capture preserved stamp 106 and the clear flag. Dirty capture held stamp 108 and the set flag, leaving the dirty child at stamp 108. The dirty copy held the unsaved mate with error 0 in both reopens. Only the loaded-session reopen saw the unsaved child sketch. Clean and dirty copies separately reopened from empty inventories with their original child paths. |
| 3. Component and mate identity | Original `GetPersistReference3` tokens resolved with status 0 after a structural edit, after renaming both objects, and from a newly started client process attached to the same SolidWorks. The component instance ID 25 also resolved through all three checks. | Both original tokens resolved with status 0 after the insertion, each rename and a fresh client. The component instance ID 23 agreed. |
| 4. Component dirty flags | Both inserted parts and the uninserted control remained clean at stamp 104 before and after the two insertions and coincident mate. The assembly stamp rose 102 → 106 → 107 and its flag became set. Saved part hashes matched. | Both inserted parts and the control remained clean at stamp 106. The assembly stamp rose 102 → 106 → 107 and its save flag was set. Saved part hashes matched. |
| 5. Mates during input hold-off | A coincident mate rebuilt with native error 0 while the verified owned frame and overlay were visible and CommandInProgress was set. The hold-off and command flag restored. | The visible overlay was owned by the pinned frame, the keyboard hook was installed, and 29.42 s of hold remained at successful rebuild. CommandInProgress stayed true, native mate error was 0 and there was no warning. Both the hold-off and command flag restored. |
| 6. Interference read | The marked plane returned zero results. The explicit Anchor-1 and Drive-1 pair returned one interference of 1.677530496433297e-5 m³. Both invocations cleared the exact selection and changed the assembly save flag from clean to dirty without moving its stamp. Part document states and saved file hashes matched their respective baselines. | The same marked-plane and component-pair outcomes, including volume 1.677530496433297e-5 m³ for Anchor-1 and Drive-1. Both calls cleared the selection and dirtied the assembly without moving its stamp. Part document states and saved hashes matched their respective baselines. |
| 7. Assembly-plane angle drive with a gear pair and floating follower | A temporary angle between an assembly plane and a driver-occurrence plane held at 30° and 60° with no mate errors. A native 1:1 gear mate turned the second component in the opposite direction. The floating follower rotated 30° and its XY position moved from (30.00, 17.32) to (15.00, 25.98) mm. After returning to 30° and deleting the angle, its equation and its global, the largest absolute entry difference over all five frames was 1.11e-16 (tolerance 1e-9). Equation rows and existing mate names matched, no feature errors were reported, file hashes matched, and the assembly save flag was set. | The two gears and follower turned as in 32.5.0. Both fixed anchors stayed put. The final maximum transform delta was 1.11e-16 and equation, mate, error and file checks passed. The save flag was set. |

Evidence for the five completed experiments is in `C:\SwAgentBuild\x3-assembly-spike-data\runs\20261130-223420-spike09\spike09.jsonl` (`untitled.insert`, `copy.*`, `identity.*`, `dirty.operations` and `drive.*`). Win32 control reads confirmed `Part1.SLDPRT` in both dialogs. The first native low-memory warning appeared while creating the experiment 4 fixture with three other SolidWorks instances running. The warning cleared and the case continued as an independent fixture exited. A second warning interrupted experiment 3 after insertion. The operator cancelled the driver before declining that owned warning. Experiment 3 finished and the driver stopped before experiments 5 and 6, then called ExitApp on its owned PID.

### Follow-up on 32.5.0

The revised harness ran cases 5, 6 and 2 on November 30. In case 5, the native coincident mate rebuilt with error code zero while the pinned frame and input overlay were visible and CommandInProgress was set. Case 2 reopened the clean and dirty assembly copies separately from an empty inventory and passed both sets of dependency and mate checks.

Case 6 began with one marked plane selected in the assembly. The interference manager returned zero results, cleared that selection and changed the assembly save flag from clean to dirty. Disk hashes and all three component document states matched their starting values. This invocation fails the verified-read contract.

The raw evidence is in `C:\SwAgentBuild\x3-assembly-spike-data\runs\20261130-225439-spike09\spike09.jsonl` under `hold.mate`, `interference.read` and `copy.reopenFromDisk`.

The two-witness rerun on December 1 verified the positive component-pair result. Its receipt is `C:\SwAgentBuild\x3-assembly-spike-data\runs\20261201-004938-spike09\spike09.jsonl` under `interference.read` and `interference.classified`. Owned SolidWorks exited with an empty document inventory.

### 34.1.1 run

All seven cases ran on a single disposable SolidWorks process. The [guarded runner](../../tools/e3-assembly-experiments.ps1) wrote the case receipts in `C:\SwAgentBuild\x3-assembly-runs\2026-d8b9d4fa85b241a8aa514e7880a007bf\stdout.jsonl` and the exact second-session journal acknowledgement and two fixture Save As cancellations in `dialogs.jsonl` in the same directory. Each uses the spike-owned PID and recorded process start time. All seven `case.done` receipts were present.

## Installed live-edit candidate

The first Debug candidate verified one assembly configuration with resolved top-level saved part occurrences. Release now advertises the qualified route. It also describes directly suppressed and embedded virtual parts, verifies the same supported structures after act and refuses graphs it cannot check. [Later installed occurrence-state checks](#installed-occurrence-state-checks) Its current verification covers standard assembly reference planes and supported sketches, component states, ordinary document properties, supported mate definitions and exact endpoint witnesses, and the active equation table. Newly introduced occurrences require explicit saved native part inputs. The owned-artifact cleanup keeps objects whenever a configuration, dependent feature, mate or endpoint cannot be verified. A durable receipt binds the exact SolidWorks generation, owning session, target assembly, source file state, and created object references. Untitled cleanup requires the original worker and document reference. Saved-assembly cleanup can rebind a document after worker replacement using the bridge-held native lock identity and the other lifetime checks below.

The scoped edit compares its final native snapshot with its entry state. A failed exit observation remains a verification failure if the snippet catches it. Intermediate motion is recorded on native rebuild notifications, with a separate explicit observation available for a move that issued no rebuild. The [installed runner](../../tools/e3-assembly-live-edit.py) checks the rebuild-driven turn without explicit sampling. It also checks no-op equivalence, a caught explicit-scope failure followed by cleanup, and a caught ordinary-feature rename. Its optional settings cases exercise the normal preference and Batch path and the replacement worker's journal replay. The focused whole-change restoring run is recorded below. The remaining cases have separate acceptance criteria.

### Independent reopen of the installed clean and dirty checkpoints

After the original native qualification fixture discards its documents and exits, the guarded runner can replay the exact installed `clean.json` or `dirty.json` matrix receipt in a new disposable SolidWorks process. Pass its SHA-256 as `-CheckpointReceiptSha256` and the source receipt path as `-CheckpointReceipt` to [the runner](../../tools/e3-assembly-experiments.ps1). Use the matching year and the exact `-RunBeside` generation when another authorized process is present. Build `Spike09.Assembly` and supply that build with `-SpikeExe`.

Before starting CAD, the replay checks the receipt digest, original fixture retirement, durable change and checkpoint manifest, and saved family and checkpoint hashes. Starting from an empty inventory, it opens the exact retained copy read-only and compares original occurrence paths and resolved models, configuration and transforms, plane names, mates and native diagnostics, and equation values. It checks that the later-added occurrence and mates are absent. If implicit dependency loading cannot establish read-only child state, `-PreloadCheckpointParts` starts with the same empty inventory, verifies and opens only the three standalone parts read-only, and compares each linked child's COM identity to its exact preloaded model. The receipt records which loading mode was used and each occurrence comparison. The replay closes the disposable copy and its loaded parts, verifies the empty inventory, and checks all saved hashes again. This supplements the installed worker's same-process copy check. It does not measure arbitrary feature and mate endpoint equivalence across processes or preserve an unsaved child edit.

All four successful independent reopens used read-only preload. Each verified the exact retained copy and original child hashes before and after reopening, matched the captured baseline with zero maximum transform delta, and ended with an empty inventory. The dirty copies retained the unsaved assembly mate and renamed plane. Earlier implicit-load attempts could not verify the required read-only child state.

| Revision | Fixture | Checkpoint source change | Independent SolidWorks PID | Native run under `C:\SwAgentBuild\x3-assembly-runs` |
|---|---|---|---:|---|
| 32.5.0 | clean | `c_01M8RAHDT7B149HK5A2M29KQ90` | 27052 | `2024-35523100f3b74824a9a2b3e203323050\stdout.jsonl` |
| 32.5.0 | dirty | `c_01M8RBKZCT1DFACGZ79D7W0Q5C` | 51416 | `2024-2e811e36ebe14a8ba4f6b4f02d83f3c0\stdout.jsonl` |
| 34.1.1 | clean | `c_01M8RD3VW7S08ZDMKWYDB37J6Y` | 10804 | `2026-4fe8c95d881548e588ce3f27cc0ab0bb\stdout.jsonl` |
| 34.1.1 | dirty | `c_01M8RDB30H2S3GTTNRHMKVA439` | 56020 | `2026-d4ad58a1d0314ebaa80286d8456eba6b\stdout.jsonl` |

## Installed X3.1 assembly creation and cleanup

The [installed MCP acceptance driver](../../tools/e3-assembly-create.py) pins the disposable CAD generation, checks the advertised route, and exercises creation and cleanup through the bridge and shim. Creation uses the default assembly template and accepts declared saved native part paths. It rejects an untitled component reference during preflight. The worker verifies each loaded occurrence's COM identity against its declared input. A worker-opened input used by the assembly stays loaded read-only behind the assembly window. The worker closes an unused input when its identity, state, and absence of open references can be proved.

Silent read-only `OpenDoc6` broke the Windows file oplock in the 32.5.0 fixture. The worker compares file identity, size, and content hash across that open, and arms continuous observation once the part is loaded for the snippet. A recursive `ForceRebuild3(false)` set both worker-opened inputs' save flags, so the acceptance snippet checks the new mate in the feature tree. This preserves both inputs' live state.

A native assembly checkpoint can emit temporary document-unit property notifications on the source during `SaveAs3(Copy | Silent)`. The owned-artifact witness admits only the observed unit-property names while that exact copy is running. The source and reopened assembly copy are compared separately. The private native copy retains component paths and the reopen verifies the assembly in the same loaded session.

On 32.5.0, `x3-create-32-l.json` records one healthy mate between two saved inputs, unchanged dirty part and assembly bystanders, and one new visible untitled assembly (`c_01M8R4HMVQ2Y9GD6RS0RKE50KM`). Confirmed cleanup closed the created assembly and left both bystander windows unchanged (`c_01M8R4J7F852GRA4ET0BQ9KHWJ`). A failed untitled part creation was also cleaned up beside the dirty user-like assembly (`c_01M8R4JPXZHVAG86FF6ST5M9NP`). The last disposable teardown attempt reached the separate approval helper, which lost cursor access on the Windows input desktop. The two remaining fixture documents were closed after exact generation and inventory verification. A separate no-op creation and cleanup passed from an empty inventory on 32.5.0 in `x3-create-32-no-op.json`.

On 34.1.1, `x3-create-34-43dd7ddd.json` records the same dirty-bystander and healthy mate check (`c_01M8R4SRQ4ZFS9Q70H4K1Q743T`), confirmed assembly cleanup (`c_01M8R4T6ZWV8T2F66ZNFT3JXKN`), and confirmed failed-part cleanup beside the assembly (`c_01M8R4VS90V6KKWYBSJ8SHST9P`). Two additional cases failed a snippet before and after inserting a saved part. The first released both unused inputs. The second kept the inserted input invisible and released the unused one. Confirmed cleanup closed both retained assemblies and released their remaining worker-owned inputs (`c_01M8R4TT1016M962NENGQ2TKWF`, `c_01M8R4VD0ZGWNQCMC6TBE2Z5DN`). The run ended with an empty inventory. The receipts and tool logs are under `C:\SwAgentBuild\x3-assembly-create-working`.

A focused STA stand-in test covers a template that allocates an assembly with two configurations. It closes only the exact clean allocation while preserving its bystander, and keeps the assembly if its stamp changes before close. This regression is independent of the installed native fixtures, which used a single-configuration template.

A same-origin set containing a created assembly with owned untitled standalone parts is unreachable through the measured native insertion mechanism on both revisions. Multi-artifact cleanup binds assembly-first order, checks every reachable holder again before each close, and names retained artifacts. Tests cover its approval contract. Those tests do not qualify a native insertion of an untitled part.

### Saved assembly lifetime probe

Experiment 8 is opt-in on the guarded Windows runner. It saves a disposable assembly, keeps a read handle to its native lock entry open with read, write and delete sharing, closes the owned assembly, and reopens the unchanged saved file. It requires that the lock name disappear on close and that the replacement lock have a different volume/file identity while the original handle is still retained. This tests the prerequisite for a bridge-held witness across worker replacement. Both revisions passed. The live lock name disappeared when the assembly closed. Reopening the same saved bytes created a different file identity on the same volume while the retained handle still reported the original identity.

| Revision | Original lock file ID | Replacement lock file ID | Receipt |
|---|---:|---:|---|
| 32.5.0 | 4785074606689970 | 13229323907982158 | `C:\SwAgentBuild\x3-assembly-runs\2024-9a8c00f662c4439bbe2cc56147a8c2da\stdout.jsonl` |
| 34.1.1 | 1407374886162399 | 1970324839583642 | `C:\SwAgentBuild\x3-assembly-runs\2026-ad38be21630a4a03981c8b578fd3a8c5\stdout.jsonl` |

Both processes exited normally. The bridge implementation now retains the original lock handle from the act boundary until its cleanup reference is released. Changes on the same uninterrupted assembly share one handle. Cleanup after worker replacement requires the same attached SolidWorks generation, originating session, native lock identity, saved file state, configuration and rebound object identities. An absent, replaced or unverifiable lock leaves the artifacts in place. Windows tests passed for delete sharing, same-name replacement, ownership, and more than 128 concurrent change references sharing one handle. The installed pilots below verified saved-assembly cleanup after worker replacement on both revisions.

The installed `32.5.0` pilot on a newly generated family verified the recorded and resolved dependency paths before the writable open. The initial no-op stopped in preflight before act because the `Anchor-1` mate face could not be bound to a source identity. The fixture was discarded and PID `69684` exited with code zero. The installed result is `C:\SwAgentBuild\x3-assembly-prod\native-2024-a2f818150976\pilot.json`. A subsequent build adds finite source-face enumeration with a required exact occurrence identity match and records native comparison diagnostics in the fixture log.

The next installed `32.5.0` run verified the clean no-op and checked native copy. The default PIA rebuild callback ran off the worker STA during the subsequent temporary turn. The action returned a verification failure even though the final structural delta was empty. The focused rerun used a manually registered OLE assembly connection-point sink created on the worker STA. The whole-change restoring edit (`c_01M8R93ETX44CEHPYNNMVNCKFX`) used three native rebuild samples without explicit motion sampling. It measured the angle at 60° during the operation and recorded `Drive-1`, `Drive-2`, and `Follower-1` as moved and returned. The final supported feature, mate, equation, configuration and occurrence comparison found no changes. The assembly save flag became set and its update stamp increased from 121 to 126. The assembly and all three part file hashes matched. The checked copy reopened in the same process against the original child paths. These measurements cover one clean fixture on `32.5.0`. The motion receipt is `C:\SwAgentBuild\x3-assembly-prod\x3.2-32-motion-03.json`. The owner then discarded the fixture to an empty inventory and SolidWorks PID 63476 exited with code zero. See `C:\SwAgentBuild\x3-assembly-runs\2024-96de6d34e2bb4d51b57975a62c4921a9\stdout.jsonl`.

### Installed 32.5.0 live-edit pilot

`C:\SwAgentBuild\x3-assembly-prod\native-2024-442fb5368af6\pilot.json` records the completed native stages and the later settings-query compile error. The clean no-op (`c_01M8R97JMQ7GHH1XK64P3SK3S6`) and whole-change restoration (`c_01M8R98HQ0V0NZ5JMZV80DV6FV`) passed. A caught scope failure (`c_01M8R99J82FXHC03MVV8NDZM41`) retained the temporary angle mate. Confirmed tray cleanup removed it (`c_01M8R9AKTK33DAXPR6MR4BDHTE`). The worker also reported a caught ordinary-feature rename as a scope verification failure (`c_01M8R9CPQX3B520M7KNGCA98MF`), and the driver restored the feature.

The driver created `X3FixtureDrive` (`c_01M8R9EKC1RACQEVENK21K81GX`), interrupted worker PID 46232, and reattached under a new worker generation while the bridge and SolidWorks PID 59964 stayed up. It then renamed an existing mate to `X3FixtureRecycledNeighbour` (`c_01M8R9FKX4GSQB9E14DZ9RY5JN`). Tray-approved cleanup (`c_01M8R9HB5SKKR18M87X032NP20`) removed only `X3FixtureDrive`, and the follow-up read found the renamed neighbor still present (`c_01M8R9J9J1KYCV22T81HD0Q1XX`). The driver restored the neighbor name. The owner discarded the four fixture documents and SolidWorks exited with code zero. The guarded teardown is in `C:\SwAgentBuild\x3-assembly-runs\2024-2a2d2398611d44b4a815e157ec57daf4\stdout.jsonl`.

### Installed 34.1.1 live-edit pilot and assembly settings

`C:\SwAgentBuild\x3-assembly-prod\native-2026-bac227e93c98\pilot.json` passed the clean-fixture sequence and settings controls. The whole-change restoring edit (`c_01M8R9REXZCYYXDB039A9JGQJ7`) measured 60° and recorded three native rebuild samples. A caught scope failure retained a temporary angle mate, which confirmed cleanup removed (`c_01M8R9TK8BGXHHYVHKYVE108YF`). A caught ordinary-feature rename separately returned a scope verification failure (`c_01M8R9WHRQTWP8EWPN4NMR6Y13`), and the driver restored `Top Plane`.

The driver created `X3FixtureDrive` (`c_01M8R9YDQHA752VBPWA71K14VK`), interrupted worker PID 18696, and kept the same bridge and SolidWorks PID 49140. Under the new worker generation it renamed `Coincident3` to `X3FixtureRecycledNeighbour` (`c_01M8R9ZDSGBB7MHCF2A70AC9D5`). Tray-approved cleanup (`c_01M8RA09148QKZ6CXW8DSGDEDH`) removed only the temporary mate. The follow-up read `c_01M8RA11QX1F0VJPGFMPC028JT` found the renamed neighbor. The driver restored the name and verified the original six-mate list.

The 34.1.1 pilot and the separate 32.5.0 `matrix-2024-5e05d5f1345b\settings.json` each measured a 30 mm dimension and restored the original settings after normal exit. During a separate act the driver interrupted the worker with the preference and `CommandInProgress` both true. Replacement workers 62596 and 75236 respectively replayed both settings to false. Each owner verified the original four saved-file hashes, discarded the dirty assembly and closed the CAD process with an empty inventory and exit code zero. The teardown logs are `C:\SwAgentBuild\x3-assembly-runs\2026-003385a32add4c49993b517b33d0e5ff\stdout.jsonl` and `C:\SwAgentBuild\x3-assembly-runs\2024-e2db7b23a96a453aa9c7ce1bfac94069\stdout.jsonl`. [Exact settings change IDs](../../SPEC/09-extensions.md#windows-evidence-for-x34-live-assembly-edits)

### Installed qualification startup

For the pinned MCP runner, start the separately owned SolidWorks fixture with the guarded runner's `-FixturePath` option. The path must be the copied `Drive.SLDASM` in the matching release's disposable fixture directory under `C:\SwAgentSpikes`. Before a writable open, the spike checks that the assembly's recorded and searched references both name the three local copies and that those parts are standalone. Use a native fixture with references already saved to the local copies. The spike then preloads the parts, verifies the exact four-document inventory and waits. Use the PID, process start ticks, release-marker path and initial hashes from `qualificationFixture.ready`. Invoke `e3-assembly-live-edit.py --settings` against that exact generation and the matching installed Debug app. After the bridge and worker exit, write the reported release marker. The fixture owner audits the saved bytes, discards the assembly before its children, checks the empty inventory and then exits its SolidWorks process. The preflight refuses a second disposable CAD process, and unrelated SolidWorks sessions remain outside this scope.

The installed runner also accepts one `--matrix <case>` per fresh fixture startup. Pass the
guarded launcher's JSONL receipt with `--fixture-log`. The driver verifies the revision, generation,
target, stage and original file hashes from `qualificationFixture.ready` before starting the
bridge. Keep the release receipt with the MCP evidence. The standard `--settings` run and each
matrix case use separate startups.

| Matrix cases | Fixture and evidence |
|---|---|
| `clean`, `dirty` | Insert a saved follower occurrence and two healthy mates. The dirty case first stages an unsaved assembly mate and renamed ordinary plane. Each case verifies the pre-edit assembly-only copy receipt and then approves cleanup of the exact inserted objects. |
| `moved`, `preserve-refused`, `preserve-allowed` | A native angle mate drives the existing gear train and floating follower. Check both frames for the three moved occurrences. The allowed case uses identities returned for the exact live assembly. |
| `scope`, `scope-preserve` | Leave a mate outside the restoring scope and drive the existing follower inside it. Check the rebuild samples, returned occurrences, unchanged equations and surviving mate. |
| `scope-left-mate`, `scope-left-motion`, `scope-throws`, `whole-left-mate` | Check the scope exit findings and the pre-edit copy. Approve cleanup directly against the failed change's original artifact. Require removal of the kept mate and any unchanged unused angle mate. If the angle mate has native dependents, require cleanup to name and retain it with those dependents intact. Compare every surviving transform against the failed body's exit state. |
| `cleanup-altered` | After creating a component and two mates, rename a pre-existing mate, add a separate mate and change a created mate's driving dimension. Approve removal of the unchanged created occurrence and mate. Check that cleanup retains and names the edited mate on the original follower. |
| `busy`, `unprotected` | Use the same-named `-FixtureState` on a rebuilt guarded spike. The spike verifies the in-context edit target or the dirty child sketch before handing off, then records the matching state on release. The driver requires the specific in-context busy diagnostic. For the dirty child, it renames an assembly plane and checks the same unsaved sketch radius, child identity and stamp, the unprotected preflight evidence, and the checkpoint's stated coverage. |

The matrix checks the worker's same-session copy reopen receipt and independently hashes the retained
copy. The experiment 2 empty-inventory reopen covers the separately measured native checkpoint behavior.
The installed pilots cover saved-assembly cleanup across worker replacement on both revisions. The [per-revision matrix](#installed-x32-qualification) records the separate checks for each fixture state.

## Installed X3.2 qualification

All 14 installed cases passed on both 32.5.0 and 34.1.1. Each listed case uses a separate retired SolidWorks generation. The native owner verified the four saved-file hashes and discarded the fixture to an empty inventory before exiting with code zero. The cells give the principal edit or refusal change, followed by the approved cleanup change where applicable.

The [32.5.0 pilot](#installed-3250-live-edit-pilot) and [34.1.1 pilot](#installed-3411-live-edit-pilot-and-assembly-settings) separately verified whole-change restoration and removal of a temporary mate after worker replacement while preserving the renamed neighbor. The 32.5.0 pilot stopped at its settings query. The separate 32.5.0 settings run and the 34.1.1 pilot both verified the 30 mm edit, normal restoration and replay after worker interruption. The [four independent checkpoint reopens](#independent-reopen-of-the-installed-clean-and-dirty-checkpoints) complete the clean and dirty copy checks.

| Case | 32.5.0 | 34.1.1 |
|---|---|---|
| `clean` | `c_01M8RAHDT7B149HK5A2M29KQ90`<br>`c_01M8RAK9RDCR78AQKPN15V8WYX` | `c_01M8RD3VW7S08ZDMKWYDB37J6Y`<br>`c_01M8RD62XX0QPSNEHSK55KAJFF` |
| `dirty` | `c_01M8RBKZCT1DFACGZ79D7W0Q5C`<br>`c_01M8RBP2BTECYJBWBZR814R1R1` | `c_01M8RDB30H2S3GTTNRHMKVA439`<br>`c_01M8RDDAVJTQZ6EX3Z5DXASGDK` |
| `moved` | `c_01M8RAZC9Y62X7K73QB6PG9QYK`<br>`c_01M8RB16M289YZTWS9WWV9DZJC` | `c_01M8RE9J8VQ4MVQR2JSHG6M456`<br>`c_01M8REB7486KSAC744YAEC83NS` |
| `preserve-refused` | `c_01M8RB5RSWVBJFN2XNENBA73GM`<br>`c_01M8RB7ZXCPQSF5E9HFBBMB4R7` | `c_01M8REEZY598F74NBWF932X7K7`<br>`c_01M8REGAT0MCYQNAJB98TFTNQ6` |
| `preserve-allowed` | `c_01M8RBBY993DFMT2TD9RBVSSHM`<br>`c_01M8RBE371RYHB4E25REVV2VQB` | `c_01M8REKD1YRF8888XQA8KMFHRB`<br>`c_01M8REMV65P7WMK9RYCP6A60K2` |
| `scope` | `c_01M8RBVE1K6AREGBXH95E46X8D`<br>`c_01M8RBX7M9HP0Z5P31ZYNPD3N4` | `c_01M8RF0B6E5SW5SSJKQ9N22ERT`<br>`c_01M8RF1RE1CY1YDXY4404ZQAB2` |
| `scope-preserve` | `c_01M8RC28Y7CNTYXEXYBFZ2PAGS`<br>`c_01M8RC44JX2SXW5WCCH7KQYTWK` | `c_01M8RF66EZCGY7Y1KSWTZV3J24`<br>`c_01M8RF7ZK6F9P8NKQA8A2EMM22` |
| `scope-left-mate` | `c_01M8RG3Q0MFJF1FTGXE65R3ZNQ`<br>`c_01M8RG51CNDHQF56XANFNPG4H9` | `c_01M8RFD36NYVF984FFYBWTRABS`<br>`c_01M8RFEFJ6YZDN5BFA91Y8RX4M` |
| `scope-left-motion` | `c_01M8RCSZ2AKNVC1E4R0JBF76BT`<br>`c_01M8RCVH4NF0FMVSYCMY07QRJF` | `c_01M8RFJHRXSET1QN486WCK8XWF`<br>`c_01M8RFKSTJPNZWCA5F96DH4W5Z` |
| `scope-throws` | `c_01M8RG9Q9HNTV6FG44MAR8KBQZ`<br>`c_01M8RGB39ZATRDAKBB9N6N4FRK` | `c_01M8RFR0D1RW9X2729NSCPZW75`<br>`c_01M8RFS550KA24YHNJVDCGAFYH` |
| `whole-left-mate` | `c_01M8RCY62JX2TAJNSFFM14B13R`<br>`c_01M8RCZE7NG4NV7AX5JW65ME4V` | `c_01M8RFW3E7N0K3PTF7YFZ85HWG`<br>`c_01M8RFXDBDT1AJ6ZHDZKZFT2DS` |
| `cleanup-altered` | `c_01M8RCFMT53ZRP805X5VXJA0SF`<br>`c_01M8RCKHPQ1ETY6SHBMV8DQDY6` | `c_01M8RER3AN27ZE7A8VQVKFT3DN`<br>`c_01M8REVEFNTYJHN16DQFD1NTCA` |
| `busy` | `c_01M8RAB6H765N4GWVP7809SAPZ` | `c_01M8RDKK24ARGXX28KK509HKNX` |
| `unprotected` | `c_01M8RJSKGGWAY8WY5T0WD55JDW` | `c_01M8RE5D03MZRTMAXDF6ARRQMM` |

Original failed attempts remain in their receipt directories under `C:\SwAgentBuild\x3-assembly-prod`. Each passing receipt has a matching native retirement record.

### Installed occurrence-state checks

Each revision first reproduced the old rejection on three fresh assemblies containing a suppressed, lightweight or virtual part. The suppressed-component checks below then exercised the public worker. It first reported the suppressed occurrence without loading its model. A separate edit resolved it and reported a change to the same occurrence. Native rebinding confirmed its identity. The three original bystander parts and all saved file hashes matched after the edit.

| Revision | Describe without loading | Resolve and report change | Rebind native occurrence |
|---|---|---|---|
| 32.5.0 | `c_01M8RKJ07519NDN17H9EG33P17` | `c_01M8RKKMRQMQRPWQXDKX9355B6` | `c_01M8RKMG88381CTB5RYR8W87SA` |
| 34.1.1 | `c_01M8RMAS1ZGGVSSPTZPVHA08TP` | `c_01M8RMBJWPKM4KPHT8G4XT483C` | `c_01M8RMC948H6S7R9MZGTTDECSY` |

The saved virtual-part case generated a new assembly family, saved its embedded part in the assembly and reopened it from an empty inventory. The initial embedded model was clean and hidden. The worker checked a no-op, suppression and reload. Each transition kept the same native occurrence identity. The fixture compared face and edge counts and the body bounding box. The checked-copy verifier separately compared the loaded source and copy using distinct native child models, active configuration and native solid coincidence. All saved file hashes matched through shutdown. Each run ended with zero open documents and a normal process exit.

| Revision | Clean virtual no-op | Suppress | Reload | Rebind |
|---|---|---|---|---|
| 32.5.0 | `c_01M8RKQRBZDQ3316239E4XBJY2` | `c_01M8RKRVPWNWVM3XGCACPSV3ES` | `c_01M8RKSYK1GMGS41MHHXJVDBFX` | `c_01M8RKTW11CTKQDJVJNSB38D9V` |
| 34.1.1 | `c_01M8RKYJTW4BFNCECWSKT3YJ46` | `c_01M8RKZHF12JB1A3A5WSR8B09Z` | `c_01M8RM07Y5V9Y6PTTFP59QEQFE` | `c_01M8RM0TK6P99M943N9MP7GZ2N` |

A no-op on a dirty hidden embedded part preserved its loaded model on both releases (`c_01M8RM2TQ7MZNK2CPQH5N193JQ` and `c_01M8RM6QNM668RQK8RRG1NYEDC`). A separate fixture deliberately suppressed a **dirty** hidden embedded part. SolidWorks unloaded the model. On each revision the worker detected the loss during verification, reported a partial edit and retained the pre-edit assembly copy. The occurrence and the saved files remained identifiable. The operation did not undo the in-memory suppression. The failure changes were `c_01M8RK5QK8E46E4X6WAFGTKXRF` on 32.5.0 and `c_01M8RKBXZ94B5TETBCP1AD7WT3` on 34.1.1.

### Lightweight checkpoint compatibility with SOLIDWORKS CAM

On 32.5.0, the installed worker accepted the direct lightweight occurrence in preflight. The native `SaveAs3(Copy | Silent)` checkpoint call then displayed a SOLIDWORKS CAM warning that continuing would lose previous CAM data. The client timed out while the bridge held the call for the dialog. The checkpoint folder contained a zero-byte assembly leaf, and the edit never crossed its act boundary. The fixture owner verified unchanged saved bytes and an empty inventory before sending `ExitApp`. The exact owned PID 72820 then exited with `0xc0000409`. Windows Application Error record 789325 and Windows Error Reporting record 789326 identify `SLDWORKS.exe` 32.5.0.48, `ucrtbase.dll`, and report `27b26a89-b8e0-4523-9331-323f48d89a7b`. The matched WER text lists the loaded CAM add-in module `cwaddinu.dll` and its `CAMWORKSu.dll` dependency.

The worker checks the attached Windows process generation and its loaded modules before taking a checkpoint when the native graph includes a lightweight occurrence. It refuses the CAM combination before native Save As and checks again at capture. It uses the existing native save path when the measured CAM module is absent. The original request that triggered the warning is `C:\SwAgentBuild\x3-assembly-prod\occ-v4-2024-ab7becd328bb\lightweight.json`. Its ownership and shutdown record is `C:\SwAgentBuild\x3-assembly-runs\2024-d5892958a5d04112be8d36cc49ff3aff\stdout.jsonl`.

The official `SaveAs3` options cover native copies, document configurations, and reference destinations. The Document Manager copy API works from named saved files. A fresh checkpoint verifier still needs a successful capture of the live assembly. [SOLIDWORKS SaveAs3](https://help.solidworks.com/2026/english/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDocExtension~SaveAs3.html) [Document Manager CopyDocument](https://help.solidworks.com/2024/English/api/swdocmgrapi/SOLIDWORKS.Interop.swdocumentmgr~SOLIDWORKS.Interop.swdocumentmgr.ISwDMApplication~CopyDocument.html)

With CAM loaded, the revised installed worker refused the lightweight request at preflight on both 32.5.0 (`c_01M8RKEJET9NQY4NTXQ3CJBFTN`) and 34.1.1 (`c_01M8RKG6EFMJJREHSPQVHK2750`). The harness verified that neither run dispatched an edit, created a checkpoint directory or showed a confirmation. Both fixtures closed normally with their saved bytes intact.

A separate 32.5.0 trial called the native add-in unload method on an empty disposable process. The API returned success but the CAM DLL remained mapped. The fixture stopped before opening any model. On process exit the 2024 CAM startup value changed from 1 to 0. The test owner restored the recorded 2024 value and verified that the complete add-in startup fingerprint matched the original, including the unchanged 2026 value. The receipt is `2024-eaa1516b47254b5a9f8c57222b514ff7/cam-startup-restored.jsonl` under the native run directory. The maintained harness only observes CAM state. Successful lightweight editing on a machine where CAM is inactive remains unqualified.

The final native audit records nine supplemental cases with an empty fixture inventory and a normal exit. It also verifies the full restored startup fingerprint and the original user process generation. The audit is `occ-v8final-suppressed-2026-4e5b416f26ad/final-native-audit.jsonl` under the installed qualification directory.

## Installed multi-file first save

The installed bridge and shim exercised the same tray-approved sequence on both revisions. Declining left both destinations absent. The owner saved two parts in one approval, inserted them by saved path and saved the assembly in a separate approval. After closing the originals, an independent reopen from empty inventory loaded both expected paths with matching file hashes. A failure after the first native save identified the published file in a partial receipt. The overwrite case required explicit permission and retained its checked backup. The foreign-session check refused the write before dispatch. Both disposable instances ended with empty inventories.

| Revision | Declined | Parts | Assembly | Independent reopen | Partial | Overwrite |
|---|---|---|---|---|---|---|
| 32.5.0 | `c_01M8R5YJWRVDCNDP787MCY872Y` | `c_01M8R5YM3B5S4HKDJDXV8F8KTW` | `c_01M8R5ZJMDWMN2PQ8JQK218MFR` | `j_01M8R600VZKDSG1FZ8RRY45WGA` | `c_01M8R609B6YQ3NPCVZYAKMTVRH` | `c_01M8R60MG564Q06860PW8ZN0GV` |
| 34.1.1 | `c_01M8R6CMH3GRVWE1BGVG4ZDAK1` | `c_01M8R6CNHHTV1EEZP82CT9F26Y` | `c_01M8R6DJB27KE2R1GW537M9F7S` | `j_01M8R6DXD508GAS6024JKKFXFW` | `c_01M8R6E49WW1CKAWBPKFZFDBS7` | `c_01M8R6EECDDSK8XFQYTMFEQD9D` |

The detailed receipts are under `C:\SwAgentBuild\x3-save-set-working` in `native-32-g` and `native-34-a`. SolidWorks creates transient files while publishing at the output root. The receipt explains that unrelated short-lived entries there can escape observation during a native save. Existing sibling files and subdirectories remain under observation.
