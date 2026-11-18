# Spikes

Throwaway Phase 0 code (`SPEC/00-phase0-spikes.md`): not product code, no tests, frozen or deleted once the
phase that needed it has shipped. The findings go in `docs/spikes/NN-<name>.md`, written after a real run.

| Folder | What |
|---|---|
| `Common/` | The harness every spike uses: `SwSession` (start / attach / stop, own instance only), `Sta` (STA with a Win32 message pump and a logging `IMessageFilter`), `ChildProcess` / `ChildProtocol` (worker child over stdin/stdout JSON lines), `Fixtures`, `Dialogs`, `Snap`, `JsonLog` |
| `Spike01.KillMidCall/` | Spike 1, the parent: starts SolidWorks, builds fixtures, runs steps 1–5, kills the worker |
| `Spike01.Worker/` | Spike 1's worker child: attaches to the parent's SolidWorks and makes the calls that get killed |
| `FixtureTool/` | Builds the fixtures on their own (`create`), and the older-version part in a SolidWorks 2024 session (`older-part`) |
| `run.ps1` | Copies this folder to `C:\SwAgentSpikes\src`, builds there, runs one program |

The spikes do not inherit the product's build settings: `Directory.Build.props`, `Directory.Build.targets`,
`Directory.Packages.props` and `.editorconfig` here stop MSBuild's and the editor's walk up the tree.
They build against the SolidWorks **2024** interop (`SOLIDWORKS (2)\api\redist`) and drive **2026**.

## Safety rules the harness enforces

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
  "SW-Agent spike: do not answer": it is closed by posting `WM_COMMAND` to that box (no keys, no mouse, no focus).
- At the end, and on Ctrl+C or a failure, it closes the SolidWorks it started: its own box first if one is up,
  then its own documents without saving, then `ExitApp`; killed only if it has not exited a minute later and
  has no foreign document open. A second Ctrl+C abandons the run at once, and then nothing more is printed: the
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

## FixtureTool

```powershell
run.ps1 -Spike fixtures                                   # SolidWorks 2026, fixtures in C:\SwAgentSpikes\fixtures\<run>
run.ps1 -Spike fixtures --out <new folder>                # elsewhere (spike 8: a folder under \\wsl.localhost\...); must be new or empty
run.ps1 -Spike fixtures-2024                              # starts SolidWorks 2024: part-2024.SLDPRT, the older-version part, in a new folder
```

Each starts its own SolidWorks (minimised), builds, and closes it: 6–14 minutes for `fixtures`, 2–3 for
`fixtures-2024`. The 2024 session is its own announced run (SPEC/00).

## Things the first run will settle (logged, not assumed)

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
