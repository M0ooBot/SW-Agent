# Phase D file observation feasibility

SPEC/04 §3 needs a write signal even when a watched file has the same final size, timestamp,
identity and contents. A positive observation should invalidate the job. An unavailable observation
should refuse the job before dispatch. Two requirements distinguish the observer from a fingerprint:
an already-open writer may remain open through verification, and a user's save must still complete.

## Native NTFS probe

Run `tools/probe-phase-d-file-observation.ps1` in PowerShell on Windows on a local fixed NTFS volume, passing
`-Parent` to select an existing directory there. The script uses ordinary disposable files. The
experiment ran on C: NTFS on Windows build 26300 under the ordinary desktop account.

- A read oplock (R) broke on direct writes from an existing writable handle. Keeping the oplock
  handle open blocked `MoveFileEx(REPLACE_EXISTING)` with error 5 even with zero desired access
  and read, write and delete sharing. Repeating the same replacement after closing it succeeded.
- A read-handle oplock (RH) with the same access and sharing broke on an equal-length write with
  restored mtime and on a write followed by a revert using a writer already open at arming.
  The latter writer had already written before arming and remained open through the check.
- RH also broke for classic replacement, `ReplaceFile`, an exclusive writer, file and ancestor
  rename/revert, and delete/recreation. All these operations completed after a dedicated thread
  promptly closed the observer handle on completion of the overlapped request. Metadata reads and
  a compatible writable open that performed no write left RH pending. NTFS refused the RH request
  with error 300 when a writable mapping already existed.
- `ReadDirectoryChangesW` with size and mtime filters remained pending during a write and revert
  on the pre-existing writer when `SetFileTime` disabled automatic mtime updates for that handle.
  A subsequent explicit mtime change notified as a positive control. A separate test overflowed the
  actual kernel notification buffer. Windows returned a successful completion with zero bytes.
- In a separate shell probe, `fsutil usn readdata` showed the per-file USN advance after a first
  flushed write/revert, stay unchanged after a second flushed write/revert through the same still-open
  handle, and advance after that handle closed. That per-file USN cannot prove the second write
  was absent at a cutoff before close.

## Implementation conditions

RH is a candidate for a one-shot, fail-closed observer on native NTFS. A break permanently invalidates
the interval. There is no event queue to overflow or periodic rearm gap. Report a break as loss of
clean coverage unless more specific evidence is available, since some oplock-breaking operations can
occur without a write. Support requires a pending RH request on each existing watched stream before
taking the baseline, a coherent path and handle identity check, and confirmation at the end of the
final comparison pass that there were no completed requests through a fence queued after its
metadata reads. The single completion-port consumer acknowledges the fence after publishing
all earlier packets. A cancelled or failed request is loss of coverage. Refuse storage and paths for which the arming,
identity and cutoff rules have not been proven.

Some RH-breaking operations wait for acknowledgment. Windows documents an unbounded wait if the
owner does not acknowledge the break, so a production observer needs an independent prompt release
path for every completion, including errors and cancellation. The release cannot depend on job
completion, the SolidWorks STA or processing observer findings first. The probe verifies eventual
and prompt completion with a separate thread. It does not establish a fixed maximum scheduling delay.
The incompatibility of an existing writable mapping is a preflight refusal. The coverage and
latency of actual SolidWorks saves still need testing before a tool relying on this observer is exposed.

