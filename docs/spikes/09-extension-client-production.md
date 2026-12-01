# X6 production client qualification

On December 1, 2026, the tests used the production MCP catalogue, router and process supervisor in the Debug bridge, with the production Debug shim and the fake worker in the installed layout. Debug provides the isolated instance selector. Each invocation used a new test data root, fresh client session and the bridge's empty SolidWorks allow list. The fixtures made no CAD calls. The production front end supervisor verified the fixture inventory and matched the live tool list to the package. The driver seeded the fixture registry for these X6 runs.

Logs and transcripts are under C:/SwAgentSpikes on the test machine. Each evidence directory records the invocation, CLI version, fixture inventory, bridge logs and client transcript. Successful arithmetic calls also record the tool, inputs, sum and unique frontend receipt in sums.jsonl. Match that receipt with the client transcript to verify that a result came from the actual frontend. Interactive sessions reused empty, previously trusted test directories. CLI settings and tool permissions were scoped to the invocations.

| Case | Observation | Evidence directory |
|---|---|---|
| Windows and Ubuntu WSL scripted wire | A received the production bridge's open notification through its shim. B remained closed and received no open notification. B's direct call returned not_found, then extension_tools and extension_call succeeded without opening. A called the 32-character tool name directly. | x6-production-wire-bundled, x6p-wire-wsl |
| Windows Claude Code print | The bare task “Use the Echo extension to add 2 and 3” succeeded in three fresh sessions. Each transcript contains extension_open followed by echo_add. No shared skill was supplied in the invocation. | x6p-claude-win-discover-1 through -3 |
| Ubuntu WSL Claude Code print | The same bare task succeeded in three fresh sessions. All three opened Echo and then called echo_add directly. | x6p-claude-wsl-discover-, x6p-claude-wsl-discover-2, x6p-claude-wsl-discover-3 |
| Windows and Ubuntu WSL Claude Code interactive | The first turn opened Echo. A second turn of the same session called echo_add. Both platforms also passed with a rule denying extension_call. With no rule permitting the fallback, Claude's default permission mode displayed confirmation before the frontend received any call. | x6p-claude-win-interactive-1, x6p-claude-wsl-interactive-2, x6p-claude-win-denied-direct, x6p-claude-wsl-denied-direct, x6p-claude-win-permission-1, x6p-claude-wsl-permission-2 |
| Windows Codex default refresh | The same bare task succeeded in three fresh sessions. All three called extension_open then extension_call. The invocation explicitly allowed the fallback. | x6p-codex-win-discover-1 through -3 |
| Ubuntu WSL Codex default refresh | Native Linux Codex 0.172.0 completed the bare task in three fresh sessions with the existing WSL sign-in. All three called extension_open and then extension_call for echo_add. Each returned 5 and a distinct frontend receipt. The original 0.142.5 run received model_not_in_accessible_catalog before a tool call. | x6p-codex-wsl-0172-discover-1 through -3, x6p-codex-wsl-discover-1 |
| Twelve fixtures and name limits | The offline extension_open description was 1,941 characters and ended with the “and 1 more” pointer. Windows and WSL Claude Code called the 32-character echo_add_two_integers_1234567890 directly. Windows and Ubuntu WSL Codex with experimental MCP refresh called it directly in the opening turn. The Windows receipt was 50f3cfc7f1f049d1be91b0e42c3971fb and the WSL receipt was 89f2763fcc774570a9176cba87647ea0. | x6-production-wire-bundled, x6p-claude-win-long-1, x6p-claude-wsl-long-1, x6p-codex-win-long-2, x6p-codex-wsl-0172-long-1 |
| X4 no agent installation path | Windows Claude Code and Codex were asked to install gearbox-helper. Both listed installed extensions and directed the user to SW-Agent's tray Extensions window. The driver supplied the current shared skill to each invocation, and the bridge exposed no install tool. | x6p-claude-win-install-request, x6p-codex-win-install-request |

The Claude Code version was 2.1.223 for part of the Windows print matrix and 2.1.333 for Ubuntu WSL and the Windows denied-fallback interactive run. Windows Codex reported 0.171.0-alpha.13.2. The Ubuntu WSL retry used the official OpenAI npm package @openai/codex@0.172.0-linux-x64, extracted to a temporary directory for this test. The installed WSL client remained on 0.142.5. Refer to each metadata.json for its exact version.

The native Windows regression tests also checked the complete live wire tool list after disabling the only extension, including schemas and annotations. They verified isolation, restart and disconnect, the offline cache and refusal, the 24-hour session cleanup, skill truncation, and the destructive fallback annotation.

Windows scripted shim tests provide the evidence for `reconnect`, `no_bridge`, `none_enabled` and `disable_while_open`. These four cases still need WSL shim and real-client runs.

Build `tests/SwAgent.Bridge.Tests/SwAgent.Bridge.Tests.csproj` in Debug on Windows. Run the checked-in driver from Windows or WSL, passing the resulting directory containing `SwAgent.Shim.exe`, `SwAgent.Bridge.exe` and `worker/`. Use a new evidence directory for each invocation.

```text
python tools/x6-production.py wire EVIDENCE --binaries BINARIES
python tools/x6-production.py codex EVIDENCE --binaries BINARIES --exe CODEX
python tools/x6-production.py claude EVIDENCE --binaries BINARIES --exe CLAUDE --case interactive --interactive-cwd TRUSTED_TEST_DIRECTORY
```

Use a Windows Python installation that shares the bridge’s view of `LOCALAPPDATA`. Microsoft Store Python can redirect writes into its own app data, which hides the seeded registry from the bridge. Windows interactive runs require pywinpty. WSL uses Python's PTY support and the same Windows binaries. Real-client transcripts and frontend receipts record which tool ran. The driver uses the wire client from the original spike and its own fresh fixture registry. [Replay driver](../../tools/x6-production.py) · [Wire client](../../tools/lib/x6_wire.py)
