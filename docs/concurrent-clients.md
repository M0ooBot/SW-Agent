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

Queue wait ends when the scheduler offers the job to the worker. While the worker compiles a query, the receipt can still show `workerDispatched: false` and `executionMs: null`. The worker confirms dispatch when the job reaches its SolidWorks thread and passes the replay check. A replay refusal ends with `outcome: "sw_busy"` and keeps those dispatch and execution values. For an admitted query, the final execution time includes compilation.

An admitted write's receipt uses `changeId` and includes `jobs` for its individual worker stages. Its queue and execution times sum those jobs. Time spent waiting for the user to approve a write is outside both totals. A preflight can reach the worker while the CAD edit itself is refused. Read `actDispatched` on an agent-directed write to determine whether the edit began. An immediate `write_busy` refusal identifies the `write-slot` resource.

The default read queue timeout is five seconds. A timed-out read can report five seconds of queue wait, `workerDispatched: false`, `executionMs: null` and `outcome: "sw_busy"`. An accepted read can report substantial queue wait and only milliseconds of execution. The workbench can display each directly without estimating from the client's round-trip time.

## Verify with two sessions

The [two-client acceptance test](../tools/e2-two-clients.py) opens two MCP shims against one bridge pinned to a disposable SolidWorks process. It exercises a dirty-to-dirty dimension edit, a refused stale write, a successful remeasurement and retry, and both queued and timed-out reads. It also reopens the backup copies and polls each client's change from the other session. Run the script with `--help` for the guarded fixture and installation arguments.
