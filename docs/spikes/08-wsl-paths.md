# Spike 8 — WSL filesystem paths

**Status: finished 2026-11-18**, with the cause of its main failure unexplained. **Fallback taken:
model files on the WSL filesystem are refused**; parts and drawings worked, but an assembly opened
from `\\wsl.localhost\…` silently loaded its components from somewhere else, failed its rebuild,
and a save then re-pointed its references there.

## Answer

| Question | Answer |
|---|---|
| Does SolidWorks open and save model files under `\\wsl.localhost\<distro>\…` correctly? | **No (assemblies); yes for parts and drawings on their own.** **Parts:** open, rebuild, save, SaveAs, close and reopen all succeeded with errors 0, warnings 0. **Drawings:** the same (one open warned `1`, ID mismatch, after its assembly had been saved). **Assemblies:** the assembly opened from `\\wsl.localhost\…` (its stored references naming the three parts beside it, under `\\wsl.localhost\…`) **loaded all three components from `C:\SwAgentSpikes\fixtures\<same run>\`**, files of the same names made separately on `C:\`; its first open warned `33` (`NeedsRegen` + `IdMismatch`), **every rebuild failed** with `GetWhatsWrong` "Mates: error 1" (3 of 3, in each of three runs), and **saving it rewrote its stored references to the `C:\` files**. The same folder reached as `\\wsl$\<distro>\…` loaded its own components and rebuilt cleanly (3 of 3, three runs). Every location had its own freshly started SolidWorks, so neither memory nor the session's folder history explains it; the cause is not known. **Order confound:** every run measured the locations in the same order, `C:\` → `\\wsl.localhost` → `\\wsl$`, on the same WSL files, so the `\\wsl$` session always came last, after the `\\wsl.localhost` session had saved the assembly with its references re-pointed to `C:\` (its first open warned `33` too). Its clean result may depend on that order rather than on the host name; the follow-up re-run (P8-3) runs each host name first once. **Speed:** 0.9–2.1× `C:\`: opens 1.07× (part, assembly) and 1.33× (drawing), rebuilds 1.0×, saves 1.1–2.0×, SaveAs 1.3–1.6×, closes 0.9–1.0×; raw file I/O 4–21× slower (8 MB: write 0.056 s vs 0.003 s, read 0.032 s vs 0.008 s). |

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
  logged; one run each with `\\wsl.localhost` and `\\wsl$` first.

## Evidence

- SolidWorks **2026 SP0, revision 34.0.0** (Student/Academic edition).
- **2026-11-18**, automatic run by the coordinator with the user's consent, no manual steps. Five
  SolidWorks starts per run (fixtures on `C:\`, fixtures on WSL, then one fresh instance per
  measured location, "no other location's folder accessed"); each closed at the end.
- Run used: `C:\SwAgentSpikes\runs\20261118-145138-spike08\` (`spike08.jsonl`,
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

## Surprises (for SW-Macro-Database gotchas)

1. **An assembly opened from `\\wsl.localhost\…` can load its components from another folder**
   holding files of the same names (here a `C:\` folder SolidWorks had not touched in that
   session), with only a load warning (`swFileLoadWarning_IdMismatch`, bit 1) and mate errors to
   show for it; **saving it then rewrites its references to those files**. The same folder reached
   through `\\wsl$\…` resolved correctly.
2. **`GetDocumentDependencies2` on the closed file reports the stored paths, not what an open will
   load**; check the loaded components' `GetPathName` after the open.
3. SolidWorks works on files under `\\wsl.localhost` at 0.9–2.1× the time on `C:\` (saves are the
   slowest), although raw I/O there is 4–21× slower.
4. Starting SolidWorks with `SW_SHOWMINNOACTIVE` still lets its start-up window take the
   foreground (`"tookForeground":true` in all five starts of this run).
