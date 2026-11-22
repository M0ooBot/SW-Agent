[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [ValidateSet('Discover', 'Setup', 'Refresh', 'Remove')] [string] $Action,
    [string] $Instance,
    [string] $RequestJson
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\install.ps1')
. (Join-Path $PSScriptRoot 'lib\claude.ps1')
. (Join-Path $PSScriptRoot 'lib\codex.ps1')

if ($Instance -and $Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,31}$') { throw 'Invalid SW-Agent instance name.' }
$suffix = if ($Instance) { "-$Instance" } else { '' }
$dataRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData$suffix"
$pluginRoot = Join-Path $dataRoot 'plugin'
$workDir = Join-Path $dataRoot 'cache\agent-setup'
$launcherName = "sw-agent-shim$suffix"

# A tray process may outlive an installation that added its CLI to PATH.
try {
    $env:Path = @(
        $env:Path
        [Environment]::GetEnvironmentVariable('Path', 'Machine')
        [Environment]::GetEnvironmentVariable('Path', 'User')
    ) -join ';'
    $pathIssue = $null
}
catch { $pathIssue = "Could not refresh PATH. $($_.Exception.Message)" }

$wslIssue = $null
try { $distros = Get-WslDistros }
catch {
    $distros = [pscustomobject] @{ Names = @() }
    $wslIssue = "WSL discovery failed. $($_.Exception.Message)"
}

if ($Action -eq 'Discover') {
    $issues = [System.Collections.Generic.List[string]]::new()
    if ($wslIssue) { $issues.Add($wslIssue) }
    if ($pathIssue) { $issues.Add($pathIssue) }
    $targets = @(
        try { if (Find-WindowsClaude) { @{ Client = 'Claude'; Distro = $null } } }
        catch { $issues.Add("Could not check Claude Code on Windows. $($_.Exception.Message)") }
        try { if (Find-WindowsCodex) { @{ Client = 'Codex'; Distro = $null } } }
        catch { $issues.Add("Could not check Codex on Windows. $($_.Exception.Message)") }

        # Feed the installer's locator to sh directly. Discovery doesn't stage files,
        # invoke the client binaries, or require that Windows drives be mounted in WSL.
        $helper = $null
        if ($distros.Names.Count -gt 0) {
            try { $helper = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'dev-install-wsl.sh')).Replace("`r`n", "`n") }
            catch { $issues.Add("Could not read the WSL discovery helper. $($_.Exception.Message)") }
        }
        $deadline = [datetime]::UtcNow.AddSeconds(30)
        foreach ($distro in @($distros.Names | Sort-Object)) {
            if (-not $helper) { break }
            try {
                if ([datetime]::UtcNow -ge $deadline) {
                    $issues.Add('WSL discovery timed out before checking all distros.')
                    break
                }
                $distroDeadline = [datetime]::UtcNow.AddSeconds(10)
                if ($deadline -lt $distroDeadline) { $distroDeadline = $deadline }
                $located = Invoke-Wsl $distro @('sh', '-s', '--', 'discover-clients') -InputText $helper -Deadline $distroDeadline
                if ($located.ExitCode -ne 0) { throw (Format-ProcessOutput $located) }
                foreach ($client in @('Claude', 'Codex')) {
                    if ($client -cin ($located.StdOut -split '\r?\n')) { @{ Client = $client; Distro = $distro } }
                }
            }
            catch { $issues.Add("Could not check WSL distro '$distro'. $($_.Exception.Message)") }
        }
    )
    [ordered] @{ Targets = $targets; Issues = $issues.ToArray() } | ConvertTo-Json -Compress
    return
}

