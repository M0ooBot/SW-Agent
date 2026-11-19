# Spike 4 — User-busy detection

**Status: finished.** P4-7 is done: the re-run (a), (b), (c), (e) and, in a second run the same
night, (d) (2026-11-19, the user doing every step). From (a)–(c) the coordinator **adopted P4-5
(revised) and P4-8**, with a check of a floating layout before the team release (none was
recorded). (d) found one state the adopted rule missed and one false alarm; the coordinator
**adopted P4-9 and P4-10** for them the same night. Still open: the floating-layout check, and a
drawing view's sketch edited with no tool running (untried, P4-10). First run 2026-11-19; the coordinator adopted P4-1 (except its owned-window
test), P4-2, P4-3, P4-4 and P4-6 the same day.

Both questions are answered on SolidWorks 2026. Every state the user put SolidWorks in is visible
to a cheap out-of-process check, but no single route sees them all: `GetRunningCommandInfo` sees a
running tool, a PropertyManager command and a modal command; only the active-sketch route sees a sketch
with no tool running; and only the Win32 window list sees **Measure** among the polled routes: it runs as
a tool window, and although it has a command id (92, `swCommands_Measure`, whose open event
arrived), `GetRunningCommandInfo` reports -3 while it is open. A hidden open while the user was mid-command changed nothing any route reads for
a sketch tool or the Extrude PropertyManager. During **Measure** it changed one thing: the Measure
window lost its document name from its title. The re-run, with the user watching SolidWorks, showed
what that costs: the result stayed on screen, but Measure no longer measured the next face, twice
(no control run). The sketch tool and the Extrude were undisturbed again.

## Answers

| Question | Answer |
|---|---|
| Can an active sketch be detected cheaply out of process (`SketchManager.ActiveSketch`)? | **Yes.** `ISketchManager.ActiveSketch` and `IModelDoc2.GetActiveSketch2` were non-null in every poll taken inside a sketch (with no tool, with the Line tool, during an Extrude started from inside the sketch, and while Measure and Tools > Options were open with the sketch still active), and null in every poll outside one (untouched, idle, selection), and in the reads just before and after the hidden open during the second Measure, which was opened outside a sketch and never polled. The two routes agreed in all 80 polls and 6 before/after reads. `GetActiveSketch2` is the cheap one: **0.7 ms median, 6.9 ms max**, after `ActiveDoc` (5.8 ms median with `GetTitle`). `SketchManager.ActiveSketch` needs two calls (5.4 ms median). |
| Can a running command be detected (`ISldWorks.GetRunningCommandInfo`)? | **Partly.** It returned the command for the Line tool mid-line (**43**, `swCommands_Line`, PropertyManager title `"Line Properties"`, UI active), the Extrude PropertyManager (**8**, `swCommands_ExtrudedBossBase`, `"Boss-Extrude"`, UI active) and Tools > Options (**342**, `swCommands_Options`, no title, UI not active). It returned **-3** (`swCommands_NoCommand`) for idle, a selection, a sketch with no tool running, and **Measure** (both times). **0.48 ms median, 3.2 ms max**, the cheapest route. `ISldWorks.CommandInProgress` read **false in every state**: it is the API's own flag, not the user's. |
| Can an open PropertyManager page be detected? | **Yes, three ways that always agreed.** The page title in `GetRunningCommandInfo` (above). `IModelDocExtension.GetActivePropertyManagerPage` returned an internal page name (`"uiLinePropDlg_c"` for Line, `"uiDveEndSpecDlg_c"` for Extrude), and `""` otherwise (3.6 ms median). `IModelViewManager.ActiveFeatureManagerTabIndex` equalled `GetPropertyManagerTabIndex()` exactly in those two states (5.6 ms median). The command info already carries the page title, so the other two add nothing. |
| ... cheaply? | **Yes.** No call was refused or blocked in any state, including with the Options modal up and the frame disabled. The message filter logged no `RetryRejectedCall` and no `MessagePending`, with its retry window at zero. A full poll of all ten routes took **52.5 ms median, 87 ms max** (14–87 ms over 80 polls). The three COM routes the precheck needs (`GetRunningCommandInfo`, `ActiveDoc`, `GetActiveSketch2`) sum to **7.9 ms median, 18 ms max**. The Win32 window read (frame enabled, the process's visible top-level windows, foreground) took **0.8 ms median, 2.1 ms max**, with no COM call. |
| Does a hidden open during a user command disturb it? | **No for the Line tool and the Extrude PropertyManager. Yes for Measure** (the re-run below: Measure stopped measuring the next face, both times). First run: The product's open-use-close of `part-b` (all types hidden, `OpenDoc6` silent and read-only, visibility restored, read, `QuitDoc`, in one STA work item: **80–124 ms**, `OpenDoc6` itself 42–52 ms, `QuitDoc` 5–9 ms) left every route reading the same before and after, in all three states: command id and page, active sketch, active document, selection count, update stamp and feature count. The frame stayed enabled with the same title, and the foreground window (the user's terminal) did not change. The user carried on with the Extrude normally. The Line step was not a clean single-command check: in its carry-on step the user followed all three carry-on instructions (the events show an Extrude 05:24:41 → `PmOK` 05:24:54 and a Measure 05:24:55–05:25:23; "i accidentally pressed okay earlier two tests ago"), and reported "everything seems to work fine still". **During Measure, the Measure window's title changed from `"Measure - part.SLDPRT"` to `"Measure"`** across the hidden open; nothing else read changed. Afterwards the user got a "cannot move the feature to itself" message, which they think they probably caused themselves. Measure ended (`Exit_Measure`) about 13 s after the hidden open (10 s into that step); whether the user closed it is not recorded. **Caveat:** the user watched from the terminal, with SolidWorks on another monitor, and not looking at it directly ("i was not actively using sw or tabbed into it"). For Measure they gave an empty answer. So "the user saw nothing change" is weak evidence; the before/after reads are the strong evidence. |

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
- **Not busy-shaped (first run):** `IModelDoc2.IsEditingSelf` read true in every state (a part; in-context
  editing in an assembly was not tried; P4-7(d) later found it false exactly then, P4-9). The
  selection count read 0, 1 or 2 as expected (6.0 ms median).
