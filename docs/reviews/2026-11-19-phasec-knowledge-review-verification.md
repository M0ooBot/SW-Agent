# Phase C knowledge review verification

The Windows Debug end-to-end run passed six tests against the real bridge and isolated test instances.

- The pinned fixture installed through the bridge CLI. A second install was a no-op, and an install
  issued during a delayed release download waited for the knowledge lock.
- An unchanged-script release updated the live lookups and both generated marketplaces. Rollback,
  a conditional 304, an HTTP 500, and retry kept the expected package and status.
- Windows UI Automation found the PerMonitorV2 review window without it becoming the foreground
  window. The test read the selected script row, metadata tab and diff, invoked Later, observed a new
  pending version replace the dialog contents, and invoked Install for the displayed version. A locked
  pending release kept its actionable error visible and left Install disabled until retry succeeded.
- A large verified script produced a bounded preview and exposed the exact complete source path; the
  diff named both source folders when it could not show the full comparison.
- The real bridge rejected the configured package faults, retried the transfer and upload failures, and
  reconsidered the same minKit release after restarting with a newer Kit.
- A separate MCP session made 80 knowledge tool calls during a real 60-second test job. Each answered
  within one second, and the test waited for the job's completed result.

The screenshot test rendered the actual WPF content with a fresh visual tree at 96 and 144 DPI.
The 144-DPI PNG was also decoded and checked at two-thirds size. Both show the first selected row,
the irreversible marker, and the added and removed lines. The tray image was rendered offscreen
from the actual WinForms menu with its menu font scaled to 150%. The Windows display settings were
left alone. The live window's DPI mode was checked through its Windows handle.

## Review window at 96 DPI

![Review window at 96 DPI](assets/phasec-knowledge-review/knowledge-review-96.png)

## Review window at 144 DPI

![Review window at 144 DPI](assets/phasec-knowledge-review/knowledge-review-144.png)

## Tray menu

![Tray menu while knowledge 2.1.0 is pending](assets/phasec-knowledge-review/knowledge-tray-150.png)

## New client sessions after an update

PowerShell 5.1 installed the reviewed bridge, the FakeFeed 2.0.0 ZIP and all four local plugins into
fresh test profiles on Windows and Ubuntu WSL. The isolated bridge accepted a script-unchanged 2.1.0
release through its normal updater. Neither the bridge nor the client installation was restarted
during the update.

- New native Claude Code CLI processes reported their active sources moving from `sw-agent-1` to
  `sw-agent-2` and their active folder versions changing from 2.0.0 to 2.1.0. The active skills
  contained the new always-list entry, and both `claude mcp list` commands reported SW-Agent
  connected. The check used `readFromFolder`, which is the active local source reported by the CLI.
  It used no Claude model turns or plugin reinstall.
- On both platforms `codex plugin add` refreshed the cached skill. New native Codex app-server
  threads found the new always-list entry and called `sw_status` and `db_search` through the plugin.
  The calls returned package 2.1.0, the correct caller platform, and the expected title lookup.

The scratch installer used `-SkipTask`. No matching task existed after the clean bridge shutdown,
and the test used neither live client profiles nor an active SolidWorks document.
