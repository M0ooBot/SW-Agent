<#
.SYNOPSIS
    The development install of SW-Agent on this machine (SPEC/01 section 10): publishes the bridge,
    the worker and the shim, builds the knowledge package, generates the Claude Code plugin and
    registers it with Claude Code on Windows and in WSL. Safe to re-run.

.DESCRIPTION
    Run on Windows from a clone of the repository (Windows PowerShell 5.1 or PowerShell 7):

    1. Publishes (Release; Debug for a test instance) into a staging folder:
       - SwAgent.Bridge and SwAgent.Host, self-contained, not trimmed, merged into one folder (the
         bridge starts the worker from its own folder); a file both publish with different bytes
         stops the install;
       - SwAgent.Kit.xml beside them, for kit_help and the sw_query description (SPEC/01 section 3);
       - SwAgent.Shim as Native AOT. That link needs the MSVC linker (Visual Studio or its Build
         Tools with "Desktop development with C++"). Without it the shim is published as a
         self-contained single-file ReadyToRun executable instead, which runs the same code but
         starts slower (the deny hook starts it on every Read, Edit, Write and Grep), with a
         warning; -RequireAot makes that an error.
    2. If SW-Agent is running, asks you to quit it from its tray icon and waits (the bridge has no
       remote quit yet). Fails, having changed nothing, if anything still runs from the app folder.
    3. Creates the data root %LOCALAPPDATA%\SwAgentData\ (DESIGN.md section 5) and swaps the
       published app into %LOCALAPPDATA%\SwAgent\app\ (the old one is renamed aside, then
       deleted). Installs the shim as <data root>\bin\SwAgent.Shim.exe by rename-swap: a copy in
       use by a running session is renamed aside and deleted by a later run.
    4. Builds and extracts the knowledge package pinned in knowledge.pin with
       tools\build-knowledge-package.ps1 (SPEC/01 section 9).
    5. Registers the HKCU Run entry "SwAgent", so the bridge starts at logon. It does not start
       the bridge unless -Start is given: a starting bridge attaches to a running SolidWorks.
    6. Generates the two local plugin marketplaces <data root>\plugin\windows\ and
       <data root>\plugin\wsl\ from plugin\, fills the WSL templates (launcher and deny hook) with
       the data root's WSL path, installs the launcher as ~/.local/bin/sw-agent-shim in each
       chosen distro, and registers the plugin with 'claude plugin marketplace add' and
       'claude plugin install' on Windows and in each distro. Claude Code loads a plugin from a
       marketplace added from a local folder in place, so a re-run reaches new sessions without
       'claude plugin update'.

    The install never deletes or replaces anything it did not create: the folders it owns carry
    a marker file (.sw-agent-dev-install), and a folder in its way without one stops the install.
    It never edits Claude Code's configuration files itself; the claude CLI does.

    Test instances (-Instance <name>, SPEC/01 section 2) install a Debug build beside the real one:
    data root SwAgentData-<name>, app folder SwAgent-<name>\app, the shim and launcher talking to
    that instance's bridge (--instance), marketplace sw-agent-local-<name>, launcher
    sw-agent-shim-<name>, and no Run entry. They register the plugin only into the scratch
    Claude Code configurations given with -ClaudeConfigDir and -WslClaudeConfigDir, never into
    the real ones.

.PARAMETER Instance
    A test instance name (1-32 lower-case letters, digits or '-').

.PARAMETER Configuration
    Release (the default) or Debug (the default, and the only choice, for a test instance, whose
    --instance switches exist only in Debug builds).

.PARAMETER Python
    Passed to build-knowledge-package.ps1: the Python command, executable then arguments
    (its default is py -3.12).

.PARAMETER ForceKnowledge
    Passed to build-knowledge-package.ps1 as -Force: rebuild and replace the package folder.

.PARAMETER RequireAot
    Fail instead of publishing a non-AOT shim when the MSVC linker is missing.

.PARAMETER WslDistro
    The WSL distros to set up. Default: the default distro.

.PARAMETER SkipWsl
    No WSL setup at all: no WSL marketplace, launcher or registration.

.PARAMETER SkipWindowsClaude
    Do not register the plugin with Windows-native Claude Code (the marketplace is still generated).

.PARAMETER ClaudeConfigDir
    CLAUDE_CONFIG_DIR for the Windows claude commands (a scratch configuration for tests).

.PARAMETER WslClaudeConfigDir
    CLAUDE_CONFIG_DIR for the claude commands in WSL, as a Linux path.

.PARAMETER Start
    Start the bridge, detached, once installed. It attaches to a running SolidWorks.