- **For the stamp-diff fallback:** entering a sketch added a feature (35 → 36) without moving the
  update stamp (138). An Extrude preview moved neither.

## Re-run P4-7 (2026-11-19)

Run `C:\SwAgentSpikes\runs\20261119-020514-spike04\` (`spike04.jsonl`, `spike04-summary.json`),
local 02:05–02:47 (UTC 07:05–07:47), `outcome: completed`. Options: `--preset p47 --states
extrudeClosed,massProps,modify,rename,contextMenu,floatTaskPane,floatToolbar,floatCommandManager,lineWatch`,
so the preset's hidden opens (Line tool, Extrude, Measure twice, each 5 s after Enter, with a beep)
and its polled states without `floatPm` and `undockFm`. The coordinator dropped those two: their
instructions were unverified guesses, and the coordinator believes the FeatureManager cannot float.
**The user did every step**, the coordinator relaying them in plain terms; the user's reports are
the `user.stepDone` `report` and `user.answer` `answer` fields. SolidWorks 2026 (34.0.0), restarted
fresh for the user (PID 70240), closed at the end (`run.solidWorksLeftRunning: []`). 100 polls,
none blocked, no route error, the frame enabled in all; 28 command events.

### (a) A hidden open while Measure shows a result

Done twice (`measure`, `measure#2`), each time in a freshly opened Measure window with a result
showing, and **SolidWorks the foreground window** just before and just after the open (read inside
the work item), the user watching it.

- **The result stayed, the window stayed:** "still shows"; "number still shows". Nothing came to the
  front, the frame stayed enabled, and every COM route read the same before and after (command -3,
  no sketch, no page, selection 2 and 1, stamp 143, features 37). To "did anything change": "seems
  to work fine"; "nothing changed".
