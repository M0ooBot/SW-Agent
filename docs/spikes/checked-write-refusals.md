# Three refusals of checked writes: what they protect and the smallest sound fix

Design only, at ad228056 (2026-12-25). No code changed, nothing built, no SolidWorks used. The reproductions are the benchmark's
(write-speed-after-1.md, "The three refusals", on its own branch). Marks: **[read]** seen in the code or an existing record, **[inferred]**
follows from the code but was not run, **[unknown]** needs a live experiment (section 6). **OWNER** marks a change to a safety promise.

## 1. Summary, ranked by benefit to the user

| Rank | Case | Verdict | Smallest sound change | Real refusals, 12-07 to 12-23 | Owner decision |
|---|---|---|---|---|---|
| 1 | First save while an unrelated assembly is open | Too wide | Destination does not exist: prove that, plus that no open document holds the new part or the file name. Destination exists: refuse as today | 7 refusals in 3 pieces of work; all 3 went on unrestricted | None for a new file |
| 2 | Part with a suppressed feature | Too wide | Record and compare the suppression state instead of refusing it | 0 (section 5 says why that is weak evidence) | Only if the sketch of a suppressed feature turns out unreadable |
| 3 | Suppressing a mated component | Plain fault, in four places | Accept an unresolved mate end only when it belongs to a component that is itself suppressed; say what happened when verification fails | 0 | Yes, for writes on an assembly that *already* has such a component, and for the stamp retry |

Case 3 has the worst outcome, although it ranks last: it is the only one that changes the user's document and then fails, and its message
does not say so. **Its reporting fix (4.5, step A) needs no experiment and no decision, and should go first or together with case 1.**

## 2. Case 1: first save while an unrelated assembly is open

**What the check protects.** Not the new part: the *destination file*. `WritePreflight.RequireSplitOutputClosed` asks whether any open document
holds the destination path. For every open document that is not a saved part, `InspectOwnership` adds "suppressed, lightweight or other
indirect ownership was not inspected" (WritePreflight.cs:383-387), and a first save refuses on any such entry [read]. So **every** open saved
assembly or drawing blocks every checked first save, whatever it contains. The same function serves the single first save and the first-save
set, in preflight and again just before saving (four calls).

**Which guarantee needs it.** DESIGN 12.1 (a file referenced by an open assembly as a suppressed or lightweight component is refused), 12.3 and
SPEC/05 section 6 (prior destination state captured, identity change confirmed), and `floor.overwrite-undeclared`. All of them are about an
**existing** file that somebody uses. With no file at the destination there is nothing to overwrite, and no document can have it loaded.

**Is it right?** Right for an overwrite. Too wide for a new file. The walk already lists every suppressed and lightweight component SolidWorks
returns, with its stored path, and refuses on a match [read]. What it cannot see is what lies *below* an unloaded sub-assembly.

### Can an open assembly refer to a brand new unsaved part?

The argument "an unsaved part cannot be referenced by a suppressed or lightweight component of a saved assembly" **holds for the file on disk and
not for the open session**. It also answers a different question from the one the check asks. By case:

| Case | Holds? | Why, and what covers it |
|---|---|---|
| Assembly file saved before the part existed | Yes | A file cannot name a document that had no path |
| Assembly open with unsaved changes | **No** | Someone may have inserted the unsaved part by hand. Through the API both insertion calls asked to save the part first, on 2024 and 2026 (09-assembly-edits.md, experiment 1); by hand is [unknown] |
| Virtual component | **No** | It lives inside its assembly and can have its own window. It must never count as a standalone untitled part [unknown how it reports its path] |
| In-context part (refers to the assembly) | Reverse direction | The *part* has external references. Today's checks count them and do not treat it as standalone. Broken references still count (SW-Macro-Database gotcha 148), so it stays refused |
| Derived or mirrored part made *from* a saved part | Reverse direction | Same as above |
| Another open part derived or mirrored *from* the unsaved part | **Unknown** | SolidWorks probably asks to save the base first. Covered by reading that part's references |

