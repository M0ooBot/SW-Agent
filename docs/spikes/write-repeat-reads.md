# Repeated reads in checked writes: what each one proves, and what can go

Investigation only: code read at aff3989b, timing logs read, nothing built or run, SolidWorks not touched.
Paths are under `src/SwAgent.Host/Jobs/` unless another folder is given. "Capture" means one `ClosedStepAct.CaptureSession`: a full
read of every open document (features, dimensions, custom properties, selection, stamp, save flag, configuration).

**How to read the numbers**
- **[M]** measured: timing log of 2026-12-25, medians of the new code (e100b571). 15 documents: two rounds, PC not quiet.
  50 documents: two rounds, quiet. 1 document: two or three rounds, partly quiet.
- **[D]** derived from [M] by subtraction and reading the code.
- **[P]** projection. Nothing marked [P] has been run.
- "Act" is the act job in the worker. The target in SPEC/12 is start to finish, so the preflight job comes on top: 0.3-1.7 s at
  1 document, 0.8-3.6 s at 15 (6.6 s for an assembly edit), 1.5-2.7 s at 50 [M]. A part creation's preflight is under 0.1 s.

## 1. Main findings

1. **Only a few captures are truly redundant:** one in an export, one in a part creation, one in an assembly edit that opens no
   inputs, one or two in an assembly creation. The first save, the live edit and the live save have none.
2. **Several costs that are not captures are redundant too**, and easier to justify: the target's content read inside the repeated
   preflight, a further full read of the target in a first save, a second full read of the assembly, and a selection comparison that
   lists every open document once *per* open document.
3. **The selection comparison is a coding fault, not a check.** `AgentWriteAct.cs:584` compares two records whose pick lists are
   arrays, so it is unequal even when both selections are empty. Every bystander then goes the slow way (`:601-605`). This costs about
   1.7 s of the last check at 50 documents and 0.25 s at 15 [D].
4. **Class (a) alone brings no route to 10 s with many documents,** except the loaded-part edit at 15. The change-notice rule (b)
   removes most of the growth with the number of documents. It changes a safety rule and needs the owner.
5. **The largest saving is already built and switched off.** All reads outside the captures ran with `CommandInProgress` false:
   SPEC/12's `reads` mode is not in e100b571 and is off by default in aff3989b. #60 measured a factor of 5 to 11 on feature and
   content reads with 21-28 documents open. It weighs more than any other item here (section 8).
6. **The live-edit figure of 33.2 s at 50 documents mixes two different writes:** 35.8 s for an edit with a checkpoint, 29.6 s for an
   edit of a part the assembly loads (no checkpoint). The backup and reopened-copy figures of about 2.1 and 1.4 s are halves of 4.1
   and 2.9 s for the same reason. The live-edit figure at 15 documents is the same kind of mix (13.8 and 9.3 s).

## 2. Every bystander read, route by route

**The test used.** Every compare uses the same fixed baseline. If two compares follow each other and nothing that SW-Agent does
between them depends on the first, the later one finds everything the earlier one would, except a change that was undone again in
between, which no sampling promises to see. So the rule is: keep the *last* compare before each step with an effect (the snippet, a
save, a publish), and the last one of the write. "Input is held" is not used as an argument: DESIGN 12.6 (P2-7) says the user can
still edit through tool windows, and other COM clients and add-ins are never blocked.

DESIGN 12.3 already accepts this reasoning: the end of a checkpoint capture is its validation and "is not repeated right after".

Classes: **(a)** redundant today; **(b)** can go only with the change-notice rule, which replaces the full read of a clean document by
a cheap check; **(c)** must stay.

### Start of every route in `RunRoute` (`AgentWriteAct.cs`)

| Capture | Between it and the one before | What only it proves | Class |
|---|---|---|---|
| 1. Baseline, `:152` | - | The state everything else is compared with | (c); see section 4 |
| 2. `RequireSession`, `:194` | File watches, disk backup, checkpoint (a native save-copy, a hidden open and close), whole preflight again | Our own backup changed no document; last check before Acting (DESIGN 12.3: refused with nothing changed) | (b), except in the creation routes below |

### Live edit (3 captures)

| Capture | Between | What only it proves | Class |
|---|---|---|---|
| 3. `RequireBystanders`, `:530`, `:575` | Snippet, Verifying boundary, rebuild of the referencing assemblies | The snippet and the rebuilds changed no other document | (b) |

