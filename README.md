# SW-Agent

A local **SolidWorks bridge** for AI coding agents. It holds the connection to a running
SolidWorks, and it gives Claude Code or Codex the tools to work with it through an MCP server — in
any terminal.

Status: **Phase A in progress** ([SPEC/01](SPEC/01-phaseA-thin-slice.md)). The design is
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

## Development install

On Windows, from a clone (SPEC/01 §10): publishes the bridge, worker and shim, builds the
knowledge package, and registers the Claude Code plugin on Windows and in the default WSL distro.
It does not start SW-Agent (that attaches it to a running SolidWorks); it starts at the next logon,
or pass `-Start`.

```
powershell -ExecutionPolicy Bypass -File tools\dev-install.ps1 -Python python
powershell -ExecutionPolicy Bypass -File tools\test-deny-hook.ps1
```

`-Python` names the knowledge build's Python when there is no `py` launcher. `test-deny-hook.ps1`
checks that the installed deny hooks refuse SolidWorks files on both sides;
`tools\test-dev-install.ps1 -ScratchRoot <new folder>` checks the install's own safety logic.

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
- **Skill package.** Installs and updates the
  [SW-Macro-Database](https://github.com/MoZ200701/SW-Macro-Database) skills and scripts from its
  GitHub releases, with lookup tools so an agent searches the database instead of reading it whole.

## Where it comes from

This replaces SW File Manager's Phase 10 assistant plan
([SPEC/10](https://github.com/MoZ200701/SW-File-Manager/blob/main/SPEC/10-phase10-assistant.md)),
which was never built. The bridge works in any terminal; this repo also carries an optional
WezTerm profile and a monitor pane.
