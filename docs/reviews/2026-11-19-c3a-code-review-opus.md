# Code review — Phase C batch C3a, the plugin generator as a library (opus, 2026-11-19)

Branch `phaseC-c3a` at 451616a, against `phaseC` (8bd71df). Contract: SPEC/03 §15, §21 (C3a row and
file ownership), §8.8, D§14.3–14.4, SPEC/01 §10, `tools/dev-install.ps1` and `tools/lib/install.ps1`.

**Verdict: merge after R1 is fixed and R2 is decided.** The rest can be fixed here or in C3b.

**What I ran:**

- `check.cmd` on the mirror `C:\SwAgentBuild\phaseC-c3a`: build exit 0 with 0 warnings. All six test
  projects exit 0. Bridge: 714 passed, 10 skipped (the 9 RealPackage tests and the tray live test).
  `Generated_output_passes_claude_plugin_validate` ran (`claude.exe` is installed) and passed.
- A Release `dotnet publish` of the bridge, `-r win-x64 --self-contained`, the way `Publish-App` runs it.
  `app\plugin\` holds all eight sources: `common`, `windows`, `wsl` and
  `wsl-templates\sw-agent-deny-check.sh`.
- The base commit's PowerShell `New-Marketplace`, run on the base `plugin/` with the golden tests' inputs
  (the same bridge version, the same WSL roots including `O'Brien`, and a test instance `devtest`). I
  diffed its output against the four golden folders, with the data root normalised. Every byte matches
  (`.mcp.json`, `hooks.json`, `deny-check.sh`, the JSON layout, the WSL quote escaping) except the
  intended changes:
  - the marketplace description;
  - the marker text;
  - the plugin version format;
  - the new stamp file;
  - the rewritten SKILL.md.

  So the goldens do pin today's dev-install output plus §15's additions. One caveat: they were written
  by the generator itself (`SWAGENT_UPDATE_GOLDEN=1`), and no test recomputes the comparison. That is
  fine, because the PowerShell generation is deleted in C3b.
- Two small Windows experiments, both in `C:\SwAgentBuild\phaseC-c3a-psreview\`:
  - directory renames with handles open below the folder (R4);
  - `Directory.Delete(recursive)` on .NET 10 with one file held open (R1).

## Findings

### C3a-R1 — High: a failed delete removes the ownership marker, so SW-Agent then refuses its own folder for good

`PluginFolders.cs:129` (`TryDeleteOwned`), `:50` (`CreateOwned`) and `:112` (`RemoveOldCopies`) call
`Directory.Delete(path, recursive: true)`.

**What .NET 10 does.** When one file in the tree is held open, `Directory.Delete` deletes everything else,
including `.sw-agent-dev-install`, and then throws. I checked this on this machine (.NET 10.0.15) with a
staging-shaped tree:

```
delete failed: IOException: The process cannot access the file 'SKILL.md' because it is being used by another process.
marker still there: False
folder still there: True
  left \sw-agent\skills\sw-macro-database\SKILL.md
