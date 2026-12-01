# Isolated part creation preference and batch qualification

On 2026-12-01, the X3.4 acceptance runner drove the Windows-installed Debug
bridge and worker through the MCP shim from WSL. Each run used a dedicated
SolidWorks process with a default part template and zero open documents. It
submitted public `sw_run_snippet` calls under `agent-v1` with
`recoveryPolicy: "agent-managed"`, then used independent status and read calls
to check recovery. [Archived runner used for these receipts](https://github.com/M0ooBot/SW-Agent/blob/52d8981ff54206f314cb3acce8902c66f4e61871/tools/e2-created-part-preferences.py)

The [integrated driver](../../tools/e3-created-part-settings.py) reproduces the
25 mm, refusal and callback-exception cases in its default mode and the
product deadline case with the separate `--deadline` mode. It records the
exact attached revision and explicitly enables the dimension prompt before
checking suppression.

| SolidWorks | Kit | Dimension | Wall time | Prompt before, during and after | Batch before, during and after |
| --- | --- | --- | ---: | --- | --- |
| 2026 SP0 (`34.0.0`) | `0.8.0` development snapshot of X3.4 | One display dimension, 25 mm (0.025 m) | 5.25 s | On, off, on | Off, on, off |
| 2024 SP5 (`32.5.0`) | `0.9.0` | One display dimension, 25 mm (0.025 m) | 6.48 s | Off, off, off | Off, on, off |
| 2026 SP0 (`34.0.0`) | `0.9.0` | One display dimension, 25 mm (0.025 m) | 5.01 s | On, off, on | Off, on, off |

All three dimension jobs finished with a visible, dirty untitled part and
reported verified creation without a native save. `AddDimension2` returned a
display dimension, the runner read its system value after batch disposal, and
the following status checks reported no dialog. Both 2026 runs recorded a
resolved one-second responsiveness warning and reached ready after replay.
They exercised suppression with the dimension prompt initially enabled. In the
2024 run the prompt was already off during dimension creation. Its exception
and deadline cases separately changed the prompt from off to on, verified the
changed value inside the callback, and restored it to off.

## Refusals and cleanup

On both revisions, declaring the unlisted `swStepAP` preference returned
`invalid_argument` with zero documents opened. Calling the permitted preference
without declaring it, or trying another toggle under the permitted declaration,
failed during act before the callback and left the application's settings at
baseline. An intentional exception inside both scopes also returned a partial
result and restored both settings. Each of these failures retained one untitled
study. Each verified dimension job retained one untitled study. Four confirmed
cleanup operations per run returned the document inventory to zero after these
cases.

## Deadline and replay

The deadline case read back both temporary settings inside the callback, then
held the callback beyond the worker deadline. Before the kill there were two
durable entries, one for `CommandInProgress` with original value false and
one for preference toggle 10 with the original prompt value. The bridge log
matched the deadline kill to the worker and job that entered both scopes, and
the write reported `timeout` and a partial outcome.

The replacement worker reached ready on the same SolidWorks process on both
revisions. Independent reads returned the original values of both settings.
Both Kit 0.9.0 runs advertised the preference and batch capabilities and recorded
zero remaining journal entries after replay. The replacement worker left one
visible, clean untitled part in each run. This was the interrupted change's
retained study.

The results cover the isolated, newly created part route and the two exact
SolidWorks revisions listed above. Both processes started empty, so these
runs did not exercise bystander preservation with another document open.
