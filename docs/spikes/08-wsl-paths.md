# Spike 8 — WSL filesystem paths

**Status: finished 2026-11-18; follow-up re-run (P8-3) done the same day, and it explains the
failure.** **Fallback taken, and kept by the coordinator after the re-run (P8-4 not adopted now): model files
on the WSL filesystem are refused.** The re-run, with each location's own fresh fixtures, both host names
measured first once and file names that exist nowhere else, shows the failure belongs to the host
name: **SolidWorks 2026 never resolves a referenced document through a `\\wsl.localhost\…` path**,
in every order, while **`\\wsl$\…` resolves correctly in every order**. In the first run the
unresolved components were then found by name in another folder (`C:\`), which made the wrong
read and, on save, the re-pointed references.

## Answer (first run)

| Question | Answer |
|---|---|
| Does SolidWorks open and save model files under `\\wsl.localhost\<distro>\…` correctly? | **No (assemblies); yes for parts and drawings on their own.** **Parts:** open, rebuild, save, SaveAs, close and reopen all succeeded with errors 0, warnings 0. **Drawings:** the same (one open warned `1`, ID mismatch, after its assembly had been saved). **Assemblies:** the assembly opened from `\\wsl.localhost\…` (its stored references naming the three parts beside it, under `\\wsl.localhost\…`) **loaded all three components from `C:\SwAgentSpikes\fixtures\<same run>\`**, files of the same names made separately on `C:\`; its first open warned `33` (`NeedsRegen` + `IdMismatch`), **every rebuild failed** with `GetWhatsWrong` "Mates: error 1" (3 of 3, in each of three runs), and **saving it rewrote its stored references to the `C:\` files**. The same folder reached as `\\wsl$\<distro>\…` loaded its own components and rebuilt cleanly (3 of 3, three runs). Every location had its own freshly started SolidWorks, so neither memory nor the session's folder history explains it; the cause was not known then (the re-run, below: SolidWorks cannot resolve a `\\wsl.localhost` reference at all, and its search then found the `C:\` files, by all appearances through its recent save locations, which outlive a restart). **Order confound:** every run measured the locations in the same order, `C:\` → `\\wsl.localhost` → `\\wsl$`, on the same WSL files, so the `\\wsl$` session always came last, after the `\\wsl.localhost` session had saved the assembly with its references re-pointed to `C:\` (its first open warned `33` too). Its clean result may depend on that order rather than on the host name; the follow-up re-run (P8-3) runs each host name first once. **(Settled by the re-run, below: it depends on the host name, not the order.)** **Speed:** 0.9–2.1× `C:\`: opens 1.07× (part, assembly) and 1.33× (drawing), rebuilds 1.0×, saves 1.1–2.0×, SaveAs 1.3–1.6×, closes 0.9–1.0×; raw file I/O 4–21× slower (8 MB: write 0.056 s vs 0.003 s, read 0.032 s vs 0.008 s). |

### Re-run (P8-3): the cause

| Question | Answer |
|---|---|
| Does `\\wsl$\…` work on its own, or only after the `\\wsl.localhost` save re-pointed the references? | **On its own, in every order.** Measured **first** (run 183124: its own fixtures built through `\\wsl$\…`, nothing of the run anywhere else yet), **second** (run 183951, after `\\wsl.localhost`) and with **unique names** (run 184728): the part, the assembly and the drawing opened with errors 0; the assembly's stored references named its own `\\wsl$\…` folder and its three components loaded from there, resolved, every time (3 of 3 opens in 183124 and 183951); every rebuild was clean; save, SaveAs and reopening the SaveAs copy succeeded (errors 0). Warnings: only `NeedsRegen` (32) on the assembly, exactly as on `C:\`; **no IdMismatch anywhere in the re-run**. |
| Why did the `\\wsl.localhost` assembly load its parts from `C:\`? | **Because SolidWorks cannot resolve a reference by a `\\wsl.localhost` path at all, and then searched by name.** With its own fresh fixtures, measured first (183951, 184728) or after `\\wsl$` (183124): every open of the assembly, and of the drawing (which references the assembly), returned **errors 2** (`swFileNotFoundError`), warnings 0; the assembly's components named the right files, in its own folder, which exist, but were **suppressed** (state 0, not loaded), and the "rebuild" was clean only because nothing was loaded. Parts on their own opened and saved fine. With unique names nothing else could be found, so this is the bare behaviour. The search settings were the same in every session: "search file locations for external references" on, Referenced Documents folders empty, "exclude active folders and recent save locations" **off**, subfolders off, load external references "All". So when the lookup fails SolidWorks goes on to "active folders and recent save locations": in the first run the session before the WSL measurement had just saved into the `C:\` fixtures folder, which held the same names, and the assembly took those (IdMismatch, mate errors). In the re-run the most recent save location before each `\\wsl.localhost` measurement was the WSL folder itself (built through `\\wsl.localhost` in the session before), and nothing was found, although same-named files sat in up to 32 other folders (`sameNamedElsewhere`), among them a `\\wsl$` folder saved minutes before and the previous run's `C:\` folder. (Which recent locations SolidWorks searches is inferred from these runs, not documented.) |
| Does a file saved through one spelling open through the other? | **Yes, both ways, when the open goes through `\\wsl$` or the stored references are `\\wsl$`** (run 184728, `otherSpelling.*`). The `\\wsl.localhost`-made assembly (references stored as `\\wsl.localhost\…`) opened through `\\wsl$\…`: errors 0, warnings 0, all three components loaded from its folder, reported as `\\wsl$\…`. The `\\wsl$`-made assembly opened through `\\wsl.localhost\…`: errors 0, warning 32, all three loaded through their stored `\\wsl$\…` paths, so that document mixes both spellings. |
| Speed through `\\wsl$` (medians per run, × `C:\`; ranges over the first run 145138 and the re-runs 183124, 183951, 184728) | Parts: open 1.07–1.13×, rebuild 0.96–1.05×, save 1.8–2.0×, SaveAs 1.3–1.4×. Assembly: open 1.25–1.27×, rebuild 1.05–1.22×, save 2.1–2.6×, SaveAs 1.4–1.6×. Drawing: open 1.8–1.9×, rebuild 0.8–1.35× (around 0.02 s), save 1.15–1.4×, SaveAs 1.4–1.7×. Raw 8 MB I/O on WSL: write 0.056–0.063 s vs 0.002–0.003 s, read 0.027–0.034 s vs 0.007–0.008 s. |

## Decision

**Fallback of §19: refused in preflight, with advice to work under a Windows drive.** An assembly
that resolves its components to other files is a wrong read and, once saved, a corrupted file,
and nothing in the result tells the agent or the user. `DESIGN.md` edits made:
- **§9** ("Files on the WSL filesystem"): the "untested, add a note" rule is replaced by the refusal
  (documents and outputs, P8-1 and P8-2), with the reason and the error codes (`invalid_argument`
  from read tools, `preflight_failed` from the gate); the path-translation table is unchanged (a
  POSIX path still has to be recognised to be refused clearly).
- **§19** Phase 0 status, and Phase A (the refusal is part of its path handling); **§20**
  question 3.

**Decided by the coordinator (2026-11-18):**
- **P8-1. Scope of the refusal: the widest, adopted for now.** Every tool that opens, reads or
  saves a SolidWorks document (part, assembly or drawing), reads of closed files included, for both
  `\\wsl.localhost\…` and `\\wsl$\…`. Reason: simplest and safe while the cause is unknown (a
  part's references could be hit the same way, and `\\wsl$` worked on one fixture set only);
  revisited after the P8-3 re-run. Not taken: refusing only assemblies and drawings, or translating
  WSL paths to `\\wsl$\…` with a note.
- **P8-2. Outputs SolidWorks writes to a WSL path (SaveAs, exports such as STEP or PDF): refused
  too until tested.** Reason: untested, and the same rule everywhere is simpler.
- **P8-3. Re-run to find the cause: listed as a follow-up re-run** in §19 (automatic, before Phase B
  ends): fixtures with names that exist nowhere
  else; the `C:\` fixtures deleted before the WSL session; `Tools > Options > File Locations >
  Referenced Documents` and the "search file locations for external references" setting read and
  logged; one run each with `\\wsl.localhost` and `\\wsl$` first. **Done 2026-11-18** (runs 183124,
  183951, 184728): each location got its own fresh fixtures, built just before it was measured, so
  no `C:\` twin of the run existed while a WSL location ran (the `C:\` location ran last; older runs'
  `C:\` fixtures were left in place and logged as `sameNamedElsewhere` instead of deleted); the third
  run used unique names. Answers above.

**Decided by the coordinator (2026-11-18), on the re-run:**
- **P8-4. Support WSL files through `\\wsl$\…` instead of refusing them: not adopted now.** Phase
  A keeps the refusal of P8-1 (simple and safe); its reason is now "`\\wsl.localhost` never resolves
  references; `\\wsl$` untested in the remaining cases" (§9). P8-4 is recorded in §20 question 3 as
  an open option for a later phase, with its preconditions: test the same file open under both
  spellings at once, exports to `\\wsl$\…`, and SolidWorks 2024; then decide. The evidence and the
  recommendation as proposed: Evidence: `\\wsl$`
  resolved every reference correctly in every run that measured it (the first run's three, last on
  shared fixtures; the re-run's three, first or second on its own fixtures, once with unique names),
  with clean rebuilds and, in the re-run, no IdMismatch, at 1.0–2.6× the time on
  `C:\`; `\\wsl.localhost` never resolved one. Recommendation: (a) the worker translates every WSL
  path it is given (`/home/…` and `\\wsl.localhost\<distro>\…`) to `\\wsl$\<distro>\…` before any
  SolidWorks call, and reports paths back in the caller's spelling; (b) after every open of an
  assembly or drawing on a WSL path, it checks that no load error was returned and every component
  loaded from where its reference points (no suppressed-because-missing component, no
  `IdMismatch`), and refuses the read otherwise, whatever the location (a cheap guard that also
  catches the first run's failure mode on any drive); (c) **keep refusing a document the user has
  open under `\\wsl.localhost\…`** (a double-click in Explorer opens it that way, and its
  references are then unresolved in the user's own session), and (d) keep P8-2 (exports to WSL)
  until tested, though SaveAs to `\\wsl$` worked here. Untested and needed before adopting it: the
  same file open under both spellings at once (the user's `\\wsl.localhost` window and the
  worker's `\\wsl$` open), exports (STEP, PDF) to `\\wsl$`, and SolidWorks 2024.

**What the re-run changes in `DESIGN.md` (2026-11-18):** §9 states the cause (marked as the re-run's)
and the refusal's new reason, kept for Phase A; §19's status and follow-up tables; §20 question 3
(P8-4 as an open option with its preconditions).

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition).
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. Five
  SolidWorks starts per run (fixtures on `C:\`, fixtures on WSL, then one fresh instance per
  measured location, "no other location's folder accessed"); each closed at the end.
- **Re-run, 2026-11-18**, automatic (builder agent, with the user's standing consent), no manual
  steps; each run started and closed its own SolidWorks 2026 six times, all `completed`, WSL root
  `\\wsl.localhost\Ubuntu\home\m0obot\SwAgentSpikes`, `--fixtures per-location`, 3 repeats:
  `C:\SwAgentSpikes\runs\20261118-183124-spike08\` (`--order wsl-alias,wsl,c`),
  `20261118-183951-spike08\` (`--order wsl,wsl-alias,c`) and `20261118-184728-spike08\`
  (`--order wsl,wsl-alias,c --unique-names`, with the `otherSpelling.*` opens). Each session's
  `searchSettings`, each open's `warningNames` and each location's `sameNamedElsewhere` are in
  `spike08.jsonl`.
- First run used: `C:\SwAgentSpikes\runs\20261118-145138-spike08\` (`spike08.jsonl`,
  `spike08-summary.json`), WSL root `\\wsl.localhost\Ubuntu\home\m0obot\SwAgentSpikes`,
  3 repeats, outcome `completed`. Corroborating: `20261118-144403-spike08` (same harness, same
  results) and `20261118-143827-spike08` (one SolidWorks for all locations; same results).
  Spike code: `spikes/Spike08.WslPaths`.
- The `C:\` fixture files were not written during the WSL session (their modified times all
  precede it).

Medians, seconds (× = relative to `C:\`; n = 3 for open and rebuild, 1 for save and SaveAs):

| Document | Operation | `C:\` | `\\wsl.localhost` | `\\wsl$` |
|---|---|---|---|---|
| part | open | 2.444 | 2.612 (1.07×) | 2.615 (1.07×) |
| part | rebuild | 0.094 | 0.094 (1.00×) | 0.099 (1.05×) |
| part | save | 0.093 | 0.152 (1.63×) | 0.183 (1.97×) |
| part | SaveAs | 0.333 | 0.426 (1.28×) | 0.447 (1.34×) |
| assembly | open | 2.575 | 2.755 (1.07×) | 3.280 (1.27×) |
| assembly | rebuild | 0.090 | **failed 3/3** | 0.104 (1.16×) |
| assembly | save | 0.090 | 0.180 (2.00×) | 0.186 (2.07×) |
| assembly | SaveAs | 0.309 | 0.445 (1.44×) | 0.473 (1.53×) |
| drawing | open | 1.068 | 1.419 (1.33×) | 2.006 (1.88×) |
| drawing | save | 0.239 | 0.272 (1.14×) | 0.276 (1.15×) |
| drawing | SaveAs | 0.186 | 0.295 (1.59×) | 0.320 (1.72×) |

Excerpts (`spike08-summary.json` `ops`; fields trimmed, values unchanged):

```json
{"location":"wsl","op":"storedReferences","repeat":1,"ok":true,"seconds":0,"detail":{"stored":["part | \\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\part.SLDPRT","part-b | \\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\part-b.SLDPRT","in-context | \\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\in-context.SLDPRT"]}}
{"location":"wsl","op":"open","repeat":1,"ok":true,"seconds":6.259,"detail":{"path":"\\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\assembly.SLDASM","errors":0,"warnings":33}}
{"location":"wsl","op":"components","repeat":1,"ok":true,"seconds":0,"detail":{"components":[{"name":"in-context-1","pathName":"C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\in-context.SLDPRT"},{"name":"part-b-1","pathName":"C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\part-b.SLDPRT"},{"name":"part-1","pathName":"C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\part.SLDPRT"}],"allInThisFolder":false}}
{"location":"wsl","op":"rebuild","repeat":1,"ok":false,"seconds":0.091,"detail":{"ok":false,"seconds":0.090579,"whatsWrong":1,"whatsWrongItems":["Mates: error 1"]}}
{"location":"wsl","op":"save","repeat":1,"ok":true,"seconds":0.18,"detail":{"ok":true,"seconds":0.1796233,"errors":0,"warnings":0,"propertyAdd":0,"dirtyBefore":true,"dirtyAfter":false,"pathName":"\\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\assembly.SLDASM","before":{"lastWriteUtc":"2026-11-18T19:53:49.3110032Z","length":101139},"after":{"lastWriteUtc":"2026-11-18T19:56:14.4659292Z","length":101629}}}
```

The next session, same folder through `\\wsl$` (the stored references now name `C:\`, written by
the save above; the components still come from the assembly's own folder):

```json
{"location":"wsl-alias","op":"storedReferences","repeat":1,"ok":true,"seconds":0,"detail":{"stored":["part | C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\part.SLDPRT","part-b | C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\part-b.SLDPRT","in-context | C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\in-context.SLDPRT"]}}
{"location":"wsl-alias","op":"open","repeat":1,"ok":true,"seconds":6.502,"detail":{"path":"\\\\wsl$\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\assembly.SLDASM","errors":0,"warnings":33}}
{"location":"wsl-alias","op":"components","repeat":1,"ok":true,"seconds":0,"detail":{"components":[{"name":"part-1","pathName":"\\\\wsl$\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\part.SLDPRT"},{"name":"in-context-1","pathName":"\\\\wsl$\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\in-context.SLDPRT"},{"name":"part-b-1","pathName":"\\\\wsl$\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-145138-spike08\\part-b.SLDPRT"}],"allInThisFolder":true}}
{"location":"wsl-alias","op":"rebuild","repeat":1,"ok":true,"seconds":0.104,"detail":{"ok":true,"seconds":0.1043895,"whatsWrong":0,"whatsWrongItems":[]}}
```

The `C:\` control:

```json
{"location":"c","op":"open","repeat":1,"ok":true,"seconds":6.012,"detail":{"path":"C:\\SwAgentSpikes\\fixtures\\20261118-145138-spike08\\assembly.SLDASM","errors":0,"warnings":32}}
{"location":"c","op":"rebuild","repeat":1,"ok":true,"seconds":0.105,"detail":{"ok":true,"seconds":0.1046081,"whatsWrong":0,"whatsWrongItems":[]}}
```

Re-run excerpts (`spike08.jsonl`; fields trimmed, values unchanged). `\\wsl.localhost` measured
first, own fixtures (run 183951):

```json
{"location":"wsl","op":"storedReferences","detail":{"stored":["part | \\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-183951-spike08\\wsl\\part.SLDPRT","…part-b…","…in-context…"]}}
{"location":"wsl","op":"open","repeat":1,"ok":true,"detail":{"errors":2,"warnings":0,"warningNames":[]}}
{"location":"wsl","op":"components","repeat":1,"ok":false,"detail":{"components":[{"name":"part-1","pathName":"\\\\wsl.localhost\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-183951-spike08\\wsl\\part.SLDPRT","suppression":0,"resolved":false},"… the other two alike"],"allInThisFolder":true}}
```

`\\wsl$` measured first, own fixtures (run 183124):

```json
{"location":"wsl-alias","op":"open","repeat":1,"ok":true,"detail":{"path":"\\\\wsl$\\Ubuntu\\home\\m0obot\\SwAgentSpikes\\20261118-183124-spike08\\wsl-alias\\assembly.SLDASM","errors":0,"warnings":32,"warningNames":["swFileLoadWarning_NeedsRegen"]}}
{"location":"wsl-alias","op":"components","repeat":1,"ok":true,"detail":{"components":[{"name":"in-context-1","pathName":"\\\\wsl$\\…\\wsl-alias\\in-context.SLDPRT","suppression":2,"resolved":true},"… part, part-b alike"],"allInThisFolder":true}}
{"location":"wsl-alias","op":"rebuild","repeat":1,"ok":true,"detail":{"whatsWrong":0,"whatsWrongItems":[]}}
```

The search settings, the same in every session of the three runs:

```json
{"ev":"searchSettings","searchFileLocationsForExternalReferences":true,"includeSubFolders":false,"excludeActiveFoldersAndRecentSaveLocations":false,"loadReferencedDocumentsInMemory":true,"openReferencedDocumentsReadOnly":false,"noPromptOrSave":false,"externalReferencesDisabled":false,"loadExternalReferences":"swLoadExternalReferences_All","referencedDocumentsFolders":"","searchFolders":""}
```

Opened through the other spelling (run 184728, unique names):

```json
{"location":"wsl","op":"otherSpelling.open","detail":{"pathName":"\\\\wsl$\\…\\wsl\\20261118-184728-spike08-wsl-assembly.SLDASM","errors":0,"warnings":0},"components":"3 resolved, \\\\wsl$\\…\\wsl\\…"}
{"location":"wsl-alias","op":"otherSpelling.open","detail":{"pathName":"\\\\wsl.localhost\\…\\wsl-alias\\20261118-184728-spike08-wsl-alias-assembly.SLDASM","errors":0,"warnings":32},"components":"3 resolved, through their stored \\\\wsl$\\… paths"}
```

## Surprises (for SW-Macro-Database gotchas)

1. **SolidWorks 2026 cannot resolve a referenced document through a `\\wsl.localhost\…` path**
   (re-run): an assembly or drawing opened there returns `swFileNotFoundError` (2) and leaves its
   components suppressed, although the files are where the references say; the same files through
   `\\wsl$\…` resolve. When the lookup fails, SolidWorks searches on (with "exclude active folders and
   recent save locations" off, the default) and **can load same-named files from another folder**,
   with only a load warning (`swFileLoadWarning_IdMismatch`, bit 1) and mate errors to show for it;
   **saving the assembly then rewrites its references to those files** (first run).
2. **`GetDocumentDependencies2` on the closed file reports the stored paths, not what an open will
   load**; check the loaded components' `GetPathName` after the open.
3. SolidWorks works on files under `\\wsl.localhost` at 0.9–2.1× the time on `C:\` (saves are the
   slowest), although raw I/O there is 4–21× slower.
4. Starting SolidWorks with `SW_SHOWMINNOACTIVE` still lets its start-up window take the
   foreground (`"tookForeground":true` in all five starts of this run).