- **The title lost the document name, both times** (`"Measure - part.SLDPRT"` → `"Measure"`, the same
  window handle), as in the first run. **The user cannot see that title text:** asked whether the
  title still names the part, they said no, that a Measure they reopened did not either ("i tried
  measure again the title never says measure - part.sldprt"), and "i dont think it even says that
  normally". Yet the spike read `"Measure - part.SLDPRT"` on the second, fresh Measure window just
  before its open. The Win32 title is not what the window shows.
- **Measure stopped measuring, both times.** Told to click another face and see its result: "no the
  meausre kinda got reset when i clicked on another face i just selected it", and the second time
  "same thing happened i just selected the face and it did not show a measusre". Both Measures then
  closed normally (`Exit_Measure`). Between the two, the user reopened Measure (open 07:45:15, closed
  07:45:18); whether that one measured is not recorded.
- **No control:** the run has no Measure in which the user clicked a second face without a hidden
  open, so the open is not proven to be the cause. Two of two, with the title change at the moment
  of the open (Measure losing its document), make it the likely cause. In the first run the disturbed
  Measure ended (`Exit_Measure`) inside its carry-on step, with a "cannot move the feature to itself"
  message the user thought they caused; that fits the same failure, but was not observed as such.
  Which step breaks Measure (`OpenDoc6`, the visibility toggles or `QuitDoc`) this run cannot separate.
- **The Line tool and the Extrude PropertyManager, now watched:** "no nothing changed", then "yes the
  line went through perfectly fine"; "nothing disappeared seems to be working perfectly fine", then
  OK "seems to have worked fine". Every route read the same before and after in both; the foreground
  stayed SolidWorks. Open-read-close took 50–69 ms (`OpenDoc6` 34–48 ms, `QuitDoc` 2.4–13.4 ms).

So a hidden open does not disturb a sketch tool or a PropertyManager command, and **does disturb
Measure**: the user's next pick in it no longer measures. P4-5 below was revised on that, and adopted.

### (b) An Extrude started from a closed sketch

`extrudeClosed`: the user drew a circle, left the sketch (Sketch close `PmOK` 07:12:19), selected the
sketch and started Extrude (open 8 at 07:12:24). In all 10 polls: command **8** `"Boss-Extrude"`, UI
active, page `uiDveEndSpecDlg_c`, and **`GetActiveSketch2` false** (frame title `[part.SLDPRT *]`).
The Extrude of the hidden-open test was also started from a closed sketch (no Sketch open in its
entering step; `GetActiveSketch2` false before and after). So a plain Extrude shows only in the
command id, which clause 2 already uses. (After its OK, a Sketch close `PmOK` followed at once, as
in the first run, although no sketch was being edited.)

### (c) Which signal sees which state

Each value was the same in all 10 polls unless noted. Style bits: `WS_POPUP` 0x80000000, `WS_CAPTION`
0x00C00000, `WS_SYSMENU` 0x00080000, `WS_THICKFRAME` 0x00040000; ex-style `WS_EX_TOOLWINDOW` 0x80,
`WS_EX_TOPMOST` 0x08, `WS_EX_CONTEXTHELP` 0x400. "GUI thread" is `GetGUIThreadInfo` of the frame's
thread, read with no call into SolidWorks.

| State | Command info, sketch | Window list | GUI thread | The user |
|---|---|---|---|---|
| **Mass Properties** | -3 (`swCommands_MassProperties`, 343, opened, then closed with -3 about 0.2 s later, as the window appeared); no sketch | `#32770` `"Mass Properties"`, **owned by the frame**, 489×752, style 0x94CE0044 (popup, caption, system menu, sizing border), ex 0x00010104; frame enabled (modeless) | nothing | "i see the window pop up" |
| **Modify box** (a dimension) | -3, no event; no sketch | `#32770` `"Modify"`, **owned by the frame**, 212×135, style 0x94C40044 (popup, caption, sizing border, no system menu), ex 0x00010180 (tool window) | nothing (the terminal was in front in all 10 polls) | "the modify box opened and stayed open" |
| **In-place rename** (F2 in the tree) | -3; no sketch | nothing new | **focus and caret on an `Edit` control** titled `"Boss-Extrude2"` (the feature's name), flags 0x1 (caret blinking); SolidWorks in front | "yes it staied an edit box"; it was gone once the user had been to the terminal |
| **Context menu** (right-click a face) | -3; no sketch | **unowned** `Afx:0000000140000000:20803` titled `"swPopup"`, 236×625, style 0x94000000 (popup), ex 0x00000088 (topmost, tool window), with an unowned `SysShadow` | **mouse capture held by the `swPopup` window**; flags 0x0 and no menu owner: it is not a Win32 menu (`GUI_INMENUMODE`, `GUI_POPUPMENUMODE` not set) | "yes the right click menu stayed open while it polled"; it closed when the user went to the terminal |
| **Measure** (the hidden-open listings; the class is the same in the first run, which did not log styles) | -3; no sketch | `Afx:0000000140000000:8:0000000000010003:0000000000000000:0000000000000000` (the same class in both runs), **owned by the frame**, 412×75, style 0x14C80000 (caption, system menu; **not** a popup), ex 0x00000500 (window edge, context help; **not** a tool window) | nothing | |
| **Tools > Options** (first run) | 342 | `#32770` `"System Options - General"`, owned by the frame; **frame disabled** | not read in the first run | |
| **Floating Task Pane** | -3 | **not recorded:** in all 10 polls (07:21:13–18, four of them with SolidWorks in front) only the frame and the hidden `Internet Explorer_Hidden` window, as in every listing after it | nothing | report on entering empty; on leaving "skip this one i have nodidea how to run it" |
| Floating toolbar, floating CommandManager | **not run** | the polls saw the default layout, nothing new | nothing | "skip" to each step: the user never uses these, and never floats panels (relayed by the coordinator) |
| Floating PropertyManager, undocked FeatureManager | **not run** (dropped by the coordinator) | | | |

The Task Pane step does not show a floating window. Either the pane was not floating while the
spike polled, or a floating Task Pane is not a visible top-level window of the process, which is
unlikely for a window outside the frame. **No floating layout was recorded in either run.**

No false positive in the run: the capture and an `Edit` focus appeared only in the context-menu and
rename states. With the terminal in front the GUI thread reports no focus at all, so those two are
seen only while SolidWorks is in front; both closed as soon as the user left SolidWorks. The Modify
box and Mass Properties stayed open behind the terminal. The Win32 read, styles and GUI thread
included, took **0.88 ms median, 1.62 ms max** over the 100 polls. The three COM routes of the rule
summed to 7.3 ms median, 17.8 ms max (first run: 7.9 and 18).

From the table: **only the window list sees Mass Properties and the Modify box** (both `#32770`
dialogs owned by the frame), **only the GUI thread sees a rename** (an `Edit` focus with a caret)
**and a context menu** (the capture; its window is unowned, so P4-1's "owned and titled" test would
miss it). P4-8 below (adopted) follows from this.

### (d) An assembly with a component edited in context, and a drawing

Run `C:\SwAgentSpikes\runs\20261119-033751-spike04\` (`spike04.jsonl`, `spike04-summary.json`),
local 03:37–03:50 (UTC 08:37–08:50), `--preset p47d`, `outcome: completed`. The spike built its
fixtures, restarted SolidWorks fresh (PID 73956), opened `assembly.SLDASM` visible for the
assembly states and then `assembly.SLDDRW` (announced) for the drawing states, and closed it at the
end (`run.solidWorksLeftRunning: []`). The user did every step, the coordinator relaying them. 70
polls (10 untouched, 10 per state), none blocked, no route error, the frame enabled in all, and no
window of the process other than the frame and `Internet Explorer_Hidden` in any state; no mouse
capture, menu or caret in any poll. 11 command events. Polls in an assembly also read
`IAssemblyDoc.GetEditTargetComponent` (the component's `Name2`), in a drawing
`IDrawingDoc.ActiveDrawingView` (the view's name).

| State | Command info | `GetActiveSketch2` | `IsEditingSelf` | Edit target / active view | P4-1 as adopted (1a–1c, 2, 3) | The user |
|---|---|---|---|---|---|---|
| **asmIdle** | -3 | null | true | `"assembly"` | not busy: right | "i saw nothing like nothing happened" |
| **asmEditPart** (Edit Component on `part-1`) | **-3** | null | **false** | **`"part-1"`** | **not busy: missed** | "the other parts are not transparent, but part is blue on the left tree and i am indeed editing just part" |
| **asmMate** | **90** `swCommands_Mate`, `"Mate"`, UI active; page `uiStandardMateDvePage_c` | null | true | `"assembly"` | busy (clause 2): right | "i see the mate page pop up" |
| **drwIdle** | -3 | **non-null** | true | null | **busy (clause 3): a false alarm** | "nothing not normal, i just see the drawing open" |
| **drwSketch** (Line on the sheet, timed) | **43** `"Line Properties"`, UI active; page `uiLinePropDlg_c` | non-null | true | null | busy (clause 2; 3 too): right | "yes half drawn line stayed and did not flicker" |
| **drwDimension** (Smart Dimension, no click) | **1516** `swCommands_Insert_Dim`, `"Dimension"`, UI active; page `uiPowerAssistDveDlg_c` | non-null | true | null | busy (clause 2; 3 too): right | "i am in smart dimensions page, nothing out of the ordinary" |

Every value was the same in all 10 polls of its state. The selection count read 0 throughout; the
stamp and feature count did not move within a state (assembly 110 / 20, drawing 103 / 7).

- **Editing a component in context is not seen by P4-1.** The command id is -3 (Edit Part, 965,
  sent its open and its close -3 within 0.08 s on entering; Edit Component, 119, the same on
  leaving), the assembly's `GetActiveSketch2` is null, and no window, capture or focus shows it.
  Two routes do: **`IsEditingSelf` read false** in all 10 polls, and true in every other state of
  all three runs (240 polls in parts, assemblies and drawings); and **`GetEditTargetComponent`**
  named the component (`"part-1"`, against `"assembly"`, the top level, otherwise). The frame title
  also changed (`[part -in- assembly.SLDASM]`), a localised hint, not a rule. `ActiveDoc` stayed the
  assembly. `IsEditingSelf` costs 1.3 ms median, 3.4 ms at most here (medians 1.28, 1.74 and
  1.30 ms in the three runs, at most 7.6 ms); `GetEditTargetComponent` 2.7 ms median, 4.5 ms at
  most. The user's report confirms the mode: the part turned blue in the tree. The rest of the assembly did
  not go see-through, as the instruction expected; that depends on a SolidWorks setting.
- **In a drawing, `GetActiveSketch2` is non-null even when the user is idle**: in all 10
  `drwIdle` polls (nothing selected, no command, terminal in front), as in the two drawing commands.
  So clause 3 as adopted reads every open drawing as busy, and every change with a drawing active
  would end `user_busy`. In a drawing, the sketch tools themselves are commands (Line 43, the
  dimension 1516), which clause 2 already sees. `ActiveDrawingView` read null in all 30 drawing
  polls (no view was activated), so it tells nothing here. Not tried: a drawing view activated or
  its sketch edited.
- **Smart Dimension runs under another id than the one it opens with:** the open event named
  `swCommands_SmartDimension` (38), `GetRunningCommandInfo` read 1516 (`swCommands_Insert_Dim`) with
  the title `"Dimension"`, and the close came for 1516 (`PmCancel`). Clause 2 does not care which.
- **The drawing's Line:** the user had no Sketch tab in the drawing and used Tools > Sketch Entities
  > Line (relayed by the coordinator; their report: "im about to start through tools --> sketch
  entities --> line"). A first Line (open 08:47:53) sent a close (`PmCancel`, 08:48:14) before the
  user pressed Enter; the second (08:48:40) sent none, as Line never did in the part. During the
  polls SolidWorks was in front, the line stayed, with no flicker, as in the part (P4-7(e)).
- **The Mate PropertyManager** is clause 2's like any other: command 90, the page title `"Mate"`.

So P4-1 as adopted misses one state (a component edited in context) and raises one false alarm
(any idle drawing). P4-9 and P4-10 below (adopted) fix them.

### (e) Do the polls hide a rubber-band line?

**No.** `lineWatch`: SolidWorks in front in all 10 polls, the Line command (43) running in all 10, the
mouse over the view: "it stayed no flicker", and the line was dropped normally afterwards. In the
first run the line vanished when the user pressed Enter in the terminal, which was then in front, so
SolidWorks hid it when the mouse or the focus left, not the polls. A half-drawn line holds no mouse
capture (capture null in all 10 polls), so clause 1c below does not fire on it; the command id does.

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

`DESIGN.md` edits made after the re-run (2026-11-19): **§8.4** (clause 1 as P4-8 adopted it, what
the precheck cannot see, hidden opens during a dialog or Measure as P4-5 adopted it), **§8.3**
(P5-7's case under P4-5), **§19** (spike 4's status and re-run row; acceptance lines for Phases D and E2) and
**§20** question 3.

`DESIGN.md` edits made after P4-7(d) (2026-11-19): **§8.4** (P4-9's clause 4 and P4-10's limit on
clause 3, adopted; the in-context edit leaves "what the precheck cannot see"), **§19** (spike 4's
status and re-run row; the Phase E2 acceptance line) and **§20** question 3.

**Decided by the coordinator (2026-11-19):**
- **P4-1. The precheck's rule: adopted, except the owned-window test (clause 1b), which stayed
  proposed until P4-8 narrowed it (adopted after the re-run, below).** Reason: each signal is the only one that sees one of the
  states (a sketch with no tool, Measure, a modal), and together they cost about 10 ms with nothing
  blocked. The user is busy if any of these holds, checked in this order:
  1. *Win32, no COM call:* (a) the SolidWorks frame is disabled (a modal dialog); or (b), proposed,
     a visible top-level window of the SolidWorks process, owned by the frame, has a non-empty title
     (Measure; Options). Tooltips and shadows have no title: the measure-disturb listing had a
     `tooltips_class32` owned by the frame and an unowned `SysShadow`, and an unowned
     `swBalloonTip` appeared in two states. The test is "owned and titled", not a list of
     localised titles. (After the re-run, P4-8 below replaced it with a narrowed test and a clause 1c; after
     P4-7(d), P4-9 and P4-10 added a clause 4 and a limit on clause 3.)
     Cost: about 2 ms at most (0.8 ms median, 2.06 ms max).
  2. `GetRunningCommandInfo` returns a command id other than -3 (`swCommands_NoCommand`). The
     reply names the command (from `swCommands_e` in `SolidWorks.Interop.swcommands`, the same
     values in the 2024 and 2026 interop) and the PropertyManager title.
  3. The active document's `GetActiveSketch2()` is not null (in a sketch with no tool running,
     only this route sees it). Every pointer is released at once.

  Cost on 2026: about 8 ms median, 18 ms max for the COM part (before clause 4; with
  `IsEditingSelf` added, P4-9, about 9 ms median and 20 ms at most). **Not used:**
  `CommandInProgress`, `IsEditingSelf` (until P4-9), `SketchManager.ActiveSketch` (same answer as `GetActiveSketch2`, at seven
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

**Decided by the coordinator after the re-run (2026-11-19, the same night):**
- **P4-5. Hidden opens of closed files (§8.3) during a user's dialog or Measure: adopted, as
  revised after P4-7(a).** Reason given: Measure broke two out of two. The first proposal, "not
  gated at all", does not stand: during Measure the hidden open left the result on screen, but Measure no longer measured the next face, both times (no
  control). During a sketch tool and the Extrude PropertyManager it changed nothing, in both runs,
  the second time with the user watching. The rule:
  - a read that needs a hidden open checks the Win32 clause of the precheck, 1a and 1b as P4-8
    narrows it (the frame disabled, or a dialog or the Measure window owned by the frame), in the
    same STA work item just before `OpenDoc6`. If it holds, the read opens nothing and ends
    `user_busy`, naming the window and saying what to do ("close Measure, then ask again");
  - the command and sketch clauses (2, 3) and the GUI-thread clause (1c) do not stop a read: the
    hidden open did not disturb a sketch tool or a PropertyManager, and a rename or a context menu
    lasts seconds;
  - a read of a document that is already open needs no open and is never stopped (§10.3).

  Reason: Phase D promises reads that never disturb the user's session; a refused read costs the
  agent a retry, a broken Measure costs the user a re-pick with no sign of why. Mass Properties, the
  Modify box and Options were not tried under a hidden open; they are included because they are the
  same kind of window, open on the active document, and a refusal is cheap. It also covers P5-7's
  case before the open, instead of guessing from load error 0 after it: the user's File > Open box,
  owned by the frame, is caught by 1a if it disables the frame and by 1b's dialog branch if not (a
  Windows common dialog is class `#32770`; its class was not logged in spike 5). Not taken:
  stopping only for Measure. An optional control (it decides nothing): a Measure in which the
  user clicks a second face with no hidden open.
- **P4-8. The owned-window test, narrowed: adopted**, with the floating-layout check before the
  team release. Clause 1 of P4-1 becomes:
  1. *Win32, no COM call:* (a) the frame is disabled (adopted, unchanged); or (b) a visible top-level
     window of the SolidWorks process, **owned by the frame**, with a non-empty title, that is either
     **a dialog**, class `#32770` (Options, Mass Properties, a dimension's Modify box, and any other
     dialog SolidWorks leaves open, which `user_busy` names so the user can close it), or **the
     Measure window**, an MFC `Afx:` class whose style has `WS_CAPTION` and `WS_SYSMENU` and
     neither `WS_POPUP` nor `WS_EX_TOOLWINDOW`. No other owned window counts; or (c), new, the
     frame's UI thread (`GetGUIThreadInfo`) has the **mouse capture** in a SolidWorks window (a
     context menu's `swPopup` held it) or its **keyboard focus in an `Edit` control with a caret**
     (an in-place rename in the FeatureManager tree).

  Which signal identifies each state: Mass Properties and the Modify box, 1b's dialog branch (the
  command id reads -3 for both); Measure, 1b's Measure branch; Options, 1a (and 1b, and command
  342); a rename, 1c's `Edit` focus; a context menu, 1c's capture (its window is unowned, so no
  owned-window test sees it). Reason: a positive list instead of "owned and titled" means a floating
  panel, toolbar or CommandManager cannot block the user, whatever its title; what the list may miss
  is a tool window not on it, which the hold-off and the stamp-and-snapshot diff still cover. The
  tests are structural (class, owner, style, focus), never titles: titles are localised, and
  Measure's title changes under a hidden open. Cost: the window read with styles and the GUI thread,
  0.88 ms median, 1.62 ms max. **Not shown:** what a floating pane looks like, since no floating
  layout was recorded in either run. The Measure test excludes a floating pane that is a popup or a
  tool window, as MFC docking frames usually are: expected, not seen. For this user it cannot matter
  (they never float panels). Before the team release (Phase G), record a floating Task Pane,
  PropertyManager, toolbar and CommandManager on a machine where someone floats them; if one passes
  the Measure test, tell Measure by its command events instead (open 92, close `Exit_Measure` 2961:
  paired in all six Measures of both runs).