.PARAMETER QuitTimeoutSeconds
    How long to wait for a running SW-Agent to be quit from its tray icon.

.EXAMPLE
    tools\dev-install.ps1 -Python python

.EXAMPLE
    tools\dev-install.ps1 -Instance try1 -ClaudeConfigDir C:\SwAgentBuild\claude-try1 -WslClaudeConfigDir /tmp/claude-try1
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[a-z0-9][a-z0-9-]{0,31}$')] [string] $Instance,
    [ValidateSet('Release', 'Debug')] [string] $Configuration,
    [string[]] $Python,
    [switch] $ForceKnowledge,
    [switch] $RequireAot,
    [string[]] $WslDistro,
    [switch] $SkipWsl,
    [switch] $SkipWindowsClaude,
    [string] $ClaudeConfigDir,
    [string] $WslClaudeConfigDir,
    [switch] $Start,
    [ValidateRange(0, 3600)] [int] $QuitTimeoutSeconds = 300
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$suffix = if ($Instance) { "-$Instance" } else { '' }
if (-not $Configuration) { $Configuration = if ($Instance) { 'Debug' } else { 'Release' } }
if ($Instance -and $Configuration -ne 'Debug') {
    throw 'A test instance needs a Debug build: Release builds refuse --instance (SPEC/01 section 2).'
}

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$dataRoot = Join-Path $localAppData "SwAgentData$suffix"
$appRoot = Join-Path $localAppData "SwAgent$suffix"
$appDir = Join-Path $appRoot 'app'
$binDir = Join-Path $dataRoot 'bin'
$pluginRoot = Join-Path $dataRoot 'plugin'
$workDir = Join-Path $dataRoot 'cache\dev-install'
$marketplaceName = "sw-agent-local$suffix"
$pluginId = "sw-agent@$marketplaceName"
$launcherName = "sw-agent-shim$suffix"
$markerName = '.sw-agent-dev-install'
$markerText = "Created by SW-Agent's tools/dev-install.ps1, which may replace or delete this folder.`n"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$script:warnings = New-Object System.Collections.Generic.List[string]
$script:summary = New-Object System.Collections.Generic.List[string]
. (Join-Path $PSScriptRoot 'lib\process.ps1')

# ---------------------------------------------------------------- helpers

