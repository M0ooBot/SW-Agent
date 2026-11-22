# Isolated process/file acceptance for the detached updater. Uses no real installation, task, pipe, or CAD.
[CmdletBinding()]
param([string] $NativeVpk)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('swagent-update-' + [Guid]::NewGuid().ToString('N'))
$originalLocalAppData = $env:LOCALAPPDATA
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$repository = Split-Path -Parent $PSScriptRoot
$testExe = Join-Path $fixture 'fixture.exe'

function Assert-Equal($expected, $actual, [string] $what) {
    if ($expected -cne $actual) { throw "${what}: expected '$expected', got '$actual'." }
}

function New-Layout([string] $name) {
    $env:LOCALAPPDATA = Join-Path $fixture $name
    $script:install = Join-Path $env:LOCALAPPDATA 'SwAgentRelease'
    $script:transaction = Join-Path $install '.sw-agent-update'
    $script:current = Join-Path $install 'current'
    $script:updates = Join-Path $env:LOCALAPPDATA 'SwAgentData\app-updates'
    $script:helper = Join-Path $transaction 'apply-release.ps1'
    $script:request = Join-Path $transaction 'request.json'
    $script:package = Join-Path $updates ('0' * 32 + '.nupkg')
    $script:result = Join-Path $updates 'activation-result'
    $script:trial = '1' * 32
    $script:launchLog = Join-Path $env:LOCALAPPDATA 'bridge-launched'
    $script:nativeLog = Join-Path $env:LOCALAPPDATA 'native-apply'
    foreach ($path in @($transaction, $current, $updates, (Join-Path $install 'packages'))) {
        [void][IO.Directory]::CreateDirectory($path)
    }
    Copy-Item -LiteralPath (Join-Path $repository 'src\SwAgent.Bridge\Updates\apply-release.ps1') -Destination $helper
    Copy-Item -LiteralPath $testExe -Destination (Join-Path $install 'Update.exe')
    Copy-Item -LiteralPath $testExe -Destination (Join-Path $current 'SwAgent.Bridge.exe')
    [IO.File]::WriteAllText((Join-Path $current 'generation'), 'previous')
}

function New-Bundle([string] $generation, [string] $version) {
    $archive = [IO.Compression.ZipFile]::Open($package, 'Create')
    try {
        $contents = @{
            'SwAgentRelease.nuspec' = "<package><metadata><id>SwAgentRelease</id><version>$version</version><channel>win</channel><mainExe>SwAgent.Bridge.exe</mainExe></metadata></package>"
            'lib/app/generation' = $generation
        }
        foreach ($path in $contents.Keys) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($path).Open())
            try { $writer.Write($contents[$path]) }
            finally { $writer.Dispose() }
        }
    }
    finally { $archive.Dispose() }
}

function New-Request([switch] $BadDigest) {
    $digest = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    if ($BadDigest) { $digest = '0' * 64 }
    $description = @{ Token = $trial; ParentPid = $PID; Version = '2.0.0'; Package = $package
        Sha256 = $digest; Size = (Get-Item -LiteralPath $package).Length } | ConvertTo-Json
    [IO.File]::WriteAllText($request, $description)
}

function Invoke-StableStart {
    & $powershell -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File (Join-Path $PSScriptRoot 'lib\start-release.ps1') -StartedByTask
}

function Expect-Bridge([string] $version) {
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    while (-not (Test-Path -LiteralPath $launchLog) -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
    }
    Assert-Equal $version ([IO.File]::ReadAllText($launchLog)) 'Bridge process generation'
}

