# Cross-app hidden-open probe

Build this Windows console probe from the SW-Agent build mirror and pass the compiled SW File Manager Core assembly.

```powershell
dotnet build C:/SwAgentBuild/phaseD-hidden-fm/SwFileManager.sln
dotnet run --project tests/HiddenOpenCooperationProbe -p:FileManagerCoreAssembly=C:/SwAgentBuild/phaseD-hidden-fm/src/SwFm.Core/bin/Debug/net8.0-windows/SwFm.Core.dll
```

It calls both products' hidden-open helpers on separate STAs against the same simulated session. It takes the real Windows named mutex and uses a test-only session identity for its recovery records. Run when neither product is opening a hidden document. No SolidWorks connection is used.
