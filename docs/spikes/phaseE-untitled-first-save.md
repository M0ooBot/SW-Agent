# Phase E untitled part first save

SPEC/05 §6 requires a confirmed transition from an exact untitled live
part to its declared native path. A confirmed inverse must recover the
original untitled content and prior destination, and another inverse
must recover the saved path and any later live edits. The earliest
control reproduced a public preflight refusal before the actor was enabled.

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

## Public Debug candidate

Build in Debug with `EnableFirstSaveWriteCandidate=true` in addition to
the two fixture flags above. The public admission accepts the exact
reviewed operation:

```csharp
Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));
```

Use `writes-new-files`, one `doc:<title>` target, an existing output
directory and `params.fileName` set to a single native part filename.
The approval displays the exact code, old title and new path. The
worker stages the reservation away from the user path, publishes it
with an atomic no-replace rename, then pins that exact file through
`SaveAs3`. The forward call keeps the existing window and COM identity.
Each confirmed inverse explicitly describes closing the current window
and opening a different one. The first inverse moves the exact saved
file to a sealed backup and recreates the original untitled model. The
second inverse restores the original file object and a rehearsed later
live edit. A saved-file takeover or a change to the recovered untitled
model before the second inverse refuses. Losing the worker lease
preserves the windows and retained archive for inspection.

The rehearsal currently accepts either a clean saved part or one later
unconstrained ordinary 3D line sketch. It refuses when the replayed
model does not match the displaced live sample. Parts with bodies,
loaded parents, embedded or externally referenced documents and
existing output files are outside this candidate. A first-save
interruption retains its private archive and does not authorize an
automatic destructive recovery. The saved-path reopen is bracketed by
exact file verification, with continuous observation before any replay.

In the pinned tray runner, create a disposable target with
`create_public_part()` and `created_part_fixture(receipt, "edit")`.
Use `first_save_part(title, output_folder, unique_native_file_name)`
and confirm **First save part**. Independently sample the saved receipt
with `first_save_public_fixture(saved)`. Add the controlled later 41 mm
line with `first_save_public_fixture(saved, "edit")`. Confirm the public
inverse for the save change as **Restore untitled part**, then the public
inverse of that change as **Restore saved part**. Compare the receipt
identities, independent samples, output state and bystander inventory.
The attended trial used SOLIDWORKS 2026 SP0, PID `101600`, start ticks
`639308359103622090`. The user approved each of the three visible
confirmations. The public first save of `Part12-renamed`
(`c_01M7YHQ55MP874HMBJ2T9ZG2MM`) kept the original window and exact
20 mm and 35 mm sketches, assigned the selected path and cleared the
dirty flag. Adding the controlled 41 mm line set the dirty flag and
preserved the saved file identity and SHA-256.

The first inverse (`c_01M7YHRQPSS28PGPVYCSSGWHMP`) verified the vacant
destination and recovered exact original sketch content in the dirty,
pathless `Part15` window. The second inverse
(`c_01M7YHTG1VY5HYHKDN3B4YXW0Q`) restored the original NTFS file
identity and SHA-256 `7500BA47A699316A84E9F626B7115C23E770D5187FA441CAB366E166EFBBCCB9`
and recreated the separate dirty live state with its 41 mm sketch. The
independent Host read matched the entire measured live content hash and
disk fingerprint from before the first inverse. The pre-existing
bystander retained its dirty 22 mm live part, update stamp, and exact
25 mm saved file fingerprint through all three steps. After the archive
seal and active successor were checked again, the user closed the
disposable successor without saving. An independent Host read verified
that the bystander was the sole remaining window. The attended run did
not introduce a competing file or a competing input event.

The combined receipt and independent samples are in
`C:\SwAgentBuild\e2-public-first-save-candidate\attended-public.json`.

At commit `aa6e494`, both the Windows Release build and the Debug build
with all three E2 switches enabled finished with zero warnings and errors.
Across the six Windows test modules, 2,822 tests passed, 26 were skipped
and none failed. Logs are in `C:\SwAgentBuild\e2-first-save-suite-aa6e494`.

## Ordinary Release, vacant destination

SOLIDWORKS 2026 SP0 uses the same reviewed operation in an ordinary
Release worker. It admits one active, visible, writable, uniquely named
untitled standalone part, an existing pinned local output directory,
and a vacant native destination. The source must be fully rebuilt and
pass the sketch-only content checks. It also must have no annotations,
attachments, embedded objects, design table, or external references.
First save reserves an exact new file with a no-replace move. A file
already at the destination is refused. Both inverses require the
exact same-worker lease and their preceding sealed backup. After a
worker restart, retained artifacts remain available, but the actor
cannot establish the exact original live authority again.

The fixture builder created and renamed one disposable part with
unconstrained 20 mm and 35 mm sketches, then exited. The normal Release
Host, loaded by an isolated process transport that pinned PID `101600`
and start ticks `639308359103622090`, confirmed the ordinary visible
**First save part**, **Restore untitled part**, and **Restore saved part**
actions. The Release Host binary rejected the Debug command line when
invoked directly. The transport did not implement any approval action.

- First save `c_01M7YVEYCYEQQA0TJ3N6DM7V1X` kept the COM window, cleared
  the dirty flag, and independently reopened the reserved file with the
  original measured sketch content.
- Restore untitled `c_01M7YVGAKZ9SF354AVNF16GQCC` made the destination
  vacant, escrowed the exact file and reopened the source content as
  dirty, pathless `Part55`.
- Restore saved `c_01M7YVHGHYPC8KXBQ1P8SJP95G` returned that exact
  NTFS file identity, length 42,604 and SHA-256
  `5152479790534B82C998AA89916A47C68931C6AFB4A5997CC375CDE36B2276AE`.
  The saved successor was clean with the same measured content.

All three receipt seals were independently checked. Normal close left
zero open documents and no live profile transport. The Release run
tested the clean saved successor. The separate Debug run above verified
the supported later 41 mm sketch and dirty bystander. These runs do not
establish occupied-destination restoration or release of input during
the native call. The worker checks source, destination and bystanders
before mutating and after closing. In the event of a detected competing
change it reports actual observations and keeps the private archives.

Replay the isolated profile with
`tools/e2-release-vacant-first-save.py`. The exact local evidence is
`C:\SwAgentBuild\e2-vacant-first-save-release\disposable-output-3054506334b14bed8c72a1c1fbe6ea4e.json`.
