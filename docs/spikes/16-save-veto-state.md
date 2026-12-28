# Spike 16: saves reported as copies after a refused save

Question (from write-speed-bench, docs/spikes/write-real-gap.md, "After a vetoed save"): after SW-Agent refuses one save
(`FileSaveNotify` returns 1, `floor.save-writes-bystanders`), later saves in that SolidWorks write their file but report
type 3 (`swFileSaveAsCopy`) and leave the save flag set.

Driver: `spikes/Spike16.SaveVeto` (own document sink, out of process, no SW-Agent; `run.py` for step lists, `live.py` for
SW-Agent's own routes through a test instance). Disposable SolidWorks and parts only. SolidWorks 2026 (34.0.0) and 2024
(32.5.0). Runs after 2026-12-27 23:47 were beside a CFD solver; only pass/fail results are used.

## Answers

1. **SW-Agent is not needed.** A document sink of the driver's own that writes 1 into one `FileSaveNotify` leaves SolidWorks in
   the state, once two more things happen: the refused part is **closed without having been saved**, and a **copy save**
   (`SaveAs3` with Copy: SW-Agent's live copy, or a STEP export) happens later. SW-Agent's writes take such copies.
2. What matters:
   - **The written value, not the HRESULT.** S_FALSE and E_FAIL with no value (or value 0) refuse nothing. 1 and -1 refuse;
     both lead to the state.
   - **The kind of save.** A refused `Save3` or Save command does it. A refused `SaveAs3` rename did not (0 of 24), nor did a refused copy (one try).
   - **The document.** Seen only with a refused **part**. Refused assembly, drawing, or hidden component of an assembly: clean.
     The saves that showed it were all of parts.
   - **Closed or open.** While the refused part stays open, later saves are normal (0 of 24). Closing it sets it off.
3. **Nothing clears it reliably.** `CommandInProgress` off and on, a rebuild, `CloseAllDocuments`, a new document, a saved new
   document, a rename and a save onto the document's own path were each followed by an affected save in some run, or could not be
   told apart from chance. Saving the refused part while it is still open and then closing it does not prevent it. Closing
   every document, reopening the refused part, saving it and closing it did (one session of 6 probes on 2024, one of 2 on 2026):
   not a route SW-Agent can take after the user has closed it. `FileSavePostNotify` type 3 and the save flag are only the report.
4. **Refusing by read-only did not set it off** (below). No other way was found that is as strong.
5. and 6. see the tables. Both revisions have it.

## Counts (own sink, no SW-Agent)

Each row is one session: the veto or not, then 12 times (copy save of one part, then an ordinary `Save3` of another). The
number is the ordinary saves that reported type 3 and left the flag set.

| Before the saves | 2026 | 2024 |
|---|---|---|
| nothing | 0 of 12 | 0 of 12 |
| `Save3` of a part refused (1), part closed | 3 of 12 | 12 of 12 |
| Save command refused, part closed | 3 of 12 | 6 of 12 |
| `Save3` refused, part left open | 0 of 12 | 0 of 12 |
| `SaveAs3` rename refused, part closed | 0 of 12 | 0 of 12 |
| `Save3` of a drawing refused, closed | 0 of 12 | 0 of 12 |
| part read-only for one `Save3`, closed | 0 of 24 | 0 of 12 |

Six saves each, 2024: value -1 refused and closed 6; refused part saved normally before closing 6; STEP export in place of the
copy 6; refused assembly 0; refused hidden component 0; closed, reopened, saved and closed 0.

On 2026 it is intermittent: the same steps give affected and normal saves in one session, and in one-trial sessions about half
were affected. That is why the earlier run saw two later saves come out normal; nothing that differed between them was found.
On 2024 the plain flow was steady (12 of 12), but with other steps mixed in it came and went there too. The cause inside
SolidWorks is not known.

Without any copy save after the refused part is closed: 0 of 8 ordinary saves affected (2024). With a copy save of an unchanged
part instead of a changed one: 1 of 6. A part closed unsaved without any refusal, then copies: 0 of 6.

## SW-Agent's own routes in an affected session (`live.py`, test instance)

| Route | Affected session |
|---|---|
| unrestricted snippet's own `Save3` of a declared part | file written; save flag stays; receipt says "saved 0" |
| **Kit save** (`Kit.Docs.SaveOpenPart`, unrestricted) | **fails**: IOException "did not check out (saved True ... still unsaved True)" although the file was written |
| checked edit (agent-v1) | passes |
| checked STEP export | passes |
| first save of an untitled part | passes |
| a person's Save command, bridge stopped, nothing subscribed | **stays affected** (2026: 2 of 3 runs; 2024: the one run was not affected there, the driver's was) |

The Kit failure and the plain-save row were seen live on both revisions. Passing rows were run in the same sessions, but an
intermittent state cannot prove that a route is never affected. A checked edit followed by a native save inside one agent-v1
job was not run: that route grants no save of a live model.

## Another way to refuse (looked at, not built)

`SetReadOnlyState(true)` on the bystander for the job: `Save3` returns false (error 3), the file is not written, only
`FileSavePostCancelNotify` fires, and the state did not appear. It is **not** recommended as a replacement:
it has nothing to set on a document with no file; it changes the mode of the user's own documents and gives up and retakes
SolidWorks' hold on the file, so another user or process can take it in between; a failed restore leaves the user's document
read-only; and the Save command, assembly saves with references and drawings under it were not tried (the Save command on a
read-only document is expected to open a Save As box).

## Recommended fix, and its cost

Keep the veto as it is. Report the save truthfully:

1. In the unrestricted act, a `FileSavePostNotify` of type 3 whose path is the document's own path is a save of that file: list
   it under `saved`, and when the flag is still set, warn that the file was written but SolidWorks still shows it unsaved.
2. In `CheckedSave` (the Kit save), accept a set flag only when the file's write time changed **and** that notice was seen for
   the document's own path, with the same warning. Without both, fail as today.

Cost: a small change in two places. It does not prevent the state: SolidWorks keeps showing the document unsaved, asks the user
to save it on close, and SW-Agent's next write takes a live copy of it that it would not otherwise need. A real copy onto the
document's own path cannot exist, so (1) has nothing to confuse it with. (2) rests on the write time and the notice instead of
the flag, for this one case. A receipt and the tool text could also advise restarting SolidWorks when it happens; a restart is
the only clearing seen to hold.

Not covered: a save by keyboard; a refused save of an assembly followed by saves of assemblies; whether it occurs with a
refused assembly or drawing when the later save is of that same type.

Reproduce: `dotnet build spikes/Spike16.SaveVeto`, then
`python3 spikes/Spike16.SaveVeto/run.py --year 2024 --exe <exe> --summary out.jsonl x=probe,refuse:part:save3:1,close-refused,saveas-copy,probe`.
