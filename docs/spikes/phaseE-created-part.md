# Phase E visible untitled part creation

On 2026-11-21, the public `sw_run_snippet` call with
`effects: "edits-open-document"` and `newDocument: "part"` returned
`preflight_failed` on a pinned SOLIDWORKS 2026 SP0 worker. Change
`c_01M7Y93DDHRR8HT46A98R9JJH1` named the missing verified route for closing
only the created document on restore. Independent queries returned zero open
documents before and after the request.

The first opt-in STA run created a visible untitled part and a separate dirty
untitled decoy from the configured default part template. It renamed the
created part and stopped when the second sketch did not match its expected
geometry. The stage precedes native capture and restore. An independent
query found the two probe windows still open and dirty. The first runner
had exited and released its document identities, so it left both windows
available.

Two fresh process generations registered their SOLIDWORKS PID monikers and
reported revision 34.0.0. They remained in startup while a journal-file
warning awaited acknowledgement. The warning said that Auto Recover
would be unavailable and another SOLIDWORKS session might be running.
The second process's exact dialog was brought to the foreground while
the original probe part and decoy stayed open.

## Standalone recovery control

With the operator's approval, the Host discarded the two original fixture
windows after verifying their specific process generation, live COM identity,
unique title and empty path. An independent inventory query found zero
documents. The control then ran twice on that same SOLIDWORKS 2026 SP0
generation (PID 80760).

The first retry independently reopened the renamed dirty part's native capture.
Saving directly from the untitled source as a template with
`SaveAs3(Copy | Silent)` changed its title to `recover.prtdot`. The probe stopped
before the restore close. Same-worker scoped cleanup verified the retained
fixtures' identities and state and returned to an empty inventory.

The second retry converted a separate read-only native reopen to a part
template. That conversion preserved the native capture's file fingerprint
and the source part's untitled state. A separate open of the native capture
read both 3D sketches at 20 and 35 mm and found no references. The worker
also rehearsed opening the template as a new untitled part before the
restore close.

SOLIDWORKS accepted the request to use the decoy's name, `Part15`, and
assigned `Part151`. This trial exercised name collision through automatic
suffixing. It did not produce two simultaneous identical titles. The
successful rename to `Part16-renamed` retained the same COM identity as
`Part16`. The close removed that identity while the dirty decoy's
observable state remained unchanged. A later part took the exact retired
title and was refused under the retired COM identity.

Recovery using the rehearsed template produced `Part19`, a new visible
part with an empty path and a distinct COM identity. Both sketch lengths
matched, the save flag was set, and the decoy state still matched. The
final independent document inventory was empty. Evidence for the failed
and passing runs is in `C:\SwAgentBuild\e2-created-part-proof\retry-03.txt`
and `retry-04.txt` in the same directory. Use the restore and recovery
observations only for this standalone fixture. Concurrent window
changes, recovery after worker loss and the confirmed public restore
remain unverified.

## Reproduce the disposable fixture trial