```

**Consequence.** After a failed swap, `GenerateSide`'s `finally` (`PluginGenerator.cs:270-274`) calls
`TryDeleteOwned(staging)`. That moment is when antivirus is still scanning the files just written to
staging, which is the reason §13.1 retries renames at all. If one file is still held:

1. `plugin\windows.staging\` is left without its marker.
2. At every later generation, `CreateOwned(staging)` → `AssertOwnedOrMissing` throws
   `PluginFolderNotOwnedException`.
3. The side is **Refused** at every hourly retry, with a false message ("was not created by SW-Agent …
   Move it away").

The same thing happens when `CreateOwned` itself fails partway through deleting a leftover staging folder.
For `.old-*` asides the result is only a leak: an aside that loses its marker is never deleted again.

A short-lived lock thus becomes a permanent refusal that only the user can clear. The dev install's
`Remove-Item` had the same shape, but it ran once and interactively. The bridge retries on its own,
hourly, while sessions and scanners are active.

**Fix.** Make the marker the last thing to go: one `DeleteOwned(path)` used by all three call sites. Any one
of these works:

- (a) Delete every child except the marker, then the marker, then the folder.
- (b) Rename the folder to a unique `<name>.del-<stamp>` first. A rename fails atomically, so the marker
  stays when it fails. Then delete it, and sweep owned `*.del-*` like `.old-*`.
- (c) On failure, write the marker again if the folder still exists.

Option (a) with (c) as a backstop is the smallest. `CreateOwned` also has a crash window between
`CreateDirectory` and writing the marker. Option (b), or writing the marker into a temporary name and
renaming it in, closes that window too.

**Test.** Hold a file in a generated staging folder so the swap fails, release it, generate again, and
expect **Generated**, not Refused. Do the same for `CreateOwned` over a locked leftover.

### C3a-R2 — Medium (decide before C3b): any open handle under a side blocks the swap; whether a running Claude Code session holds one is untested

Windows refuses to rename a directory while any handle below it is open, whatever the share mode. I
checked `[IO.Directory]::Move(side, side.old)` in four cases:

| Handle | Rename |
|---|---|
| `FileSystemWatcher` on `side\sw-agent\skills` | **failed** (access denied) |
| file open with `FileShare.ReadWrite \| Delete` | **failed** |
| file open with `FileShare.ReadWrite` | **failed** |
| watcher on `side` itself | succeeded |

So the swap works only if no Claude Code session keeps a handle or a directory watch inside
`plugin\<side>\sw-agent\`. D§14.3 says sessions load the plugin "in place". If Claude Code watches skill
folders for live reload, every regeneration fails while any session is open (after its 10 × 500 ms
retries), and the hourly retry fails too. The code handles this safely (**Failed**, old side kept, as the
rename-aside test shows). But a knowledge install would then never reach the plugin on a machine where
Claude Code is always open.

**Fix (C3b and §18.4).** Add an EndToEnd or §18.4 check: keep a real `claude` session open on the
generated marketplace, regenerate, and expect **Generated**. If it fails, the design needs one of these:

- a versioned plugin folder;
- telling the user to close sessions;
- a balloon after N failed hours.

Until then, the C3b status line and balloon should say "close Claude Code sessions to finish updating
the plugin" when a swap fails with access denied.

### C3a-R3 — Medium: the stamp holds the package version, not the package's identity

`PluginGenerator.cs:174` (`StampFor`): `new(_bridgeVersion, package?.Version, Format)`.

C1 review R7, now in §13.1, made a same-version package with other content a real case: index files are
named `<version>-<sha8>` "so a same-version package with other content gets a new file". A test instance
that re-runs `-KnowledgeZip` with a rebuilt 2.0.0 is the everyday example.

With a version-only stamp, the following goes wrong. After such an install, if the triggered regeneration
fails (R2), the side never looks stale again. It keeps the old always-list and the old copied skills, and
the hourly retry never runs.

**Fix.** Add `packageSha256` (`KnowledgePackage.PackageJsonSha256`, already computed) to the stamp and to
`PluginStamp`, and compare it. Keep `package` as the version for people who read the file. Bump `Format`
to 2, or leave it at 1: an old stamp without the field reads as stale either way. Change §15's
`{bridge, package, generator}` in the spec to match.

### C3a-R4 — Low/Medium: when the rename-in fails, `plugin\<side>` is missing for up to about 5 s

`PluginFolders.cs:76-95`. The old side is renamed aside, and then the rename-in is retried 10 × 500 ms
before the put-back. A session that starts in that window finds no marketplace folder.

The usual cause of a failed rename-in is a scanner holding a fresh staging file. That is the case the
retries exist for, so the window is not rare.

**Fix.** Retry the swap as a unit: try the rename-in once, and on failure put the old side back at once.
Then wait and repeat aside + in, up to 10 times. The target is then missing only for the milliseconds
between two renames. The put-back test stays as it is.

### C3a-R5 — Low: until C3b lands, `phaseC`'s dev install would install the raw template

§21 says "`phaseC`'s dev install keeps working as Phase B's until C3b replaces it". After C3a merges, its
`New-Marketplace` copies `plugin/common/sw-agent/skills/sw-agent/SKILL.md` as it is, with the literal
`{{PACKAGE}}` and `{{ALWAYS}}`. The marketplace description it installs would also read "generated by the
SW-Agent bridge".

This is harmless only if nobody runs the dev install from `phaseC` between the C3a and C3b merges.

**Fix.** Say so in HANDOFF or the merge note. Or have C3b land before anyone installs from `phaseC`. No
code change in C3a.

### C3a-R6 — Low: an `ArgumentException` can escape `GenerateSides`

`PluginVersion` (`PluginGenerator.cs:156-161`) throws `ArgumentException` for a bridge version that is not
SemVer. It is called inside `Fill` (`:293`) and at `:196`, but `GenerateSides` catches only `IOException`,
`UnauthorizedAccessException` and `PluginGenerationException` (`:205`). The documented contract is "throws
only for a malformed generate.json". `Directory.Build.props` makes this unlikely today (`0.1.0[+sha]`).
Still, a `-p:Version=…` or `InformationalVersion` override would crash C3b's trigger in
`KnowledgeUpdater` instead of failing the side.

**Fix.** Check the version once in the constructor: throw `PluginGenerationException`, or compute
`_pluginVersionCore` there.

### C3a-R7 — Low: `SWAGENT_UPDATE_GOLDEN=1` makes the golden tests pass without checking anything

`PluginTestSupport.cs:103-114` rewrites the golden folder and returns. A variable left set in a shell, or in
CI, turns both golden tests green while comparing nothing.

There is also a trap on the mirror. `Golden.Root` is the build tree's `RepoRoot`, so on
`C:\SwAgentBuild\…` the rewrite lands in the mirror. The next `rsync --delete` from WSL then silently
discards it.

The deletion itself is safe: the path is fixed, under the repo's test folder.

**Fix.**
- After rewriting, call `Assert.Fail("golden output rewritten at <dir>; review the diff and run again without SWAGENT_UPDATE_GOLDEN")`.
- Refuse the switch when `CI` is set.
- Add one line in the class comment: on the mirror, copy `golden/` back to the worktree.

### C3a-R8 — Low: mirror builds stamp `bridge: "0.1.0"` for every build

Verified: the mirror's published `SwAgent.Bridge.exe` has ProductVersion `0.1.0`, because the mirror has no
`.git`. Two different bridge builds from mirrors therefore have the same stamp, and the stale check cannot
tell them apart. This matters only for a start-time regeneration after an app swap that did not itself
regenerate. The dev install calls `--generate-plugin` explicitly, so it does not apply today.

**Fix (optional, C3b).** Have the dev install pass the commit when it publishes from a mirror, for example
`-p:SourceRevisionId=$(git rev-parse HEAD)` computed on the WSL side. Or accept this and note it in
`PluginVersion`'s comment.

### C3a-R9 — Nit: skill wording

`plugin/common/sw-agent/skills/sw-agent/SKILL.md`:

- **Line 32:** "SW-Agent cannot run them yet" hints at a later phase. Use "SW-Agent does not run them".
- **Line 8:** "in this version, only reads from it" is accurate for Phase C. It is one more line that
  Phase D must remember to change. Fine if the Phase D spec lists it.

The body otherwise follows D§14.4's order, limited to what exists after Phase C. Every tool it names exists
in `ToolDispatcher`: `sw_status`, `sw_feature_tree`, `sw_references`, `sw_query`, `kit_help`, `sw_change`,
`sw_cancel`, `db_search`, `db_entry`, `api_status`, `gotchas_for` and `scripts_list`. The `Kit.Read` method
list matches `src/SwAgent.Kit/Kit.cs`. The majors note (32 = 2024, 34 = 2026) matches §4.1. It correctly
leaves out:

- scripts as a step in the preference order;
- writes, `write_busy` and verification;
- `sw_undo_change` and `sw_changes_list`;
- offering `sw-macro-contribute`;
- "Windows paths to raw API calls" (`sw_query` cannot reach the raw API).

## The builder's seven questions

1. **Mirror builds: `0.1.0+k2.0.0`; a `+` in the package version becomes `.`.**
   - **Accept.** It is valid SemVer, and dropping an unknown commit is better than inventing one. See R8
     for the stamp side.
   - Replacing `+` with `.` is fine for a SemVer package version: the identifiers stay non-empty.
   - Dropping the bridge's prerelease (`0.2.0-beta.1+…` → `0.2.0+…`) follows §15's literal
     `<major.minor.patch>`. Say so in the spec, or keep the prerelease. Not important while the version
     is 0.1.0.
2. **No package: "(none installed)" and a sentence instead of the always-list, no package skills.**
   - **Accept.** The text reads "Knowledge package: SW-Macro-Database (none installed)." and "No knowledge
     package is installed yet, so there is no always-list."
   - The body still sends the agent to the `db_*` tools, which answer with their own error. That is fine.
3. **The stamp holds only the package version. Should it hold the `package.json` hash?** **Yes**, see R3.
   It costs nothing (`PackageJsonSha256` is there), and it matches C1 R7's rule for the index.
4. **`"wsl": null` leaves an existing `plugin\wsl\` untouched.** **Accept.**
   - Deleting it could break a WSL registration that still points at it. Leaving it is the conservative
     choice under the ownership rule.
   - It then ages silently: `StaleSides` ignores it, and its always-list and bridge version freeze.
   - C3b's dev install, which knows when the user removed WSL, should log it or delete it explicitly. The
     same applies to `"windows": false`.
5. **The marker text changed; the file name is the same.** **Accept.** Only presence counts, both in
   `Test-OwnedFolder` and in `IsOwned`. Each tool can replace the other's folders.
6. **A package without `skills/sw-macro-contribute` fails that side.** **Accept, as a backstop.** §8.1 makes
   both skill folders part of the layout. The right place to refuse such a package is C2's verifier,
   before install. Otherwise every install of it leaves both sides on the old package and retries hourly
   to no effect. Ask C2 to check that both skill folders are listed in `files`.
7. **The `generate.json` path is computed inside `Plugin/`.** **Accept.** `DataRoot.cs` was C2's file during
   C2 ∥ C3a. C3b may move it to `DataRoot.PluginGenerateJson` when it writes the dev install, so the
   PowerShell and the bridge name it once.

## What I found sound

- **Refusal.** An unowned side, or an unowned staging folder, is refused before any work. The other side
  is still generated. Only `.old-*` folders that carry the marker are swept. A *file* in a side's place is
  refused too.
- **Swap.** Renames only, the 10 × 500 ms retry from §13.1, and the put-back when the rename-in fails, whose
  error names the aside's path. The tests cover put-back, aside failure, a retry that succeeds and old
  copies (`PluginFoldersTests`). The `Rename` filter's precedence is right: `ex is (IOException or
  UnauthorizedAccessException) && ex is not DirectoryNotFoundException && Directory.Exists(from)`.
- **Path traversal in copied package skills.** Segments `""`, `.`, `..`, `\` and `:` are refused, and a copy
  that would overwrite one of SW-Agent's own files is refused. Trailing-dot and trailing-space segments
  stay inside the folder (checked with `GetFullPath`). C2's verifier enforces the R12-14 path rule on top.
- **The WSL template.** It must hold the placeholder exactly once and have no BOM. Each `'` is written
  `'\''`. The result is written with LF and no BOM. The tests use `O'Brien` in the golden data root.
