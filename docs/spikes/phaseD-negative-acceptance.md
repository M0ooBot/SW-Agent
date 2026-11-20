# Phase D supplemental negative acceptance

The Windows native shim called `sw_run_snippet` against SolidWorks 2026 revision 34.0.0,
PID 14944, started at 2026-11-20 04:35:27.1954633 UTC. The Debug Windows mirror was based
on `9423897`. Separate read and fixture workers shared the same reserved instance. The
fixture worker used its Host STA and operated on disposable models. The harness used
temporary checkpoints to make the two concurrent operations reproducible.

| Case | Trigger and observed result |
|---|---|
| Unresolved external component | SolidWorks created a native assembly with a saved external part on a temporary directory junction. The fixture worker checked the recorded dependency path, closed both documents, and disconnected the junction while checking the unchanged physical file identity. The public read returned `preflight_failed` with the assembly and unresolved component path. Its unique callback marker was absent. Restoring the junction and repeating the call on the same closed assembly reached the normal closed-target coverage refusal. |
| Surviving target edited during UI cleanup | The snippet used `Kit.Select.WithFeature` on the shaft's front plane to read a 0.020 m extrusion depth. At entry to the helper's restore step, after its measurement delegate returned, the fixture worker renamed that extrusion in memory. The helper returned, the snippet checked the measured depth and staged its value, and both parts survived the job. The public result was `verify_failed` with `inputChanged` naming the shaft. The live comparison and first-dirty notice both recorded the edit. |
| Final baseline comparison unavailable | The snippet staged a 100,000-character result and returned. The fixture worker closed the original, sole untitled target at the boundary between the callback and final comparison. The public result was `verify_failed` with `missingDocument` and `comparisonUnavailable`. The final scope could no longer resolve the original `doc:` target. |
| Unexpected document remained open | After a snippet staged a result and returned, the fixture worker opened a second prepared part at the final comparison boundary. The public result was `verify_failed` with `unexpectedDocument` and `inventoryChanged` naming that part. Both parts were still open when the result arrived and the owning worker closed them. |

Each negative result omitted both `value` and `fullResultPath`. A fresh worker verified
zero open documents and enabled visibility defaults for parts, assemblies and drawings
after both runs. The unexpected-document case tested an independently opened document.
The public closed-input refusal prevents exercise of the worker-owned hidden-open release
path through this entry point.

The local evidence folder is `C:/SwAgentBuild/d6-negative`. Its `harness.patch` applies
to a fresh mirror of `9423897` and contains the Debug fixture hooks and driver. Build
`src/SwAgent.Smoke` in Debug on Windows. The driver uses the Debug native shim from the
sibling `d6-assembly-timing-aot-debug` folder, the existing validated Spike 02 fixture,
and the reserved empty SolidWorks generation listed above. Run `python3 negative.py`
and `python3 negative.py stray` from the mirror through WSL. The Debug checkpoints
park the read worker while the independent fixture worker acts. The measured worker
runs the normal public preflight, helper cleanup, final comparison and response code.

| Local record | SHA-256 |
|---|---|
| `final.log` | `943cee319baeeef1c580504b95086798715e78a6b2be1c56ed19e603d43ff327` |
| `stray.log` | `3113c50f28ea133970027aeafe5f169da873b64886b6fbb24978d891274a0a0e` |
| `harness.patch` | `ca9682bffca7a2e8cac5d82c4b3e10a23a125ae2e26a6a2ffdd25f79756c1145` |