References: [requesting oplocks](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/granting-oplocks),
[breaking and acknowledgment](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/breaking-oplocks),
[rename and delete](https://learn.microsoft.com/en-us/windows-hardware/drivers/ifs/irp-mj-set-information2),
[mtime suppression](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfiletime).

## Production observer evidence

The standalone Win32 component uses `NtCreateFile(FILE_OPEN_REQUIRING_OPLOCK)` to reserve the transition
from open to RH request. In the native acquisition probe, a classic replacement deliberately started
between the open and the RH request failed with error 5 after an ordinary open. The same operation
waited under the atomic reservation, broke the RH request after it was submitted, and succeeded
after the release thread closed the observer handle. A write on an already-open handle can still
complete before the RH request, which is why the baseline follows successful arming.

The component accepts existing ordinary file paths on direct, fixed NTFS volumes. It refuses
reparse points, substituted drive letters, UNC paths, explicitly named alternate data streams and
Windows versions without the native by-name identity query. It compares the armed handle's NTFS
identity with the pathname's identity before dispatch, then checks metadata and completion packets
after the final live-state pass. It covers the model's unnamed data stream.

Associated OVERLAPPED status can remain pending until the completion packet is removed from the
port. The baseline and verification now queue a fence after reading all metadata. The sole
consumer processes earlier completion packets and acknowledges the fence. The metadata pass
ends before the fence is queued. Breaks handled after the fence and before findings are read can
conservatively invalidate the pass as well. If the port fails, the observer releases fence waiters
with coverage lost, cancels and closes the file handles, and waits for their individual native
completion events before freeing request buffers. The provided tests pause the consumer before
dequeue and exercise both a queued break and a pending request under forced loss.

The Windows Win32 tests exercise the production implementation with an open writer, restored mtime,
replacement, file and ancestor rename/revert, writable mappings, cancellation, native loss of the
pending request, coherent baseline, cutoff and unsupported storage. A separate process with a
production observation was terminated after baseline. Classic replacement succeeded after exit.
There is no live SolidWorks or dispatch integration in this component.

Replacement was timed end to end while the observing STA remained occupied. For 25 calls per API
on this host, `MoveFileEx` took a median 1.748 ms, p95 2.448 ms and maximum 3.796 ms.
`ReplaceFile` took a median 2.384 ms, p95 5.950 ms and maximum 6.129 ms. These are totals for the
whole replacement call, including any wait for the release, on this test machine. Windows does not
provide an acknowledgment deadline.

References: [atomic create with oplock](https://learn.microsoft.com/windows/win32/api/winternl/nf-winternl-ntcreatefile)
and [by-name identity and metadata](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-getfileinformationbyname),
[I/O completion port ordering and delayed status](https://learn.microsoft.com/windows/win32/fileio/i-o-completion-ports).

## First SolidWorks integration and USN experiment

On SolidWorks 2026 revision 34.0.0, opening a closed disposable part with `OpenDoc6`
in silent, read-only mode broke the observation before the measurement callback. The
kernel reported an RH-to-R break with an exclusive write-capable open request. That
request alone does not establish that SolidWorks wrote to the model. Keeping the
existing refusal prevents an unverifiable measurement. In two worker runs a per-file
USN established immediately before the hidden open stayed unchanged through that open.

A separate non-elevated experiment used ordinary disposable NTFS files and
`FSCTL_WRITE_USN_CLOSE_RECORD` on a transient read handle. After forcing the close
record, a write and revert through an existing writer advanced the per-file USN even
though an earlier repetition had been coalesced. An exclusive open and close with no
write left it unchanged. The same technique missed an unflushed memory-mapped write
and revert. In 25 of 25 runs, the probe wrote through a native `MapViewOfFile` view,
restored the original byte, called `UnmapViewOfFile`, and closed the mapping and writer.
The final USN still matched, and a *new* production RH observation armed successfully.
Using a managed view that flushes on disposal conceals this case. Replacing continuous
observation with USN comparisons or rearming after the break would permit a false success.

## Hidden OpenDoc7 comparison

On SolidWorks 2026 SP0 (34.0.0), a Debug worker pinned to the reserved process generation
prepared two disposable SaveAs copies from validated spike02 run `20261119-031926-spike02`.
The normal isolated shim called `sw_feature_tree` four times. The instrumented worker
used `OpenDoc6` on one part and `OpenDoc7` on the other, in the order 6, 7, 7, 6.
For `OpenDoc7` it set `DocumentType`, `Silent = true` and `ReadOnly = true` on the
specification from `GetOpenDocSpec`. It armed and captured the production RH baseline
after dependency and path probes and after setting up the specification, immediately
before each actual open. After the call it verified the outstanding observation and
sampled a separate fresh RH baseline with the document still loaded.

| Open method | Successful invisible, read-only opens | Original RH result | Fresh RH after open |
| --- | ---: | --- | --- |
| `OpenDoc6` | 2/2 | Broke 2/2 | Armed 2/2 |
| `OpenDoc7` | 2/2 | Broke 2/2 | Armed 2/2 |

All four breaks reported old level 3 (RH), new level 1 (R), flags 3, access
`0x120196`, and share 0. Each open returned zero errors and warnings. The observer
detected each break during the COM open interval, after the dependency and path probes
and specification setup. The requesting process and the lifetime of the intermediate
handle are unknown. The four intervals lack sufficient evidence for a verified read.
The diagnostic jobs returned 35 features each. Fresh pinned worker STA inventories
before and after confirmed zero documents and all three visibility defaults true.

The ordinary-file control in `tools/probe-phase-d-file-observation.ps1` again found
that a classic `MoveFileEx(REPLACE_EXISTING)` returned error 5 while the zero-access,
share-all R observer was open. It succeeded after that handle closed. Thus even if
an RH break could be acknowledged down to R without a data observation gap, keeping
the R handle during that interval prevents classic replacement. Closing the handle
restores the save path and loses the proposed protection. Fresh RH plus unchanged
metadata or USN cannot cover that gap, as the mapped-write control above shows.
Keep the original strict refusal before the measurement callback when the pre-open
observation breaks. The diagnostic adds no production fallback.

The measurements are in `C:/SwAgentBuild/d3-cold-observation/observations.jsonl`.
All 13 ordinary-file controls passed in `C:/SwAgentBuild/d3-cold-observation/native-controls.log`.
The fresh inventories and shim responses are in
`C:/SwAgentBuild/d3-cold-d39a8d4e18`.
