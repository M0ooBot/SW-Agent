# What SW-Agent does around a write, what it costs, and how to cut it

Investigation only. No code changed, no commits, SolidWorks not started or driven. Code read at 7ea62112.
Paths are under `src/SwAgent.Host/Jobs/` unless another folder is given.

**How to read the numbers**
- **[M]** measured: timing log, bridge or worker log, `write.boundary` lines, or a committed spike.
- **[F]** measured from file times: creation and write times of the backup files, set against the act's start and boundary times.
  Exact for the file events; what ran between two events comes from reading the code.
- **[I]** inferred. Every projected saving is [I].
- Logged writes are from 2026-12-07 to 2026-12-23. What else the PC was doing at the time is not recorded; repeated acts on the same
  session vary by up to about two times.

## 1. Main findings

1. **Most of our reads run in SolidWorks' slow mode.** With `CommandInProgress` false, SolidWorks updates its interface around every
   outside call. #60 measured 630-750 ms against 115-130 ms for the same feature walk, and 52-117 s against 5-13 s for a full read of
   28 parts [M]. Only `CaptureSession` was given the fix (`ClosedStepAct.cs:391`). Preflight, both rechecks, every checkpoint read,
   the ownership proof, cleanup and the whole unrestricted route still read with the flag false.
2. **No unrestricted snippet sets the flag either.** 0 of 431 writes with both boundaries mention it, and only 4 of 305 unrestricted
   ones use `Kit.Batch`, which sets it [M, text match]. This is the only finding here that could cut the snippet phase itself for all
   writes. The size of the gain on real snippets is **not known** and needs a live test.
3. **Our added time grows with the number of open documents, not with the edit.** Unrestricted, median added time: 0.3 s with no
   documents, 2.9 s with 1-7, 7.8 s with 8-19, 12.3 s with 20-49, 19.3 s with 50 or more [M]. 36% of unrestricted writes already
   meet 1 s.
4. **The same thing is read many times.** A checked live edit runs its full preflight three times, reads every open document's
   content three times, and with a checkpoint reads the target's own content up to eight times before the snippet starts.
5. **The "snippet phase" in the baseline contains our own work** on several routes (section 3). For exports and first saves it is
   largely SW-Agent's checks.
6. **Batches over files dominate the snippet total.** 82 of 305 unrestricted writes open files in a loop and hold 7,703 of 10,219 s
   [M, text match]. The other 223 have a snippet median of 4.5 s and p90 22.6 s, but a client wall time of 11.4 / 44.0 s. For these
   everyday writes, added time looks like about half of the wait.

## 2. Measured cost per route

Seconds, median / p90 [M]. "Added" = preflight job + act job - snippet phase.

| Route | Writes | Preflight job | Act start to Acting | Acting to Verifying | After Verifying | Added | Client wall |
|---|---|---|---|---|---|---|---|
| Unrestricted | 305 | 0.3 / 2.6 | 2.7 / 19.7 | 8.3 / 81.9 | 0.4 / 3.1 | 3.5 / 23.1 | 15.8 / 99.1 |
| New part | 47 | 0.1 / 0.4 | 1.5 / 8.8 | 174 / 294 (lofts) | 4.5 / 9.8 | 6.3 / 18.8 | 197 / 304 |
| Live part edit | 23 | 1.6 / 2.9 | 11.0 / 40.7 | 0.8 / 5.7 | 4.7 / 21.8 | 17.3 / 65.3 | 19.1 / 72.0 |
| STEP export | 17 | 0.6 / 1.0 | 31.7 / 40.4 | 20.7 / 28.4 | 3.7 / 5.5 | 36.2 / 47.3 | 57.1 / 75.8 |
| First save | 16 | 5.5 / 7.4 | 41.7 / 63.4 | 6.4 / 8.6 | 17.3 / 21.8 | 64.0 / 92.6 | 70.2 / 101 |
| Live assembly edit | 10 | 1.6 / 3.0 | 14.5 / 25.7 | 7.2 / 24.4 | 9.5 / 20.0 | 25.2 / 48.6 | 35.4 / 70.9 |
| First-save set | 4 | 7.5 / 8.1 | 41.9 / 85.9 | 48.4 / 88.7 | 2.8 / 7.1 | 51.8 / 96.8 | 106 / 124 |
| Cleanup, one part | 3 | 1.2 / 3.3 | 2.8 / 11.4 | 2.0 / 3.4 | 0.1 | 4.0 / 14.7 | 9.5 / 18.1 |
| Cleanup, several | 3 | 9.1 / 14.1 | 40.8 / 62.0 | 9.5 / 15.7 | 0.0 | 50.0 / 76.1 | 59.5 |
| New assembly | 3 | 0.1 / 0.3 | 2.8 / 8.1 | 7.4 / 9.6 | 1.6 / 5.3 | 4.5 / 13.7 | 25.2 |