Use the [opt-in Debug build and pinned runner](06-input-holdoff.md#reproduce-the-probe)
on a separate disposable and initially empty SOLIDWORKS 2026 generation.
Call `created_part_control()` and inspect its measured result. No prepared
dimension fixture is needed. The control requests two named 3D sketches
on the created model, exercises duplicate-title handling and a rename, and
takes a private native copy of the renamed dirty part. It independently
reopens the copy and checks the reference list and sketch lengths. It
builds a private template from a separate native reopen and rehearses
recovery before closing the captured source. A same-title replacement
tests rejection of the retired identity. The final recovery creates a
visible untitled model from the template and checks its geometry and
dirty flag.

The lease binds the live COM identity and SolidWorks process generation.
The worker requires an exact inventory of its visible fixtures before
resolving the current title for any close. It explicitly refuses title
ambiguity and verifies the inventory after closing a fixture. On a
retained failure, the runner may return a cleanup token. In the same runner
and with approval to discard those disposable fixtures, call
`created_part_control(cleanup_token=token)`. Cleanup checks the same
generation, identities, titles, paths, update stamps and save flags before
closing. If any fixture differs, it keeps the windows available.

## Public Debug candidate

An isolated Windows Debug worker built with
`-p:EnableCreatedPartWriteCandidate=true` admits the following exact
reviewed body through `sw_run_snippet` with `newDocument: "part"`,
`effects: "edits-open-document"`, and no targets or parameters.

```csharp
ctx.SetResult(ctx.Document is not null);
```

Preflight binds the default part template's path and independent file
fingerprint. Act creates the visible untitled model and passes that exact
document to the compiled snippet. The verified receipt holds a lease
from the same worker and SolidWorks generation. A later confirmed backup
undo resolves the lease even after a title change. The worker requires a
unique fresh close title and an active input hold, independently reopens
the native copy, converts only that private reopen to a template and
rehearses its recovery. It compares the recorded bystander identities,
titles, update stamps and save flags across the operation. A second
confirmed undo consumes the sealed recovery receipt once and verifies the
recovered content in a new visible untitled part with a new lease.

The candidate covers a standalone sketch-only part with one `Default`
configuration, the original non-sketch feature structure, and supported
unconstrained sketch geometry. Bodies, suppressed features, external
references, sketch relations, dimensions, equations, blocks and text
refuse before a source close. This scope does not establish preservation
of arbitrary model metadata or proof against a concurrent external COM
client. Genuine simultaneous duplicate titles and interruption between
acting and receipt still need live acceptance. If the worker generation is lost or an identity
cannot be resolved, the candidate leaves current windows available. A
retained archive can be inspected independently.

The Release worker and ordinary Debug worker do not advertise the
candidate. Assembly or drawing creation and first save of untitled parts
are outside this slice.

### Attended public result

On 2026-11-21 the pinned SOLIDWORKS 2026 SP0 worker for PID 101600
created two visible untitled parts while a pre-existing dirty saved part
was open. Public change `c_01M7YF3TTYWQR58C5F8DXPCVVR` created `Part2`.
The verified test action added a 20 mm free 3D sketch, renamed the same
leased window to `Part2-renamed`, then added a 35 mm sketch.

The operator clicked **Close part** for
`c_01M7YF49HKV1P0WDQ4ZNQ183QX`. The Host independently reopened the
native capture, rehearsed its template and closed only the renamed
target. The retained manifest SHA-256 is
`5BBB2308FE0B0E55A4CE71EE54CDC6285DC398E8B71984D07CDB8F3C199E20E78`.
An independent inventory contained only the two bystanders. The
operator then clicked **Recover part** for
`c_01M7YF5JCWCS3K029G9Q0ETZQW`. It opened a new visible untitled `Part4`
with a distinct lease. A separate sample verified the same 20 and 35 mm
lengths, matching sketch state hash and set save flag.

The untitled decoy remained an 11 mm dirty part. Independent samples of
the pre-existing visible part matched throughout both acts at 22 mm,
`Default`, update stamp 148 and set save flag. Its disk identity and
SHA-256 matched its preflight sample. Confirmed cleanup closed only the
test-owned `Part4` and `Part1`. The final independent inventory contained
the one original saved-path bystander, still dirty at 22 mm.
The consolidated trace is
`C:\SwAgentBuild\e2-created-part-write-candidate\attended-public.json`.
The durable receipts and Host logs are under
`C:\Users\M0obo\AppData\Local\SwAgentData-e2holdoffb40f71a8438a`.

### Public disposable round trip

Build the [pinned Debug runner](06-input-holdoff.md#reproduce-the-probe)
with both `EnableHoldOffProbe=true` and
`EnableCreatedPartWriteCandidate=true`. Start it with `--tray` on an
empty disposable SOLIDWORKS 2026 SP0 generation and run:

```python
decoy = create_public_part()
decoy_before = created_part_fixture(decoy, "decoy")
part = create_public_part()
before_close = created_part_fixture(part, "edit")
closed = tool("sw_undo_change", changeId=part["changeId"])
decoy_after_close = created_part_fixture(decoy)
recovered = tool("sw_undo_change", changeId=closed["changeId"])
after_recovery = created_part_fixture(recovered)
decoy_after_recovery = created_part_fixture(decoy)
```

Confirm **Close part** and **Recover part** in their respective tray
windows. The fixture action edits only the exact receipt-owned part. It
creates one 20 mm sketch, renames the same part, and adds a later 35 mm
sketch. Compare their lengths, geometric evidence, save flags and open
inventories. The recovery receipt must have a new lease. Both decoy
samples must match its initial dirty 11 mm state. On a passing run,
confirm closure of the recovered part and decoy using their respective
change IDs, then independently query the final empty inventory.

For the attended run's saved-part bystander variant, pass
`--known-bystander-fixture` with the disposable fixture ID. The
runner requires exactly that dirty visible part at connection. Check
`known_bystander()` before and after each act and require identical
results. This variant ends with that one original bystander open.

## Assembly and drawing template controls

`visible_document_type_probe("assembly")` and
`visible_document_type_probe("drawing")` in the pinned Debug runner
first call the installed `sw_run_snippet` route, then run a private
Host control. The control binds the configured `.ASMDOT` or `.DRWDOT`
fingerprint and checks that SolidWorks returns exactly one new active,
visible, pathless window of the requested COM document type. It reports
the assembly component count or drawing sheet names. It closes only
the exact unchanged clean fixture, with ambiguity and input-hold checks
immediately before close, then checks the bystander window state.

These controls measure initial template creation. Exact independent
native recovery is a separate acceptance step, including sheet format
and model view dependencies for drawings and loaded or embedded
children for assemblies. Both public types remain withheld while those
checks are pending.

On SOLIDWORKS 2026 SP0 (PID `101600`, start ticks `639308359103622090`),
the public requests refused at preflight
(`c_01M7YJ9N40V0J92HQTX1KSNHWK` and `c_01M7YJ9QCEJZHZCMSYQ9P0X8Q8`).
The Host then created `Assem2` (type 2, zero components) from
`MMGS 8 Decimals.asmdot` and `Draw1 - Sheet1` (type 3, one sheet) from
`Drawing.drwdot`. Both windows were visible, pathless and clean.
Independent public queries returned an empty inventory after each exact
close. The measurement is in
`C:\SwAgentBuild\e2-public-first-save-candidate\visible-document-types.json`.

### Native recovery rehearsal

`native_document_type_probe(kind)` adds the native copy and template
rehearsal. The first assembly trial reopened the exact private native
archive read-only with zero errors or warnings and matched its content.
The subsequent copy to `.ASMDOT` changed the private window title to
`recovery.ASMDOT` while retaining its original native path. The close
guard stopped and retained both clean test windows. A separately
approved disposable cleanup verified the exact process generation,
native archive SHA-256, read-only private path, source title and stamp,
and matching measured content before closing the two known windows. A
mistyped digest first refused and left both windows open. This cleanup
used externally established fixture ownership after worker restart.

The revised control checks the private clone's COM identity, path,
measured content and clean state before accepting a changed title, then
closes using the freshly resolved title. `Assem8` and `Draw2 - Sheet1`
both passed read-only native reopen with zero errors or warnings and
recovered the same measured content in a distinct pathless rehearsal.
The assembly had zero components. The drawing had one sheet and zero
model views. Its measured state includes sheet name, format reference,
sheet properties, model features and custom properties. Independent
queries confirmed zero documents after each cleanup.

Evidence in `C:\SwAgentBuild\e2-public-first-save-candidate` includes
`native-assembly-template.json`, `native-type-cleanup.json`,
`native-assembly-template-retry.json` and `native-drawing-template.json`.
The native controls exercised clean template windows. Dirty edits,
component dependencies, drawing model views and arbitrary sheet-format
changes remain outside this measured scope.

### Public assembly and drawing candidate

`EnableCreatedDocumentTypeWriteCandidate=true` adds a separate capability
in Debug builds. The exact targetless `edits-open-document` body is
`ctx.SetResult(ctx.Document is not null);`. The worker passes the new
visible document to the body. A confirmed close uses the exact retained
COM identity and a verified native file and rehearsal template. A
confirmed recovery recreates the clean archived state in a different
visible untitled window with a new title and lease. Both operations
require the same worker generation. The candidate is limited to empty
assemblies and one-sheet drawings without model views or unresolved
external references. It refuses changed stamps and dirty windows at
preflight. Only standalone visible parts may be present as bystanders.

On the pinned SOLIDWORKS 2026 SP0 process, the public round trip measured:

| Kind | Created | Confirmed close | Confirmed recovery | Recovered content |
| --- | --- | --- | --- | --- |
| Assembly | `Assem16`, `c_01M7YKZP8EBAJQYFCX8WCBTR4E` | `c_01M7YKZS4Y2RSCP35YKY6DB7P6` | `Assem18`, `c_01M7YM02P6GBNSY2GX52X9JMJH` | Matching content hash, `Default`, zero components |
| Drawing | `Draw4 - Sheet1`, `c_01M7YM0A3X5Q5WCJDTKDVDHP99` | `c_01M7YM0BBBBRFS5X8G5D1KPWS9` | `Draw6 - Sheet1`, `c_01M7YM0H8F1BCS9EYPR1QSCTV1` | Matching content hash, one `Sheet1`, zero model views |

The isolated Debug test command approved the ordinary visible window
after arming. It bound the exact action, title, kind, change, nonce and
plan to the immediately preceding lease or archive seal. Each intentional
wrong predecessor proof failed while the exact review remained pending.
A synthetic save flag on each recovered model caused a public undo
refusal before confirmation and preserved the same window and content.
This controlled flag test made no geometry change. The independent
20 mm part sample, file identity and SHA-256 matched after both cycles.
Exact test-fixture cleanup left the selected process empty.

The trial used `tools/e2-created-document-types.py` with a byte-for-byte
Windows-side copy of `approve-dev-write.ps1`. Windows PowerShell refused
the unsigned script on the WSL UNC path in the earlier runs, before any
close was approved. The verified trace is
`C:\SwAgentBuild\e2-public-first-save-candidate\public-created-types-attested.json`.

An independent Windows build of `f9053cb` produced zero warnings and errors
in both Release and the opt-in Debug configuration. Across the six test
projects the Debug run passed 2,829 tests and skipped 26. The full log is
`C:\SwAgentBuild\e2-created-types-suite-f9053cb\candidate-tests.log`.

### Independent read of configured defaults

The Host pinned each configured template, copied its exact bytes to a new
private native path, checked the closed copy for saved dependencies, then
opened it hidden and read-only through the ordinary hidden document
journal. It verified that the window inventory, active document, and
template fingerprint were unchanged before creating each disposable
visible untitled document from the original configured template. Both
native opens had zero errors and warnings.

On SOLIDWORKS 2026 SP0, the configured assembly template
`MMGS 8 Decimals.asmdot` and visible `Assem28` matched the measured
content hash, ordered feature inventory and absent annotations.
`Assem28` was clean with zero components. This measured a configured
site template. The candidate does not use a machine-specific digest as
the admission rule.

The configured `Drawing.drwdot` and visible `Draw7 - Sheet1` matched
the ordered feature inventory, absent annotations and `*.drt` format
sentinel. Their measured content hashes differed. The ordinary Release
drawing route remains withheld until the differing fields can be
independently qualified. No external sheet-format file was established
for this sentinel.

The scoped controls closed their exact clean fixtures. Independent
public tool reads found no documents open after either test. See
`C:\SwAgentBuild\e2-split-public-commit\default-template-qualification.json`.
The worker still cannot close a live pathless document after losing its
COM ownership lease at restart. The earlier test-only cleanup used
external fixture ownership and required the matching native archive.

### Qualified empty assembly in Release

The Release worker qualifies a configured assembly template before
visible creation. The supported structure has a single configuration,
zero components, the measured built-in feature kinds and no annotations,
attachments, OLE objects, equations or design table. The worker measures
units and the three reference-plane transforms, and compares the complete
sample with the newly created assembly. It holds the original template's
verified file identity and bytes through creation. A later close requires
the same worker, exact COM lease, clean save flag, unchanged stamp and
uninterrupted observation of substantive changes.

The first ordinary Release preflight correctly kept the session empty
when a non-null `GetDesignTable` result was interpreted as a real table.
The corrected check uses the dedicated
[`HasDesignTable` query](https://help.solidworks.com/2023/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IModelDocExtension~HasDesignTable.html).
A drawing request still refused before creating a window.

On SOLIDWORKS 2026 SP0, the ordinary Release Host created clean
`Assem30` in `Default` (`c_01M7YT4NYSFPE6NFJSQCPYZP5H`). Confirmed
close `c_01M7YT4VCACJKQJZKAM4DT2YDB` archived it and left zero
documents. Confirmed recovery `c_01M7YT6PBNH9RRWMNNQBHATKT8` recreated
the same measured state in clean `Assem32`. Confirmed cleanup
`c_01M7YT7JH3P96X5DASZ1RS8WZX` archived that fixture again and a public
inventory read found zero open documents. Every approval used its normal
visible button with the isolated transport's developer approval mode
disabled. The trace is
`C:\SwAgentBuild\e2-split-public-commit\ordinary-release-qualified-assembly.json`.
The isolated transport runs the ordinary Release Host with a private
diagnostic data root. Its executable separately rejected the Debug
instance switch when launched directly.

## Configured part and drawing template fields

The configured `MMGS 8 Decimals.prtdot` stock part independently
opened hidden and matched the visible clean new part. Both had the
same 23 stock feature rows, no annotations, and content SHA-256
`6662833B2542CDB5EE74C468C6D7DE93A553D3E94105890C2977F6432352C98B`.

For the stock drawing, both observations had the same model-content
hash, the same feature rows, one sheet named `Sheet1`, no annotations
or model views, and the native `*.drt` format sentinel. The independent
template read reported paper enum 2, 431.8 × 279.4 mm. The ordinary
visible creation reported paper enum 0, 279.4 × 215.9 mm. The scale and
other observed sheet properties matched. This first probe withheld
drawing admission because it had observed a change in sheet size.

Each guarded native probe closed its exact clean fixture and a separate
public inventory read showed zero remaining documents. The log is
`C:\SwAgentBuild\e2-first-save-resume-final\template-parts-drawing.log`.

## Ordinary Release clean empty part

The qualified part path pins the configured local template and
independently opens a read-only native copy before visible creation.
The supported profile has one Default configuration, the measured
stock feature topology and no model geometry, annotations, physical
or render material, named geometry, equations, attachments, external
references, or design table. The content includes plane transforms,
units, appearance and custom properties. The permission to close
binds the exact same-worker document, clean content and initial
update stamp with uninterrupted native event observation. Worker
restart or later changes invalidate that close authority. Recovery
independently rehearses an exact native copy and private template
before the confirmed close.

On SOLIDWORKS 2026 SP0 the Release actor created clean visible
pathless `Part122` (`c_01M7Z1R612FV2MN1VXAKMS0FSP`). The normal
**Close part** approval (`c_01M7Z1RCC12VZ8KA8KV48H3P4P`) archived
and closed that exact window. Normal **Recover part**
(`c_01M7Z1SBFWK95EGAAXMF96SJ3P`) verified a new clean pathless
`Part124` with the same content fingerprint
`E5413D7ACC26C1C40A7A10C9DC6827B1B269A7A216068C0F9F8D481BA6AC9F1E`.
Normal **Close part** (`c_01M7Z1STKFMP8MNBTD8Z6M7HZ7`) closed
the recovered fixture and a separate public read found zero documents.
The test used normal confirmations, with the Release worker pinned to the
disposable SOLIDWORKS generation through the isolated test transport.
The trace is
`C:\SwAgentBuild\e2-qualified-empty-part\ordinary-release-qualified-part.json`.

## Drawing paper continuity and native copy observation

Passing the independently read paper enum and dimensions to
`NewDocument` preserved the stock drawing's 431.8 × 279.4 mm
`Sheet1`, format and other measured properties. A separate native
copy reopened with the same content, and the private template
rehearsal reproduced the same drawing digest. These measurements
used the exact default drawing template and zero drawings open at
entry and exit.

The first public qualified drawing created a correctly sized clean,
untitled window, but the close deliberately stopped after archiving and
rehearsal when its native observation reported a new content event.
`AvoidRebuildOnSave` did not eliminate it. An interop diagnostic
identified an attributed `ChangeCustomPropertyNotify` for
`SW_UnitsMassPropLength`, empty configuration, type 3, during the
synchronous Copy of the actual drawing. The reports are in
`C:\SwAgentBuild\e2-qualified-empty-drawing`. The source windows and
archives were preserved until the exact clean fixtures were separately
closed, and the pinned session returned to an empty inventory.

The callback reported inches (3) to millimetres (0). Direct native
reads before and after the source Copy, on independent native reopen,
and on a new template rehearsal all returned millimetres. The custom
property was unlisted and absent from `Get6`, with empty raw and
evaluated text and no link at all four endpoints. The qualified actor
accepts only one matching native callback for the exact tracked drawing
while its synchronous private Copy is active, with input held throughout.
Every other callback remains evidence of change. The actor still
requires the native property and drawing content to match at each
endpoint before closing the original.

The measured Release round trip created `Draw20 - Sheet1`
(`c_01M7Z3ZBPHH4JW54B4XGAFA3VE`). The approved **Close drawing**
(`c_01M7Z3ZEFN1FDKX2PV8FVRQ9XS`) preserved a verified native copy and
template of that actual window. The approved **Recover drawing**
(`c_01M7Z3ZWHMZBG5YHW8YY9PA5J7`) recreated the same clean sheet in a new
visible window. The template and both approval directions preserve
the exact tree, paper enum, 431.8 × 279.4 mm dimensions, format,
scale and measured native length property. The tool continued to
require one blank sheet, no model view, no annotations, no external
sheet format or references, and the same-worker clean document.
The approved final close (`c_01M7Z40EW7T98MP6VWFDWP374P`) left zero
documents in an independent public inventory read. The successful
affordances used normal approval, with no Release test override.
The raw-value witness and public round-trip transcripts are
`template-sized-drawing-property.log` and
`ordinary-release-qualified-drawing.json` in that same scratch folder.

The standard Release Host build subsequently emitted all three qualified
empty-document capabilities in its actual Ready frame, including
`create-visible-qualified-empty-part-v1` and
`create-visible-qualified-empty-drawing-v1`. The isolated pipe test
used the default build settings and excluded the running SOLIDWORKS
processes from attachment. The worker kept state `NoSolidWorks` and shut
down normally. The worker DLL SHA-256 was
`8EF2508E205C68BD68817FE57A24CC471319F16D4C9A632C1E53AA2A02D8B68F`.
