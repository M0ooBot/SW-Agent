# Two clients on one SolidWorks instance

A terminal, a workbench and their agents can share the same bridge. Submit ordinary MCP requests. The bridge schedules work for each SolidWorks slot and applies the write gate. Clients can use the existing job and change IDs to follow work.

## Make an edit depend on a measurement

When `sw_status.writeCapabilities.documentStatePreconditions` is true, a client can measure a specific live part and receive a token for the observed state. For example, send this to `sw_query` using the part's current path.

```json
{
  "observeDocument": "C:\\CAD\\Bracket.SLDPRT",
  "code": "MassProperties(@\"C:\\CAD\\Bracket.SLDPRT\").VolumeM3"
}
```

Keep the returned `value` and `observation` together. The observation contains `documentRef`, `configuration`, `stamp`, `dirty` and an opaque `stateToken`. The worker measures on its SolidWorks thread, checks that the read used the named open part and active configuration, and checks the state around the read. A separately requested `sw_describe_document` is useful for inspection but cannot retrospectively identify the state of a prior measurement.

If the planned edit depends on that value, pass `observation.documentRef` in `targets` and copy `observation.stateToken` into `expectedState` in the usual `agent-v1` `sw_run_snippet` request. The worker rechecks the live state before writing, including changes made while approval was pending. A stale token produces a `stale-state` diagnostic and `actDispatched: false`. The original value remains a valid measurement of its earlier state. Remeasure, reconsider the edit, and submit the revised request with a new request key if using idempotent retries. An edit independent of an earlier measurement can omit `expectedState`.

Tokens can be used across MCP sessions sharing the same worker. The worker combines the document's identity, active configuration, dirty flag and update stamp with the model-change events it observes. Closing or replacing the part, changing its configuration, or restarting the worker can invalidate a token. An unsaved edit can invalidate it even when the document was already dirty.

## Read queue receipts

An admitted worker job has a `queueReceipt` alongside its normal result. For a pending job, poll `sw_change(id)`. Use the final receipt for the completed timings.

| Field | Meaning |
|---|---|
| `jobId`, `slot`, `resource` | Correlate a request with its bridge job and the SolidWorks slot it used or waited for. |
| `queueWaitMs` | Milliseconds spent waiting for the slot. |
| `executionMs` | Elapsed time attributed to dispatched work. A request that times out in the queue has no execution time. |
| `workerRunMs` | Run time reported by the worker when available. |
| `workerDispatched`, `outcome` | Distinguish a completed operation, a pending operation, and a refusal such as `sw_busy`. An unknown dispatch after a connection loss is represented by `null`. |
| `blockedBy` | Present on a refusal for contention (`sw_busy`, `sw_modal_dialog`, `write_busy`). Names what the request waited behind when it was refused. See below. |

Queue wait ends when the scheduler offers the job to the worker. While the worker compiles a query, the receipt can still show `workerDispatched: false` and `executionMs: null`. The worker confirms dispatch when the job reaches its SolidWorks thread and passes the replay check. A replay refusal ends with `outcome: "sw_busy"` and keeps those dispatch and execution values. For an admitted query, the final execution time includes compilation.

An admitted write's receipt uses `changeId` and includes `jobs` for its individual worker stages. Its queue and execution times sum those jobs. Time spent waiting for the user to approve a write is outside both totals. A preflight can reach the worker while the CAD edit itself is refused. Read `actDispatched` on an agent-directed write to determine whether the edit began. An immediate `write_busy` refusal identifies the `write-slot` resource.

The default read queue timeout is five seconds. A timed-out read can report five seconds of queue wait, `workerDispatched: false`, `executionMs: null` and `outcome: "sw_busy"`. An accepted read can report substantial queue wait and only milliseconds of execution. The workbench can display each directly without estimating from the client's round-trip time.

## See what a request waited behind

`blockedBy` describes the holder at the moment of the refusal. Its `kind` is one of the following:

- `job`: the worker job running on the slot, or queued ahead of the request.
- `change`: the durable change holding the write slot.
- `worker`: a worker state that keeps every call from the slot, such as a restart or a changing instance selection. `what` describes it.

| Field | Meaning |
|---|---|
| `jobId`, `changeId` | The holder's worker job and the change that owns it, when they exist. Poll a `changeId`, or the `jobId` of an MCP client's job, with `sw_change`. A registered service's jobs are visible only to that service. A `change` holder names its `jobId` while that change has a job on the worker. |
| `tool`, `workerTool` | The public tool the holder was called through, such as `sw_run_snippet`. `workerTool` names the internal worker stage when it differs. |
| `stage` | The holder's job stage (`running`, `acting`, `waiting-for-dialog`, …) or change stage (`preflight`, `confirming`, …). |
| `session`, `yours` | A label for the owning MCP session (`s-` and twelve hex digits of the session id's SHA-256), and whether the calling session owns the work. For work submitted by a registered service, `yours` means the calling session initiated it (`service.initiatingSession`). A session id authenticates its session, so no result, report or `status.json` shows it. |
| `agent`, `caller` | The owning session's display client, and whether it runs in `wsl` or `windows`. Each appears when the bridge knows it. A recovery job runs for its change's owner and has no `caller`. |
| `service` | The registered service client and the label of the session that initiated the work (`initiatingSession`), for service jobs. It replaces `session`. |
| `since`, `elapsedMs` | When the holder began holding (a job's dispatch, a change's start or a worker state's start) and how long it had held when the request was refused. |

The receipt of a change shows the holder of each refused worker job in `jobs`. When the change's latest job was refused, its holder is also shown at the top level.

## See the queue in sw_status

`sw_status.queue` lists each SolidWorks slot that MCP clients can reach. It reads the scheduler without queuing.

| Field | Meaning |
|---|---|
| `slot`, `resource` | The slot and its `solidworks` resource, as in queue receipts. |
| `running` | The job on the worker, or `null`. It has the identity fields of a `job` holder, including `yours`, without `kind`. Its `elapsedMs` counts from dispatch. |
| `waiting` | Up to 10 queued jobs in dispatch order, with the same fields. Their `since` is the time they were queued and `elapsedMs` the time they have waited. |
| `waitingCount` | How many jobs are queued in all. |

The write slot is separate. It does not queue: `sw_status.writeChange` names the change that holds it, including its `tool`, session label and `yours`, and a competing write is refused at once with `write_busy`. The private study slot used by registered study services is not listed.

## Verify with two sessions

The [two-client acceptance test](../tools/e2-two-clients.py) opens two MCP shims against one bridge pinned to a disposable SolidWorks process. It exercises a dirty-to-dirty dimension edit, a refused stale write, a successful remeasurement and retry, and both queued and timed-out reads. It checks that `sw_status.queue` shows the holding job and that the timed-out read's `blockedBy` names it. It also reopens the backup copies and polls each client's change from the other session. Run the script with `--help` for the guarded fixture and installation arguments.
