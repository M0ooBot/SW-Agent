# SPEC/11 S6 follow-ups: the live route gaps, live

The S6 acceptance (`spec11-s6-acceptance.md`, findings 1 and 2) found two product bugs; their review (PR #65) found more. This records
the reproduction on the unfixed build and the fixed behaviour, all through the installed MCP path.

- **Setup**: the installed Debug test instance `s11rf` (`tools/dev-install.ps1 -Instance s11rf -SkipTask`), against disposable
  SolidWorks 2026 SP1.1 (34.1.1) sessions that `spikes/Spike11.Safety 2026 <fixture>` started and held. The bridge ran with
  `--test-commands --test-approve-writes --sw-pid --test-allow`; the mode was set with the Debug `safety-mode` command.
- **Fixtures**:
  - `s4a-export` (`spec11-s4a-acceptance.md`): `holder.SLDASM` loads 8 parts hidden; `derived` is an inserted part of `block`;
    `pin` has unsaved changes (depth 45 mm instead of 40).
  - `s6-gaps`: `block` open in its own window and loaded by `holder` (with `other` and `derived`, an inserted part of `block`)
    and by `holder2`; every document clean.
  - `s6-standalone`: `block` and `derived` each open in their own window, no assembly.
- **Driver**: `tools/s11-route-gaps.py` (`--fixture s4a | gaps | standalone`), over the installed shim. Part state is read by an
  observed read in Auto, with the case's mode put back afterwards. The edits are the ones the S6 agents sent. Through the assembly
  route, the component's model reached by `Component2.GetModelDoc2` is changed: `D1@Boss-Extrude1` and a rebuild, a material, or
  the unit system. Through the part's own route, `ctx.Document` is changed inside `Kit.Batch`.
- **Runs** (2026-12-06):
  - The unfixed reproduction on `spec11/integration` at `5f9f968`: `spec11-s6-route-gaps-reproduction.jsonl`.
  - The Guarded standalone question (review answer 4) on `spec11/integration` at `572faba`, then on the fix:
    `spec11-s6-route-gaps-standalone.jsonl`.
  - The fixed cases after the review on `fix/s11-live-route-gaps` at `08df622`: `spec11-s6-route-gaps-evidence.jsonl` (`s4a-export`)
    and `spec11-s6-route-gaps-visible.jsonl` (`s6-gaps`).

## Reproduction (unfixed, `s4a-export`)

| Case | Mode | Result |
|---|---|---|
| Assembly route changes `block` (#64) | Guarded | `verify_failed`, `unclassified`, "changed the protected document 'block.SLDPRT': dimensions: position 0 value differs by 0.015"; the change stayed (`c_01M96W5F798S6NRF0RC1KPA43D`) |
| Assembly route changes `block` again | Auto | `preflight_failed`, `unclassified`: "The live assembly update stamp changed during checkpoint capture (126 to 127)", after the change the case before kept (`c_01M96W6J2M1XEW7HNWS9B58MCK`) |
| §6.4 edit of `block`, `derived` inserts it | Auto | `verify_failed`: "A pre-existing SolidWorks document changed during the negotiated write" (`c_01M96W72KQ08WJHH2Y5ZH1HW5P`); the edit stayed too |

## Fixed (`08df622`)

| Case | Fixture | Mode | Result |
|---|---|---|---|
| The part's own live edit of `block` (loaded hidden) | s4a | Guarded | `preflight_failed`, `scope.live-target-hidden`, overridable, as before (`c_01M9725RJR9ZRN2RP8ZQZ37DQP`) |
| Assembly route changes `block` | s4a | Guarded | `verify_failed`, `scope.assembly-edit-loaded-part`, `overridable: true`; "Restored: 'block.SLDPRT' … also after the assembly rebuild. The assembly was rebuilt once; it now has unsaved changes it did not have before the edit." `block` read back at 30 mm, clean (`c_01M9725RV0ZDERBD1QMM3Q9495`) |
| Assembly route changes `block` | s4a | Auto | `verify_failed`, same rule, `overridable: false`, `reason: "no-relaxed-path"`, next step names the part's own live edit; `block` restored (`c_01M97278Q77QDKDWQM0V5SHGPS`) |
| §6.4 edit of `block` to 40 mm | s4a | Auto | `ok`; `derived.SLDPRT`, `holder.SLDASM` rebuilt in that order and dirtied; health preserved (`c_01M9728EHG4RX1NPF2PFCRKD4B`) |
| Assembly route sets `twin`'s material (review finding 1) | s4a | Guarded | `verify_failed`, same rule; the material node changed the feature inventory; "Restored: 'twin.SLDPRT'"; `twin` back to no material, clean (`c_01M9728WSWBJSW9Q4VJJTMMEBE`) |
| Assembly route changes `pin`, dirty before (review question 3) | s4a | Guarded | `verify_failed`, same rule; "Not restored, still holding the change: 'pin.SLDPRT' (… its state before the edit is in the live copy '…')": the copy was saved before the snippet ran (`c_01M9729T4SDA1D3BGG6F3X05RK`) |
| Assembly route changes `block`, open in its own window, also loaded by `holder2` (review finding 9) | gaps | Guarded | `verify_failed`, same rule; restored with no dialog; "Also loaded by 'holder2.SLDASM', which may need a rebuild"; `block` 30 mm, clean (`c_01M971APZT9DPCQMJRY21VFD9W`) |
| Assembly route changes `other`'s unit system (review finding 1) | gaps | Guarded | `ok`: the unit system leaves the save flag clear and the content read the same, so nothing detects it. Because the snippet can reach component documents, every clean loaded part was reloaded from its saved file after it (`reloadedComponents`: `block`, `other`, `derived`; a warning says so); `other`'s unit system read back as before (`c_01M971BRHMJANSXHESAS6MB2FC`) |
| §6.4 edit of `block` with two holders and `derived` | gaps | Auto | `ok`; `derived`, `holder`, `holder2` rebuilt in dependency order and dirtied (`c_01M971CSSBW5SGNBNRVSVMHTFJ`) |

The Guarded standalone question: a Guarded live edit of a visible `block` with only `derived` open in its own window, no assembly.

| Build | Result |
|---|---|
| `spec11/integration` `572faba` | `ok` (`c_01M96ZYEKXV046T1MNPDGF1FZH`); `derived` stayed clean at stamp 104, not rebuilt, so it showed the old geometry |
| fix | `ok`, no waiver (`c_01M9702PFC6SQADN8PQXNX7J87`); `derived` rebuilt once and listed in `referencingRebuilt` and `dirtiedReferencing` |

Guarded therefore does not refuse a part that only derived documents depend on (SPEC/11 §6.4 item 7).

## What the fix does

- **#64, the assembly route** (SPEC/11 §6.4 item 6). On every way out of the act's verification, each part the assembly loads is
  checked against its content before the snippet and its save flag. A part that was clean and now has unsaved changes counts as
  changed, and a part that cannot be read is named as not checked. A changed part whose state before the edit was its saved file is
  reloaded in place (`ReloadOrReplace`, a `protectedPartRestoring` event before each), proven by the same read, the assembly is
  rebuilt once, and the restored parts are read again after that rebuild.
  - **Copies.** When the snippet names a call that reaches another document (`ComponentDocumentAccess`: `GetModelDoc2`,
    `GetDocuments`, `GetOpenDocumentByName`, `ActivateDoc*`, `OpenDoc*`…), preflight plans a live copy of every loaded part with
    unsaved changes, and the act saves the copies before the snippet runs; a failed copy stops the change with the rule.
  - **Reload after the snippet.** With such a snippet, the act also reloads every clean loaded part from its saved file after the
    snippet, on success too, then rebuilds the assembly once and checks it still matches what was verified. This discards changes no
    check sees, such as the unit system.
  - **Classification.** The failure is an `AssemblyVerificationException` (`verify_failed`) carrying `scope.assembly-edit-loaded-part`.
    A control failure (cancelled, interrupted, input released, SolidWorks lost) keeps its own classification.
  - **Modes.** In Ask and Auto, or when a changed part is open read-only (so the part's own route refuses it too), the refusal has
    no relaxed path at this site.
- **Finding 2, derived documents** (SPEC/11 §6.4 item 7). Preflight reads every open part's and assembly's immediate dependencies in
  one pass (`LoadedPartEdit.ReadDependencies`). It finds the documents that depend on the part or on a referencing assembly,
  transitively, and plans them with a dependency order for the rebuild (`rebuildOrder`, Kahn's algorithm, a reference cycle broken
  in plan order). The act rebuilds them in that order, compares their structure and health, and lists them. The bridge accepts only
  the planned documents, in the planned order.

## Limits

- A loaded part that had unsaved changes before the edit cannot be put back in place: its state before the edit is only in the live
  copy, and only when the snippet names a call the scan sees. A change to such a part that neither the content read nor the save
  flag shows (it is already dirty) is not detected; its copy is the recovery.
- A change made through reflection, which the syntax scan does not see, to something no check covers (a document setting of a clean
  part) is not discarded: with no call in the scan, the clean parts are not reloaded.
- The restore and the reload after the snippet slow a refused assembly edit (the Guarded `block` case's act took 42 s against 32 s
  unfixed) and an accepted one whose snippet can reach component documents (the unit-system case: 31 s with three reloads and a rebuild).
- The restore and the reload leave a previously clean assembly with unsaved changes after its one rebuild (`holder` 126 to 127);
  the refusal says so.
- A dependent sub-assembly is rebuilt with `EditRebuild3` like a dependent part; this run had none (the fixture's derived part is a part).
