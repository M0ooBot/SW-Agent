# Where a checked assembly edit spends its time, and what can go

Investigation only: code read at fd36e4e9 and on branch fix-checkpoint-retry (0bf896e7), logs read, nothing built or run, SolidWorks
not touched. Paths are under `src/SwAgent.Host/Jobs/` unless another folder is given.

**Marks.** **[M]** measured: medians of the three quiet rounds of 2026-12-25 (18:33 to 19:22 local, build fff1c8fb), from the "phases"
of the timing log and the `job.capture` and `assembly.checkpoint` lines of the worker log. **[D]** derived from [M] and the code.
**[P]** projection, not run. "Capture" is one `ClosedStepAct.CaptureSession`. "Pass" is one content read of all protected parts.

## 1. Main findings

1. **The time is in the parts, not in the assembly.** Two passes over the 9 protected parts take 42.8 of the 58.7 s of the act that
   succeeds, and a third takes 21.3 s of the refused try. `restoreSession` is that second pass under another name: nothing in it is
   slow to restore. One read of the assembly itself takes 1.7 s.
2. **Inside a pass, about 90 % is sketch geometry, read one value per call.** Each part has 300 circles, at about 17 round trips
   between the processes for each. SolidWorks can return the lines and arcs of a sketch in one call each (section 5).
3. **Inside an assembly read, most of the time goes to finding the plane behind each mate end.** `PortablePlane` walks the whole
   feature tree of the source document again for every mate end. One table per read removes about two thirds of the calls.
4. **The other two writes are captures.** Three of them are 13.2 of 17.1 s with 33 documents. No sketch is read there.
5. Cheaper reads with the same guarantee bring the suppression from about 69 s (with the one repeat of fix-checkpoint-retry) to about
   **25 s [P]**. **10 s is not reached**, also not with the owner's options in section 7 (about 14 to 17 s [P]).
6. The script is **0.6 s** [M] (snippet 0.3, rebuild 0.25), not about 2.5 s.

The fixture decides how far this carries over: its parts are many circles without relations, its 16 mates are all plane to plane.
Real dimensioned sketches have relations, where today's code reads every related entity again in full. Mates on faces cost
differently (section 5).

## 2. Suppress a component: time budget

18 occurrences of 9 parts, 16 mates, 10 documents, nothing unsaved. Seconds [M].

