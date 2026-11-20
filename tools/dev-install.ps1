<#
.SYNOPSIS
    The development install of SW-Agent on this machine (SPEC/01 section 10): publishes the bridge,
    the worker and the shim, builds the knowledge package, generates the Claude Code plugin and
    registers it with Claude Code on Windows and in WSL. Also installs the local Codex plugin
    when Codex is available. Safe to re-run.

.DESCRIPTION
    Run on Windows from a clone of the repository (Windows PowerShell 5.1 or PowerShell 7):

    1. Publishes (Release; Debug for a test instance) into a staging folder:
       - SwAgent.Bridge into app\ and SwAgent.Host into app\worker\, each self-contained and not
         trimmed, so each has its own runtime set (the bridge starts worker\SwAgent.Host.exe);
       - SwAgent.Kit.xml beside the bridge, for kit_help and the sw_query description (SPEC/01
         section 3);
       - SwAgent.Shim as Native AOT. That link needs the MSVC linker (Visual Studio or its Build
         Tools with "Desktop development with C++"). Without it the shim is published as a
         self-contained single-file ReadyToRun executable instead, which runs the same code but
         starts slower (the deny hook starts it on every Read, Edit, Write and Grep), with a
         warning; -RequireAot makes that an error.
    2. Disables this instance's scheduled task (SPEC/02 section 15), so a session's shim cannot start
       the old bridge during the swap (its shims answer "being updated"); the task is enabled again in a
       finally, whatever happens after. If SW-Agent is running, sets its quit event and waits for it to
       quit (-QuitTimeoutSeconds; a SolidWorks dialog holding a call is the likely reason when it does
       not); only a bridge that does not listen for the event (Phase A) is asked to be quit from its tray
       icon. Fails, having changed nothing, if anything still runs from the app folder. (Before any of
       this, the install checks that nothing in its way is someone else's: the app folder and its staging
       folder, the marketplaces and theirs, and each distro's launcher.)
    3. Creates the data root %LOCALAPPDATA%\SwAgentData\ (DESIGN.md section 5) and swaps the
       published app into %LOCALAPPDATA%\SwAgent\app\ (the old one is renamed aside, then
       deleted). Installs the shim as <data root>\bin\SwAgent.Shim.exe by rename-swap: a copy in
       use by a running session is renamed aside and deleted by a later run. Writes a first
       <data root>\tools.json with the new bridge's --write-tools-json, so a shim answers with the new
       tool list before the bridge ever ran, and registers the scheduled task
       SwAgent-Bridge-<SID>[-<instance>] from tools\lib\bridge-task.xml (enabled; the product's runs the
       bridge with --started-by-task). When a bridge was running before the install, the new one is
       started through the task (Start-ScheduledTask); quit-by-user.json is left alone.
    4. Builds and extracts the knowledge package pinned in knowledge.pin with
       tools\build-knowledge-package.ps1 (SPEC/01 section 9).
    5. Registers the HKCU Run entry "SwAgent", so the bridge starts at logon. It does not start
       the bridge unless -Start is given or one was running before: a starting bridge attaches to a
       running SolidWorks.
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
    the real ones. Their task, SwAgent-Bridge-<SID>-<name>, runs the Debug bridge with
    --instance <name> --test-headless and -TaskArguments, which must name --sw-pid, --test-allow or
    --test-allow-none (the install refuses a test task that could attach to any SolidWorks).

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

.PARAMETER SkipWindowsCodex
    Do not register the local plugin with Windows-native Codex.

.PARAMETER SkipWslCodex
    Do not register the local plugin with Codex in the selected WSL distros.

.PARAMETER SkipWslClaude
    Do not register the Claude Code plugin in the selected WSL distros. The shared launcher is still installed.

.PARAMETER CodexHome
    Absolute CODEX_HOME for the Windows Codex commands. Required for test instance registration.

.PARAMETER WslCodexHome
    Absolute Linux CODEX_HOME for the Codex commands in WSL. Required for test instance registration.

.PARAMETER Start
    Start the bridge once installed (through its task; detached when -SkipTask). It attaches to a
    running SolidWorks.

.PARAMETER QuitTimeoutSeconds
    How long to wait for a running SW-Agent to quit after its quit event (or, for a Phase A bridge,
    to be quit from its tray icon). Default 60.

.PARAMETER SkipTask
    Do not register the scheduled task, and do not disable it around the swap.

.PARAMETER RemoveTask
    Only remove this instance's scheduled task, then exit (tests' cleanup). Nothing else is done.