- **The skill template.** One regex pass. A placeholder in a gotcha title is not expanded again. An
  unknown `{{` is refused. Links are rebased to `../sw-macro-database/gotchas/…`, and the test resolves
  them on disk. The always-list format matches the real v2.0.0 package's own `SKILL.md` (lines 64-73 of
  `sw-macro-database-2.0.0.zip`).
- **`generate.json`.** A missing file means nothing is generated and nothing is stale. A malformed file
  throws `PluginGenerationException`, and the message names the file and the field. C3b must catch it in
  `IsStale` too.
- **Publish items.** One `None` glob for `plugin/**` plus the deny template, linked into `plugin\` and
  `plugin\wsl-templates\`. Both are in the test `bin\` and in a real publish (checked above). The
  `golden/** -text` attribute overrides the root `*.json eol=crlf`, so the goldens stay LF on a Windows
  checkout.
- **`PluginTests` moved as §15 says.** They check the matchers, exec form, `timeout`, no `onFailure`, the
  server key and tool prefix, the three skill folders, the always-list and no leftover placeholders, on
  both sides and for a test instance. `claude plugin validate` runs with a scratch `CLAUDE_CONFIG_DIR`. The
  shim test still pins the matcher to `DenyCheck.FileTools`, now through the golden files.

## Simpler (optional)

`PluginJson` (173 lines) exists only to write JSON byte-identical to `ConvertTo-JsonText`. That was worth
having to prove parity, and I confirmed the parity above. Once C3b deletes the PowerShell generation,
`JsonSerializer` with `WriteIndented` and `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` would do,
followed by one golden refresh. Keep the class if diffs against Phase B installs still matter to you.

## For C3b

- Take the knowledge lock around `Generate` and `IsStale`.
- Catch `PluginGenerationException` from `IsStale`.
- Show one balloon per refusal state, not one per hourly retry: a Refused side stays stale forever by
  design.
- Make the R2 live-session test.
- Pass `dataRoot` as the CLI's `--instance` data root, so `InstanceName.Suffix` names the marketplace
  `sw-agent-local-<inst>` as the golden test instance does.