Inside capture 3 two pieces of work are class (a): the selection fault above, and the content read of the *target*, whose result is
never compared (`:576` filters it out). For a large target that is one full read of it.

### Part creation (4 captures)

| Capture | Between | What only it proves | Class |
|---|---|---|---|
| 1 and 2 | Only file watches and the short part preflight (busy check, template). No checkpoint, save or open | Nothing that one baseline taken at 2 would not | **(a)**: one baseline, right before Acting |
| 3. `:352` | `NewDocument`, ownership proof | Creating the document changed no other one, *before* the snippet runs | (b) |
| 4. `:380` | Snippet, Verifying boundary | The snippet changed no other document | (b) |

One consequence to state openly: an outside edit to another document between 1 and 2 (about 2 s at 15 documents) is refused today and
would become part of the baseline. The plan holds no bystander state, so the same edit made just before capture 1 is already
accepted. I found no written promise about this window.

### Assembly creation (up to 7)

| Capture | Between | Class |
|---|---|---|
| 1, 2 | As above; no checkpoint is taken | 1 (c), 2 **(a)** by the same argument as part creation |
| 3. `inputSession`, `:276` | The component inputs are opened | (c): baseline of the newly opened documents |
| 4. `RequireBystanders`, `:277` | **Nothing** | **(a)**: compare capture 3 instead of reading again |
| 5. `:352`, 6. `:380` | As part creation 3 and 4 | (b) |
| 7. `:388` | Input windows are shown (`PresentInputs`) | (b) |

This route already keeps change notices of every bystander as an extra guard (`AgentAssemblyCreate.cs:283-334`), so (b) has a
precedent for the mechanism, not for skipping the read.

### Export and closed edit (5 captures, 6 when an output is replaced; `AgentWriteAct.Files.cs`)

| Capture | Between | What only it proves | Class |
|---|---|---|---|
| 3. `CheckProtected`, `:132` | Snippet: private copy opened in a window, activated, exported or saved, closed | Nothing: 4 follows before any file is published | **(a)** |
| 4. `CheckProtected`, `:151` | Output watch, whole preflight again (for a closed source, a hidden open), ownership walk | Last check before the user's old output is moved or the new one appears | (b) |
| 5. `:155`, only when replacing | The old output is moved to the backup folder | Last check before the new file takes the old one's place | (b) |
| 6. `:162` | Publish (file rename), Verifying boundary | The final state in the receipt (`protectedSessionUnchanged`) | (b) |

Capture 3 brings a second `ValidateCheckpoint` with it (`:198-199`), a full content read of the target of 1.2-1.4 s. It goes too, and
so do the repeated hash checks. Whatever the first check would have refused, the second refuses before anything is published.

**Export batch** (`AgentWriteAct.Batch.cs`): one capture at `:147`, one per target before publishing (`:166`), one per target after
(`:186`). The one at `:147` is (a) when at least one target is published. Those at `:186` have only hash reads and a manifest write
between them, so one at the end of the loop proves the same; but a failure would then fail every target, not only the later ones, so
that needs a decision. Those at `:166` are (b).

### First save (3) and live save (4)

| Capture | Between | What only it proves | Class |
|---|---|---|---|
| First save 3, `Files.cs:491` | Snippet with `SaveAs3`, save receipt, Verifying boundary | The save changed no other document | (b) |
| Live save 3, `:602` | The snippet's edits | Last check before `Save3` | (b) |
| Live save 4, `:629` | `Save3`, hidden open of the saved file | The save and our check of it changed nothing else | (b) |

### First-save set (baseline + 3 per document + 2; `AgentWriteAct.SaveSet.cs`)

Baseline `:97`; per document before resolve `:328`, before save `:381`, after save `:487`; then `:167` and `:172` around restoring the
active window. Snippet code, an activation or a save lies between each pair, and the check after each save is what lets a stopped set
report its finished saves (DESIGN 8.4, P6-3). None is (a); all but the baseline are (b). Not in the benchmark.

### Live assembly edit (4 captures; `AgentWriteAct.Assembly.cs`)