Totals over the period: unrestricted added 2,466 s; first save 1,013 s; export 612 s; live edit 604 s; new part 426 s; live
assembly 286 s; cleanup 188 s. No closed-part edit or live save has both boundaries logged, so those routes have no numbers here.

Bridge overhead is negligible [M]: 33 ms from request to preflight dispatch, 30-90 ms from preflight end to act start, about 6 ms per
boundary, about 14 ms from act end to the client's result. The input hold is on 45 ms after dispatch (one traced write).

## 3. Step by step

### 3.1 Unrestricted snippet

| # | Step (code) | Guarantee | Scales with | Cost |
|---|---|---|---|---|
| P1 | Busy check, revision, `Inventory` (`UnrestrictedSnippetPreflight.cs:23-28`) | User not busy; hard floor (SPEC/11 7.2, 7.4) | documents | about 1.0 s at 50+ docs, no targets [M] |
| P2 | `WriteOwnership.Capture`, only with declared targets (`:78`; `WriteOwnership.cs:146-194`) | `floor.foreign-instance`, `floor.foreign-hidden-document` | documents **and every component of every visible assembly** | with targets 4.3 s, without 1.0 s, at 50+ docs [M, medians of different writes] |
| A1 | Input hold, busy check again (`LiveStepInputHold.cs:33-35`) | DESIGN 8.4 | fixed | 0.05 s [M] |
| A2 | `RequireTargets`: full inventory; `Prune` (`UnrestrictedSnippetAct.cs:39-40, 154-161`) | Attachment and scope drift; retention | documents | 32 ms/doc [F] |
| A3 | `Session.Capture`: full inventory, health, active document, selection (`:42, 713-745`); output listing with hashes (`:43`) | SPEC/11 7.3 item 3 | documents, output files | A3 and A4 together 78 ms/doc [F] |
| A4 | `TakeCopies` reads the open documents **again** (`:223`) | - | documents | in A3 |
| A5 | Live copy of each dirty document (`:225-237, 342-361`), references repointed (`:275-296`) | SPEC/11 7.3 item 1 | dirty documents, file size | 0.05-1.0 s; 3.6 s for 9 dirty [F] |
| A6 | Copy, flush, re-read and hash each saved file, one after another on the STA (`:260-270, 363-374`) | SPEC/11 7.3 item 2 | bytes, 2 GB limit | 2.3-2.6 ms/MB; 2.2-4.9 s for 0.96-1.0 GB, usually about 2.3 s [F] |
| A7 | Open documents read a **third** time in the act (`:68`) | Wrappers for the event subscriptions | documents | 27 ms/doc [F] |
| - | **Acting** | | | |
| S1 | One event sink per document (`:70`) | Save veto, change notices (SPEC/11 7.3 item 4, 7.4) | documents | **counted as snippet**; 15-18 ms each in spike 51 [M], so up to about 1 s at 62 docs [I] |
| S2 | The snippet | | | |
| - | **Verifying** | | | |
| V1 | `Session.Capture` again, with health (`:92`) | What was saved, closed, opened, dirtied; health | documents | 56 ms/doc including V2 [F] |
| V2 | Restore defaults, output listing, receipt (`:107-114`) | SPEC/11 7.3 item 3 | output files | in V1 |

