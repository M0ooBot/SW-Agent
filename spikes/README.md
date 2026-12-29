# Spikes

Throwaway Phase 0 code (`SPEC/00-phase0-spikes.md`): not product code, no tests, frozen or deleted once the
phase that needed it has shipped. The findings go in `docs/spikes/NN-<name>.md`, written after a real run.

| Folder | What |
|---|---|
| `Common/` | The harness every spike uses: `SwSession` (start / attach / stop, own instance only), `Sta` (STA with a Win32 message pump and a logging `IMessageFilter`), `ChildProcess` / `ChildProtocol` (worker child over stdin/stdout JSON lines), `Fixtures`, `Dialogs`, `Snap`, `JsonLog`, `HiddenOpen` (HiddenDoc's open), `Restore` / `PendingRestore` (giving back what a spike changed in its SolidWorks), `ModelReads` / `ModelEdits` (spikes 2 and 3) |
| `Spike01.KillMidCall/` | Spike 1, the parent: starts SolidWorks, builds fixtures, runs steps 1–5, kills the worker |
| `Spike01.Worker/` | Spike 1's worker child: attaches to the parent's SolidWorks and makes the calls that get killed |
| `Spike02.Undo/` | Spike 2: named undo recordings, the undo list's API routes, what moves the update stamp |
| `Spike03.SaveAsCopy/` | Spike 3: SaveAs copies of dirty documents, replacing an open document's file, `ReloadOrReplace` |
| `Spike04.UserBusy/` | Spike 4: every user-busy detection route polled while you sit in a sketch, a PropertyManager, Measure, a dialog |
| `Spike05.HiddenDocs/` | Spike 5: hidden, read-only opens in the spike's SolidWorks, with terminal prompts for the steps you do in it |
| `Spike06.HoldOff/`, `Spike06.Worker/` | Spike 6: the parent (prompts, kills, CommandInProgress) and the worker that holds input off (blocking window, low-level hooks, or both as the product will: `product`, the re-run's part D) |
| `Spike07.Bridge/`, `Spike07.Shim/`, `Spike07.Shared/`, `Spike07/` | Spike 7: the stand-in bridge (started by a scheduled task), the Native AOT stand-in shim, what they share, and the scripts (`spike07.ps1` on Windows, `spike07_wsl.py` in WSL) |
| `Spike08.WslPaths/` | Spike 8: fixtures made and measured on C:\ and under `\\wsl.localhost\...` |
| `Spike11.Safety/` | SPEC/11 S0: the #26 read-crash fixture and its isolation (`s0a`, `s0a-advise`, `s0a-simple`), the save/close veto (`s0b`), hidden STEP export (`s0c`) and lightweight reads (`s0d`); refuses to run while another SolidWorks is open. Findings: `docs/spikes/11-*.md` |
| `Spike12.ChangeNotices/` | SPEC/12: can a checked write re-read only the open documents that raised a change notice or whose stamp, save flag or configuration moved? A second process changes generated parts, assemblies, drawings; the parent subscribes and compares with the worker's own full read. Needs the whole repository (it compiles against `SwAgent.Host`). Running it: below |
| `Spike13.Refusals/` | The live facts behind three refusals of checked writes (`docs/spikes/checked-write-refusals.md` section 6); `<2024\|2026> [--only ...] [--hand]`. Holds the measuring lock while it runs. `end_to_end.py` there drives the product through a test-instance bridge: a first save beside an open assembly and drawing, and a real checkpoint of a part with suppressed features |
| `Spike14.CloseCrash/` | The SolidWorks 2024 fault on closing a mated assembly and its drawing while an application event sink is advised (`docs/spikes/14-sw2024-mate-close-crash.md`): the out-of-process driver (`run.py` for sessions; it drives only a SolidWorks a run started), the same build through a test instance (`agent.py`) and the live checks (`live.py`). Holds no lock itself |
| `Spike15.SketchLinks/` | What SW-Agent's part content read makes of sketches from Convert Entities, Offset Entities and Intersection Curve, across builds (`--host <label>=<SwAgent.Host.dll>`): changes it must see, states it must not, and its cost. The caller holds the measuring lock. Findings and what was not tried: `docs/spikes/15-sketch-links.md` |
| `Spike16.SaveVeto/` | Saves reported as copies after a refused save (`docs/spikes/16-save-veto-state.md`): the out-of-process driver with its own document sink (`run.py` for step lists; it drives only a SolidWorks a run started) and SW-Agent's own routes through a test instance (`live.py`). Holds no lock itself |
| `FixtureTool/` | Builds the fixtures on their own (`create`), and the older-version part in a SolidWorks 2024 session (`older-part`) |
| `run.ps1` | Copies this folder to `C:\SwAgentSpikes\src`, builds there, runs one program |

The spikes do not inherit the product's build settings: `Directory.Build.props`, `Directory.Build.targets`,
`Directory.Packages.props` and `.editorconfig` here stop MSBuild's and the editor's walk up the tree.
They build against the SolidWorks **2024** interop (`SOLIDWORKS (2)\api\redist`) and drive **2026**.

## Safety rules the harness enforces

- **Every SolidWorks it starts has a temporary folder of its own**, a new one under `C:\SwAgentBuild\temp`, in the user's
  environment with only `TEMP` and `TMP` replaced; the spike's own processes use it too while that SolidWorks runs. It is
  removed once that SolidWorks has ended, and left (and named in the log) otherwise. The user's temporary folder is not touched.
- **It never touches a SolidWorks it did not start.** `SwSession.Start` records the PID it launched, with the
  process's start time and image path, under `C:\SwAgentSpikes\state\owned\`. Attach, stop, and both dialog
  calls check that record first and refuse any other PID (also a reused one).
- **If any SolidWorks is already running, it stops before launching anything** and lists them, asking you to
  close them yourself. Only the explicit flag `--run-beside-existing-solidworks` (your confirmation) lets it run
  beside them; it then still touches only its own instance, by PID.
- **It never closes, saves or discards a document it did not make.** Only documents under
  `C:\SwAgentSpikes\fixtures\` (and a fresh folder FixtureTool was told to fill), and untitled documents it made
  itself in that very SolidWorks, are the spike's. If anything else is open in the spike's SolidWorks (for instance a file of yours
  that an Explorer double-click sent there), the spike stops, lists it in the terminal and asks you to save and
  close it yourself; it does not close, exit or kill that SolidWorks until you have. If it cannot read which
  documents are open (SolidWorks not answering, or not saying), it treats that as "maybe yours" and asks too: to
  click OK on the spike's own box if that is what holds SolidWorks, otherwise to close that SolidWorks yourself.
  **Please do not open SolidWorks files while a spike runs.**
- It never answers a SolidWorks dialog. The one exception is the box the spike itself raises, whose text reads
  "SW-Agent spike: do not answer": it is closed by posting a message to that box (no keys, no mouse, no focus). In
  SolidWorks 2026 that box is a task dialog, whose text no control holds: the spike reads it through UI Automation
  and presses OK with `TDM_CLICK_BUTTON`; a classic message box is read from its controls and gets `WM_COMMAND`.
- At the end, and on Ctrl+C or a failure, it closes the SolidWorks it started: its own box first if one is up,
  then its own documents without saving, then it ends that idle process by killing it, never `ExitApp` first (a
  SolidWorks that exits saves its toolbar layout into your profile, and one killed while it saves leaves it
  inconsistent; DESIGN.md §7.3). Graceful-only qualification runs call `ExitApp` from an empty inventory instead. A second Ctrl+C abandons the run at once, and then nothing more is printed: the
  SolidWorks it started may be left running (see the next point). Otherwise the last line in the terminal says
  whether a SolidWorks started by the run is still running, and its PID. Fixtures and logs stay in
  `C:\SwAgentSpikes\`.
- **The spikes folder is provably the spikes' own.** `C:\SwAgentSpikes` (or the folder in `SWAGENT_SPIKES_ROOT`)
  carries a marker file, `.swagent-spikes-root`, which the programs and `run.ps1` write only into a folder that is
  missing, empty, or holds nothing but `run.ps1`'s own copy in `src`. A non-empty folder without the marker is
  refused, and so is one that holds anything besides `state`, `runs`, `fixtures` and `src`; every spike
  process checks this, the workers included. So the variable can never point the spike at a folder of yours, even
  one that happens to have a `fixtures` folder.
- If a SolidWorks it is starting fails to come up, the spike ends it at once only if it never registered and
  never showed a window (nothing can be open in it). Otherwise it treats it like any other instance it stops: it
  closes it only if it can read that nothing of yours is open, and asks you otherwise. A start that times out
  while SolidWorks shows a window (a licence or recovery dialog) is left for you, and the message says so.
- **Whatever a spike changes in its SolidWorks, it gives back, and checks.** Document visibility (a hidden open),
  CommandInProgress, a view's graphics updates, the feature tree, an input hold-off: each is given back in the same
  step, read back, retried for up to 10 minutes while SolidWorks is busy, and if it still cannot be, the spike prints a
  **WARNING** naming the PID and what that SolidWorks will now do wrong, and **the run stops there** (then the stop
  announcement, if you were involved): no further step, least of all one of yours, runs in a SolidWorks left wrong. A
  second Ctrl+C gives it a last bounded try first, and warns the same way if that is not enough.
- Worker children are in a kill-on-close job, so they die with the spike. **If the spike itself is killed** (the
  terminal closed, a second Ctrl+C), the SolidWorks it started is left running: its PID is in the log
  (`start.ready`) and in `C:\SwAgentSpikes\state\owned\`. Please look at it, save anything of yours, and close
  it yourself; until then the next run refuses to start (it sees SolidWorks running).

## Running spike 1

Close every SolidWorks first (or plan to pass `--run-beside-existing-solidworks`). Then, from a **Windows
terminal** (PowerShell), with `<repo>` the path of this repository as Windows sees it
(`\\wsl.localhost\Ubuntu\home\...\SW-Agent`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike01
```

or from **WSL**, in the repository:

```bash
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w spikes/run.ps1)" -Spike spike01
```

Program options follow the named ones, as typed (`--help` lists them), for example from a PowerShell prompt:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike01 --steps 4,5 --dialog-seconds 30
```

(also checked: the same through `& <script> ...` and from WSL; a comma list such as `4,5` reaches the program as
`4,5`). `-BuildOnly` copies and builds without starting anything. The copy goes to `C:\SwAgentSpikes\src` only
(mirrored, so the script refuses a folder that holds anything but an earlier copy). Running from a Windows
terminal is preferred: a run started from WSL lives under the WSL session, and closing that terminal ends the
spike.

Output: JSON lines on the console and in `C:\SwAgentSpikes\runs\<run>\spike01.jsonl`; the summary the finding
quotes is `C:\SwAgentSpikes\runs\<run>\spike01-summary.json`; the fixtures are in
`C:\SwAgentSpikes\fixtures\<run>\`. Exit codes: 0 done, 1 failed, 2 bad arguments, 3 refused because another
SolidWorks is running, 130 cancelled.

## What appears on screen, and for how long

Expect **40 to 60 minutes** when SolidWorks answers promptly after each kill, which is the usual case.

It takes longer only if SolidWorks stops answering after kills, and then **it needs you**: a SolidWorks that
does not answer cannot be restarted without you, because the spike cannot see whether a document of yours is open
in it. Each time that happens (after step 2's 10-minute wait for an answer at one of its nine kill points, or
after step 5's), the spike **stops and asks you in the terminal to close that SolidWorks**, waits until you have,
then starts a new one and goes on. Apart from those waits, the longest a run can take is **about 4 hours**: all
nine kill points of step 2 waiting their full 10 minutes (each after up to 3 short retries of a kill that missed
its call) plus a restart, step 3's two kill variants each retrying for 15 minutes, and step 5 waiting 10 minutes.
`--probe-limit-minutes`, `--hold-minutes` and `--uncounted-retries` shorten these bounds. Anything else the
spike asks in the terminal also waits until it is done.

Please do not type or click in SolidWorks while it runs, and leave its message boxes alone: a key pressed while a
box has focus can answer it.

| When | On screen | How long |
|---|---|---|
| Start | **SolidWorks 2026** starts **minimised** and should not take the focus (`SW_SHOWMINNOACTIVE`; whether SolidWorks honours it is one of the things logged). Its splash screen may still show briefly. A taskbar button appears. | 0.5–2 min |
| Fixtures | Inside the minimised SolidWorks, parts, an assembly and a drawing are built and closed; then the heavy part is built at growing sizes (up to 5) until its open takes about 3 s, each size rebuilt, saved, closed and reopened. Nothing should come forward. | 5–12 min |
| Restart | SolidWorks closes and starts again, minimised (also whenever a step could not leave it clean). | about 1 min each, up to 5 |
| Step 1 | The heavy part is opened (hidden, then visible) and rebuilt, ten times each, inside the minimised window. | 3–8 min |
| Step 2 | Nine trials (each repeated up to 3 times if the call finished before the kill): a worker opens or rebuilds the heavy part and is killed; a new worker checks SolidWorks answers and closes what was left. | 10–20 min usually; up to about 2.5 hours if SolidWorks stops answering after every kill, plus your time closing it each time |
| Step 3 | Three times: the assembly is opened hidden by a worker; twice that worker is killed and another tries to close the documents every 10 s, for up to 15 minutes each. | 2–3 min usually; up to about 40 min |
| Step 4 | A SolidWorks message box, **"SW-Agent spike: do not answer…"**, appears three times and stays **about 60 s** each time; the spike closes it itself. It belongs to the minimised SolidWorks and may or may not show over your other windows (logged). | about 3.5 min |
| Step 5 | The same box for **about 40 s** (its text says so), while the worker that raised it is killed; the spike closes it. | about 1 min; up to about 12 min, plus your time if SolidWorks stops answering |
| End | SolidWorks closes. | under 1 min |

If the spike cannot close its own box (the log says why), it prints a request in the terminal to click **OK** on
that box, and only that one, and waits for it (up to 15 minutes during a step; at the end, until it is done).

## Running spike 8 (WSL filesystem paths)

No step needs you; it only needs a folder on the WSL filesystem that the spike may write into. Make it from WSL and
pass its Windows path:

```bash
mkdir -p ~/SwAgentSpikes
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w spikes/run.ps1)" -Spike spike08 --wsl-root "$(wslpath -w ~)\SwAgentSpikes"
```

(or from a Windows terminal: `run.ps1 -Spike spike08 --wsl-root \\wsl.localhost\Ubuntu\home\<you>\SwAgentSpikes`). The
spike makes a new folder `<wsl-root>\<run>\` and writes only there; it is claimed as the spike's own, also through its
`\\wsl$\...` spelling. The C:\ twin is `C:\SwAgentSpikes\fixtures\<run>\`. Options: `--repeats N` (default 3),
`--call-timeout-minutes M` (default 5), and for the follow-up re-run (P8-3): `--order` (the locations in the order
measured, default `c,wsl,wsl-alias`), `--fixtures per-location` (each location gets its own fixtures, built through its
own spelling in its own fresh folder just before it is measured: `<run>\wsl\` and, through `\\wsl$\`, `<run>\wsl-alias\`;
nothing of a later location exists yet when an earlier one is built and measured) and `--unique-names` (fixture file
names prefixed with the run and the location, so no other folder holds a file of the same name). The follow-up runs:

```bash
powershell.exe ... -Spike spike08 --wsl-root "$(wslpath -w ~)\SwAgentSpikes" --fixtures per-location --order wsl-alias,wsl,c
powershell.exe ... -Spike spike08 --wsl-root "$(wslpath -w ~)\SwAgentSpikes" --fixtures per-location --order wsl,wsl-alias,c
powershell.exe ... -Spike spike08 --wsl-root "$(wslpath -w ~)\SwAgentSpikes" --fixtures per-location --order wsl,wsl-alias,c --unique-names
```

Every SolidWorks session logs its referenced-document search settings first (`searchSettings`: "search file locations
for external references", the Referenced Documents folders, "exclude active folders and recent save locations", ...),
every open names its load warnings (`warningNames`, and an `open.idMismatch` event for each IdMismatch), and each
location's `location.begin` lists the other folders under the fixtures root and `--wsl-root` that hold files named like
its components (`sameNamedElsewhere`). With `--fixtures per-location` a run builds three fixture sets and starts SolidWorks
six times: plan about 8–10 minutes (the three re-runs took 8, 8 and 7.5). The WSL distro must be running for the whole run (it is, while a WSL terminal
is open).

What it does: builds the fixtures (light ones: the heavy part is a single 20 x 20 pattern) on C:\ and then, in a fresh
SolidWorks, on WSL (if SolidWorks cannot save them on WSL, that is logged and the C:\ files are copied there whole);
then for C:\, WSL, and WSL through `\\wsl$\`, each in a fresh SolidWorks (the locations hold files of the same names;
nothing one location opens is in the session of another), for the part, the assembly (whose components live in the same folder) and the
drawing: open (for the assembly, after reading the references its file stores), list the assembly's components
(which files it loaded), rebuild, save after a custom-property change,
SaveAs to a new name, close, reopen the SaveAs copy, then two more open / rebuild / close cycles for timings. An 8 MB
scratch file written and read on each location gives a plain-I/O baseline. Every result is an `op` event in
`C:\SwAgentSpikes\runs\<run>\spike08.jsonl`; `spike08-summary.json` has the medians per location and as multiples
of C:\'s. The fixtures stay on both locations afterwards (delete the WSL folder yourself once the finding is written).

| When | On screen | How long |
|---|---|---|
| Start | **SolidWorks 2026** starts **minimised** (as in spike 1). | 0.5–2 min |
| Fixtures | Built inside the minimised SolidWorks, on C:\ and then (after a restart) on WSL. Nothing should come forward. | 3–8 min |
| Restart | SolidWorks closes and starts again, minimised: before the WSL fixtures and before each location's measurements. | about 1 min each, 4 times |
| Measurements | Documents open, rebuild, save and close inside the minimised window: with the defaults 27 cycles (3 locations x 3 documents x 3 repeats) and 9 reopens of SaveAs copies. If SolidWorks shows a box for a WSL path (an error it does not report silently), the spike never answers it: after `--call-timeout-minutes` it stops measuring and, at the end, asks you to look at that SolidWorks. | 3–12 min |
| End | SolidWorks closes. | under 1 min |

## Running spike 5 (hidden documents and the user)

**This spike needs you all the way through**, at the terminal and at the spike's SolidWorks; plan **20–40 minutes**.
Start it from a **Windows terminal** (you will type answers into it; the spike refuses to start when its input is
redirected, and stops if the input ends, since an ended input is never taken for Enter):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike05
```

Options: `--parts A,B,C,D` (default `A,B,C`; part D runs only when named), `--race-seconds S` (default 30),
`--busy-seconds S` (default 10, part D3). The terminal shows only instructions and
questions; the JSON log goes to `C:\SwAgentSpikes\runs\<run>\spike05.jsonl`, the summary to `spike05-summary.json`.

Every step of yours is printed as **"your step"**: do it in the spike's SolidWorks (its PID is given; it is the
SolidWorks 2026 the spike started, minimised, so bring it up yourself from the taskbar), press Enter, then type one
line on what you saw (messages, the title bar, windows that opened or closed) and Enter. Open only the files the spike
names (its own test files under `C:\SwAgentSpikes\fixtures\<run>\`) and none of yours. **Before the spike closes or
QuitDocs anything, it says so and waits for Enter**, so nothing closes under your hands; please keep your hands off
SolidWorks from then until it asks for you again. If a file of yours is open in its SolidWorks, it closes nothing and
asks you to save and close yours first.

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | SolidWorks 2026 starts minimised, builds the test files, restarts. Nothing to do yet. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| A | spike, then **you** | The spike opens `part.SLDPRT` hidden and read-only (nothing appears). You: File > Open that part and note the title bar; then make one small change (rename a feature), Ctrl+S, note what SolidWorks says; then File > Open `assembly.SLDASM`. The spike announces QuitDoc on the part; Enter; it QuitDocs; you say what changed. It announces closing its test files; Enter. | 5–10 min |
| B | spike, then **you** | The spike opens the assembly hidden (nothing appears). You: File > Open `part-b.SLDPRT`, make one small change (rename a feature), Ctrl+S, note what SolidWorks says. The spike announces QuitDoc on the assembly; Enter; you say what changed. Then the close, announced. | 5–10 min |
| C (a) | **you** | After your Enter the spike hides every new document in its SolidWorks for **30 s**, counting down in the terminal; within them, File > Open `part-b.SLDPRT`. Visibility is given back when the countdown ends, and on Ctrl+C. A second Ctrl+C gives it back too, but waits at most 30 s for SolidWorks; if that is not enough (SolidWorks busy behind a box), the spike prints a **WARNING** that files opened in that SolidWorks may open invisibly, with its PID: save your work in it and close it. A restore that fails after the countdown, or after one of the spike's hidden opens, ends the run there: the **WARNING** first, then the stop announcement. | 2–3 min |
| C (b) | **you** | Open a File Explorer window at the fixtures folder yourself; Enter; within the next **30 s** double-click `heavy-20x20.SLDPRT`. The spike records which SolidWorks received it. If it went to another version or a new SolidWorks, the attempt is discarded: close that SolidWorks yourself (the spike never touches it), set `.SLDPRT` to open with SolidWorks 2026 (Open with > Choose another app > SOLIDWORKS 2026, Always), and answer y to repeat (up to 3 attempts). | 2–10 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

### Part D (the follow-up, P5-6)

Part D answers what P5-1, P5-2 and P5-5 wait for (`docs/spikes/05-hidden-docs.md`). Run it on its own; plan
**30–40 minutes**, of which about 20 need you:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike05 --parts D
```

(With A, B or C in the same run, part D first restarts SolidWorks, so it always starts in a fresh session; you then
bring the new one up again.) The summary's `partD.answers` holds the fields each question is decided on; the full
reads are beside it, and every step is in `spike05.jsonl`.

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | As above. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| D2 | spike | It says it starts; Enter. It opens the assembly, the in-context part and the drawing hidden, one at a time, lists what each loaded against the files each depends on, and closes them. Nothing appears. | 1–2 min |
| D1 | **you**, then spike | Enter: new documents are hidden for **30 s** (counted down); within them, File > Open `part-b.SLDPRT`. Then, for each invisible document (yours, and one or two the spike makes; one of them flashes up and hides again, announced): Enter, the spike makes it visible, you say whether a normal window appeared. | 5–8 min |
| D3 | **you** | File > Open in SolidWorks, click `part-b.SLDPRT` once (do NOT click Open), back to the terminal, Enter; when the terminal prints **>>> NOW: click Open <<<**, click Open in SolidWorks' box once and wait (SolidWorks is busy for about 10 s). One question. If part-b is open but invisible, you File > Open it again and say what appears. | 3–5 min |
| D4 | **you** | File > Open `part.SLDPRT` (the spike holds it hidden, read-only); Enter, the spike tries to make it writable (if SolidWorks shows a message, click its OK and say what it said); you read the title bar, rename the named feature to `D4Saved`, Ctrl+S, and say what happened (if Save As opens: Cancel). | 3–5 min |
| D5 | **you** | Rename a second named feature to `D5Unsaved` (do **not** save), File > Open `assembly.SLDASM`, note what the assembly shows. The spike announces QuitDoc on the part; Enter; you compare the assembly with before. Then the close, announced. | 3–5 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

## Running spike 2 (undo)

With the default `--edits both` **it needs you** for about 15 minutes of its run (plan **30–45 minutes** in all);
with `--edits api` it runs alone (**15–25 minutes**) and nothing of yours is asked. Start it from a **Windows
terminal** (with you involved it refuses redirected input, as spike 5 does):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike02              # with you
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike02 --edits api  # alone
```

Options: `--parts R,U,T,S` (default all, run in that order), `--edits api|user|both` (default both),
`--user-edits a,b,...` (only these of part U's edits by you; alone it means `--parts U --edits user`; names:
`nothing`, `rotateView`, `select`, `rename`, `customProperty`, `suppress`, `unsuppress`,
`dimensionWithoutRebuild`, `dimensionWithRebuild`, `addSketch`, `rebuild`, and `undoAfterSave`, which runs only
when named: see "Ctrl+Z after a save" below),
`--call-timeout-minutes M` (default 5), `--interop-only` (only the offline search of the 2024 and 2026 interops for
undo-list members: no SolidWorks, seconds; written to `spike02-interop.json`). Log: `C:\SwAgentSpikes\runs\<run>\spike02.jsonl` (also on the console
with `--edits api`); summary `spike02-summary.json`.

What it does, all on the ten-feature test part `part.SLDPRT` (and `part-b.SLDPRT` in T), reopened from disk
before every scenario so each starts with an empty undo list:

- First, every API member that could read the undo list: by reflection over the interop it is built against (2024),
  over SolidWorks 2026's own interop (`SOLIDWORKS (3)\api\redist`, loaded in an isolated load context; with the
  members of `ISldWorks`, `IModelDoc2`, `IModelDocExtension` and `IFeatureManager` that 2024 lacks), and from the
  running SolidWorks' own type information for `ISldWorks`, the part and its `ModelDocExtension` (`undoApi`).
- **R**: `StartRecordingUndoObject` / `FinishRecordingUndoObject2("SW-Agent: spike 2 <edit> <mode>")` around 5 edits
  (rename a feature, change the first extrude's depth by 5 mm, a sketch and boss, a custom property, all four at
  once) in 5 modes (plain; `EnableGraphicsUpdate` and `EnableFeatureTree` off; `CommandInProgress`; both; and
  unrecorded, the control): 25 scenarios. Each ends with one `EditRebuild3` inside the recording, then
  `EditUndo2(1)` until the part reads as before (tree, the depth, the property), at most 5 times (`R.scenario`:
  `undosToGetBack`). With you, one recorded change first, and you read SolidWorks' own undo list.
- **U**: update stamp, feature count and save flag before and after each edit, **each on the part freshly opened from
  disk** (so every edit's save flag is seen; "unsuppress" starts from `part-suppressed.SLDPRT`, a SaveAs copy with the
  cut suppressed, made once): 13 made by the API (nothing, rename, custom property, suppress, unsuppress, depth
  without and with rebuild, `EditRebuild3`, `ForceRebuild3`, a sketch, select a plane, clear the selection, rotate the
  view), then 11 made by you (`U.edit`, each with `by`: `api` or `user`).
- **T**: recorded, then unrecorded (the control), twice each, on a freshly opened pair (part, then part-b, so part-b is
  active): the first extrude's depth 5 mm deeper and rebuilt on both, inside recordings open on both at once; then
  undo the part (not active) and then part-b, or, in the second pair, part-b (active) and then the part; each without
  activating it first, then (if that did not change it) after `ActivateDoc3`. Every undo reads both documents before
  and after, so the log says which one it actually changed (`T.result`: `targetChanged`, `otherChanged`).
- **S**: recorded, then unrecorded (the control), on a freshly opened part each time: the depth 5 mm deeper and rebuilt,
  then nothing (the control), `EditRebuild3`, `ForceRebuild3`, a switch to a new configuration and back, or a save
  (the last; it writes the test part), then undo until the part reads as before (`S.result`). (The first run's S
  and T used a rename, which no undo reverts, so they could not answer.)

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | SolidWorks 2026 starts minimised, builds the test files, restarts. | 4–10 min |
| Introduction | **you** (not with `--edits api`) | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| Before the spike works alone after you | **you** | It says what it will do (it closes its test documents without saving and reopens them) and waits for Enter; keep your hands off SolidWorks until it asks for you again. | a moment, 3 times with the defaults |
| R (with you) | spike, then **you** | One recorded change; you open the small arrow next to Undo, type its entries, press Esc. | 2 min |
| R | spike | The part opens, changes and closes 25 times in the SolidWorks window (visible if you brought it up). | 3–6 min |
| U (API) | spike | 13 edits, the part reopened before each. | 1–2 min |
| U (you) | **you** | 11 small edits, one per prompt, each on the part just reopened (look, rotate the view, select a face, rename a feature, add a custom property, suppress a cut, unsuppress it in the suppressed copy, change the first extrude's depth to 30 without and then with Ctrl+B, add a sketch, Ctrl+Q); **do not save**. Then the undo list again. | 10–15 min |
| T, S | spike | Two parts open, four times; then the part ten more times, the last two saved. | 3–6 min |
| End | spike | It announces closing its SolidWorks (Enter, if you were involved); SolidWorks closes. | under 1 min |

**Re-running single edits.** For example the two dimension edits only (about 15 minutes, 5 of them yours):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike02 --user-edits dimensionWithoutRebuild,dimensionWithRebuild
```

The dimension edits go through SolidWorks' small **Modify** box, not the Boss-Extrude PropertyManager (Edit Feature):
double-click `Boss-Extrude1` in the tree (fallbacks: double-click the block's face; right-click the Annotations
folder > Show Feature Dimensions), double-click the depth number, type 30, click the **green check in the Modify box**;
then nothing else (`dimensionWithoutRebuild`: no Ctrl+B, no Rebuild button, no Edit Feature; afterwards one question:
did the model update by itself?) or Ctrl+B (`dimensionWithRebuild`). The prompt says how to leave the PropertyManager
if it opens anyway (the red X at its top). Each `U.edit` now also logs the depth the API reads before and after
(`probeMmBefore` / `probeMmAfter`), so a value typed into the wrong dimension shows. The undo-list question at the end
of part U is skipped in such a re-run.

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | SolidWorks 2026 starts minimised, builds the test files, restarts. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| Before your edits | **you** | It says it reopens its test part for each edit; Enter; hands off until the next prompt. | a moment |
| U (you) | **you** | Per edit: the part reopens; follow the numbered steps; Enter; one line on what you saw (and, without the rebuild, one more answer). | 2–3 min per edit |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

**Ctrl+Z after a save (P2-4, `--user-edits undoAfterSave`).** About **10–15 minutes**, 3–5 of them yours:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike02 --user-edits undoAfterSave
```

The spike first makes a plain copy of its test part, `part-undo-after-save.SLDPRT` (in the run's fixtures folder), and
opens it; you save that copy, never the test part the other steps use. Three prompts, the spike reading the part
between them: rename a feature (click the named feature in the tree once, F2, type `UserRenamed`, Enter); save
(click an empty spot of the graphics area's background, Ctrl+S; if a box appears, remember its text and click the
button that goes on saving); undo (click the background again, Ctrl+Z once). Then two questions: did the name go back,
and did SolidWorks show any message. Each read (before, after the rename, after the save, after the Ctrl+Z) logs the
update stamp, feature count, save flag, feature names, the copy's write time and size, and `GetRunningCommandInfo`
(`U.undoAfterSave.read`); the result is a `U.edit` with `edit: "undoAfterSave"` (`nameBackAfterUndo`,
`fileWrittenBySave`, `fileWrittenByUndo`, and the stamp and flag moves by the undo).

| When | Who | What you do | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | Nothing: SolidWorks 2026 starts minimised, builds the test files, restarts. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| Before your edit | **you** | It says it reopens its test part; Enter; hands off until the next prompt (it saves the copy and opens it). | a moment |
| Rename | **you** | In the tree, click the feature the prompt names once, press F2, type UserRenamed, press Enter; Enter here. | 1 min |
| Save | **you** | Click an empty spot of the background in the graphics area, press Ctrl+S; Enter here. | under 1 min |
| Undo | **you** | Click the background again, press Ctrl+Z once; Enter here. Then two one-line questions. | 1–2 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes (the copy's undo is not saved). | under 1 min |

## Running spike 3 (SaveAs copy and replace)

No step needs you; plan **10–20 minutes**. From a Windows terminal or WSL:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike03
```

Options: `--steps A,B,C,D,E,F,G` (default all, in that order), `--call-timeout-minutes M` (default 5). Log on the console and in
`C:\SwAgentSpikes\runs\<run>\spike03.jsonl`; summary `spike03-summary.json`. Every file it writes or deletes is
under this run's own folder `C:\SwAgentSpikes\fixtures\<run>\` (checked before each; anything else, other runs'
fixtures included, is refused): its `earlier\` (whole-file copies of the test files, made while nothing is open),
`backup\` (the SaveAs copies) and `replace\` (a changed part, for D) subfolders. SPEC/00 (amended) puts the SaveAs copies there
too, not in `C:\SwAgentSpikes\backup\`: the spikes root may hold only `state`, `runs`, `fixtures` and `src`.

- **A**: dirties the part (a custom property and the first extrude's depth), the assembly (a custom property, and one on
  `part-b` through it), the drawing, and a new untitled part, then `SaveAs3(..., Copy | Silent)` each into `backup\`;
  path, title, `GetSaveFlag`, references and every test file on disk are read before and after (`A.result`); then
  each copy is opened hidden to see that it holds the unsaved state.
- **B**: with the part open four ways (visible, read-only, hidden as HiddenDoc opens, and only as a component of the
  open assembly), copies its earlier copy over its file and deletes it; each error is recorded, and a deleted file is
  put back (`B.result`).
- **C**: saves a change to the part, opens the part, the assembly and the drawing, closes all three, replaces the
  part's file with its earlier copy, reopens all three, rebuilds (`EditRebuild3`) and reads their errors (`C.result`).
- **D**: with only the assembly open, `ReloadOrReplace` read-only on the part, its file replaced, reloaded writable;
  then the same with `SetReadOnlyState(true)` as the toggle (`D.route`).
- **E** (follow-up re-run, P3-3): which API edit sets the drawing's save flag: a custom property (the control), a note
  (`InsertNote`), the sheet's scale (`Sheet.SetScale`), the first view moved 10 mm, and `SetSaveFlag`, each on the
  drawing freshly opened (`E.probe`); then A's SaveAs copy of the drawing dirtied by the first real edit that set the
  flag, and the copy reopened hidden (`E.result`).
- **F** (follow-up, §12.8 "Parents"): with only the assembly open, edits of its own, unsaved: a custom property and a
  coincident mate between the far face of the part's first extrude and part-b's first plane (part-b moves to the
  extrude's depth); then the part released (`ReloadOrReplace` read-only), its file replaced by the version with the
  other depth, reloaded; the assembly's property, mates (with the faces they hold) and part-b's position are read after
  the reload, after `EditRebuild3`, `ForceRebuild3(true)` and `ForceRebuild3(false)`. Then the control: the same mate
  saved in `assembly-mated.SLDASM` (a SaveAs, so the fixture assembly stays as it was), reopened, the same reload and
  rebuilds, and a close and reopen from disk (`F.result`).
- **G** (follow-up, P3-3): the part opened in its own window over the open assembly and dirtied there (the depth at a
  value neither file has, a property), a pre-restore SaveAs copy of it, then the release three ways, each from a fresh
  set-up: `ReloadOrReplace` read-only discarding the changes (the route §12.8 takes), keeping them, and
  `SetReadOnlyState(true)`; only a release that made the part read-only is followed by the file replaced and the part
  reloaded. The part (dirty, read-only, depth, property), its windows and the assembly are read after each call, and the
  pre-restore copy is reopened (`G.result`). The two releases whose effect on a dirty document is unknown run last.

| When | On screen | How long |
|---|---|---|
| Start, fixtures, restart | SolidWorks 2026 starts minimised, builds the test files, restarts. Nothing should come forward. | 4–10 min |
| A–G | Documents open, change, copy and close inside the minimised window, about 20 opens for A–D and 15 for E–G. If SolidWorks shows a box (a file it sees changed under it, say), the spike never answers it: after `--call-timeout-minutes` it stops and, at the end, asks you to look at that SolidWorks. | 3–8 min |
| End | SolidWorks closes. | under 1 min |

## Running spike 4 (user-busy detection)

**It needs you all the way through**, at the terminal and at the spike's SolidWorks; plan **25–40 minutes**. Start it
from a **Windows terminal** (it refuses redirected input):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike04
```

