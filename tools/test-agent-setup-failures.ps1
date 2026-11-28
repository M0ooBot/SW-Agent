<#
Exercise setup failures, retries, and selective removal after test-agent-setup.ps1
has set up four targets for a phasef4 Debug test instance.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [ValidatePattern('^phasef4[a-z0-9-]{1,23}$')] [string] $Instance,
    [string] $Distro = 'Ubuntu'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\install.ps1')
. (Join-Path $PSScriptRoot 'lib\claude.ps1')
. (Join-Path $PSScriptRoot 'lib\codex.ps1')

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$root = Join-Path $localAppData "SwAgentData-$Instance"
$app = Join-Path $localAppData "SwAgent-$Instance\app"
if (-not (Test-OwnedFolder $app)) { throw "Not a dev install: $app" }
$setup = Join-Path $app 'agent-setup\agent-setup.ps1'
$windowsPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
$homes = Join-Path $root 'cache\agent-setup\client-homes'
$codexHome = Join-Path $homes "wsl\$Distro\Codex"
if (-not (Test-Path (Join-Path $codexHome '.sw-agent-codex-test') -PathType Leaf)) {
    throw 'Run the four-target setup test first.'
}
$linuxRoot = (Invoke-Wsl $Distro @('wslpath', '-u', $root)).StdOut.Trim()
$helper = @('sh', "$linuxRoot/cache/agent-setup/dev-install-wsl.sh")
$linuxHome = "$linuxRoot/cache/agent-setup/client-homes/wsl/$Distro/Codex"
$claude = @{ Name = $Distro; Distro = $Distro; Prefix = $helper + @('--config-dir', "$linuxRoot/cache/agent-setup/client-homes/wsl/$Distro/Claude") }

function Invoke-SetupTest([string] $Action, [object[]] $Targets, [string] $Script = $setup) {
    $request = ConvertTo-Json -InputObject $Targets -Compress
    $result = Invoke-Process -FilePath $windowsPowerShell -Arguments @(
        '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'RemoteSigned', '-File', $Script,
        '-Action', $Action, '-Instance', $Instance
    ) -InputText $request
    if ($result.ExitCode -ne 0) { throw (Format-ProcessOutput $result) }
    foreach ($targetResult in ($result.StdOut | ConvertFrom-Json)) { $targetResult }
}

function Assert-Results($Results, [bool[]] $Expected) {
    if ($Results.Count -ne $Expected.Count) { throw "Unexpected result count: $($Results.Count)" }
    for ($index = 0; $index -lt $Expected.Count; $index++) {
        if ($Results[$index].Succeeded -ne $Expected[$index]) { throw ($Results[$index] | ConvertTo-Json) }
    }
}

$codexWsl = @{ Client = 'Codex'; Distro = $Distro }
$claudeWsl = @{ Client = 'Claude'; Distro = $Distro }
$claudeWin = @{ Client = 'Claude'; Distro = $null }
$codexWin = @{ Client = 'Codex'; Distro = $null }

