# E1 elevated ownership and read overlap

On 2026-11-20, an isolated Windows bridge and shim from `0c975c5` exercised real SolidWorks 2026 SP0 revision 34.0.0. The bridge ran at ordinary integrity and attached to the disposable normal observer, PID 13256 starting at `2026-11-20T22:29:58.0366144Z`. The user's original SolidWorks process, PID 14944, stayed running at its original start time.

## Elevated file ownership

The user authorized Windows UAC, opened the disposable part in elevated PID 79828, and later closed that instance without saving. The elevated generation started at `2026-11-20T22:31:43.1501080Z`. Win32 identified its exact frame and showed the part open read-only. The observer's own inventory was empty when the gate ran. `sw_status` reported `bridge: false` and identified PID 79828 with a certain `elevation-mismatch` and no visible ROT registration.

The worker's exclusive read-only file probe returned `ERROR_SHARING_VIOLATION` (`0x80070020`). Public `sw_run_snippet` change `c_01M7XJ3GQ1N03WHY3JQ1AX4AR9` refused during preflight and named the blocked part. The elevated window remained open during the refusal. After that exact generation exited, the same file allowed exclusive read access. Its 114483 bytes, volume ID 5963405525017535193, file ID 8444249305266118, and SHA-256 `3fd3460d3a1e5039bd0095a31b027b0f2fcfb35c44359a087cd50f9ae6b04ad9` matched the initial closed fixture.

A repeat request, `c_01M7XJ7NNWYS0Y2D38GB2QDAE4`, reached the approval boundary and ended because the headless control bridge could not display approval. Both requests left the output empty and released the write slot. The transcript, durable replies and file observations are under `C:\SwAgentSpikes\e1-elevated-ownership`.

## Reads while a write awaits confirmation

Two separate Windows shim sessions used the real named tray bridge and the same normal observer after the elevated process exited. The owner submitted a closed STEP export snippet. During confirmation of `c_01M7XJ7XEXAJE3MVVWZC06F2BG`, the reader's `sw_feature_tree` call for the declared target succeeded and returned `writeOverlap.scope: declared` with that change ID and stage. A feature-tree read for a second closed part succeeded without an overlap annotation, and the opaque `sw_query` call succeeded with `scope: unknown`.

The owner cancelled through `sw_cancel`. The durable change ended before Acting, the output remained absent, and the next matching read had no overlap annotation. The observer finished with no open documents and the named bridge quit. The two-session MCP transcript and durable change record are under `C:\SwAgentSpikes\e1-read-overlap-live`.
