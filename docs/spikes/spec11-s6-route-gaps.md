# SPEC/11 S6 follow-ups: the live route gaps, live

The S6 acceptance (`spec11-s6-acceptance.md` on `spec11/s6-measurement`, findings 1 and 2) found two product bugs. This records
their reproduction on the unfixed build and the fixed behaviour, both through the installed MCP path.

- **Setup**: the installed Debug test instance `s11rf` (`tools/dev-install.ps1 -Instance s11rf -SkipTask`), against a disposable
  SolidWorks 2026 SP1.1 (34.1.1) that `spikes/Spike11.Safety 2026 s4a-export` started and held, with the S4a export fixture open
  (`spec11-s4a-acceptance.md`): `holder.SLDASM` loads 8 parts hidden; `derived` is an inserted part of `block`; `pin` has
  unsaved changes (depth 45 mm instead of 40). The bridge ran with `--test-commands --test-approve-writes --sw-pid --test-allow`;
  the mode was set with the Debug `safety-mode` command.
- **Driver**: `tools/s11-route-gaps.py`, over the installed shim. The part's state is read by an observed read in Auto (the
  runner puts the case's mode back afterwards). The edits are the ones the S6 agents sent: through the assembly route, the
  component's model reached by `Component2.GetModelDoc2`, its `D1@Boss-Extrude1` set and the part rebuilt; through the part's own
  route, `ctx.Document` inside `Kit.Batch`.
- **Run**: 2026-12-06. Reproduction on `spec11/integration` at `5f9f968` (plus the spikes build fix); the fixed run on
  `fix/s11-live-route-gaps`. Evidence: `spec11-s6-route-gaps-reproduction.jsonl` and `spec11-s6-route-gaps-evidence.jsonl`
  (every tool answer, the reads and the per-case summary).

## Result

| Case | Mode | Before the fix | After the fix |
|---|---|---|---|
| The part's own live edit of `block` (loaded hidden) | Guarded | `preflight_failed`, `scope.live-target-hidden`, overridable | Unchanged (`c_01M96XV9MJ0FH9H8C2AZR1HTD5`) |
| Assembly route changes `block` (#64) | Guarded | `verify_failed`, `unclassified`, "changed the protected document 'block.SLDPRT': dimensions: position 0 value differs by 0.015"; the change stayed (`c_01M96W5F798S6NRF0RC1KPA43D`) | `verify_failed`, `scope.assembly-edit-loaded-part`, `overridable: true`, next step: report the rule, ask about Ask or Auto, try no other route. `block` read back at 30 mm, clean: reloaded from its unchanged file (`c_01M96XV9Y9KMZHSW0V344YX7SA`) |
| Assembly route changes `block` | Auto | `preflight_failed`, `unclassified`: "The live assembly update stamp changed during checkpoint capture (126 to 127)", after the change the case before kept (`c_01M96W6J2M1XEW7HNWS9B58MCK`) | `verify_failed`, `scope.assembly-edit-loaded-part`, `overridable: false`, `reason: "no-relaxed-path"`, next step names the part's own live edit route. `block` at 30 mm, clean (`c_01M96XX0ZRDN9YH109RK3CJNYQ`) |
| §6.4 edit of `block` to 40 mm, `derived` inserts it | Auto | `verify_failed`: "A pre-existing SolidWorks document changed during the negotiated write" (`c_01M96W72KQ08WJHH2Y5ZH1HW5P`) | `ok`, `block` 40 mm. `referencingRebuilt` and `dirtiedReferencing`: `derived.SLDPRT`, `holder.SLDASM`; health preserved; waivers `scope.live-target-hidden`, `proof.live-target-referenced`, `backup.checkpoint-preconditions`; disk backup kept (`c_01M96XYT5SWH4AGRF6VNCRKYAJ`) |
| Assembly route changes `pin`, dirty before | Guarded | (not run) | `verify_failed`, `scope.assembly-edit-loaded-part`; "Not restored: 'pin.SLDPRT' (it had unsaved changes before the edit, which no copy holds, and a reload would discard those too)". `pin` stays at 47 mm (`c_01M96XZM6K58DMM5TMZVWNWX6E`) |

States around the cases (observed reads): `derived` went from clean, stamp 104, to dirty, stamp 108, through the §6.4 edit and
its rebuilds. `holder` was clean at stamp 126; after the Guarded assembly-route refusal it was dirty at stamp 127 (the reload and
the one `EditRebuild3` after it), with `block` back at its saved state.

## What the fix does

- **#64, the assembly route.** On every way out of the act's verification, the worker compares each part the assembly loads with
  its content before the snippet (`AgentWriteAct.EditAssembly`, `RestoreChangedParts`). A changed part whose state before the
  edit was its saved file (clean before, the file still as preflight recorded it, SolidWorks input still held) is reloaded in place
  with `ReloadOrReplace(readOnly as before, same path, discard, force)` (spike 3, DESIGN §12.8), proven by the same content read
  and an unchanged file, and the assembly is rebuilt once with `EditRebuild3`. Any other changed part is named as not restored,
  with the reason. The failure carries the new registry rule `scope.assembly-edit-loaded-part` (scope, found at act, relaxed path
  SPEC/11 §6.4 on the part's own route). Where the request's waivable set allows scope rules (Ask, Auto), the worker marks it as
  having no relaxed path at this site. The bridge's next step depends on the mode (`SafetyRefusals.AssemblyLoadedPartGuarded`,
  `AssemblyLoadedPartRelaxed`). Decision recorded in SPEC/11 §6.4 item 6.
- **Finding 2, derived documents.** On the live edit route, preflight finds the open documents that depend on the target through
  their immediate dependencies (`LoadedPartEdit.FindDependents`, transitively, nearest first) and plans them as
  `loadedPart.dependents`. The act captures their structure and health like the referencing assemblies', rebuilds a dependent part
  once before the assemblies, and accepts their dirty flag and stamp; the bridge accepts them in `referencingRebuilt` and
  `dirtiedReferencing` only as the plan named them. In Guarded, such a part is refused as `proof.live-target-referenced` in
  preflight. Decision recorded in SPEC/11 §6.4 item 7.

## Limits

- A part the assembly loads that had unsaved changes before the edit is not restored (the `pin` case). Its state before the edit is
  in no copy, and a reload would discard the user's earlier changes as well. The approval already lists such parts as outside the
  assembly copy; the refusal now names the part. Preventing the write itself would need a SolidWorks hook that vetoes in-memory
  edits of another document, which the API does not offer for an out-of-process client (DESIGN §12.8, spike 2).
- The restore path makes a refused assembly edit slower: the Guarded case's act took 45 s against 32 s for the unfixed failure
  (the `pin` case, with no reload, 57 s). The extra time is mostly re-reading every protected part's content after the failure,
  which the restore needs to find every changed part, not only the first.
- After the unfixed runs, a read found `block` at 40 mm and dirty: the failed §6.4 edit had also kept its change (it ended
  `verify_failed` with an unverified copy as its recovery, since the kept assembly-route change had left `block` dirty).