function Write-Step([string] $Text) {
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Write-Note([string] $Text) { Write-Host "   $Text" }

function Add-InstallWarning([string] $Text) {
    $script:warnings.Add($Text)
    Write-Warning $Text
}

# dotnet with its output on the console; throws on failure.
function Invoke-Dotnet([string[]] $Arguments) {
    Write-Note ('dotnet ' + ($Arguments -join ' '))
    # To the console, not into the caller's output.
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Test-OwnedFolder([string] $Path) { Test-Path -LiteralPath (Join-Path $Path $markerName) -PathType Leaf }

function Set-OwnedMarker([string] $Path) {
    [System.IO.File]::WriteAllText((Join-Path $Path $markerName), $markerText, $utf8)
}

function Assert-OwnedOrMissing([string] $Path) {
    if ((Test-Path -LiteralPath $Path) -and -not (Test-OwnedFolder $Path)) {
        throw "$Path exists and was not created by the dev install (no $markerName in it). Move it away and run the install again."
    }
}

# A fresh, empty folder the install owns (an earlier run's leftover of the same name is removed).
function New-OwnedFolder([string] $Path) {
    Assert-OwnedOrMissing $Path
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    Set-OwnedMarker $Path
}

# Removes the owned leftovers <Path>.old-* of earlier swaps; one still in use stays for a later run.
function Remove-OldCopies([string] $Path) {
    $parent = Split-Path -Parent $Path
    $leaf = Split-Path -Leaf $Path
    foreach ($old in @(Get-ChildItem -LiteralPath $parent -Directory -Filter "$leaf.old-*" -ErrorAction SilentlyContinue)) {
        if (-not (Test-OwnedFolder $old.FullName)) { continue }
        try { Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction Stop }
        catch { Write-Note "Could not delete $($old.FullName) yet ($($_.Exception.Message)); a later run will." }
    }
}

# Moves the finished folder Staged into Target with directory renames only: the old Target is
# renamed aside first and put back if the new one cannot be renamed in, so Target is never half
# written. Target must be missing or owned.
function Install-Folder([string] $Staged, [string] $Target) {
    Assert-OwnedOrMissing $Target
    $aside = $null
    if (Test-Path -LiteralPath $Target) {
        $aside = "$Target.old-" + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff')
        [System.IO.Directory]::Move($Target, $aside)
    }
    try {
        [System.IO.Directory]::Move($Staged, $Target)
    }
    catch {
        if ($aside) { [System.IO.Directory]::Move($aside, $Target) }
        throw
    }
    Remove-OldCopies $Target
}

# LF line endings, UTF-8 without a BOM: the WSL scripts need both (SPEC/01 section 11).
function Write-TextFile([string] $Path, [string] $Text) {
    [System.IO.File]::WriteAllText($Path, $Text.Replace("`r`n", "`n"), $utf8)
}

function Read-JsonFile([string] $Path) {
    [System.IO.File]::ReadAllText($Path, $utf8) | ConvertFrom-Json
}

function ConvertTo-JsonString([string] $Text) {
    $builder = New-Object System.Text.StringBuilder
    [void] $builder.Append('"')
    foreach ($c in $Text.ToCharArray()) {
        $code = [int] $c
        if ($code -eq 34) { [void] $builder.Append('\"') }
        elseif ($code -eq 92) { [void] $builder.Append('\\') }
        elseif ($code -eq 10) { [void] $builder.Append('\n') }
        elseif ($code -eq 13) { [void] $builder.Append('\r') }
        elseif ($code -eq 9) { [void] $builder.Append('\t') }
        elseif ($code -lt 32) { [void] $builder.Append(('\' + 'u{0:x4}' -f $code)) }
        else { [void] $builder.Append($c) }
    }
    [void] $builder.Append('"')
    $builder.ToString()
}

# JSON with two-space indentation. ConvertTo-JsonText rather than ConvertTo-Json: Windows
# PowerShell's indents erratically and writes quotes and angle brackets as escapes.
function ConvertTo-JsonText($Value, [int] $Depth = 0) {
    $inner = '  ' * ($Depth + 1)
    $outer = '  ' * $Depth
    if ($null -eq $Value) { return 'null' }
    if ($Value -is [string]) { return ConvertTo-JsonString $Value }
    if ($Value -is [bool]) { if ($Value) { return 'true' } else { return 'false' } }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
        return [Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ($Value -is [System.Management.Automation.PSCustomObject] -or $Value -is [System.Collections.IDictionary]) {
        $names = @(if ($Value -is [System.Collections.IDictionary]) { $Value.Keys } else { $Value.PSObject.Properties | ForEach-Object { $_.Name } })
        if ($names.Count -eq 0) { return '{}' }
        $members = foreach ($name in $names) { $inner + (ConvertTo-JsonString $name) + ': ' + (ConvertTo-JsonText $Value.$name ($Depth + 1)) }
        return "{`n" + ($members -join ",`n") + "`n$outer}"
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = @($Value)
        if ($items.Count -eq 0) { return '[]' }
        $scalars = @($items | Where-Object { $null -eq $_ -or $_ -is [string] -or $_ -is [ValueType] }).Count -eq $items.Count
        if ($scalars) { return '[' + (@($items | ForEach-Object { ConvertTo-JsonText $_ }) -join ', ') + ']' }
        $elements = foreach ($item in $items) { $inner + (ConvertTo-JsonText $item ($Depth + 1)) }
        return "[`n" + ($elements -join ",`n") + "`n$outer]"
    }
    throw "Cannot write a $($Value.GetType().FullName) as JSON."
}

function Write-JsonFile([string] $Path, $Value) { Write-TextFile $Path ((ConvertTo-JsonText $Value) + "`n") }

# The JSON array or object in a command's output (some print notices before it).
function ConvertFrom-JsonOutput([string] $Text, [string] $What) {
    $start = $Text.IndexOfAny([char[]] '[{')
    if ($start -lt 0) { throw "$What printed no JSON: $Text" }
    # Assigned first: Windows PowerShell's ConvertFrom-Json writes an array as one object, and a
    # function's output enumerates it.
    $parsed = $Text.Substring($start) | ConvertFrom-Json
    $parsed
}

# Fills a WSL template (launcher or deny hook): the path sits in single quotes in the script, so
# each ' in it is written '\'' (SPEC/01 section 11).
function Expand-WslTemplate([string] $Template, [string] $WslDataRoot) {
    $text = [System.IO.File]::ReadAllText($Template, $utf8)
    if ($text.Length -gt 0 -and [int] $text[0] -eq 0xFEFF) { throw "$Template starts with a byte order mark." }
    if ($text.IndexOf('@DATA_ROOT_WSL@') -lt 0) { throw "$Template has no @DATA_ROOT_WSL@ to fill in." }
    $text.Replace('@DATA_ROOT_WSL@', $WslDataRoot.Replace("'", "'\''"))
}

# ---------------------------------------------------------------- environment

function Test-MsvcLinker {
    # The check the ILCompiler package makes before it links (its findvcvarsall.bat).
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere)) { return $false }
    $paths = @(& $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
    foreach ($path in $paths) {
        if ($path -and (Test-Path -LiteralPath (Join-Path $path 'VC\Auxiliary\Build\vcvarsall.bat'))) { return $true }
    }
    $false
}

function Find-WindowsClaude {
    $candidates = @(Join-Path $env:USERPROFILE '.local\bin\claude.exe')
    $candidates += @(Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
    $candidates += @(Join-Path $env:APPDATA 'npm\claude.cmd')
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) { return $candidate }
    }
    $null
}

# ---------------------------------------------------------------- the running bridge

function Test-BridgeRunning {
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $mutex = $null
    try {
        if ([System.Threading.Mutex]::TryOpenExisting("Local\SwAgent.Bridge.$sid$suffix", [ref] $mutex)) {
            $mutex.Dispose()
            return $true
        }
    }
    catch [System.UnauthorizedAccessException] {
        return $true  # it exists
    }
    $false
}

function Get-AppProcesses {
    $prefix = $appDir.TrimEnd('\') + '\'
    @(Get-CimInstance -ClassName Win32_Process | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
    })
}

function Wait-BridgeQuit {
    if (Test-BridgeRunning) {
        Write-Host ''
        Write-Host "SW-Agent$suffix is running. Quit it from its tray icon (right-click, Quit); waiting up to $QuitTimeoutSeconds s..." -ForegroundColor Yellow
        $deadline = [DateTime]::UtcNow.AddSeconds($QuitTimeoutSeconds)
        while ((Test-BridgeRunning) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 500 }
        if (Test-BridgeRunning) { throw "SW-Agent$suffix is still running; nothing was installed. Quit it from its tray icon and run the install again." }
        Write-Note 'SW-Agent has quit.'
    }
    # Its worker ends with it (kill-on-close job); give that a moment.
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while (@(Get-AppProcesses).Count -gt 0 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
    $left = @(Get-AppProcesses)
    if ($left.Count -gt 0) {
        throw "Still running from ${appDir}: " + (($left | ForEach-Object { "$($_.Name) (PID $($_.ProcessId))" }) -join ', ') + '. End them and run the install again.'
    }
}

# ---------------------------------------------------------------- publish

function Publish-App([string] $Staging) {
    $hostOut = Join-Path $Staging 'host'
    $bridgeOut = Join-Path $Staging 'bridge'
    $app = Join-Path $Staging 'app'
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Host\SwAgent.Host.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $hostOut, '--nologo')
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Bridge\SwAgent.Bridge.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $bridgeOut, '--nologo')

    # One folder: the bridge starts SwAgent.Host.exe from its own folder. Files both publish (the
    # runtime, SwAgent.Core) must be the same bytes, or one app would run on the other's copy.
    New-Item -ItemType Directory -Path $app | Out-Null
    $conflicts = New-Object System.Collections.Generic.List[string]
    foreach ($source in @($bridgeOut, $hostOut)) {
        foreach ($file in @(Get-ChildItem -LiteralPath $source -Recurse -File)) {
            $relative = $file.FullName.Substring($source.Length + 1)
            $target = Join-Path $app $relative
            if (Test-Path -LiteralPath $target) {
                if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { $conflicts.Add($relative) }
                continue
            }
            $dir = Split-Path -Parent $target
            if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
            Copy-Item -LiteralPath $file.FullName -Destination $target
        }
    }
    if ($conflicts.Count -gt 0) {
        throw "The bridge and the worker publish different files under the same name: $($conflicts -join ', '). Align their package versions."
    }

    # kit_help and the sw_query description read SwAgent.Kit.xml beside the bridge (SPEC/01 section 3).
    $kitXml = Join-Path $app 'SwAgent.Kit.xml'
    if (-not (Test-Path -LiteralPath $kitXml)) {
        $built = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot "src\SwAgent.Kit\bin\$Configuration") -Recurse -Filter 'SwAgent.Kit.xml' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending)
        if ($built.Count -eq 0) { throw "SwAgent.Kit.xml was not built (src\SwAgent.Kit\bin\$Configuration)." }
        Copy-Item -LiteralPath $built[0].FullName -Destination $kitXml
    }
    foreach ($required in @('SwAgent.Bridge.exe', 'SwAgent.Host.exe', 'SwAgent.Kit.xml')) {
        if (-not (Test-Path -LiteralPath (Join-Path $app $required))) { throw "The published app has no $required." }
    }
    $app
}

function Publish-Shim([string] $Staging) {
    $out = Join-Path $Staging 'shim'
    $project = Join-Path $repoRoot 'src\SwAgent.Shim\SwAgent.Shim.csproj'
    if (Test-MsvcLinker) {
        Invoke-Dotnet @('publish', $project, '-c', $Configuration, '-o', $out, '--nologo')
        $mode = 'Native AOT'
    }
    elseif ($RequireAot) {
        throw 'The shim is Native AOT, which needs the MSVC linker: install Visual Studio or its Build Tools with "Desktop development with C++", or run without -RequireAot.'
    }
    else {
        Add-InstallWarning ('No MSVC linker (Visual Studio "Desktop development with C++"), so the shim is not Native AOT: it is ' +
            'published self-contained, single-file and ReadyToRun. It runs the same code but starts slower, and the deny ' +
            'hook starts it on every Read, Edit, Write and Grep. Install the linker and run the install again for the AOT shim.')
        Invoke-Dotnet @('publish', $project, '-c', $Configuration, '-o', $out, '--nologo', '-p:PublishAot=false',
            '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=true')
        $mode = 'self-contained single-file, not AOT'
    }
    foreach ($required in @('SwAgent.Shim.exe', 'wsl\sw-agent-shim.sh', 'wsl\sw-agent-deny-check.sh')) {
        if (-not (Test-Path -LiteralPath (Join-Path $out $required))) { throw "The published shim has no $required." }
    }
    [pscustomobject]@{ Dir = $out; Mode = $mode }
}

# <data root>\bin\SwAgent.Shim.exe by rename-swap (DESIGN.md section 5): a running copy can be
# renamed but not overwritten, so it is renamed aside and deleted once nothing runs it.
function Install-Shim([string] $NewExe) {
    New-Item -ItemType Directory -Path $binDir -Force | Out-Null
    $target = Join-Path $binDir 'SwAgent.Shim.exe'
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $NewExe).Hash) {
        Write-Note "$target is up to date."
    }
    else {
        $incoming = "$target.new"
        Copy-Item -LiteralPath $NewExe -Destination $incoming -Force
        $aside = $null
        if (Test-Path -LiteralPath $target) {
            $aside = "$target.old-" + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff')
            [System.IO.File]::Move($target, $aside)
        }
        try { [System.IO.File]::Move($incoming, $target) }
        catch {
            if ($aside) { [System.IO.File]::Move($aside, $target) }
            throw
        }
        Write-Note "Installed $target."
    }
    foreach ($old in @(Get-ChildItem -LiteralPath $binDir -File -Filter 'SwAgent.Shim.exe.old-*')) {
        try { Remove-Item -LiteralPath $old.FullName -Force -ErrorAction Stop }
        catch { Write-Note "$($old.Name) is still in use by a session; a later run deletes it." }
    }
    $target
}