| Capture | Between | What only it proves | Class |
|---|---|---|---|
| 1. `:30` | Whole preflight before it | Baseline | (c) |
| 2. `:98` | Reads, live copies, assembly checkpoint (save-copy, hidden open) | Our backup changed nothing | (b) |
| 3. `:133` | Acting boundary; declared inputs opened; target activated | Starting state of the inputs the worker opened. It is used for nothing else (`:651-653`) | **(a) when no input was opened**; else only the inputs need reading |
| 4. `:583` | Snippet, unused inputs closed, active window restored | The final state of every other document | (b); parts the edit made dirty are read in full |

## 3. What one read costs, and how to make it cheaper

Calls per document, from `ClosedStepAct.cs:401-420`, `Verification/ReadModelState.cs`, `Documents/UiOwnership.cs` and
`Documents/UiDocumentScope.cs`:

| Part | Calls |
|---|---|
| Identity | `GetPathName`, `GetTitle`; again in the closing inventory; again when comparing |
| Selection | `SelectionManager`, `Extension`, `GetSelectedObjectCount2` twice (all of it is read twice on purpose, to see a change during the read) |
| State | `Visible`, `GetType`; then `GetUpdateStamp`, `GetSaveFlag` and the active configuration (3 calls), all of it twice |
| Properties | `Extension`; for the document and for its configuration: manager, `GetNames`, `Count`; per property `Get6` and `GetType2` |
| **Per feature** | `Name`, `GetFirstDisplayDimension`, `GetFirstSubFeature`, `GetNextFeature` or `GetNextSubFeature`, plus the interface query and release of each object |
| **Per dimension** | `GetDimension`, `FullName` **twice** (`ReadModelState.cs:88`, `:92`), `GetSystemValue3`, `GetNextDisplayDimension` |

The fixed part is about 30 calls. The benchmark's plates have roughly 40-50 tree entries (estimate: the default folders and planes,
plus 5 to 12 features with their sketches), so about 200 calls, a bit under 1 ms each. **The time is the number of calls between two
processes, not one slow member** [D]. Real parts with more features cost more than 170 ms. The log does not time members inside a
capture.

What can be cut with the same content compared:

| Change | Effect on one capture [P] | Evidence needed |
|---|---|---|
| Read `FullName` once | One of five calls per dimension; little on the benchmark parts | None beyond tests |
| **Read each consumed sketch once.** The walk meets it twice: before its feature, and as its sub-feature (SW-Macro-Database gotcha 37) | About 15-20 % on parts made of sketched features | Same set of names and values on real parts, folders and drawings included |
| **`IFeatureManager.GetFeatures(false)`:** the whole tree in one call that returns an array, instead of two navigation calls per feature. Names and dimensions still need their own calls | The knowledge base records "about half the time" of a walk, verified on 2026. Order and folder end tags were **not** checked. Order does not matter here: names are sorted | A comparison with today's walk on parts, assemblies and drawings, on 2024 and 2026 |
| Skip `GetFirstDisplayDimension` for folders and planes | Up to a quarter of the calls | Weaker: it needs a list of types that can never hold a dimension. Not recommended first |

- I found no call that returns all names or all dimension values at once. Beyond this, only code running inside SolidWorks helps
  (DESIGN phase I).
- **Documents loaded by several parents are not read twice.** `GetDocuments` lists each once. The repeated visits are in the ownership
  walk, which goes through every component of every visible assembly (`WriteOwnership.cs:179-193`); its time is in the preflight and
  recheck figures.

## 4. Can the first read be reused from an earlier write?

**Yes in principle, for documents that were clean at the end of the last write.** It is a second step after (b), because it needs the
same notices, kept for hours instead of seconds.

**It does not make the proof weaker than (b).** If a silent change slips in *between* two writes, the stored baseline is out of date.
Nothing changes during the next write, so the notice rule still answers correctly. The harm is a **false refusal**: when a notice
later forces a full read, that read is compared with an old baseline. A silent change *during* a write is the risk of (b), not of the
reuse.

**What breaks it, and what to do then**