function Pack-NativeFixture([string] $name, [string] $version, [string] $generation) {
    $payload = Join-Path $fixture ($name + '-payload')
    $output = Join-Path $fixture ($name + '-releases')
    [void][IO.Directory]::CreateDirectory($payload)
    Copy-Item -LiteralPath $testExe -Destination (Join-Path $payload 'SwAgent.Bridge.exe')
    [IO.File]::WriteAllText((Join-Path $payload 'generation'), $generation)
    $options = @('pack', '--packId', 'SwAgentRelease', '--packTitle', 'SW-Agent', '--packVersion', $version,
        '--packDir', $payload, '--mainExe', 'SwAgent.Bridge.exe', '--runtime', 'win-x64', '--channel', 'win',
        '--delta', 'None', '--shortcuts', 'None', '--skipVeloAppCheck', '--outputDir', $output)
    & $NativeVpk @options | Out-Host
    Assert-Equal 0 $LASTEXITCODE 'Native fixture packing'
    (Get-ChildItem -LiteralPath $output -File -Filter '*-full.nupkg' | Select-Object -First 1).FullName
}

function Install-NativeFixture([string] $versionPackage, [string] $nativeUpdater) {
    # Keep native Velopack confined to the scratch directory and disable ARP/shortcut registration.
    [IO.File]::WriteAllText((Join-Path $install '.portable'), '')
    Copy-Item -LiteralPath $nativeUpdater -Destination (Join-Path $install 'Update.exe') -Force
    $archive = [IO.Compression.ZipFile]::OpenRead($versionPackage)
    try {
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.StartsWith('lib/app/') -and $entry.Name) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $current $entry.Name), $true)
            }
        }
    }
    finally { $archive.Dispose() }
}

