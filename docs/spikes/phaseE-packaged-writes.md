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

With script logging enabled, change `c_01M7X49C10QW4TXSYRZFTTD2WA` returned both planned source paths and their output folders. Reading the change again returned the same log. The transcript is under `C:\SwAgentSpikes\e1-package-v21-live\final-log`.

On the final production code at `e46b53d`, change `c_01M7X53WKRQEJ9J2JD9GRVZQPB` passed the stricter package receipt checks against released v2.1.0. The response, durable history and backup manifest matched on the recursive plan hash. The two input backups, one output backup and all three script log lines were present. The write slot cleared, SolidWorks had zero open documents and the isolated processes exited. The run is recorded under `C:\SwAgentSpikes\e1-package-v21-live\e46b53d`.

## Closed-part export candidate

The separately reviewed database candidate `4debf0c180241fd1889f0d871afd1ad5f46faeb3` adds `export-closed-step`. Two builds from that commit produced the same `sw-macro-database-2.2.0-e1.1.zip`, SHA-256 `08656d0d313f61c921e752f3cfe88760bf84a1baa7974377f5b0e4f8739de283`. The package validator and 73 database tests passed. The release pin remains v2.1.0. A caller can check `scripts_list` to determine whether the export is installed.

The candidate declares one closed target, an existing output folder and a single STEP filename. It uses the same Kit exporter as the attended snippet. Its metadata declares it unverified. With this exact archive installed in an isolated Windows instance, a public `sw_run_script` call reached the real tray confirmation for `packaged-dimension.step`. The dialog showed the source, destination, code, script version, backup path and plan hash. The keyboard focus stayed in the other application. The owner cancelled through `sw_cancel` while the change was confirming. The terminal change `c_01M7X4DDEJ2TTX7G73ZDQ5GJ4N` retained the package manifest and executable hashes. There was no backup directory or output file. SolidWorks ended with zero documents open.

The Windows pipe tests installed the same candidate bytes and exercised approval, successful export receipt and separately approved backup undo using a test presenter and worker. Other fixtures checked automatic approval for a package carrying passing evidence for the running major, confirmation on another major and refusal of incompatible code, roles and worker versions. The first live run exercised cancellation. The subsequent attended export and undo are recorded below. The earlier attended result covers the snippet entry point.

Candidate transcript, approval text and installed package receipt are under `C:\SwAgentSpikes\e1-package-export-live`.

A second live run on `7ecfbb0` verified the displayed caller. The dialog for change `c_01M7X4V2YKKSZ03FYD5AXG5Q2C` showed “Requested by E1 candidate acceptance (Windows)”. The durable history recorded that same initialized MCP client name and its bound session ID. Owner cancellation took the change from confirmation to done, with zero backups, output files or open documents. The isolated processes exited. Inspection results and the MCP transcript are under `C:\SwAgentSpikes\e1-package-export-live\named\checked`.

## Attended packaged export and backup undo

On 2026-11-20 the user approved `export-closed-step` by package ID in the Windows tray. The isolated installation ran `6d719a5` and package `2.2.0-e1.1` on SolidWorks 2026 SP0 revision 34.0.0. Change `c_01M7X6Q0H55J2XP4ZJ89MXK2AD` created the STEP. Open CASCADE read one valid solid in millimetres with volume 114835.17687777565 mm³. Its SHA-256 was `ac6dfc9a00f293bdd5909cc6345c064db52980bbadd0f0437a482122341edac9`.

The user approved backup undo `c_01M7X6SV0559T2S425G71M2ZHA`. The worker verified the destination's original absence. Its retained copy matched the exported bytes. The write slot cleared and the same SolidWorks process finished with zero open documents. The archived STEP, geometry, tool transcripts, package receipt, change records and final inventory are under `C:\SwAgentSpikes\e1-package-effectful-6d719a5`. Database commit `cb2d7b8` records passing evidence for the unchanged script source on major 34.

The same public entry point ran with the local candidate `2.2.0-e1.2`, built from the new evidence. Archive SHA-256 was `029fe407990eb7449facb1b4b01eb3e8010c81b2f13b5b2bc0a81f90e31930a7`. On the matching major, change `c_01M7X70NWHEB15RD9HY4STPAB0` progressed directly from preflight to backup and act. It retained the source backup, preserved the session and produced an independently measured solid of the same volume. The durable stages and geometry are under `C:\SwAgentSpikes\e1-package-auto-6d719a5`.

## Registered Codex and Claude Code clients

The developer installer installed the candidate, Native AOT shim, WSL launcher and four generated plugins in isolated client profiles. Native Codex on each platform used the app-server tool interface. Claude Code used a loopback model fixture that requested the public tools through its installed plugin. Each client discovered the candidate script, supplied native Windows or Ubuntu paths to the released importer’s dry run, and obtained its verified report again from `sw_change`.

| Registered client | Change ID |
|---|---|
| Windows Codex | `c_01M7X6WBAW65ZYQPZT62ZHJXC6` |
| Ubuntu Codex | `c_01M7X6WD8CVBXHCX6FJDESAT6D` |
| Windows Claude Code | `c_01M7X6WE6QWJK1FVD62CTSB224` |
| Ubuntu Claude Code | `c_01M7X6WFPSRCESZ7VA10E2BSV4` |

