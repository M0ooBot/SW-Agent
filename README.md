# SW-Agent

A local **SolidWorks bridge** for AI coding agents. It is the one process that talks to a running
SolidWorks, and it gives Claude Code or Codex the tools to work with it through an MCP server — in
any terminal.

Status: **planning.** No code yet; the draft design is in [docs/DESIGN.md](docs/DESIGN.md).

## What it will do

- **Own the SolidWorks connection.** All COM calls run on one dedicated STA thread. No other app
  (SW File Manager included) drives SolidWorks directly once the bridge is running; they become
  clients of it.
- **Serve MCP tools** through a tiny shim executable that agents launch over stdio; the shim
  relays to the always-running tray bridge over a per-user named pipe. Works from WSL with no
  networking setup.
- **Query tool.** A read-only C# script tool: the agent writes one short script that makes many
  reads and returns only what it needs, instead of many separate tool calls. The same idea as
  Claude Code's Code Mode, on the server side, so it works with every engine.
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
which was never built. The terminal UI from that plan is not part of this repo; the bridge works on
its own in Windows Terminal or any other terminal.
