# Dual-client install verification (2026-11-19)

Reviewed 49bb2f6 against 944d55d. The Windows-side developer install built the Debug app and Native
AOT shim, built and installed the existing pinned knowledge package, and registered four local
plugins in separate scratch homes. The Debug bridge used a stand-in process ID and never attached
to SolidWorks. The install created no scheduled task or logon entry.

- Native Codex 0.169.1 on Windows and Ubuntu WSL each loaded the cached plugin's
  sw-agent:sw-agent skill, listed the hook without discovery errors, discovered 12 MCP tools, and
  called sw_status and db_search through the installed plugin via app-server. The same bridge
  reported one, two, one, then two connected sessions when the WSL Codex server joined,
  disconnected, and reconnected. Each call reported the correct host platform and WSL distro.
- The installed Windows and WSL Claude Code 2.1.329 plugins both reported the MCP server connected
  through claude mcp list while the Windows Codex session was live. These were separate native
  clients. Claude Code's health check verified connectivity without running a model turn.
- The Windows and WSL Codex CLI each processed a simulated model turn through a loopback-only
  Responses fixture. After approving only the installed hook's hash in its scratch configuration,
  both exec_command and apply_patch returned the plugin's PreToolUse denial. The commands used
  only a harmless echo and a nonexistent path. The scratch configurations were restored afterward.
- The generated hook commands also passed direct Native AOT tests on both platforms for harmless
  shell commands, explicit CAD paths, explicit COM, safe and protected patch paths, CRLF patches,
  and a harmless patch whose text mentions a CAD filename.

The repository's implementation may rely on the installed Codex version's hook input.
[Codex 0.169.1 maps exec_command to Bash](https://github.com/openai/codex/blob/rust-v0.169.1/codex-rs/core/src/tools/handlers/unified_exec/exec_command.rs#L319-L329).
[The apply_patch handler uses apply_patch](https://github.com/openai/codex/blob/rust-v0.169.1/codex-rs/core/src/tools/handlers/apply_patch.rs#L348-L352).
Both supply tool_input.command.

Review finding: a discovered Claude executable returning an error previously aborted the installer
before it reached Codex registration or final startup. Missing executables already took the skip
path. Fixed in 731d009 and verified through the developer installer with the real Windows Claude CLI.
A scratch configuration path pointing to a sentinel file made Claude fail with ENOTDIR. The
installer reported the error, registered Windows Codex and exited successfully. The sentinel was
unchanged. A mock npm layout confirmed the Windows Codex launcher passes paths containing spaces
and apostrophes as exact Node arguments. The test-home checks also refused unmarked nonempty
scratch homes on Windows and WSL without changing their files.

Local evidence is under the Windows temp directory swagent-codex-qa-3020549a. See
review-install.log, review-result.log, review-hook-result.log, review-through-client-result.log,
review-wsl-through-client-result.log, failure-install.log, and the accompanying wire transcripts.