# ---------------------------------------------------------------- plugin

# One local marketplace (SPEC/01 section 10): plugin\common plus plugin\<side>, with the command
# lines, names and version filled in.
function New-Marketplace([string] $Side, [string] $Version, [string] $ShimPath, [string] $DenyHookText) {
    $target = Join-Path $pluginRoot $Side
    $staged = "$target.staging"
    New-Item -ItemType Directory -Path $pluginRoot -Force | Out-Null
    New-OwnedFolder $staged
    foreach ($layer in @('common', $Side)) {
        $source = Join-Path $repoRoot "plugin\$layer"
        foreach ($file in @(Get-ChildItem -LiteralPath $source -Recurse -File -Force)) {
            $dest = Join-Path $staged $file.FullName.Substring($source.Length + 1)
            New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
        }
    }

    $marketplacePath = Join-Path $staged '.claude-plugin\marketplace.json'
    $marketplace = Read-JsonFile $marketplacePath
    $marketplace.name = $marketplaceName
    Write-JsonFile $marketplacePath $marketplace

    $pluginJsonPath = Join-Path $staged 'sw-agent\.claude-plugin\plugin.json'
    $pluginJson = Read-JsonFile $pluginJsonPath
    $pluginJson.version = $Version
    Write-JsonFile $pluginJsonPath $pluginJson

    $mcpPath = Join-Path $staged 'sw-agent\.mcp.json'
    $mcp = Read-JsonFile $mcpPath
    $server = $mcp.mcpServers.swagent
    $hooksPath = Join-Path $staged 'sw-agent\hooks\hooks.json'
    $hooks = Read-JsonFile $hooksPath
    $instanceArgs = if ($Instance) { @('--instance', $Instance) } else { @() }
    if ($Side -eq 'windows') {
        $server.command = $ShimPath
        $server.args = @('--caller', 'windows') + $instanceArgs
        foreach ($group in @($hooks.hooks.PreToolUse)) { foreach ($hook in @($group.hooks)) { $hook.command = $ShimPath } }
    }
    else {
        # sh -c 'exec "$HOME/.local/bin/<launcher>" ...': one build for every distro and user name.
        $command = (@('exec "$HOME/.local/bin/' + $launcherName + '"') + $instanceArgs) -join ' '
        $server.args = @('-c', $command)
        Write-TextFile (Join-Path $staged 'sw-agent\hooks\deny-check.sh') $DenyHookText
    }
    Write-JsonFile $mcpPath $mcp
    Write-JsonFile $hooksPath $hooks

    Install-Folder $staged $target
    Write-Note "Generated $target."
    $target
}