try {
    [void][IO.Directory]::CreateDirectory($fixture)
    $mock = Join-Path $fixture 'Fixture.cs'
    @'
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;

internal static class Fixture
{
    private static int Main(string[] args)
    {
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        string install = Path.Combine(local, "SwAgentRelease");
        string current = Path.Combine(install, "current");
        string generationPath = Path.Combine(current, "generation");
        string transaction = Path.Combine(install, ".sw-agent-update");
        string trialToken = Environment.GetEnvironmentVariable("SWAGENT_UPDATE_TRIAL");
        if (args.Length != 0 && args[0].StartsWith("--veloapp-", StringComparison.Ordinal))
            return 0;
        if (Path.GetFileName(Assembly.GetEntryAssembly().Location) == "Update.exe")
        {
            string generation;
            using (ZipArchive zip = ZipFile.OpenRead(args[Array.IndexOf(args, "--package") + 1]))
            using (StreamReader entry = new StreamReader(zip.GetEntry("lib/app/generation").Open()))
                generation = entry.ReadToEnd();
            File.WriteAllText(Path.Combine(local, "native-apply"), generation);
            File.WriteAllText(generationPath, generation);
            return 0;
        }
        string active = File.ReadAllText(generationPath);
        if (trialToken != null)
        {
            if (active == "bad-candidate")
            {
                string bin = Path.Combine(local, "SwAgentData", "bin");
                Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin, "SwAgent.Shim.exe"), "incompatible candidate shim");
                File.WriteAllText(Path.Combine(local, "SwAgentData", "tools.json"), "incompatible candidate tools");
                File.WriteAllText(Path.Combine(transaction, "pipe-opened"), "mock trial opened its pipe before startup failure");
                return 21;
            }
            using (Process process = Process.GetCurrentProcess())
            {
                string witness = String.Format(CultureInfo.InvariantCulture, "{0} {1} {2}", trialToken,
                    process.Id, process.StartTime.ToUniversalTime().Ticks);
                string ready = Path.Combine(transaction, "ready");
                File.WriteAllText(ready + ".tmp", witness);
                File.Move(ready + ".tmp", ready);
            }
            for (int retry = 0; retry < 300 && File.Exists(Path.Combine(transaction, "request.json")); retry++)
                Thread.Sleep(100);
        }
        File.WriteAllText(Path.Combine(local, "bridge-launched"), active);
        return 0;
    }
}
'@ | Set-Content -LiteralPath $mock -Encoding UTF8
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo /target:winexe /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/out:$testExe" $mock
    Assert-Equal 0 $LASTEXITCODE 'Mock compilation'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.IO.Compression

    New-Layout 'staged'
    [IO.File]::WriteAllText($package, 'unapproved')
    Invoke-StableStart
    Assert-Equal 0 $LASTEXITCODE 'Staged package startup'
    Expect-Bridge 'previous'
    Assert-Equal $false (Test-Path -LiteralPath $nativeLog) 'No native apply without a request'

    New-Layout 'digest'
    New-Bundle 'unverified' '2.0.0'
    New-Request -BadDigest
    & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
    Assert-Equal 1 $LASTEXITCODE 'Invalid digest refusal'
    Expect-Bridge 'previous'
    Assert-Equal $false (Test-Path -LiteralPath $nativeLog) 'No native apply after bad digest'

    New-Layout 'wrong-version'
    New-Bundle 'unverified' '3.0.0'
    New-Request
    & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
    Assert-Equal 1 $LASTEXITCODE 'Valid digest with different bundle version'
    Expect-Bridge 'previous'
    Assert-Equal $false (Test-Path -LiteralPath $nativeLog) 'No native apply with wrong bundle identity'

    New-Layout 'success'
    New-Bundle 'candidate' '2.0.0'
    New-Request
    & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
    Assert-Equal 0 $LASTEXITCODE 'Successful activation'
    Expect-Bridge 'candidate'
    Assert-Equal 'candidate' ([IO.File]::ReadAllText($nativeLog)) 'Native selected package'
    Assert-Equal $false (Test-Path -LiteralPath $request) 'Successful transaction cleared'

    New-Layout 'startup-failed'
    $stableBin = Join-Path $env:LOCALAPPDATA 'SwAgentData\bin'
    [void][IO.Directory]::CreateDirectory($stableBin)
    $stableShim = Join-Path $stableBin 'SwAgent.Shim.exe'
    $tools = Join-Path $env:LOCALAPPDATA 'SwAgentData\tools.json'
    [IO.File]::WriteAllText($stableShim, 'previous compatible shim')
    [IO.File]::WriteAllText($tools, 'previous tools')
    $shimDigest = (Get-FileHash -LiteralPath $stableShim).Hash
    $toolsDigest = (Get-FileHash -LiteralPath $tools).Hash
    New-Bundle 'bad-candidate' '2.0.0'
    New-Request
    & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
    Assert-Equal 1 $LASTEXITCODE 'Candidate startup failure'
    Expect-Bridge 'previous'
    Assert-Equal 'previous' ([IO.File]::ReadAllText((Join-Path $current 'generation'))) 'Previous release restored'
    Assert-Equal $false (Test-Path -LiteralPath $request) 'Failed transaction cleared'
    Assert-Equal $true (Test-Path -LiteralPath (Join-Path $transaction 'pipe-opened')) 'Trial progressed into startup before failing'
    Assert-Equal $shimDigest (Get-FileHash -LiteralPath $stableShim).Hash 'Exactly restored stable shim'
    Assert-Equal $toolsDigest (Get-FileHash -LiteralPath $tools).Hash 'Exactly restored stable tools'
    if ([IO.File]::ReadAllText($result) -notlike '*previous release is active*') { throw 'Missing rollback outcome.' }

    New-Layout 'interrupted'
    New-Bundle 'unapproved' '2.0.0'
    New-Request
    $rootSnapshot = Join-Path $transaction 'surfaces\root'
    [void][IO.Directory]::CreateDirectory($rootSnapshot)
    Copy-Item -LiteralPath (Join-Path $install 'Update.exe') -Destination $rootSnapshot
    $stableBin = Join-Path $env:LOCALAPPDATA 'SwAgentData\bin'
    [void][IO.Directory]::CreateDirectory($stableBin)
    $stableShim = Join-Path $stableBin 'SwAgent.Shim.exe'
    [IO.File]::WriteAllText($stableShim, 'partly installed candidate shim')
    [IO.File]::WriteAllText((Join-Path $transaction 'surfaces\SwAgent.Shim.exe'), 'previous shim')
    [IO.Directory]::Move($current, (Join-Path $transaction 'previous'))
    [IO.File]::WriteAllText((Join-Path $transaction 'swapping'), $trial)
    # Simulate the trial and original helper having exited with the provisioning process still alive.
    $provision = Join-Path $fixture 'provision.ps1'
    @'
