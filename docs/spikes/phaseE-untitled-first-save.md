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

These are Host STA controls. Later public trials below exercised
confirmed first save and restore, destination occupation and title reuse. The local consolidated evidence is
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

## Occupied destination candidate

The opt-in Debug worker adds `EnableFirstSaveOverwriteCandidate=true`
alongside `EnableFirstSaveWriteCandidate=true`. The exact existing
operation accepts `params.overwrite: true` for a closed native part.
Omitting it preserves the vacant-destination contract. The same
ordinary approval identifies the visible source, current destination
and its fingerprint. Each inverse also identifies the retained file
being restored.

The attached inventory and permitted peer sessions must exclude a
loaded destination, an ambiguous title, and any claimed reference.
Existing files must be ordinary single-link, single-stream objects in
the pinned local output directory. The worker opens an independent
native copy and separately retains the exact original file object.
The original destination backup and its escrow are distinct from the
original untitled template/native capture, saved-file escrow, and the
displaced live capture. The worker flushes the expected endpoints and
archive states before each approved action. Both inverses continue
to require the same-worker identity lease.

The opt-in public run seeded a 20 mm and 35 mm sketch part, closed it
cleanly and independently reopened its 19-feature tree. A distinct
11 mm pathless part then tried the normal vacant operation. Change
`c_01M7YWJF3GYD4348ZCHYMD8PAV` refused before confirmation and left
the exact source and occupied destination intact.

- Approved overwrite `c_01M7YWJF8KBD6G2Y26F6A5SRJQ` saved the 11 mm
  part in its existing window after escrowing the 42,965-byte original
  with SHA-256
  `1824DB52ED04A9FEA0598FE1269964CA544A46F9E2CD6B07E695AFBB4B7174D0`.
- Restore untitled `c_01M7YWKF4FT9XQ5QA1M97CWCK0` returned that exact
  NTFS file object to the original path and recovered the dirty 11 mm
  content as pathless `Part65`. A second independent native feature
  tree matched every row of the prior destination.
- Restore saved `c_01M7YWMJPGQH9FJ240Y8M5JME0` re-escrowed that exact
  original object and returned the exact replacement object and
  SHA-256
  `8D41CFD0CE85B49D68EF1745615B0B21E2F5F71FB37364273AA498312D5EB36F`.
  The replacement reopened clean. After normal close an independent
  native reopened tree had 18 features and only the intended sketch.

Open-document inventory returned to zero. The exact local evidence is
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-5f437c744ffe4a6f844fcbae54970c08.json`.
Run the same driver with `--overwrite` and supply the opt-in Debug
application for both app arguments. This measurement used a clean
saved successor.

### Occupied destination interruption before native save

The opt-in driver adds `--interrupt reserved` or `--interrupt takeover`.
Each mode confirmed the exact normal overwrite review. The worker did
not enter `SaveAs3` in either case. These controls used independent
disposable destination objects.

- Reserved change `c_01M7YXDG4WV96FCXCX8C777SKP` interrupted after the
  real publication of the owned reservation. Compensation verified the
  durable intent and original held file, parked the exact reservation,
  and returned the original NTFS object and SHA-256 at the original path.
  An independent feature tree matched all 19 rows. The dirty untitled
  `Part72` remained until the separately confirmed close.
- Takeover change `c_01M7YXJTNBSP8R7XR8052CHH2Y` injected a competing
  native file after the real displacement of the original. The
  competitor had identical bytes and a distinct NTFS identity. The
  worker preserved it at the intended destination, reported the original
  object in private escrow, and left the exact source dirty and untitled
  until its separately confirmed close.

The local traces are
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-b8ffe859737a415994d43a454fc9e15d.json`
and
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-959a7c3d4ed5485b9612dc4cafce4350.json`.
Both controls measured zero final open documents.

### Occupied destination interruption after native action

The same opt-in driver supports `--interrupt after-save` and
`--interrupt after-release`. Each used normal visible approval.

- Change `c_01M7YYHYQB14CDFRFYNMRCHAMX` interrupted just after
  `SaveAs3` completed. The selected path held the same reserved NTFS
  object with new saved bytes, and the clean 11 mm part remained
  visible. The prior occupied object retained its original fingerprint
  in escrow. The old 19-feature tree and new 18-feature tree
  independently reopened. Closing the exact clean fixture left the
  pinned instance empty.
- Change `c_01M7YYQ2MB520Q8NA4Q7TAEG6G` interrupted the inverse after
  closing the exact saved window and moving its file into escrow.
  The selected path was vacant. The worker reported both distinct
  native object identities and exact bytes in their separate escrow
  directories. Both native trees independently reopened and final
  inventory was empty. No untitled successor had been created.

The local traces are
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-2cccc84ee5274f3b82ebbb8c57ac58ca.json`
and
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-14ad975802f74398a37ef5df5be729c5.json`.
These tests verify retained outputs and truthful partial reports.
At that checkpoint ordinary Release advertised the vacant profile.

### Confirmed recovery of an interrupted occupied first save

The opt-in same-worker recovery offers a second ordinary confirmation
only when the interrupted save completed its native callback and can
be independently verified, or when the saved window is gone, the
destination is vacant, and both exact native objects and the rehearsal
files are still retained. The release checkpoint binds the interrupted
approval, the original sealed first-save archive, and the pinned output
directory. Recovery rechecks other owners, uses create-new moves for
both retained objects, and confirms the new visible untitled successor.
If the worker is lost or the evidence no longer matches, the native
archives remain available and the same-worker recovery is refused.

The first run created the correct successor and returned the original
object, but named an escrow instead of the actual destination in the
receipt. A second run paired the corrected worker with a Bridge that
still expected the old receipt field. It rejected the corrected receipt
after verification. The native object locations and visible scope were
independently checked before closing each test-owned window. Both
reports and both sets of archives were retained.

In the paired Windows build, the after-close control interrupted
`c_01M7Z12YDC2J03NPSX5J4TQCFZ` at a vacant destination with zero
documents. The independently reopened escrows contained the old
19-feature and new 18-feature parts. **Recover untitled part**
(`c_01M7Z13RGBHST88BNGW0DZ01ZQ`) returned the original NTFS object to
its initial path and recovered `Part114` as the sole dirty, pathless
window. **Restore saved part** (`c_01M7Z1445PKTC6TFRCKNV33YAG`) returned
the exact 18-feature saved replacement to that path and put the old
object back into its private escrow. The saved successor reopened
independently before the final zero-document inventory. The trace is
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-1fbfda5c75244059a448223e49ca87b6.json`.