| Case | Handling |
|---|---|
| Worker replaced (after 200 scripts or 1.5 GB, DESIGN 4.1), killed, or attached again | Stored reads and notices are gone: full read |
| Document not seen before, also one opened hidden or loaded by an assembly | No stored read for that identity: full read. The list of open documents finds it, no open notice is needed |
| Document closed and opened again | New identity: full read |
| Document dirty at the end of the last write, or now | Never reused. The spike found 12 changes on dirty documents that raise nothing (renames, dimension values without a rebuild) |
| Any notice since the stored read; changed stamp, flag, configuration, path, title or visibility | Full read |
| Notices lost or over their limit, or a failed subscription | Full read. `ReadSessionNotices` already reports the first two |
| Property added or deleted, undo past a save, change and save again: the save flag stays false | Only a notice tells, so the subscription must never have a gap |
| Equation deleted, display mode, drawing note, drawing layer, drawing view display: no notice, flag false | Not seen by today's full read either, so nothing is lost. DESIGN should say so |
| Selection | Always read fresh; it is cheap |

**Evidence needed**
1. The spike's pending `delivery` run: every notice has arrived before the check looks, also with the worker busy or idle for long.
2. The clean matrix with the worker's own list of events. The spike listened to every event; the worker subscribes to about 15 named ones
   (`Verification/ReadSessionNotices.cs:90-110`). Either widen the worker's list or repeat the test with it. This applies to (b) as well.
3. The same changes made **by hand** between writes, and an undo by hand after a save. Not run so far.
4. SolidWorks 2024, and parts loaded without a window.
5. A long run: 60 documents subscribed for hours of normal work. What it costs the user's own edits, SolidWorks calling a worker that
   hangs or was killed, memory and handles, and whether documents still close normally while the worker holds references to them.
6. A shadow mode first: decide with the notices, still do the full read, log any disagreement. Accept only with none over real use.

## 5. The 49.3 unattributed seconds of the live assembly edit

Located with the checkpoint lines of the worker log, the two boundary lines of the bridge log and the phases, for both new-code rounds
(76.8 and 77.3 s) [D]:

| Where | Unattributed | What runs there (`AgentWriteAct.Assembly.cs`) |
|---|---|---|
| Act start to the checkpoint | about 21 s | Full assembly read `:33` (about 5.7 s); dependency read `:54`; content of all 13 protected parts `:64` (about 14-15 s) |
| Checkpoint to Acting | about 0 | Has phases |
| Acting to Verifying | under 0.5 s | Has regions |
| Verifying to the end | about 28 s | Full assembly read `:164` and again `:201` (about 11-12 s with the comparisons); `RestoreSession` `:188` with the content of the 13 parts again `:660` (about 14-16 s); one document lookup by path per document |

So it is **three full assembly reads (about 17 s) and two passes over the protected parts (about 29 s)**, none of which opens a phase.
The time of one assembly read is taken from two phases that contain exactly one: the repeated preflight (5.8-6.1 s) and the
checkpoint's source check (5.2-5.9 s). The row totals are measured; the split inside a row is an estimate.

One write reads the assembly seven times: preflight, preflight again, `:33`, the reopened copy, the source after the copy, `:164`,
`:201`. The parts' features, dimensions and properties are read in all four captures and again in the two protected passes.

**Attribute it:** a phase in `AgentAssemblySnapshot.Read` (`snapshot` before Acting, `snapshotDiff` after), one around
`CaptureProtectedPartContent` and `ReadProtectedPart` (for example `protectedParts`), one in `LoadedPartEdit.ReadDependencies`, and one
around `RestoreSession`. Use `PhaseUnlessInPhase`, so that existing phases keep their meaning.

**Cut it**
1. Class (a), about 5.7 s: use the assembly read of the repeated preflight (`AgentWriteAct.cs:116`) as the baseline instead of reading
   again at `:33`. Drift after it is still refused before Acting: the checkpoint compares the source with that baseline
   (`AgentAssemblyCheckpoint.cs:137-140`).
2. Class (a), about 2.2 s: capture 3 when no input was opened. About 0.4 s more [P]: `CaptureProtectedPartContent` looks each part up
   by path before noticing that it already has it (`:313-316`), and `RestoreSession` looks up by path once per document (`:656`).
3. The `reads` flag: nearly all of the 49 s are reads with the flag false.
4. Keep the read at `:201`. Closing inputs and restoring the active window lie before it, and it proves that the target did not change
   while it was verified. The target is dirty, so notices cannot replace it.
5. The two passes must stay for dirty parts. For clean ones they could follow rule (b), but SPEC/11 6.4 item 6 promises more there
   (units, materials, appearance). That needs its own evidence and the owner.

## 6. One document: what is left