$standIn = Join-Path $app ('agent-setup-fixture-' + [Guid]::NewGuid().ToString('N'))
try {
    Copy-Item -LiteralPath (Split-Path -Parent $setup) -Destination $standIn -Recurse
    # Keep bridge generation next to the staged fixture, but make this one locator
    # return no result regardless of the user's installed CLI paths.
    Add-Content -LiteralPath (Join-Path $standIn 'lib\codex.ps1') -Value "`nfunction Find-WindowsCodex { `$null }"
    $missing = @(Invoke-SetupTest Setup @($codexWin, $claudeWin) (Join-Path $standIn 'agent-setup.ps1'))
}
finally {
    if (Test-Path -LiteralPath $standIn) {
        $resolved = (Resolve-Path -LiteralPath $standIn).ProviderPath
        if ($resolved -cne $standIn) { throw "Unexpected fixture directory '$resolved'." }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
Assert-Results $missing @($false, $true)
if ($missing[0].Detail -notmatch 'CLI is unavailable') { throw $missing[0].Detail }
Write-Host 'Missing Windows Codex CLI left Windows Claude usable.'

$backup = $codexHome + '.before-fault-' + [Guid]::NewGuid().ToString('N')
[IO.Directory]::Move($codexHome, $backup)
try {
    [IO.File]::WriteAllText($codexHome, 'fault sentinel')
    $failure = @(Invoke-SetupTest Setup @($codexWsl, $claudeWsl, $codexWin))
    Assert-Results $failure @($false, $true, $true)
    if ([IO.File]::ReadAllText($codexHome) -ne 'fault sentinel') { throw 'WSL setup changed the blocking file.' }
}
finally {
    [IO.File]::Delete($codexHome)
    [IO.Directory]::Move($backup, $codexHome)
}
Assert-Results @(Invoke-SetupTest Setup @($codexWsl)) @($true)
Write-Host 'WSL Codex registration failed without affecting later targets, then succeeded on retry.'

$codex = @{ Name = $Distro; Distro = $Distro; Prefix = $helper + @('--codex-home', $linuxHome) }
$localMarket = "sw-agent-codex-$Instance"
$localClaude = "sw-agent-local-$Instance"
$unrelated = Join-Path $homes 'unrelated-marketplace'
$manifestDir = Join-Path $unrelated '.agents\plugins'
New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null
Write-TextFile (Join-Path $manifestDir 'marketplace.json') '{"name":"f4-unrelated","plugins":[]}'
$unrelatedWsl = "$linuxRoot/cache/agent-setup/client-homes/unrelated-marketplace"
Invoke-Codex $codex @('plugin', 'marketplace', 'add', $unrelatedWsl) | Out-Null
$config = Join-Path $codexHome 'config.toml'
if ([IO.File]::ReadAllText($config) -notmatch '(?m)^\[tui\]$') {
    [IO.File]::AppendAllText($config, "`n[tui]`nstatus_line = [`"model`"]`n")
}
$launcher = Invoke-Wsl $Distro @('sh', '-c', 'sha256sum "$HOME/.local/bin/$1"', 'sw-agent-test', "sw-agent-shim-$Instance")
if ($launcher.ExitCode -ne 0) { throw (Format-ProcessOutput $launcher) }

Assert-Results @(Invoke-SetupTest Remove @($codexWsl)) @($true)
Assert-Results @(Invoke-SetupTest Remove @($codexWsl)) @($true)
if ((Get-CodexMarketplace $codex $localMarket) -or -not (Get-CodexMarketplace $codex 'f4-unrelated') -or
    -not (Get-ClaudePlugin $claude "sw-agent@$localClaude") -or
    [IO.File]::ReadAllText($config) -notmatch 'status_line\s*=\s*\["model"\]') {
    throw 'Removal changed unrelated configuration or left SW-Agent Codex registered.'
}
$currentLauncher = Invoke-Wsl $Distro @('sh', '-c', 'sha256sum "$HOME/.local/bin/$1"', 'sw-agent-test', "sw-agent-shim-$Instance")
if ($currentLauncher.StdOut -cne $launcher.StdOut) { throw 'Selective removal changed the shared launcher.' }
Write-Host 'Repeated selective removal preserved the other marketplace, status line, Ubuntu Claude and shared launcher.'

Assert-Results @(Invoke-SetupTest Remove @($claudeWsl)) @($true)
Assert-Results @(Invoke-SetupTest Remove @($claudeWsl)) @($true)
$absent = Invoke-Wsl $Distro @('sh', '-c', 'test ! -e "$HOME/.local/bin/$1" && test ! -L "$HOME/.local/bin/$1"',
    'sw-agent-test', "sw-agent-shim-$Instance")
if ($absent.ExitCode -ne 0) { throw 'Removing the last WSL plugin did not remove its launcher.' }
Write-Host 'Repeated removal of the last WSL plugin left the launcher absent.'
