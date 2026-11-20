# Hidden-open protocol process probe

On Windows, build one copy with the SW-Agent source and one with the SW File Manager source, then run both directions. This probe uses fake visibility and takes the real named mutex, so run it when neither product is opening a hidden document. The process-generation records use the probe's own PID and a test timestamp.

```powershell
dotnet build tests/HiddenOpenProtocolProbe -o C:/SwAgentBuild/probe-agent
dotnet build tests/HiddenOpenProtocolProbe -o C:/SwAgentBuild/probe-fm -p:ProtocolSource=C:/SwAgentBuild/phaseD-hidden-fm/src/SwFm.Core/Sw/HiddenOpenLock.cs
dotnet C:/SwAgentBuild/probe-agent/HiddenOpenProtocolProbe.dll C:/SwAgentBuild/probe-fm/HiddenOpenProtocolProbe.dll
dotnet C:/SwAgentBuild/probe-fm/HiddenOpenProtocolProbe.dll C:/SwAgentBuild/probe-agent/HiddenOpenProtocolProbe.dll
```