Options: `--states a,b,...` (default `idle,selection,sketch,sketchTool,extrude,measure,options`), `--disturb a,b,...`
(default `sketchTool,extrude,measure`; `none`), `--polls N` (default 10), `--poll-interval-ms MS` (default 500),
`--no-events`, `--call-timeout-minutes M` (default 5). Log `C:\SwAgentSpikes\runs\<run>\spike04.jsonl` (file only);
summary `spike04-summary.json`.

The spike opens its test part `part.SLDPRT` visibly; you work only in it, and do not save. For each state you put
SolidWorks in it, come back to the terminal **without clicking in SolidWorks again** (Alt+Tab or the taskbar), press
Enter, and keep your hands off while it polls every detection route 10 times (about 6 s: `poll` events, each call
timed, and `poll.summary`). A poll SolidWorks does not answer within 20 s is a result (`poll.blocked`): the
terminal then asks you to leave that state. Then the hidden-open test: you start a command, come back, press Enter,
and within a few seconds the spike opens `part-b.SLDPRT` hidden and read-only, reads it and QuitDocs it (that
document only; announced in the step), polling before and after; you say what changed and carry on.

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test part. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; Enter. | 1 min |
| 7 states | **you**, then spike | Idle; a face selected; in a sketch with a circle; the Line tool mid-line; the Extrude PropertyManager with its preview; Measure with a result; Tools > Options open (modal). Each: get there, Enter, hands off for about 6 s, then leave it as the terminal says. | 15–20 min |
| 3 hidden opens | **you**, then spike | The Line tool mid-line, the Extrude PropertyManager, Measure: get there, Enter, watch for a few seconds; say what changed; carry on with the command; leave it. | 6–10 min |
| End | spike | It announces closing its SolidWorks (discarding your changes to the test part); Enter; SolidWorks closes. | under 1 min |

