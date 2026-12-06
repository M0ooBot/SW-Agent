# SW-Agent

A local **SolidWorks bridge** for AI coding agents. It holds the connection to a running
SolidWorks, and it gives Claude Code or Codex the tools to work with it through an MCP server — in
any terminal.

The Phase F front end adds a live monitor, performance hints, Windows notifications and tray setup for Claude Code and Codex on Windows and WSL. See the [Phase F acceptance record](SPEC/06-phaseF-front-end.md#windows-acceptance-record-2026-11-22).
See the [Phase C acceptance record](docs/reviews/2026-11-19-phasec-smoke-verification.md). The design is
[docs/DESIGN.md](docs/DESIGN.md), and the SW-Macro-Database changes it needs are planned in
[docs/SW-MACRO-DATABASE-PLAN.md](docs/SW-MACRO-DATABASE-PLAN.md).

## Building

Windows, .NET 10 SDK (`global.json`). The SolidWorks interop is not in the repository
(DESIGN.md §20 Q2): projects that need it read it from a SolidWorks 2024 install, by default
`C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\api\redist\`; set `SwInteropDir` to point
elsewhere.

```
dotnet build SwAgent.sln                 # everything (needs the interop)
dotnet build SwAgent.CI.slnf             # what CI builds: no interop
dotnet test --project tests/SwAgent.Core.Tests/SwAgent.Core.Tests.csproj
```

## Windows release

Run the unsigned Windows x64 installer from the release assets. Before opening it, verify its
SHA-256 against the release's checksum file with `Get-FileHash -Algorithm SHA256 <installer>`.
Installation is per user and works offline with the bundled .NET runtime and pinned knowledge
package. SolidWorks and supported agent clients can be installed later. WSL is optional.

On first interactive launch, **Agent setup** in the SW-Agent notification area lets you select
Claude Code and Codex installations independently. Open **Agent setup** from the tray at any
time to complete setup or add a client. The release uses the SolidWorks API interop from a locally
installed SolidWorks 2024 or 2026. After installing SolidWorks, use **Retry** in the tray.

Before uninstalling through Windows **Installed apps**, choose **Remove agent setup** from the
SW-Agent tray if you want to unregister its client plugins and WSL launchers. Windows uninstall
removes SW-Agent's application and startup registrations. The data root
`%LOCALAPPDATA%\SwAgentData` holds your backups, change history and recovery files and is
retained. The release monitor is `%LOCALAPPDATA%\SwAgentData\bin\SwAgent.Monitor.exe`.
Windows can leave a startup entry behind if it terminates the uninstaller or denies its cleanup.
An orphaned launcher exits quietly once the application files are gone. Reinstalling and running
uninstall again retries removal of the release-owned entries.

### Building a release candidate

On a controlled Windows x64 build machine, install the .NET 10 SDK, MSVC Native AOT tooling and
SolidWorks 2024 interop. Run the packager with a stable version and a Markdown release-notes file.

```powershell
.\tools\package-release.ps1 -Version 0.1.0 -OutputDirectory C:\staging\sw-agent-0.1.0 -ReleaseNotes .\release-notes.md
```

Use `-KnowledgeZip <path>` to supply a local copy of the release pinned in `knowledge.pin`.
The packager produces the installer, stable Windows feed metadata, full update archive, matching
Kit reference DLL and script wrapper, package file list and SHA-256 checksums. The package uses
`%LOCALAPPDATA%\SwAgentRelease` so it can preserve the standard development binaries under
`%LOCALAPPDATA%\SwAgent\app` during migration. Release builders may opt into offering migration with
`-EnableQualifiedDevMigration` after verifying takeover and failure recovery on a real standard
development installation. A migration requires the user's consent and the development tray to
have quit. The existing data, agent selection, hooks and named test instances are preserved.

Run `powershell -ExecutionPolicy Bypass -File tools\test-release-lifecycle.ps1 -ScratchRoot <new folder>`
to exercise rollback, startup ownership and uninstall with disposable Windows registrations.

Promote the exact tested artifacts to the public releases-only repository after qualification.
See the [Phase G acceptance requirements](SPEC/07-phaseG-team-release.md).

## Development install

On Windows, from a clone (SPEC/01 §10): publishes the bridge, worker, shim and monitor, installs the
pinned knowledge release, and registers local plugins for installed Claude Code and Codex clients on
Windows and in the default WSL distro.
It does not start SW-Agent (that attaches it to a running SolidWorks); it starts at the next logon,
or pass `-Start`.

```
powershell -ExecutionPolicy Bypass -File tools\dev-install.ps1
powershell -ExecutionPolicy Bypass -File tools\test-deny-hook.ps1
```

`test-deny-hook.ps1` checks that the installed deny hooks refuse SolidWorks files on both sides;
`tools\test-dev-install.ps1 -ScratchRoot <new folder>` checks the install's own safety logic.

Open a new session and ask the SW-Agent plugin to call `sw_status`. Both plugins provide the
`sw-agent` skill and the same MCP tools. Codex uses a locally installed plugin with a guard for shell
commands and patches that explicitly name SolidWorks binaries or the SolidWorks COM application.
Review and trust that guard using `/hooks` in Codex CLI or **Settings > Hooks** in the desktop app.
Use SW-Agent tools for all SolidWorks file and COM access, including paths produced by shell expansion.
After a knowledge update, Claude Code reads the regenerated skills in a new session. For Codex,
run `codex plugin add sw-agent@sw-agent-codex` on that platform and open a new session to load
the refreshed skills. Tool calls already use the bridge's current knowledge package.

Use `-SkipWindowsClaude`, `-SkipWslClaude`, `-SkipWindowsCodex`, or `-SkipWslCodex` to select the
clients. Use `-SkipWsl` to skip WSL entirely, or `-WslDistro <name>` to pick another distro. For a
test instance, Codex registration requires `-CodexHome` or `-WslCodexHome` on each tested side.
Point these at empty directories or scratch homes the installer previously marked. Use a current
Codex CLI with `codex plugin marketplace add` and `codex plugin add`.
Use `-KnowledgeZip <path>` to install a schema-2 knowledge package into a test instance.

For a test instance's disposable SolidWorks, start it with Smoke rather than by hand: it starts it
without taking the foreground, answers only the known informational startup messages (the toolbar
message, the second-session journal box; DESIGN.md §7.3), names any other dialog that holds the start,
and prints `pid=<id> startTicks=<UTC ticks> revision=<revision>` for `--sw-pid`. A running bridge
answers the same messages itself, and reports any other startup dialog as `waiting_on_dialog`.

```
src\SwAgent.Smoke\bin\Debug\net10.0-windows\win-x64\SwAgent.Smoke.exe start-solidworks --sw-year 2026
```

## CAD terminal and monitor

The packaged release puts the standalone monitor in `%LOCALAPPDATA%\SwAgentData\bin` and its
terminal launcher in `%LOCALAPPDATA%\SwAgentRelease\current\wezterm`. The dev install puts its
monitor in `%LOCALAPPDATA%\SwAgent\app\monitor`.
Start `SwAgent.Monitor.exe` in any Windows terminal to observe a running bridge. Use the arrow
keys to select a call, Enter for timings and attribution, Page Up and Page Down to scroll the
detail, Space to pause auto-scroll, and Q to
quit. Confirmations and both SolidWorks slots stay visible while the call list is paused.

To open Claude Code and the monitor together in a dedicated WezTerm window, run the installed
launcher with a project folder. It uses its own WezTerm profile.

```powershell
& "$env:LOCALAPPDATA\SwAgent\app\wezterm\launch-sw-agent.ps1" -Folder 'C:\CAD Projects\Fixture'
```

To opt in from an existing WezTerm configuration, add this before returning your existing
`config` table. The module adds **SW-Agent CAD: Open project** to the command palette and
preserves your shell and default key bindings. In the Claude pane, use the palette to paste
an editable CAD ask without submitting it. The dedicated profile also uses Ctrl+Shift+Alt+A.

```lua
local cad = dofile(os.getenv('LOCALAPPDATA') .. '/SwAgent/app/wezterm/sw-agent.lua')
cad.apply(config)
```

The profile uses the left status area and reads the bridge heartbeat directly. If you already
use that area, pass `{ status_side = 'right' }` or add `cad.status_text(path)` to your existing
status handler and supply a `status_setter` callback to compose the two displays. If you
already implement `augment-command-palette`, pass `register_palette = false` and append the
entries from `cad.palette_entries(pane)` in your existing callback. To add a shortcut in your
own profile, pass an `ask_key` table with `key` and `mods`.

For an existing Python Claude Code status line, import the installed `sw_agent_statusline`
module and append `status_text(Path(...))` to the output your script already prints. For a
standalone `statusLine.command`, use Python to invoke the installed `sw_agent_statusline.py`.
In WSL, pass `--status-file` with the mounted location of the Windows bridge's `status.json`.
This integration is opt-in and the installer leaves your terminal and Claude Code settings alone.

## Phase D recipe smoke

Build Smoke in Debug on Windows. Start a dedicated, empty SolidWorks session with the
English part template and its stock material library. Use the checkout that built the local
candidate ZIP. The smoke installs it into a fresh bridge instance and exercises both Windows
and standard WSL caller contexts through the shim.

```powershell
dotnet build src/SwAgent.Smoke/SwAgent.Smoke.csproj -c Debug -p:Platform=x64
$smoke = 'src/SwAgent.Smoke/bin/x64/Debug/net10.0-windows/win-x64/SwAgent.Smoke.exe'
$started = (Get-Process -Id $solidWorksPid).StartTime.ToUniversalTime().ToString('O')
$digest = (Get-FileHash -LiteralPath $candidateZip).Hash
& $smoke recipe-evidence $solidWorksPid $started $materialLibrary $wslDistro $databaseCheckout `
    $candidateZip $packageVersion $digest $newEvidenceDirectory
```

Pass the dedicated session's PID, the absolute path to its `solidworks materials.sldmat` library,
and a directory that does not exist for the five redacted records. Smoke creates a temporary
two-solid part and closes it through the pinned worker. It publishes the records together after
all checks and cleanup pass. When applying the records changes script metadata, rebuild the
package from the updated database and rerun the command on that final ZIP.

## What it will do

- **Own the SolidWorks connection.** All COM calls run on one dedicated STA thread, in a worker
  process the bridge can restart. SW File Manager keeps its own connection for now and coordinates
  with the bridge through a shared lock; later it becomes a client of the bridge.
- **Serve MCP tools** through a tiny shim executable that agents launch over stdio; the shim
  relays to the always-running tray bridge over a per-user named pipe. Works from WSL with no
  networking setup.
- **Query tool.** A read-only C# script tool: the agent writes one short script that makes many
  reads and returns only what it needs, instead of many separate tool calls. It runs on the server
  side, so it works with every engine.
- **Helper library.** A verified C# library preloaded into scripts and snippets, so fresh code is
  only the part that is new, not the scaffold around it.
- **Change gate.** Every write goes through preflight → confirm if risky → backup → act → verify →
  report, with the bridge's own confirmation dialog.
- **Concurrent clients.** An agent can bind an edit to the live state it measured. Queue receipts
  show how long each request waited and whether the worker ran it. [Two-client interface](docs/concurrent-clients.md)
- **Skill package.** Installs and updates the
  [SW-Macro-Database](https://github.com/M0ooBot/SW-Macro-Database) skills and scripts from its
  GitHub releases, with lookup tools so an agent searches the database instead of reading it whole.

## Where it comes from

This replaces SW File Manager's Phase 10 assistant plan
([SPEC/10](https://github.com/M0ooBot/SW-File-Manager/blob/main/SPEC/10-phase10-assistant.md)),
which was never built. The bridge works in any terminal; this repo also carries an optional
WezTerm profile and a monitor pane.
