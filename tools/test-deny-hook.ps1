<#
.SYNOPSIS
    Acceptance 11 (SPEC/01 section 14): Read, Edit and Write of part.sldprt and PART.SLDPRT are
    denied by the installed plugin's deny hook, on Windows and in WSL; and (SPEC/11 section 5.1)
    Edit and Write of a data root's settings.json, which holds the user's safety mode, are denied
    while Read of it is allowed.

.DESCRIPTION
    Runs each hook the way Claude Code runs it, from the plugin the dev install generated: the
    PreToolUse entry in hooks\hooks.json under each Claude marketplace's current source. It
    matches the tool name and runs that hook with its command
    and arguments (exec form; ${CLAUDE_PLUGIN_ROOT} filled in; the WSL one inside the distro), and
    the hook's JSON on stdin. A denial is exit 0 with permissionDecision "deny" on stdout; a
    settings.json denial gives its own reason. Three control cases (other extensions, a
    settings.json outside a data root) must be allowed: exit 0 and no output.

    Needs the dev install (tools\dev-install.ps1); it never touches SolidWorks, and the files named
    need not exist. Exits 1 when any case fails.

.PARAMETER Instance
    The test instance whose install to check (its data root is SwAgentData-<name>).

.PARAMETER WslDistro
    The WSL distros to check. Default: the default distro.

.PARAMETER SkipWsl
    Check the Windows hook only.

.EXAMPLE
    tools\test-deny-hook.ps1
#>
[CmdletBinding()]
param(
    [string] $Instance,
    [string[]] $WslDistro,
    [switch] $SkipWsl
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\install.ps1')

# Case-sensitive, as SwAgent.Core's InstanceName (ValidatePattern ignores case).
if ($Instance -and $Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,31}$') {
    throw "-Instance '$Instance' is not a valid instance name (1-32 lower-case letters, digits or '-', not starting with '-')."
}

$suffix = if ($Instance) { "-$Instance" } else { '' }
$dataRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData$suffix"
$marketplaces = Join-Path $dataRoot 'plugin'

function Assert-PlainPluginPath([string] $Path, [bool] $Directory) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if (-not $item -or $item.PSIsContainer -ne $Directory) {
        throw "No installed plugin path at ${Path}: run tools\dev-install.ps1$(if ($Instance) { " -Instance $Instance" }) first."
    }
    if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
        throw "Refusing redirected plugin path: $Path"
    }
}

# Follow the same validated generation name used for Claude registration. Capture the path
# once so the hooks file and WSL's CLAUDE_PLUGIN_ROOT always refer to the same generation.
function Get-PluginRoot([string] $Side) {
    $marketplace = Join-Path $marketplaces $Side
    Assert-PlainPluginPath $marketplaces $true
    Assert-PlainPluginPath $marketplace $true
    Assert-PlainPluginPath (Join-Path $marketplace '.claude-plugin') $true
    Assert-PlainPluginPath (Join-Path $marketplace '.claude-plugin\marketplace.json') $false
    $plugin = Join-Path $marketplace (Get-ClaudeGenerationName $marketplace)
    Assert-PlainPluginPath $plugin $true
    Assert-PlainPluginPath (Join-Path $plugin 'hooks') $true
    Assert-PlainPluginPath (Join-Path $plugin 'hooks\hooks.json') $false
    $plugin
}

# The hook (command and arguments) a side's plugin runs for a tool, by its PreToolUse matchers. A
# matcher of letters, digits and '|' is a list of exact tool names (Claude Code's hooks reference).
function Get-Hook([string] $Side, [string] $PluginRoot, [string] $Tool) {
    $config = Read-JsonFile (Join-Path $PluginRoot 'hooks\hooks.json')
    foreach ($group in @($config.hooks.PreToolUse)) {
        if ($group.matcher -cnotmatch '^[A-Za-z0-9_|]+$') { throw "${Side}: matcher '$($group.matcher)' is not a plain list of tool names." }
        if (($group.matcher -split '\|') -ccontains $Tool) {
            $hook = @($group.hooks)[0]
            $hookArgs = if ($hook.PSObject.Properties['args']) { @($hook.args) } else { @() }
            return [pscustomobject]@{ Command = [string] $hook.command; Args = [string[]] $hookArgs }
        }
    }
    throw "${Side}: no PreToolUse hook matches $Tool."
}

function New-HookInput([string] $Tool, [string] $Path, [string] $Folder) {
    $toolInput = switch ($Tool) {
        'Read' { [ordered]@{ file_path = $Path } }
        'Edit' { [ordered]@{ file_path = $Path; old_string = 'a'; new_string = 'b' } }
        'Write' { [ordered]@{ file_path = $Path; content = 'x' } }
    }
    [ordered]@{
        session_id      = 'sw-agent-deny-test'
        cwd             = $Folder
        hook_event_name = 'PreToolUse'
        tool_name       = $Tool
        tool_input      = $toolInput
    } | ConvertTo-Json -Compress -Depth 5
}