# The GUI supplies only selected client/platform pairs. Debug instances use distinct client
# homes even when those pairs were skipped during the dev install.
function Get-ClientSide($Target, [switch] $Inspect) {
    $client = [string] $Target.Client
    $distro = [string] $Target.Distro
    if ($client -cnotin @('Claude', 'Codex')) { throw 'Unknown agent client.' }
    $isCodex = $client -eq 'Codex'
    $market = if ($isCodex) { "sw-agent-codex$suffix" } else { "sw-agent-local$suffix" }
    $platform = if ($distro) { 'wsl' } else { 'windows' }
    $sideName = if ($isCodex) { "codex-$platform" } else { $platform }
    $windowsDir = Join-Path $pluginRoot $sideName
    $side = @{
        WorkingDirectory = $workDir; Deadline = [datetime]::UtcNow.AddSeconds(40)
        Name = if ($distro) { $distro } else { 'Windows' }
        Client = $client; Key = $sideName; Market = $market; PluginId = "sw-agent@$market"
        WindowsDir = $windowsDir; Dir = $windowsDir; Environment = @{}
    }

    if ($distro) {
        if ($distro -cnotin $distros.Names) {
            throw "WSL distro '$distro' is unavailable. $wslIssue"
        }
        $root = Invoke-Wsl $distro @('wslpath', '-u', $dataRoot) -Deadline $side.Deadline
        $path = $root.StdOut.Trim().TrimEnd('/')
        if ($root.ExitCode -ne 0 -or $path -cnotmatch '^/[^\r\n]+$') {
            throw "Could not resolve the SW-Agent data directory in $distro. $(Format-ProcessOutput $root)"
        }
        $side.Distro = $distro
        $side.WslRoot = $path
        $side.Dir = "$path/plugin/$sideName"
        $side.Helper = @('sh', "$path/cache/agent-setup/dev-install-wsl.sh")
        $side.Prefix = $side.Helper + @('--workspace', "$path/cache/agent-setup")
        if ($Instance) {
            $clientHome = "$path/cache/agent-setup/client-homes/wsl/$distro/$client"
            $side.Prefix += @($(if ($isCodex) { '--codex-home' } else { '--config-dir' }), $clientHome)
        }
        $located = Invoke-Wsl $distro ($side.Helper + "locate-$($client.ToLowerInvariant())") -Deadline $side.Deadline
        if ($Inspect -and $located.ExitCode -eq 3) { return }
        if ($located.ExitCode -ne 0) { throw "$client CLI is unavailable in $distro. $(Format-ProcessOutput $located)" }
        if ($Instance -and $isCodex -and -not $Inspect) {
            $initialized = Invoke-Wsl $distro ($side.Prefix + 'init-codex-test-home') -Deadline $side.Deadline
            if ($initialized.ExitCode -ne 0) { throw (Format-ProcessOutput $initialized) }
        }
    }
    elseif ($isCodex) {
        $codex = Find-WindowsCodex
        if (-not $codex) { throw 'Codex CLI is unavailable on Windows.' }
        $side.Exe = $codex.Exe
        $side.Arguments = $codex.Arguments
        if ($Instance) {
            $side.Environment.CODEX_HOME = Join-Path $workDir 'client-homes\windows\Codex'
            Initialize-CodexTestHome $side.Environment.CODEX_HOME
        }
    }
    else {
        $side.Exe = Find-WindowsClaude
        if (-not $side.Exe) { throw 'Claude Code CLI is unavailable on Windows.' }
        if ($Instance) { $side.Environment.CLAUDE_CONFIG_DIR = Join-Path $workDir 'client-homes\windows\Claude' }
    }
    $side
}

function Get-SetupMarketplace($Side) {
    if ($Side.Client -eq 'Claude') {
        $entry = Get-ClaudeMarketplace $Side $Side.Market
        if ($entry) {
            $path = if ($entry.PSObject.Properties['path']) { [string] $entry.path } else { $entry.source }
            @{ IsLocal = $entry.source -eq 'directory'; Path = $path }
        }
    }
    else {
        $entry = Get-CodexMarketplace $Side $Side.Market
        if ($entry) {
            # Codex's list returns the active root, including for Git/remote sources.
            # Only the exact generated directory can belong to this installation.
            @{ IsLocal = $true; Path = $entry.root }
        }
    }
}

