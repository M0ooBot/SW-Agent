<#
.SYNOPSIS
    The development install of SW-Agent on this machine (SPEC/01 section 10): publishes the bridge,
    the worker and the shim, installs the pinned knowledge package, and uses the bridge to
    generate local Claude Code and Codex plugins for Windows and WSL. Safe to re-run.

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
    4. With the bridge stopped, installs the digest-pinned knowledge package, writes the generation
       configuration, and runs the bridge's plugin generator. A test instance only installs knowledge
       with -KnowledgeZip.
    5. Registers the selected plugins through their native Windows and WSL clients, then enables
       the scheduled task. Claude Code follows the generated local marketplace source in place.
       Codex refreshes its cached copy with its plugin add command.
    6. Registers the HKCU Run entry "SwAgent" for the production bridge. It starts the bridge
       when -Start is given or the task-started bridge was already running before the swap.

    The install never deletes or replaces anything it did not create: the folders it owns carry
    a marker file (.sw-agent-dev-install), and a folder in its way without one stops the install.
    The client CLIs update their own configuration files.

    Test instances (-Instance <name>, SPEC/01 section 2) install a Debug build beside the real one:
    data root SwAgentData-<name>, app folder SwAgent-<name>\app, the shim and launcher talking to
    that instance's bridge (--instance), marketplace sw-agent-local-<name>, launcher
    sw-agent-shim-<name>, and no Run entry. They register the plugin only into the scratch
    configurations given with the Claude Code and Codex scratch switches. Their task, SwAgent-Bridge-<SID>-<name>, runs the Debug bridge with
    --instance <name> --test-headless and -TaskArguments, which must name --sw-pid, --test-allow or
    --test-allow-none (the install refuses a test task that could attach to any SolidWorks).

.PARAMETER Instance
    A test instance name (1-32 lower-case letters, digits or '-').

.PARAMETER Configuration
    Release (the default) or Debug (the default, and the only choice, for a test instance, whose
    --instance switches exist only in Debug builds).

.PARAMETER SourceCommit
The commit the sources were taken from, for install-record.json, when the folder is not a git checkout (a copy or an archive).

.PARAMETER KnowledgeZip
    Schema-2 SW-Macro-Database ZIP to install for a Debug test instance. Without it a fresh
    test instance gets no package. The production install uses the real pinned release.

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
    to be quit from its tray icon). Default 180: a quit waits up to two minutes for a hidden SolidWorks still starting.

.PARAMETER SkipTask
    Do not register a scheduled task. An existing enabled task is paused during the swap.

.PARAMETER RemoveTask
    Only remove this instance's scheduled task, then exit (tests' cleanup). Nothing else is done.

.PARAMETER TaskArguments
    A test instance's own bridge switches for its task, after --instance <name> --test-headless;
    they must contain --sw-pid, --test-allow or --test-allow-none.

.EXAMPLE
    tools\dev-install.ps1

.EXAMPLE
    tools\dev-install.ps1 -Instance try1 -TaskArguments '--sw-pid','4242' -ClaudeConfigDir C:\SwAgentBuild\claude-try1 -WslClaudeConfigDir /tmp/claude-try1

.EXAMPLE
    tools\dev-install.ps1 -Instance try1 -RemoveTask
