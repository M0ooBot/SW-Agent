# E1 packaged scripts on SolidWorks 2026 SP0

## Released STEP import dry run

The public `sw_run_script` tool ran the installed `convert-step` script with `dryRun: true` on SolidWorks revision 34.0.0. An isolated Debug installation used the Windows shim, bridge and worker at `be0a758`. The source folder contained two neutral STEP files and an unrelated README. The output contained one existing file, `notes/keep.txt`. The SolidWorks session began and ended with zero open documents.

| Case | Change ID | Observed result |
|---|---|---|
| Windows, database v2.1.0, recursive | `c_01M7X3XG7PN2XCJR6KRZYFXRXY` | The job backed up both STEP inputs and the existing output. Independent SHA-256 comparisons matched all three archive copies to their originals. The README was absent from the source backup. The final report recorded an empty diff. |
| Ubuntu WSL, database v2.1.0, recursive | `c_01M7X456RZW0W0FBV36T60A1KW` | A Linux stdio client submitted the folders as `/mnt/c/…` paths through the Windows shim. It obtained the same plan hash, three backups and verified empty diff as the Windows client. |
| Concurrent writer and transient directory entry | `c_01M7X3Z23H2XNF4CDS3QTMREFX` | A second MCP owner received `write_busy` during the first job's act. Creating and deleting a file under `notes` and restoring the directory timestamp still broke directory observation. The job reported `verify_failed`, named the affected directory, retained the backups and released the slot. |
| Owner cancellation on v2.0.0 | `c_01M7X42F6N4YZT4KF60KWMGAJ5` | `sw_cancel` reached the running job. The worker verified the empty diff, recorded `dryRunVerified`, retained the backups and returned `cancelled`. |
| Nonrecursive v2.0.0 import simulation | `c_01M7X43HJNRS4GT040V5SWASF9` | The job backed up the top-level STEP and the existing output. The nested input was outside the declared traversal. |

The v2.1.0 release archive SHA-256 is `11895eccef86f0db3ac5a0d74408a694ec04725ea4ec15f5caafbef8afa8ebc4`. Both tested releases contained the same script-and-metadata SHA-256, `5734b9ecd4c0597655ecb8d99c8dfa20dd0c60437a93cdb127a7f12a4f57e32e`. The Windows and WSL recursive runs both recorded plan SHA-256 `7f683582903629963740674ff20bb3531d27302b618c7961f8c90aabb7eff0f9`.

The local Windows transcripts and manifests are under `C:\SwAgentSpikes\e1-package-v21-live\first-pass-evidence`. The Linux caller transcript is under `C:\SwAgentSpikes\e1-package-wsl-client`. These tests used the public stdio protocol. Acceptance from the installed Codex and Claude Code profiles is separate.

The released script's effectful branch imports into native SolidWorks documents. E1 admits its reviewed dry-run branch. The [attended closed-part export](phaseE-closed-step.md#attended-public-step-export-and-restore) exercised the guarded exporter and backup undo through the snippet tool.
