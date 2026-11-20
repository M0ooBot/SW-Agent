# Cross-app hidden-open probe

Build this Windows console probe from the SW-Agent build mirror and pass the compiled SW File Manager Core assembly.

```powershell
dotnet build C:/SwAgentBuild/phaseD-hidden-fm/SwFileManager.sln
dotnet run --project tests/HiddenOpenCooperationProbe -p:FileManagerCoreAssembly=C:/SwAgentBuild/phaseD-hidden-fm/src/SwFm.Core/bin/Debug/net8.0-windows/SwFm.Core.dll
```

It calls both products' hidden-open helpers on separate STAs against the same simulated session. It takes the real Windows named mutex and uses a test-only session identity for its recovery records. Run when neither product is opening a hidden document. No SolidWorks connection is used.

A killed-worker run between returning from OpenDoc6 and recording its immediate inventory can leave an invisible orphan. Replay restores visibility defaults, names any disputed documents, and leaves them alone. Successful cleanup in an earlier run across that gap was not proof of ownership. Replay can close a document after a kill when the immediate inventory already recorded it as owned and a fresh close check still permits it.

The File Manager regression lets the first cleanup pass observe a component held by a visible document, then releases that holder while a second component closes. Against the original File Manager binary the next sweep closes the first component. Against the fixed binary the first component stays open.