Here a capture costs about 0.1-0.2 s. The time goes into reading the **target's** full content (features, dimensions, properties,
sketches, relations), about 1.2 s each time on the benchmark part, always with the flag false [D].

**Live edit, 7.0 s act and about 1.5 s preflight**

| Read of the target | Where | Verdict |
|---|---|---|
| Preflight probe: can the checkpoint cover this part? | `AgentWritePreflight.cs:649-656` | Needed: the answer must be known before approval (Ask and Auto only) |
| **The same probe in the repeated preflight** | through `AgentWriteAct.cs:193` | **(a)**, about 1.15 s. It only answers yes or no, and the checkpoint has just answered it. Skip it only when this act holds a verified checkpoint |
| Checkpoint: live content before the copy | `AgentDocuments.Checkpoint.cs:49` | Needed |
| Checkpoint: reopened copy | `:85` | Needed: it is what makes the copy verified |
| Checkpoint: live content after | `:99` | Needed: the part did not change while it was copied |

The backup phase is mostly the two live reads and the save-copy. Inside it nothing is read twice for the same reason.

**Export, 10.6 s act (8.0 s in the latest quiet round):** the same three checkpoint reads, plus

- `ValidateCheckpoint` twice after the snippet (`Files.cs:132`, `:151`), 2.8 s together. The first is **(a)**, 1.4 s.
- The private copy is opened twice: hidden to compare it, then in a window to export it. Exporting during one opening would save an
  open and a close (probably under 1 s), but it moves the comparison across the Acting boundary. **Owner's decision**, low value.
- 1.7-1.9 s is SolidWorks opening, activating, writing the STEP file and closing.

**First save, 7.6 s act with 2 documents:** the target's content is read again right before Acting (`Files.cs:405`), together with a new
geometry capture (`:407`). The checkpoint read exactly this moments earlier, and `ValidateCheckpoint` (`:440`) compares the live content
with the checkpoint's just before the save. Keep the checkpoint's own content and geometry, as the first-save set already does
(`AgentDocuments.Checkpoint.cs:132-133`): **(a)**, about 0.7 s here and 2.1 s at 16 documents.

After these, the live edit's act still needs three full reads of the target and a hidden open; the export's act needs four and an open in a
window. **Dropping reads does not bring either to 3 s; it takes faster reads** (the flag, then the ideas of section 3 applied to
`LivePartStructure`). For the export about 2.5-3 s is SolidWorks' own work, so 3 s in total is not realistic on this route.

## 7. Projected times

Act time in seconds. "Now" is [M], **all other columns are [P]**. Assumptions: 85 % of the documents are clean (the spike's figure for
real sessions); a cheap check costs 20 ms per document (a guess) and a subscription 18 ms (measured at 15-18 ms on assemblies); every
saving is a full read avoided. The cheaper read of section 3 is not included.

| Route | Docs | Now | After (a) | + (b) | + reuse of the first read | + `reads` flag (separate) |
|---|---|---|---|---|---|---|
| Export | 1 | 10.6 | 9.1 | 9.1 | 9.1 | 6.6 |
| | 15 | 21.4 | 18.0 | 13.6 | 11.8 | 7.1 |
| | 50 | 54.8 | 45.4 | 28.5 | 21.6 | 13.6 |
| Live edit with checkpoint | 1 | 7.0 | 5.7 | 5.7 | 5.7 | 3.9 |
| | 15 | 13.8 | 12.3 | 9.5 | 7.7 | 4.1 |
| | 50 | 35.8 | 32.7 | 21.7 | 14.8 | 9.3 |
| Live edit of a loaded part | 15 | 9.3 | 8.9 | 6.1 | 4.3 | 3.4 |
| | 50 | 29.6 | 27.7 | 16.7 | 9.9 | 8.4 |
| Part creation | 1 | 4.3 | 3.9 | 3.9 | 3.9 | 3.4 |
| | 15 | 18.7 | 14.3 | 11.5 | 9.7 | 7.2 |
| First save | 2 | 7.6 | 6.2 | 6.2 | 6.2 | 4.3 |
| | 16 | 30.9 | 26.0 | 23.2 | 21.4 | about 10 |
| Live assembly edit | 15 | 77.0 | 68.7 | 65.9 | 64.1 | about 18 |

