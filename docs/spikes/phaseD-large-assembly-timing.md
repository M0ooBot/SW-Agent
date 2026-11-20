# Phase D large assembly timing

The acceptance runner uses two rectangular extrusions, a module and a rack in an empty, dedicated SolidWorks session. It saves all four documents in a fresh local directory, pins the SolidWorks PID and start time, and keeps the rack visible and active throughout the reads. A module has eight base-and-cap pairs. The rack has 16 modules and one direct occurrence of each part. The runner verifies 18 top-level occurrences and 274 resolved occurrences across all levels, with four unique open documents. It checks the original file and COM identities, update stamps, visibility, selections and active document after the reads, then closes only its own documents and compares the empty inventory and all three visibility defaults with the starting state.

The base extrusion measures 40 × 20 × 10 mm and the cap measures 20 × 12 × 4 mm. The modules use fixed component placements and carry no mates. This fixture exercises a nested assembly with a high occurrence count and four unique files.

## Reproduce on Windows

Build and run from a Windows checkout or Windows-side copy. Use an isolated, empty SolidWorks 2026 process with the default part and assembly templates configured. The runner creates and saves only its own scratch files. It uses the Debug bridge and worker so the pinned acceptance jobs are available, and the Windows Native AOT shim. Publish the shim after building Smoke, then copy it next to the Smoke executable.

```powershell
dotnet build src/SwAgent.Smoke/SwAgent.Smoke.csproj -c Debug
dotnet publish src/SwAgent.Shim/SwAgent.Shim.csproj -c Debug -r win-x64 -o <shim-output>
```

Call `SwAgent.Smoke.exe assembly-timing <pid> <start-iso-O> <new-timing-log>`. Use the dedicated process's Windows start time formatted with `ToUniversalTime().ToString('O')`. A run normally takes several minutes. Use `--reads-only` for a quicker timing comparison that omits full verification. `--idle-pairs` adds symmetric 75 ms intervals before both measurements and identifies that change in the log. The default uses consecutive requests.

## What the timers cover

- Cold query measures native shim request to parsed response for the first configuration query on each of five fresh workers, with the assembly already open. The timer starts after the worker reports ready and attached, which includes its normal compiler-server warm-up. Each worker log must show one cache miss and zero hits.
- Warm cached query uses the same configuration read and checks that the worker log reports 30 cache hits. Ordinary dedicated read uses `sw_references` with a transitive, non-searching dependency read. The runner interleaves those two workloads and alternates native MCP first versus direct COM first within each sample pair. The worker STA measures the equivalent early-bound COM work and builds the same result rows independently of Kit. The native MCP timer includes shim, bridge, queue, worker verification and result handling. Overhead is the paired difference, computed before median and p95. The baseline's debug transport sits outside its stopwatch.
- Full verification uses five runs of the production verified executor with the same COM configuration callback. Total worker STA time minus callback time includes dependency and inventory discovery, live and UI snapshots, write observation, the final comparison and cleanup. A separate production `sw_run_snippet` invocation measures end-to-end wall time for that read, including any polling.
- Use median and nearest-rank p95. Check p95 against 1,000 ms cold, 20 ms for warm cached overhead and 50 ms for ordinary overhead. The report includes individual samples and records any failure after the fixture is prepared.

## Windows verification

The runs used SolidWorks 2026 revision 34.0.0, Windows 11 build 26300 and a Windows Native AOT shim. The final run saved 302,179 bytes across four models. The two parts occupied 56,394 and 55,186 bytes, the module 65,748 bytes and the rack 124,851 bytes. The final checks preserved all four update stamps and matched the starting empty inventory, with part, assembly and drawing visibility all enabled.

| Final zero-gap run on 2026-11-20 | Samples | Median | P95 | Target |
|---|---:|---:|---:|---:|
| First query after worker ready | 5 | 176.24 ms | 192.27 ms | <1,000 ms |
| Warm cached query overhead | 30 | 31.02 ms | **48.29 ms** | <20 ms |
| Ordinary transitive references overhead | 30 | 22.39 ms | 27.11 ms | <50 ms |
| Full verified executor overhead | 5 | 26.38 s | 30.07 s | Measured separately |

The first query and dedicated read stayed inside their limits. The cached query missed its limit. Its median native MCP time was 45.63 ms, versus 13.38 ms for the same configuration rows through direct COM. The public verified snippet independently returned the configuration result with no findings in 27.86 s, including compilation and client polling. The earlier full run on a 303,285-byte replica also missed the cached limit at 28.53 ms median and 37.80 ms p95. Its full executor overhead was 26.94 s median and 27.36 s p95, and its actual verified snippet took 27.10 s.

The 30 diagnostic pairs on the STA measured the two cheap stamps together at 7.02 ms median and 9.49 ms p95. A separate full status refresh took 11.31 ms median and 13.70 ms p95. As requests arrive consecutively, the STA can still be serving the preceding job's required refresh. The timed query includes any such wait. The direct comparison starts its stopwatch after it reaches the STA.

An exact named lookup prototype avoided enumerating open documents for the common visible-target case. Its tight diagnostic measured 27.94 ms median and 36.95 ms p95 of cached-query overhead. With the same prototype and 75 ms of rest before each leg, the median fell to 15.88 ms and p95 remained 29.63 ms. The benchmark keeps the zero-gap acceptance criterion.

A second prototype, recorded in local commit `5078fa4`, reused the final ordinary-read stamp's count, active model and path for the job's timestamped status. It read the active configuration by the saved path and kept the standard refresh for a missing or stale sample. A separate disposable part reported its unsaved switch to `LiveOnlyAlternate`. After close, the saved file still reported `Default`. The same-worker zero-gap test measured 24.48 ms median and 35.18 ms p95 of cached-query overhead. A standalone status sample measured 4.17 ms median and 11.18 ms p95. [SOLIDWORKS GetActiveConfigurationName API](https://help.solidworks.com/2026/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.ISldWorks~GetActiveConfigurationName.html)

The bridge timing log reported zero queue wait and zero cached compile time to millisecond precision for the final zero-gap baseline and combined-status runs. Worker time outside its timed STA execution, compilation and serialization changed from 11 to 2 ms at the median and from 16 to 8 ms at p95. STA run time changed from 30 to 32 ms at the median and from 40 to 42 ms at p95. Bridge time beyond worker time held at 3 ms median and 4 ms p95. Sharing the status sample moves some work into the ordinary read and reduces the later wait. The remaining STA work and its variability still exceed the cached-query target on this fixture.

The worktree ships the benchmark and preserves the production read and status paths. The named-lookup prototype added a COM call on misses with little measured gain on hits. The combined-status prototype improved throughput while adding ordering and generation concerns and still missed the acceptance threshold. The warm cached target remains open. [Individual timing samples and fixture facts](phaseD-large-assembly-timing-samples.json)

## Repeat and owner decision

The unchanged candidate ran the full benchmark again after SolidWorks 2024 closed, using the reserved SolidWorks 2026 instance. The first query passed at 150.84 ms p95. Cached-query overhead was 31.11 ms median and 115.60 ms p95, with 27 of 30 calls at or above 20 ms. Ordinary reference-read overhead was 22.64 ms median and 61.22 ms p95, with three of 30 at or above 50 ms. The full verified snippet returned the expected rows in 26.90 s, and cleanup restored the empty session and all visibility defaults.

The owner accepted the phase with latency as a follow-up. Compare the end-to-end wait for representative queries and scripts during everyday CAD work with these measurements when deciding what to optimize.