$root = Join-Path $env:LOCALAPPDATA 'SwAgentRelease\.sw-agent-update'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$mutex = [Threading.Mutex]::new($false, "Local\SwAgent.ReleaseStartup.SwAgent-Bridge-$sid")
try {
    if (-not $mutex.WaitOne(5000)) { exit 1 }
    [IO.File]::WriteAllText((Join-Path $root 'provisioning'), '')
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (-not [IO.File]::Exists((Join-Path $root 'aborting')) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    if (-not [IO.File]::Exists((Join-Path $root 'aborting'))) { exit 2 }
    Start-Sleep -Milliseconds 500
    [IO.File]::WriteAllText((Join-Path $env:LOCALAPPDATA 'SwAgentData\bin\SwAgent.Shim.exe'), 'late candidate write')
}
finally { $mutex.Dispose() }
'@ | Set-Content -LiteralPath $provision -Encoding UTF8
    $orphan = Start-Process -FilePath $powershell -ArgumentList @('-NoProfile', '-NonInteractive', '-File', ('"' + $provision + '"')) -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while (-not [IO.File]::Exists((Join-Path $transaction 'provisioning')) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    Assert-Equal $true ([IO.File]::Exists((Join-Path $transaction 'provisioning'))) 'Orphan provisioning owns its lease'
    Invoke-StableStart
    Assert-Equal 0 $LASTEXITCODE 'Interrupted swap recovery'
    Assert-Equal $true ($orphan.WaitForExit(2000)) 'Orphan provisioning finished before restore'
    Assert-Equal 0 $orphan.ExitCode 'Orphan provisioning observed recovery fence'
    Expect-Bridge 'previous'
    Assert-Equal 'previous shim' ([IO.File]::ReadAllText($stableShim)) 'Rollback restores the shim after the last candidate write'
    Assert-Equal $false (Test-Path -LiteralPath $nativeLog) 'Recovery did not retry native apply'
    Assert-Equal $false (Test-Path -LiteralPath $request) 'Interrupted transaction cleared'
    'PASS: staged package, invalid digest, rejected foreign identity, activation, rollback, interrupted swap recovery'

    if ($NativeVpk) {
        $env:LOCALAPPDATA = $originalLocalAppData
        $NativeVpk = [IO.Path]::GetFullPath($NativeVpk)
        $native = (Get-ChildItem -LiteralPath (Join-Path (Split-Path -Parent $NativeVpk) '.store') -Recurse -File -Filter 'update_x64.exe' |
            Select-Object -First 1).FullName
        $previous = Pack-NativeFixture 'previous' '1.0.0' 'previous'
        $candidate = Pack-NativeFixture 'candidate' '2.0.0' 'candidate'
        $failed = Pack-NativeFixture 'failed' '2.0.0' 'bad-candidate'

        New-Layout 'native-success'
        Install-NativeFixture $previous $native
        Copy-Item -LiteralPath $candidate -Destination $package
        New-Request
        & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
        Assert-Equal 0 $LASTEXITCODE 'True native Velopack activation'
        Expect-Bridge 'candidate'

        New-Layout 'native-failure'
        Install-NativeFixture $previous $native
        Copy-Item -LiteralPath $failed -Destination $package
        New-Request
        & $powershell -NoProfile -NonInteractive -File $helper -Apply -Token $trial
        Assert-Equal 1 $LASTEXITCODE 'True native Velopack rollback'
        Expect-Bridge 'previous'
        Assert-Equal $true (Test-Path -LiteralPath (Join-Path $transaction 'pipe-opened')) 'Native swap reached trial before the failure'
        Assert-Equal $false (Test-Path -LiteralPath $request) 'Native rollback cleared its transaction'
        'PASS: actual native Velopack apply and rollback in disposable portable fixtures'
    }
}
finally {
    $env:LOCALAPPDATA = $originalLocalAppData
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
}