### The re-run P4-7 (`--preset p47`)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike04 --preset p47
```

Plan **35–50 minutes**, you at the terminal and at SolidWorks throughout. Put the terminal **beside** SolidWorks, so
you can read it while SolidWorks is in front. The preset polls eleven states (P4-7 b, c, e), then runs the three
hidden-open tests again (P4-7 a), Measure twice. Options after it override it. New options: `--watch-seconds S` (the
hidden open waits S s after Enter; the preset sets 5), `--lead-seconds S` (timed states, default 8). Every poll now
also records each visible top-level window of SolidWorks with its owner (the main window or not, and its class), its
style and extended style, and the main thread's GUI state (in a menu, the window with the keyboard focus, the mouse
capture), for P4-8.

Two kinds of state:

- **Normal** (as before): get into it in SolidWorks, come back to the terminal (click its taskbar button), press Enter,
  hands off for about 6 s.
- **Timed** (`modify`, `rename`, `contextMenu`, `lineWatch`): these would close when you click the terminal, so
  you do it the other way round. Set up if asked, press Enter **first**, then you have **8 s** (counted down in the
  terminal) to click the SolidWorks button in the taskbar and get into the state. **Beep**: the polls start; keep still.
  **Two beeps**: done; come back to the terminal and answer one question.

The hidden-open tests (`--watch-seconds 5`): get into the command, come back, press Enter, then within 5 s click the
SolidWorks button in the taskbar (not inside SolidWorks) and **look at SolidWorks, not the terminal**. At the beep
`part-b` is opened hidden and closed again (well under a second); two beeps when done. Keep watching a few seconds.

| When | Who | What you do | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | Nothing: SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test part. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; place the terminal beside it; Enter. | 1 min |
| `extrudeClosed` | **you** | New sketch on Front Plane with a circle, **exit the sketch**, click the sketch in the tree, Features > Extruded Boss/Base; leave it open; Enter. Then Cancel (red X). | 2 min |
| `massProps` | **you** | Tools > Evaluate > Mass Properties; leave it open; Enter. Then close it. | 1 min |
| `modify` (timed) | **you** | Right-click Annotations in the tree > Show Feature Dimensions; Enter; in the 8 s: taskbar button, double-click a dimension number (the Modify box opens). After: red X in the box; hide the dimensions again. | 2 min |
| `rename` (timed) | **you** | Enter; in the 8 s: taskbar button, click a feature in the tree, press F2 (do not type). After: Esc in the edit box. | 1 min |
| `contextMenu` (timed) | **you** | Enter; in the 8 s: taskbar button, right-click a face. After: Esc. | 1 min |
| `floatPm` | **you** | Right-click a feature > Edit Feature; drag the PropertyManager's tab (2nd tab, top of the left pane) out over the model; Enter. Then dock the PropertyManager back first (drag its tab back to the left pane), then Cancel; if it vanished, Edit Feature again, dock it, Cancel. | 2–3 min |
| `floatTaskPane` | **you** | Open the Task Pane (an icon at the right edge), drag it by its top bar to the middle; Enter. Then dock it back. | 2 min |
| `floatToolbar` | **you** | Right-click the CommandManager's tab row > Toolbars > Standard Views; drag it to the middle; Enter. Then hide it the same way. | 2 min |
| `floatCommandManager` | **you** | Drag the CommandManager by an empty spot in its tab row into the middle; Enter. Then double-click its title bar to put it back. | 2 min |
| `undockFm` | **you** | Drag the FeatureManager's tab (1st tab) out over the model; Enter. Then put it back. | 2 min |
| `lineWatch` (timed) | **you** | Front Plane > Sketch > Line tool (no click yet); Enter; in the 8 s: taskbar button, click once in the view, keep the mouse still and watch the line. After: Esc twice, exit the sketch. | 2 min |
| 4 hidden opens | **you**, then spike | The Line tool mid-line, the Extrude PropertyManager, Measure with a result, Measure again: get there, Enter, taskbar button, watch SolidWorks through the beeps; say what changed (for Measure: is the result still shown, and its title); carry on with the command; leave it. | 10–14 min |
| End | spike | It announces closing its SolidWorks (discarding your changes to the test part); Enter; SolidWorks closes. | under 1 min |

**Your layout:** SolidWorks keeps its layout (floating panes, toolbars) for your own sessions too, so each floating
state's leave step puts it back. If something will not float, or will not go back, say so in the line the terminal
asks for; the run goes on. P4-7 (d), an assembly edited in context and a drawing, is its own preset, `p47d` (below).

### The re-run P4-7 (d) (`--preset p47d`): an assembly and a drawing

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike04 --preset p47d
```

