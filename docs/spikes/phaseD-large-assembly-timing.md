# Phase D large assembly timing

The acceptance runner uses two rectangular extrusions, a module and a rack in an empty, dedicated SolidWorks session. It saves all four documents in a fresh local directory, pins the SolidWorks PID and start time, and keeps the rack visible and active throughout the reads. A module has eight base-and-cap pairs. The rack has 16 modules and one direct occurrence of each part. The runner verifies 18 top-level occurrences and 274 resolved occurrences across all levels, with four unique open documents. It checks the original file and COM identities, update stamps, visibility, selections and active document after the reads, then closes only its own documents and compares the empty inventory and all three visibility defaults with the starting state.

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