| | Refused try | Retry |
|---|---|---|
| Preflight job | 2.5 | 2.2 |
| Act job | 30.5 | 58.7 |
| **Total** | **33.0** | **60.9** (sum 93.9; the benchmark's total is 94.0) |

| Phase of the act | Refused | Retry | What it is |
|---|---|---|---|
| `protectedParts` | 21.3 | 21.4 | first pass, 9 parts, 2.4 s each |
| `restoreSession` | - | 21.4 | second pass (`ReadProtectedPart` in `RestoreSession`) [D] |
| `assemblyRead` | 1.8 (one) | 3.3 (two) | assembly after the snippet, and the final one; in the refused try the read that names the cause |
| `snapshot`, `snapshotDiff` | 1.4 | 2.6 + 1.3 | captures: 1 and 3, 1.3 s each |
| `backup` | 0.9 | 2.3 | save-copy 0.4; source read after the copy 1.7; hashes, placements |
| `reopenedCopy` | 2.1 | 2.1 | hidden open about 0.15, then one assembly read |
| `recheck` | 2.2 | 2.1 | whole preflight again, with one assembly read |
| `commandFlag` | 0.5 | 0.8 | setting and giving back CommandInProgress, with its journal writes |
| script (snippet, rebuild) | - | 0.6 | |
| `dependencies` | 0.07 | 0.07 | `LoadedPartEdit.ReadDependencies`: not worth touching |
| unattributed, hold, boundary | 0.2 | 0.6 | |

### What each read alone proves

**Assembly (6 reads, 1.7 s each; 9 with the repeat of fix-checkpoint-retry)**

| Read | Only it proves | Verdict |
|---|---|---|
| Preflight job | what the user approves | keep |
| Repeated preflight (baseline) | the assembly is still the approved one; the content everything is compared with | keep; see B2 |
| Reopened copy | the copy is good | keep |
| Source after the copy | last compare before `Acting` | keep |
| After the snippet | what the edit did | keep |
| Final | the target did not change while it was verified; closing inputs and restoring the window lie before it | keep |

No assembly read can go under the rule of write-repeat-reads.md. They can only get cheaper.

**Protected parts (2 passes)**

| Pass | Only it proves | Verdict |
|---|---|---|
| `CaptureProtectedPartContent` (`AgentWriteAct.Assembly.cs:93`) | the state before; also what a restored part is checked against | keep |
| `RestoreSession` (`:919`) | the edit changed no loaded part | keep |

The second call of `CaptureProtectedPartContent` (`:189`) finds every part already held and costs nothing. A failure reuses the
second pass (`postContent`). Occurrences of one part are read once.

**Captures (3):** baseline; after the checkpoint (last before `Acting`); final. All stay. The fourth is already gone.

### Is the parts' content read twice?

**Yes.** Feature names, dimensions and custom properties of each part are read five times: in three captures and two passes. Within one
pass, `ReadCheckpointContent` also walks the tree twice: `ReadModelContent.Capture`, then `LivePartStructure.Capture`. But that
shared part is only about 0.13 s of a part's 2.4 s [D]. **Sketch geometry and relations, the other 2.2 s, are read only by the passes.**

### After fix-checkpoint-retry

One preflight, one act, and inside it one repeat: a capture (1.3), the whole preflight (2.1) and a checkpoint capture (4.4). The first
pass is not repeated. **About 69 s [P]**, of which 43 s are the two passes.

## 3. Dimension of a loaded part, 33 documents: 17.1 s

| Part | s [M] | Verdict |
|---|---|---|
| Preflight job | 0.7 | |
| Capture 1, baseline (`AgentWriteAct.cs:175`) | 4.5 | see B1 |
| Capture 2, before `Acting` (`:218`) | 4.45 | last compare before the snippet |
| Capture 3, after the rebuild of the assembly (`:603`) | 4.3 | final |
| Repeated preflight | 0.6 | |
| Script with rebuild; rebuild of the assembly | 0.55 + 0.2 | |
| Compare of the assembly's structure, health | 0.4 to 0.7 | |
| Flag 0.3, files and backup 0.15, unattributed 0.5, hold 0.06 | 1.0 | |

A capture costs about 135 ms per document. That fits about 50 tree entries at 6 to 7 calls each, 0.4 ms per call [D]. With 10
documents the write takes 6.6 s, of which 4.0 s are captures.

## 4. First save with 8 windows: 11.8 s

| Part | s [M] | |
|---|---|---|
| Preflight job | 0.9 | with one content read of the part |
| Captures 1 to 3 | 1.0 + 1.2 + 0.8 | all needed: a native save-copy, then the save, lie between them |
| `backup` | 1.15 | live content before and after the copy; save-copy |
| `reopenedCopy` | 2.55 | two hidden opens, each with a content and geometry compare |
| `ValidateCheckpoint` just before the save | 0.75 | needed |
| Save | 0.9 | |
| Repeated preflight | 0.7 | 0.15 with 1 window |
| Flag 0.45, unattributed 1.2 | 1.65 | unattributed is 0.55 with 1 window |

The part's content is read seven times over the two jobs, each needed. The final read of the live part (`NativeMatches`,
`AgentWriteAct.Files.cs:512`) has no phase. What else is in the unattributed 1.2 s, and why it grows with the windows, the logs do not show.

## 5. The calls that dominate, and cheaper ones

### Sketch geometry (`LivePartStructure.ReadSketch`): 2.2 of 2.4 s per part