One write with 62 open documents, before the snippet's own 3.4 s [F]: preflight 5.9, A2 2.4, A3+A4 6.4, A5 0.1, A6 2.2, A7 2.1, after 2.9.

### 3.2 Checked live edit, live save, first save, export (`AgentWriteAct.RunRoute`)

| # | Step (code) | Guarantee | Scales with |
|---|---|---|---|
| P | `AgentWritePreflight.Inspect`: ownership walk (`AgentWritePreflight.cs:551`), dependency read of every open document for a live edit (`:559-560`; `LoadedPartEdit.cs:68-94`), target content probe (`:655`), target file hash | Scope, waivers and plan (DESIGN 12.1, 12.3) | documents, components, target features |
| 1 | `Recheck()` = the whole of P again (`AgentWriteAct.cs:103, 726-733`) | Plan unchanged under the hold (DESIGN 12.3) | as P |
| 2 | `CaptureSession` 1 (`:133`): features, dimensions, properties, selection of **every** open document | Bystander proof (DESIGN 8.4, #60) | documents x features |
| 3 | Oplocks and metadata baseline on every open file (`:149-150`) | Saved files untouched | documents; no hashing |
| 4 | Target file: two copies and hashes (`:153-162`) | Disk backup (DESIGN 12.5) | file size; 10-60 ms for 5-38 MB [F] |
| 5 | `CaptureCheckpoint` (`AgentDocuments.Checkpoint.cs:24-163`): content read, geometry, `SaveAs3` copy, hash, hidden reopen, copy content and geometry, final live content | Verified live copy (DESIGN 12.3, SPEC/05 6-7) | target features, sketch entities |
| 6 | `ValidateCheckpoint` (`AgentWriteAct.cs:173`): target content **again**, files hashed again | Copy still matches the live part | target features |
| 7 | `Recheck()` = P a third time (`:175`) | No drift during backup | as P |
| 8 | `RequireSession` = capture 2 (`:176`) | Our own backup work changed nothing | documents x features |
| - | **Acting**, snippet, **Verifying** | | |
| 9 | `RequireBystanders` = capture 3 (`:509, 543-577`) | Snippet changed no other document | documents x features |
| 10 | Oplock verify, copy hashes (`:528-535`) | Saved files untouched | documents, small |
| 11 | `AttributeAgentChanges` (`:586`; `AgentDocuments.cs:638-658`), owned parts only | Cleanup can tell our edits from the user's (SPEC/11 6.6) | target features |

Where the act's time goes, medians in seconds [F]:

| Route | Acts | Step 1 | 2-4 and first content read | SaveAs copy | Reopen, compare, final read | Steps 6-8 | Snippet phase | After |
|---|---|---|---|---|---|---|---|---|
| Live edit, weaker copy (no step 5 or 6) | 9 | 1.4 | 4.1 | 0.6 | - | 5.1 | 1.8 | 4.9 |
| Live edit, checkpoint | 2 | 1.7 | 13.7 | 0.5 | 4.2 | 14.3 | 43.5 | 13.8 |
| First save | 16 | 4.1 | 6.7 | 0.7 | 14.0 | 14.7 | 6.4 | 17.3 |
| STEP export | 16 | 0.6 | 7.3 | 0.7 | 13.4 | 8.6 | 20.7 | 3.7 |

**Copies and hashing are not the problem; COM reads are.** `CaptureSession` costs 175-211 ms per open document with the flag set and
270-460 ms without [M, #60]. In #60's 16-document live edit (33-36 s), the snippet took 0.1 s, the two rechecks 5-6 s and the three
captures 8.5-10 s. The remaining 18-20 s is mostly steps 5 and 6 [I].

Route extras:
- **First save** (`AgentWriteAct.Files.cs:367-548`): another content read before Acting (`:404`); inside the snippet's save call, a full
  `ValidateCheckpoint` and ownership check (`:439-442`); afterwards the saved file is reopened and compared, then the live part is read
  once more (`:498-503`).
- **Export and closed edit** (`:21-206`): after the snippet returns but **before Verifying**, `CheckProtected`, a fourth `Inspect`,
  `CheckProtected` again and `verifySession` (`:131-157`). That is three whole-session captures and, with a checkpoint, two more
  validations, all counted as snippet time. A successful live export makes six whole-session captures in total.
- **Live save** (`:552-665`): `verifyBystanders` inside the save (`:601`) and again after it (`:628`), plus a hidden reopen.

### 3.3 New part (`AgentWriteAct.cs:195-425`)

Two rechecks (tens of ms) and two captures run before Acting. **Inside the snippet phase:** template open, `NewDocument`, an ownership proof
of the still empty part (`:326`) and a bystander capture (`:334`). After it: another capture and a second ownership proof (`:379`).
With one document: act about 5 s, snippet 1.5 s, the two proofs together 1.3 s, all captures 0.4 s [M, #60]. With 16 documents the
proofs cost 3.5-3.7 s and the captures 10-19 s [M].

### 3.4 Save sets and live assembly edits

- Save set: every member gets the checkpoint and reopened-file proof, and `CaptureSession` runs in setup and in the repeated session
  check (`AgentWriteAct.SaveSet.cs:96, 726`). I read this file only in outline.
- Assembly edit (`AgentWriteAct.Assembly.cs:29-146`): capture, assembly snapshot, content of every protected part, checkpoint, capture;
  after Acting another capture and another read of the protected parts before the snippet runs (`:132-133`), so that is also counted as
  snippet. The checkpoint itself takes 2.2-5.6 s [F]; most of the 9-26 s before Acting is the reading around it.

### 3.5 Cleanup (`AgentDocuments.Cleanup.cs`)

Preflight compares each artifact with its proof. The act repeats that with geometry (`:414`), takes a full checkpoint per part
(`:525`), re-reads references, then compares the content again just before each close. Content reads were 80.5 s of an 87.6 s act and
74.6 s of a 79.9 s act on two bevel gears, with one document open; save copy, reopen and close were each under about 2 s
[M, `docs/spikes/10-gear-cleanup-timing.md`]. None of these reads sets `CommandInProgress`.

## 4. Work done twice, done one after another, or wider than its guarantee

**Done twice**
- **Full inventories before an unrestricted snippet:** four inside the act (A2, A3, A4, A7), after at least one in preflight. Within the
  act, only our own copying runs between them and input is held.
- **First `Recheck`** (`AgentWriteAct.cs:103`). Only private copies are made between it and the second one (`:175`), which compares the
  whole plan. The first only makes a stale request fail sooner.
- **`ValidateCheckpoint` right after `CaptureCheckpoint`** (`:165-173`). The capture ends with the same content read and the same
  file checks (`Checkpoint.cs:94-108`); only our own manifest write lies between.
- **Ownership proof of an empty new part.** The success path replaces it, and so does the failure path while input is held.
- **Export:** two `CheckProtected` calls and a `Recheck` in a row around the publish.
- **Sketch relations** re-read the coordinates of points and segments already read (`LivePartStructure.cs:203-237`).

**Could overlap**
- A6 uses no COM. It can run on another thread while the STA does A3, as long as it finishes before Acting. Copy and hash can be one
  pass per file, plus the read-back that proves the copy.
- Target file hashing (step 4) likewise, but it is already small.

**Wider than the guarantee needs**
- **The component walk in `WriteOwnership.Read`.** `Classify` checks other SolidWorks instances first and then returns `Visible`
  for a target that is open in its own window (`DocumentWritePreflight.cs:89-117`) without looking at the attached session's
  references. For the unrestricted route those references matter only when a target is open but invisible. Checked routes do need them.
- **Bystander content reads** are *not* wider than needed as the design stands. #60's tamper cases show that stamp and save flag miss a
  property, a rename or an unrebuilt dimension.

## 5. Why the snippets themselves are slow

I read 20 distinct slow everyday snippets from the slowest 45 (lofts and boundaries left out); the longest ones only in part.

| Pattern | Evidence |
|---|---|
| **One call per value, across processes, flag false.** Feature trees, dimensions, bodies, faces or components walked with raw interop | 83 unrestricted snippets walk features, 2,575 s. One hides sketches by walking every component's features in a session of 95 documents, twice: 170 s |
| **The same walk repeated.** A full dump before and after each of several deletions, then again after a rebuild | 41 snippets walk features at least twice, 1,723 s |
| **Many files in one call:** open, activate, work, save, close for up to 25 files | 82 snippets, 7,703 s |
| **`ForceRebuild3`** where `EditRebuild3` may do. DESIGN 13.1 records 25 s against 0.8 s on one part | 87 unrestricted snippets, 1,873 s, against 45 with `EditRebuild3` |
| **`ActivateDoc3` and redraws** per file or per view | 84 snippets, 1,762 s |
| **Files opened writable and visible** only to be read | seen in several of the 20; not counted |
| **Checking what SW-Agent already reports:** which documents became dirty, errors before and after | 75 of 396 match a before/after text search, 1,601 s; a loose match |

Rows overlap, and the seconds are whole-snippet times, not the cost of the pattern.

**What our instructions leave out.** The server instructions, the `sw_run_snippet` text and the skill explain routes, waivers and
recovery. None of them says anything about speed in an unrestricted snippet. `Kit.Batch` is recommended for agent-v1 parts only.
`CommandInProgress`, `EditRebuild3` over `ForceRebuild3`, read-only opens, one walk per snippet, and not repeating the receipt's checks
are not mentioned. `Kit` also has no fast bulk read for an unrestricted snippet to call instead of writing its own walk. In
agent-v1 edits `Kit.Batch` sets `CommandInProgress` but leaves graphics and tree updates on (`JournaledPartBatch.cs:53`), although
DESIGN 11.3 says it turns them off.

## 6. Ranked changes

### A. Same reads, same comparisons, same guarantee

| Rank | Change | Expected saving [I] | Risk | Proof needed |
|---|---|---|---|---|
| 1 | **Hold `CommandInProgress` over the snippet** (journaled, as `ReadBatchScope` does), with `Kit.Batch` able to nest: today it refuses while an entry is pending (`JournaledPartBatch.cs:60`) | Unknown; the only change aimed at the snippet, which is 81% of unrestricted worker time. #60 saw 2-5x or more on reads; expect little on rebuilds, opens and saves | Medium: the flag now covers arbitrary writes, UI commands, dialogs and event delivery | Live A/B on the fixed write set, same results; save veto, change notices, dialog watchdog and screenshots still work; worker killed mid-snippet restores the flag |
| 2 | **Hold the flag over all of our own reads:** preflight, rechecks, checkpoint, proofs, cleanup, unrestricted captures | Largest certain gain on checked routes. If content reads fall 2-5x: first save about 64 to 20-35 s, cleanup of a large part by half or more, 62-document unrestricted by 5-8 s | Low: #60 showed identical results; sketch, relation, geometry and health reads were not in that test | Same content strings with the flag on and off on real parts; #60's tamper cases again; no flag left after a kill |
| 3 | **One inventory per unrestricted act:** keep the first list and its wrappers for A2, A3, A4 and A7 | About 3 s at 62 docs, 1 s at 20 | Low | Unit test on call count; a document closed after preflight is still refused |
| 4 | **Skip the attached session's component walk** when every target is visible (unrestricted only) | About 1.5-3 s with 50+ docs and assemblies | Low | Same classification for visible, loaded, hidden and foreign targets |
| 5 | **Drop the first `Recheck`** where only private copies precede the second | Live edit 1.4 s, first save 4.1 s, export 0.6 s [F] | Low to medium: keep the hold, the busy check and the target state check | Drift injected before and during backup is still refused before Acting |
| 6 | **Use the checkpoint's final read as its validation** | One content read, about 1-9 s by part [I] | Low | A change injected during capture is still refused |
| 7 | **Copy saved files off the STA** while the session is read, several files at once | Up to 2.3 s at 1 GB | Low: Acting must wait for the manifest | Same manifest; copy failure and cancel tests |
| 8 | **Take a new part's proof once,** at the end or on failure; record ownership and notices first | About half the proof time: 0.6 s, up to 3 s with many documents | Low to medium: input released with the part untouched would leave no proof | Failure, release and kill cases for a new part |
| 9 | **Guidance and `Kit` helpers:** one batch per call, `EditRebuild3`, read-only opens, no repeated walks or receipt checks; a fast bulk tree and body read | Cannot be estimated from logs | Low | Before/after on the write set; later logs |

**Projection.** With 2-8, unrestricted added time should be at or under 1 s up to roughly 10-20 open documents, and about 1.5-4 s at 60 [I].
Checked edits would still pay about 0.2 s per open document per capture: at 16 documents, three captures alone are 8.5-10 s. **Group A
cannot bring checked writes to 1 s in a session with many documents.** That needs B1.

### B. Same promise, proved another way: needs evidence and the owner's agreement

1. **Use change notices to prove bystanders untouched.** Subscribe to every bystander, and re-read content only for documents with a notice
   or a changed stamp, flag or configuration, or when notice coverage is lost. Cleanup already relies on notices plus stamp for one of
   its re-reads (SPEC/10 U3b.1). Saves two of three captures: about 5-7 s at 16 documents. DESIGN 8.4 currently says no cheaper witness
   replaces the read, but it tested only stamp and flag. *Proof:* every #60 tamper case, by API and by hand, on 2024 and 2026 raises a
   notice before the check; subscribing (about 15 ms per document) must also be cheaper than reading.
2. **Preflight and act in one worker job** when no question is asked, with the plan committed through a boundary message. Saves one more
   `Inspect`: about 1.6 s on a live edit, 5.5 s on a first save. *Touches:* plan binding and approval (DESIGN 12.3).
3. **Fewer captures around an export's publish:** three between the snippet and Verifying. *Touches:* the last check before replacing a file.
4. **Health after the snippet only for documents with a notice.** *Proof:* every health change raises one.

### C. Would weaken a guarantee: not recommended

- Compare bystanders by stamp and save flag only. #60 disproves it.
- Copy only targets and dirty files. An assembly save can write other open files (SPEC/11 7.3 item 2).
- Skip the checkpoint's reopen and compare, or the reopen after a save. The copy would then be unverified.
- Drop the flush to disk or the copy read-back. A power loss or bad write could leave a useless backup.
- Hard-link an earlier backup instead of copying. Two changes would then share one file.
- Skip the oplocks or the save veto. Both are cheap anyway.

## 7. What I could not determine

- **Which SolidWorks member is slow inside a snippet,** and how much of the snippet phase the flag would remove. Rank 1 rests on this.
- **How much each read speeds up with the flag** for inventory, health, component walks, sketches and relations. #60 covers features,
  dimensions, properties, stamp and flag.
- **Which call makes one inventory pass cost 27-32 ms per document,** when a single cheap call took under 0.5 ms in #60.
- **The split inside** steps 2-4, 5 and 6-8, and inside the save-set route: file times give only the edges.
- **How much of the snippet phase is ours** on exports, first saves, new parts, assembly edits and event subscription. The new timing should
  record a separate phase from Acting to the first line of the snippet, and from its last line to Verifying.
- **How many documents were open during checked writes:** their records do not say.
- **Closed-part edits and live saves:** no logged example with both boundaries.
- **File times** cover the 150 acts whose backups still exist; for unrestricted writes that is only the most recent ones.

## 8. Suggested order

1. Finish the per-phase timing, with the two extra phases named above.
2. Live A/B of `CommandInProgress`: over our reads, then over the snippet. It decides ranks 1 and 2.
3. Build 2, 3, 4 and 7 together for unrestricted; then 5, 6 and 8 for checked routes.
4. Run B1's tamper test before designing it.