**Decided by the coordinator after P4-7(d) (2026-11-19, the same night):**
- **P4-9. A component edited in context is busy (a clause 4): adopted.** Reason given: it is the
  only signal that sees in-context editing, with no false positive in 250 polls. The rule: the
  active document's `IModelDoc2.IsEditingSelf()` is false. When it is, `IAssemblyDoc.GetEditTargetComponent`
  names the component for the `user_busy` report ("editing part-1 in context in assembly.SLDASM").
  No other clause sees the mode (command -3, no sketch, no window), and it is a mode like a sketch:
  what the user does in it edits the part inside the assembly, so a change to either document
  meanwhile would act under the user. `IsEditingSelf` was false in all 10 polls of the state and
  true in all 240 other polls of the three runs (parts, an assembly, a drawing), at about 1.3 ms
  median; the name costs 2.7 ms more, and only when the user is busy. Like a sketch, the mode can
  last long; `user_busy` names it, so the user knows what to leave. Not tried: an in-context edit
  with a sketch or a feature command open inside it (clause 2 should see the command; the
  assembly's `GetActiveSketch2` was not read in that case), and a sub-assembly edited in context.
- **P4-10. Clause 3 (an active sketch) does not apply to a drawing: adopted.** Reason given: an
  idle drawing always reads an active sketch, and a drawing's sketch tools are commands, which
  clause 2 sees. In a drawing `GetActiveSketch2` read non-null in every poll, idle included, so
  clause 3 as first adopted made every active drawing busy, and every change with a drawing in front
  would have ended `user_busy`; the drawing's sketch tools were commands (Line 43, the dimension
  1516). The rule reads the document type, already known from `ActiveDoc`. The case the limit may
  lose, a drawing view's sketch edited with no tool running, was not tried (below).