For one circle [D, from the code]: as a segment, the casts to `SketchSegment`, `SketchLine` (fails) and `SketchArc` (each asks the other
process), `ConstructionGeometry`, `IsCircle`, `GetCenterPoint2`, cast, `X`, `Y`, `Z`, `GetRadius`; its center again as a sketch point,
cast, `X`, `Y`, `Z`; and the releases. About 17, so 300 circles are about 5,000 calls. At 0.4 to 0.45 ms that is the measured time.

**Array calls** (SolidWorks API help 2024; all three exist in the interop used here, none was tried):

| Call | Returns for the whole sketch | Not in it |
|---|---|---|
| `ISketch.GetLines2(option)` | per line 12 doubles: colour, type, font, width, layer, override, start, end | a construction flag, as documented |
| `ISketch.GetArcs2()` | per arc or circle 16 doubles: the same six, start, end, center, direction | construction flag; radius (it follows from start and center) |
| `ISketch.GetUserPoints2()` | per user point 8 doubles, with the position | the points that are ends or centers |

Same guarantee if these are kept or shown:

- **Construction flag:** still read per segment (3 calls instead of about 17), unless `Type` or `Line Font` is shown to carry it.
- **Pairing:** flag, line and arc rows must belong together. Compare all three **in the order SolidWorks gives them, not sorted**; then
  a flag that moves from one segment to another shows.
- **Anything else in the sketch** (count of lines plus arcs not equal to the count of segments, a 3D sketch, a spline, a count that
  does not match its array): read that sketch as today. Blocks and text are refused as today.
- **Points:** `GetSketchPointsCount2` plus the user points. Every other point is an end or a center and is in the rows.
- **Relations** stay per object, with the next item.
- Only for the protected passes, which compare a document with itself. A checkpoint compares a live part with its reopened copy and
  keeps today's rows. The copy check of a dropped part (`CopyHolds`) and the check after a reload also compare across an open: both
  need the live test below, or both sides read the old way there.

**Show live, on 2026 and 2024:** equal arrays on repeated reads, after a rebuild of the assembly, after suppress and unsuppress, and after
a reload; a different result for every change today's read sees (moved point, radius, construction flag swapped between two segments,
added and deleted entity, also on a dirty part without a rebuild); coordinates in sketch space at today's 12 decimals; start point
of a full circle stable; hatch lines excluded.

**Read each COM object once per sketch**, as `FeatureVisits` does for features: a point or segment met again (as a center, as an end, in a
relation) reuses its row, matched by COM identity, never by its ID, since a relation can name an entity of another sketch. An
object SolidWorks hands out anew is just read again, so this cannot be wrong, only useless. How often the identity is shared must
be measured. On this fixture at most about 25 %; on sketches with many relations it could be the larger saving.

### Assembly read (`AgentAssemblySnapshot.Read`): 1.7 s

| Part of the read | Calls [D, estimated counts] |
|---|---|
| **Plane behind each mate end** (`PortablePlane`, `:302`) | about 150 to 190 per end, 32 ends: **about 5,000 to 6,000** |
| Mates otherwise | about 25 to 30 each: 450 |
| Components (suppression, transform, model, path, reference token, ...) | about 18 each: 330 |
| Assembly's own features, equations, lights, properties | 300 to 400 |

So transforms, persistent references and lookups by path are small. `Compare` is too: it resolves tokens, about 170 calls. The walk
reads the type of every top-level feature of the part, or of the whole assembly for the other end, to find three planes. 32 walks
are done; 10 distinct documents exist. `ResolveMateSource` and `TryComponentOrigin` (sketch points) repeat work in the same way.

**One table per read**, keyed by the COM identity of the source document: its extension, the name of its active configuration, its
planes (feature, specific object, name, token once needed) and its origin feature. The mapping into the occurrence
(`GetCorresponding`, token, `IsSamePersistentID`) stays per mate end, and every plane is still tested, so "maps to more than one plane"
still refuses. About two thirds of the calls go: **1.7 to about 0.7 or 0.8 s [P]**.

Faces: normally about 10 calls per end. When SolidWorks does not translate a face to its part, every face of the part is tried
(`:263-289`). There the table can keep the list of faces and their tokens; the mapping per occurrence stays.