**A hole the narrow fix would open.** The walk keeps a component only when its model has a path (`SldWorksHiddenDocHost.AddComponents`) or its stored
path is complete (`WriteOwnership.Read`). A component that *is* the unsaved part has neither, so it is dropped, and
`IsUnambiguousUntitledPart` would call the part standalone [read]. Today the blanket refusal hides this. **Dropping the refusal without the
source check below would be unsafe.**

### Smallest sound change

When the destination **does not exist** (proven by the pinned folder listing the route already takes), do not refuse for an open document whose
indirect references were not read. Require instead, in preflight and again right before saving:

1. No open document has the destination path, and no component SolidWorks lists refers to it (as today).
2. **New:** no open document or listed component has the same *file name* in another folder (`floor.same-name-document`). The first-save set already
   checks open documents for this; the single first save does not.
3. **New:** no open document holds the *source* part: no component's or view's model is the same SolidWorks object, no component has an empty or
   incomplete path, and no open document's reference list names its title. Most of the reading exists in `AgentAssemblyReferences.ReadHolder`, but
   its rule "several configurations block" must not be copied, or ordinary assemblies are refused again.
4. The destination is still absent at the moment of publishing. The existing `MoveNoReplace` of the reservation already fails if a file appeared.

The receipt says `destinationWasVacant: true` and names the open documents whose unloaded sub-assemblies were not read. No waiver.

**Promise.** No promise changes. One by-product is lost and should be known: a component hidden below an unloaded sub-assembly that already points to a
*missing* file of exactly this path would find the new part when it is next loaded. A save by hand does the same.

**Still refused:** a destination that exists (with `overwrite`); a listed component that names it; a same-named open document; a part that a session
document holds; a part with external references where it is refused today; another SolidWorks process that cannot be inspected. The message for an
existing destination should add: "save under a new file name".

**Not covered.** A checked edit of a *closed* part gets the same text while any assembly is open (WritePreflight.cs:269) [read]. That file exists, so this
argument does not help. It, and overwriting, need proof that no open assembly reaches the file at any depth, for example through the dependency list
(experiment 1d). A separate step.

**Tests.** Extend `AgentUntitledOwnershipTests` and `WritePreflightTests`: absent destination with an open assembly and drawing passes; existing destination
refuses; listed suppressed, lightweight and loaded component naming the path refuse; same name in another folder refuses; loaded unsaved component,
component without a path, and virtual part refuse; a file appearing between preflight and save refuses; other process refuses. Each for the single
save and the set. End to end: the benchmark's reproduction, in Guarded and Auto, with the assembly's content, save flag and stamp unchanged.

## 3. Case 2: a part with a suppressed feature

**What the check protects.** The proof that the private copy taken before the write equals the open part. `LivePartStructure.Capture` writes one row per
feature with depth, name and type, **but not its suppression state** (LivePartStructure.cs:66-69) [read]. Refusing suppressed features is what makes the rows
complete. The solid comparison cannot help, because a suppressed feature adds nothing to the solid. The check comes from the first dimension-edit
route, which replays an edit; hence "live replay profile".

**Which guarantee needs it.** `verified-checkpoint` (SPEC/11 section 6.5) and SPEC/05 section 6, "Verify copy capture preserves ... current edits". The receipt promises: feature
inventory, displayed dimensions, custom properties and supported sketch geometry and relations matched.

**Is it right?** Too wide. SolidWorks reports the state, and the comparison only has to record it. The effect is wider than the reproduction [read]:

- It blocks every route that uses this reader: part edit, part save, STEP export of an open part, first save, first-save set, cleanup.
- It blocks a checked **assembly** edit when any loaded saved part of that assembly has a suppressed feature, because those parts are read as protected parts.
- One checked write may suppress a feature and succeed; every later checked write on that part is then refused.
- It has no rule id, so it refuses in Auto too, where a sketch the comparison cannot verify at all is allowed with a weaker backup.

### Smallest sound change

Add an opt-in for suppressed features to `Capture` and pass it only from `ReadCheckpointContent` (all the routes above). Then:

1. A suppressed feature's row gets a `suppressed` marker. Rows of other features stay byte for byte the same, so content hashes already stored for owned documents
   still match. An unreadable state refuses.
2. Its dimensions are compared as now. They are already read: `ReadModelContent` walks all features before the refusal, and in the reproduction it got that far
   on SolidWorks 2026 [inferred from the code order].
