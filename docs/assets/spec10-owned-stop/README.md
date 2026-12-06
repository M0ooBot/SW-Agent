# Owned stop desktop evidence

The native 96 and 144 DPI sequences show the live staged hold, full notification-area menu, cooperative stop wait, and Force stop confirmation. The approval driver opened the registered Explorer icon and invoked the three fixture buttons through Windows UI Automation. The capture manifest records the native DPI, window handle, and physical crop for each PNG. The separate result receipt records the bridge's cancellation result and termination of the disposable worker.

The 96 DPI run used the Windows development desktop. The 144 DPI run used a disposable Windows Server 2025 runner at 1920 × 1080. The hosted display receipt records the transition from 96 to 144 DPI and the workflow source revision. [Hosted capture run](https://github.com/M0ooBot/SW-Agent/actions/runs/47478205145)

## Reproduce

Run on a dedicated, unlocked Windows desktop with Explorer at the requested scale. Start a fresh test process for each scale. Run the following from a Windows PowerShell prompt at the repository root.

```powershell
$env:SWAGENT_OWNED_STOP_DRIVER = (Resolve-Path .\tools\capture-owned-stop.ps1).ProviderPath
$env:SWAGENT_OWNED_STOP_CAPTURE = Join-Path $env:TEMP ("swagent-f7-" + [guid]::NewGuid().ToString("N"))
$env:SWAGENT_OWNED_STOP_NATIVE_DPI = "96"
dotnet test --project tests/SwAgent.Bridge.Tests/SwAgent.Bridge.Tests.csproj -c Release -- --filter-class "*OwnedStopDesktopTests"
```

Repeat with `144` on a desktop scaled to 150%. The driver requires the exact requested DPI for all HWNDs and retains their native pixels. The test starts only the bridge's fake worker.
