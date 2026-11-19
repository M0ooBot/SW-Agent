# Spike 5 — Hidden documents and the user

**Status: finished 2026-11-19; the coordinator decided P5-1 to P5-6 the same day; part D (P5-6) is to be scheduled by the coordinator.** All six questions
are answered. The close rules hold for a user who opens a document SW-Agent holds hidden, or one of
its references: SolidWorks gives the user the same document object, which turns visible, and the
product never closes a visible document. The `DocumentVisible` race is **real**: a document the user
opens while `DocumentVisible` is off loads invisible, stays invisible after visibility is restored,
and the live sweep's rule would then close it. Adopted fix (P5-1, P5-2), pending part D: the live
sweep closes only the target and its dependencies, as replay does, and any other document that
appeared invisible during the call is made visible, or else reported.

## Answers

| Question | Answer |
|---|---|
| With a file open hidden and read-only, what happens when the user opens it (File > Open)? | **They get the hidden document itself, now visible and still read-only.** No message. The listing still had **one** document for the path, now with `visible: true`, `readOnly: true`, and a model view. The frame title read `[part.SLDPRT [Read-only]]`. |
| ... or an assembly using it? | **The assembly opens normally and writable, with no message.** It uses the part, which stayed read-only and kept the user's unsaved rename. This was run with the part already open in the user's window (step A2). The plain case, where the user opens only the assembly while the part is still hidden, was not run. The part would then become a component of the user's assembly, held by a visible document, so the product leaves it open, and probably still read-only (part D, D4). |
| Is it read-only for them? | **Yes.** After a feature rename, Ctrl+S gave a warning box first (per the user, through the coordinator: the file was read-only when opened and may be in use by someone else), then OK opened Save As. The file on disk did not change: same write time, same length. The title stayed `[part.SLDPRT * [Read-only]]`. The 2024 interop has no `GetReadOnlyState`, so `IsOpenedReadOnly` was read instead. |
| Does a later `QuitDoc` take their window? | **Yes, and the document no longer reads dirty afterwards.** `QuitDoc` on the part (0.13 s), with the user's window open, dirty and read-only, and the user's assembly open: **the part's window closed.** The part stayed loaded only because the user's visible assembly holds it as a component: `stillOpen: true`, invisible, still read-only, and **`dirty: false`** where it had read `dirty: true` with the user's unsaved rename. So the unsaved state looks discarded, but the feature name itself was not read (D5). The assembly stayed open and dirty. The user saw "2 parts visible total, feature tree shows 3", so whether the part's body still showed in the assembly is not settled (D5). |
| Are references dragged in by a read-only hidden open read-only for the user? | **Usually not** (one component loaded read-only in run 234439; D4). When the hidden read-only assembly was opened, `part-b` and `in-context` loaded writable (`readOnly: false`). The user opened `part-b`: no "[Read-only]", and Ctrl+S saved with no message (file 110764 → 114453 bytes, new write time). Then `QuitDoc` on the hidden assembly (0.009 s) closed it with `part` and `in-context`, and **left the user's `part-b` window open, writable, with its saved rename.** One unexplained cell: `part.SLDPRT` loaded read-only in this step. It is the file part A had open read-only in the same session, so a carry-over is the likeliest reading. Not tested (D4). |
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
  takes longer. That shrinks the risk but does not remove it. The spike held the window with no
  open running inside it, so one thing is not known: whether a click or an Explorer request queued
  while SolidWorks is busy in `OpenDoc6` is handled before the worker's `DocumentVisible(true)`
  arrives. If it is, the effective window includes the user's queued input (D3).
- **Input for the cache (§8.3):** a user who opens a cached hidden document gets that document, read-only.
  So the cache's takeover rule (re-checked before every close) is required, not optional. The
  user's window would stay read-only until they reopen the document, unless the takeover makes
  it writable (D4).

## Decision

**Case A and B: the preferred path stands. The race (C): fallback for now** (keep the window as
short as the open, and document the race), **with the guard adopted pending part D** (P5-1, P5-2).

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

### Decided by the coordinator (2026-11-19)

Each item gives the decision and its reason first, then the proposal as it was made.

- **P5-1. Adopted, pending part D:** the live sweep is limited to the target and its dependencies,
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
- **P5-2. Adopted, pending part D; not for replay:** other documents that appeared invisible during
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
  in practice the target, since dragged-in references usually load writable). The tray says once: "X was
  open read-only for SW-Agent when you opened it, so it is read-only in your window: Ctrl+S will
  ask for Save As. Close it and open it again to edit." This matters little while the window is one
  call long, and much more for the later cache.
- **P5-5. Candidate, decided after part D (D4).** Reason: `SetReadOnlyState(false)` on a user's
  window is untested. As proposed: **give the document back writable at takeover** (`SetReadOnlyState(false)`
  on a document of the call found visible or held by a visible document). The hint of P5-4 is then
  needed only when that fails. Spike 3 proved `SetReadOnlyState(true)`. Its reverse on a
  document the user has in a window is untested (D4).
- **P5-6. Part D re-run: needs the user; the coordinator schedules it** (before Phase D is specced). Reason: P5-1, P5-2
  and P5-5 wait for it. As proposed:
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

What product code changes (all in `SwAgent.Host`, none yet; P5-1 and P5-2 ship only after part D, P5-5 only if D4 adopts it):

- `HiddenDoc.With` reads the open's scope once (`IHiddenDocHost.Dependencies`, plus external
  references if D2 says so). `Cleanup` → `Sweep(userNames, earlier, scope)` passes it, so
  `Classify` filters by it, as `Replay` already does.
- After the sweep, it shows (P5-2) the out-of-scope invisible newcomers held by nothing: a new
  `IHiddenDocHost.Show(path)`, re-checked against a fresh listing like `CloseOne`. It reports
  them through the job's state message to the bridge for the tray. They are never recorded as
  leftovers.
- `CloseOne` outcomes `TakenByUser` / `HeldByVisible` carry `IsOpenedReadOnly` up for the hint
  (P5-4), and optionally call `SetReadOnlyState(false)` (P5-5).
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
2. **`QuitDoc` closes a document's window even though the user opened that window**, and discards
   their unsaved changes without a prompt (afterwards it read `dirty: false`; the feature name was not
   read). A document that a visible assembly holds stays loaded, invisible and clean. Any client must check `IModelDoc2.Visible` right before `QuitDoc`.
3. **References dragged in by a read-only `OpenDoc6` of an assembly usually load writable** (one
   component loaded read-only in run 234439; D4). The opened document is read-only. `QuitDoc` of that assembly leaves a reference the user has in a window
   open.
4. **While `DocumentVisible(false, type)` is in force, documents the user opens interactively (File >
   Open, Explorer double-click) load invisible, and stay invisible after it is set back.** Nothing
   tells the user. `ActiveDoc` is null, and the document is writable and holds its file.
5. **An Explorer double-click went to the running SolidWorks 2026** (the one started last) with
   2024, 2025 and 2026 installed, in both runs, with no new instance started.
6. **Not yet a gotcha, to confirm (D4):** a hidden read-only assembly open loaded one component
   read-only (the file another document had held read-only earlier in the same session), and the
   others writable.
