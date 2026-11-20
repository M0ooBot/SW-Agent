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