Plan **15–25 minutes**, you at the terminal and at SolidWorks throughout; put the terminal **beside** SolidWorks. The
preset polls six states, as above (every route and the window list, 10 polls each), in the spike's own test assembly
`assembly.SLDASM` and its drawing `assembly.SLDDRW`; no hidden-open test. Every poll in an assembly also reads which
part is being edited in context (`IAssemblyDoc.GetEditTargetComponent`), and in a drawing the active view
(`IDrawingDoc.ActiveDrawingView`). The spike opens the assembly itself before you start; before the drawing states it
**tells you first** that it will open the drawing (visible, in front inside SolidWorks), you press Enter, and it says
"Opened". It closes nothing until the end, then closes everything without saving (announced, as always). The test
files on disk are never changed. `drwSketch` is timed, like `lineWatch`: press Enter first, then you have 8 s.

| When | Who | What you do | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | Nothing: SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test assembly. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; place the terminal beside it; Enter. | 1 min |
| `asmIdle` | **you** | Click an empty white area of the view, Esc twice; Enter. | 1 min |
| `asmEditPart` | **you** | Click the first part in the tree (`part<1>`), then Assembly tab > **Edit Component** (the part turns blue); Enter. Then click Edit Component again to go back. | 2 min |
| `asmMate` | **you** | Assembly tab > **Mate** (paper clip): the Mate panel opens on the left; Enter. Then the red X. | 1 min |
| Drawing opens | **you**, then spike | The terminal says the drawing will open; make sure nothing is going on in SolidWorks; Enter; wait for "Opened". | under 1 min |
| `drwIdle` | **you** | Click an empty white area of the sheet, Esc twice; Enter. | 1 min |
| `drwSketch` (timed) | **you** | Sketch tab > **Line** (no click yet); Enter; in the 8 s: the SolidWorks taskbar button, click once on an empty part of the sheet, keep the mouse still. After: click SolidWorks' title bar, Esc twice. | 2 min |
| `drwDimension` | **you** | Annotation tab > **Smart Dimension** (do not click the sheet); Enter. Then click SolidWorks' title bar, Esc twice. | 1 min |
| End | spike | It announces closing its SolidWorks (discarding any changes); Enter; SolidWorks closes. | under 1 min |