function Assert-SetupMarketplaceOwner($Side, $Marketplace) {
    if ($Marketplace -and (-not $Marketplace.IsLocal -or -not (Test-SameMarketplacePath $Side $Marketplace.Path))) {
        throw "Marketplace '$($Side.Market)' is already configured from '$($Marketplace.Path)'."
    }
}

function Install-SetupLauncher($Side) {
    # Both clients run the same launcher. Its template is instance-specific and points to the
    # stdio shim that the dev installer already installed.
    $file = 'launcher-' + [Guid]::NewGuid().ToString('N') + '.sh'
    $local = Join-Path $workDir $file
    try {
        Write-TextFile $local (Expand-WslTemplate (Join-Path $PSScriptRoot 'sw-agent-shim.sh') $Side.WslRoot)
        $result = Invoke-Wsl $Side.Distro ($Side.Helper + @('ensure-launcher', "$($Side.WslRoot)/cache/agent-setup/$file", $launcherName,
            "$($Side.WslRoot)/cache/dev-install/launcher-$($Side.Distro).sh",
            "$($Side.WslRoot)/cache/agent-setup/launcher-receipts/$($Side.Distro)")) -Deadline $Side.Deadline
        if ($result.ExitCode -ne 0) { throw "Could not install the WSL launcher. $(Format-ProcessOutput $result)" }
    }
    finally {
        if ([IO.File]::Exists($local)) { [IO.File]::Delete($local) }
    }
}

function Remove-SetupPlugin($Side) {
    $marketplace = Get-SetupMarketplace $Side
    Assert-SetupMarketplaceOwner $Side $marketplace
    # A matching local marketplace is the ownership record, including when registration failed
    # after marketplace add. The plugin is removed first so a failed uninstall can be retried.
    # A missing marketplace with a remaining plugin cannot be attributed to this installation.
    if (-not $marketplace) { return "No local SW-Agent marketplace is registered here." }
    if ($Side.Client -eq 'Claude') {
        if (Get-ClaudePlugin $Side $Side.PluginId) {
            Invoke-Claude $Side @('plugin', 'uninstall', $Side.PluginId, '--scope', 'user', '--keep-data') | Out-Null
            if (Get-ClaudePlugin $Side $Side.PluginId) { throw 'Claude Code still lists the plugin in user scope.' }
        }
        # Claude marketplace remove affects plugins of this marketplace. If someone registered
        # its plugin in another scope, preserve it and leave the shared marketplace in place.
        $remaining = @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'list', '--json')).StdOut 'claude plugin list --json')
        if (@($remaining | Where-Object { $_.id.EndsWith('@' + $Side.Market, [StringComparison]::Ordinal) }).Count -gt 0) {
            return 'Removed the user-scope plugin. The marketplace is still used by another scope.'
        }
        Invoke-Claude $Side @('plugin', 'marketplace', 'remove', $Side.Market, '--scope', 'user') | Out-Null
        if (Get-SetupMarketplace $Side) { return 'Removed the user-scope plugin and marketplace declaration. Another declaration remains.' }
    }
    else {
        $listArgs = @('plugin', 'list', '--marketplace', $Side.Market, '--json')
        $remaining = ConvertFrom-JsonOutput (Invoke-Codex $Side $listArgs).StdOut 'codex plugin list --json'
        if (@($remaining.installed | Where-Object { $_.pluginId -ceq $Side.PluginId }).Count -gt 0) {
            Invoke-Codex $Side @('plugin', 'remove', $Side.PluginId, '--json') | Out-Null
            $remaining = ConvertFrom-JsonOutput (Invoke-Codex $Side $listArgs).StdOut 'codex plugin list --json'
            if (@($remaining.installed | Where-Object { $_.pluginId -ceq $Side.PluginId }).Count -gt 0) {
                throw 'Codex still lists the plugin after removal.'
            }
        }
        if (@($remaining.installed).Count -gt 0) { return 'Removed the plugin. The marketplace is still used by another plugin.' }
        Invoke-Codex $Side @('plugin', 'marketplace', 'remove', $Side.Market) | Out-Null
    }
    if (Get-SetupMarketplace $Side) { throw 'The client still lists the local SW-Agent marketplace.' }
    'Removed the SW-Agent plugin and marketplace. Open a new session.'
}