.PARAMETER TaskArguments
    A test instance's own bridge switches for its task, after --instance <name> --test-headless;
    they must contain --sw-pid, --test-allow or --test-allow-none.

.EXAMPLE
    tools\dev-install.ps1 -Python python

.EXAMPLE
    tools\dev-install.ps1 -Instance try1 -TaskArguments '--sw-pid','4242' -ClaudeConfigDir C:\SwAgentBuild\claude-try1 -WslClaudeConfigDir /tmp/claude-try1

.EXAMPLE
    tools\dev-install.ps1 -Instance try1 -RemoveTask
#>
[CmdletBinding()]
param(
    [string] $Instance,
    [ValidateSet('Release', 'Debug')] [string] $Configuration,
    [string[]] $Python,
    [switch] $ForceKnowledge,
    [switch] $RequireAot,
    [string[]] $WslDistro,
    [switch] $SkipWsl,
    [switch] $SkipWindowsClaude,
    [string] $ClaudeConfigDir,
    [string] $WslClaudeConfigDir,
    [switch] $SkipWindowsCodex,
    [switch] $SkipWslCodex,
    [switch] $SkipWslClaude,
    [string] $CodexHome,
    [string] $WslCodexHome,
    [switch] $Start,
    [ValidateRange(0, 3600)] [int] $QuitTimeoutSeconds = 60,
    [switch] $SkipTask,
    [switch] $RemoveTask,
    [string[]] $TaskArguments
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Case-sensitive, as SwAgent.Core's InstanceName (ValidatePattern ignores case): the pipe and
# folder names ignore case but the bridge mutex does not.
if ($Instance -and $Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,31}$') {
    throw "-Instance '$Instance' is not a valid instance name (1-32 lower-case letters, digits or '-', not starting with '-')."
}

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
$script:warnings = New-Object System.Collections.Generic.List[string]
$script:summary = New-Object System.Collections.Generic.List[string]
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\install.ps1')
. (Join-Path $PSScriptRoot 'lib\task.ps1')
. (Join-Path $PSScriptRoot 'lib\codex.ps1')
$userSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = Get-BridgeTaskName $userSid $Instance

# -RemoveTask: only this instance's task goes (tests' cleanup); nothing is built or installed.
if ($RemoveTask) {
    if (Unregister-BridgeTask $taskName) { Write-Note "Removed the scheduled task $taskName." }
    else { Write-Note "No scheduled task $taskName; nothing to remove." }
    return
}
# Decided before any work: a test task must be limited to SolidWorks the test owns (SPEC/02 section 2).
$taskArgs = $null
if ($SkipTask) {
    if ($TaskArguments) { throw '-TaskArguments needs the task: drop -SkipTask, or the arguments.' }
}
else {
    if ($Instance -and -not $TaskArguments) {
        throw "A test instance's task needs -TaskArguments naming --sw-pid, --test-allow or --test-allow-none (or give -SkipTask)."
    }
    $taskArgs = Get-BridgeTaskArguments $Instance $TaskArguments
}

# ---------------------------------------------------------------- helpers

