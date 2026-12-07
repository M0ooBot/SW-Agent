# SPEC/11 S6 follow-ups: the live route gaps, live

The S6 acceptance (`spec11-s6-acceptance.md`, findings 1 and 2) found two product bugs; their review (PR #65) found more. This records
the reproduction on the unfixed build and the fixed behaviour, all through the installed MCP path.

- **Setup**: the installed Debug test instance `s11rf` (`tools/dev-install.ps1 -Instance s11rf -SkipTask`), against disposable
  SolidWorks 2026 SP1.1 (34.1.1) sessions that `spikes/Spike11.Safety 2026 <fixture>` started and held. The bridge ran with
  `--test-commands --test-approve-writes --sw-pid --test-allow`; the mode was set with the Debug `safety-mode` command.
- **Fixtures**:
  - `s4a-export` (`spec11-s4a-acceptance.md`): `holder.SLDASM` loads 8 parts hidden; `derived` is an inserted part of `block`;
    `pin` has unsaved changes (depth 45 mm instead of 40).
  - `s6-gaps`: `block` open in its own window and loaded by `holder` (with `other`, `derived`, an inserted part of `block`,
    and `shared`, opened read-only before the assemblies, standing for a part from a shared folder) and by `holder2`; every
    document clean.
  - `s6-standalone`: `block` and `derived` each open in their own window, no assembly.
- **Driver**: `tools/s11-route-gaps.py` (`--fixture s4a | gaps | standalone`), over the installed shim. Part state is read by an
  observed read in Auto, with the case's mode put back afterwards. The edits are the ones the S6 agents sent. Through the assembly
  route, the component's model reached by `Component2.GetModelDoc2` is changed: `D1@Boss-Extrude1` and a rebuild, a material, or
  the unit system (for `shared`, after `SetReadOnlyState(false)` made it writable in place). Through the part's own route, `ctx.Document` is changed inside `Kit.Batch`.
- **Runs** (2026-12-06):
  - The unfixed reproduction on `spec11/integration` at `5f9f968`: `spec11-s6-route-gaps-reproduction.jsonl`.
  - The Guarded standalone question on `spec11/integration` at `572faba` (`spec11-s6-route-gaps-standalone.jsonl`, its first
    run; its second is the first round's fix, superseded).
  - The fixed cases after the third review on `fix/s11-live-route-gaps`: `spec11-s6-route-gaps-evidence.jsonl` (`s4a-export`,
    at `562845d`), `spec11-s6-route-gaps-visible.jsonl` (`s6-gaps`) and `spec11-s6-route-gaps-standalone-fixed.jsonl`
    (`s6-standalone`), both at `de7ecf4`. The one change between the two builds names a part's read-only state as it is after
    the edit, not before (the `shared` case); no `s4a-export` case has such a part.
  - The re-check after the fourth review (`--recheck`: one units restore and the read-only-made-writable case), at `5fb7aee`:
    `spec11-s6-route-gaps-recheck.jsonl`. That build blocks a reload on a save date that does not parse, probes only parts loaded
    writable at preflight, and names a part that is not restored with what it now holds.

## Reproduction (unfixed, `s4a-export`)

| Case | Mode | Result |
|---|---|---|
| Assembly route changes `block` (#64) | Guarded | `verify_failed`, `unclassified`, "changed the protected document 'block.SLDPRT': dimensions: position 0 value differs by 0.015"; the change stayed (`c_01M96W5F798S6NRF0RC1KPA43D`) |
| Assembly route changes `block` again | Auto | `preflight_failed`, `unclassified`: "The live assembly update stamp changed during checkpoint capture (126 to 127)", after the change the case before kept (`c_01M96W6J2M1XEW7HNWS9B58MCK`) |
| §6.4 edit of `block`, `derived` inserts it | Auto | `verify_failed`: "A pre-existing SolidWorks document changed during the negotiated write" (`c_01M96W72KQ08WJHH2Y5ZH1HW5P`); the edit stayed too |

## Fixed (after the third review)

| Case | Fixture | Mode | Result |
|---|---|---|---|
| The part's own live edit of `block` (loaded hidden) | s4a | Guarded | `preflight_failed`, `scope.live-target-hidden`, overridable, as before (`c_01M976WBF7H3WED3NAYYZRT2B9`) |
| Assembly route changes `block` | s4a | Guarded | `verify_failed`, `scope.assembly-edit-loaded-part`, `overridable: true`; "Restored: 'block.SLDPRT' … also after the assembly rebuild. The reload discards the part's undo history and its display state"; `block` read back at 30 mm, clean. Only `block` was reloaded; `pin`, dirty, got a live copy first (the snippet names `GetModelDoc2`) (`c_01M976WBT4RK94QYJC78DX67CZ`) |
| Assembly route changes `block` | s4a | Auto | `verify_failed`, same rule, `overridable: false`, `reason: "no-relaxed-path"`, next step names the part's own live edit; `block` reloaded (`c_01M976XDVD4HKQX30KTSRMPBA5`) |
| §6.4 edit of `block` to 40 mm | s4a | Auto | `ok`; `derived.SLDPRT`, `holder.SLDASM` rebuilt in that order and dirtied; `undoNote` (`c_01M976YP8M49X8XBKFY3J8VXKM`) |
| Assembly route sets `twin`'s material | s4a | Guarded | `verify_failed`, same rule; the material shows in the feature tree read; "Restored: 'twin.SLDPRT'"; `twin` back to no material, clean (`c_01M976Z9RMS13KEZBD25EYQH4V`) |
| Assembly route changes `pin`, dirty before | s4a | Guarded | `verify_failed`, same rule; "Still holding the change: 'pin.SLDPRT' (not reloaded because it had unsaved changes before the edit … its state before the edit is in the live copy '…')" (`c_01M9770MQ27H8EASCWHFA0E4GD`) |
| Assembly route changes `block`, open in its own window, also loaded by `holder2` | gaps | Guarded | `verify_failed`, same rule; restored with no dialog; "Also loaded by 'holder2.SLDASM', which may need a rebuild"; `block` 30 mm, clean (`c_01M977G7B5G40XJRVY0QYE8RZY`) |
| Assembly route changes `other`'s unit system | gaps | Guarded | `verify_failed`, same rule: "changed 'other.SLDPRT' (document settings: unit system 4 to 3)", which leaves the content and the save flag as they were; "Restored: 'other.SLDPRT'"; units read back 4, clean (`c_01M977HSVCXXGAAKF4G86S3B53`) |
| The same unit-system change | gaps | Auto | the same, `overridable: false` (`c_01M977JJXM1MBGSARDN8DN5WP7`) |
| Assembly route sets `other`'s material | gaps | Guarded | `verify_failed`, same rule; restored, no material, clean (`c_01M977K9J13ADZDDR1849Q24BJ`) |
| The same material change | gaps | Auto | the same, `overridable: false` (`c_01M977KYFPZVV6EMZ4K9ZJCR4Q`) |
| Assembly route makes `shared` (loaded read-only) writable and changes its unit system | gaps | Auto | `verify_failed`, same rule; "Still holding the change: 'shared.SLDPRT' (not reloaded because SolidWorks did not hold its saved file against other writers when the edit was planned (a read-only load, or a file share or drive that does not enforce file locks), so the file on disk may differ from the version loaded)"; not reloaded, units still 3 (`c_01M977MJBFRDJV69A8TM6F5342`) |
| Re-check: `other`'s unit system | gaps | Guarded | refused and restored as above; the save date parsed in the user's locale, or the reload would have been blocked (`c_01M979CZWQ1TKJVMJXEP5GAF3F`) |
| Re-check: `shared` made writable, units changed | gaps | Auto | "Not restored: 'shared.SLDPRT' (it still holds the change: not reloaded because SolidWorks did not hold its saved file against other writers when the edit was planned …)"; units still 3 (`c_01M979DMN7P49G767DE95HSSEW`) |
| §6.4 edit of `block` with two holders and `derived` | gaps | Auto | `ok`; `derived`, `holder`, `holder2` rebuilt in dependency order and dirtied (`c_01M977N4RZKEJKCDBN43WPRSKW`) |
| Live edit of visible `block`, only `derived` open (no assembly) | standalone | Guarded | `ok`, no waiver, nothing rebuilt or dirtied; `derived` listed in `staleReferencing` and in a warning, left clean at stamp 104 as on the base branch; no `undoNote` (`c_01M977SFNQXR84AX69JATJP6NY`) |
| The same edit | standalone | Auto | `ok` under `proof.live-target-referenced`; `derived` rebuilt once and dirtied (stamp 106); `undoNote` (`c_01M977ST2MSQKVCCTGJ948XW5K`) |

No run reported `coverageLost` or `protectedFileChanged`: the reloads did not trip the act's oplock observers. The lock probe runs
at preflight because at act it would (Win32 test `A_deny_write_probe_of_a_file_held_writable_meets_a_sharing_violation_and_breaks_the_observers_oplock`).
A live probe of the fixture parts before the runs: a deny-write open of `block.SLDPRT` and `pin.SLDPRT`, loaded writable, met
`0x80070020` (sharing violation); SolidWorks' recorded save time (`SummaryInfo` save date "2026-12-06 9:33:41 PM"; its long form `swSumInfoSaveDate2` read
"December 6, 2026 9:33:41 PM", locale text too, not a number) came about one second before the file's last write (9:33:42.05 PM).
The s4a and first gaps rows quote the wording before the fourth review ("Still holding the change"); the re-check rows show the
current one ("Not restored: … (it still holds the change: …)").

The Guarded standalone question, settled: on `spec11/integration` `572faba` the Guarded edit succeeded and left `derived` clean and
stale (`c_01M96ZYEKXV046T1MNPDGF1FZH`). Guarded keeps that behaviour and now reports the derived part as stale (SPEC/11 §6.4 item 7).

Not run live: a top-down part with in-context references to the assembly (review finding 5). The decision and its tests are in the
Host suite (`ProtectedPartDifference`); building such a part needs an in-context edit in the fixture, which this round left out.

## What the fix does

See SPEC/11 §6.4 items 6 and 7 for the full rules, decisions included. In short:

- **The assembly route** never keeps a change to a protected part (a saved component, or a declared input the assembly holds after
  the edit). A part counts as changed when its content, its unit preferences, a configuration's material or its appearance changed,
  or when it was clean and has unsaved changes, unless it has in-context references to the assembly and the snippet names no way to
  reach a part's document. Only a part with a detected change is reloaded, and only when its saved file is provably the version
  loaded: clean before, loaded writable, loaded writable at preflight with its file refusing a deny-write open there, as preflight
  recorded it, and matching the save time SolidWorks recorded (a save time that does not parse blocks the reload). Otherwise the refusal says it still holds the change because the file on disk may differ. A reloaded
  part is read again after one assembly rebuild, and each reload is marked by a `protectedPartRestoring` event. The failure is
  `verify_failed` with `scope.assembly-edit-loaded-part`; control failures keep their own classification, and the restore pass
  runs once.
  - **Copies.** A syntax scan decides the live copies of the loaded parts with unsaved changes, taken before the checkpoint, and
    withdraws the in-context excuse. A failed copy refuses with `backup.assembly-component-copy`, which has no relaxed path.
- **The loaded-part edit** finds the documents derived from the part in one dependency pass and rebuilds them in dependency order
  under the waiver. Guarded leaves the derived documents of a part no assembly holds as they are (neither rebuilt nor dirtied), and
  reports them as stale.

## Limits

- A loaded part that had unsaved changes before the edit cannot be put back in place; its live copy is the recovery, and there is
  one only when the scan sees a reaching call.
- A change the reads cannot see stays, in every mode, and nothing reports it: document settings other than units, other
  configurations' dimensions and features, per-body materials, per-body or per-face appearances, display states, anything SolidWorks changes without
  marking the part dirty. Nothing is reloaded without a detected change.
- A part whose saved file was not held at preflight (loaded read-only, or on a share or drive that does not enforce share modes),
  or whose save time does not match its file or does not parse (copied or checked out with a new modified time, a NAS clock behind
  the PC, a save over two minutes), is never reloaded, even when its
  file is in fact the version loaded.
- A reload costs the part's undo history and display state, and any unsaved setting that had not marked the part changed; a reloaded
  part that still differs is named as holding the version on disk.
- A refused edit can leave a previously clean assembly with unsaved changes after its one rebuild; the refusal says so.
- A dependent sub-assembly is rebuilt with `EditRebuild3` like a dependent part; no fixture here has one.