**Still open:**
- **The floating-layout check for P4-8**, before the team release: no floating layout was recorded
  in any run.
- **A drawing view's sketch edited with no tool running** (P4-10's untried case): with clause 3 off
  for drawings, no clause of the precheck would see it; the hold-off and the stamp-and-snapshot
  diff still cover act. `ActiveDrawingView` (null in all 30 drawing polls, as no view was
  activated) is the candidate signal, for a later run.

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
  the view hid the line was not known (P4-7 e); the re-run showed the polls do not. To press Esc they had to click into SolidWorks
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

### Re-run evidence (P4-7)

Per state (`spike04-summary.json` `states`; each value the same in all 10 polls unless two are
shown; `windows` lists the process's visible top-level windows other than the frame and
`Internet Explorer_Hidden`; `gui` the frame thread's capture and focus; fields renamed, values
unchanged):

```json
{"label":"extrudeClosed","pollMsMedian":36.9,"runningCommand":{"commandId":8,"pmTitle":"Boss-Extrude","isUiActive":true},"activeSketch2":false,"pmPage":"uiDveEndSpecDlg_c","selected":1,"stamp":140,"features":36,"windows":[],"gui":{"capture":null,"focus":null},"frameTitle":"[part.SLDPRT *]"}
{"label":"massProps","pollMsMedian":42.0,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","selected":1,"windows":[{"title":"Mass Properties","class":"#32770","ownerIsFrame":true,"style":"0x94CE0044","exStyle":"0x00010104","size":"489x752"}],"gui":{"capture":null,"focus":null}}
{"label":"modify","timed":true,"pollMsMedian":32.3,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","selected":1,"windows":[{"title":"Modify","class":"#32770","ownerIsFrame":true,"style":"0x94C40044","exStyle":"0x00010180","size":"212x135"}],"gui":{"capture":null,"focus":null},"foreground":"the terminal"}
{"label":"rename","timed":true,"pollMsMedian":40.9,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","selected":1,"windows":[],"gui":{"flags":"0x1","capture":null,"focus":"Edit \"Boss-Extrude2\"","caret":"Edit \"Boss-Extrude2\""},"foreground":"SolidWorks"}
{"label":"contextMenu","timed":true,"pollMsMedian":37.6,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","selected":1,"windows":[{"title":"swPopup","class":"Afx:0000000140000000:20803","owner":0,"style":"0x94000000","exStyle":"0x00000088","size":"236x625"},{"title":"","class":"SysShadow","owner":0}],"gui":{"flags":"0x0","capture":"Afx:0000000140000000:20803 \"swPopup\"","menuOwner":null},"foreground":"SolidWorks"}
{"label":"floatTaskPane","pollMsMedian":51.3,"runningCommand":{"commandId":-3},"activeSketch2":false,"selected":0,"windows":[],"gui":[{"capture":null,"focus":null},{"capture":null,"focus":"the graphics view (Afx:…:2b:…)"}],"foreground":"the terminal (6 polls), SolidWorks (4)"}
{"label":"floatToolbar","pollMsMedian":40.1,"runningCommand":{"commandId":-3},"windows":[],"user":"skip"}
{"label":"floatCommandManager","pollMsMedian":38.3,"runningCommand":{"commandId":-3},"windows":[],"user":"skip"}
{"label":"lineWatch","timed":true,"pollMsMedian":48.2,"runningCommand":{"commandId":43,"pmTitle":"Line Properties","isUiActive":true},"activeSketch2":true,"pmPage":"uiLinePropDlg_c","selected":0,"stamp":141,"features":37,"windows":[],"gui":{"capture":null,"focus":"the graphics view (Afx:…:2b:…)"},"foreground":"SolidWorks","frameTitle":"[Sketch10 of part.SLDPRT *]"}
```