3. Its sketches are read and compared by the same code. An unreadable sketch is **not skipped**: it refuses.
4. A feature below the rollback bar is not refused. The checkpoint's structure reader never had a check of its own, and SolidWorks 2026 reports no rolled-back
   feature as suppressed (experiment 2b, live), so such parts passed before and still do. Users leave the bar up on purpose.
5. The receipt adds the number of suppressed features, and one observation gap: "definitions of suppressed features beyond name, type, order, dimensions and sketches were
   not compared". The receipt already says this about arbitrary features, but for a suppressed one the solid gives no indirect evidence.

As a gain, an assembly edit that changes the suppression of a feature in a loaded part would be *detected* and restored, not reported as "could not be checked".

**Still refused:** unreadable state or sketch, blocks, text and unsupported splines (as today), several configurations, and the older routes that really replay
an edit (`LivePartState`, created-part recovery, configuration split), which keep the strict reader.

**Promise.** No promise changes if experiment 2 shows that the sketches read the same in the part and its reopened copy. **OWNER** only if they do not: whether a suppressed feature's unreadable
sketch may pass in Ask and Auto as `backup.checkpoint-unverifiable-geometry` (weaker backup, named in the result). Without that decision it stays refused.

**Tests.** `LivePartStructureTests`: marker present, unsuppressed rows unchanged, live and copy differing only in suppression are unequal, unreadable state, and unreadable sketch refuse,
strict callers still refuse. `CheckpointCopyDiagnosticsTests`: the difference names suppression. End to end: the reproduction on each route above, plus an assembly edit with such a part loaded,
plus reopening the retained copy and unsuppressing the feature to show that nothing was lost.

## 4. Case 3: suppressing a mated component

**What the check protects.** That every mate is fully known before and after the edit: `AgentAssemblySnapshot.Read` needs the geometry behind each mate end (line 182). **Guarantee:** SPEC/09
"Live assembly edit": existing mates are recorded with their state; "code that resolves or loads one [a component] changes the topology and is reported under `changed`".

**Is it right?** No. A suppressed component has no loaded geometry, so its mate ends *must* be unresolved. The route documents suppressed components as supported, and its live evidence covers
suppressing and reloading one (09-assembly-edits.md); the benchmark's suppression succeeds too, but only because it picks an unmated component.

### 4.1 What the user is left with

After the `verify_failed` **the component stays suppressed in the open assembly**. Nothing is rolled back, and there is no undo route [read]. The checked copy from before the edit is kept in the
backup folder. The assembly's saved file should be untouched, but this path does not check it: the snapshot fails first, so the comparison of the saved files, the return to the previously active document and the
comparison of the other open documents never run [read]. Every later checked edit of that assembly is refused, **including one that would unsuppress the component**.

**Reported truthfully?** The fields are true: `requestedWriteCompleted: false`, the act was dispatched, outcome `partial`, backup named. **The message is not enough:** "Mate 'Coincident1' returned an unresolved endpoint"
reads like a damaged mate. It does not say that the suppression took effect and stays, that the saved files were not checked, or that checked writes are now blocked. The next step is a general "inspect surviving
state". An agent could easily report "it failed" to a user whose assembly has changed.

### 4.2 What should be verified after suppressing component C

1. C is the same occurrence (identity, name, file, configuration, fixed state), and its state is now suppressed. It is listed under `changed`.
2. Every mate that had an end on C still exists as the same mate: identity, name, type, number of ends, and which component each end belongs to. Its other ends still resolve to the same geometry. It is listed under `changed`,
   with the ends that are now unresolved.
3. Every unresolved end belongs to a component that is suppressed in the same reading. **Any other unresolved end fails as today.**
4. Every other mate, component, equation and feature is compared exactly as today. Components that moved because C no longer holds them are listed under `moved`; `preserveExisting` still fails.
5. If C was the only use of its file and SolidWorks unloaded it, the document may leave the session only when it had no window, no unsaved changes and no selection. This is the rule virtual parts already have.
6. Saved files, other documents and active document as today.

The full geometry of C's mate ends is proven by the copy taken before the edit, when everything still resolved.

### 4.3 Four faults, not one

