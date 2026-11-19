# Spike 4 — User-busy detection

**Status: partial (P4-7 re-run to do, user watching SolidWorks).** Run 2026-11-19; the coordinator
adopted P4-1 (except its owned-window test, P4-8), P4-2, P4-3, P4-4 and P4-6 the same day; P4-5
stays proposed until P4-7(a). Both questions are answered on SolidWorks 2026. Every state the user put SolidWorks in is visible to a cheap
out-of-process check, but no single route sees them all: `GetRunningCommandInfo` sees a running
tool, a PropertyManager command and a modal command; only the active-sketch route sees a sketch
with no tool running; and only the Win32 window list sees **Measure** among the polled routes: it runs as
a tool window, and although it has a command id (92, `swCommands_Measure`, whose open event
arrived), `GetRunningCommandInfo` reports -3 while it is open. A hidden open while the user was mid-command changed nothing any route reads for
a sketch tool or the Extrude PropertyManager. During **Measure** it changed one thing: the Measure
window lost its document name from its title.

## Answers

| Question | Answer |
|---|---|
| Can an active sketch be detected cheaply out of process (`SketchManager.ActiveSketch`)? | **Yes.** `ISketchManager.ActiveSketch` and `IModelDoc2.GetActiveSketch2` were non-null in every poll taken inside a sketch (with no tool, with the Line tool, during an Extrude started from inside the sketch, and while Measure and Tools > Options were open with the sketch still active), and null in every poll outside one (untouched, idle, selection), and in the reads just before and after the hidden open during the second Measure, which was opened outside a sketch and never polled. The two routes agreed in all 80 polls and 6 before/after reads. `GetActiveSketch2` is the cheap one: **0.7 ms median, 6.9 ms max**, after `ActiveDoc` (5.8 ms median with `GetTitle`). `SketchManager.ActiveSketch` needs two calls (5.4 ms median). |
| Can a running command be detected (`ISldWorks.GetRunningCommandInfo`)? | **Partly.** It returned the command for the Line tool mid-line (**43**, `swCommands_Line`, PropertyManager title `"Line Properties"`, UI active), the Extrude PropertyManager (**8**, `swCommands_ExtrudedBossBase`, `"Boss-Extrude"`, UI active) and Tools > Options (**342**, `swCommands_Options`, no title, UI not active). It returned **-3** (`swCommands_NoCommand`) for idle, a selection, a sketch with no tool running, and **Measure** (both times). **0.48 ms median, 3.2 ms max**, the cheapest route. `ISldWorks.CommandInProgress` read **false in every state**: it is the API's own flag, not the user's. |
| Can an open PropertyManager page be detected? | **Yes, three ways that always agreed.** The page title in `GetRunningCommandInfo` (above). `IModelDocExtension.GetActivePropertyManagerPage` returned an internal page name (`"uiLinePropDlg_c"` for Line, `"uiDveEndSpecDlg_c"` for Extrude), and `""` otherwise (3.6 ms median). `IModelViewManager.ActiveFeatureManagerTabIndex` equalled `GetPropertyManagerTabIndex()` exactly in those two states (5.6 ms median). The command info already carries the page title, so the other two add nothing. |
| ... cheaply? | **Yes.** No call was refused or blocked in any state, including with the Options modal up and the frame disabled. The message filter logged no `RetryRejectedCall` and no `MessagePending`, with its retry window at zero. A full poll of all ten routes took **52.5 ms median, 87 ms max** (14–87 ms over 80 polls). The three COM routes the precheck needs (`GetRunningCommandInfo`, `ActiveDoc`, `GetActiveSketch2`) sum to **7.9 ms median, 18 ms max**. The Win32 window read (frame enabled, the process's visible top-level windows, foreground) took **0.8 ms median, 2.1 ms max**, with no COM call. |
| Does a hidden open during a user command disturb it? | **No for the Line tool and the Extrude PropertyManager. Partly for Measure.** The product's open-use-close of `part-b` (all types hidden, `OpenDoc6` silent and read-only, visibility restored, read, `QuitDoc`, in one STA work item: **80–124 ms**, `OpenDoc6` itself 42–52 ms, `QuitDoc` 5–9 ms) left every route reading the same before and after, in all three states: command id and page, active sketch, active document, selection count, update stamp and feature count. The frame stayed enabled with the same title, and the foreground window (the user's terminal) did not change. The user carried on with the Extrude normally. The Line step was not a clean single-command check: in its carry-on step the user followed all three carry-on instructions (the events show an Extrude 05:24:41 → `PmOK` 05:24:54 and a Measure 05:24:55–05:25:23; "i accidentally pressed okay earlier two tests ago"), and reported "everything seems to work fine still". **During Measure, the Measure window's title changed from `"Measure - part.SLDPRT"` to `"Measure"`** across the hidden open; nothing else read changed. Afterwards the user got a "cannot move the feature to itself" message, which they think they probably caused themselves. Measure ended (`Exit_Measure`) about 13 s after the hidden open (10 s into that step); whether the user closed it is not recorded. **Caveat:** the user watched from the terminal, with SolidWorks on another monitor, and not looking at it directly ("i was not actively using sw or tabbed into it"). For Measure they gave an empty answer. So "the user saw nothing change" is weak evidence; the before/after reads are the strong evidence. |