Hidden opens (`disturb` events; `before` and `after` identical in every COM route in all four; the
foreground SolidWorks's frame before and after in all four):

```json
{"key":"sketchTool","before":{"commandId":43,"pmTitle":"Line Properties","activeSketch2":true,"stamp":141,"features":37},"openMs":68.8,"open":{"seconds":0.0475,"readOnly":true,"visible":false},"quit":{"ms":2.77,"stillOpen":false},"frame":"[Sketch11 of part.SLDPRT *]"}
{"key":"extrude","before":{"commandId":8,"pmTitle":"Boss-Extrude","activeSketch2":false,"selected":1,"stamp":141,"features":36},"openMs":49.7,"open":{"seconds":0.0391},"quit":{"ms":2.45,"stillOpen":false},"frame":"[part.SLDPRT *]"}
{"key":"measure","before":{"commandId":-3,"activeSketch2":false,"selected":2,"stamp":143,"features":37},"openMs":61.7,"open":{"seconds":0.0388},"quit":{"ms":7.77,"stillOpen":false},"measureWindow":{"hwnd":41046930,"before":"Measure - part.SLDPRT","after":"Measure"}}
{"key":"measure#2","before":{"commandId":-3,"activeSketch2":false,"selected":1,"stamp":143,"features":37},"openMs":51.8,"open":{"seconds":0.0337},"quit":{"ms":13.37,"stillOpen":false},"measureWindow":{"hwnd":16601376,"before":"Measure - part.SLDPRT","after":"Measure"}}
```

The user's answers in the re-run (`user.answer`, `user.stepDone`):

```json
{"what":"extrudeClosed-enter","report":"it works as you described so far nothing out of the ordinary"}
{"what":"massProps-enter","report":"i see the window pop up, again nothing out of the ordinary"}
{"what":"modify-prepare","report":"i see the dimension pop up, nothing seems out of the ordinary"}
{"what":"modify-what-you-saw","answer":"the modify box opened and stayed open"}
{"what":"rename-what-you-saw","answer":"yes it staied an edit box"}
{"what":"rename-leave","report":"edit box was gone when i tabbed back into solidworks"}
{"what":"contextMenu-what-you-saw","answer":"yes the right click menu stayed open while it polled"}
{"what":"contextMenu-leave","report":"it disappeared when i tabbed into here"}
{"what":"floatTaskPane-enter","report":""}
{"what":"floatTaskPane-leave","report":"skip this one i have nodidea how to run it"}
{"what":"floatToolbar-enter","report":"skip"}
{"what":"floatCommandManager-enter","report":"skip"}
{"what":"lineWatch-what-you-saw","answer":"it stayed no flicker"}
{"what":"sketchTool-disturb-what-changed","answer":"no nothing changed"}
{"what":"sketchTool-disturb-carry-on","report":"yes the line went through perfectly fine"}
{"what":"extrude-disturb-what-changed","answer":"nothing disappeared seems to be working perfectly fine"}
{"what":"extrude-disturb-carry-on","report":"yes seems to have worked fine"}
{"what":"measure-disturb-what-changed","answer":"seems to work fine"}
{"what":"measure-disturb-question","answer":"still shows. title does not say measure part.SLDPRT but like is it supposed to say that or something?"}
{"what":"measure-disturb-carry-on","report":"no the meausre kinda got reset when i clicked on another face i just selected it"}
{"what":"measure-disturb-leave","report":"nothing in particular it disappeared, also i tried measure again the title never says measure - part.sldprt"}
{"what":"measure#2-disturb-what-changed","answer":"nothing changed"}
{"what":"measure#2-disturb-question","answer":"number still shows, again title does nto say measure but i dont think it even says that normally"}
{"what":"measure#2-disturb-carry-on","report":"same thing happened i just selected the face and it did not show a measusre"}
{"what":"measure#2-disturb-leave","report":"it closed normally"}
```

From the coordinator's relay, not in the log: for the Modify step the Annotations folder was not
visible in the user's tree, so the user showed the dimensions by double-clicking a face.

Command events in the re-run (28, UTC): View Orientation (341) open and close -3 during the intro;
Sketch (45) open and close -3 on entering a sketch, and a close `PmOK` or `PmCancel` on leaving it;
Circle (46) once and Line (43) three times, **again with no close**; Extrude (8) open, then close
`PmCancel` (`extrudeClosed`) or `PmOK` followed at once by a Sketch close `PmOK` (the disturbed
Extrude); **Mass Properties (343) open 07:13:19.110 and close -3 at 07:13:19.323**; Measure (92)
three times, each closed by `Exit_Measure` (2961): 07:43:46 → 07:45:06, 07:45:15 → 07:45:18,
07:45:51 → 07:47:22. With the first run's three, all six Measures sent both events.

### P4-7(d) evidence

Per state (`spike04-summary.json` of `20261119-033751-spike04`; each value the same in all 10 polls;
no window but the frame and `Internet Explorer_Hidden`, and no capture or caret, in any; the
keyboard focus was empty except in `drwSketch`, SolidWorks in front, where it was the graphics view):

```json
{"label":"asmIdle","pollMsMedian":44.1,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","isEditingSelf":true,"editTarget":"assembly","stamp":110,"features":20,"frameTitle":"[assembly.SLDASM *]","foreground":"the terminal"}
{"label":"asmEditPart","pollMsMedian":49.2,"runningCommand":{"commandId":-3},"activeSketch2":false,"pmPage":"","isEditingSelf":false,"editTarget":"part-1","activeDoc":"assembly.SLDASM","stamp":110,"features":20,"frameTitle":"[part -in- assembly.SLDASM]","foreground":"the terminal"}
{"label":"asmMate","pollMsMedian":43.9,"runningCommand":{"commandId":90,"pmTitle":"Mate","isUiActive":true},"activeSketch2":false,"pmPage":"uiStandardMateDvePage_c","isEditingSelf":true,"editTarget":"assembly","foreground":"the terminal"}
{"label":"drwIdle","pollMsMedian":40.1,"runningCommand":{"commandId":-3},"activeSketch2":true,"sketchManagerActiveSketch":true,"pmPage":"","isEditingSelf":true,"activeDrawingView":null,"stamp":103,"features":7,"frameTitle":"[assembly - Sheet1]","foreground":"the terminal"}
{"label":"drwSketch","timed":true,"pollMsMedian":38.9,"runningCommand":{"commandId":43,"pmTitle":"Line Properties","isUiActive":true},"activeSketch2":true,"pmPage":"uiLinePropDlg_c","isEditingSelf":true,"activeDrawingView":null,"foreground":"SolidWorks"}
{"label":"drwDimension","pollMsMedian":48.6,"runningCommand":{"commandId":1516,"pmTitle":"Dimension","isUiActive":true},"activeSketch2":true,"pmPage":"uiPowerAssistDveDlg_c","isEditingSelf":true,"activeDrawingView":null,"foreground":"the terminal"}
```

Full poll 42.9 ms median, 73 ms at most; the Win32 read 0.92 ms median, 3.05 ms at most (70 polls).

The user's answers (`user.stepDone`, `user.answer`):

```json
{"what":"asmIdle-enter","report":"i mean i saw nothing like nothing happened"}
{"what":"asmEditPart-enter","report":"the other parts are not transparent, but part is blue on the left tree and i am indeed editing just part"}
{"what":"asmEditPart-leave","report":"nothing the part on the left is not blue anymore and i think im back in the assembly file itself"}
{"what":"asmMate-enter","report":"nothing thats not normal, i see the mate page pop up"}
{"what":"drwIdle-enter","report":"nothing not normal, i just see the drawing open"}
{"what":"drwSketch-prepare","report":"im about to start through tools --> sketch entities --> line"}
{"what":"drwSketch-what-you-saw","answer":"yes half drawn line stayed and did not flicker"}
{"what":"drwSketch-leave","report":"nothing not normal, canceled the line just fine"}
{"what":"drwDimension-enter","report":"i am in smart dimensions page, nothing out of the ordinary that i see here"}
{"what":"drwDimension-leave","report":"it stopped normally"}
```

Command events (11, UTC): Edit Part (965) open 08:42:06.346, close -3 08:42:06.421 (entering the
in-context edit); Edit Component (119) open and close -3 at 08:44:00 (leaving it); Mate (90) open
08:44:31, close `PmCancel` 08:45:01; Line (43) open 08:47:53, close `PmCancel` 08:48:14, open again
08:48:40 with no close; Smart Dimension (38) open 08:50:04; Insert_Dim (1516) close `PmCancel`
08:50:31.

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
   the Measure window's title** (`"Measure - part.SLDPRT"` → `"Measure"`), **and Measure then no
   longer measures the next face picked**: the result on screen stays, a new pick only selects (re-run,
   two of two, no control). The Win32 title is not what the user sees on the window.
6. **Entering a sketch adds a feature without moving the update stamp** (35 → 36 features, stamp 138).
7. **`GetActivePropertyManagerPage` returns the page's internal dialog name** (`"uiDveEndSpecDlg_c"`
   for Extrude, `"uiLinePropDlg_c"` for Line), not its title. `GetRunningCommandInfo` gives the
   title.