# The claude CLI of one side: @{ Name; Exe; Environment } on Windows, @{ Name; Distro; Prefix } in
# WSL (Prefix: the helper and its options); Dir is the side's path of its marketplace.
function Invoke-Claude($Side, [string[]] $Arguments) {
    $result = if ($Side.Contains('Distro')) {
        Invoke-Wsl $Side.Distro ($Side.Prefix + @('claude') + $Arguments)
    }
    else {
        Invoke-Process -FilePath $Side.Exe -Arguments $Arguments -Environment $Side.Environment
    }
    if ($result.ExitCode -ne 0) {
        throw "$($Side.Name): 'claude $($Arguments -join ' ')' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
    }
    $result
}

function Test-SameMarketplacePath($Side, [string] $Listed) {
    if ($Side.Contains('Distro')) { return $Listed.TrimEnd('/') -ceq $Side.Dir }
    [string]::Equals([System.IO.Path]::GetFullPath($Listed).TrimEnd('\'), $Side.Dir.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)
}

# Registers the side's marketplace and installs the plugin from it, through its claude CLI.
function Register-Plugin($Side) {
    $name = $Side.Name
    $dir = $Side.Dir
    foreach ($path in @($dir, "$dir/sw-agent")) {
        $validation = Invoke-Claude $Side @('plugin', 'validate', $path)
        Write-Note "${name}: claude plugin validate ${path}: $(@((Format-ProcessOutput $validation) -split '\r?\n')[-1] -replace '^\W+', '')"
    }

    $marketplaces = @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'marketplace', 'list', '--json')).StdOut 'claude plugin marketplace list --json')
    $existing = @($marketplaces | Where-Object { $_.name -eq $marketplaceName })
    if ($existing.Count -gt 0) {
        $listedPath = if ($existing[0].PSObject.Properties['path']) { [string] $existing[0].path } else { '' }
        if (-not $listedPath -or -not (Test-SameMarketplacePath $Side $listedPath)) {
            Write-Note "${name}: marketplace $marketplaceName comes from '$listedPath'; adding it again from $dir."
            Invoke-Claude $Side @('plugin', 'marketplace', 'remove', $marketplaceName) | Out-Null
        }
    }
    Invoke-Claude $Side @('plugin', 'marketplace', 'add', $dir, '--scope', 'user') | Out-Null
    Invoke-Claude $Side @('plugin', 'install', $pluginId, '--scope', 'user') | Out-Null

    $installed = @(ConvertFrom-JsonOutput (Invoke-Claude $Side @('plugin', 'list', '--json')).StdOut 'claude plugin list --json')
    $entry = @($installed | Where-Object { $_.id -eq $pluginId })
    if ($entry.Count -eq 0) { throw "${name}: $pluginId is not listed after its install." }
    $errors = @(if ($entry[0].PSObject.Properties['errors']) { $entry[0].errors })
    if ($errors.Count -gt 0) { throw "${name}: $pluginId does not load: $($errors -join '; ')" }
    $from = if ($entry[0].PSObject.Properties['readFromFolder']) { $entry[0].readFromFolder } else { $entry[0].installPath }
    if ($entry[0].enabled) {
        Write-Note "${name}: $pluginId is installed and enabled (it loads from $from)."
        $script:summary.Add("${name}: plugin $pluginId installed and enabled")
    }
    else {
        Add-InstallWarning "${name}: $pluginId is installed but disabled; 'claude plugin enable $pluginId' turns it on."
    }
}