Further findings the decision needs:

- **`GetRunningCommandInfo` does not report Measure.** Measure has a command id (92,
  `swCommands_Measure`), and its open and close events arrived, but it runs as a modeless tool
  window owned by the frame (`"Measure -
  part.SLDPRT"`, a generic `Afx:…` class). While it was open, `GetRunningCommandInfo` read -3,
  there was no PropertyManager page, and `CommandInProgress` read false. The owned window is the
  only polled signal that saw it (the events are not polled, P4-3).
- **A modal dialog the user opens does not block the worker's reads.** With Tools > Options open
  (`#32770` `"System Options - General"`, owned by the frame, frame disabled), all ten routes
  answered in every poll, at 15.5 ms median per full poll, the fastest of any state.
  The command id (342) and the disabled frame both show it.
- **Command events reach an out-of-process client, but not every command sends a close.**
  `CommandOpenPreNotify` / `CommandCloseNotify` delivered 31 events on the spike's STA. Each
  arrived during a step in which the user was acting in SolidWorks. Opens came for Sketch (45),
  Circle (46), Line (43), Delete (16), Extrude (8), Measure (92), Options (342) and the Escape key
  (961). Closes came for Extrude (reason -1 `PmCancel` or -2 `PmOK`), Measure (reason 2961
  `Exit_Measure`), Options, Delete and Escape (-3 each), and the Sketch command. That last one closes at once (-3) when a
  sketch is entered, and again with `PmCancel` or `PmOK` when it is left. **Line and Circle sent
  no close event**, so state built from the events would stay "busy" after them.
- **Not busy-shaped:** `IModelDoc2.IsEditingSelf` read true in every state (a part; in-context
  editing in an assembly was not tried). The selection count read 0, 1 or 2 as expected (6.0 ms
  median).
- **For the stamp-diff fallback:** entering a sketch added a feature (35 → 36) without moving the
  update stamp (138). An Extrude preview moved neither.

## Decision

**Preferred outcome, with one more signal:** §8.4's precheck can detect everything SPEC/00 named, and
Measure-like tool windows and modal dialogs too, through the window list. What it cannot see, or
what starts after it, falls back to the input hold-off during act (spike 6) or, in that spike's
fallback, the stamp-and-snapshot diff.

`DESIGN.md` edits made (2026-11-19):
- **§8.4** (User-busy precheck): the combined rule, its cost, the routes not used and why, the act
  order, what falls back to the hold-off or the stamp diff, hidden reads during a user command with
  the full Measure observation, and the feature-count note for the stamp fallback.
- **§7.1, §7.3, §7.4, §10.5**: a modal the user opened is not a held call (P4-6), and the 2 s
  test cannot tell a long call from a held one.
- **§10.5**: `user_busy` names a dialog or a tool window too, and says what it saw.
- **§12.3** (Act, document profile): hold-off → precheck → snapshot → code (P4-4), and the
  stamp-diff branch. **§12.7**: the `user_busy` outcome.
- **§19**: spike 4's status, the re-run (P4-7, before Phase D is specced), and a Phase E2
  acceptance line; **§20** question 3.