#>
[CmdletBinding()]
param(
    [string] $Instance,
    [ValidateSet('Release', 'Debug')] [string] $Configuration,
    [string] $KnowledgeZip,
    [string] $SourceCommit,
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
    [ValidateRange(0, 3600)] [int] $QuitTimeoutSeconds = 180,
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
. (Join-Path $PSScriptRoot 'lib\claude.ps1')
$userSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName = Get-BridgeTaskName $userSid $Instance

# The default release and dev installation share client endpoints and task names. Named dev
# instances remain independent and can still be used with either install on the same profile.
if (-not $Instance) {
    $cache = Join-Path $dataRoot 'cache'
    $releaseExe = Join-Path $localAppData 'SwAgentRelease\current\SwAgent.Bridge.exe'
    $provisioned = Test-Path -LiteralPath (Join-Path $cache 'release-provisioned')
    if ((Test-Path -LiteralPath (Join-Path $cache 'release-startup.json')) -or
        (Test-Path -LiteralPath (Join-Path $localAppData 'SwAgentRelease\.sw-agent-update\request.json')) -or
        ($provisioned -and (Test-Path -LiteralPath $releaseExe))) {
        throw 'The packaged release owns or is repairing the default SW-Agent startup. Uninstall it first or use -Instance for an independent development installation.'
    }
}

# -RemoveTask: only this instance's task goes (tests' cleanup); nothing is built or installed.
if ($RemoveTask) {
    if (Unregister-BridgeTask $taskName) { Write-Note "Removed the scheduled task $taskName." }
    else { Write-Note "No scheduled task $taskName; nothing to remove." }
    return
}
# Decided before any work: a test task must be limited to SolidWorks the test owns (SPEC/02 section 2).
$knowledgeArgs = @(Get-DevKnowledgeArguments -Instance $Instance -KnowledgeZip $KnowledgeZip)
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
# Every install builds into an artifacts folder of its own, so that nothing built before is reused. A folder that sources are
# copied into keeps their older timestamps, and MSBuild would take an earlier output, built from other sources, as up to date
# (it installed a build with a safety check switched off once: docs/spikes/14-sw2024-mate-close-crash.md).
function Publish-App([string] $Staging, [string] $Artifacts) {
    $app = Join-Path $Staging 'app'
    $worker = Join-Path $app 'worker'
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Bridge\SwAgent.Bridge.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $app, '--artifacts-path', $Artifacts, '--nologo')
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Host\SwAgent.Host.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $worker, '--artifacts-path', $Artifacts, '--nologo')
    Invoke-Dotnet @('publish', (Join-Path $repoRoot 'src\SwAgent.Monitor\SwAgent.Monitor.csproj'), '-c', $Configuration, '-r', 'win-x64',
        '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-o', (Join-Path $app 'monitor'), '--artifacts-path', $Artifacts, '--nologo')

    # kit_help and the sw_query description read SwAgent.Kit.xml beside the bridge (SPEC/01 section
    # 3); the worker's publish carries it as Kit's documentation file.
    $kitXml = Join-Path $worker 'SwAgent.Kit.xml'
    if (-not (Test-Path -LiteralPath $kitXml)) { throw "The worker's publish has no SwAgent.Kit.xml ($worker)." }
    Copy-Item -LiteralPath $kitXml -Destination (Join-Path $app 'SwAgent.Kit.xml')
    foreach ($required in @('SwAgent.Bridge.exe', 'worker\SwAgent.Host.exe', 'SwAgent.Kit.xml', 'monitor\SwAgent.Monitor.exe', 'wezterm\cad.lua', 'notifications\show-toast.ps1')) {
        if (-not (Test-Path -LiteralPath (Join-Path $app $required))) { throw "The published app has no $required." }
    }
    $app
}

function Publish-Shim([string] $Staging, [string] $Artifacts) {
    $out = Join-Path $Staging 'shim'
    $project = Join-Path $repoRoot 'src\SwAgent.Shim\SwAgent.Shim.csproj'
    if (Test-MsvcLinker) {
        Invoke-Dotnet @('publish', $project, '-c', $Configuration, '-o', $out, '--artifacts-path', $Artifacts, '--nologo')
        $mode = 'Native AOT'
    }
    elseif ($RequireAot) {
        throw 'The shim is Native AOT, which needs the MSVC linker: install Visual Studio or its Build Tools with "Desktop development with C++", or run without -RequireAot.'
    }
    else {
        Add-InstallWarning ('No MSVC linker (Visual Studio "Desktop development with C++"), so the shim is not Native AOT: it is ' +
            'published self-contained, single-file and ReadyToRun. It runs the same code but starts slower, and the deny ' +
            'hook starts it on every Read, Edit, Write and Grep. Install the linker and run the install again for the AOT shim.')
        Invoke-Dotnet @('publish', $project, '-c', $Configuration, '-o', $out, '--artifacts-path', $Artifacts, '--nologo', '-p:PublishAot=false',
            '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=true')
        $mode = 'self-contained single-file, not AOT'
    }
    foreach ($required in @('SwAgent.Shim.exe', 'wsl\sw-agent-shim.sh', 'wsl\sw-agent-deny-check.sh')) {
        if (-not (Test-Path -LiteralPath (Join-Path $out $required))) { throw "The published shim has no $required." }
    }
    [pscustomobject]@{ Dir = $out; Mode = $mode }
}

# ---------------------------------------------------------------- what was installed