**Show live:** the same snapshot fingerprint from the old and the new code on assemblies with plane, face, origin-point and
assembly-plane mates, several occurrences of one part, and a virtual part. Nothing is remembered between two reads.

### Capture (`ReadModelContent`): 135 ms per document

`IFeatureManager.GetFeatures(false)` instead of the navigation calls. The code exists behind a Debug switch, and the `treeRead` job compared the
two on 2026: **15 to 28 % less time [M, without the flag]**, taken as 20 % below, stable on repeated reads, and the only difference is that a sketch used by
a feature is listed once instead of twice, with its dimensions. The set of names and values is the same, and both sides of a
compare use the same reading. The API help says the order is not defined; the rows are sorted already. Open: the same on 2024, and
a longer list of real files.

## 6. Reads outside the "reads" sections

**Every expensive read is already inside one:** assembly read and compare, dependencies, part content, settings, captures, document
listing, health, geometry, ownership. What is outside cannot be more than the unattributed time (0.5 s here):

- `BindPart`, `VerifyExactCreatedBindings`, the view-count loop (`AgentWriteAct.Assembly.cs:70-81`), `Unloaded`, `WithComponentModel`;
- in the preflight: `HasDesignTable`, `Windowless`'s view counts, the `mayChange` lookups; `AgentDocuments.BodyCount`.

All are pure reads and may go inside. `BindPart` matters most, since it runs per virtual or newly unsaved component.

**The other way round pays more: sections are opened too often.** Each one sets, reads and gives back the flag and writes the journal.
In a pass every part opens two or three. That is most of the 0.8 s of `commandFlag`. One section over a whole pass, and one over the compare
part of `RestoreSession`, save about 0.4 to 0.6 s [P]. A section must never span `ActivateDoc3`, `CloseDoc`, a hidden open, `SaveAs3`, a rebuild, a
reload or a change of `Visible`. In `RestoreSession` it can therefore start only after the active window is restored.

## 7. Ranking

Seconds saved per write, **all [P]**. "Suppress" counts the 9 assembly reads of a write with one repeat; without a repeat it is 6.

### A. Same comparison, cheaper code: no safety check changes

| | Change | Suppress | Dimension, 33 | First save, 8 |
|---|---|---|---|---|
| A1 | Arrays for lines and arcs in the protected passes | **29 to 35** | - | - |
| A2 | Mate source table in the assembly read | **8 to 9** (5.5 without a repeat) | - | - |
| A3 | Captures read the feature list | 1.0 | **2.7** | 0.6 |
| A4 | One tree walk for content and structure in `ReadCheckpointContent` | 1.8 | - | **1.2** |
| A5 | One flag section per pass and per compare | 0.5 | 0.1 | 0.1 |
| A6 | Each sketch object once per sketch | 0 to 10 before A1, little after; more with relations | - | - |

### B. A repeated check goes; the owner should see it

| | Change | Saves | What changes |
|---|---|---|---|
| B1 | Loaded-part edit: one baseline right before `Acting` instead of captures 1 and 2 | **4.5** at 33 documents (3.6 after A3), 1.35 at 10 | With the recovery level `disk-backup` (saved, unchanged part, as here) only file checks, a file copy and the read-only preflight lie between the two. A part with unsaved changes gets a native save-copy there, so it keeps both captures. An outside edit of another document in that window (about 6 s at 33) is accepted instead of refused. The same kind as rank 9 of write-repeat-reads.md |
| B2 | Assembly edit: keep the preflight job's read in the worker, by its approved hash, instead of reading again in the repeat | 1.7 (0.75 after A2) | Drift would be found by the checkpoint's compare instead. Not recommended now: little is left after A2 |

### C. Owner's decision: the check itself changes