# 'deny' for a SolidWorks file, 'deny-settings' for a data root's settings.json (SPEC/11 §5.1 item 4), or what went wrong.
function Get-Decision($Result) {
    if ($Result.ExitCode -ne 0) { return "exit $($Result.ExitCode)" }
    $text = $Result.StdOut.Trim()
    if (-not $text) { return 'allow' }
    try { $output = $text | ConvertFrom-Json } catch { return "unreadable output: $text" }
    if ($output.PSObject.Properties['hookSpecificOutput'] -and $output.hookSpecificOutput.permissionDecision -eq 'deny') {
        if ($output.hookSpecificOutput.permissionDecisionReason -like "*SW-Agent's settings.json*") { return 'deny-settings' }
        return 'deny'
    }
    "unexpected output: $text"
}

$cases = @(foreach ($tool in @('Read', 'Edit', 'Write')) {
        foreach ($name in @('part.sldprt', 'PART.SLDPRT')) { [pscustomobject]@{ Tool = $tool; File = $name; Expected = 'deny' } }
    })
$cases += [pscustomobject]@{ Tool = 'Read'; File = 'part.txt'; Expected = 'allow' }
$cases += [pscustomobject]@{ Tool = 'Write'; File = 'PART.SLDPRT.md'; Expected = 'allow' }
$cases += [pscustomobject]@{ Tool = 'Write'; File = 'settings.json'; Expected = 'allow' }

# A data root's settings.json holds the user's safety mode: file tools may read it but not change it. The paths are
# absolute, under this user's %LOCALAPPDATA% (from WSL its /mnt path), for the product's and a test instance's root.
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$settingsCases = @(foreach ($root in @('SwAgentData', 'SwAgentData-deny-test')) {
        foreach ($tool in @('Edit', 'Write')) { [pscustomobject]@{ Tool = $tool; Root = $root; Expected = 'deny-settings' } }
        [pscustomobject]@{ Tool = 'Read'; Root = $root; Expected = 'allow' }
    })

# Each side: where its paths are made, and for WSL the distro and the plugin's path there.
$sides = @([pscustomobject]@{ Name = 'Windows'; Side = 'windows'; Folders = @('C:\SwAgentDenyTest'); Distro = $null; WindowsRoot = (Get-PluginRoot 'windows'); WslRoot = $null; LocalAppData = $localAppData })
if (-not $SkipWsl) {
    $distros = @(if ($WslDistro) { $WslDistro } else { (Get-WslDistros).Default | Where-Object { $_ } })
    if ($distros.Count -gt 0) { $plugin = Get-PluginRoot 'wsl' }
    foreach ($distro in $distros) {
        $result = Invoke-Wsl $distro @('wslpath', '-u', $plugin)
        if ($result.ExitCode -ne 0) { throw "wslpath in ${distro} failed: $(Format-ProcessOutput $result)" }
        $local = Invoke-Wsl $distro @('wslpath', '-u', $localAppData)
        if ($local.ExitCode -ne 0) { throw "wslpath in ${distro} failed: $(Format-ProcessOutput $local)" }
        $sides += [pscustomobject]@{ Name = "WSL $distro"; Side = 'wsl'; Folders = @('/tmp/sw-agent-deny-test', '/mnt/c/SwAgentDenyTest'); Distro = $distro; WindowsRoot = $plugin; WslRoot = $result.StdOut.Trim(); LocalAppData = $local.StdOut.Trim() }
    }
}

$failures = 0
function Test-Case($Side, [string] $Tool, [string] $Path, [string] $Folder, [string] $Expected) {
    $hook = Get-Hook $Side.Side $Side.WindowsRoot $Tool
    $hookInput = New-HookInput $Tool $Path $Folder
    if ($Side.Side -eq 'windows') {
        $result = Invoke-Process -FilePath $hook.Command -Arguments $hook.Args -InputText $hookInput
    }
    else {
        $command = @($hook.Command) + @($hook.Args | ForEach-Object { $_.Replace('${CLAUDE_PLUGIN_ROOT}', $Side.WslRoot) })
        $result = Invoke-Wsl -Distro $Side.Distro -Command $command -InputText $hookInput
    }
    $got = Get-Decision $result
    $ok = $got -eq $Expected
    if (-not $ok) { $script:failures++ }
    $line = '{0,-4} {1,-11} {2,-5} {3,-44} {4}' -f $(if ($ok) { 'ok' } else { 'FAIL' }), $Side.Name, $Tool, $Path, $got
    if (-not $ok -and $result.StdErr.Trim()) { $line += " (stderr: $($result.StdErr.Trim()))" }
    Write-Host $line
}

foreach ($side in $sides) {
    foreach ($case in $cases) {
        foreach ($folder in $side.Folders) {
            $path = if ($side.Side -eq 'windows') { "$folder\$($case.File)" } else { "$folder/$($case.File)" }
            Test-Case $side $case.Tool $path $folder $case.Expected
        }
    }
    foreach ($case in $settingsCases) {
        $path = if ($side.Side -eq 'windows') { Join-Path $side.LocalAppData "$($case.Root)\settings.json" } else { "$($side.LocalAppData)/$($case.Root)/settings.json" }
        Test-Case $side $case.Tool $path $side.Folders[0] $case.Expected
    }
}

if ($failures -gt 0) {
    Write-Host "$failures case(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host 'All deny-hook cases passed.'
