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

- The development machine: Windows with SolidWorks **2024 SP5 (32.5.0)** installed in
  `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\`. 2025 (33.3, `SOLIDWORKS`) and 2026 (34.0,
  `SOLIDWORKS (3)`) are also installed and **must not be running** during a spike, unless the spike
  says so; the harness refuses to start while one runs.
- **.NET 10 SDK** on Windows (today only 8.0.425 is installed): `winget install Microsoft.DotNet.SDK.10`.
- Code is edited from WSL and built and run on Windows: `cmd.exe /c "cd /d C:\… && dotnet run"`
  from WSL interop, or the user runs it in a Windows terminal. The repo is reached from Windows as
  `\\wsl.localhost\<distro>\home\…`; if `dotnet` misbehaves on a UNC path, the harness script copies
  `spikes/` to `C:\SwAgentSpikes\` and runs there.

## Harness: `spikes/Common`

One small class library every spike references (`net10.0-windows`, x64, `Nullable` on):

- **Interop references:** `SolidWorks.Interop.sldworks` and `swconst` from
  `…\SOLIDWORKS (2)\api\redist\`, `EmbedInteropTypes = false` (as SW File Manager's csproj).
- **`SwSession.Start2024()`:** launches `SLDWORKS.exe` from the 2024 folder, visible, and waits until
  its `SolidWorks_PID_<pid>` moniker appears in the Running Object Table and `RevisionNumber` starts
  with `32.`. Returns the PID and an attach function. `SwSession.Attach(pid)` attaches by moniker (no
  ProgID).
- **`Sta.Run(...)`:** a dedicated STA thread with a message loop, registering an `IMessageFilter`
  that logs every `RetryRejectedCall` and `MessagePending` with timestamps.
- **`ChildProcess`:** runs a second spike executable as the "worker" so a spike can kill it with
  `Process.Kill(entireProcessTree: true)` at a chosen moment, and talks to it over stdin/stdout lines.
- **`Fixtures.Create(folder)`:** builds test models **through the API**, never by copying binaries
  around with generic tools: a part with ten features, an assembly of three of those parts (one
  in-context), a drawing of the assembly. Fixtures go under `C:\SwAgentSpikes\fixtures\<run>\`, made
  fresh per run.
- **`Dialogs.Raise(app, text)`:** `ISldWorks.SendMsgToUser2` from a thread of the worker child,
  which blocks that call behind a modal box, the standard way to put a call "behind a dialog".
  `Dialogs.Dismiss(pid)`: finds the modal owned by the SolidWorks frame through Win32 and sends it
  `BM_CLICK` on its OK button (no keyboard, no focus change).
- **`Snap.Of(app)`:** open documents (path or title, visible, dirty), `DocumentVisible` per type,
  active document; printed as JSON before and after each step.
- Every spike prints a JSON log of what it did and observed; the finding quotes it.

## Manual steps

Some questions are about what the **user** sees or does. Those steps are marked **(user)** below
and are done by the user, or by the agent only after asking the user, because driving the GUI
while the user works sends their typing into it. A spike never moves the mouse, sends keys or
changes focus on its own.

## Spikes

Each spike lists its questions (from `DESIGN.md` §19), the method, and the decision it feeds.

### 1 — Kill mid-call

Questions: what SolidWorks does when its COM client is killed during a call; how soon it answers a
new client; whether a new client can close a document the dead client still referenced, and how
soon; whether a message posted to the STA thread every second makes `MessagePending` fire while a
call is blocked behind a dialog.

Method:
1. **Long call.** The child opens the fixture assembly with `OpenDoc6` (visible, then repeated
   hidden), and the parent kills it 0.2 s, 1 s and 3 s into the call. After each kill a new client
   attaches and probes `ISldWorks.RevisionNumber` every 250 ms. Record: time until the probe
   answers; whether the document ends up open, visible, hidden; whether `DocumentVisible` is still
   false.
2. **Held reference.** The child opens the assembly hidden and keeps the `ModelDoc2` (and a few
   `Feature` objects), then is killed. A new client tries `QuitDoc` on the assembly and on each
   dragged-in component immediately, then every 10 s for 10 minutes. Record when each close
   succeeds. Repeat with the child calling `Marshal.ReleaseComObject` on everything before the kill
   to confirm that releasing is what the close waits for.
3. **Blocked behind a dialog.** The child calls `Dialogs.Raise` (blocked inside
   `SendMsgToUser2`). A second thread in the child posts a no-op message to the STA thread every
   second and logs each `MessagePending`. Run 60 s, then `Dialogs.Dismiss`. Record: whether
   `MessagePending` fired about once per second throughout; whether `RetryRejectedCall` fired.
   Repeat with no posted messages (does it ever fire on its own?).
4. **Kill behind a dialog.** As 3, then kill the child with the dialog up. Record: whether the
   dialog stays, whether SolidWorks answers a new client before and after `Dialogs.Dismiss`.

Decision: if a held document closes within about a minute of the kill, §7.4's order stands and
Phase A's replay closes it; if it never closes until SolidWorks restarts, the outcome is
`left_open` and Phase A's acceptance takes that path. If `MessagePending` fires reliably with
posted messages, §7.3's refinement is allowed; otherwise the rule stays "suspend every deadline
while a dialog is up".

### 2 — Undo

Questions: whether `IModelDocExtension.StartRecordingUndoObject` / `FinishRecordingUndoObject2`
(named) from an out-of-process client give one undo step that `EditUndo2` reverts; whether
recording survives graphics/FeatureManager updates off and `CommandInProgress`; whether the undo
list (names) can be read out of process; which user edits move the update stamp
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

Method: dirty each fixture through the API, SaveAs-copy it to `C:\SwAgentSpikes\backup\`, then read
path, title, `GetSaveFlag` and references. Try `File.Copy` over, and `File.Delete` of, an open
document's file; record the error. Close → replace with an earlier copy → reopen, then open the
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

Method: open the fixture part hidden and read-only (as `HiddenDoc`). **(user)** opens the same
part from File > Open, then the assembly. Record what the user sees, `GetReadOnlyState`, and what
`QuitDoc` does afterwards. For the race: the spike holds `DocumentVisible(false)` for 30 s while
**(user)** double-clicks a different fixture in Explorer; record whether it opened invisible.

Decision: whether open-use-close needs extra guards; the shortest safe visibility window; input for
the later cache (§8.3).

### 6 — Input hold-off

Questions: whether a worker-owned input-blocking window, or a low-level hook filtered to SolidWorks
windows on its own message-loop thread, keeps the user out of SolidWorks during act, leaves other
apps untouched, lets SolidWorks' own dialogs be answered, and vanishes when the worker is killed.

Method **(user)**: the spike turns each mechanism on for 30 s; the user tries to click and type in
SolidWorks, in another app, and in a `SendMsgToUser2` dialog raised meanwhile. Then the spike's
process is killed with the hold-off on, and the user checks SolidWorks takes input again.

Decision: which mechanism §8.4 uses, or the stamp-diff fallback.

### 7 — Bridge start and shim life from WSL

Questions: whether a shim launched through WSL interop starts the bridge through a scheduled task,
detached, with the user's interactive non-elevated token, without holding the interop call or its
stdio; which trigger works under Native AOT; whether the Windows shim exits when its WSL client
dies.

Method: a stand-in "bridge" (a console app that logs its parent, token elevation, session id and
working directory, then waits) registered as an on-demand task from explicit XML (§6.4 settings).
A Native AOT stand-in "shim", started from WSL, triggers it (a) through the Task Scheduler COM API
and (b) through `schtasks /run` started detached. Record whether the WSL command returns at once,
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
   code is merged.
2. Every spike's finding answers every question listed for it, with evidence from SolidWorks 2024.
3. Every fallback taken is reflected in `DESIGN.md`, and §20's open questions are updated.
4. No spike left SolidWorks in a changed state for the user: each run ends with `Snap.Of` equal to
   its start, or says why not.