| | Change | Saves | What is given up |
|---|---|---|---|
| C1 | Protected passes without sketch geometry | about 39 without A1; **6 to 12 after A1** | SPEC/11 6.4 item 6 lists features, dimensions, properties, settings, materials, appearance and save flag. Sketch geometry is not listed, but the code compares it. On a part with unsaved changes, a sketch point moved without a rebuild could pass unseen. On a clean one the change-notice spike saw the save flag or a cheap check move for its sketch edits |
| C2 | Change notices for clean documents | next section | DESIGN says every document is read at every check |

**Recommendation:** A1 to A5 first, then B1. C1 only if A1 fails its live test.

### Projected totals

| | Suppress | Dimension, 33 | Dimension, 10 | First save, 8 |
|---|---|---|---|---|
| Now [M] | 94.0 | 17.1 | 6.6 | 11.8 |
| With fix-checkpoint-retry | 69 | 17.1 | 6.6 | 11.8 |
| + A1 to A5 | **22 to 28** | 14.3 | 5.7 | **9.9** |
| + B1 | - | **10.7** | 4.6 | - |
| + C2 | 20 to 26 | 8.4 | 3.9 | 8.8 |
| + C1 | 14 to 17 | - | - | - |

After A1 and A2, the stamp repeat is again a large piece (about 5 s). fix-checkpoint-retry records after which step the stamp moved. If it
is always the same step on a freshly opened assembly, look at the cause then.

### Measured after A1, A4 and A5 (2026-12-26)

The large suppression took **54.6 and 55.1 s** on SolidWorks 2026 with the default readers (`sketch-arrays`, `one-walk`, the
checkpoint repeat), against the **22 to 28 s** projected above. Both runs were beside a long CFD run on the same PC, and the same
build with the readers off took 92.6 and 95.4 s. 69 s had been **projected** for that build on a quiet PC, not measured, so the
about 40 s this suggests for a quiet PC is a projection too. The rest of the gap:

- **The mate source table (A2, 8 to 9 s) is not on.** Timed only in the comparison job's paired reads, it saved about 0.05 s of an
  assembly read with 16 plane mates, far below the projected two thirds (SPEC/12).
- **A protected pass is still about 11.5 s.** The arrays took the two passes from about 60 s to 23 s in these runs; the
  settings, relations and feature reads of 9 parts remain.
- **The checkpoint repeat costs about 10 to 11 s**, not the 5 s expected: a whole discarded capture and a second preflight.
- **A3 (feature list) gave nothing measurable** and was removed.

SW-Agent's time is the total less the script's 0.5 s. Seconds, from the timing and worker logs of the two runs:

| Step (timing-log phase) | Run 1 | Run 2 |
|---|---|---|
| Preflight job (the plan) | 2.5 | 2.7 |
| Repeated preflight in the act, twice with the repeat (`recheck`) | 4.5 | 4.9 |
| Protected parts, the pass before and the pass after the script (`protectedParts`) | 23.4 | 22.7 |
| Backup: save-copy and read-back of the source, two captures (`backup`) | 6.0 | 6.3 |
| Hidden open and read of the copy, two captures (`reopenedCopy`) | 5.2 | 5.6 |
| Assembly read after the script and at the end (`assemblyRead`) | 4.4 | 4.2 |
| Open-document captures (`snapshot`) | 3.4 | 3.3 |
| Comparisons of captures (`snapshotDiff`) | 3.2 | 3.4 |
| `CommandInProgress` (`commandFlag`) | 0.7 | 0.7 |
| Script and rebuild | 0.5 | 0.5 |
| Everything else (`dependencies`, `restoreSession`, input hold, unattributed) | 0.7 | 0.8 |
| **Total** | **54.5** | **55.1** |

What the repeat costs, from the `assembly.checkpoint` lines: the first capture from its save-copy to `repeat` 7.3 and 7.7
(save-copy 0.7, hidden open 2.7 and 2.8, source read-back 2.2 and 2.3, the rest comparisons), then the second preflight up to the
next save-copy 2.7 and 2.8.

Largest things left to cut: the two protected passes (23 s), the repeat (10 to 11 s: find why the stamp moves on a freshly
opened assembly), and the captures' hidden open, read-backs and comparisons.

