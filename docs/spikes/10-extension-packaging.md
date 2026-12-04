# SPEC/10 U5.2 portable extension packaging qualification

The local candidate used SW-Agent commit `77462f5c013f796a7cc33a20182e6efac7c15c45` on the integrated U3a base. Windows x64 built the unsigned SW-Agent 0.2.0 release with .NET SDK 10.0.404, Visual Studio Build Tools 2022 and Velopack 1.2.161. The author checks ran on Windows x64 and native Ubuntu 26.04 WSL Linux x64 using .NET SDK 10.0.404 and runtime 10.0.15. The WSL author console ran the extracted Windows fixture frontend through WSL interop. Validation used no CAD. The release was neither installed nor published.

## Author SDK acceptance

Each standalone author console referenced the SDK DLL from the release ZIP and called the public `Verify` and `PrepareArguments` APIs. The Gear Generator 0.4.0 preview passed package verification and sample argument checks for all five tools. Windows and WSL workbook arguments produced the same Windows path. The actual packaged frontend advertised the verified catalogue, read the workbook, and reported that path. The public argument API rejected the obsolete grant payload, and the frontend independently returned JSON-RPC `-32602` for it. The project-reference harness also passed on both platforms at `78447ad` and `d2a47db`.

| Input or candidate asset | SHA-256 |
| --- | --- |
| Gear Generator `gear-generator-0.4.0-dev.1.swext.zip`, sourced from `8a2558d` | `1d6ad6c5e8351fa05be414c9324fb81db82c079cec4d4128309b2b27f672e299` |
| `Reducer_12to1.xlsx` at Gear Generator `8a2558d` | `87e365ae76e60527c47c585d6821398e7cbc68ab6a600022588a6c733f7a119a` |
| `SwAgent.Extensions.Packaging.zip` | `a60035da2cba66883018a40a0637ce6494e654602a51968bcb0716258ab59547` |
| `SwAgent.Extensions.Packaging.dll` inside the SDK ZIP | `9b7eec15cf1a8d37dd171f245a2ab0e6cf2474f3fa159c3535efc24a32503461` |
| `SwAgentRelease-0.2.0-full.nupkg` | `5dcd15c7ab2c77719e6ca2351ef2e2907638b75c2bfa0bb9467a1f8649203e2b` |

The release script generated the installer, update feed, and 13 checksummed assets. The verifier matched every digest, found the packaging SDK in the application payload, and checked the separate ZIP's portable `net10.0` dependency graph and XML documentation. The SDK and Core DLLs in the author ZIP were byte-identical to the copies in the packaged application. The SDK assembly reports version `1.0.0.0`. The worker SDK and Kit DLLs had the expected identities and reference-assembly metadata, and each had matching XML documentation.

The first release attempt at `d2a47db` failed during Bridge restore with `NU1505`. SDK-generated self-contained runtime pack downloads duplicated Core's explicit imports. The final build collects the packs once, resolves the restore-selected package directories, and checks the two runtime manifests independently for managed assembly names. The first failure log remains under `C:\SwAgentBuild\spec10-packaging-d2a47db-evidence`.

## Windows build and verifier parity

The Windows `check.cmd` Debug build reported zero warnings and errors. Each suite exited zero.

| Suite | Passed | Skipped |
| --- | ---: | ---: |
| Core | 659 | 0 |
| Win32 | 62 | 0 |
| Host | 1,227 | 1 |
| Bridge | 1,437 | 9 |
| Shim | 524 | 3 |
| End-to-End | 26 | 0 |
| Total | 3,935 | 13 |

The Host, Bridge and Shim skips matched the previous integrated run. All 26 End-to-End cases ran here. The previous U1 logs explicitly skipped 19 of them because SolidWorks was running.

The Bridge suite's `ConsoleAndTrayVerifierAgreeOnTheSameZip` cases also passed in a focused rerun. The separate framework-dependent console loaded .NET Core, and the tray-side verifier ran with Windows Desktop available. Their matching reports accepted the valid Echo archive and refused the archive that shipped `PresentationFramework`. The comparison covered the tool definitions, digest, frontend command relative to each extraction root, and refusal details.

Hosted `build-and-test` and `wsl-launcher` passed on `77462f5`. The Gear Generator preview, the final release build, and the released-SDK author replays were local runs. [Hosted build and tests](https://github.com/M0ooBot/SW-Agent/actions/runs/47199939476/job/144588543555) · [Hosted WSL launcher](https://github.com/M0ooBot/SW-Agent/actions/runs/47199939476/job/144588542868)

## Evidence

Paths below are relative to `C:\SwAgentBuild\spec10-packaging-77462f5-evidence`.

| Receipt | SHA-256 |
| --- | --- |
| `check-console.log` | `1c11f2bd138ae69bd0d0f3a4e24688172098a62f2c27076a08871dcb5f1a3c78` |
| `windows-check-totals.json` | `fc281d0269d397289dbe69a19804be1f61fee2189b3110178bd6a53d8ab24ca5` |
| `console-and-tray-verifier-parity.log` | `0af54bdea4a1c277559dc176695437f2e791d9fb94cbd49e7bb826e06763f9ba` |
| `package-release.log` | `21e8210da9e8136d3c6a619cdd7d52ec63a81c830a93841e32031f826cf43c4b` |
| `sdk-assets.json` | `cbd7e71b980074ced565958fbce2ba85474fd5e9367bfb5eb4cc0c6257fe4948` |
| `reference-assembly-check.log` | `763449eedfcded8a30f68ff65e5b26391be8ca68d3ef0d824b19be1905ab4e24` |
| `author-windows.log` and `author-wsl.log` | `fee352e6edbffc9d57494286b6b214d2530b212cf879a4726fe070341e2ed183` |
| `installed-sdk-parity.json` | `05fb51a396b5dc9533071f584ae803f1e6f6f4c4a93e64b7bf9bdd2bfbf97251` |
| `release/SHA256SUMS.txt` | `44c933e306a132ff56cc3b35dda5a81ed220fd36cd32032e8b83a2b35f1e6238` |

## Rerun

From the pinned Windows source mirror and an x64 Visual Studio developer shell, run the normal release script with a fresh output directory and the knowledge ZIP whose digest matches `knowledge.pin`. To replay the project harness on either .NET host, give it the preview archive and workbook paths for that host. Keep the WSL inputs on `/mnt/c` so it can launch the Windows frontend.

```text
tools/package-release.ps1 -Version 0.2.0 -OutputDirectory <new-release-folder> -ReleaseNotes <local-notes> -KnowledgeZip <pinned-knowledge-zip>
dotnet run --project tests/SwAgent.Extensions.Packaging.Harness -- <preview-archive> <workbook>
```

For the author replay, copy the harness's `Program.cs` into a new `net10.0` console project outside this solution, extract the release's `SwAgent.Extensions.Packaging.zip` beside it, and reference `SwAgent.Extensions.Packaging.dll` from the extracted folder. Run the console with the same two arguments on both platforms. The local test wrappers and the PE metadata and ZIP validators are under `C:\SwAgentBuild\spec10-u5-2-prep`.