function Write-Step([string] $Text) {
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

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

function Test-BridgeRunning { Test-NamedMutex (Get-BridgeMutexName $userSid $Instance) }

function Get-AppProcesses {
    $prefix = $appDir.TrimEnd('\') + '\'
    @(Get-CimInstance -ClassName Win32_Process | Where-Object {
        $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
    })
}

function Wait-BridgeQuit {
    $stopped = Stop-BridgeByEvent -EventName (Get-BridgeQuitEventName $userSid $Instance) -MutexName (Get-BridgeMutexName $userSid $Instance) -TimeoutSeconds $QuitTimeoutSeconds
    if ($stopped -eq 'stopped') { Write-Note 'SW-Agent quit through its quit event.' }
    elseif ($stopped -eq 'no-event') {
        # A bridge that does not listen for the event (Phase A): only its user can quit it.
        Write-Host ''
        Write-Host "SW-Agent$suffix is running and does not take a quit event (an older build). Quit it from its tray icon (right-click, Quit); waiting up to $QuitTimeoutSeconds s..." -ForegroundColor Yellow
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

# The bridge into <staging>\app\ and the worker into <staging>\app\worker\, each self-contained
# with its own runtime set; the bridge starts worker\SwAgent.Host.exe.
function Publish-App([string] $Staging) {
    $app = Join-Path $Staging 'app'
    $worker = Join-Path $app 'worker'
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Bridge\SwAgent.Bridge.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $app, '--nologo')
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Host\SwAgent.Host.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $worker, '--nologo')

    # kit_help and the sw_query description read SwAgent.Kit.xml beside the bridge (SPEC/01 section
    # 3); the worker's publish carries it as Kit's documentation file.
    $kitXml = Join-Path $worker 'SwAgent.Kit.xml'
    if (-not (Test-Path -LiteralPath $kitXml)) { throw "The worker's publish has no SwAgent.Kit.xml ($worker)." }
    Copy-Item -LiteralPath $kitXml -Destination (Join-Path $app 'SwAgent.Kit.xml')
    foreach ($required in @('SwAgent.Bridge.exe', 'worker\SwAgent.Host.exe', 'SwAgent.Kit.xml')) {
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
function Register-ClaudePlugin($Side) {
    try {
        Register-Plugin $Side
    }
    catch {
        Add-InstallWarning "$($Side.Name): Claude Code plugin registration failed: $($_.Exception.Message)"
    }
}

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
$registerWsl = -not $SkipWslClaude
if ($Instance -and $registerWsl -and $distros.Count -gt 0 -and -not $WslClaudeConfigDir) {
    Write-Note 'Test instance: the WSL registration needs -WslClaudeConfigDir (a scratch Claude Code configuration); skipping it.'
    $registerWsl = $false
}

if ($CodexHome -and $CodexHome -notmatch '^(?:[a-zA-Z]:[\\/]|\\\\[^\\])') {
    throw '-CodexHome must be an absolute Windows path.'
}
if ($WslCodexHome -and -not $WslCodexHome.StartsWith('/')) { throw '-WslCodexHome must be an absolute Linux path.' }
$registerWindowsCodex = -not $SkipWindowsCodex -and (-not $Instance -or [bool] $CodexHome)
$registerWslCodex = -not $SkipWslCodex -and $distros.Count -gt 0 -and (-not $Instance -or [bool] $WslCodexHome)
if ($Instance -and -not $SkipWindowsCodex -and -not $CodexHome) {
    Write-Note 'Test instance: Windows Codex registration needs -CodexHome. Skipping it.'
}
if ($Instance -and -not $SkipWslCodex -and $distros.Count -gt 0 -and -not $WslCodexHome) {
    Write-Note 'Test instance: WSL Codex registration needs -WslCodexHome. Skipping it.'
}
$codexWindows = Join-Path $pluginRoot 'codex-windows'
$codexWsl = Join-Path $pluginRoot 'codex-wsl'

$staging = Join-Path $appRoot 'app.staging'
$bridgeWasRunning = $false
$taskWasDisabled = $false
$taskRegistered = $false
try {
    Write-Step 'Checking what is in the way'
    if ($Instance -and $registerWindowsCodex) { Initialize-CodexTestHome $CodexHome }
    # Anything the install would replace that it did not create stops it before any work: the app
    # folder and its staging folder, the marketplaces and their staging folders, and each distro's
    # launcher.
    $inTheWay = @($appDir, $staging)
    foreach ($side in @('windows', 'wsl')) { $inTheWay += @((Join-Path $pluginRoot $side), (Join-Path $pluginRoot "$side.staging")) }
    if ($registerWindowsCodex) { $inTheWay += @($codexWindows, "$codexWindows.staging") }
    if ($registerWslCodex) { $inTheWay += @($codexWsl, "$codexWsl.staging") }
    foreach ($path in $inTheWay) { Assert-OwnedOrMissing $path }
    New-Item -ItemType Directory -Path $workDir -Force | Out-Null
    $helperFile = Join-Path $workDir 'dev-install-wsl.sh'
    Write-TextFile $helperFile ([System.IO.File]::ReadAllText((Join-Path $PSScriptRoot 'dev-install-wsl.sh'), $Utf8NoBom))
    $wslRoots = @{}
    foreach ($distro in $distros) {
        $result = Invoke-Wsl $distro @('wslpath', '-u', $dataRoot)
        $path = $result.StdOut.Trim()
        if ($result.ExitCode -ne 0 -or -not $path.StartsWith('/')) {
            throw "wslpath -u in WSL distro '$distro' failed (exit $($result.ExitCode)): $(Format-ProcessOutput $result)"
        }
        $wslRoots[$distro] = $path
        Write-Note "${distro}: the data root is $path"
        $result = Invoke-Wsl $distro @('sh', "$path/cache/dev-install/dev-install-wsl.sh", 'check-launcher', $launcherName)
        if ($result.ExitCode -ne 0) { throw "${distro}: $(Format-ProcessOutput $result)" }
        if ($Instance -and $registerWslCodex) {
            $result = Invoke-Wsl $distro @('sh', "$path/cache/dev-install/dev-install-wsl.sh", '--codex-home', $WslCodexHome, 'init-codex-test-home')
            if ($result.ExitCode -ne 0) { throw "${distro}: $(Format-ProcessOutput $result)" }
        }
    }

    Write-Step 'Publishing the bridge, the worker and the shim'
    New-OwnedFolder $staging
    $app = Publish-App $staging
    $shim = Publish-Shim $staging
    $bridgeVersion = (Get-Item -LiteralPath (Join-Path $app 'SwAgent.Bridge.exe')).VersionInfo.ProductVersion
    Write-Note "Bridge version $bridgeVersion; shim $($shim.Mode)."

    Write-Step 'Stopping SW-Agent'
    $bridgeWasRunning = Test-BridgeRunning
    if (-not $SkipTask) {
        # So no session's shim starts the old bridge while its files are swapped (SPEC/02 section 15).
        $taskWasDisabled = Disable-BridgeTask $taskName
        if ($taskWasDisabled) { Write-Note "Disabled the scheduled task $taskName for the swap." }
    }
    Wait-BridgeQuit

    Write-Step 'Installing the app and the shim'
    Set-OwnedMarker $app
    Install-Folder $app $appDir
    Write-Note "Installed $appDir."
    $shimPath = Install-Shim (Join-Path $shim.Dir 'SwAgent.Shim.exe') $binDir
    $launcherTemplate = Join-Path $workDir 'sw-agent-shim.sh'
    $denyTemplate = Join-Path $workDir 'sw-agent-deny-check.sh'
    Copy-Item -LiteralPath (Join-Path $shim.Dir 'wsl\sw-agent-shim.sh') -Destination $launcherTemplate -Force
    Copy-Item -LiteralPath (Join-Path $shim.Dir 'wsl\sw-agent-deny-check.sh') -Destination $denyTemplate -Force
    $script:summary.Add("app: $appDir (bridge $bridgeVersion; worker in worker\)")
    $script:summary.Add("shim: $shimPath ($($shim.Mode))")

    # A first tools.json, so a shim answers with this build's tool list before the bridge ever ran (SPEC/02 section 11.4).
    $bridgeExe = Join-Path $appDir 'SwAgent.Bridge.exe'
    $toolsJson = Join-Path $dataRoot 'tools.json'
    $written = Invoke-Process -FilePath $bridgeExe -Arguments @('--write-tools-json', $toolsJson)
    if ($written.ExitCode -ne 0) { throw "SwAgent.Bridge.exe --write-tools-json failed (exit $($written.ExitCode)): $(Format-ProcessOutput $written)" }
    Write-Note "Wrote $toolsJson."

    if ($SkipTask) {
        Write-Note 'No scheduled task (-SkipTask).'
    }
    else {
        $description = if ($Instance) { "Starts SW-Agent test instance '$Instance' on demand (dev install; remove with tools\dev-install.ps1 -Instance $Instance -RemoveTask)." }
                       else { 'Starts SW-Agent on demand when an agent session needs it (dev install).' }
        Register-BridgeTask $taskName (New-BridgeTaskXml -TaskName $taskName -Sid $userSid -BridgeExe $bridgeExe -Arguments $taskArgs -Description $description)
        $taskRegistered = $true
        Write-Note "Registered the scheduled task $taskName (enabled): $bridgeExe $($taskArgs -join ' ')"
        $script:summary.Add("scheduled task: $taskName")
    }
}
finally {
    # The task is enabled whatever happened, also when an earlier run was killed between its disable and here
    # (a registration above already left it enabled; a disabled task makes every shim say "being updated").
    if (-not $SkipTask -and (Enable-BridgeTask $taskName)) {
        Write-Note "Enabled the scheduled task $taskName again."
    }
    # The staging folder never outlives a run, whether it ends here or fails.
    if ((Test-Path -LiteralPath $staging) -and (Test-OwnedFolder $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
}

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
if ($Instance) {
    Write-Note 'Test instance: no Run entry.'
}
else {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SwAgent' -Value ('"' + $bridgeExe + '"')
    Write-Note "HKCU Run entry SwAgent: ""$bridgeExe""."
    $script:summary.Add('Run entry: SwAgent (starts the bridge at logon)')
    # Windows 11 puts a new tray icon under the taskbar's ^; only the user may bring it out (never written here).
    $script:summary.Add('To keep the SW-Agent icon on the taskbar (not under ^): Settings > Personalization > Taskbar > Other system tray icons > SW-Agent: On. Windows remembers this for this install folder.')
}

Write-Step 'Generating the Claude Code plugin'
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

Write-Step 'Registering the Claude Code plugin'
if ($registerWindows) {
    $claudeExe = Find-WindowsClaude
    if (-not $claudeExe) {
        Add-InstallWarning 'Claude Code is not installed on Windows (no claude.exe in %USERPROFILE%\.local\bin, on PATH or in npm); the Windows plugin is not registered.'
    }
    else {
        Write-Note "Windows: claude is $claudeExe"
        $environment = @{}
        if ($ClaudeConfigDir) { $environment.CLAUDE_CONFIG_DIR = $ClaudeConfigDir }
        Register-ClaudePlugin @{ Name = 'Windows'; Exe = $claudeExe; Environment = $environment; Dir = $windowsMarketplace }
    }
}
elseif ($SkipWindowsClaude) {
    Write-Note 'Windows: not registered (-SkipWindowsClaude).'
}

foreach ($distro in $distros) {
    $root = $wslRoots[$distro]
    # The helper runs inside the distro, from the data root; the launcher carries that distro's
    # own path of the data root.
    Write-TextFile (Join-Path $workDir "launcher-$distro.sh") (Expand-WslTemplate $launcherTemplate $root)
    $helper = "$root/cache/dev-install/dev-install-wsl.sh"
    $result = Invoke-Wsl $distro @('sh', $helper, 'install-launcher', "$root/cache/dev-install/launcher-$distro.sh", $launcherName)
    if ($result.ExitCode -ne 0) { throw "${distro}: installing the launcher failed: $(Format-ProcessOutput $result)" }
    Write-Note "${distro}: launcher $($result.StdOut.Trim())"
    $script:summary.Add("${distro}: launcher $($result.StdOut.Trim())")

    if ($registerWsl) {
        $prefix = @('sh', $helper)
        if ($WslClaudeConfigDir) { $prefix += @('--config-dir', $WslClaudeConfigDir) }
        $located = Invoke-Wsl $distro ($prefix + @('locate-claude'))
        if ($located.ExitCode -ne 0) {
            Add-InstallWarning "${distro}: Claude Code was not found (login and interactive shells, then the usual install folders), so the plugin is not registered there. $(Format-ProcessOutput $located)"
        }
        else {
            Write-Note "${distro}: claude is $($located.StdOut.Trim())"
            Register-ClaudePlugin @{ Name = $distro; Distro = $distro; Prefix = $prefix; Dir = "$root/plugin/wsl" }
        }
    }
}

if ($registerWindowsCodex -or $registerWslCodex) {
    Write-Step 'Registering the Codex plugin'
    $codexMarketplaceName = "sw-agent-codex$suffix"
    $codexPluginId = "sw-agent@$codexMarketplaceName"
    $sharedSkill = Join-Path $repoRoot 'plugin\common\sw-agent\skills\sw-agent\SKILL.md'
    $instanceArgs = if ($Instance) { @('--instance', $Instance) } else { @() }
    if ($registerWindowsCodex) {
        $codex = Find-WindowsCodex
        if ($null -eq $codex) { Write-Note 'Windows: Codex is not on PATH. Skipping its plugin.' }
        else {
            # Codex can run a hook through PowerShell or cmd.exe. The encoded command runs under
            # either and treats the shim path as a literal. Hook stdin passes to the native shim.
            $scriptText = "& '$($shimPath.Replace("'", "''"))' --codex-deny-check"
            $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($scriptText))
            $hook = "powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand $encoded"
            New-CodexMarketplace -Target $codexWindows -MarketplaceName $codexMarketplaceName -Version $bridgeVersion `
                -SharedSkill $sharedSkill -Command $shimPath -CommandArgs (@('--caller', 'windows') + $instanceArgs) -HookCommand $hook
            $environment = @{}
            if ($CodexHome) { $environment.CODEX_HOME = $CodexHome }
            Register-CodexPlugin @{ Name = 'Windows'; Exe = $codex.Exe; Arguments = $codex.Arguments; Environment = $environment; Dir = $codexWindows } $codexPluginId
        }
    }
    if ($registerWslCodex) {
        $launcher = '"$HOME/.local/bin/' + $launcherName + '"'
        $command = (@("exec $launcher") + $instanceArgs) -join ' '
        New-CodexMarketplace -Target $codexWsl -MarketplaceName $codexMarketplaceName -Version $bridgeVersion `
            -SharedSkill $sharedSkill -Command '/bin/sh' -CommandArgs @('-c', $command) -HookCommand "$launcher --codex-deny-check"
        foreach ($distro in $distros) {
            $root = $wslRoots[$distro]
            $prefix = @('sh', "$root/cache/dev-install/dev-install-wsl.sh")
            if ($WslCodexHome) { $prefix += @('--codex-home', $WslCodexHome) }
            $located = Invoke-Wsl $distro ($prefix + @('locate-codex'))
            if ($located.ExitCode -ne 0) { Write-Note "${distro}: Codex was not found. Skipping its plugin." }
            else {
                Register-CodexPlugin @{ Name = $distro; Distro = $distro; Prefix = $prefix; Dir = "$root/plugin/codex-wsl" } $codexPluginId
            }
        }
    }
}

$started = $false
if ($Start -or ($bridgeWasRunning -and $taskRegistered)) {
    Write-Step 'Starting SW-Agent'
    if ($taskRegistered) {
        # Through the task, as a shim's trigger does: the bridge runs outside this console's job.
        Start-ScheduledTask -TaskPath '\' -TaskName $taskName
        Write-Note "Started $taskName$(if ($bridgeWasRunning -and -not $Start) { ' (a bridge was running before the install)' })."
    }
    else {
        # Start-Process: detached, with no inherited console or handles (SPEC/01 section 10).
        $startArgs = @{ FilePath = $bridgeExe; WorkingDirectory = $appDir }
        if ($Instance) { $startArgs.ArgumentList = @('--instance', $Instance) }
        Start-Process @startArgs
        Write-Note "Started $bridgeExe."
    }
    $started = $true
}

Write-Step 'Done'
foreach ($line in $script:summary) { Write-Note $line }
if (-not $started) {
    $startHint = if ($taskRegistered) { "Start-ScheduledTask -TaskName '$taskName' (an agent session's first SolidWorks call does the same)" }
                 elseif ($Instance) { "& '$bridgeExe' --instance $Instance" }
                 else { "& '$bridgeExe' (or sign out and in)" }
    Write-Note "SW-Agent was not started. Starting it attaches it to a running SolidWorks: $startHint"
}
Write-Note 'New Claude Code sessions load the plugin; a running session needs /reload-plugins or a restart.'
if ($script:warnings.Count -gt 0) {
    Write-Host ''
    Write-Host "Finished with $($script:warnings.Count) warning(s):" -ForegroundColor Yellow
    foreach ($warning in $script:warnings) { Write-Host "  - $warning" -ForegroundColor Yellow }
}