**Decided by the coordinator (2026-11-19):**
- **P4-1. The precheck's rule: adopted, except the owned-window test (clause 1b), which stays
  proposed until P4-8 narrows it.** Reason: each signal is the only one that sees one of the
  states (a sketch with no tool, Measure, a modal), and together they cost about 10 ms with nothing
  blocked. The user is busy if any of these holds, checked in this order:
  1. *Win32, no COM call:* (a) the SolidWorks frame is disabled (a modal dialog); or (b), proposed,
     a visible top-level window of the SolidWorks process, owned by the frame, has a non-empty title
     (Measure; Options). Tooltips and shadows have no title: the measure-disturb listing had a
     `tooltips_class32` owned by the frame and an unowned `SysShadow`, and an unowned
     `swBalloonTip` appeared in two states. The test is "owned and titled", not a list of
     localised titles. Cost: about 2 ms at most (0.8 ms median, 2.06 ms max).
  2. `GetRunningCommandInfo` returns a command id other than -3 (`swCommands_NoCommand`). The
     reply names the command (from `swCommands_e` in `SolidWorks.Interop.swcommands`, the same
     values in the 2024 and 2026 interop) and the PropertyManager title.
  3. The active document's `GetActiveSketch2()` is not null (in a sketch with no tool running,
     only this route sees it). Every pointer is released at once.

  Cost on 2026: about 8 ms median, 18 ms max for the COM part. **Not used:** `CommandInProgress`,
  `IsEditingSelf`, `SketchManager.ActiveSketch` (same answer as `GetActiveSketch2`, at seven
  times the cost), the PropertyManager page routes (they agree with the command info), and the
  window title text (localised; "Sketch9 of …" is a hint, not a rule).
- **P4-2. A selection alone is not busy: adopted.** Reason: a face stays selected after a click or
  after Measure, so blocking on it would stop the agent for nothing; picking happens inside a
  command, a PropertyManager or Measure, which the rule catches. §8.4's "never clear the selection
  while the user is picking" stays.
- **P4-3. Command events are not used for the precheck: adopted.** Reason: Line and Circle sent no
  close event, so state built on the events would stay busy for good, and polling is cheap. The
  events stay available as a monitor hint later (§13.2).
- **P4-4. In act: hold-off → precheck → snapshot → code: adopted.** Reason: with the hold-off on
  first, the user cannot start a command between the check and the code. The hold-off goes on,
  the precheck runs again in the same STA work item, and only then the full snapshot and the code.
  If the user is busy, the hold-off is released and the change ends `user_busy` with nothing
  touched in SolidWorks (the backup already taken stays, as after any failed act). If spike 6
  takes the stamp-diff fallback, the precheck runs again at the start of act, then the snapshot and
  the code, and a command started after it is reported as "changed during the job".
- **P4-6. A user's modal dialog is `user_busy`, not `sw_modal_dialog`: adopted.** Reason: the
  user's Options dialog held none of the worker's reads, so reporting it as a dialog holding
  SolidWorks would be a false alarm. Tools > Options matches everything §7.3's watchdog looks for (a
  modal owned by the frame, the frame disabled), so `ModalDialog`, the tray notification and
  `sw_modal_dialog` come only when a job's call is held, by §7.3's existing test: in one COM call
  for at least 2 s. That test cannot tell a call that is merely long from a held one: a read that
  runs 2 s or more while the user has Options open is reported as held by the user's dialog, and
  its deadline is suspended until the dialog closes. Recovery (§7.4) still holds replay for any
  dialog, the user's included.

**Still proposed / open:**
- **P4-5. Hidden reads of closed files (§8.3) are not gated by the precheck: proposed, until
  P4-7(a).** During the Line tool and the Extrude PropertyManager, a hidden open changed nothing
  that any route reads. During Measure, the Measure window's title lost its document name
  (`"Measure - part.SLDPRT"` → `"Measure"`). About 13 s later Measure ended (`Exit_Measure`),
  and in between the user got a "cannot move the feature to itself" message, which they think they
  caused. They gave an empty answer to "did anything change", and were not looking at SolidWorks.
  If P4-7(a) shows nothing the user would mind, reads stay ungated: a Measure window can stay open
  for an hour, and reads are never gated (§10.3).
- **P4-7. A short re-run (needs the user, looking at SolidWorks this time)**, before Phase D is
  specced (Phase D needs spike 4, §19):
  - (a) Measure with a result showing, then a hidden open: is the result cleared, and does Measure
    still measure? Done twice, with the user's eyes on SolidWorks.
  - (b) An Extrude started from a closed sketch (all three Extrudes in the run were started from inside a sketch, so
    whether `GetActiveSketch2` reads non-null during a plain Extrude is not known; the command id
    covers it either way).
  - (c) Which signal sees Mass Properties, a dimension's Modify box, an in-place rename in the
    FeatureManager tree and a context menu; and what the window list shows for a floating
    PropertyManager, a floating Task Pane, floating toolbars, a floating CommandManager and an
    undocked FeatureManager (title, class, owner), so P4-8 can tell them from Measure.
  - (d) An assembly with a component edited in context (`IsEditingSelf` false?), and a drawing.
  - (e) Whether the polls make a rubber-band line vanish (below): the polls start after a
    countdown, with the mouse kept over the graphics view.
