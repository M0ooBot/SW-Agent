# Spike 5 — Hidden documents and the user

**Status: finished 2026-11-19, part D included.** The coordinator decided P5-1 to P5-6 the same day. Part D
(P5-6, run `20261119-012618-spike05`) settled what waited for it: **P5-1 and P5-2 ship** (D2 confirms the scope; D1
gives a normal window), **P5-5 is adopted** (D4), and D5 shows that `QuitDoc` keeps the user's unsaved edit in
memory but clears its save flag. Nothing left open blocks a decision; the residuals and two new proposals (P5-7, P5-8)
are listed under [Part D](#part-d-p5-6-2026-11-19). All six questions
are answered. The close rules hold for a user who opens a document SW-Agent holds hidden, or one of
its references: SolidWorks gives the user the same document object, which turns visible, and the
product never closes a visible document. The `DocumentVisible` race is **real**: a document the user
opens while `DocumentVisible` is off loads invisible, stays invisible after visibility is restored,
and the live sweep's rule would then close it. The fix (P5-1, P5-2), confirmed by part D: the live
sweep closes only the target and its dependencies, as replay does, and any other document that
appeared invisible during the call, present in the listing read right after the visibility restore,
is made visible; one that first appears invisible later is reported.

## Answers

| Question | Answer |
|---|---|
| With a file open hidden and read-only, what happens when the user opens it (File > Open)? | **They get the hidden document itself, now visible and still read-only.** No message. The listing still had **one** document for the path, now with `visible: true`, `readOnly: true`, and a model view. The frame title read `[part.SLDPRT [Read-only]]`. |
| ... or an assembly using it? | **The assembly opens normally and writable, with no message.** It uses the part, which stayed read-only and kept the user's unsaved rename. This was run with the part already open in the user's window (step A2). The plain case, where the user opens only the assembly while the part is still hidden, was not run. The part would then become a component of the user's assembly, held by a visible document, so the product leaves it open, and probably still read-only. Part D did not run it either (D5's assembly was opened after the part was already visible and writable); with P5-5 the worker makes such a document writable at takeover and reads the result back. |
| Is it read-only for them? | **Yes.** After a feature rename, Ctrl+S gave a warning box first (per the user, through the coordinator: the file was read-only when opened and may be in use by someone else), then OK opened Save As. The file on disk did not change: same write time, same length. The title stayed `[part.SLDPRT * [Read-only]]`. The 2024 interop has no `GetReadOnlyState`, so `IsOpenedReadOnly` was read instead. |
| Does a later `QuitDoc` take their window? | **Yes, and the document no longer reads dirty afterwards.** `QuitDoc` on the part (0.13 s), with the user's window open, dirty and read-only, and the user's assembly open: **the part's window closed.** The part stayed loaded only because the user's visible assembly holds it as a component: `stillOpen: true`, invisible, still read-only, and **`dirty: false`** where it had read `dirty: true` with the user's unsaved rename. The assembly stayed open and dirty. **Part D (D5) read the feature names: the unsaved edit is not discarded.** It stays in the loaded document, which the assembly still draws the same; only the window and the save flag are gone. The user's "2 parts visible" was not a change: in D5 they counted two parts before the `QuitDoc` too. |
| Are references dragged in by a read-only hidden open read-only for the user? | **Most are not; some are, repeatably** (part D, below). When the hidden read-only assembly was opened, `part-b` and `in-context` loaded writable (`readOnly: false`). The user opened `part-b`: no "[Read-only]", and Ctrl+S saved with no message (file 110764 → 114453 bytes, new write time). Then `QuitDoc` on the hidden assembly (0.009 s) closed it with `part` and `in-context`, and **left the user's `part-b` window open, writable, with its saved rename.** One cell: `part.SLDPRT` loaded read-only in this step. Part D ruled out a carry-over from part A: in a fresh session that had opened nothing, the hidden assembly open (D2's first target) again loaded `part.SLDPRT` read-only and the other two writable. The drawing's hidden open, D2's third target in the same session, loaded `part.SLDPRT` and `assembly.SLDASM` read-only; it was not fresh, since the assembly's open had loaded both read-only before. But `in-context.SLDPRT`, loaded read-only as D2's second target, came back writable in the drawing's open, which argues against a carry-over. `part.SLDPRT` and the assembly are what the in-context part references (it was made on a face of `part.SLDPRT`, in the assembly's context), the likeliest reading; not tested further. |
| Does a document the user opens during a `DocumentVisible(false)` window open invisible? | **Yes, both ways, and it stays invisible.** A 30 s window with all three types hidden (valid run 000503). **File > Open** of `part-b` and an **Explorer double-click** of `heavy-20x20` each loaded the document **invisible and writable**. 20–40 ms after visibility was restored and read back `true`, the document was still `visible: false` and `activeDocument` was `null`. The user saw nothing during the window or after it ("nothing happened nothing opened that i could see", "nowhere that i could see"), 6–11 s after the restore, until the spike closed it. In both runs Explorer routed the file to the spike's 2026 instance: `receivedBySpikeInstance: true`, no new SolidWorks, no run discarded. The first run's Explorer attempt gave the same result. Its File > Open attempt is **invalid**: the user opened the file before the countdown started, as their report says, so it opened visible. |

What the decision needs (SPEC/00):

- **Does open-use-close need extra guards?** For A and B, no: they are already the rule. The check
  that a target visible in a fresh listing is never closed (`CloseOne` → `TakenByUser`,
  `Classify` skipping visible newcomers) is what protects the user in case A. Spike 5 shows
  this check is **load-bearing**, not cosmetic. For C, yes: a document the user opens inside the
  window is an "invisible newcomer held by nothing", and the live sweep closes those (P5-1, P5-2).