# ================================================================ main

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Run the dev install on Windows.' }
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet is not on PATH; install the .NET 10 SDK (SPEC/01 section 1).' }
if ($repoRoot.StartsWith('\\')) {
    Write-Warning "The repository is on a network path ($repoRoot); if dotnet fails there, copy it to a local drive."
}

Write-Host "SW-Agent dev install$(if ($Instance) { " (test instance '$Instance')" }), $Configuration build"
Write-Note "data root  $dataRoot"
Write-Note "app        $appDir"

# Decided first, so a wrong distro name fails before any work.
$distros = @()
if (-not $SkipWsl) {
    $known = Get-WslDistros
    if ($WslDistro) {
        foreach ($name in $WslDistro) {
            if ($known.Names -notcontains $name) { throw "No WSL distro '$name' (installed: $($known.Names -join ', '))." }
        }
        $distros = @($WslDistro)
    }
    elseif ($known.Default) { $distros = @($known.Default) }
    else { Write-Note 'No WSL distro is installed; skipping the WSL setup.' }
}
$registerWindows = -not $SkipWindowsClaude
if ($Instance -and $registerWindows -and -not $ClaudeConfigDir) {
    Write-Note 'Test instance: the Windows registration needs -ClaudeConfigDir (a scratch Claude Code configuration); skipping it.'
    $registerWindows = $false
}
$registerWsl = $true
if ($Instance -and $distros.Count -gt 0 -and -not $WslClaudeConfigDir) {
    Write-Note 'Test instance: the WSL registration needs -WslClaudeConfigDir (a scratch Claude Code configuration); skipping it.'
    $registerWsl = $false
}