- **P4-8. Narrow P4-1's owned-window test after P4-7(c): open.** As written, "owned by the frame
  and titled" would also match a floating PropertyManager, Task Pane, toolbar, CommandManager or
  undocked FeatureManager, and a user who works with such a layout would be blocked for good. That
  is not acceptable. The test is narrowed (by class, style or a known set, from P4-7(c)'s listing)
  so that those never count, and clause 1b stays proposed until then.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Design Premium for Students, Academic Use Only), 2024
  interop; `swCommands_e` names read from `SolidWorks.Interop.swcommands` 32.5.0.48 (2024) and
  34.0.0.5070 (2026), identical for every id quoted. The spike started its own SolidWorks
  minimised, built fresh fixtures, restarted it fresh for the user's steps, opened `part.SLDPRT`
  visible, and closed it and exited at the end (`run.solidWorksLeftRunning: []`). No user file or
  session was touched.
- **2026-11-19** (local 00:10–00:29; UTC 05:10–05:29). **The user did every manual step** in the
  spike's own SolidWorks, with the coordinator relaying the instructions. The user's reports are the
  `user.stepDone` `report` and `user.answer` `answer` fields.
- Run: `C:\SwAgentSpikes\runs\20261119-001040-spike04\` (`spike04.jsonl`,
  `spike04-summary.json`), `outcome: completed`, `eventsSubscribed: true`, `eventsReceived: 31`.
  Spike code: `spikes/Spike04.UserBusy`. Each state: 10 polls of every route, 500 ms apart, each
  call timed, the message filter's retry window at zero. Then the hidden open of `part-b` with the
  user mid-command (sketch tool, Extrude, Measure), with every route read just before and just
  after, inside the same work item.
- **How the states were really entered** (the user's reports): the Extrude was started **from
  inside the sketch** ("i clicked extrude while still in the sketch"). After Cancel the user was
  still in the sketch, so the first **Measure** and **Options** states also had `Sketch9` active.
  The disturb runs entered from scratch. The disturbed Extrude was again started inside a fresh
  sketch (`Sketch11`). The disturbed Measure had **no** active sketch, which gives a clean reading
  of Measure alone.
- **The rubber-band line:** after the user started the line and pressed Enter in the terminal, they
  reported "i see the line disappear when i presssed enter here", and that it was drawn again,
  still following the mouse, once the mouse was back over SolidWorks. All 10 polls read the Line
  command (43) throughout, so the command was not cancelled. Whether the polls or the mouse leaving
  the view hid the line is not known (P4-7 e). To press Esc they had to click into SolidWorks
  first, which placed the line.

Per state (`spike04-summary.json`; each value was the same in all 10 polls; `frameTitle` is the
frame's title after "Academic Use Only - "; fields renamed, values unchanged):

```json
{"label":"untouched","polls":10,"blocked":false,"pollMsMedian":39.4,"frameEnabled":true,"runningCommand":{"commandId":-3,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":false,"sketchManagerActiveSketch":false,"pmPage":"","pmTabShowing":false,"selected":0,"stamp":138,"features":35,"ownedWindows":[],"frameTitle":"[part.SLDPRT]"}
{"label":"idle","polls":10,"blocked":false,"pollMsMedian":54.5,"frameEnabled":true,"runningCommand":{"commandId":-3,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":false,"sketchManagerActiveSketch":false,"pmPage":"","pmTabShowing":false,"selected":0,"stamp":138,"features":35,"ownedWindows":[],"frameTitle":"[part.SLDPRT]"}
{"label":"selection","polls":10,"blocked":false,"pollMsMedian":60.1,"frameEnabled":true,"runningCommand":{"commandId":-3,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":false,"sketchManagerActiveSketch":false,"pmPage":"","pmTabShowing":false,"selected":1,"stamp":138,"features":35,"ownedWindows":[],"frameTitle":"[part.SLDPRT]"}
{"label":"sketch","polls":10,"blocked":false,"pollMsMedian":60.7,"frameEnabled":true,"runningCommand":{"commandId":-3,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"","pmTabShowing":false,"selected":1,"stamp":138,"features":36,"ownedWindows":[],"frameTitle":"[Sketch9 of part.SLDPRT]"}
{"label":"sketchTool","polls":10,"blocked":false,"pollMsMedian":60.2,"frameEnabled":true,"runningCommand":{"commandId":43,"pmTitle":"Line Properties","isUiActive":true},"commandInProgress":false,"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"uiLinePropDlg_c","pmTabShowing":true,"selected":0,"stamp":138,"features":36,"ownedWindows":[],"frameTitle":"[Sketch9 of part.SLDPRT]"}
{"label":"extrude","polls":10,"blocked":false,"pollMsMedian":30.6,"frameEnabled":true,"runningCommand":{"commandId":8,"pmTitle":"Boss-Extrude","isUiActive":true},"commandInProgress":false,"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"uiDveEndSpecDlg_c","pmTabShowing":true,"selected":1,"stamp":138,"features":36,"ownedWindows":[],"frameTitle":"[Sketch9 of part.SLDPRT *]"}
{"label":"measure","polls":10,"blocked":false,"pollMsMedian":49,"frameEnabled":true,"runningCommand":{"commandId":-3,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"","pmTabShowing":false,"selected":2,"stamp":138,"features":36,"ownedWindows":["Measure - part.SLDPRT (Afx:…)"],"frameTitle":"[Sketch9 of part.SLDPRT *]"}
{"label":"options","polls":10,"blocked":false,"pollMsMedian":15.5,"frameEnabled":false,"runningCommand":{"commandId":342,"pmTitle":null,"isUiActive":false},"commandInProgress":false,"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"","pmTabShowing":false,"selected":2,"stamp":138,"features":36,"ownedWindows":["System Options - General (#32770)"],"frameTitle":"[Sketch9 of part.SLDPRT *]"}
```

Per route over all 80 polls, ms (median / 90th percentile / max): `GetRunningCommandInfo`
0.48 / 1.44 / 3.24; `CommandInProgress` 1.57 / 4.51 / 7.50; `ActiveDoc` (with `GetTitle`)
5.75 / 9.79 / 17.04; `SketchManager.ActiveSketch` 5.39 / 7.75 / 13.94; `GetActiveSketch2`
0.71 / 2.93 / 6.88; `GetActivePropertyManagerPage` 3.57 / 6.03 / 9.39; `IsEditingSelf`
1.28 / 2.79 / 4.21; `GetSelectedObjectCount2` 6.01 / 9.71 / 22.67; PropertyManager tab indices
5.55 / 8.55 / 12.49; `GetUpdateStamp` + `GetFeatureCount` 2.54 / 5.34 / 7.65. No route
returned an error.

Hidden open mid-command (`disturb` events; `before` and `after` identical except where shown):

```json
{"state":"sketchTool","before":{"commandId":43,"pmTitle":"Line Properties","activeSketch2":true,"pmPage":"uiLinePropDlg_c","activeDoc":"part.SLDPRT","stamp":139,"features":36},"openMs":123.6,"open":{"seconds":0.0509,"readOnly":true,"visible":false},"quit":{"ms":4.98,"stillOpen":false},"after":"identical","foregroundBefore":"SW-Agent spike 4 - type your answers here","foregroundAfter":"SW-Agent spike 4 - type your answers here","frame":"[Sketch10 of part.SLDPRT *] before and after"}
{"state":"extrude","before":{"commandId":8,"pmTitle":"Boss-Extrude","activeSketch2":true,"pmPage":"uiDveEndSpecDlg_c","selected":1,"stamp":142,"features":38},"openMs":80.5,"open":{"seconds":0.0524,"readOnly":true,"visible":false},"quit":{"ms":9.38,"stillOpen":false},"after":"identical","frame":"[Sketch11 of part.SLDPRT *] before and after"}
{"state":"measure","before":{"commandId":-3,"activeSketch2":false,"pmPage":"","selected":1,"stamp":145,"features":39},"openMs":115.7,"open":{"seconds":0.0425,"readOnly":true,"visible":false},"quit":{"ms":8.50,"stillOpen":false},"after":"identical","windowsBefore":[{"title":"Measure - part.SLDPRT","owner":54481154},{"className":"tooltips_class32","title":"","owner":54481154},{"className":"SysShadow","title":"","owner":0}],"windowsAfter":[{"title":"Measure","owner":54481154},{"className":"tooltips_class32","title":"","owner":54481154},{"className":"SysShadow","title":"","owner":0}]}
```

The user's answers (`user.answer`, `user.stepDone`):

```json
{"what":"sketchTool-disturb-what-changed","answer":"i mean i dont think so but i was tabbed into this terminal with sw open on my other window, i notice nothing different on that other window but i was not actively using sw or tabbed into it"}
{"what":"sketchTool-disturb-carry-on","report":"everything seems to work fine still"}
{"what":"extrude-disturb-what-changed","answer":"nothing changed in solidworks i dont think but i was tabbed into here again"}
{"what":"extrude-disturb-carry-on","report":"everything seems to be working fine and normally"}
{"what":"measure-disturb-what-changed","answer":""}
{"what":"measure-disturb-carry-on","report":"i got a random cannot move the feature to itself, im not sure hwo that did it but to be honest im not even sure if it was caused by you, good chance i just accidentally clicked something that caused it"}
```

Command events, **a partial excerpt: 14 of the 31** (`event.*`, UTC; `state` is the step the user was in;
names from `swCommands_e`). Not shown, among others: Circle's and Escape's events, Delete (16,
open and close -3 at 05:19:01/08, `extrude:entering`), and, during the Line step's carry-on, an
Extrude (open 05:24:41, close `PmOK` 05:24:54, with the Sketch's close `PmOK` 05:24:54) and a Measure
(open 05:24:55, close `Exit_Measure` 05:25:23):

```json
{"t":"05:15:32.160","ev":"open","command":"45 Sketch","state":"sketch:entering"}
{"t":"05:15:32.197","ev":"close","command":"45 Sketch","reason":"-3 NoCommand"}
{"t":"05:15:34.744","ev":"open","command":"46 Circle"}
{"t":"05:16:29.550","ev":"open","command":"43 Line","state":"sketchTool:entering"}
{"t":"05:19:18.488","ev":"open","command":"8 ExtrudedBossBase","state":"extrude:entering"}
{"t":"05:20:26.417","ev":"close","command":"8 ExtrudedBossBase","reason":"-1 PmCancel","state":"extrude:leaving"}
{"t":"05:21:08.908","ev":"open","command":"92 Measure","state":"measure:entering"}
{"t":"05:21:42.071","ev":"close","command":"92 Measure","reason":"2961 Exit_Measure","state":"measure:leaving"}
{"t":"05:22:12.421","ev":"open","command":"342 Options","state":"options:entering"}
{"t":"05:22:39.006","ev":"close","command":"342 Options","reason":"-3 NoCommand","state":"options:leaving"}
{"t":"05:23:19.659","ev":"close","command":"45 Sketch","reason":"-1 PmCancel","state":"sketchTool:disturb-entering"}
{"t":"05:26:59.804","ev":"close","command":"8 ExtrudedBossBase","reason":"-2 PmOK","state":"extrude:disturb-carry-on"}
{"t":"05:26:59.895","ev":"close","command":"45 Sketch","reason":"-2 PmOK","state":"extrude:disturb-carry-on"}
{"t":"05:28:31.967","ev":"close","command":"92 Measure","reason":"2961 Exit_Measure","state":"measure:disturb-carry-on"}
```

No close event ever came for Line (opened at 05:16:29 and 05:23:24) or Circle (05:15:34, 05:26:06).

## Surprises (for SW-Macro-Database gotchas)

1. **`GetRunningCommandInfo` returns -3 (`swCommands_NoCommand`) while Measure is open** and while
   the user is in a sketch with no tool. Measure shows only as a frame-owned window titled
   `"Measure - <document>"`; a sketch shows only through `GetActiveSketch2`.
2. **`ISldWorks.CommandInProgress` says nothing about the user**: false in a sketch tool, a
   PropertyManager, Measure and a modal dialog alike.
3. **A user-opened modal (Tools > Options) disables the frame but does not block out-of-process
   calls**: reads were answered at full speed. A disabled frame is not proof that the client's calls
   are held.
4. **`CommandCloseNotify` does not fire for every command**: Line and Circle sent an open and no
   close. The close `reason` is a `swCommands_e` value: `PmOK` (-2), `PmCancel` (-1),
   `NoCommand` (-3), or the closing command (`Exit_Measure`, 2961). Entering a sketch sends Sketch's
   open and close at once; leaving it sends another close.
5. **A hidden open and `QuitDoc` of another part while Measure is open drops the document name from
   the Measure window's title** (`"Measure - part.SLDPRT"` → `"Measure"`).
6. **Entering a sketch adds a feature without moving the update stamp** (35 → 36 features, stamp 138).
7. **`GetActivePropertyManagerPage` returns the page's internal dialog name** (`"uiDveEndSpecDlg_c"`
   for Extrude, `"uiLinePropDlg_c"` for Line), not its title. `GetRunningCommandInfo` gives the
   title.
