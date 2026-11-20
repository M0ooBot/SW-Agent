# Phase E specification review

An independent Astra reviewer read the coordinator's [Phase E specification](../../SPEC/05-phaseE-writes-and-clients.md), the [design overview](../DESIGN.md), existing tool interfaces and recorded SolidWorks experiments. The reviewer requested revisions, checked the revised contracts and approved the final text. All five findings closed at specification level on 2026-11-20.

| Finding | Resolution and required evidence |
|---|---|
| Closing a non-target parent with a clear save flag can discard a live edit. | §7 covers every parent a restore or its compensation might close or reload. A preserving route must retain independently measured disk and live states. A destructive route refuses before the first release. |
| Undoing a live restore could reproduce the file while losing the prior live edit. | §7 requires a full round trip. The fixture ends with the original 25 mm disk state and the pre-restore 22 mm edit in the user's window. Test this on a loaded dependency too. |
| Independent Sim capture and solve tests could pass while the handoff between them was broken. | §9 runs a Sim-owned job on the exact captured assembly while the user reads and edits the original. Track the capture and job IDs and verify both resulting states. |
| First save of an untitled document changes its identity and can change its dirty state. | §6 and DESIGN §§12.3–12.4 require confirmation, a live backup, verification of the new identity and saved state, and an installed-client undo/redo round trip. Include a title collision and intervening edits. |
| The overview promised unconditional crash restoration and used similar labels for two different tray actions. | DESIGN §19 and SPEC/05 §4 distinguish verified restore from preserved conflicts. **Release input** returns input to the user while the job continues. **Stop now** interrupts the job. |

The review covered documents and recorded evidence. The closed-part observer, live restore routes, input hold-off, hidden studies and face mapping each have Windows acceptance cases in the spec.