# Folders in the way that the install did not create stop it before any work.
foreach ($path in @($appDir, (Join-Path $pluginRoot 'windows'), (Join-Path $pluginRoot 'wsl'))) { Assert-OwnedOrMissing $path }

Write-Step 'Publishing the bridge, the worker and the shim'
New-Item -ItemType Directory -Path $appRoot -Force | Out-Null
$staging = Join-Path $appRoot 'app.staging'
New-OwnedFolder $staging
$app = Publish-App $staging
$shim = Publish-Shim $staging
$bridgeVersion = (Get-Item -LiteralPath (Join-Path $app 'SwAgent.Bridge.exe')).VersionInfo.ProductVersion
Write-Note "Bridge version $bridgeVersion; shim $($shim.Mode)."

Write-Step 'Stopping SW-Agent'
Wait-BridgeQuit

Write-Step 'Installing the app and the shim'
New-Item -ItemType Directory -Path $workDir -Force | Out-Null
Set-OwnedMarker $app
Install-Folder $app $appDir
Write-Note "Installed $appDir."
$shimPath = Install-Shim (Join-Path $shim.Dir 'SwAgent.Shim.exe')
$launcherTemplate = Join-Path $workDir 'sw-agent-shim.sh'
$denyTemplate = Join-Path $workDir 'sw-agent-deny-check.sh'
Copy-Item -LiteralPath (Join-Path $shim.Dir 'wsl\sw-agent-shim.sh') -Destination $launcherTemplate -Force
Copy-Item -LiteralPath (Join-Path $shim.Dir 'wsl\sw-agent-deny-check.sh') -Destination $denyTemplate -Force
Remove-Item -LiteralPath $staging -Recurse -Force
$script:summary.Add("app: $appDir (bridge $bridgeVersion)")
$script:summary.Add("shim: $shimPath ($($shim.Mode))")

Write-Step 'Building the knowledge package'
$knowledgeArgs = @{
    Clone     = Join-Path $dataRoot 'cache\SW-Macro-Database'
    SkillsDir = Join-Path $dataRoot 'skills'
    Force     = [bool] $ForceKnowledge
}
if ($Python) { $knowledgeArgs.Python = $Python }
& (Join-Path $PSScriptRoot 'build-knowledge-package.ps1') @knowledgeArgs
$script:summary.Add("knowledge package: $(Join-Path $dataRoot 'skills')")

Write-Step 'Starting SW-Agent at logon'
$bridgeExe = Join-Path $appDir 'SwAgent.Bridge.exe'
if ($Instance) {
    Write-Note 'Test instance: no Run entry.'
}
else {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SwAgent' -Value ('"' + $bridgeExe + '"')
    Write-Note "HKCU Run entry SwAgent: ""$bridgeExe""."
    $script:summary.Add('Run entry: SwAgent (starts the bridge at logon)')
}