- **The last column is the least certain.** It assumes that the reads outside the captures get 2 times faster at 1-2 documents and
  4 times at 15 and 50. #60 measured 5 to 11 times, but on other reads and with 21-28 documents. The live test decides.
- Not measured, so not projected: part creation, first save and assembly edit at 50 documents; closed edit, live save, first-save set,
  export batch and assembly creation at any count.
- Part creation at 15: about 2 s of the (a) saving assumes that the selection fault explains why its last two captures cost about 1 s
  more each than the others. That is inferred.

**Not at 10 s start to finish (act plus preflight) with (a), (b) and the reuse, without the flag:** export at 15 and 50, live edit with
a checkpoint at 50, loaded-part edit at 50 (just over), first save at 16, assembly edit at 15. Part creation and the live edit with a
checkpoint at 15 are just under, with no room for a slow run (p90).

**Still over 10 s with the flag as assumed:**
- *Export at 50:* four checks around the publish, four content reads of the target or its copy, and 2 s of STEP work.
- *First save at 16:* borderline. Six content reads of the part and its copies, two hidden opens and a save remain.
- *Live assembly edit at 15:* six full assembly reads and two passes over 13 parts. It needs a cheaper assembly read, not fewer checks.
- *Live edit with a checkpoint at 50:* about 10 s with its preflight. Borderline.

**3 s typical:** with everything, only the part creation at 1 document and the loaded-part edit at 15 come close.

## 8. Ranking

Weighted with the benchmark's table of real everyday writes (337 writes, 86 of them checked). The figure is the total number of seconds
saved over those 86 writes, **[P]**, with the benchmark's small models; larger real parts should save more. Combinations that were
not measured count as zero (about 17 of the 86). (b) and the reuse are counted on top of the (a) changes.

Safety column: **no** = same comparison, cheaper code. **repeat** = a repeated check goes, what is proven stays. **YES** = the rule
itself changes.

| Rank | Change | Seconds over 86 writes | Changes a safety check? |
|---|---|---|---|
| 1 | `reads` flag on, after its live test | about 370 | no (but SPEC/12 requires the live test) |
| 2 | (b) Notices and cheap checks for clean documents, for every capture after the first | about 160 | **YES**: DESIGN 8.4 says every document is read at every check |
| 3 | Reuse of the first read (section 4) | about 85 | **YES** |
| 4 | Export: drop the first `CheckProtected` after the snippet, capture and validation | about 60 | repeat |
| 5 | No content probe in the repeated preflight when a verified checkpoint exists | about 35 | repeat |
| 6 | First save: keep the checkpoint's content and geometry instead of reading again | about 25 | repeat |
| 7 | Selection comparison: compare document and picks directly, without looking the document up | about 20 | no |
| 8 | Assembly edit: use the repeated preflight's assembly read as the baseline | about 18 | repeat |
| 9 | Part creation: one baseline right before Acting | about 14 | repeat; an outside edit in a 2 s window is accepted instead of refused |
| 10 | Assembly edit: no capture 3 without opened inputs | about 8 | no (its result is unused) |
| 11 | Do not read the target's content in the bystander check | about 7, more for large targets | no (its result is unused) |
| - | Assembly creation: compare capture 3 instead of taking capture 4 | not measured | no (same moment) |
| - | Cheaper single read: sketches once, `GetFeatures` | 15 % or more of every remaining capture | no, once shown to return the same content |

**The owner decides** ranks 2 and 3. Ranks 4, 5, 6, 8 and 9 remove repeated checks without changing a written guarantee; the owner should
still see and accept them as a list, rank 9 with its window. Two more choices are not ranked: one final check for a whole export
batch, and one opening for both comparing and exporting.

**Suggested order:** ranks 7, 10, 11 and the missing phases first. Then the flag's live test, because it decides how much the rest is
worth. Then 4, 5, 6, 8 and 9 with the cheaper read. Then the pending notice runs, and (b) to the owner with their result. The reuse
only after (b) has run in shadow mode.

## 9. Not determined

- How the time inside one capture splits between members, and the exact number of tree entries in the benchmark parts.
- Why the captures after `NewDocument` cost about 1 s more each at 15 documents.
- How much the flag speeds up sketch, relation, geometry and assembly reads.
- The write routes outside `agent-v1`, and cleanup, were not analysed.
- The logs have no line per capture, so every split inside a phase is derived.