| | Fault | Evidence |
|---|---|---|
| a | An unresolved end always fails (AgentAssemblySnapshot.cs:182); then `IsSupportedMate` would refuse the mate anyway | [read], reproduced |
| b | A mate is found again only when SolidWorks returns status 0 (line 578). If mates of a suppressed component return "suppressed", as components do, the mate would be listed as **removed and created**. The created list feeds the cleanup record, so **a later cleanup could offer to delete the user's own mate** | [inferred]; must be ruled out before (a) is relaxed |
| c | `RestoreSession` accepts an unloaded document only for virtual parts (AgentWriteAct.Assembly.cs:618). Suppressing the *only* occurrence of a saved part may then fail with "changed the open document inventory" | [inferred]; the benchmark uses parts several times, which hides it |
| d | The assembly's stamp moved during our own private copy on a freshly opened assembly (117 to 118), so the first attempt is refused with nothing changed | [read]; also recorded on 12-06 (126 to 127). Cause unknown |

A possible **data loss** goes with (c): suppressing the only occurrence of a part with *unsaved changes* may drop them. For virtual parts it did (09-assembly-edits.md). The live copy of such parts is taken only when the script names a call that
reaches the part's document (`ComponentDocumentAccess`), and suppression is not such a call [read]. If experiment 3 confirms it, component suppression must trigger that copy. This makes the promise stronger.

Experiment 3b confirmed it (2026-12-25, SolidWorks 2024 and 2026): a part without a window is closed, clean or changed, and its unsaved changes are lost. Since then every document with unsaved changes and no model view is copied before a checked assembly edit unless the snippet can unload nothing (SPEC/11 §6.4 item 6), and a part the edit unloads is accepted as such (fault c). The full verification of a suppressed *mated* component (4.2) is not built.

### 4.4 The moved stamp

The stamp check protects against anything changing the assembly while the copy is made, and should stay. Read the stamp directly before and after each of our own two calls (saving the copy, opening it hidden). If it moved **only inside one
of them**, with input held, the save flag unchanged and the content equal, repeat the capture **once** from the new stamp and require it to be stable. Any other movement, or a second one, refuses as today. The receipt records both
stamps. **OWNER:** the plan and the bridge bind the approved stamp exactly (`MatchesLiveWriteReceipt`), so this accepts acting on a stamp that differs from the approved one by SW-Agent's own step.

### 4.5 Smallest sound change, in steps

- **A. Say what happened (no decision, no experiment).** When the snapshot after the edit cannot be completed, use the components it had already read (they are kept today for cleanup): report the components that changed, run the saved-file check and
  report its result, and say: "The edit ran and was not undone: 'X' is now suppressed. Checked edits of this assembly are refused until it is unsuppressed. The copy from before the edit is ...".
- **B. Verify the suppression itself** as in 4.2, with faults b and c fixed together with a. No promise changes: the result proves more than a refusal does.
- **C. Allow further checked writes while such a component is suppressed**, including unsuppressing it. **OWNER:** the copy's proof is then narrower. The mate's identity, type and components are compared, but not the geometry its
  unresolved ends refer to, which SPEC/09's "exact endpoint witnesses" covers today. The receipt must name those mates. Without C the user can suppress but not go back by a checked write, so B alone is of limited use. Recommendation: yes.
- **D. The stamp retry** (4.4).

**Still refused:** an unresolved end on a component that is not suppressed (a broken mate); a mate the user suppressed directly (refused today by `IsSupportedMate`, a separate topic); a mate changed on the side; a changed loaded part; a part with
unsaved changes that disappears; lightweight components, sub-assemblies and several configurations, as today.

**Tests.** `AgentAssemblyEditTests`: unresolved end on a suppressed and on a loaded component; owner not named; mate identity under status "suppressed" is neither created nor removed and never enters the cleanup record; unrelated mate change still
reported; only occurrence unloaded clean, dirty and visible; failure text names the changed component and the saved-file result; stamp moved inside our call once, twice, and outside it. Bridge: receipt with two stamps. End to end: suppress, second edit,
unsuppress, on a freshly opened and on a rebuilt assembly.

## 5. How often real writes were refused, 12-07 to 12-23

