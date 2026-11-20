# Phase C Smoke verification (2026-11-19)

Windows Debug build succeeded with zero warnings and zero errors. SwAgent.Smoke --acceptance
ran against self-started SolidWorks 2026 (34.0.0) and finished with exit 0. All 210 checks passed,
including the prior 170 Phase A/B checks and 40 pinned knowledge checks. All 33 of the schema-2
release's test questions found their expected entries in the top five through the real shim.
The new checks also verified the attached worker and pinned version in sw_status, a full schema-2
db_entry response, API ledger rows, the always gotchas, and the package's script list.

Smoke was built from 2b59598. It received the downloaded v2.0.0 release ZIP from the Windows test
fixture cache, verified SHA-256 against the compiled pin, and installed it by running the Debug
bridge installer CLI in a unique test instance. The separate C3b UI/runtime merge was not in this
build. One Phase B SolidWorks startup held foreground briefly, in 9 of 1,119 samples. The Phase C
knowledge case did not take foreground. No existing SolidWorks or live client profile was used.

The detailed log is at C:\SwAgentBuild\phaseC-dev-install\phaseC-smoke-acceptance.log.

## Integrated acceptance and live installation

The integrated runtime at `b84a3c9` passed all 210 checks again on SolidWorks 2026.
The six Windows Debug suites passed 2,397 tests in total. The 24 end-to-end cases were
run together after Smoke closed its SolidWorks instance. Four cases in the other suites
were skipped in this run: two opt-in visual checks, a Release-only check, and a symlink
test requiring Windows privileges. The [review UI record](2026-11-19-phasec-knowledge-review-verification.md)
includes the separate render and UI Automation checks. The full Windows Release solution
built with zero warnings or errors. Local integrated results are in
`C:\SwAgentBuild\phaseC-release-b84a3c9`.

The Windows PowerShell developer installer published the Native AOT shim from `f24cf89`,
verified the v2.0.0 release digest, registered all four live clients, enabled the scheduled
task and logon entry, and started the bridge. All 24 installed Claude deny-hook checks passed.

| Live client | Verified behavior |
|---|---|
| Claude Code on Windows and Ubuntu WSL | Each enabled its SW-Agent plugin, resolved its active v2.0.0 skill with ten always-listed gotchas, and connected to the plugin's MCP server. The checks used no model turns. |
| Codex on Windows and Ubuntu WSL | Each advertised twelve tools, read the v2.0.0 skill, and called `sw_status` and `db_search` through the normal bridge. The calls reported the correct platform and package and returned matching search results. |

Codex reported the installed hook as awaiting trust in each profile. The installer leaves
that decision to the user. The [four-client update check](2026-11-19-phasec-knowledge-review-verification.md)
records how fresh sessions loaded new skills after a package update.