The after-save control interrupted `c_01M7Z173P5AVR0HXAK84X5MJW4`
after the successful native callback. Its partial receipt offered
backup recovery after independently verifying the new native file, its
unchanged visible identity, and the exact original object in escrow.
The ordinary **Restore untitled part** confirmation
(`c_01M7Z18AG2B628TVMQQMNN9VXQ`) returned the original file and created
the sole dirty, pathless `Part120`. The following normal **Restore
saved part** confirmation used `c_01M7Z198AF27ED6MVTT77EJHZH`. The
inverse reinstalled the exact new saved object and escrowed the exact
original again. Independent native reopen read 18 features and the
final inventory was empty. The trace is
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-39fd11e08ffa4532b970ffb5a010bfef.json`.

### Ordinary Release occupied destination

The ordinary request still fails if the selected path is occupied
unless it expressly sets `overwrite: true`. The confirmed replacement
is restricted to a closed, standalone, unreferenced destination.
The exact occupied file is checked across SolidWorks sessions and
separately archived before the source part's first save. The confirmed
inverse returns the original physical file to the path and reopens
the verified untitled content. The inverse of that restore exchanges
the same two retained files and reopens the verified saved successor.

An isolated Debug worker authored the exact disposable fixture and
exited before the Release Host attached. The Release request without
`overwrite` (`c_01M7Z43EYEWCNWVKN4YSS27C5N`) refused during preflight.
Normal overwrite (`c_01M7Z43F49RZNK096N1YT95G6E`) saved the exact
11 mm source in its original window. Normal **Restore untitled part**
(`c_01M7Z44ZDBT9YBHEQVHKXD8JXX`) returned the original exact 20/35 mm
native file and created a new dirty pathless successor. The follow-up
**Restore saved part** (`c_01M7Z4670DFAKEA4DBBSR4AX7A`) reinstalled
the exact later NTFS object with its saved contents and escrowed the
original again. The independently reopened output had 18 features
and the final public read found zero open documents.
The trace is
`C:\SwAgentBuild\e2-first-save-overwrite\disposable-output-15c5bb375d8042e68d71ccbf8fc3f622.json`.

The earlier pre-act compensation, third-party takeover protection,
and confirmed post-act recovery controls used a Debug injection point.
The authorities for automatic and confirmed recovery remain bounded
by current evidence and the same worker generation. After worker loss
the retained archive remains available, and the route requires a fresh
operation with independently observable ownership.

## Registered first-save title reuse

On SOLIDWORKS 2026 SP0, the registered Windows Codex client saved a dirty part with two 20 and 35 mm sketches. The original COM identity and viewport handle stayed the same when the part first acquired its path. The fixture then assigned its old title, `Part149-renamed`, to a different dirty untitled part with an 11 mm sketch. Native inspection established the bystander's distinct COM identity, viewport, stamp and content.

The separately confirmed undo withdrew the destination and recovered the 20 and 35 mm sketches in a new dirty untitled `Part153` window. Its inverse republished the exact original saved file identity and SHA-256 and restored the target clean. The dirty bystander retained its reused title, unchanged COM identity, viewport, stamp and sketch content through both operations. The exact bystander close was separately confirmed and archived. The clean saved target was then closed by its bound lease and exact saved-file fingerprint. The final independently queried inventory was empty.

This trial used one opted-in Debug worker and the standard confirmation flow. Run `tools/e2-first-save-title-collision.py` against a worker built with the hold-off, created-part and first-save candidate flags, an exact disposable generation and its registered Windows Codex profile. Evidence is in `C:/SwAgentBuild/e2-loaded-ordinary-release/first-save-title-collision-02.json`.