From the worker and timing logs and the result files of the installed instance. The change records were not read, because this task covers logs and results only. 177 checked preflights ran, 29 failed for any reason; 306 unrestricted acts ran.

| Refusal | Count | What the agent did next |
|---|---|---|
| 1. Indirect ownership | **7** (5 on 12-08, 2 on 12-20) | See below |
| 2. Suppressed feature | 0 | |
| 3. Unresolved mate end, or the stamp text | 0 | |

The three pieces of work behind the 7:

| | Refused | Next | Time lost |
|---|---|---|---|
| 12-08, two new parts, an assembly open | 4 times | Looked for unresolved components, retried, tried another checked route, activated the assembly by an unrestricted write, retried, then **saved unrestricted** | 1 min 53 s |
| 12-08, two more new parts, an assembly open | once | One look, then **saved unrestricted** | 45 s |
| 12-20, after building a new assembly, several assemblies open | twice | Retried the same script, then **an unrestricted STEP export**. The log does not say what the refused request was | 44 s |

Nobody gave up; **every case ended in the unprotected route**. A retry never helped.

**Limits.** The zeros count refusals, not need. Logs do not hold script text, so a write that went straight to unrestricted is invisible. Two unrestricted acts on 12-20 state in their purpose that they keep old solids as *suppressed features*, so parts that
case 2 would refuse do exist. No worker log exists for 12-12 and 12-14 to 12-16. Nothing in the logs shows a component suppression.

## 6. Facts to show live first

All on generated files in a disposable SolidWorks, on 2024 and 2026, after the running tests. Record values; change no product code.

| # | Experiment | Decides |
|---|---|---|
| 1a | Saved assembly open, insert an unsaved part **by hand**. For the resolved, lightweight and suppressed component read path, model object and state. Save the part, read again | Whether the source check sees every state |
| 1b | Make a virtual part, open it in its own window. Read path, title, external reference count | That it can never pass as an untitled part |
| 1c | Suppressed component stored as folder A\x.sldprt. First-save a new part as folder B\x.sldprt, then unsuppress | Whether the same-name rule is needed |
| 1d | Top assembly with a suppressed and a lightweight sub-assembly that contains P. Does `GetDependencies`, with and without traversal, list P? Also try to derive and to mirror a part from an unsaved part | The later step for existing files; the unknown row in section 2 |
| 2a | Part with a boss, a cut with a dimensioned sketch, a fillet and a pattern; suppress the cut, then the pattern. Read state, dimensions, sketch points, segments and relations in the part, in its private copy, and after unsuppressing | Whether case 2 needs an owner decision |
| 2b | Same part, rollback bar above the cut: `IsSuppressed2` and `IsRolledBack` per feature | Whether today's suppression refusal already stops rolled-back features (it does not) |
| 3a | Two parts with a coincident, a distance and a concentric mate, one mate between the two parts. Suppress one part. For each mate read suppression, error, definition, dimensions, end count, and per end the component, geometry and type; resolve the mate's stored identity and note the status. Unsuppress and compare | Fault b, and how an end is tied to its component |
| 3b | Suppress the only occurrence of a part that is clean, has unsaved changes, or has its own window. Is the document still open? Are the changes there after unsuppressing? | Fault c and the possible data loss |
| 3c | Private copy of the assembly from 3a with the part suppressed: compare all values with the open one | Step C |
| 3d | Assembly freshly opened, opened and rebuilt, and just created: stamp and save flag before and after every step of the capture, twice in a row | Fault d and the retry |

Experiment 3a is the most important one: if SolidWorks does not name the component of an unresolved end, the end must be tied to it through the reading before the edit, and step C needs another way.

## 7. Decisions for the owner

1. **Step C of case 3:** allow checked writes on an assembly that already has a suppressed mated component, with the uncompared mate ends named in the receipt? Recommended.
2. **Stamp retry (4.4):** accept one stamp movement caused by SW-Agent's own private copy? Recommended, if experiment 3d shows that nothing else changes.
3. **Only if experiment 2a fails:** may a suppressed feature's unreadable sketch pass in Ask and Auto with a weaker backup?

For information, no decision needed: case 1 no longer notices a hidden, already broken reference to the new file's path.

Suggested order: case 3 step A and experiments 1 to 3; case 1; case 2; case 3 steps B to D together.

