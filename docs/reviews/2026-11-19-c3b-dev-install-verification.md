# Phase C developer installer verification (2026-11-19)

The Windows PowerShell 5.1 helper suite passed after review fixes. It now checks selecting the
pinned or local ZIP install, registering Claude Code against the current generation, taking over an
empty side, preserving an existing config when replacement cannot occur, and preserving local data
and Git history in the retired cache. The WSL launcher suite passed against the generated
Claude deny hook and checked direct forwarding of the Codex guard switch.

In disposable integration checkout aed2b8c, the Windows PowerShell 5.1 installer called the Debug
bridge to install the real pinned schema-2 ZIP with -KnowledgeZip. It published an AOT shim, and
registered the generated Windows and Ubuntu WSL marketplaces through both native client CLIs.
The Claude Code CLI validated sw-agent-1 and its marketplace on both platforms. Both native
Claude Code health checks connected without inference. On both platforms the native Codex app-server
discovered the SW-Agent skill, guard, and 12 MCP tools and called sw_status and db_search.

A second scratch test checked the review-fixed installer with the live generation CLI. A fresh
test instance without -KnowledgeZip created a marketplace with the skill reporting no package.
The next install on the same instance supplied the pinned ZIP with -SkipTask. It disabled the
existing task, installed knowledge, advanced the marketplace to sw-agent-2, and restored the
task, in that order. The scratch task was removed after verification.

Local logs are in the Windows temp directory swagent-codex-qa-3020549a. See c3b-helper-review.log,
c3b-install.log, c3b-native.log, c3b-nozip-task.log, and c3b-reinstall-task.log. Client profiles
were scratch homes. The installer did not start SolidWorks.
