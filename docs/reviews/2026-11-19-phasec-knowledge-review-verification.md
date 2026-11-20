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