function Test-SetupLauncherInUse($Side) {
    if (Get-SetupMarketplace $Side) { return $true }
    if ($Side.Client -eq 'Claude') {
        $plugins = @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'list', '--json')).StdOut 'claude plugin list --json')
        return [bool] @($plugins | Where-Object { $_.id.EndsWith('@' + $Side.Market, [StringComparison]::Ordinal) }).Count
    }
    $list = ConvertFrom-JsonOutput (Invoke-Codex $Side @('plugin', 'list', '--json')).StdOut 'codex plugin list --json'
    return [bool] @($list.installed | Where-Object { $_.pluginId.EndsWith('@' + $Side.Market, [StringComparison]::Ordinal) }).Count
}

function Remove-UnusedSetupLauncher($Side) {
    if (-not $Side.ContainsKey('Distro')) { return }
    $otherClient = if ($Side.Client -eq 'Claude') { 'Codex' } else { 'Claude' }
    $Side.Deadline = [datetime]::UtcNow.AddSeconds(40)
    if (Test-SetupLauncherInUse $Side) { return }
    $other = Get-ClientSide @{ Client = $otherClient; Distro = $Side.Distro } -Inspect
    if ($other) {
        if (Test-SetupLauncherInUse $other) { return }
    }
    else {
        # An uninstalled CLI can leave its configuration behind. If that side was
        # generated, keep its launcher because the registration cannot be checked.
        $configPath = Join-Path $pluginRoot 'generate.json'
        if (Test-Path -LiteralPath $configPath) {
            $config = Read-JsonFile $configPath
            $property = if ($otherClient -eq 'Claude') { 'wsl' } else { 'codexWsl' }
            $sideConfig = $config.PSObject.Properties[$property]
            if ($sideConfig -and $sideConfig.Value) {
                return "Kept the WSL launcher because the $otherClient registration could not be checked."
            }
        }
    }
    $Side.Deadline = [datetime]::UtcNow.AddSeconds(15)
    $result = Invoke-Wsl $Side.Distro ($Side.Helper + @('remove-launcher', $launcherName,
        "$($Side.WslRoot)/cache/dev-install/launcher-$($Side.Distro).sh",
        "$($Side.WslRoot)/cache/agent-setup/launcher-receipts/$($Side.Distro)")) -Deadline $Side.Deadline
    if ($result.ExitCode -ne 0) { throw "Could not clean up the WSL launcher. $(Format-ProcessOutput $result)" }
    $result.StdOut.Trim()
}

