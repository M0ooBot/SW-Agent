# SW-Agent

Local SolidWorks bridge for AI agents: owns the SolidWorks COM connection and serves MCP tools to
Claude Code / Codex. See README.md. The design is `docs/DESIGN.md`.

Agent instructions live in this file, never in `CLAUDE.md`, which is only the line `@AGENTS.md`
(Engineering-Harness CHARTER A1c, adopted 2026-11-19).

## Hard rules

- Developed from WSL, but **builds and runs on the Windows side** (SolidWorks COM).
- Never open/modify `.sldprt/.sldasm/.slddrw` files with generic tools — they are opaque binaries.
  All SolidWorks access goes through the COM layer.
- All SolidWorks COM calls run in the worker process (`SwAgent.Host`), on its dedicated STA thread.
  The bridge never touches SolidWorks COM. Never call the interop objects from the UI thread or a thread-pool
  thread.
- Destructive operations always follow preflight → backup → act → verify → report.
  In Ask and Auto mode (SPEC/11), proof, scope and backup checks can be waived with the user's mode setting,
  backups can be weaker than verified, and the unrestricted snippet runs with best-effort copies only. The
  change record states every waiver and the recovery level.

General Instructions
- The coordinator delegates implementation to Sol subagents and keeps its own edits minor.
  Run at most four Sol subagents at once. Have a Sol subagent other than the author review new code,
  then verify the review fixes before merging.
- During development, the test runner may click SW-Agent's own confirmation dialogs headlessly
  for its disposable fixtures, including save and restore. Keep the approval driver in development
  tooling and exercise the real confirmation flow. Reserve hands-on testing for behavior that
  depends on a person's input or observation.
- When writing commit messages, NEVER auto-add your agent name as co-author
- When making technical decisions, do not give much weight to development cost.
Instead, prefer quality, simplicity, robustness, scalability, and long term maintainability.
- When doing bug fixes, always start with reproducing the bug in an E2E setting as closely aligned with how an end user would see it. This makes sure you find the real problem so your fix will actually solve it.
- When end-to-end testing a product, be picky about the UI you see and be obsessed with pixel perfection. If something clearly looks off, even if it is not directly related to what you are doing, try to get it fixed along.
- Apply that same high standard to engineering excellence: lint, test failures, and test flakiness. If you see one, even if it is not caused by what you are working on right now, still get it fixed.
