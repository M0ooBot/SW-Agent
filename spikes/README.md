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
- It never answers a SolidWorks dialog. The one exception is the box the spike itself raises, whose text reads
  "SW-Agent spike: do not answer": it is closed by posting `WM_COMMAND` to that box (no keys, no mouse, no focus).
- At the end, and on Ctrl+C or a failure, it closes the SolidWorks it started (documents closed without saving,
  then `ExitApp`; killed only if it has not exited a minute later). Fixtures and logs stay in `C:\SwAgentSpikes\`.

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

Options go in one string: `-SpikeArgs "--steps 4,5 --dialog-seconds 30"` (`--help` lists them). `-BuildOnly`
copies and builds without starting anything. Running from a Windows terminal is preferred: a run started from
WSL lives under the WSL session, and closing that terminal ends the spike.

Output: JSON lines on the console and in `C:\SwAgentSpikes\runs\<run>\spike01.jsonl`; the summary the finding
quotes is `C:\SwAgentSpikes\runs\<run>\spike01-summary.json`; the fixtures are in
`C:\SwAgentSpikes\fixtures\<run>\`. Exit codes: 0 done, 1 failed, 2 bad arguments, 3 refused because another
SolidWorks is running, 130 cancelled.

## What appears on screen, and for how long

Expect **20 to 30 minutes** for the whole run, **about 45** in the worst case (a document that never closes in
step 3 keeps the spike retrying for 15 minutes). Please do not type or click in SolidWorks while it runs, and
leave its message boxes alone: a key pressed while a box has focus can answer it.

| When | On screen | How long |
|---|---|---|
| Start | **SolidWorks 2026** starts **minimised** and should not take the focus (`SW_SHOWMINNOACTIVE`; whether SolidWorks honours it is one of the things logged). Its splash screen may still show briefly. A taskbar button appears. | 0.5–2 min |
| Fixtures | Inside the minimised SolidWorks, parts, an assembly and a drawing are built and closed. Nothing should come forward. | 3–6 min |
| Restart | SolidWorks closes and starts again, minimised (also whenever a step could not leave it clean). | about 1 min each |
| Step 1 | The heavy part is opened (hidden, then visible) and rebuilt, ten times each, inside the minimised window. | 1–3 min |
| Step 2 | Nine short trials: a worker opens or rebuilds the heavy part and is killed; a new worker checks SolidWorks answers and closes what was left. | 3–6 min |
| Step 3 | The assembly is opened hidden by a worker that is killed; another worker tries to close it every 10 s. | 1–16 min |
| Step 4 | A SolidWorks message box, **"SW-Agent spike: do not answer…"**, appears twice and stays **about 60 s** each time; the spike closes it itself. It belongs to the minimised SolidWorks and may or may not show over your other windows (logged). | about 2.5 min |
| Step 5 | The same box for about 35 s, while the worker that raised it is killed; the spike closes it. | about 1 min |
| End | SolidWorks closes. | under 1 min |

If the spike cannot close its own box (the log says why), it prints a request in the terminal to click **OK** on
that box, and only that one, and waits up to 15 minutes.

## FixtureTool

```powershell
run.ps1 -Spike fixtures                                   # SolidWorks 2026, fixtures in C:\SwAgentSpikes\fixtures\<run>
run.ps1 -Spike fixtures -SpikeArgs "--out <folder>"       # elsewhere (spike 8: a folder under \\wsl.localhost\...)
run.ps1 -Spike fixtures-2024                              # starts SolidWorks 2024: part-2024.SLDPRT, the older-version part
```

Each starts its own SolidWorks (minimised), builds, and closes it: 4–8 minutes for `fixtures`, 2–3 for
`fixtures-2024`. The 2024 session is its own announced run (SPEC/00).

## Things the first run will settle (logged, not assumed)

- whether SolidWorks honours `SW_SHOWMINNOACTIVE` (`start.ready`: `frame`, `tookForeground`);
- whether the ROT moniker reads `SolidWorks_PID_<pid>` with or without a leading `!` (both are accepted);
- whether the `SendMsgToUser2` box is a standard dialog whose OK button has id `IDOK`, and whether
  `WM_COMMAND` closes it without activating anything (`dialog.dismiss`: `buttonChoice`, `foregroundBefore/After`);
- whether `InsertNewPart2` leaves a sketch open on the face (`fixtures.inContext.editing`); if the in-context
  part cannot be made, the fixtures say `thirdPartInContext: false` with the reason;
- whether a heartbeat posted to the STA makes `MessagePending` fire while the call waits behind the box
  (`filter.messagePending` with `heartbeat`, and the per-run counts in the summary).