## Seen later, not looked into (for later)

**Suppressing a component's only instance.** With the assembly open and the component's part not open by itself, a checked
`edits-open-document` write on the assembly that calls `SetSuppression2(0)` on the part's only instance unloads the part, and the
assembly route then refuses with `verify_failed`: the part "identifies 0 live documents" and the open document inventory changed
outside the declared component inputs. A user can hit this. Seen 2026-12-25 on SolidWorks 2026
(`tools/s12-command-flag-live-check.py`, which now keeps the part open).

**Fixed** 2026-12-25 (merged as `fff1c8fb`): a part the edit unloads is accepted as such, and one with unsaved changes is copied first
(SPEC/11 §6.4 item 6).

**Fixed** 2026-12-26: a negative zero no longer reads as a change. A value a hair below zero rounds to "-0", which is other text
than "0", so two readings of an unchanged sketch could differ ("sketch plane transform differs by 0"). Sketch rows, the sketch
array reader, dimension values, the assembly snapshot's numbers and the assembly reference content are now read with "-0" as "0".
- `LivePartState.NativeContentSha256`, which backup manifests keep, is computed as before, so changes made by the installed
  version can still be undone. Checkpoint content hashes do change for a part that has a "-0"; they are compared only within the
  worker that made them.
- Still open: the paired standalone evidence and the loaded parent's content hash keep the sign, so they can still refuse falsely.

Seen on SolidWorks 2024 with four of its own sample files (copies of `tutorial\weldments\weldment_box.sldprt` and
`weldment_box2.sldprt`, `tutorial\api\weldment_box3.sldprt`, `tutorial\multibody\multi_local.sldprt`): without the fix, the
first forced rebuild changes 1, 22, 2 and 1 sketch rows of the content, and a second rebuild changes nothing more. The rows were
captured live without the fix and read through the fixed normaliser offline (the live run with the fix did not happen: SolidWorks
2024 did not finish starting). With it none differ, except one in `weldment_box2`. **Still open:** there the plane of
`Sketch11` really changes at the first rebuild, its X and Y axes turning half a turn (`plane|1|0|0|0|0|1|0|-1|...` becomes
`plane|-1|0|0|0|0|1|0|1|...`, signs of zero aside), so that part still reads as changed once. These files read the same before
and after a rebuild on 2026.

**Open: a part with an equation curve reads differently after every forced rebuild.** Seen 2026-12-26 on SolidWorks 2024 and
2026 (`tools/s12-assembly-reads-live-check.py` and `tools/signed-zero-live-check.py`, a part with a 2D Equation Driven Curve).
The content the reader in use records (`ReadCheckpointContent`: features, dimensions, properties, sketch geometry and relations)
changes after each `ForceRebuild3`, with nothing edited. It can cause a false refusal: a snippet that force-rebuilds an assembly
holding such a part can be reported as having changed that protected part. It cannot hide a change, since a difference only ever
refuses. This is not the negative zero:
- The control points of the curve's native B-spline move by up to 6.9e-18 m per rebuild, in the same direction on the second
  rebuild as on the first, so the shift may add up. The reader hashes them bit for bit (`controls|hash`). The knots do not move.
  The sketch points move by the same amounts, but their rows are rounded to 12 decimals and stay.
- The first rebuild also changes the reported range, from `[0, kN - k0]` to `[k0, kN]`, on a Front Plane and on a Top Plane.
  SPEC/10 R1 reads the two as one only in an identity sketch plane. A tolerance on the control points alone would therefore not
  end the refusal on a Top Plane.
- A sheet metal part and a two-body part with no equation curve read the same after both rebuilds.

**Proposal for the owner, not built** (it changes the stated promise of exact control points):
- Compare control points to 1e-12 m per coordinate. The counts, the order and the knots stay exact.
- Compare always against the reading taken before the edit, never against the previous reading, so that small shifts cannot add
  up unseen.
- For a sketch whose plane is not the identity, also read the two forms of a full-support range as one. That needs
  `FullSupportOrigin`'s test to hold there: its sketch end points are compared directly with model-space control points, so they
  must first be carried into model space by the sketch transform, and a live check on tilted planes must show the two forms.