All four reported the expected platform, SolidWorks process and package. They obtained the same plan hash, two input backups, one output backup and preserved session state. Install output, individual tool transcripts and independent checks are under `C:\SwAgentSpikes\e1-registered-clients-6d719a5`.

All four generated shell hooks accepted an ordinary shell command silently and returned an advisory for the direct-COM input. The check passed the command text to the installed hook on stdin, then verified its response and exit code. Results are in `hook-results.json` beside the client transcripts.

## Closed native dimension and AP214 recipes

On SolidWorks 2026 SP0 (34.0.0), the worker prepared disposable native parts and ran the production write and restore actors through a private Debug fixture. Kit 0.4.0 used the hidden, worker-owned part. The target remained closed while the worker edited and independently reopened its staged file. No documents remained open after these runs.

| Recipe and change | Observed result |
|---|---|
| Driving dimension, initial actor check `c_01M7X8CW98NZ4377ACH0K2R1AF` | `D1@Boss-Extrude1` changed from 0.020 to 0.025 m. Solid volume increased from 114835.1769 to 139895.7966 mm³. |
| Backup undo `c_01M7X8CXDH5ZMRS7PDAAWDK7TE` | Restored the original solid volume and original native SHA-256 `70e2539be0f5aa60739e7210e1a2221e358877cc4f50dd1ccee5c846f0617ef7`. |
| Exact `set-closed-part-dimension` from package `2.2.0-e1.4`, `c_01M7X8N0P5RAGGB6JSKWV516KY` | The independently opened result measured 25 mm and 139895.7966 mm³. |
| Packaged dimension backup undo `c_01M7X8N1R14QZ3ED8BGJCY6N5A` | Recovered the original volume and native SHA-256 `affb8b89b699bc4c17ed082badce6abd66e312a241c1d93c2dd2e5441882d2b8`. |
| Exact `export-closed-step-ap214` from package `2.2.0-e1.3`, `c_01M7X8MZRGFRFEVJNTHTWJZ9EF` | The STEP declared the AP214 `AUTOMOTIVE_DESIGN` schema. Open CASCADE 8.0.1.1.0 read one valid solid at 114835.17687777565 mm³. The live SolidWorks STEP preference read 203 before and after export. |

The harness checked the archive hash and script manifest before supplying the exact recipe to the worker. The AP214 STEP SHA-256 was `a54e4f5b63fdee1fdceaa450778724081f1e5a9c3e5226efbbcd9b9078c56a8b`. The native and AP214 checks cover recipe execution, verification and state restoration on this major. The attended public tray result above applies to `export-closed-step`. The native transcripts and manifests are under `C:\SwAgentSpikes\e1-native-gate-live\visible-tree` and `C:\SwAgentSpikes\e1-native-gate-live\exact-packages`.

Local candidate `2.2.0-e1.6` (database commit `a8a07e8`) includes the reviewed full C# evidence for both scripts on major 34. The public AP214 export passed on the baseline part under change `c_01M7X95D67HW96XFMDZPZSWDHS`. The first public native edit incorrectly required an additional confirmation. After the correction, `set-closed-part-dimension` ran by ID through the real Windows shim under `c_01M7XCE71CXXVPB3HV3494FVGF`. The worker verified the change. An independent Open CASCADE check of the subsequent AP214 export (`c_01M7XCE8RWYZ2XJPGMQAD3Q3B6`) found one valid solid of 139895.7966282384 mm³ and SHA-256 `d189b0b1080e517c741d90dbd04626027bedc8d3c2c1abf42716c40fcfdc9355`. Both durable histories went from preflight to backup without a confirmation. The final inventory contained zero open documents.

The exact `2.2.0-e1.5` rename and folder recipes also ran against private parts. Reopening each staged file verified the new name or folder membership. Each retained the original volume, and backup undo recovered its original native file hash. The corresponding writes were `c_01M7X91056B448GF66X067ZEHN` and `c_01M7X9130HEFQ7H91E4H3S2KEB`. Local candidate `2.2.0-e1.7` (database commit `b8cab94`) adds those two major-34 evidence records. The release pin remains v2.1.0. The private feature transcripts are under `C:\SwAgentSpikes\e1-native-gate-live\exact-features` and the public edit results under `C:\SwAgentSpikes\e1-native-batch-live\integrated-final`.

All 13 recipe and script bodies in `b8cab94` compiled with the Kit 0.4.0 reference assembly and matching wrapper from `2022f74` against SolidWorks 2024 interop 32.5.0.48. The database validator and 73 tests passed. The local `2.2.0-e1.7` archive SHA-256 is `6e3c871df964fd30e015be128d325ffc3fb5eb0cfd246c553a3f2ad1e81e22d9`. The candidate Kit, wrapper and recipe compilation log are under `C:\SwAgentBuild\e1-kit-reviewed-2022f74` and `C:\SwAgentBuild\e1-db-reviewed-b8cab94`.