New-Item -ItemType Directory -Path $workDir -Force | Out-Null
$lock = [IO.File]::Open((Join-Path $workDir 'operation.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    New-Item -ItemType Directory -Path (Join-Path $workDir 'launcher-receipts') -Force | Out-Null
    Write-TextFile (Join-Path $workDir 'dev-install-wsl.sh') ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'dev-install-wsl.sh')))
    # Start the native client CLIs from a bridge-owned empty directory, independent of any
    # project working directory that happened to start this bridge.
    Push-Location $workDir
    try {
        if (-not $RequestJson) { $RequestJson = [Console]::In.ReadToEnd() }
        $targets = ConvertFrom-Json $RequestJson
        $results = foreach ($target in $targets) {
            [ordered] @{ Client = $target.Client; Distro = $target.Distro; Succeeded = $false; Detail = ''; Side = $null }
        }
        foreach ($result in $results) {
            try {
                $result.Side = Get-ClientSide $result
                if ($Action -eq 'Remove') {
                    $result.Detail = Remove-SetupPlugin $result.Side
                    $cleanup = Remove-UnusedSetupLauncher $result.Side
                    if ($cleanup) { $result.Detail += " $cleanup" }
                    $result.Succeeded = $true
                }
                else {
                    $marketplace = Get-SetupMarketplace $result.Side
                    Assert-SetupMarketplaceOwner $result.Side $marketplace
                }
            }
            catch { $result.Detail = $_.Exception.Message }
        }

        $pending = @($results | Where-Object { -not $_.Detail })
        if ($pending.Count -gt 0) {
            try {
                if (-not (Test-Path -LiteralPath (Join-Path $dataRoot 'bin\SwAgent.Shim.exe') -PathType Leaf)) {
                    throw 'The SW-Agent shim is missing. Repair SW-Agent and try again.'
                }
                $configPath = Join-Path $pluginRoot 'generate.json'
                $config = if (Test-Path -LiteralPath $configPath) {
                    Read-JsonFile $configPath
                }
                else { [pscustomobject] @{ windows = $false; wsl = $null } }
                foreach ($result in $pending) {
                    $side = $result.Side
                    if ($side.Key -eq 'wsl') {
                        if (-not $config.wsl) { $config.wsl = [ordered] @{ dataRoot = $side.WslRoot } }
                    }
                    else {
                        $prop = @{ windows = 'windows'; 'codex-windows' = 'codexWindows'; 'codex-wsl' = 'codexWsl' }[$side.Key]
                        $config | Add-Member -NotePropertyName $prop -NotePropertyValue $true -Force
                    }
                }
                New-Item -ItemType Directory -Path $pluginRoot -Force | Out-Null
                Write-PluginGenerationConfig $configPath $config
                $arguments = @('--generate-plugin')
                if ($Instance) { $arguments += @('--instance', $Instance) }
                $generation = Invoke-Process -FilePath (Join-Path (Split-Path -Parent $PSScriptRoot) 'SwAgent.Bridge.exe') -Arguments $arguments -Deadline ([datetime]::UtcNow.AddMinutes(6))
            }
            catch { foreach ($result in $pending) { $result.Detail = $_.Exception.Message } }

            foreach ($result in @($pending | Where-Object { -not $_.Detail })) {
                try {
                    $side = $result.Side
                    $side.Deadline = [datetime]::UtcNow.AddSeconds(60)
                    if ($generation.ExitCode -ne 0) {
                        # The generator reports side failures individually and leaves successful sides in place.
                        $detail = Format-ProcessOutput $generation
                        $line = ($detail -split '\r?\n') | Where-Object { $_.StartsWith("$($side.Key): ", [StringComparison]::Ordinal) } | Select-Object -First 1
                        if (-not $line -or -not $line.StartsWith("$($side.Key): $($side.WindowsDir)\sw-agent-", [StringComparison]::OrdinalIgnoreCase) -or
                            -not $line.Contains(', plugin version ')) { throw "Marketplace generation failed. $(if ($line) { $line } else { $detail })" }
                    }
                    if ($side.ContainsKey('Distro')) { Install-SetupLauncher $side }
                    if ($side.Client -eq 'Claude') {
                        $result.Detail = Install-ClaudePlugin $side $side.Market $side.PluginId -Refresh:($Action -eq 'Refresh')
                        if ($side.Key -eq 'wsl' -and $config.wsl.dataRoot -cne $side.WslRoot) {
                            $result.Detail += " This distro uses a different mount path. The Claude Code guard will check file extensions here."
                        }
                    }
                    else {
                        $marketplace = Get-SetupMarketplace $side
                        Assert-SetupMarketplaceOwner $side $marketplace
                        Install-CodexPlugin $side $side.PluginId (-not $marketplace)
                        $result.Detail = "Installed $($side.PluginId). Open a new Codex session, then review the SW-Agent guard under /hooks and trust it when prompted."
                    }
                    $result.Succeeded = $true
                }
                catch { $result.Detail = $_.Exception.Message }
            }
        }
        ConvertTo-Json -Compress -InputObject @($results | ForEach-Object { [pscustomobject] $_ } | Select-Object Client, Distro, Succeeded, Detail)
    }
    finally { Pop-Location }
}
finally { $lock.Dispose() }
