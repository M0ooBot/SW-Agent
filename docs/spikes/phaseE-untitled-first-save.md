# Phase E untitled part first save

SPEC/05 §6 requires a confirmed transition from an exact untitled live
part to its declared native path. A confirmed inverse must recover the
original untitled content and prior destination, and another inverse
must recover the saved path and any later live edits. The current public
first-save route still refuses at preflight.

## Compare reserved and vacant native saves

Build the [pinned Debug runner](06-input-holdoff.md#reproduce-the-probe)
with `EnableHoldOffProbe=true` and
`EnableCreatedPartWriteCandidate=true`. Use a disposable SOLIDWORKS
2026 SP0 generation. Start with an empty inventory or use the documented
[dirty bystander variant](phaseE-created-part.md#public-disposable-round-trip).

Create a fresh test part with `create_public_part()`. Call
`first_save_gate_refusal(receipt, output_folder)` with an existing
disposable output folder to reproduce the installed-tool refusal.
In the same runner, call `first_save_probe(receipt, "reserved")`.
Repeat with a fresh receipt and `"vacant"` for the comparison. The probe
creates a new private folder for each run and accepts only the new
receipt's exact COM model.

The reserved case creates a private native reservation and holds its NTFS
identity against rename and deletion while allowing in-place writes.
The worker records the unsaved standalone sketch and takes a separate
native backup before `SaveAs3`. A pass requires successful save, the
same COM object at the intended saved path, the same sketch content,
a clear save flag and unchanged sampled bystander state. The reservation
must retain its physical identity with changed content. The vacant case
compares the native call with no reservation. Both cases keep the source
or resulting window open for verification.

The probe does not enable public first save. Its current scope is the
forward identity transition and a separate inverse fixture. After a
successful vacant save, call `first_save_probe(receipt, "roundTrip")`
in the same runner. That control adds a later dirty 41 mm sketch,
independently reopens both archives, moves the exact saved file to
private escrow, and checks the original recovered untitled content.
It moves the exact file back without replacement, independently opens
the saved model and reapplies the known later sketch under continuous
post-open file observation. This is a fixture replay of one known edit.
Destination recovery and undo of restore still require live measurements.
Saving directly to a vacant
public pathname would need protection against a file appearing after
preflight. Any staged publication followed by opening a successor window
has different visible identity semantics and needs explicit approval and
its own acceptance evidence.

The non-CAD NTFS control used the production in-place pin on a disposable
ordinary file. A writer changed one byte and preserved the exact file
identity. An overwrite by rename was denied while the pin was held and
succeeded after release. This tests the filesystem reservation behavior.
Whether SOLIDWORKS can save into it needs the separate CAD probe.

## SOLIDWORKS 2026 SP0 result

The installed tool in disposable PID 101600 refused first save with
change `c_01M7YFZSVJZ7YQCS2P45YZV9QY`. The first reserved control
reached a clean saved window but failed its initial post-save verification
because an exclusive backup read conflicted with the model's open writer.
An independently verified scoped close preserved that clean private file
and the pre-existing 22 mm dirty bystander.

The second reserved control used a shared fingerprint read and matched it
to the exact file in the pinned directory. `SaveAs3` returned zero errors
and warnings. `Part8` acquired the approved private path while retaining
the same COM identity, update stamp and sketch state. Its save flag
cleared. The reserved native file kept the same NTFS identity and changed
from SHA-256 `6B67D47CC1A086849BCB71138FD9343876CD087A31DCB4AE207BCE521F22E881`
to `A30343E2CC778B6F7498EF360C59D6EEEE34680DF2205E1F8C49E5D998CB12EEC`.

A fresh vacant-path control also preserved the original COM identity.
After the later 41 mm sketch was added, the inverse moved the saved file
to private escrow and opened the original 27 mm live content as dirty
untitled `Part11`. A second inverse republished the same NTFS identity and
the same SHA-256
`7BF62B3481F1162FD7422BD5E7EE3167AB50FB3BBE05245F53B7FF34288C38D77`
before opening a distinct saved-path successor. The known 41 mm sketch
reappeared only in memory with the original dirty state and sketch
hash. The observer remained continuous after the deliberate writable
open. Both other windows matched their sampled bystander state.

Approved cleanup independently reopened each retained native capture
before closing the clean reservation control and the dirty redo
fixture. The original dirty 22 mm bystander remained the only open
document and its full read-only sample matched the baseline. On a
failed control, leave unresolved documents available and inspect the
reported private directory and its `saved-escrow` child before changing
anything.

These are Host STA controls. The public first-save route still needs
confirmed transaction tests, including occupation of the destination
between approval and act, title reuse, and refusal of later edits beyond
the verified replay profile. The local consolidated evidence is
`C:\SwAgentBuild\e2-first-save-proof-v2\forward-and-roundtrip.json`.
