# E1 Kit recipe smoke

On 2026-11-20, `SwAgent.Smoke write-recipe-evidence` ran six exact database sidecars from isolated candidate package `2.2.0-e1.8-recipes` on SolidWorks 2026 SP0 revision 34.0.0. The bridge, shim and worker were the Windows build. The test attached only to disposable PID 54588, starting at `2026-11-20T22:18:49.1929785Z`. Its fixtures closed and that process exited after the run.

Smoke compared the installed manifest and each installed sidecar byte-for-byte with the checkout. The worker compiled the recipes with the script wrapper shipped with Kit 0.4.0. The native and STEP recipes ran in the private fixture actor against worker-prepared models. A Debug-only guard admitted only known Kit statements. The public tools retained their ordinary approval policy. The selection recipe ran through the public read-only snippet route.

| Entry | Independent observation |
|---|---|
| `curves-07-rename-a-feature` | A reopen found the exact requested name and no feature under the old name. Depth and volume were unchanged. |
| `curves-08-rebuild-once` | The saved fixture reopened at 25 mm rather than the original 20 mm. |
| `curves-11-feature-tree-folders` | A reopen found the expected exact folder name and the original feature inside it. Depth and volume were unchanged. |
| `features-04-read-a-features-dimensions` | The saved driving dimension changed from 0.020 to 0.025 m. Its new measured volume was approximately 139895.797 mm³. |
| `files-04-export-a-body-to-step` | The output declared `AUTOMOTIVE_DESIGN`. Open CASCADE read one valid solid at 114835.17687777565 mm³. The original STEP protocol was 203 and was restored to 203. |
| `reading-04-read-the-selection` | The recipe returned one selected reference plane under mark 17. The original empty selection, update stamp, save flag, configuration and file metadata were preserved. |

Each native fixture restored its original file bytes and reopened with its original geometry. The STEP source was continuously observed and stayed unchanged. The full measurements, source and output hashes, process identity and individual recipe digests are in `C:\SwAgentSpikes\e1-write-recipe-smoke\trial2\evidence`.

The Windows database compiler compiled all 19 sidecar and packaged script bodies with the pinned Kit 0.4.0 reference assembly and SolidWorks 2024 interop 32.5.0.48. The exported wrapper and the worker wrapper both had SHA-256 `a6718412476b1afafc6f07f98a0bc5d154a698fa1d583be3e41524efaa2114f5`. The reference ZIP SHA-256 was `df62dc131b25732b260994629c7dab069993efc4c7874cd8075285c40a4f0c30`.

The public Windows shim also resolved nine `kit_help` member requests against the final local database candidate `2.2.0-e1.9`. Its ZIP SHA-256 was `0d12a18be68ec4a445dd575a78779932adf9bf3837829816a33d3efbec66ac20`. All nine requests reported C# recipe verification on major 34. The STEP recipe appeared only on the integer preference overload. The bridge's allowlist was empty for this check. The responses are under `C:\SwAgentSpikes\e1-write-recipe-smoke\kit-help`.

A clean rebuild of `2.2.0-e1.9` at database commit `d2933ef` produced SHA-256 `303cb25a7a4d4d60c185f3cd85f50d86b66a624a9448ca737a5b5fcec6d516ea`. The earlier local help-check archive was built before that commit. Comparing every ZIP entry found just one difference, the source commit in `package.json`. The developer installer installed the clean archive with the Native AOT shim and generated Codex and Claude Code plugins in fresh Windows and Ubuntu profiles. Both the Windows shim and the installed Ubuntu launcher returned Kit 0.4.0, package `2.2.0-e1.9`, five verified write scripts and all nine verified Kit reference lookups. The reference responses and installation log are under `C:\SwAgentSpikes\e1-clean-package-0c975c5`.

A separate check through the registered Claude Code and Codex clients on both Windows and Ubuntu resolved `kit_help("Features.Rename")` against the same clean package. The four client responses are summarized in `C:\SwAgentSpikes\e1-clean-package-0c975c5\registered-checks.json`.

The final local candidate `2.2.0-e1.12` was built from database commit `04ed30b`. Its ZIP had SHA-256 `becc471bdd14d3b82220f37f14205afc5e6ca0ccb95e3f109804d40df2857762`. The database validator and all 73 tests passed. All 22 C# bodies compiled with the Kit 0.5.0 reference assembly, matching wrapper and SolidWorks 2024 interop 32.5.0.48.

The developer installer at `cbc2a6c` installed the candidate, Native AOT shim and four client plugins in isolated Windows and Ubuntu profiles. Each registered client discovered the linked-part editor, standalone STEP converter and role-based AP214 exporter. Each looked up `Docs.ImportStepPart` and received the verified script's major (34) and its scope entry. Direct shim checks on both platforms resolved ten Kit lookups. The four receipts are in `C:\SwAgentSpikes\e1-registered-package-12-cbc2a6c\registered-checks.json`.