Write-Step 'Generating the Claude Code plugin'
$wslRoots = @{}
foreach ($distro in $distros) {
    $result = Invoke-Wsl $distro @('wslpath', '-u', $dataRoot)
    $path = $result.StdOut.Trim()
    if ($result.ExitCode -ne 0 -or -not $path.StartsWith('/')) {
        throw "wslpath -u in WSL distro '$distro' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
    }
    $wslRoots[$distro] = $path
    Write-Note "${distro}: the data root is $path"
}
$windowsMarketplace = New-Marketplace 'windows' $bridgeVersion $shimPath $null
if ($distros.Count -gt 0) {
    # One WSL marketplace serves every distro, and its deny hook names the shim by the first
    # distro's path. A distro with another automount root still denies by extension.
    $hookRoot = $wslRoots[$distros[0]]
    foreach ($distro in $distros) {
        if ($wslRoots[$distro] -cne $hookRoot) {
            Add-InstallWarning "WSL distro '$distro' sees the data root at $($wslRoots[$distro]), not $hookRoot, so its deny hook cannot start the shim and falls back to the extension check."
        }
    }
    New-Marketplace 'wsl' $bridgeVersion $null (Expand-WslTemplate $denyTemplate $hookRoot) | Out-Null
}
$script:summary.Add("marketplaces: $pluginRoot ($marketplaceName)")

Write-Step 'Registering the plugin'
if ($registerWindows) {
    $claudeExe = Find-WindowsClaude
    if (-not $claudeExe) {
        Add-InstallWarning 'Claude Code is not installed on Windows (no claude.exe in %USERPROFILE%\.local\bin, on PATH or in npm); the Windows plugin is not registered.'
    }
    else {
        Write-Note "Windows: claude is $claudeExe"
        $environment = @{}
        if ($ClaudeConfigDir) { $environment.CLAUDE_CONFIG_DIR = $ClaudeConfigDir }
        Register-Plugin @{ Name = 'Windows'; Exe = $claudeExe; Environment = $environment; Dir = $windowsMarketplace }
    }
}
elseif ($SkipWindowsClaude) {
    Write-Note 'Windows: not registered (-SkipWindowsClaude).'
}

foreach ($distro in $distros) {
    $root = $wslRoots[$distro]
    # The helper runs inside the distro, from the data root; the launcher carries that distro's
    # own path of the data root.
    Write-TextFile (Join-Path $workDir 'dev-install-wsl.sh') ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'dev-install-wsl.sh'), $utf8))
    Write-TextFile (Join-Path $workDir "launcher-$distro.sh") (Expand-WslTemplate $launcherTemplate $root)
    $helper = "$root/cache/dev-install/dev-install-wsl.sh"
    $result = Invoke-Wsl $distro @('sh', $helper, 'install-launcher', "$root/cache/dev-install/launcher-$distro.sh", $launcherName)
    if ($result.ExitCode -ne 0) { throw "${distro}: installing the launcher failed: $(Format-ProcessOutput $result)" }
    Write-Note "${distro}: launcher $($result.StdOut.Trim())"
    $script:summary.Add("${distro}: launcher $($result.StdOut.Trim())")

    if (-not $registerWsl) { continue }
    $prefix = @('sh', $helper)
    if ($WslClaudeConfigDir) { $prefix += @('--config-dir', $WslClaudeConfigDir) }
    $located = Invoke-Wsl $distro ($prefix + @('locate-claude'))
    if ($located.ExitCode -ne 0) {
        Add-InstallWarning "${distro}: Claude Code was not found (login and interactive shells, then the usual install folders), so the plugin is not registered there. $(Format-ProcessOutput $located)"
        continue
    }
    Write-Note "${distro}: claude is $($located.StdOut.Trim())"
    Register-Plugin @{ Name = $distro; Distro = $distro; Prefix = $prefix; Dir = "$root/plugin/wsl" }
}

if ($Start) {
    Write-Step 'Starting SW-Agent'
    # Start-Process: detached, with no inherited console or handles (SPEC/01 section 10).
    $startArgs = @{ FilePath = $bridgeExe; WorkingDirectory = $appDir }
    if ($Instance) { $startArgs.ArgumentList = @('--instance', $Instance) }
    Start-Process @startArgs
    Write-Note "Started $bridgeExe."
}

Write-Step 'Done'
foreach ($line in $script:summary) { Write-Note $line }
if (-not $Start) {
    $startHint = if ($Instance) { "& '$bridgeExe' --instance $Instance" } else { "& '$bridgeExe' (or sign out and in)" }
    Write-Note "SW-Agent was not started. Starting it attaches it to a running SolidWorks: $startHint"
}
Write-Note 'New Claude Code sessions load the plugin; a running session needs /reload-plugins or a restart.'
if ($script:warnings.Count -gt 0) {
    Write-Host ''
    Write-Host "Finished with $($script:warnings.Count) warning(s):" -ForegroundColor Yellow
    foreach ($warning in $script:warnings) { Write-Host "  - $warning" -ForegroundColor Yellow }
}