8. **Mass Properties and a dimension's Modify box are `#32770` dialogs owned by the frame, and the
   command id reads -3 while they are open**: `swCommands_MassProperties` (343) sends its open and its
   close (-3) about 0.2 s apart, as the window appears; the Modify box sends no command event. Neither
   disables the frame, and both stay open while SolidWorks is in the background.
9. **SolidWorks' right-click menu is not a Win32 menu**: an unowned, topmost tool window of an `Afx:`
   class titled `"swPopup"`, holding the mouse capture; `GetGUIThreadInfo` sets neither
   `GUI_INMENUMODE` nor `GUI_POPUPMENUMODE` and names no menu owner. It closes when SolidWorks loses
   the focus.
10. **An in-place rename in the FeatureManager tree is an `Edit` control** with the keyboard focus and
    the caret, titled with the feature's name; no window and no command show it. It closes when
    SolidWorks loses the focus.
11. **`GetGUIThreadInfo` of SolidWorks' thread reports no focus at all while another app is in front**,
    so the focus and capture are seen only while SolidWorks is.
12. **`IsEditingSelf` is false while a component is edited in context**, and true in every other
    state tried (parts, an assembly, a drawing); `GetEditTargetComponent` then names the component
    (otherwise the top-level assembly). The command id is -3 in that mode: Edit Part (965) sends its
    open and close at once.
13. **A drawing always has an active sketch**: `GetActiveSketch2` and `SketchManager.ActiveSketch`
    are non-null in an idle drawing, with nothing selected and no command running.
14. **Smart Dimension in a drawing runs as `swCommands_Insert_Dim` (1516)**, though its open event
    names `swCommands_SmartDimension` (38); the close comes for 1516.
15. **Line sent a close once**, in a drawing (`PmCancel`), after never sending one in a part; the
    next Line sent none. A close is not to be counted on.
