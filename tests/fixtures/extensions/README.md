# Worker-library qualification fixtures

Echo and Echo2 are disposable development copies for the X2 acceptance driver. Echo implements
the verified revision and coordinate fixtures and the worker failure cases. Echo2 loads a
different version of the same dependency from its own package after an optional pause.

Build them on Windows against the release reference assemblies or the controlled build of the
worker under test. Both fixtures target `net10.0`. The build obtains the SolidWorks 2024 interop
from `SwInteropDir` without embedding its types.

```powershell
$fixtureRoot = 'C:\SwAgentSpikes\x2-fixtures'
$fixtureRefs = 'C:\path\to\app\worker'
foreach ($name in @('echo', 'echo2')) {
    $version = if ($name -eq 'echo') { '1.0.0' } else { '2.0.0' }
    $source = "tests/fixtures/extensions/$name"
    dotnet build $source -c Release "-p:FixtureReferenceDir=$fixtureRefs" "-p:FixtureDependencyVersion=$version"
    if ($LASTEXITCODE -ne 0) { throw "Building the $name fixture failed." }
    $package = Join-Path $fixtureRoot $name
    $worker = Join-Path $package 'worker'
    New-Item -ItemType Directory -Force -Path $worker | Out-Null
    Copy-Item "$source/extension.json" $package
    Get-ChildItem "$source/bin/Release/net10.0" -Filter '*.Worker.dll' -File | Copy-Item -Destination $worker
    Copy-Item "$source/bin/Release/net10.0/Echo.Dependency.dll" $worker
}
```

Run `tools/e3-extension-jobs.py` with Windows Python and `pywin32`, a Debug app and shim, and the
PID and exact UTC start ticks of the disposable SolidWorks instance. Start with no open
documents. The driver uses a unique SW-Agent instance, its real tray confirmation, a pinned
worker, and two independently registered v2 services. Use `--crash-tests` in a separate run to
verify worker recovery and quarantine. Each run writes an evidence file at the path passed on
the command line.

The fixture manifest's front-end paths are declaration data for development jobs. A release job
requires the connection identity supplied by routed front-end launch in X5. Bridge unit tests
verify that the release lookup accepts only that identity and binds the registry's accepted
worker hashes even after a different digest is written into the package directory.

## X5 packaged Echo fixture

Build the Echo worker with the Windows commands above and build the FakeWorker front end.
From a Windows checkout, run:

```powershell
dotnet build tests/SwAgent.Bridge.FakeWorker -c Debug
python tools/package-echo-fixture.py tests/SwAgent.Bridge.FakeWorker/bin/Debug/net10.0-windows tests/fixtures/extensions/echo/bin/Release/net10.0 C:/SwAgentSpikes/x5-echo-package
```

The builder prints the digest of the deterministic archive. The default release exposes
`echo_add`, `echo_wait`, `echo_slow`, and `echo_revision`. Pass `--first-save` to include the
optional CAD write tool. The archive is a disposable local qualification fixture.

For the no-CAD qualification, use a verified installation of that archive in a fresh
dedicated instance named `x5echo` followed by 12 hexadecimal characters. The driver checks
the installed digest and starts the Debug bridge with an empty SolidWorks allow list. Pass
the directory with the Debug bridge, the path of the real Windows shim, the instance, the
digest reported by the builder, and a new JSON evidence path.

```powershell
python tools/e3-routed-echo.py $debugBridgeDirectory $windowsShimExe $instance $packageDigest $evidencePath
```

The driver measures the 40-second completion, sends a distinct call's cancellation, and
measures the one-minute deadline. It also checks simultaneous calls from distinct shim
sessions and verifies that the same front end serves another call after the deadline.
For a separate disposable CAD run, open Echo and call `echo_revision` with `model` set to
an explicit saved model path. The read-only tool submits the installed Echo worker entry
through its authenticated v2 service connection and polls the resulting job through completion.
