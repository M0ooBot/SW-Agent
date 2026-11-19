# 00 — Phase 0: spikes

Deliverable: eight written findings, `docs/spikes/NN-<name>.md`, each answering its questions from
`DESIGN.md` §19 with evidence, and the `DESIGN.md` edits each finding forces. The spike code is
kept under `spikes/` so a finding can be re-run, but it is not product code: no tests, no reuse by
the product, deleted or frozen once the phase that needed it has shipped.

## Order

| When | Spikes | Why first |
|---|---|---|
| **Before Phase A is built** | 1 | Phase A kills workers and replays a journal; spike 1 decides whether replay can close what a killed worker left |
| During Phase A | 7, 8, 5 | 7 and 8 shape Phase B's shim start and §9's WSL path rule; 5 settles the `DocumentVisible` race Phase A lives with |
| During Phase B | 4, 2, 3, 6 | Needed by D (4, 5), E1 (1–3) and E2 (2–6) |

## Machine and prerequisites

- The development machine: Windows with SolidWorks **2026 (34.0.0)** installed in
  `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\`, the **test target**. 2024 SP5 (32.5,
  `SOLIDWORKS (2)`) and 2025 (33.3, `SOLIDWORKS`) are also installed; 2024 is used only to make
  older-version fixtures.
- **The harness never closes, attaches to or touches a SolidWorks it did not start.** If any
  SolidWorks is already running, it stops and asks the user to close it themselves (or to confirm
  that the spike may run beside it, touching only its own instance by PID).
- **.NET 10 SDK** on Windows (today only 8.0.425 is installed): `winget install Microsoft.DotNet.SDK.10`.
- Code is edited from WSL and built and run on Windows: `cmd.exe /c "cd /d C:\… && dotnet run"`
  from WSL interop, or the user runs it in a Windows terminal. The repo is reached from Windows as
  `\\wsl.localhost\<distro>\home\…`; if `dotnet` misbehaves on a UNC path, the harness script copies
  `spikes/` to `C:\SwAgentSpikes\` and runs there.

## Harness: `spikes/Common`

One small class library every spike references (`net10.0-windows`, x64, `Nullable` on):

- **Interop references:** `SolidWorks.Interop.sldworks.dll` and `SolidWorks.Interop.swconst.dll` from
  `…\SOLIDWORKS (2)\api\redist\` (the 2024 interop, the product's build target; it drives 2026 the
  same way), `EmbedInteropTypes = false` (as SW File Manager's csproj).
- **`SwSession.Start(version = 2026)`:** launches `SLDWORKS.exe` from that version's folder minimized and without
  activation (`STARTUPINFO` `SW_SHOWMINNOACTIVE`; whether SolidWorks honours it needs
  verification), and waits up to 3 minutes for its `SolidWorks_PID_<pid>` moniker in the Running
  Object Table and a `RevisionNumber` with the expected major (`34.` for 2026). On timeout it reports any window SolidWorks
  shows (licence, first-run, recovery) by title and stops; it never answers one. Returns the PID.
  `SwSession.Attach(pid)` attaches by moniker (no ProgID), and refuses a PID it did not start.
  `SwSession.Stop()` closes only that instance.
- **`Sta.Run(...)`:** a dedicated STA thread **with a Win32 message pump** (`GetMessage` /
  `DispatchMessage`, unlike SW File Manager's `StaComRunner`, which is a `BlockingCollection` loop),
  registering an `IMessageFilter` (`CoRegisterMessageFilter`) that logs every `RetryRejectedCall` and
  `MessagePending` with timestamps.
- **`ChildProcess`:** runs a second spike executable as the "worker" so a spike can kill it with
  `Process.Kill(entireProcessTree: true)` at a chosen moment, and talks to it over stdin/stdout lines.
- **`Fixtures.Create(folder)`:** builds test models **through the API**, with the test instance's
  templates named explicitly (GOTCHAS §25): a part with ten features, an assembly of three of those
  parts (one in-context), a drawing of the assembly, and a **heavy part** whose open or rebuild takes
  several seconds (a pattern of thousands of instances), calibrated per run, and an **older-version part** saved by 2024 (in a separate, announced 2024
  session) to see whether closing it in 2026 raises GOTCHAS §22's box. Fixtures go under
  `C:\SwAgentSpikes\fixtures\<run>\`, made fresh per run. Model files are never edited by generic
  tools; spike 3's file copies only move whole files as a backup or restore would.
- **`Dialogs.Raise(app, text)`:** `ISldWorks.SendMsgToUser2` from the worker child, which blocks that
  call behind a modal box, the standard way to put a call "behind a dialog". The box text says
  "SW-Agent spike: do not answer". `Dialogs.Dismiss(pid)`: finds the modal owned by the test
  instance's frame through Win32 and posts it `WM_COMMAND(IDOK)` (no keyboard, and unlike `BM_CLICK`
  it should not activate the window: needs verification). Both refuse a PID the harness did not start.
- **`Snap.Of(app)`:** open documents (path or title, visible, dirty), `DocumentVisible` per type,
  active document; printed as JSON before and after each step.
- Every spike prints a JSON log of what it did and observed; the finding quotes it.

## Consent and manual steps

- **Every spike run starts only after asking the user**, stating what will appear on screen (a
  SolidWorks window, a dialog box) and for how long. Even unattended steps put windows in front of
  the user, and a key they press can answer a box.
- Steps marked **(user)** are done by the user, because they are about what the user sees or does.
- A spike never moves the mouse, sends keys or changes focus. `WM_COMMAND(IDOK)` to a dialog the
  spike itself raised in its own instance is the one exception.

## Spikes

Each spike lists its questions (from `DESIGN.md` §19), the method, and the decision it feeds.

### 1 — Kill mid-call

Questions: what SolidWorks does when its COM client is killed during a call; how soon it answers a
new client; whether a new client can close a document the dead client still referenced, and how
soon; whether a message posted to the STA thread every second makes `MessagePending` fire while a
call is blocked behind a dialog.

Method:
1. **Calibrate.** Time `OpenDoc6` (hidden and visible) and `ForceRebuild3` of the heavy part ten
   times; take the median as T.
2. **Kill inside the call.** The child starts the call; the parent kills it at 10%, 50% and 90% of
   T. The child logs "call entered" and "call returned"; a kill counts only if "returned" never
   appears. After each kill a new client attaches and probes `RevisionNumber` every 250 ms. Record:
   time until the probe answers; whether the document ends up open, visible, hidden; whether
   `DocumentVisible` is still false.
3. **Held reference.** The child opens the fixture assembly hidden, keeps the `ModelDoc2` and a few
   `Feature` objects, and is killed. A new client tries `QuitDoc` on the assembly and each
   dragged-in component at once, then every 10 s for 15 minutes. Success is checked with
   `GetOpenDocumentByName` and the returned pointer is released at once (as `HiddenDoc.IsOpen`), so
   the probe never holds what it is waiting to close. Record when each close succeeds. Repeat with
   the child releasing everything before the kill.
4. **Blocked behind a dialog.** The child calls `Dialogs.Raise`. A second thread in the child posts
   a no-op message to the STA thread every second (one outstanding at a time) and logs each
   `MessagePending`. Run 60 s, then `Dialogs.Dismiss`. Record whether `MessagePending` fired about
   once per second, and whether `RetryRejectedCall` fired. Repeat with no posted messages.
5. **Kill behind a dialog.** As 4, then kill the child with the dialog up. Record whether the
   dialog stays, and whether SolidWorks answers a new client before and after `Dialogs.Dismiss`.

Decision, three outcomes for the held reference:
- **closes within about a minute:** §7.4's order stands; replay retries for about a minute;
- **closes after N minutes** (COM releasing a dead client's references late): replay retries for
  N plus a margin, and the tray says it is waiting;
- **never closes until SolidWorks restarts:** `left_open`.

If `MessagePending` fires reliably with posted messages, §7.3's refinement is allowed; otherwise
the rule stays "suspend every deadline while a dialog is up".

### 2 — Undo

Questions: whether `IModelDocExtension.StartRecordingUndoObject` / `FinishRecordingUndoObject2`
(named) from an out-of-process client give one undo step that `EditUndo2` reverts; whether
recording survives updates off (`IModelView.EnableGraphicsUpdate = false`,
`IFeatureManager.EnableFeatureTree = false`) and `CommandInProgress`; whether the undo list (names)
can be read out of process (look for any API member that returns undo history, for example
`IModelDoc2.GetUndoList` or its extension equivalent: needs verification; if none exists, the
answer is simply "no"); which user edits move the update stamp
(`GetUpdateStamp`), feature count and save flag; whether save, rebuild or a configuration switch
clear the undo stack; whether recordings can be open on several documents at once.

Method: on the fixture part, record a named step around: a rename, a dimension change, a new
sketch with a feature; with and without updates off and `CommandInProgress`. Undo once and diff
the feature tree. Read the undo list through every route the API offers. Then the edits a user
makes **(user, or the API as a stand-in, noted which)**: rename a feature, change a custom
property, suppress a feature, change a dimension, add a sketch; record stamp, count and save flag
before and after each. Save, rebuild and switch configuration after a recorded step and check the
step is still there. Open recordings on two documents at once.

Decision: the freshness rule of §12.8 (stamp plus top-of-undo-list name) is allowed only if the
undo list is readable; otherwise the backup route only.

### 3 — SaveAs copy and replace

Questions: whether a silent SaveAs copy (`IModelDocExtension.SaveAs3` with
`swSaveAsOptions_Copy`) of a dirty part, assembly, drawing and untitled document leaves its path,
title, dirty flag and references untouched; whether an open document's file can be overwritten or
deleted; whether, after close → replace → reopen, referencing assemblies and drawings accept the
replaced file; whether `ReloadOrReplace` with a read-only toggle can replace a component's file
without closing the user's assembly.

Method: dirty each fixture through the API, SaveAs-copy it to `C:\SwAgentSpikes\fixtures\<run>\backup\` (the spikes
root may hold only `state`, `runs`, `fixtures` and `src`), then read
path, title, `GetSaveFlag` and references. Try to overwrite (`File.Copy` with overwrite) and to
delete an open document's file, whole-file only, as a backup restore would; record the error. Close → replace with an earlier copy → reopen, then open the
referencing assembly and drawing and read their rebuild errors. With the assembly open, call
`ReloadOrReplace` on a component (read-only toggle first), replace the file, reload.

Decision: the dirty-document backup and close → replace → reopen of §12.3 and §12.8, and whether
`ReloadOrReplace` replaces closing the user's assembly.

### 4 — User-busy detection

Questions: whether an active sketch (`SketchManager.ActiveSketch`), a running command
(`ISldWorks.GetRunningCommandInfo`) and an open PropertyManager page can be detected cheaply out
of process; whether a hidden open during a user command disturbs it.

Method **(user)**: the user enters a sketch, starts an Extrude (PropertyManager open), starts a
Measure, and sits idle; for each, the spike polls every detection route and times each call. Then,
with the user mid-command, the spike does a hidden open of another fixture and the user reports
whether anything changed (dialog closed, preview lost, focus moved).

Decision: what §8.4's precheck can detect; what falls back to the input hold-off or the stamp diff.

### 5 — Hidden documents and the user

Questions: with a file open hidden and read-only, what happens when the user opens it, or an
assembly using it; whether it is read-only for them; whether a later `QuitDoc` takes their window;
whether references dragged in by a read-only hidden open are read-only for the user; whether a
document the user opens from Explorer during a `DocumentVisible(false)` window opens invisible.

Method: open the fixture part hidden and read-only (as `HiddenDoc`) in the test instance.
**(user)** opens the same part with File > Open **in the test instance**, then the assembly. Record
what the user sees, `GetReadOnlyState`, and what `QuitDoc` does afterwards. For the race: the spike
holds `DocumentVisible(false)` for 30 s while **(user)** opens a different fixture (a) with File >
Open in the test instance and (b) by double-clicking it in Explorer. For (b), record which
SolidWorks PID received the file (with three versions installed the launcher may route it to
another version or start a new instance); a run that missed the test instance is discarded and
repeated after the user sets the file association to 2026 for the run.

Decision: whether open-use-close needs extra guards; the shortest safe visibility window; input for
the later cache (§8.3).

**Finding (2026-11-19):** `docs/spikes/05-hidden-docs.md`. **Follow-up, part D (P5-6, decided 2026-11-19; done
2026-11-19, run `20261119-012618-spike05`, results in the finding: P5-1 and P5-2 ship, P5-5 adopted, D3 got no busy
open: `OpenDoc6` failed at once while the user's Open box was up, seen once, no control):** D1 inside the window the user opens a part, and the spike sets `IModelDoc2.Visible = true`
after the restore (a normal, writable, active window?), on a document with a model view and on
one without (Explorer gave both in spike 5), and separately the user opens the invisible document
again with File > Open; D2 hidden opens of the in-context part, the assembly and
the drawing, each newcomer compared with target + `GetDocumentDependencies2` (both search modes)
and with `ListExternalFileReferences`; D3 a hidden `OpenDoc6` taking several seconds as the
window, the user opening another file (Explorer, File > Open) during it; D1 and D3 settle P5-2's
cut-off (is the user's document in the listing read right after the restore, or only later); D4
`SetReadOnlyState(false)` on the user's read-only window of the hidden part, and on a hidden
read-only part that the user's newly opened assembly comes to hold; a hidden read-only assembly
open on fresh files, with every component's read-only flag; D5 the user compares the assembly's
graphics before and after `QuitDoc` of a part it holds, and the spike reads the renamed feature's
name before and after.

### 6 — Input hold-off

Questions: whether a worker-owned input-blocking window, or a low-level hook filtered to SolidWorks
windows on its own message-loop thread, keeps the user out of SolidWorks during act, leaves other
apps untouched, lets SolidWorks' own dialogs be answered, and vanishes when the worker is killed.

Method **(user)**: the spike turns each mechanism on for 30 s; the user tries to click and type in
SolidWorks, in another app, and in a `SendMsgToUser2` dialog raised meanwhile. A hook filters to the
test instance's windows only, runs on its own thread with a message loop, and has a hard-coded
release key (Ctrl+Alt+Break) as the user's way out. Then the spike's process is killed with the
hold-off on, and the user checks SolidWorks takes input again. Also: with `CommandInProgress = true`
set and nothing else, the user tries to click, type, sketch and save; record what, if anything, it
blocks (`DESIGN.md` §20 Q5).

Decision: which mechanism §8.4 uses, or the stamp-diff fallback.

**Finding (2026-11-19):** `docs/spikes/06-input-holdoff.md`; the hold-off is kept. The release key above was never
pressed, because the user's keyboard has no Pause/Break key, and it is **dropped** (decided 2026-11-19, P6-2). The way
out is:
- click SolidWorks, then press Esc twice within about 0.5 s. The first click the hold-off eats brings the frame to the
  foreground (the worker received the input, so `SetForegroundWindow` is allowed), and the keyboard hook, which the
  window mechanism has too (P6-1, adopted), sees the double Esc;
- a Stop button on the hold-off's tray notification;
- the automatic end, at act's own deadline (no fixed cap, P6-4).

**Follow-up (P6-7, needs the user; before Phase E2 is specced):**
- the way out, including "click SolidWorks, then Esc Esc" starting from another app's focus (**done 2026-11-19**,
  part D: the click brought SolidWorks to the front, and Esc Esc ended the hold-off, while a single, a held and a slow
  Esc did not; part E: 0.72 s apart stays on, 0.36 s ends, and Esc on a SolidWorks dialog answers it without ending the
  hold-off; the tray Stop still to do);
- the window with a keyboard hook (**done**, part D), and keys under the window alone;
- a layout where z-order can be judged;
- ~~the wheel~~ (**done**, part E: swallowed);
- a stalled hold-off thread;
- when a killed client's `CommandInProgress` clears;
- an undocked FeatureManager and a floating PropertyManager, which stay live under the hold-off (the FeatureManager
  could not be undocked and probably cannot float, unverified; a floating CommandManager stayed live in part D's
  second run; the floating PropertyManager still to do);
- ~~clicks in another app under the mouse hook~~ (**done**, part D).

### 7 — Bridge start and shim life from WSL

Questions: whether a shim launched through WSL interop starts the bridge through a scheduled task,
detached, with the user's interactive non-elevated token, without holding the interop call or its
stdio; which trigger works under Native AOT; whether the Windows shim exits when its WSL client
dies.

Method: a stand-in "bridge" (a console app that logs its parent, token elevation, session id and
working directory, then waits) registered as an on-demand task from explicit XML (§6.4 settings).
A Native AOT stand-in "shim", started from WSL, triggers it (a) through the Task Scheduler COM API
using source-generated COM interop (`[GeneratedComInterface]` / `ComWrappers`; the built-in COM
interop is not available under Native AOT) for `ITaskService.Connect` → `GetFolder` → `GetTask` →
`IRegisteredTask.Run` (its `VARIANT` argument passed by hand), and (b) through `schtasks /run`
started with P/Invoke `CreateProcess`, handle inheritance off and `DETACHED_PROCESS |
CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB` (`Process.Start` cannot guarantee no inherited
handles). Record whether the WSL command returns at once,
whether the bridge's stdio is clean, its token and working directory. Then start the shim from a
WSL shell, kill that shell (and separately the WSL process tree), and record whether the Windows
shim exits and how fast.

Decision: §6.4's trigger; whether the shim needs a parent-liveness check.

### 8 — WSL filesystem paths

Question: whether SolidWorks opens and saves model files under `\\wsl.localhost\<distro>\…`.

Method: `Fixtures.Create` into a folder under the WSL home through its UNC path; open, rebuild, save,
SaveAs, close; open the assembly whose components live there; record errors and timings against
the same on `C:\`.

Decision: §9's rule for WSL-filesystem model paths (supported with a note, or refused in
preflight).

## Finding format

`docs/spikes/NN-<name>.md`:

1. **Answer** to each question, one line each: yes / no / partly, with the number that matters.
2. **Decision** for `DESIGN.md`: preferred path or fallback, and the exact sections changed.
3. **Evidence:** the JSON log excerpts, SolidWorks revision, date, who did the manual steps.
4. **Surprises** worth a gotcha in SW-Macro-Database (they become entries once that repo's
   restructure lands).

The same PR edits `DESIGN.md` where the finding forces it.

## Acceptance

1. Spike 1's finding exists, and `DESIGN.md` §7.3–§7.5 and Phase A state its outcome, before Phase A
   code that kills workers or replays the journal is merged (the rest of Phase A may merge before).
2. Every spike's finding answers every question listed for it, with evidence from SolidWorks 2026.
3. Every fallback taken is reflected in `DESIGN.md`, and §20's open questions are updated.
4. Every run was announced to the user first, touched only the instance it started, and closed
   that instance at the end; no user document or SolidWorks session was touched.
