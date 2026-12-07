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
  - The Guarded standalone question on `spec11/integration` at `572faba` (`spec11-s6-route-gaps-standalone.jsonl`, its first
    run; its second is the first round's fix, superseded).
  - The fixed cases after the second review on `fix/s11-live-route-gaps` at `c82f4fa`: `spec11-s6-route-gaps-evidence.jsonl`
    (`s4a-export`), `spec11-s6-route-gaps-visible.jsonl` (`s6-gaps`) and `spec11-s6-route-gaps-standalone-fixed.jsonl`
    (`s6-standalone`).

## Reproduction (unfixed, `s4a-export`)

| Case | Mode | Result |
|---|---|---|
| Assembly route changes `block` (#64) | Guarded | `verify_failed`, `unclassified`, "changed the protected document 'block.SLDPRT': dimensions: position 0 value differs by 0.015"; the change stayed (`c_01M96W5F798S6NRF0RC1KPA43D`) |
| Assembly route changes `block` again | Auto | `preflight_failed`, `unclassified`: "The live assembly update stamp changed during checkpoint capture (126 to 127)", after the change the case before kept (`c_01M96W6J2M1XEW7HNWS9B58MCK`) |
| §6.4 edit of `block`, `derived` inserts it | Auto | `verify_failed`: "A pre-existing SolidWorks document changed during the negotiated write" (`c_01M96W72KQ08WJHH2Y5ZH1HW5P`); the edit stayed too |

## Fixed (`c82f4fa`, after the second review)

| Case | Fixture | Mode | Result |
|---|---|---|---|
| The part's own live edit of `block` (loaded hidden) | s4a | Guarded | `preflight_failed`, `scope.live-target-hidden`, overridable, as before (`c_01M973SPY2AFCHQQBV1SQGKCX0`) |
| Assembly route changes `block` | s4a | Guarded | `verify_failed`, `scope.assembly-edit-loaded-part`, `overridable: true`; "Restored: 'block.SLDPRT' … also after the assembly rebuild"; `block` read back at 30 mm, clean. The other clean, writable-loaded parts were reloaded too (the snippet names `GetModelDoc2`), and `pin`, dirty, got a live copy first (`c_01M973SQAD8YG2VSXN99VV1AR6`) |
| Assembly route changes `block` | s4a | Auto | `verify_failed`, same rule, `overridable: false`, `reason: "no-relaxed-path"`, next step names the part's own live edit; only `block`, the part with a detected change, reloaded (`c_01M973V4TX975WC20RT6XPYCB2`) |
| §6.4 edit of `block` to 40 mm | s4a | Auto | `ok`; `derived.SLDPRT`, `holder.SLDASM` rebuilt in that order and dirtied; `undoNote` (`c_01M973W680JYT8TW0E6B1S7T7A`) |
| Assembly route sets `twin`'s material (finding 1) | s4a | Guarded | `verify_failed`, same rule; "Restored: 'twin.SLDPRT'"; `twin` back to no material, clean (`c_01M973WM6QN261ATF3F050T013`) |
| Assembly route changes `pin`, dirty before | s4a | Guarded | `verify_failed`, same rule; "Not restored, still holding the change: 'pin.SLDPRT' (… its state before the edit is in the live copy '…')" (`c_01M973Y054JG4CA9Q6HH41HH9N`) |
| Assembly route changes `block`, open in its own window, also loaded by `holder2` | gaps | Guarded | `verify_failed`, same rule; restored with no dialog; "Also loaded by 'holder2.SLDASM', which may need a rebuild"; `block` 30 mm, clean (`c_01M9742KRG12587MK2MKPZ5W5T`) |
| Assembly route changes `other`'s unit system | gaps | Guarded | `ok`: no check sees it; the clean, writable-loaded parts were reloaded after the snippet (`reloadedComponents`), and `other`'s unit system read back as before (`c_01M9743GY5BHGGF0HTVM7CPQB6`) |
| The same unit-system change | gaps | Auto | `ok`, nothing reloaded: Ask and Auto reload only parts with a detected change, so the change stays (the owner's decision) (`c_01M9744DHNWG7PX1H81G0BA1CT`) |
| §6.4 edit of `block` with two holders and `derived` | gaps | Auto | `ok`; `derived`, `holder`, `holder2` rebuilt in dependency order and dirtied (`c_01M9745056319RX69QAFQ95KA9`) |
| Live edit of visible `block`, only `derived` open (no assembly) | standalone | Guarded | `ok`, no waiver, nothing rebuilt; `derived` listed in `staleReferencing`, left clean at stamp 104 as on the base branch; `undoNote` names it (`c_01M973KW7XW7XBK2JDEWNGHY6C`) |
| The same edit | standalone | Auto | `ok` under `proof.live-target-referenced`; `derived` rebuilt once and dirtied (stamp 106) (`c_01M973MDVRWYWA5ZNVZV52VCCN`) |

The Guarded standalone question, settled: on `spec11/integration` `572faba` the Guarded edit succeeded and left `derived` clean and
stale (`c_01M96ZYEKXV046T1MNPDGF1FZH`). Guarded keeps that behaviour and now reports the derived part as stale (SPEC/11 §6.4 item 7).

Not run live: a top-down part with in-context references to the assembly (review finding 5). The decision and its tests are in the
Host suite (`ProtectedPartDifference`); building such a part needs an in-context edit in the fixture, which this round left out.

## What the fix does

See SPEC/11 §6.4 items 6 and 7 for the full rules, decisions included. In short:

- **The assembly route** never keeps a change to a protected part (a saved component, or a declared input the user had open). A part
  counts as changed when its content changed, or when it was clean and has unsaved changes, unless it has in-context references to
  the assembly. A part is reloaded from its saved file only when that file is provably the version loaded: clean before, loaded
  writable (spike 3: such a file refuses writes by other processes) and as preflight recorded it. It is read again after one
  assembly rebuild, and each reload is marked by a `protectedPartRestoring` event. The failure is `verify_failed` with
  `scope.assembly-edit-loaded-part`; control failures keep their own classification, and the restore pass runs once.
  - **Copies.** A broad syntax scan decides the live copies of the loaded parts with unsaved changes, taken before the checkpoint.
    A failed copy refuses with `backup.assembly-component-copy`, which has no relaxed path in any mode.
  - **Guarded's reload.** In Guarded, a narrow scan also decides the reload of every clean part after the snippet.
- **The loaded-part edit** finds the documents derived from the part in one dependency pass and rebuilds them in dependency order
  under the waiver. Guarded leaves the derived documents of a part no assembly holds as they are, and reports them as stale.

## Limits

- A loaded part that had unsaved changes before the edit cannot be put back in place; its live copy is the recovery, and there is
  one only when the broad scan sees a reaching call.
- In Ask and Auto, a change no check sees (a document setting such as the unit system) stays: only parts with a detected change are
  reloaded. In Guarded, it stays when the snippet reaches the part without a call the narrow scan sees (reflection), or when the part
  is loaded read-only (reported as not checked).
- The reload costs the parts' undo history and selections and about two content reads per part. The Guarded `block` refusal's act,
  with 7 clean parts reloaded, took about 42 s, against 32 s unfixed.
- A refused edit leaves a previously clean assembly with unsaved changes after its one rebuild; the refusal says so.
- A dependent sub-assembly is rebuilt with `EditRebuild3` like a dependent part; no fixture here has one.
