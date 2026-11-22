# Phase F — front end

Implementation specification on `codex/phase-f`. Base commit `a668bb9` includes Phase E. The product scope and initial thresholds come from [DESIGN §§13–14 and §19](../docs/DESIGN.md#132-live-monitor). The following contracts also incorporate the pre-build review.

## F1. Observe bridge activity

A user opens the monitor during an ongoing session and can tell who is using SolidWorks, which slot is busy, whether a confirmation needs attention, and what the last tool call spent its time doing.

- Accept the existing `monitor` hello on the agent pipe. Send a versioned snapshot at subscription followed by ordered events. Identify the bridge lifetime and sequence position. A reconnect or a subscriber that falls behind gets a fresh snapshot with a visible break in history. Bound history and each subscriber's backlog. A stalled pane must never delay a tool result, approval, or worker.
- Keep the shim session ID as the identity. Give each session a human-readable label including caller platform or distro and a short distinguishing ID. Publish the sanitized MCP client name as soon as initialization succeeds, including for idle sessions. Keep duplicate display names distinguishable and ignore updates from a superseded connection. Preserve attribution across shim reconnects. For service work show client, study, initiating session when supplied, job ID, and user or study slot. Disconnecting a pane or agent cannot cancel a durable study.
- Derive call events and timing logs from the same observations. Expose tool, outcome, queue wait, worker timings, result size and estimated tokens where measured. Exclude tool arguments, result bodies, source code and prompts. Mark unavailable timings explicitly. When Kit records a slow member, carry its name and measured time through worker telemetry. Raw COM calls contribute to the aggregate. Group a submitted job with subsequent polls by job ID and count its worker time once.
- Turn estimates are per session. A gap greater than two minutes between a call ending and the next starting opens a new turn. Label time between calls as estimated idle/model time. Count overlapping call intervals only once when calculating elapsed time. A pause in rendering or another session's traffic cannot change a turn boundary.
- Use the existing atomic `status.json` writer and its retry/coalescing behavior. Populate the current placeholders for confirmations, current write and flag count from the same state as the snapshot. Keep existing readers and the separate user/study write records working. A stopped or missing bridge must be recognizable even after an unclean exit.

**Acceptance.** Connect two identically configured shims and a monitor during a long call. Identify both sessions, observe an approval and simultaneous study activity, disconnect and reconnect the monitor, then restart the bridge. Stall a subscriber and show that tool calls still complete. Compare monitor attribution, status file, and timing records for a pending call polled through completion.

## F2. Flags and hints

Implement the eight flags and default thresholds in [DESIGN §13.3](../docs/DESIGN.md#133-flags-and-hints). Store overrides in the instance's `monitor.json`. Keep measured flags independent of hint delivery so repeated flags remain visible in the timing report. Display each actionable bridge hint on the triggering tool result at most once per flag per turn per session. Preserve the tool's result structure, errors, and output-size limit.

Count the third consecutive qualifying read. Exclude status polling and cancellation, and classify query and script calls by their actual effect. Count the initial failure plus two failed retries of the same tool. A success or a different tool resets that failure run. Preserve the JSON content item for machine callers when attaching a text hint.

Keep queue waits and outstanding confirmations visible to the user. Raise the confirmation flag when the timer crosses its threshold, even if nobody makes another call. The direct-COM advisory already has a delivery path in the shell hook. Ingest its metadata for the monitor and retain unknown session attribution when the hook supplies only client and tool.

The bridge reads `monitor.json` from the instance data root at startup. Overrides are optional. An invalid field falls back to its own default and is logged. A malformed file or unsupported schema uses the defaults. For example, this file shows the supported fields and default values:

```json
{
  "schema": 1,
  "slowSolidWorksMs": 2000,
  "bigResultTokens": 5000,
  "repeatedReads": 3,
  "smallStepMinimumCalls": 5,
  "idleToToolRatio": 3,
  "failedAttempts": 3,
  "queueWaitMs": 1000,
  "confirmationWaitMs": 30000,
  "directComEnabled": true
}
```

`directComEnabled` controls live ingestion by the bridge. The shim still emits its advisory and retains metadata for the timing report.

**Acceptance.** With a controlled clock, check each threshold immediately below, at, and above its boundary. Trigger a flag twice in one turn, once in a second session, and again after a turn boundary. Exercise repeated polling, a failing tool that eventually succeeds, multiple concurrent calls, a large cut result, and a direct-COM advisory. Compare the hint, event and timing report. Check that an unattributed hook event stays unattributed.

## F3. Monitor, terminal profile and notifications

- The monitor opens with both slots, waiting confirmations and a rolling table of calls. Show session, tool, outcome, duration and flags first. Selecting a row reveals timing breakdown and job attribution. Proposed keys are arrows to navigate, Enter for detail, Space to pause scrolling, and Q to exit. A narrow pane should still show who needs attention and why.
- Ship an opt-in WezTerm CAD launch entry. Open Claude Code in the selected folder and the monitor in a side pane. Provide common asks as editable prompt text. Read `status.json` from Lua on refresh. An absent bridge or transient read error should leave the terminal usable. Compose with existing WezTerm handlers and defaults. A Claude Code status-line integration should use the same schema and compose with the user's existing setup.
- Replace transient tray balloons with Windows notifications retained in Notification Center. Route each action to its instance and subject. In particular, **Review** opens the relevant pending package, and a `leftReadOnly` handoff emits one explanation for the affected document. Revalidate stale actions against current state. Keep the live **Release input** and **Stop now** controls reachable throughout a hold-off.

**Acceptance.** Launch from a folder containing spaces, resize the pane, and exercise keyboard navigation and bridge reconnection. Instrument repeated WezTerm status refreshes and verify zero child process launches. Observe a warning in Notification Center after its banner disappears. Exercise overlapping notices, a resolved review, and a read-only handoff. Verify that releasing input allows the job to continue and stopping it cancels the intended job.

## F4. Agent setup from the tray

Offer setup, refresh, and removal of the SW-Agent plugin for Claude Code and Codex on Windows and each chosen WSL distro. Reuse the registration and distro discovery behavior of the dev installer without republishing the bridge. Report the outcome per selected target. Successful targets stay usable when another fails. Repeating setup or removal must be safe. Preserve unrelated plugins, marketplaces, hooks, status-line settings and terminal configuration. Make Codex hook trust visible as a user step where required.

**Acceptance.** Start from an isolated dev install with client registration skipped. Set up Claude Code and Codex on Windows and Ubuntu through the tray, open fresh sessions and call `sw_status` on all four. Change the generated skill with a bridge update and verify the changed text in each new session. Test a missing CLI, a failed distro registration and retry, and selective removal with unrelated configuration present. Use the real registration commands in disposable client homes.

**Scope decision (2026-11-21).** Phase F setup covers SW-Agent alone. Sim and Plane-Builder setup are deferred. Run all four client acceptance cases on a machine with neither companion installed.

## Contracts adopted before the build

- **Monitor stream.** After a successful monitor hello, the bridge sends newline-delimited JSON with a schema version, bridge lifetime ID, and sequence number. The initial snapshot at S includes observations through S. The next incremental event is S+1. A subscriber that overflows receives a replacement snapshot marked with a history break. The snapshot includes both slots, connected sessions, waiting confirmations, flag count, and bounded recent calls and flags.
- **Status file.** If both slots hold writes or confirmations, project the user slot into the singular field first, then the study slot. The monitor preserves both. Count flag occurrences since this bridge started. An idle bridge refreshes its file at least every ten seconds. File-only readers show an explicitly stopped bridge immediately and treat thirty seconds without a heartbeat as stale.
- **Result sizes.** Calculate the large-result threshold against the original serialized result before cutting or attaching a hint. Keep the delivered size separately. At the default threshold 20,000 characters does not trigger the flag and 20,001 does. Preserve the JSON item and the existing result cap when hints are present.
- **Independent warnings.** One uniquely named direct-COM warning file represents one occurrence across the monitor and timing report, including after a reconnect. A confirmation waiting beyond the threshold produces its own observation even if no tool completes.
- **Desktop actions.** Bind each actionable notice to the subject and bridge instance that issued it. Exercise an old notice for A after B replaces it and after a restart. B must remain untouched. A new session sees updated Codex plugin content after the tray's explicit Refresh. Removing one engine in a distro retains its launcher while the other engine still uses it.

## Build and review order

Agree on the observation and status contracts in F1 first. The coordinator can then assign flags, the monitor and terminal profile, and tray integration to Sol builders with separate file ownership. Registration and notification work can be developed independently of monitor rendering. Each implementation batch gets a fresh Sol reviewer. The coordinator verifies fixes and records which acceptance cases ran on Windows, in WSL and with real clients before integrating on the Phase F branch.

## Windows acceptance record, 2026-11-22

**F1 and F2, monitor and flags.** Two identically named clients initialized over Windows named pipes and kept distinct session IDs. Tests observed a pending job through a reconnect, a slow subscriber receiving a fresh snapshot and a new bridge lifetime after restart. Separate worker-stage IDs allowed the timing report to add the durations of a durable job's actual stages once, including when another session polled for completion. [Monitor pipe tests](../tests/SwAgent.Bridge.Tests/Pipes/MonitorPipeTests.cs)

An independent scripted run observed all eight flags through the MCP and monitor pipes and matched their timing records. A fixture worker supplied read, failure, timing and queue scenarios. A controlled confirmation supplied the waiting case, and the Windows shim generated the direct-COM advisory. The next turn received a fresh hint. The exact-boundary MCP replay returned 20,000 characters unflagged. At 20,001 original characters it returned parseable JSON with the Kit source path, useful text and a hint within the 20,000-character delivery cap. [Flag and boundary tests](../tests/SwAgent.Bridge.Tests/Pipes/MonitorFlagTests.cs)

**F3, terminal and notifications.** The installed WezTerm profile opened Claude Code and an interactive monitor in a path with spaces. A 26-column pane showed both slots and distinct sessions. Keyboard selection, details, resize, disconnect and reconnect were exercised. The real Lua runtime handled 2,500 status reads across five file states with zero child-process calls. The composable status, palette and keyboard configuration was checked with a disposable personal profile. [WezTerm profile](../wezterm/sw-agent.lua) · [Monitor layout tests](../tests/SwAgent.Bridge.Tests/Tray/MonitorRenderTests.cs)

Windows notification history retained overlapping package notices after the banners expired. Shell activation opened the correct WPF review. A second instance with the same package pending rejected the first instance's token, and a restarted bridge rejected an untouched token while the package was still waiting. UI Automation could not locate the Notification Center button on this desktop. History enumeration and actual Shell activation were verified separately. The live hold-off tests exercised both Release input and Stop now with a fixture worker. A worker-start warning remained in native history after eight seconds. A fixture worker emitted two case-variant read-only findings and an unrelated finding through the installed bridge. The client received all three findings. Windows retained one explanation for the read-only document and a separate notice for the unrelated finding. [Notification acceptance](../tools/test-desktop-notifications.ps1) · [Notification routing tests](../tests/SwAgent.Bridge.Tests/Tray/NotificationActionsTests.cs)

**F4, four fresh client sessions.** On Windows and Ubuntu, an isolated Debug dev install skipped registration and WSL provisioning. The actual tray window set up Claude Code and Codex on both platforms. Fresh client sessions on all four targets called `sw_status`. A registration-skipped dev update retained the targets. After tray Refresh, four fresh sessions resolved the updated 2.1.0 skill. Claude's local model fixture requested the skill through the client, and the Codex app-server probe read the skill selected by its discovery API. Client registration, sessions, shim and bridge were real. [Tray test](../tools/test-agent-setup.ps1) · [Session probe](../tools/test-agent-setup-session.py)

Selective removal of Ubuntu Codex preserved Ubuntu Claude, its launcher and unrelated configuration. Tests covered a missing CLI, a failed target followed by a successful one, retry, repeated removal, changed launchers, foreign owners, symbolic links, and process timeouts on Windows and Ubuntu. [Failure cases](../tools/test-agent-setup-failures.ps1) · [Launcher checks](../tools/test-agent-setup-launcher.sh)