## Running spike 6 (input hold-off)

**It needs you all the way through**, at the terminal, at the spike's SolidWorks, and at **another app of yours**
(Notepad is fine); plan **25–35 minutes**. Start it from a **Windows terminal** (it refuses redirected input):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike06
```

Options: `--parts A,B,C` (default A,B,C; D and E run only when named, see below), `--mechanisms` (default `window,hook`; also `window-unowned`,
`hook-process`), `--seconds S` (default 30, 10–60), `--box-after-seconds S` (default 10), `--kill-after-seconds S`
(default 5), `--call-timeout-minutes M` (default 5). Log `C:\SwAgentSpikes\runs\<run>\spike06.jsonl` (file only,
with the worker's lines); summary `spike06-summary.json`.

The hold-off lives in a worker process (`Spike06.Worker.exe`), never in SolidWorks, and only ever over the spike's
own SolidWorks:

- **window**: an invisible window (alpha 1 of 255) over the SolidWorks main window's visible bounds, owned by it, kept
  directly above it and below every other window (SolidWorks' own dialogs included); it never takes the focus (a
  click on it is swallowed and nothing is activated); the cursor over it shows "not allowed". It does not see keys.
  `window-unowned`: the same, not owned by SolidWorks.
- **hook**: low-level mouse and keyboard hooks, on the worker's own thread, that swallow clicks and the wheel over the
  SolidWorks main window and keys while it has the focus; pointer moves, key releases, modifiers and Alt+Tab, Alt+Esc,
  Ctrl+Esc and the Windows key always pass. `hook-process`: every window of that SolidWorks, its dialogs included.

**The way out in parts A and B:** **Ctrl+Alt+Break** (or Ctrl+Alt+Pause) ends a hold-off at once. (Part D, the
re-run below, has no such key: there it is click SolidWorks, then Esc twice quickly.) (For a window hold-off these
are hot keys Windows must register. If it refuses Ctrl+Alt+Break, because another program holds it, the terminal lists
what was refused before the countdown and says the release key will NOT end that hold-off: only the countdown will.
Ctrl+Alt+Pause is no way out then, since on most keyboards Pause and Break are one key and Ctrl turns it into Break.
The hooks see both keys themselves. A worker that is not per-monitor DPI aware refuses every mechanism, and the terminal says it
skips them.) It also ends by itself after
its time (the worker never holds longer than 60 s, whatever it is asked), when the spike tells it, when the spike
ends or is killed (the worker is in its kill-on-close job, and Windows removes a dead process's hooks and windows),
and on Ctrl+C. If the worker reports it could not remove its hook or window, the spike kills it, and if even that does
not clear it, prints a **WARNING** with the PID and stops.

| When | Who | On screen | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test part. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up; open your other app beside it; Enter. | 1–2 min |
| A, per mechanism (2 by default) | **you** | Enter: the hold-off goes on for **30 s**, counted down here. Click and type in SolidWorks; click and type in your other app; at **10 s** the spike's box **"SW-Agent spike: do not answer (except now: ...)"** appears in SolidWorks: try to click OK on it; at **25 s** the terminal asks you to press **Ctrl+Alt+Break** and says whether it should end the hold-off. If the box is still up afterwards, click OK on it (or the spike closes it). Then four one-line questions. | 3–4 min each |
| B, per mechanism | **you** | Enter: the hold-off goes on (asked for the worker's 60 s cap, so it is surely still on), and **5 s** later the worker is killed (`holdOffActiveAtKill` records that it was). Try SolidWorks: does it take input at once? One question. | 1–2 min each |
| C | **you** | CommandInProgress = true and nothing else while you click, rename a feature, sketch a line, Ctrl+B and **Ctrl+S** (saving the test part is fine); Enter; it is set back. Then a worker sets it and is killed; the terminal says what it reads; you try again; it is set back. | 5–8 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

### The re-run P6-7 (`--parts D`)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike06 --parts D
```