# app\install-record.json: what was built, so that a test or a live check can tell which build it ran.
#
# sourceSha256 is taken over the files the build read (src\ and the root build files): each file's git blob id, with CRLF read as
# LF, and its path, sorted by path. For an unchanged tree it equals the same digest over `git ls-tree -r <commit>`, which the live
# check compares with, so a copy that holds other sources than the commit it is said to be is found out. It does not cover what
# else the install ships from the tree (plugin\, tools\, wezterm\, knowledge.pin): it says which sources the programs came from.
function Get-SourceDigest {
    $files = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src') -Recurse -File | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })
    foreach ($name in @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')) {
        $path = Join-Path $repoRoot $name
        if (Test-Path -LiteralPath $path) { $files += Get-Item -LiteralPath $path }
    }
    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    $latin1 = [System.Text.Encoding]::GetEncoding(28591)
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($file in $files) {
        $text = $latin1.GetString([System.IO.File]::ReadAllBytes($file.FullName))
        if ($text.IndexOf([char]0) -lt 0) { $text = $text.Replace("`r`n", "`n") }
        $bytes = $latin1.GetBytes("blob $($text.Length)`0$text")
        $id = [System.BitConverter]::ToString($sha1.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()
        $lines.Add($file.FullName.Substring($repoRoot.TrimEnd('\').Length + 1).Replace('\', '/') + " $id")
    }
    $sorted = $lines.ToArray()
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $all = [System.Text.Encoding]::UTF8.GetBytes(($sorted -join "`n"))
    [System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($all)).Replace('-', '').ToLowerInvariant()
}

function Write-InstallRecord([string] $App, [string] $SourceDigest) {
    $commit = $SourceCommit
    $changed = $null
    if (-not $commit -and (Test-Path -LiteralPath (Join-Path $repoRoot '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
        # A function's own preference: git's messages on stderr must not end the install.
        $ErrorActionPreference = 'Continue'
        $head = & git -C $repoRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0) {
            $commit = "$head"
            $status = & git -C $repoRoot status --porcelain 2>$null
            if ($LASTEXITCODE -eq 0) { $changed = [bool] $status }
        }
        $ErrorActionPreference = 'Stop'
    }
    $hashes = [ordered] @{}
    foreach ($file in @(Get-ChildItem -LiteralPath $App -Recurse -File -Filter 'SwAgent*.dll' | Sort-Object FullName)) {
        $hashes[$file.FullName.Substring($App.TrimEnd('\').Length + 1)] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    $record = [ordered] @{
        commit = if ($commit) { "$commit" } else { 'unknown' }
        uncommittedChanges = $changed
        sourceSha256 = $SourceDigest
        configuration = $Configuration
        builtAt = [DateTime]::UtcNow.ToString('o')
        sha256 = $hashes
    }
    Write-TextFile (Join-Path $App 'install-record.json') ($record | ConvertTo-Json -Depth 4)
    Write-Note "Built from commit $($record.commit), sources $SourceDigest."
}

# ---------------------------------------------------------------- plugin

# One local marketplace (SPEC/01 section 10): plugin\common plus plugin\<side>, with the command
# lines, names and version filled in.
function Register-ClaudePlugin($Side) {
    try {
        $message = Install-ClaudePlugin $Side $marketplaceName $pluginId -ReplaceOtherSource
        Write-Note "$($Side.Name): $message"
        $script:summary.Add("$($Side.Name): $message")
    }
    catch {
        Add-InstallWarning "$($Side.Name): Claude Code plugin registration failed: $($_.Exception.Message)"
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
    # folder and its staging folder, nonempty marketplace roots, and each distro's launcher.
    $inTheWay = @($appDir, $staging)
    foreach ($path in $inTheWay) { Assert-OwnedOrMissing $path }
    $windowsMarketplace = Join-Path $pluginRoot 'windows'
    $wslMarketplace = Join-Path $pluginRoot 'wsl'
    $configPath = Join-Path $pluginRoot 'generate.json'
    $previous = if (Test-Path -LiteralPath $configPath) { Read-JsonFile $configPath }
    $keepWsl = $previous -and $previous.PSObject.Properties['wsl'] -and $previous.wsl
    $keepWindowsCodex = $previous -and $previous.PSObject.Properties['codexWindows'] -and $previous.codexWindows
    $keepWslCodex = $previous -and $previous.PSObject.Properties['codexWsl'] -and $previous.codexWsl
    Assert-OwnedPluginSide $windowsMarketplace
    if ($distros.Count -gt 0 -or $keepWsl) { Assert-OwnedPluginSide $wslMarketplace }
    if ($registerWindowsCodex -or $keepWindowsCodex) { Assert-OwnedPluginSide $codexWindows }
    if ($registerWslCodex -or $keepWslCodex) { Assert-OwnedPluginSide $codexWsl }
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
    # What a failed delete of an earlier build left behind.
    Get-ChildItem -LiteralPath $workDir -Directory -Filter 'build-*' | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    $artifacts = Join-Path $workDir ('build-' + [guid]::NewGuid().ToString('N'))
    $sourceDigest = Get-SourceDigest
    try {
        $app = Publish-App $staging $artifacts
        $shim = Publish-Shim $staging $artifacts
    }
    finally {
        Remove-Item -LiteralPath $artifacts -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ((Get-SourceDigest) -cne $sourceDigest) { throw 'The sources changed while they were built; nothing was installed.' }
    Write-InstallRecord $app $sourceDigest
    $bridgeVersion = (Get-Item -LiteralPath (Join-Path $app 'SwAgent.Bridge.exe')).VersionInfo.ProductVersion
    Write-Note "Bridge version $bridgeVersion; shim $($shim.Mode)."

    Write-Step 'Stopping SW-Agent'
    $bridgeWasRunning = Test-BridgeRunning
    # Even without registration, an existing task could let a shim start the bridge mid-swap.
    $taskWasDisabled = Disable-BridgeTask $taskName
    if ($taskWasDisabled) { Write-Note "Disabled the scheduled task $taskName for the swap." }
    Wait-BridgeQuit

    Write-Step 'Installing the app and the shim'
    Set-OwnedMarker $app
    Install-Folder $app $appDir
    Write-Note "Installed $appDir."
    $shimPath = Install-Shim (Join-Path $shim.Dir 'SwAgent.Shim.exe') $binDir
    $launcherTemplate = Join-Path $workDir 'sw-agent-shim.sh'
    Copy-Item -LiteralPath (Join-Path $shim.Dir 'wsl\sw-agent-shim.sh') -Destination $launcherTemplate -Force
    $script:summary.Add("app: $appDir (bridge $bridgeVersion; worker in worker\)")
    $script:summary.Add("shim: $shimPath ($($shim.Mode))")

    # A first tools.json, so a shim answers with this build's tool list before the bridge ever ran (SPEC/02 section 11.4).
    $bridgeExe = Join-Path $appDir 'SwAgent.Bridge.exe'
    $toolsJson = Join-Path $dataRoot 'tools.json'
    $written = Invoke-Process -FilePath $bridgeExe -Arguments @('--write-tools-json', $toolsJson)
    if ($written.ExitCode -ne 0) { throw "SwAgent.Bridge.exe --write-tools-json failed (exit $($written.ExitCode)): $(Format-ProcessOutput $written)" }
    Write-Note "Wrote $toolsJson."

    Write-Step 'Installing the knowledge package'
    if ($knowledgeArgs.Count -gt 0) {
        $installed = Invoke-Process -FilePath $bridgeExe -Arguments $knowledgeArgs
        if ($installed.ExitCode -ne 0) { throw "SwAgent.Bridge.exe $($knowledgeArgs[0]) failed (exit $($installed.ExitCode)): $(Format-ProcessOutput $installed)" }
        Write-Note (Format-ProcessOutput $installed)
        $script:summary.Add("knowledge package: $(Join-Path $dataRoot 'skills')")
    }
    else {
        Write-Note 'No -KnowledgeZip supplied; the test instance receives no knowledge package.'
    }
    Remove-LegacyKnowledgeClone $dataRoot

    Write-Step 'Generating local plugin marketplaces'
    $hookRoot = if ($keepWsl) { $previous.wsl.dataRoot }
    if ($distros.Count -gt 0) {
        # One WSL Claude marketplace. Its hook uses the first path, with extension fallback elsewhere.
        if (-not $hookRoot) { $hookRoot = $wslRoots[$distros[0]] }
        foreach ($distro in $distros) {
            if ($wslRoots[$distro] -cne $hookRoot) {
                Add-InstallWarning "WSL distro '$distro' sees the data root at $($wslRoots[$distro]), not $hookRoot, so the Claude hook falls back to the extension check."
            }
        }
    }
    $codex = if ($registerWindowsCodex) { Find-WindowsCodex }
    $wslGeneration = if ($hookRoot) { [ordered] @{ dataRoot = $hookRoot } }
    New-Item -ItemType Directory -Path $pluginRoot -Force | Out-Null
    Write-PluginGenerationConfig $configPath ([ordered] @{
        windows = $true
        wsl = $wslGeneration
        codexWindows = $keepWindowsCodex -or $null -ne $codex
        codexWsl = $keepWslCodex -or $registerWslCodex
    })
    $generationArgs = @('--generate-plugin')
    if ($Instance) { $generationArgs += @('--instance', $Instance) }
    $generated = Invoke-Process -FilePath $bridgeExe -Arguments $generationArgs
    if ($generated.ExitCode -ne 0) { throw "SwAgent.Bridge.exe --generate-plugin failed (exit $($generated.ExitCode)): $(Format-ProcessOutput $generated)" }
    Write-Note (Format-ProcessOutput $generated)
    $script:summary.Add("marketplaces: $pluginRoot")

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
            Register-ClaudePlugin @{ Name = 'Windows'; Exe = $claudeExe; Environment = $environment; Dir = $windowsMarketplace; WindowsDir = $windowsMarketplace }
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
                Register-ClaudePlugin @{ Name = $distro; Distro = $distro; Prefix = $prefix; Dir = "$root/plugin/wsl"; WindowsDir = $wslMarketplace }
            }
        }
    }

    if ($registerWindowsCodex -or $registerWslCodex) {
        Write-Step 'Registering the Codex plugin'
        $codexMarketplaceName = "sw-agent-codex$suffix"
        $codexPluginId = "sw-agent@$codexMarketplaceName"
        if ($registerWindowsCodex) {
            if ($null -eq $codex) { Write-Note 'Windows: Codex was not found. Skipping its plugin.' }
            else {
                $environment = @{}
                if ($CodexHome) { $environment.CODEX_HOME = $CodexHome }
                Register-CodexPlugin @{ Name = 'Windows'; Exe = $codex.Exe; Arguments = $codex.Arguments; Environment = $environment; Dir = $codexWindows } $codexPluginId
            }
        }
        if ($registerWslCodex) {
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

    if ($SkipTask) {
        Write-Note 'No task registration (-SkipTask).'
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
    # Restore an existing task we paused. A regular install also repairs a disabled task left by an interrupted run.
    if ((-not $SkipTask -or $taskWasDisabled) -and (Enable-BridgeTask $taskName)) {
        Write-Note "Enabled the scheduled task $taskName again."
    }
    # The staging folder never outlives a run, whether it ends here or fails.
    if ((Test-Path -LiteralPath $staging) -and (Test-OwnedFolder $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
}

Write-Step 'Starting SW-Agent at logon'
if ($Instance) {
    Write-Note 'Test instance: no Run entry.'
}
else {
    Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'SwAgent' -Value ('"' + $bridgeExe + '"')
    foreach ($marker in 'release-migrated', 'release-provisioned') {
        $path = Join-Path $dataRoot "cache\$marker"
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
    }
    Write-Note "HKCU Run entry SwAgent: ""$bridgeExe""."
    $script:summary.Add('Run entry: SwAgent (starts the bridge at logon)')
    # Windows 11 puts a new tray icon under the taskbar's ^; only the user may bring it out (never written here).
    $script:summary.Add('To keep the SW-Agent icon on the taskbar (not under ^): Settings > Personalization > Taskbar > Other system tray icons > SW-Agent: On. Windows remembers this for this install folder.')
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
        $startArgs = @{ FilePath = $bridgeExe; WorkingDirectory = $appDir; WindowStyle = 'Hidden' }
        if ($Instance) {
            $startArgs.ArgumentList = @('--instance', $Instance, '--test-headless', '--test-allow-none')
        }
        Start-Process @startArgs
        Write-Note "Started $bridgeExe."
    }
    $started = $true
}

Write-Step 'Done'
foreach ($line in $script:summary) { Write-Note $line }
if (-not $started) {
    $startHint = if ($taskRegistered) { "Start-ScheduledTask -TaskName '$taskName' (an agent session's first SolidWorks call does the same)" }
                 elseif ($Instance) { "& '$bridgeExe' --instance $Instance --test-headless --test-allow-none" }
                 else { "& '$bridgeExe' (or sign out and in)" }
    Write-Note "SW-Agent was not started. To start it: $startHint"
}
Write-Note 'New Claude Code sessions load the plugin; a running session needs /reload-plugins or a restart.'
if ($script:warnings.Count -gt 0) {
    Write-Host ''
    Write-Host "Finished with $($script:warnings.Count) warning(s):" -ForegroundColor Yellow
    foreach ($warning in $script:warnings) { Write-Host "  - $warning" -ForegroundColor Yellow }
}
