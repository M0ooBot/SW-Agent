# E1 write preflight with dirty and unloaded dependencies

On 2026-11-20, a Windows MCP client called the packaged `set-closed-part-dimension` through the real shim, bridge, and worker. The bridge was pinned to a disposable SolidWorks 2026 SP0 process on each run. The deployed package was `2.2.0-e1.6`, with manifest SHA-256 `91a27810f9a2dca6f6ba23d21f1f29ff7ca55212861f4efb7d223274a252e682`.

The test worker built each fixture on its STA. The two saved files went in separate directories to distinguish a dependency refusal from a check on an open file in the target's directory. The baseline on `2022f74` safely refused each request. The dirty case reported a generic external dependency. The suppressed and lightweight cases reported unverified ownership of each open assembly.

On `7c8e298`, the same public calls refused during preflight with both affected paths, the live state, and the SolidWorks PID. The second fixture process was PID 81096, generation `2026-11-20T22:08:45.3254138Z`.

| Case | Change ID | Observed state and refusal |
|---|---|---|
| Closed derived part and dirty source | `c_01M7XG589BYGQXHGX1ZRH8JQMS` | The closed part's on-disk reference inventory named the visible source. The source kept its unsaved 12 mm extrusion and dirty flag. The refusal named the target and the dirty dependency. |
| Closed part under a visible assembly as a suppressed component | `c_01M7XG5JRA3SQ5ADXSA14M04Q2` | `GetSuppression2` returned 0 and `GetModelDoc2` returned null. The refusal named the closed target, owning assembly and suppressed state. |
| Closed part under a visible assembly as a lightweight component | `c_01M7XG5T1BCEN7YE0N713CR5VH` | `GetSuppression2` returned 1 and `GetModelDoc2` returned null. The refusal named the closed target, owning assembly and lightweight state. |

The NTFS volume and file IDs, SHA-256 values, saved references, open document inventory and component state matched before and after every refusal. The test closed its fixtures and exited the disposable process. Opening an assembly directly with lightweight-load flags raised the SOLIDWORKS CAM error dialog in an earlier fixture attempt. Loading the assembly resolved and then converting the component to lightweight provided the completed proof.

The worker treats an unloaded component's as-saved path as positive ownership evidence when it matches the target or a watched file. The general refusal for incomplete assembly ownership remains in force. [SOLIDWORKS component path semantics](https://help.solidworks.com/2023/English/api/sldworksapi/SolidWorks.Interop.sldworks~SolidWorks.Interop.sldworks.IComponent2~GetPathName.html)

The transcripts, full process and file identities, hashes and reports are under `C:\SwAgentSpikes\e1-dependency-proof\isolated-baseline` and `C:\SwAgentSpikes\e1-dependency-proof\precise-rerun`. The temporary Windows driver and fixture source patch are retained together under `C:\SwAgentSpikes\e1-dependency-proof`.