- **The shortest safe visibility window:** none is safe. The product's window is already the
  shortest available: `DocumentVisible` is off only while `OpenDoc6` runs, and back as
  soon as it returns. Spike 1 measured 0.34 s for its heavy part's hidden open; a large assembly
  takes longer. That shrinks the risk but does not remove it. Whether a click or an Explorer
  request queued while SolidWorks is busy in `OpenDoc6` is handled before the worker's
  `DocumentVisible(true)` was not measured (part D's D3 did not get a busy open, below). With
  P5-2 it matters little: input handled before the restore loads invisible and is in the listing
  read right after it, so it is shown; input handled after loads visible, the user's own. One hedge:
  a user's load still running at the restore could finish after that listing, invisible; such a
  late one is reported, not shown, and never closed.
- **Input for the cache (§8.3):** a user who opens a cached hidden document gets that document, read-only.
  So the cache's takeover rule (re-checked before every close) is required, not optional. The
  user's window would stay read-only until they reopen the document, unless the takeover makes
  it writable, which it now does (P5-5, adopted after D4).

## Part D (P5-6), 2026-11-19

Run `C:\SwAgentSpikes\runs\20261119-012618-spike05\` (`--parts D`, `completed`, `visibilityRestored: true`,
`run.solidWorksLeftRunning: []`), SolidWorks 2026 SP0 (34.0.0, Student), 2026-11-19 local 01:26–01:39 (UTC
06:26–06:39; times below are UTC). The spike built its fixtures, then restarted SolidWorks, so D2 ran in a session that
had opened nothing. **The user did every manual step**, with the coordinator relaying; their reports are the
`user.stepDone` `report` fields. The fields each question is decided on are in `spike05-summary.json`'s
`partD.answers`.

| Question | Answer |
|---|---|
| D2: is every document a hidden open drags in inside target + `GetDocumentDependencies2`? | **Yes, for all three targets** (`allInScope: true`). The assembly loaded `part`, `part-b` and `in-context`, all three in its dependency list. **The in-context part loaded nothing but itself**: its dependency list is empty, and its context assembly was not loaded. The drawing loaded the assembly and its three parts, all in its list. Both search modes gave the same lists. `ListExternalFileReferencesCount` was 5 for the assembly and for the in-context part (0 for the drawing), but the spike read no model paths from `ListExternalFileReferences`; nothing was outside the scope, so they are not needed. |
| D1: does `Visible = true` on an invisible document give a normal window? | **Yes, with and without a model view.** The user's File > Open inside the 30 s window loaded `part-b` invisible, writable, with no model view. It was in the listing read 13 ms after the restore, and still invisible 10 s later. `Visible = true` took **4.07 s** and gave a visible, writable, active document with a model view, the frame titled `[part-b.SLDPRT]`. The user: "yes it appears as a normal window, everything on it looks normal with a view of the part and tree". The heavy part, opened visibly by the spike and then hidden with `Visible = false` (the user saw it "flash open then its gone"), kept its model view. `Visible = true` took 0.27 s and gave "a normal window with tree and everything", active. The second question (does a second File > Open of the invisible document show it?) was not run: P5-6's D1 asks it, but the spike's D1 steps left it out (the spike asked it only in D3, if part-b stayed invisible, and it never was). |
| D3: does a document the user opens during a busy hidden `OpenDoc6` load invisible, and is it in the listing read right after the restore? | **Not measured: no busy open happened.** As the step asked, the user had SolidWorks' File > Open box up, with part-b selected. The hidden `OpenDoc6` of the heavy part then **returned nothing at once** (0.1 ms, load error 0, warnings 0). So the window lasted 3 ms, and the rebuild loop meant to keep SolidWorks busy for 10 s found no document. The listing read right after the restore had no documents, and the `Open` box (`#32770`, owned by the frame) was still up. The user clicked Open at the NOW prompt, after the restore: part-b loaded **visible** and active, first seen 2.3 s after the restore (`p52Would`: "leave it"). The user's report ("opened during the 10 second wait", "Open box reacted right away") agrees with the log: the 10 s was the busy time the step announced, but SolidWorks was not busy, so the box reacted at once and the open came after the restore. What it showed instead is P5-7 below: an `OpenDoc6` failing at once while the box was up, seen once, with no control. |
| D4: does `SetReadOnlyState(false)` on the user's read-only window make it writable? | **Yes, in place.** The user's File > Open of the part held hidden and read-only gave "[Read-only]" in the title, as in A: "yes it opens and says read only still on the top". That report came at the open, 9 s **before** the call. `SetReadOnlyState(false)` returned `true` in 0.009 s, and `IsOpenedReadOnly` went from true to false. The frame title, read 40 ms later, was `[part.SLDPRT]`, with no "[Read-only]". No message appeared. The user renamed `Cut-Extrude1` to `D4Saved` and pressed Ctrl+S: "everything seems to have worked finr and like normal, the rename went through and seems to have saved". The file confirms the save: write time 06:26:47.72 → 06:36:53.73, length 111990 → 112835 bytes, and the document read clean and writable afterwards. Not run: the plain A2 case, a hidden read-only part that the user's newly opened assembly comes to hold. |
| D4: does a hidden read-only assembly open on fresh files load any component read-only? | **Yes, one, repeatably; not a carry-over from part A.** In the fresh session (D2's first target, nothing opened before), the hidden assembly open loaded `part.SLDPRT` read-only, and `part-b` and `in-context` writable, as in run 234439. The drawing's hidden open was **not** on fresh files: it was D2's third target, after the assembly's open had loaded `part.SLDPRT` and the assembly read-only and the in-context part's open had loaded `in-context.SLDPRT` read-only (each closed in between). It loaded `part.SLDPRT` and `assembly.SLDASM` read-only, `part-b` and `in-context` writable. The counter-example to a carry-over: `in-context.SLDPRT`, read-only as target 2, loaded writable in the drawing's open. `part.SLDPRT` and the assembly are what the in-context part references: it was made in the assembly's context, on a face of `part.SLDPRT`. That is the likeliest reading; it was not tested further. Either way, a dragged-in reference can be read-only, so the product reads `IsOpenedReadOnly` and never assumes. |
| D5: after `QuitDoc` of a part the user's assembly holds, is the user's unsaved rename lost? | **No, but SolidWorks no longer marks it unsaved.** Before: the part was visible, writable and dirty, its names had `D4Saved` and `D5Unsaved` (the unsaved rename of `Cut-Extrude4`), and the user saw two parts in the assembly (part, part-b). `QuitDoc` (0.135 s) closed the part's window: `stillOpen: true`, invisible, no model view, still writable, **`dirty` true → false**, and **the names unchanged**: `D5Unsaved` and `D4Saved` still there, the original names absent. The user: "part is still drawn same as before the part's own window is gone, rename still says D5unsaved and D4saved". The assembly stayed visible and dirty. Not tested: what saving or closing the assembly then does with the part's edit, which is unsaved but no longer flagged. The likeliest outcome is no prompt for it. |

**Decisions (per the coordinator's rules for part D):**

- **P5-1 ships**, scope as proposed (target + `GetDocumentDependencies2`). Reason: D2 found nothing outside it, and the
  in-context part dragged in no context assembly.
- **P5-2 ships with the show branch.** Reason: D1 gave a normal, writable, active window for both kinds. **The cut-off:**
  only out-of-scope invisible newcomers held by nothing that are in the listing read in the same STA work item right
  after the visibility restore are shown; one that first appears invisible later is reported, never shown. D1 put the
  user's document in that listing, 13 ms after the restore. D3 measured no queued input, but the rule hardly depends on it:
  what SolidWorks opens after the restore loads visible (D3's part-b), which is the user's own and is never touched.
  What it handles before the restore loads invisible and is in the listing. Hedge: a user's load still running at the
  restore could finish after the listing, invisible; it is reported, not shown, never closed. **After the show, the
  read gives the user's previous active document back (`ActivateDoc3`)** (coordinator, review of 27d5a14), so a read
  still never changes the user's active document (DESIGN §8.2). Order: listing right after the restore → (the read's
  work, the sweep) → show the newcomers → restore the user's active document → verify. A document shown and a document
  made writable (P5-5) are expected changes, listed in the job's report, never `verify_failed` (DESIGN §12.1, §12.6).
- **P5-5 adopted.** Reason: D4 made the user's window writable in place, with no message, and a plain Ctrl+S saved.
- **D5's answer:** `QuitDoc` on a document a visible assembly holds keeps the user's unsaved edit in memory and clears
  its save flag. The hard rule (never `QuitDoc` a document visible in the listing read just before) stands, with a
  sharper reason: the edit is not destroyed at once, but SolidWorks stops counting it as unsaved, so it can be lost
  later with no prompt.

**New proposals (for the coordinator):**

- **P5-7 (proposed, with P4-5): a hidden open refused by the user's dialog is `user_busy`.** With SolidWorks' File >
  Open box up, `OpenDoc6` returned nothing at once with load error 0 and no warning. Today `HiddenDoc` turns that into
  `DocumentOpenException`: "SolidWorks could not open it (error 0)", which blames the file. Proposed: when `OpenDoc6`
  returns nothing with load error 0 and the frame is disabled (P4-1's clause 1a), the read ends `user_busy`, naming the
  dialog, so the agent waits and retries. Reason: the cause is the user's dialog, which the user can clear. Evidence:
  this one call, with the File > Open box only; seen once, with no control (no hidden open was tried without the box
  up in that state). **The trigger is assumed:** the spike did not log whether the frame was disabled, only that the
  `Open` box, owned by the frame, was up; that the box disabled the frame and that this made the open fail is the
  likeliest reading, not a measurement. Spike 4 saw reads go through under Tools > Options, but `OpenDoc6`
  was not tried there.
- **P5-8 (proposed): the external-references setting.** D2 ran with this session's "Load referenced documents" setting
  (Tools > Options > External References, `swLoadExternalReferences`). The spike did not log that setting. A setting
  that loads an in-context part's context assembly would drag in a document outside the scope. P5-1 would leave it open
  hidden, and P5-2 would show the user an assembly they never opened. Proposed: log the setting with each hidden open.
  A newcomer outside the scope that has the target, or one of its dependencies, among its loaded components is the
  read's own: closed with the rest, never shown. Confirm with an automatic run (no user) on the setting that loads
  referenced documents.

**Left open, none blocking a decision:** re-activation after the show (`ActivateDoc3` back to the user's previous
active document, and what happens when none was active before, as in D1), D3's queued-input question (no longer changes P5-2), D1's second File > Open
of an invisible document (only a report's wording depends on it, and case A supports it), D4's plain A2 case (P5-5's
read-back covers it at run time), what the assembly's save or close does after D5's `QuitDoc` (the product never
`QuitDoc`s a visible document), and why the in-context part's references load read-only.

Excerpts (`spike05.jsonl` / `spike05-summary.json`; fields trimmed, values unchanged; `frame` is the SolidWorks
frame's title after "Academic Use Only - "; times shortened to UTC hh:mm:ss; the frame's handle is 6893438):

```json
{"ev":"D2.target","target":"…\\assembly.SLDASM","dependenciesNoSearch":["…\\part.SLDPRT","…\\part-b.SLDPRT","…\\in-context.SLDPRT"],"openBefore":[],"externalReferences":{"paths":[],"count":5},"newcomers":[{"path":"…\\part.SLDPRT","inDependenciesNoSearch":true,"readOnly":true},{"path":"…\\part-b.SLDPRT","inDependenciesNoSearch":true,"readOnly":false},{"path":"…\\in-context.SLDPRT","inDependenciesNoSearch":true,"readOnly":false,"dirty":true},{"path":"…\\assembly.SLDASM","isTarget":true,"readOnly":true}],"outsideScope":[],"allInScope":true}
{"ev":"D2.target","target":"…\\in-context.SLDPRT","dependenciesNoSearch":[],"dependenciesSearch":[],"externalReferences":{"paths":[],"count":5},"newcomers":[{"path":"…\\in-context.SLDPRT","isTarget":true,"readOnly":true}],"outsideScope":[],"allInScope":true}
{"ev":"D2.target","target":"…\\assembly.SLDDRW","newcomers":[{"path":"…\\part.SLDPRT","readOnly":true},{"path":"…\\part-b.SLDPRT","readOnly":false},{"path":"…\\in-context.SLDPRT","readOnly":false},{"path":"…\\assembly.SLDASM","inDependenciesNoSearch":true,"readOnly":true},{"path":"…\\assembly.SLDDRW","isTarget":true}],"outsideScope":[],"allInScope":true}
{"ev":"visibility.window","label":"D1.fileOpen","window":{"hiddenAt":"06:29:32.3079","restoredAt":"06:30:02.3516","visibilityBack":true,"seconds":30.05}}
{"label":"D1.rightAfterRestore","time":"06:30:02.3641","part-b.SLDPRT":{"visible":false,"readOnly":false,"dirty":false,"hasModelView":false},"activeDocument":null}
{"label":"D1.tenSecondsLater","part-b.SLDPRT":{"visible":false,"hasModelView":false},"activeDocument":null}
{"D1_visibleTrue":{"path":"…\\part-b.SLDPRT","set":{"found":true,"seconds":4.065665},"after":{"visible":true,"readOnly":false,"hasModelView":true},"activeDocument":"part-b.SLDPRT","frame":"[part-b.SLDPRT]"}}
{"what":"D1-user-after-visible","report":"yes it appears as a normal window, everything on it looks normal with a view of the part and tree"}
{"D1_visibleTrue":{"path":"…\\heavy-20x20.SLDPRT","hasModelViewBefore":true,"set":{"found":true,"seconds":0.2692556},"after":{"visible":true,"readOnly":false,"hasModelView":true},"activeDocument":"heavy-20x20.SLDPRT"}}
{"ev":"hiddenOpen.window","path":"…\\heavy-20x20.SLDPRT","window":{"hiddenAt":"06:33:44.4574","openReturnedAt":"06:33:44.4577","afterOpen":{"found":false,"rebuilds":[]},"restoredAt":"06:33:44.4607","hiddenSeconds":0.003,"listingRightAfterRestore":[]}}
{"D3":{"hiddenOpen":{"ok":false,"seconds":0.0001157,"errors":0,"warnings":0}}}
{"label":"D3.rightAfterRestore","documents":[],"windows":[{"title":"Open ","className":"#32770","owner":6893438}]}
{"ev":"D3.result","inRightAfter":false,"p52Would":"leave it (it opened visible, after the restore)","firstSeenAt":"06:33:46.7809"}
{"label":"D3.later","part-b.SLDPRT":{"visible":true,"readOnly":false,"hasModelView":true},"activeDocument":"part-b.SLDPRT"}
{"what":"D3-after","report":"part b opened no problem, it didnt seem to get slowed down either while solidworks was busy it might have taken longer than normal to open but it opened during the 10 second wait time. Open box reacted right away"}
{"what":"D4-open-part","t":"06:36:23.76","report":"yes it opens and says read only still on the top"}
{"label":"D4.afterUserOpens","part.SLDPRT":{"visible":true,"readOnly":true,"dirty":false},"frame":"[part.SLDPRT [Read-only]]"}
{"D4_setReadOnlyState":{"found":true,"before":true,"returned":true,"seconds":0.0087887,"after":false}}
{"label":"D4.afterSetReadOnlyStateFalse","time":"06:36:32.7805","part.SLDPRT":{"visible":true,"readOnly":false,"dirty":false},"frame":"[part.SLDPRT]"}
{"what":"D4-rename-and-save","report":"everything seems to have worked finr and like normal, the rename went through and seems to have saved"}
{"D4_fileBefore":{"lastWriteTimeUtc":"2026-11-19T06:26:47.7218118Z","length":111990},"D4_fileAfter":{"lastWriteTimeUtc":"2026-11-19T06:36:53.7335549Z","length":112835}}
{"label":"D4.afterUserSaves","part.SLDPRT":{"visible":true,"readOnly":false,"dirty":false},"frame":"[part.SLDPRT]"}
{"what":"D5-rename-and-open-assembly","report":"i see two parts (part and part b) part has the D4saved and D5 unsaved in it"}
{"D5_namesBefore":{"dirty":true,"readOnly":false,"d4Renamed":true,"d5Renamed":true,"d5Original":false}}
{"D5_quitDoc":{"path":"…\\part.SLDPRT","wasOpen":true,"seconds":0.135121,"stillOpen":true}}
{"label":"D5.afterQuitDoc","part.SLDPRT":{"visible":false,"readOnly":false,"dirty":false,"hasModelView":false},"assembly.SLDASM":{"visible":true,"dirty":true},"components":["part-b-1","in-context-1","part-1"],"frame":"[assembly.SLDASM *]"}
{"D5_namesAfter":{"dirty":false,"readOnly":false,"d4Renamed":true,"d5Renamed":true,"d5Original":false}}
{"what":"D5-after-quitdoc","report":"part is still drawn same as before the part's own window is gone, rename still says D5unsaved and D4saved"}
```

## Decision

**Case A and B: the preferred path stands, and the takeover now gives the document back writable
(P5-5). The race (C): the guard P5-1 + P5-2, confirmed by part D;** until the code ships, the
fallback holds (keep the window as short as the open, and document the race).

### Is case A already covered by the product? Yes

Verified against `src/SwAgent.Host/Documents/HiddenDoc.cs`:

- SolidWorks holds one document per file name. The user's File > Open of a hidden document does not
  make a second document. It makes the one document visible (A: one listed document, `visible: true`,
  `hasModelView: true`). The product's listing (`SldWorksHiddenDocHost.OpenDocuments`) reads
  the same `IModelDoc2.Visible` the spike read. So "a document whose path has a visible window"
  and "a document visible in the listing" are the same test.
- `With` refuses up front when a document with the same file name is already open
  (`DocumentNameConflictException`). An `AlreadyOpen` warning from the open adds the name to the
  user's names, so such a document is never closed.
- During the work, `Classify` skips every visible newcomer (`hidden.skipVisible`). Then
  `CloseOne` reads the listing again right before **each** `QuitDoc` and returns `TakenByUser`
  for a visible target, before the held-by-visible check and before any name is tried. The
  leftovers retry and replay go through the same `CloseOne`.
- So case A's `QuitDoc` (on a visible, dirty, read-only document) cannot happen in the product.
  **No code change.** What remains:
  - (a) the gap between that fresh listing and the `QuitDoc` call: one cross-process call,
    milliseconds, and it cannot be closed from outside SolidWorks;
  - (b) no unit test pins case A exactly, with the **target itself** turning visible during the work.
    Today's tests cover a dragged-in document the user opens
    (`A_document_the_user_opens_during_the_read_is_left_open`) or shows while it is being closed
    (`A_document_that_becomes_visible_while_being_closed_is_the_users_and_is_not_closed`).
    One is added with the code change (P5-3, adopted).

### `DESIGN.md` and SPEC edits made (evidence)

- **§8.3** (Hidden documents): spike 5's answers. The visible-target check is what keeps a `QuitDoc`
  from closing the user's window and unsaved edits. Dragged-in references are usually writable for the user (one component loaded read-only in run 234439; D4).
  A document the user opens during the window loads invisible and stays so, and the short window
  shrinks this risk without removing it. The cache paragraph now has the answer it was waiting for.
- **§7.5** (Journal, hidden-open row): strays may be documents the user opened while `DocumentVisible`
  was off.
- **§12.1** (profile table): a document "loaded invisible, unreferenced, not the bridge's" may also be
  the user's own, opened during a visibility window.
- **§19** Phase 0 status (spike 5 row, "4–6" → "4, 6") and the follow-up table (part D, to be scheduled).
- **§20** question 3.
- The decisions below are written into `DESIGN.md` §8.3, §19 (Phase D acceptance), SPEC/01 §4 and §6,
  and SPEC/00 spike 5, each marked **Decided (spike 5, P5-n)** with its reason.
- **Part D (2026-11-19):** §8.3 (the spike 5 answers corrected by D2, D4 and D5; P5-1, P5-2 and P5-5
  no longer pending; P5-7 and P5-8 proposed), §12.1 (the "loaded invisible" row), §19 (spike 5's
  status row, the follow-up row marked done, the Phase D acceptance line), §20 question 3,
  SPEC/00 spike 5's finding line, SPEC/01 §4 (`HiddenDoc.cs` row) and §6 (the live sweep's scope).

### Decided by the coordinator (2026-11-19)

Each item gives the decision and its reason first, then the proposal as it was made.

- **P5-1. Adopted; part D (D2) confirmed it, so it ships** with the scope as proposed
  (`GetDocumentDependencies2`, no external references). Reason: every document the three hidden opens
  dragged in was the target or in that list, and the in-context part's open loaded no context
  assembly at all. Residual: P5-8 below. As decided before part D: the live sweep is limited to the target and its dependencies,
  the same scope rule as replay. D2 must confirm the scope covers everything a hidden open drags in
  (an in-context part's context assembly included) before the code change ships. Reason: it is the
  one rule that tells the read's own documents from the user's newcomers. As proposed: **The live sweep closes only the open's own scope, the same scope rule as replay.** Scope:
  the target and its file-level dependencies, from `GetDocumentDependencies2` as written and as the
  search rules resolve them (the `Dependencies` call replay already uses), read once per hidden
  open. The other conditions stay as they are: not open before, invisible, held by no visible
  document. An invisible newcomer outside the scope is never closed by the live sweep. Reason: in
  case C the user's document is exactly such a newcomer, and the sweep today would close it
  silently. The user loses nothing they edited, since they never saw it, but their open silently
  fails. **Before adopting:** part D must show that the scope covers everything a hidden open drags in
  (D2). Today's sweep relies on "an in-context part drags its context assembly in". If
  `GetDocumentDependencies2` of an in-context part does not list its context assembly, that
  assembly would be left open hidden, and the read would fail with `HiddenDocumentsLeftOpenException`.
  The scope would then need the open document's external references too
  (`ListExternalFileReferences`, read before the release). **Residual:** a user who opens, inside
  the window, a file that is in the target's scope gets the same document as the read. The sweep
  cannot tell it from the read's own and closes it. Since they never saw it, nothing they edited is
  lost.
- **P5-2. Adopted; part D (D1) gave a normal window, so it ships with the show branch; not for
  replay.** Reason: `Visible = true` on the user's invisible document gave a normal, writable,
  active window with its view and tree. **Cut-off (D1 with D3): as decided, the listing read in the
  same STA work item right after the restore.** D1: the user's document was in it, 13 ms after the
  restore. D3 did not get a busy open (below), but the rule hardly depends on it: anything
  SolidWorks opens after the restore loads visible (D3's part-b), the user's own; a user's load
  still running at the restore that finishes invisible after the listing is reported, never closed.
  After the show, the read gives the user's previous active document back (`ActivateDoc3`;
  coordinator, review of 27d5a14). As decided before part D: other documents that appeared invisible during
  the call are made visible after the restore if D1 proves `Visible = true` gives a normal window,
  otherwise reported through the tray. Reason: showing destroys nothing, and a hidden user document
  holds its file and is lost to them. Only newcomers present in a listing read **right after the visibility restore** are shown; an invisible newcomer that first appears later in the call is reported, never shown (coordinator, review of 2026-11-19); the exact cut-off is settled after D3, which with D1 must answer it. As proposed: **Any other document that appeared invisible during the call is made visible** after the
  visibility defaults are restored (`IModelDoc2.Visible = true`). This covers documents outside
  the scope, not open before, and held by no visible document. The worker logs it
  (`hidden.shownForUser`), and the tray says once "X opened hidden while SW-Agent was reading Y;
  it is shown now". **If part D shows `Visible = true` does not give a normal window** (D1), the
  fallback is to report it instead: the tray says "X opened hidden while SW-Agent was reading Y;
  open it again with File > Open to see it". Case A's evidence supports that wording: File > Open
  of a document loaded invisible made it visible. Either way, it is no longer refused as "someone
  else's" (§12.1). Reason: a writable document loaded invisible holds a write lock (spike 3: a
  normal load refuses overwrite and delete), cannot be seen or closed by the user, and blocks a
  later read of the same file name. Showing it destroys nothing. **Not proposed for replay:** after
  a kill the window lasted until replay, and the SW File Manager mutex was abandoned. Strays
  there may be SW File Manager's or an add-in's, so they stay reported, never shown, and the report
  names the possibility that they are the user's.
- **P5-3. Adopted now, decoupled from P5-1/P5-2:** the test for the target itself turning
  visible lands now, against today's code (the coordinator schedules it). Reason: the visible-target check is load-bearing (case A) and nothing pins it for the
  target. As proposed: **The hard rule, stated and pinned:** never `QuitDoc` a document that is visible in a
  listing read just before the close. It is the rule already (above), and covers case A. The `DESIGN.md`
  §8.3 sentence now gives the reason (spike 5: `QuitDoc` closes the user's window and drops their
  unsaved edits). Add a `HiddenDocTests` case where the user opens the **target** during the work
  (the fake turns the opened document visible, dirty) and assert no `quit` of it, no leftover and
  `hidden.skipVisible`. (`Classify` skips a visible newcomer before `CloseOne` is reached, so
  `hidden.takenByUser` is logged only when it turns visible between the listing and the close; a
  second case can pin that, as the existing dragged-in test does.)
- **P5-4. Adopted (detection in Phase D, the hint in Phase F).** Reason: a user who opens a document
  SW-Agent holds gets a read-only window with no explanation. As proposed: **The read-only surprise: a tray hint.** The hint
  fires when a close finds a document of the call visible (`TakenByUser`) or held by a visible
  document (`HeldByVisible`), **and** that document is open read-only (`IsOpenedReadOnly`;
  the target, or a reference that loaded read-only, as `part.SLDPRT` does in part D's D2).
  With P5-5 adopted, the hint fires only when making it writable fails. The tray says once: "X was
  open read-only for SW-Agent when you opened it, so it is read-only in your window: Ctrl+S will
  ask for Save As. Close it and open it again to edit." This matters little while the window is one
  call long, and much more for the later cache.
- **P5-5. Adopted after part D (D4).** Reason: on the user's read-only window it returned `true` in
  9 ms, `IsOpenedReadOnly` went from true to false, the title dropped "[Read-only]" with no message,
  and Ctrl+S then saved with no message. That is the window the user's own open would have given.
  It applies to `TakenByUser` and `HeldByVisible` alike. The held-by-visible case (the plain A2)
  was not run, so the worker reads `IsOpenedReadOnly` back after the call, and P5-4's hint fires
  when the call fails, returns false, or the read-back still says read-only (a read-only file on
  disk, say). Before part D: a candidate, since `SetReadOnlyState(false)` on a user's
  window was untested. As proposed: **give the document back writable at takeover** (`SetReadOnlyState(false)`
  on a document of the call found visible or held by a visible document). The hint of P5-4 is then
  needed only when that fails. Spike 3 proved `SetReadOnlyState(true)`. Its reverse on a
  document the user has in a window is untested (D4).
- **P5-6. Part D re-run: done 2026-11-19** (run `20261119-012618-spike05`, results under
  [Part D](#part-d-p5-6-2026-11-19)). It needed the user; P5-1, P5-2 and P5-5 waited for it. As proposed:
  - **D1.** Inside the window, the user opens a part (File > Open) and the spike sets its
    `Visible = true` after the restore. Does a normal, writable, active window appear? Separately,
    with no `Visible` call, does the user's second File > Open of the invisible document show it?
    Run it on a document with a model view and on one without: the Explorer-opened document had
    `hasModelView: true` in run 234439 and `false` in run 000503, both invisible. With D3, it must
    answer P5-2's cut-off (which newcomers are shown).
  - **D2.** Hidden opens of the in-context part, the assembly and the drawing. Is every newcomer
    inside target + `GetDocumentDependencies2` (both search modes)? If not, which ones are
    outside it, and do `ListExternalFileReferences` find them?
  - **D3.** A real hidden `OpenDoc6` as the window, on a part whose hidden open takes several
    seconds, with the user double-clicking another file in Explorer and using File > Open during
    it. Does their file come up invisible, and is it in the listing read right after the restore
    or only later (P5-2's cut-off)?
  - **D4.** `SetReadOnlyState(false)` on the user's read-only window (case A) and on a hidden
    read-only part that the user's newly opened assembly comes to hold (the plain A2 case): does the
    title drop "[Read-only]", and does Ctrl+S then save? Also: does a hidden read-only assembly
    open on fresh files load any component read-only (the `part.SLDPRT` cell of part B)?
  - **D5.** The user compares the assembly's graphics before and after `QuitDoc` of a part that
    assembly holds; the spike reads the renamed feature's name before and after, so "the unsaved
    rename is gone" is read, not inferred from the save flag.

What product code changes (all in `SwAgent.Host`, none yet; after part D, P5-1, P5-2 and P5-5 are all to ship):

- `HiddenDoc.With` reads the open's scope once (`IHiddenDocHost.Dependencies`; D2: no external
  references needed). `Cleanup` → `Sweep(userNames, earlier, scope)` passes it, so
  `Classify` filters by it, as `Replay` already does.
- After the sweep, it shows (P5-2) the out-of-scope invisible newcomers held by nothing that were in
  the listing read right after the visibility restore (read in the same STA work item, kept for the
  sweep): a new `IHiddenDocHost.Show(path)`, re-checked against a fresh listing like `CloseOne`.
  Showing makes the document active (D1), so the read then gives the user's previous active
  document back with `ActivateDoc3` (untested after a show). The show can take seconds (D1: 4.07 s
  for a document with no model view). Order: listing right after the restore → (the read's work, the
  sweep) → show → restore the active document → verify; the shown and the made-writable documents
  are expected changes in the verify, listed in the job's report. Out-of-scope
  invisible newcomers not in that listing are reported, never shown. Both go through the job's state
  message to the bridge for the tray. They are never recorded as leftovers.
- `CloseOne` outcomes `TakenByUser` / `HeldByVisible` on a read-only document call
  `SetReadOnlyState(false)` and read `IsOpenedReadOnly` back (P5-5); only when that fails does the
  outcome carry the read-only state up for the hint (P5-4).
- If P5-7 is adopted: an `OpenDoc6` that returns nothing with load error 0 while SolidWorks' frame
  is disabled (assumed trigger, not logged in part D) ends the read `user_busy`, not `DocumentOpenException` with "error 0".
- One new `HiddenDocTests` case (P5-3), landing now against today's code; tests for the scope filter and the show step with the later change.
- The bridge: a tray message for "shown" / "opened hidden" and for the read-only hint (Phase F).

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Design Premium for Students, Academic Use Only), 2024
  interop. Each run started its own SolidWorks minimised (`SW_SHOWMINNOACTIVE`), built fresh
  fixtures, restarted it fresh for the user's steps, closed every test document and exited it
  (`run.solidWorksLeftRunning: []`). No user file or session was touched.
- **2026-11-18/19** (local evening of the 18th, UTC 04:44–05:09 on the 19th). **The user did every
  manual step** in the spike's own SolidWorks, with instructions relayed by the coordinator. The user's
  reports are the `user.stepDone` `report` fields.
- Runs: `C:\SwAgentSpikes\runs\20261118-234439-spike05\` (parts A, B, C: A and B used, C's
  Explorer attempt used as a repeat, **C's File > Open attempt invalid**) and
  `C:\SwAgentSpikes\runs\20261119-000503-spike05\` (part C again, valid), both `completed`,
  `visibilityRestored: true`. Spike code: `spikes/Spike05.HiddenDocs`. Hidden opens as
  `HiddenDoc`: all three types hidden, `OpenDoc6` silent and read-only, visibility restored,
  in one STA work item. `QuitDoc` by the document's title.
- Part D: run `C:\SwAgentSpikes\runs\20261119-012618-spike05\` (`--parts D`), 2026-11-19 local 01:26–01:39
  (UTC 06:26–06:39), same SolidWorks, same rules, the user doing the manual steps; details and excerpts under
  [Part D](#part-d-p5-6-2026-11-19). Spike code: `spikes/Spike05.HiddenDocs/PartD.cs`.

Excerpts (`spike05.jsonl` / `spike05-summary.json`; fields trimmed, values unchanged;
`frame` is the SolidWorks frame's title after "Academic Use Only - "). Part A (run 234439):

```json
{"label":"A.afterHiddenOpen","part.SLDPRT":{"visible":false,"readOnly":true,"dirty":false,"hasModelView":false},"activeDocument":null}
{"what":"A1-open-part","report":"opened file, title says [Read-only], no pop up"}
{"label":"A.afterUserOpensPart","documents":1,"part.SLDPRT":{"visible":true,"readOnly":true,"dirty":false,"hasModelView":true},"frame":"[part.SLDPRT [Read-only]]"}
{"what":"A1b-try-to-save-part","report":"title bar stayed read only, a warning pop up first showed up, then pressing okay opened the save as window"}
{"partFileBefore":{"lastWriteTimeUtc":"2026-11-19T04:45:17.1800898Z","length":111493},"partFileAfter":{"lastWriteTimeUtc":"2026-11-19T04:45:17.1800898Z","length":111493}}
{"label":"A.afterUserSavesPart","part.SLDPRT":{"visible":true,"readOnly":true,"dirty":true},"frame":"[part.SLDPRT * [Read-only]]"}
{"what":"A2-open-assembly","report":"title bar has a * on it, does not say read only, no pop ups when i opened the assembly"}
{"label":"A.afterUserOpensAssembly","part.SLDPRT":{"visible":true,"readOnly":true,"dirty":true},"assembly.SLDASM":{"visible":true,"readOnly":false,"dirty":true},"activeDocument":"assembly.SLDASM"}
{"quitDoc":{"path":"C:\\SwAgentSpikes\\fixtures\\20261118-234439-spike05\\part.SLDPRT","wasOpen":true,"seconds":0.1349584,"stillOpen":true}}
{"label":"A.afterQuitDoc","part.SLDPRT":{"visible":false,"readOnly":true,"dirty":false,"hasModelView":false},"assembly.SLDASM":{"visible":true,"dirty":true},"components":["part-b-1","in-context-1","part-1"],"frame":"[assembly.SLDASM *]"}
{"what":"A4-after-quitdoc","report":"part's window is gone. Assembly is still open, still shows the part (2 parts visible total, feature tree shows 3)"}
```

Part B (run 234439):

```json
{"hiddenOpen":{"path":"…\\assembly.SLDASM","ok":true,"seconds":0.1204863,"errors":0,"warnings":0,"readOnly":true,"visible":false}}
{"label":"B.afterHiddenOpen","assembly.SLDASM":{"visible":false,"readOnly":true,"dirty":true},"part.SLDPRT":{"visible":false,"readOnly":true},"part-b.SLDPRT":{"visible":false,"readOnly":false,"dirty":false},"in-context.SLDPRT":{"visible":false,"readOnly":false,"dirty":true}}
{"what":"B1-open-dragged-in-part","report":"it saves, no message or window pops up, title bar does not say read only"}
{"partBFileBefore":{"lastWriteTimeUtc":"2026-11-19T04:45:22.9255749Z","length":110764},"partBFileAfter":{"lastWriteTimeUtc":"2026-11-19T05:00:56.1036685Z","length":114453}}
{"label":"B.afterUserOpensPartB","part-b.SLDPRT":{"visible":true,"readOnly":false,"dirty":false,"hasModelView":true},"frame":"[part-b.SLDPRT]"}
{"quitDoc":{"path":"…\\assembly.SLDASM","wasOpen":true,"seconds":0.008724,"stillOpen":false}}
{"label":"B.afterQuitDoc","documents":[{"title":"part-b.SLDPRT","visible":true,"dirty":false}],"part-b.SLDPRT":{"readOnly":false,"hasModelView":true},"assembly.SLDASM":null,"part.SLDPRT":null,"in-context.SLDPRT":null}
{"what":"B3-after-quitdoc","report":"part--b file is still open, didnt seem to close, the rename of one of the feature tree is still there"}
```

Part C, the valid run (000503):

```json
{"ev":"visibility.window","label":"C.fileOpen","window":{"hiddenAt":"2026-11-19T05:07:23.4011370Z","restoredAt":"2026-11-19T05:07:53.4558371Z","visibilityBack":true,"seconds":30.06}}
{"label":"C.fileOpen.afterWindow","time":"2026-11-19T05:07:53.4758441Z","documents":[{"title":"part-b.SLDPRT","visible":false,"dirty":false}],"part-b.SLDPRT":{"readOnly":false,"hasModelView":false},"documentVisible":{"part":true,"assembly":true,"drawing":true},"activeDocument":null,"frame":"(no document)"}
{"what":"C2-after-window","report":"nothing happened nothing opened that i could see"}
{"ev":"visibility.window","label":"C.explorer","window":{"hiddenAt":"2026-11-19T05:08:24.0183092Z","restoredAt":"2026-11-19T05:08:54.0699541Z","visibilityBack":true,"seconds":30.05}}
{"label":"C.explorer.afterWindow","time":"2026-11-19T05:08:54.1043060Z","heavy-20x20.SLDPRT":{"visible":false,"readOnly":false,"dirty":false,"hasModelView":false},"documentVisible":{"part":true,"assembly":true,"drawing":true},"activeDocument":null}
{"ev":"partC.explorer.attempt","attempt":1,"receivedBySpikeInstance":true,"newSolidWorks":[]}
{"what":"C5-after-window","report":"nowhere that i could see"}
```

Part C in the first run (234439). The Explorer attempt gave the same result; the File > Open attempt is
the invalid one:

```json
{"label":"C.explorer.afterWindow","heavy-20x20.SLDPRT":{"visible":false,"readOnly":false,"dirty":false,"hasModelView":true},"activeDocument":null}
{"what":"C5-after-window","report":"the file did not open, not in another solidworks window, new solidworks either i never saw the window"}
{"label":"C.fileOpen.afterWindow","part-b.SLDPRT":{"visible":true,"readOnly":false,"hasModelView":true},"activeDocument":"part-b.SLDPRT"}
{"what":"C2-after-window","report":"opened file before pressing enter and beginning the countdown"}
```

## Surprises (for SW-Macro-Database gotchas)

1. **Opening a document that another client holds hidden gives the user that same document**, made
   visible, with the other client's open mode: read-only, "[Read-only]" in the title, and Ctrl+S
   warns, then offers Save As. No message at the open.
2. **`QuitDoc` closes a document's window even though the user opened that window**, with no prompt.
   A document that a visible assembly holds stays loaded and invisible, **keeps the user's unsaved edits in
   memory, and loses its save flag** (part D: the unsaved rename was still in the feature names, `dirty`
   true → false). The edit is then unsaved but no longer marked so. Any client must check
   `IModelDoc2.Visible` right before `QuitDoc`.
3. **References dragged in by a read-only `OpenDoc6` load mostly writable, some read-only, repeatably.**
   The opened document is read-only. In a fresh session, an assembly's hidden read-only open loaded
   the part its in-context part references read-only and its other components writable. A drawing's,
   later in the same session, loaded that part and the assembly read-only, while the in-context part,
   read-only as an earlier target, loaded writable. Read `IsOpenedReadOnly` per document. `QuitDoc` of
   that assembly leaves a reference the user has in a window open.
4. **While `DocumentVisible(false, type)` is in force, documents the user opens interactively (File >
   Open, Explorer double-click) load invisible, and stay invisible after it is set back.** Nothing
   tells the user. `ActiveDoc` is null, and the document is writable and holds its file.
5. **An Explorer double-click went to the running SolidWorks 2026** (the one started last) with
   2024, 2025 and 2026 installed, in both runs, with no new instance started.
6. **`IModelDoc2.Visible = true` on a document loaded invisible gives a normal window**: model view,
   feature tree, title, active, writable. This holds with or without a model view before the call, but
   the call took 4 s when there was none (0.27 s with one).
7. **`SetReadOnlyState(false)` on a document the user has open read-only makes it writable in place**:
   it returns `true`, "[Read-only]" leaves the title, no message appears, and Ctrl+S then saves.
8. **`OpenDoc6` returned nothing at once, with load error 0 and no warning, while SolidWorks' File > Open
   box was up** (seen once, out of process, no control; that the box caused it is the likeliest reading). The error code says nothing about why.
9. **A hidden open of an in-context part does not load its context assembly**, at this session's
   external-reference settings. `GetDocumentDependencies2` of that part lists nothing.
   `ListExternalFileReferencesCount` said 5, but `ListExternalFileReferences` gave the spike no model paths.


## Phase D worker acceptance

On November 20, 2026, the worker was pinned to a reserved SolidWorks 2026 session, revision 34.0.0. The worker verified the process generation and an empty document inventory. All SolidWorks calls for this proof ran on its STA.

- On three disposable SaveAs copies, a worker-only probe inserted an invisible outside-scope open during the production hidden-open interval. After the hidden target was cleaned up, the worker showed the outside document, reported `shownForUser`, and restored the previous active window. A second read simulated takeover of the read-only target. The worker reported `madeWritable` and an independent read-back confirmed the visible model was writable. The reserved session ended empty. Evidence is in `C:/SwAgentBuild/phaseD-takeover-live/takeover-live.log`.
- The worker read the marked `20261119-012618-spike05` in-context part and assembly under both `swLoadExternalReferences_None` and `swLoadExternalReferences_All`. The part loaded only itself in both modes. The assembly loaded the assembly plus `part.SLDPRT`, `part-b.SLDPRT`, and `in-context.SLDPRT` in both modes. The loaded inventory matched the recorded and search-resolved scope. All four reads ended with zero documents. The original `All` preference was restored and read back, and the fixture lengths and modification times were unchanged. Evidence is in `C:/SwAgentBuild/phaseD-takeover-live/external-references-live.log`.

Before takeover is observed, a same-scope user open can be indistinguishable from the worker's own open if both occur invisibly during the visibility interval. A crash before the worker durably captures its owned inventory can leave an invisible orphan. Recovery restores the visibility defaults and reports disputed documents without closing them. Interactive Measure and real overlap with the normal SW File Manager entry point remain part of cross-app acceptance.


### Real File Manager overlap and path spelling

On November 20, 2026, the normal File Manager scan indexed three disposable files using a Windows root written with forward slashes. SolidWorks returned the same files with backslashes. The hidden-open identity check rejected the returned rename part and verification assembly and left them invisible. The assembly also loaded the dimension part as a dependency. A fresh, pinned worker STA observed exactly those three invisible models, all clean, read-only, and held by no visible document. It rechecked and closed only those scratch documents. A second pinned worker reported an empty inventory with all three visibility defaults true. The earlier bridge status had been sampled before cleanup and was insufficient evidence.

After normalization at the File Manager COM boundary, the real SW-Agent shim and bridge read a disjoint part while the normal File Manager `--deep-scan` ran on the same forward-slash indexed root. The Debug `--test-delay-work 18` held the Agent's model and scope claim after it released the visibility mutex. The older `--test-delay-open` still holds inside the gate for crash tests. File Manager read three files with zero skips and zero failures, and completed while the Agent's ownership entry remained recorded. The Agent returned 35 features. Fresh worker-STA inventory before and after was empty, with visibility true for parts, assemblies, and drawings in both samples.

Evidence is in `C:/SwAgentBuild/d-overlap-f006d011ae` for the initial run and `C:/SwAgentBuild/d-overlap-bc8fae8daf` for the fixed run. The revised operator script is `C:/SwAgentBuild/verify-d-overlap-canonical.ps1`. The reserved SolidWorks PID was 14944 with revision 34.0.0. The normal File Manager connector does not take a pinned PID, so the operator first verified that the reserved process was the only running instance.
