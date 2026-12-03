# SPEC/09 X6 client spike

Tested November 30, 2026 against the Debug bridge based on 8ad67d8. The bridge answered a synthetic echo extension itself. Each run used a fresh bridge instance with --test-allow-none and the headless test mode. The shim was built from the same worktree and registered only for each invocation. The existing installed Release shim rejects --instance, which is required to keep this test off the active bridge.

The test opened no SolidWorks session. The four extension entry points were present from the initial list, including the isolated shim bootstrap cache. The bridge added echo_add to one live list after extension_open and sent that session a notification. Each successful add returned a unique bridge receipt with the sum.

| Client or case | Observation | Evidence directory |
| --- | --- | --- |
| Scripted Windows and Ubuntu WSL | Two live sessions began with four extension entry points and no echo_add. A opened echo and received a bridge-originated notification through the shim. A re-listed and called echo_add directly. B's notification count stayed unchanged and its list remained closed. B's early direct call returned not_found with both pointers, and its extension_tools plus extension_call succeeded while closed. | wire-windows-verified, wire-wsl-verified |
| Windows Codex 0.171.0-alpha.13.2, default refresh setting | The bridge sent the notification and received no post-open tools/list. Codex called extension_tools and attempted extension_call. With approval_policy set to never, Codex rejected that destructive-annotated call before it reached the bridge. | codex-windows |
| Windows Codex, default refresh with invocation-scoped permission for extension_call | Codex completed via extension_tools and extension_call. Sum 166, receipt 9bc01a6cf71a455695b913800b72d961. | codex-windows-fallback |
| Windows Codex with experimental mcp_tool_list_changed enabled | Codex re-listed the open session. Its agent still used extension_tools and extension_call in the same turn. Sum 166, receipt b499aa1c998b4b48923b00da0203d18d. | codex-windows-refresh |
| Ubuntu WSL Claude Code 2.1.197, print | Claude re-listed after open and used echo_add directly in the same invocation. Sum 166, receipt 07efc88fa2b047368066f447d93d8cd4. | claude-wsl-print |
| Ubuntu WSL Claude Code 2.1.197, interactive, one turn | Claude re-listed after open and used extension_call for that turn. Sum 166, receipt 926ca02f69e4488c9776d45eac7f8168. | claude-wsl-interactive-delayed |
| Ubuntu WSL Claude Code 2.1.197, interactive, two turns in one session | The first turn opened echo. The second used the refreshed echo_add directly on the same shim session. Sum 166, receipt e3ff06318246470eb3cf690f991ff64c. | claude-wsl-interactive-two-turns |
| Windows Claude Code 2.1.223, print | After a fresh sign-in, Claude re-listed after open and directly called echo_add in the same invocation. Sum 166, receipt 050a97af04c3423fa5d84a143800b1d0. | claude-windows-print-signed |
| Windows Claude Code 2.1.223, interactive, two turns in one session | The first turn opened echo. The second directly called echo_add on the same shim session. Sum 166, receipt af2397d18d934c65b4c086967eedae9d. | claude-windows-interactive-signed-mcp |
| Ubuntu WSL Codex 0.142.5 | Pending. A fresh sign-in resolved the initial HTTP 401. The native CLI then reached the bridge and listed tools, but the backend refused the turn with model_not_in_accessible_catalog before an agent tool call. This happened for its default gpt-5.5 and for the explicit gpt-5.4 and gpt-6.2-sol probe overrides. | codex-wsl-signed, codex-wsl-signed-54, codex-wsl-signed-current |

The Windows Codex default result supports shipping the fallback regardless of notification delivery. The experimental Codex and single-turn interactive Claude runs re-listed and then called the fallback. Those traces establish the client request and the agent’s route choice. The model-facing tool pool was unobserved in those turns. Keep the fallback instruction in the open result. A headless Codex invocation whose policy denies approvals needs permission for the fallback call before it can complete.

The later [production client qualification](09-extension-client-production.md) exercised the implemented catalogue and router through the actual extension frontend.

## Reproduce

Run these commands from the dedicated SW-Agent-extension-client-spike worktree at commit ee1f00c in Windows PowerShell. That commit contains the synthetic bridge and runner. The evidence directory names in the table are relative to C:/SwAgentSpikes/x6-client on the test machine.

~~~powershell
$spikeOutput = 'C:/SwAgentSpikes/x6-client'
dotnet build src/SwAgent.Bridge -o "$spikeOutput/app"
dotnet build src/SwAgent.Shim -o "$spikeOutput/shim"
$spikeBridge = "$spikeOutput/app/SwAgent.Bridge.exe"
$spikeShim = "$spikeOutput/shim/SwAgent.Shim.exe"
python tools/x6-extension-client-spike.py $spikeBridge $spikeShim "$spikeOutput/repeat-wire-windows"
python tools/x6-extension-client-spike.py $spikeBridge $spikeShim "$spikeOutput/repeat-codex-windows" --codex (Get-Command codex).Source --allow-codex-fallback
python tools/x6-extension-client-spike.py $spikeBridge $spikeShim "$spikeOutput/repeat-claude-windows-print" --claude (Get-Command claude).Source
python -m pip install --target "$spikeOutput/python-pty" pywinpty
$env:PYTHONPATH = "$spikeOutput/python-pty"
python tools/x6-extension-client-spike.py $spikeBridge $spikeShim "$spikeOutput/repeat-claude-windows-interactive" --claude (Get-Command claude).Source --interactive --two-turns
~~~

Run these commands from the same spike worktree in Ubuntu WSL.

~~~bash
spike_output=/mnt/c/SwAgentSpikes/x6-client
spike_bridge="$spike_output/app/SwAgent.Bridge.exe"
spike_shim="$spike_output/shim/SwAgent.Shim.exe"
python3 tools/x6-extension-client-spike.py "$spike_bridge" "$spike_shim" "$spike_output/repeat-wire-wsl" --caller wsl
python3 tools/x6-extension-client-spike.py "$spike_bridge" "$spike_shim" "$spike_output/repeat-codex-wsl" --caller wsl --codex "$HOME/.local/bin/codex" --allow-codex-fallback
python3 tools/x6-extension-client-spike.py "$spike_bridge" "$spike_shim" "$spike_output/repeat-claude-print" --caller wsl --claude "$HOME/.local/bin/claude"
python3 tools/x6-extension-client-spike.py "$spike_bridge" "$spike_shim" "$spike_output/repeat-claude-interactive" --caller wsl --claude "$HOME/.local/bin/claude" --interactive --two-turns
~~~

Use a new evidence directory each time. The runner leaves the command, shim arguments, client output, and bridge trace in C:/SwAgentSpikes/x6-client. For Claude interactive it writes the terminal output and the submitted prompts. Review bridge.jsonl for list and call order and compare the final client answer with the receipt emitted by the bridge. The scripted runner asserts pass_through, not_open and fallback_only and writes pass.txt on success. A real CLI exit code can be zero even if its agent did not complete the task. Check the tool result and receipt as well.