Plan **15–20 minutes** (most of it the spike's own start). It tries the hold-off as SW-Agent will do it (P6-1): the
invisible window over SolidWorks for the mouse, plus a hook that blocks keys while SolidWorks' main window is in
front, on one worker thread (`product` in the log). Its way out (P6-2): **click SolidWorks once, then press Esc twice
quickly** (two presses within 0.5 s, letting go in between). One Esc, a held-down Esc, or two Esc 2 s apart must
**not** end it; the log records each press and how it was taken (`esc`: `single` with the gap, `held-repeat`,
`double`), and the click that brings SolidWorks to the front (`foregroundTry`). It also ends by itself after 60 s.
The terminal shows live what the hold-off sees, and **beeps** when it ends. Put the terminal **beside** SolidWorks,
so you can read it while SolidWorks is in front, and have another app open (Notepad is fine) for the last step.

| When | Who | What you do | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | Nothing: SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test part. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up; open your other app; place the terminal beside SolidWorks; Enter. | 1–2 min |
| D1 way out | **you** | Enter here (the terminal is "your other app"). Then, about 2 s apart: click the model once (SolidWorks should come to the front, the click does nothing); type **a** (nothing); **Esc** once (still on); **hold Esc** 2 s (still on); **Esc**, count "one, two", **Esc** (still on); **Esc Esc** quickly (beep: off). Then six one-line questions. | 3–4 min |
| D2 floating tree | **you** | Drag the FeatureManager's tab (first tab, top of the left pane) out over the model. Enter: the hold-off goes on; in the floating tree right-click the last feature > **Suppress**; then click the model once and press **Esc Esc** quickly. One question; then Unsuppress it and put the tree back. | 3–4 min |
| D3 hook alone | **you** | Enter: a hook on mouse and keys goes on for 20 s. Click and type in your other app (not the terminal); click the SolidWorks model once (nothing should happen); wait for the beep. One question. | 1 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

### The wheel, slower Esc pairs, and Esc on a SolidWorks box (`--parts E`)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File <repo>\spikes\run.ps1 -Spike spike06 --parts E
```

Plan **12–18 minutes** (most of it the spike's own start). Two hold-offs as SW-Agent will do them (`product`, as in
part D, up to 60 s each), shown live in the terminal: every Esc with the time since the Esc before and how it was taken,
every wheel turn the hold-off swallowed, and a beep when it ends. Keep the terminal **beside** SolidWorks.

- **E1** (P6-7 d, and the Esc gaps between 0.5 s and 2 s that part D left untried): click the model once, turn the
  mouse wheel over it a few notches (`wheelSwallowed`), then Esc, about 1 s, Esc (expected: still on), then Esc, about
  half a second, Esc (right at the 500 ms line: it may end or not; the log has the gap). If still on, click and Esc Esc
  quickly. One question per step.
- **E2** (P6-7 a, "Esc on a SolidWorks dialog"): about 5 s in, the spike raises its own SolidWorks box
  (**"SW-Agent spike: do not answer (except now: ...)"**, owned by SolidWorks' main window, as in part A). Click the box's
  title bar (or the SolidWorks taskbar button) and press Esc once. The log shows whether that Esc reached the box
  (`esc: "elsewhere"`, passed on, not counted toward Esc Esc) or was taken at the main window (`single`), when the box
  closed (`boxClosedDuringHoldOffAtSeconds`: set only while the hold-off was still on), and the box's window. If Esc did
  not close it, click its OK. Then click the model and press Esc Esc quickly. One question per step. If the box is still
  up after the hold-off, the spike asks you to click OK, and otherwise closes it itself.

| When | Who | What you do | How long |
|---|---|---|---|
| Start, fixtures, restart | spike | Nothing: SolidWorks 2026 starts minimised, builds the test files, restarts, opens the test part. | 4–10 min |
| Introduction | **you** | Bring the spike's SolidWorks up from the taskbar; place this terminal beside it; Enter. | 1–2 min |
| E1 wheel and Esc gaps | **you** | Enter here. Then, slowly: click the model once; turn the mouse wheel over it a few notches; Esc, wait about one second, Esc (watch the terminal: still on?); Esc, wait about half a second, Esc (ended?); if still on, click the model and Esc Esc quickly (beep). Then four one-line questions. | 2–3 min |
| E2 Esc on a box | **you** | Enter here. Wait for the spike's box (about 5 s; the terminal says when). Click the box's title bar (not OK), press Esc once (did it close? if not, click OK); click the model and press Esc Esc quickly (beep). Then four one-line questions. | 2–3 min |
| End | spike | It announces closing its SolidWorks; Enter; SolidWorks closes. | under 1 min |

## Running spike 7 (bridge start and shim life from WSL)

No SolidWorks, and nothing appears on screen: the stand-in bridge has no window, and the stand-in shim runs inside
the WSL terminal. But **registering the scheduled task is a change on your machine**, so it is its own step, with its
own removal. From WSL, in the repository:

```bash
# Optional: a spikes root other than the default C:\SwAgentSpikes. Build, Register and spike07_wsl.py must all use the
# same one (the task passes it to the bridge), so set it once for the shell; WSLENV passes it on to Windows:
# export SWAGENT_SPIKES_ROOT='C:\SwAgentSpikes7' WSLENV="${WSLENV:+$WSLENV:}SWAGENT_SPIKES_ROOT"
ps="powershell.exe -NoProfile -ExecutionPolicy Bypass -File $(wslpath -w spikes/Spike07/spike07.ps1)"
$ps -Action Build        # build; copy the bridge and shims to <root>\state\spike07\; try the Native AOT publish
$ps -Action Register     # registers the on-demand task \SwAgentSpike07 (your user, not elevated, no trigger)
python3 spikes/Spike07/spike07_wsl.py          # the measurements, from WSL (2-4 minutes; about 10 at worst)
$ps -Action Unregister   # removes \SwAgentSpike07 first, then stops any stand-in bridge (warns if one keeps running)
```

`-Action Unregister` removes the task first, so removing it never depends on a bridge; then it asks any running
stand-in bridge to stop and only warns if one keeps running (it exits by itself when the task's `--minutes` pass).

`-Action Status` shows the task as registered (its XML) and any running stand-in bridge. The task's settings are in
`Spike07/SwAgentSpike07.xml` (DESIGN.md §6.4): started on demand only, runs on battery, no time limit, normal
priority, `IgnoreNew`, your interactive token, not elevated; it starts
`<root>\state\spike07\bridge\Spike07.Bridge.exe --root "<root>" --minutes 10`, which logs how it was started under
`<root>` and exits on `Spike07.Shim stop-bridge` or after 10 minutes. `<root>` is the spikes root Register ran with
(`C:\SwAgentSpikes` by default): Task Scheduler starts the bridge with your user's environment, not the caller's, so
the root is passed on its command line, and `spike07_wsl.py` refuses a task registered for another root.

**Native AOT needs the MSVC linker.** The spike is about the shim *under Native AOT*, and publishing it needs Visual
Studio's "Desktop development with C++" workload (or the C++ build tools; on the development machine since
2026-11-18). The spikes do not install it. Without it `-Action Build` warns ("Platform linker not
found") and goes on with the JIT build of the same shim, which `spike07_wsl.py` then uses and labels "does NOT answer
the Native AOT question": the answer for Native AOT needs that workload installed and `-Action Build` run again. The shim's code is AOT-correct either way: the project has
`PublishAot=true`, so the trimming and AOT analyzers run at every build with warnings as errors, all P/Invoke and COM
is source-generated (`LibraryImport`, `[GeneratedComInterface]`, runtime marshalling disabled), and the JIT build
refuses the built-in COM interop as Native AOT does.

What `spike07_wsl.py` measures (`--part start|life`, `--scenarios`, `--help`): **start**: for each trigger (COM API;
`schtasks /run` through `CreateProcess`, no inherited handles, detached) and each stdio wiring (`/dev/null`; pipes read
to EOF, as an MCP client reads), started from the WSL home so the shim's working directory is a `\\wsl.localhost\`
path: how soon the WSL command returns and its pipes reach EOF, the bridge's parent, token, session, working directory
and stdio, whether a second trigger starts a second bridge (`IgnoreNew`), then stops the bridge. Before every
trigger it makes sure no bridge is running (a running one would swallow the trigger), and after every trial it reads
the task's state and `LastTaskResult`. With `schtasks`, the shim waits (up to 10 s) for schtasks' exit code before
it exits, so that code is on record; the trial's `schtasksExited.ms` says how much of the return time that was. **life**: a WSL bash
holds the shim's stdin and stdout as Claude Code would; then the shell closes stdin (control), is killed, gets SIGHUP
(a terminal closing), has its whole process group killed, or only the shim's interop process is killed; a Windows-side
watcher (`Spike07.Shim wait-exit`) logs when the Windows shim exits and with which code, and the shim's own log says
why (stdin EOF, broken stdout, parent exit). A shim still alive after 60 s is recorded as orphaned and then ended with
`taskkill`, filtered by its PID *and* the image name `Spike07.Shim.exe`, so a reused PID is never killed; if
tasklist cannot say, nothing is killed and the shim ends itself at its 10-minute lifetime cap. Logs: `<root>\runs\spike07\` (`wsl-<time>.jsonl` and
`-summary.json`, `shim-<tag>.jsonl`, `bridge-<pid>.jsonl`).

## FixtureTool

```powershell
run.ps1 -Spike fixtures                                   # SolidWorks 2026, fixtures in C:\SwAgentSpikes\fixtures\<run>
run.ps1 -Spike fixtures --out <new folder>                # elsewhere (spike 8: a folder under \\wsl.localhost\...); must be new or empty
run.ps1 -Spike fixtures-2024                              # starts SolidWorks 2024: part-2024.SLDPRT, the older-version part, in a new folder
```

Each starts its own SolidWorks (minimised), builds, and closes it: 6–14 minutes for `fixtures`, 2–3 for
`fixtures-2024`. The 2024 session is its own announced run (SPEC/00).

## Things the first run will settle (logged, not assumed)

Spikes 2, 3, 4 and 6:

- spike 2: SPEC/00's "needs verification" on reading the undo list is settled offline: the 2024 interop has no member
  that returns undo history (`IModelDoc2.EditUndo2` / `EditUndo` / `ClearUndoList` / `SketchUndo` /
  `ViewOrientationUndo`, `IModelDocExtension.StartRecordingUndoObject` / `FinishRecordingUndoObject(2)` /
  `SetApiUndoObject`, and the `UndoPreNotify` / `UndoPostNotify` document events only); the run checks the running
  SolidWorks' own type information too (`undoApi.runtime`), and you read the undo list SolidWorks shows;
- spike 2: whether one `EditUndo2(1)` reverts a whole recording, in every mode (`undosToGetBack`), whether it acts on a
  document that is not active (part T), and `FinishRecordingUndoObject2`'s return;
- spike 3: what `SaveAs3` with `swSaveAsOptions_Copy` does to an **untitled** document (does it stay untitled?), and
  whether a copy of the assembly writes its dirty component anywhere (`modelFilesChangedBySaveAs`, `backupFolder`);
  the `swComponentReloadError_e` codes `ReloadOrReplace` returns, and whether `SetReadOnlyState` releases the file;
- spike 4: which routes answer while each state is on, and at what cost; what `GetActivePropertyManagerPage` returns;
  whether the PropertyManager tab index tells an open PropertyManager; whether SolidWorks delivers its command events
  out of process (`events.subscribed`, `event.*`); whether calls are refused while a modal dialog is up;
- spike 6: whether a window owned by SolidWorks' frame from another process behaves (Windows then shares the two
  threads' input state; `window-unowned` is the alternative), whether `RegisterHotKey` gets Ctrl+Alt+Break
  (`holdOff.hotKeyRefused`), the `LowLevelHooksTimeout` in force (`holdOff.hooks`), and whether CommandInProgress
  stays set after the client that set it is killed (`C_workerKilled.afterKill`).

Spikes 5, 7 and 8:

- spike 5: SPEC/00 names `GetReadOnlyState`, which the 2024 interop does not have; the spike reads
  `IModelDoc2.IsOpenedReadOnly` and `IsOpenedViewOnly`, and from you, for the part opened hidden (A) and for a part
  the hidden assembly dragged in (B), the title bar and what Ctrl+S does after a small change (with the file's time
  stamp before and after);
- spike 5: whether a document opened during the `DocumentVisible(false)` window stays invisible after it
  (`state` events: `visible`, `hasModelView`), and how long the restore took while SolidWorks was busy
  (`visibility.restoreRetry`);
- spike 7: whether `CREATE_BREAKAWAY_FROM_JOB` is allowed in the job WSL interop puts the shim in
  (`schtasks.createProcess`; a refusal is retried without it and logged), and whether the COM `IRunningTask`'s
  `EnginePID` is the bridge's PID;
- spike 8: whether SolidWorks treats `\\wsl$\...` and `\\wsl.localhost\...` paths as the same files
  (`open` events: `pathName`), and which files the assembly loads its components from (`components`).

Spike 1:

- whether SolidWorks honours `SW_SHOWMINNOACTIVE` (`start.ready`: `frame`, `tookForeground`);
- whether the ROT moniker reads `SolidWorks_PID_<pid>` with or without a leading `!` (both are accepted);
- whether the `SendMsgToUser2` box is a standard dialog whose OK button has id `IDOK`, and whether
  `WM_COMMAND` closes it without activating anything (`dialog.dismiss`: `buttonChoice`, `foregroundBefore/After`);
- whether `InsertNewPart2` leaves a sketch open on the face (`fixtures.inContext.editing`); if the in-context
  part cannot be made, the fixtures say `thirdPartInContext: false` with the reason;
- whether a heartbeat posted to the STA (to its window, or to the thread) makes `MessagePending` fire while the
  call waits behind the box (`filter.messagePending` with `heartbeat`, `hb.consumed` with `via` and `inCall`,
  and the per-run counts in the summary);
- how long the heavy part's open and rebuild take at each size tried (`fixtures.heavy.attempt`); if the open
  cannot reach about 3 s before the rebuild reaches 30 s, the manifest shows it and step 2's open kills at 10% of T
  may land very early in the call.

## Running spike 12 (change notices against the full read)

Starts one SolidWorks (minimised) and drives only that one, on documents it generates under `C:\SwAgentSpikes\fixtures\`. It
refuses to start beside another SolidWorks unless `--run-beside-existing-solidworks` is given. A run takes
`C:\SwAgentBuild\write-speed-measuring.lock` (waiting while another agent holds it) and gives it up between cases after 22
minutes; `run.ps1` does not build while the lock exists. The timings of `cost` are only good on an otherwise quiet PC. It compiles
against the product worker, so run it from a full copy of the repository on a local drive (`C:\SwAgentBuild\<branch>\`, rsync
without `bin`, `obj`, `.git`), not from the `spikes\`-only mirror:

```powershell
cd C:\SwAgentBuild\write-speed-notices
.\spikes\run.ps1 -Spike spike12 selftest                            # no SolidWorks
.\spikes\run.ps1 -Spike spike12 2026 matrix --preset pilot          # 16 runs: stop unless it passes
.\spikes\run.ps1 -Spike spike12 2026 matrix --preset decide         # 38 cases, dirty, plain
.\spikes\run.ps1 -Spike spike12 2026 matrix --preset decide --modes self-cip
.\spikes\run.ps1 -Spike spike12 2026 matrix --preset decide-clean   # the narrower rule; also --modes self-cip
.\spikes\run.ps1 -Spike spike12 2026 matrix --states clean --modes plain --stop-on-miss
.\spikes\run.ps1 -Spike spike12 2026 delivery                       # can a notice be pending, late, lost?
.\spikes\run.ps1 -Spike spike12 2026 matrix --modes plain,self-cip  # the tamper matrix, the two that matter most
.\spikes\run.ps1 -Spike spike12 2026 matrix --modes cip,gfx,self    # the other modes
.\spikes\run.ps1 -Spike spike12 2026 cost                           # 1, 15, 50 documents
.\spikes\run.ps1 -Spike spike12 2026 hand --states dirty            # the changes only a person can make (interactive terminal)
.\spikes\run.ps1 -Spike spike12 2026 hand --states clean --cases part.save-ctrl-z,part.ctrl-y,part.dim-dialog,part.rename-tree,part.prop-dialog   # shortest useful set, about 10 minutes
```

`2024` in place of `2026` repeats a run on SolidWorks 2024. `all` does cost, delivery and the whole matrix in one session.
`--cases part.dim-value,asm.comp-move` or `--groups drawing` narrow a run; the victims' no-change controls are added. Each run
writes `result.md`, `result.json`, `plan.json`, `rows.jsonl` (one line per case as it finishes) and `spike12.jsonl` under
`C:\SwAgentSpikes\runs\<run>\`; `spike12 report <rows.jsonl> <folder>` rebuilds the table (it reads `plan.json` beside the rows).

The staged plan is `pilot`, then `decide` in each of its two modes, then `delivery`; the whole matrix is for what those leave open.
`decide` runs each missed case again by itself and answers "NO" only for a content miss that repeats; misses in visibility,
selection or path only, `by-ref-only` and `miss-before-restore` are listed apart, since the cheap check or the sink could be
extended for them. `delivery` opens with a verdict per kind of change and exits 3 unless all pass.

**Read the first line of `result.md`.** `INCOMPLETE` (planned runs are missing) or `NO CONCLUSION` (something failed, was not
applied, had no control or an unreadable baseline) or `WEAK ONLY` mean that no misses is not a result; the program then exits 3. `SUBSET COMPLETE` is a sound run of part of
the matrix.

Verdicts: `MISS` the full read sees a change and there is no notice and no changed stamp, flag or configuration;
`miss-before-restore` the same for a check made while CommandInProgress or graphics-off was still in force; `weak` no notice left once those the
no-change control raises too, selection and view notices and unnamed events are removed; `by-ref-only` what is left are events
the worker's sink refuses today;
`modify-only` a dirty document heard from ModifyNotify alone;
`not-dirty` a dirty run whose changed document was not dirty;
`full-read-blind` / `nothing-sees` the full read does not report the changed document; `failed`, `not-applied`, `no-control` no
evidence.