### What could still be cut from the ~55 s (design note, 2026-12-26; nothing built or run)

Basis: the step table above (two runs, 54.5 and 55.1 s, beside a long CFD run). "Measured" is a time read from those logs;
"estimated" is a saving or total nothing has run. Effort: small = one place in the code and a live run; medium = several places,
new tests and live runs on 2024 and 2026.

#### 1. The two protected passes: 23.4 and 22.7 s (measured), about 11.5 s each

| Pass | What it protects against |
|---|---|
| Before the script | Nothing by itself: it is the record of each loaded part that the second pass, and a restore, are checked against. It stays |
| After the script | The script reached a part the assembly loads (`Component2.GetModelDoc2`) and changed it (#64). Such a change is refused and the part reloaded from its file |

**Could the second pass be shortened?** Yes, for a part that was clean at the start, is not in-context, and at the check shows no
save flag, stamp, configuration, visibility, selection or path change and no notice: the clean-document rule of
12-change-notices.md, which today only runs in shadow. Keep the settings read (units, materials, appearance) and skip the content
read. Features, dimensions and custom properties are still compared, because the session captures read them for every open
document. Subscribe before the first pass.

**What would then go unseen, compared with today:** a change of **sketch geometry or sketch relations** in a clean loaded part that
moves none of those values and raises none of the subscribed notices. No such change is known, and none is ruled out:

- The notice spike judged clean documents by the session read, which has no sketch geometry. Its two unrebuilt sketch edits left the
  flag and the stamp unmoved; they showed in the selection and in selection notices. A sketch point moved through the API without
  selecting anything was not tried.
- It ran on 2026 only, with changes made through the API only.
- If the settings read were skipped as well, a **unit change** would pass: it moves neither flag nor stamp, and the worker does not
  subscribe `UnitsChangeNotify`.

A part that was already unsaved, or is in-context, keeps the full read (the spike's misses are all on unsaved documents).

- **Saves:** about 10 to 11 s here (estimated: the pass less the settings read, which is not timed alone, and the cheap checks).
- **Safety change:** the post-script comparison of sketch geometry and relations for clean parts rests on the flag, stamp,
  selection and notices instead of reading them.
- **Owner decides:** yes; skipping is not approved (SPEC/12, "Clean documents").
- **Effort:** medium. First needed: live tries of sketch point and relation changes without selection or rebuild, and shadow logs.

#### 2. The checkpoint repeat: about 10 to 11 s (measured)

Every receipt of these runs says the stamp moved at the save-copy, with the save flag going from off to on. The discarded capture
is 7.3 and 7.7 s: save-copy 0.7, hidden open and read of the copy 2.7 and 2.8, source read-back 2.2 and 2.3, then comparisons up
to `repeat` (about 1.7, including the check of the other open documents). The second preflight is 2.7 and 2.8 s.

**2a. Check stamp and flag right after the save-copy, and repeat at once** when they moved in exactly the permitted way (stamp +1,
flag off to on). Keep the check that the other documents did not change. Skip the hidden open and the source read-back of a copy
that is thrown away. The repeated preflight then compares the live assembly with the approval, exactly (the fingerprint; the
read-back allows the edit's tolerance), and the second capture opens and checks its own copy.

- **Saves:** about 5 s (estimated from the two measured steps).
- **Safety change:** none, with one addition: the second capture must compare the content of loaded virtual parts with what was
  read when the act began. Today the discarded read-back covers a change of theirs across the first save-copy; without the added
  comparison it would be found only after the script, as a failure instead of a refusal. This fixture has no virtual part.
- **Owner decides:** no; SPEC/12's description of the retry changes.
- **Effort:** small.

**2b. Make a throw-away save-copy first, before the act's repeated preflight, and capture only once the stamp has moved.** There is
then no second preflight and no discarded capture: the accepted pattern is the same as today's.

- **Saves:** about 8 s on a freshly opened assembly (estimated: 10 to 11 less a save-copy of 0.7 and the check of the other
  documents). On any other write it **costs** about 0.7 s plus that check, since SolidWorks moves the stamp only on the first
  save-copy and nothing cheap says in advance whether this is it.
- **Safety change:** our save-copy, which marks the assembly unsaved, runs before the act has checked again that it is still the
  approved one, and a stamp +1 across it is accepted before anything else was compared. The full preflight and capture follow.
- **Owner decides:** yes.
- **Effort:** medium.

Not considered further: a save-copy in the plan preflight, which would change the document before anyone approved. A confirmed
plan (Ask) is not repeated at all today, so it is refused on a freshly opened assembly; neither 2a nor 2b changes that.

#### 3. Which reads are the same read of an unchanged thing twice

The write reads the assembly nine times, about 2.2 s each (measured): (1) plan preflight, (2) preflight repeated in the act,
(3) hidden copy and (4) source read-back of the discarded capture, (5) preflight again, (6) hidden copy and (7) source read-back,
(8) after the script, (9) at the end.

| Read | Same read twice? |
|---|---|
| (3), (4) | (3) reads a copy that is thrown away, so it proves nothing for the write. (4) and (5) are the same live assembly seconds apart with nothing meant to happen between. 2a removes (3) and (4) |
| Repeated preflight (2) against (1) | Same live document, **on purpose**: it shows the approval still holds. Reusing (1) by its approved hash would save 2.2 s (estimated); a change between the two jobs would then be found only by the checkpoint, after a save-copy and by a comparison that allows the tolerance. Safety change, owner decides, small; not recommended (B2 above) |
| Hidden open of the copy (6) | No: another file, and the only proof that the backup is good |
| Backup read-back (7) | No: the only comparison after our own save-copy and hidden open, both of which are known to move values |
| (8) and (9) | No: the second protected pass, about 11 s of reads, lies between them |
| Hashes of the saved files | The same unchanged bytes are hashed in the preflights, the capture and the disk checks. Not timed alone; inside the "everything else" steps, so small (estimated) |

#### 4. `mate-table`

It saves about 0.05 s of an assembly read with 16 plane mates (measured in paired reads), so **about 0.3 to 0.45 s of this write**,
and about 0.2 s a read with face mates, so 1.2 to 1.8 s on such an assembly (both estimated from the pairs). Against that: a class
of about 140 lines plus its wiring, its own test file, comparison-job and live-check code, and a face-list path that SolidWorks has
never taken in a live run. **Recommendation: remove it.** No safety change; no owner decision; small. The 2a change takes two of
the nine reads away and makes it worth less still.

#### Realistic totals for this assembly

| | Seconds | Rating |
|---|---|---|
| Today, default readers | 54.6 and 55.1 | measured, beside the CFD run |
| (a) No safety change: 2a; `mate-table` removed | **about 50** | estimated |
| (b) Everything here: 2b instead of 2a (about 8), second pass for clean parts (10 to 11), plan read reused (2.2), `mate-table` on (0.3) | **about 33 to 35** | estimated |
| On a quiet PC, (a) and (b) | about 37 and about 25 | **projected**: the readers-off run was 1.35 times the 69 s that was itself projected, not measured |

Without the owner, this note finds only about 5 s. The larger cuts are the clean-part rule and reordering the save-copy. C1 above
(no sketch geometry in either pass) is not included: it gives up more than the clean-part rule does.

## 8. What the change-notice rule adds, and what only it can save

The rule (12-change-notices.md): a document that is **clean** at the start is proven untouched by no notice plus unchanged cheap checks.
Dirty documents are always read in full: there the answer was no. For clean ones no miss so far, with the delivery test, 2024,
some modes and changes by hand still open. Costs assumed as in write-repeat-reads.md: 18 ms per document to subscribe, 20 ms per check.

| Write | Replaces | Net now [P] | Net after A and B1 [P] |
|---|---|---|---|
| Dimension, 33 | captures after the baseline | 6.8 | 2.3 |
| Suppress, 10 | captures 2 and 3 | 2.0 | 1.4 |
| First save, 8 | captures 2 and 3 | 1.6 | 1.2 |

- **Only notices can save the growth with the number of documents.** Everything in A makes each document cheaper; every document is
  still read at every check.
- The first capture stays: a document with a notice is read in full and needs something to be compared with.
- **They do not replace the first protected pass.** It is what a restored part is checked against.
- They could replace the second pass for clean parts (21 s now, 3 to 6 s after A1). That needs its own evidence: SPEC/11 6.4 item 6 also
  covers units, materials and appearance. The spike saw a notice for units; it says nothing conclusive on materials or appearance.
  The settings read is cheap and could simply stay.
- With A done first, notices are worth about 1 to 2.5 s on these writes. They matter for sessions with 50 documents and more.

## 9. Not determined

- Call counts are read from the code, not traced. The number of configurations of the fixture parts, which sets the cost of the
  materials read, is not recorded here.
- Whether the arrays carry the construction flag, and whether their order is stable.
- What is in the first save's unattributed 1.2 s.
- How real parts split between geometry and relations. A1 and A6 should be timed on real files before their figures are quoted.
- Why the stamp moves.

## 10. Build list

Each item alone, with its own before and after timing. 1, 2, 4 and 5 touch different code. Keep every compare where it is.

1. **Phases.** In `RestoreSession`, open `protectedParts` around `ReadProtectedPart` with `JobMeasurements.Phase` instead of `PhaseUnlessInPhase`, so
   the second pass has its own name. Add a phase around `NativeMatches(live.Model)` in the first save.
2. **Mate source table (A2)**, `AgentAssemblySnapshot.cs`: a private class made in `Read`, disposed with it, used by `PortablePlane`,
   `PortableReference`, `ResolveMateSource` and `TryComponentOrigin`. Key: `Marshal.GetIUnknownForObject`, reference held until disposal, as in
   `FeatureVisits`. The check that the active configuration is the occurrence's stays per mate end, against the name read once. Same messages, same
   refusals. `GuardWalk` counts once per feature listed and once per plane tested.
   Accept: same `Fingerprint()` as the old code in a Debug compare job, on the assemblies named in section 5, 2026 and 2024.
3. **Sketch arrays (A1)**, `LivePartStructure.cs`: a reading mode used only by `ReadProtectedPart`, both passes. Per sketch: counts, `GetLines2`,
   `GetArcs2`, `GetUserPoints2`, the construction flags in segment order, the plane transform and the relations as today. Rows unsorted.
   Fall back to today's read for the sketch under the conditions of section 5. Leave out colour, font, width and layer, which today's read does not
   compare. First a Debug probe that runs the live list of section 5; stop and report if order or start points are not stable.
   `CopyHolds` and the reads after a reload use the same mode only if the probe shows equal rows across an open.
4. **Feature list in captures (A3)**, `Verification/ReadModelState.cs`: make `ReadFeatureList` the reading of `CaptureSession` after the `treeRead` job shows
   on 2026 and 2024 that the only difference is the repeated visit of a used sketch. Not for `ReadCheckpointContent`.
5. **One walk (A4)**, `AgentDocuments.Checkpoint.cs:339`: one tree walk that fills both `ReadModelContent` and `LivePartStructure`. Same JSON, byte for byte
   (test against the two walks), same limits and refusals.
6. **Flag sections (A5)**: `JobCommandScope.Reads()` around the loop of `CaptureProtectedPartContent`, around `RestoreSession` from after `Activate` to its end,
   and in `BindPart`. Test that no effect call runs inside one.
7. **B1, after the owner has seen it**, `AgentWriteAct.RunRoute`: for a live edit with `loadedPart` and recovery level `disk-backup`, take `session` after `Recheck` and
   drop the `RequireSession` that follows. Keep the inventory and active window taken at the start and compare them at that point. Note the
   window in DESIGN 12.3.

Then repeat the realistic rounds for these three writes and read the phases again before deciding on C.
