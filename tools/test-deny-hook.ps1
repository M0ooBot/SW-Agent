<#
.SYNOPSIS
    Acceptance 11 (SPEC/01 section 14): Read, Edit and Write of part.sldprt and PART.SLDPRT are
    denied by the installed plugin's deny hook, on Windows and in WSL.

.DESCRIPTION
    Runs each hook the way Claude Code runs it, from the plugin the dev install generated: the
    PreToolUse entry of <data root>\plugin\windows\sw-agent\hooks\hooks.json and of
    <data root>\plugin\wsl\sw-agent\hooks\hooks.json whose matcher names the tool, with its command
    and arguments (exec form; ${CLAUDE_PLUGIN_ROOT} filled in; the WSL one inside the distro), and
    the hook's JSON on stdin. A denial is exit 0 with permissionDecision "deny" on stdout. Two
    control cases (other extensions) must be allowed: exit 0 and no output.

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

# Case-sensitive, as SwAgent.Core's InstanceName (ValidatePattern ignores case).
if ($Instance -and $Instance -cnotmatch '^[a-z0-9][a-z0-9-]{0,31}$') {
    throw "-Instance '$Instance' is not a valid instance name (1-32 lower-case letters, digits or '-', not starting with '-')."
}

$suffix = if ($Instance) { "-$Instance" } else { '' }
$dataRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData$suffix"
$utf8 = New-Object System.Text.UTF8Encoding($false)

# The hook (command and arguments) a side's plugin runs for a tool, by its PreToolUse matchers. A
# matcher of letters, digits and '|' is a list of exact tool names (Claude Code's hooks reference).
function Get-Hook([string] $Side, [string] $Tool) {
    $path = Join-Path $dataRoot "plugin\$Side\sw-agent\hooks\hooks.json"
    if (-not (Test-Path -LiteralPath $path)) { throw "No ${path}: run tools\dev-install.ps1$(if ($Instance) { " -Instance $Instance" }) first." }
    $config = [System.IO.File]::ReadAllText($path, $utf8) | ConvertFrom-Json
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

function Get-Decision($Result) {
    if ($Result.ExitCode -ne 0) { return "exit $($Result.ExitCode)" }
    $text = $Result.StdOut.Trim()
    if (-not $text) { return 'allow' }
    try { $output = $text | ConvertFrom-Json } catch { return "unreadable output: $text" }
    if ($output.PSObject.Properties['hookSpecificOutput'] -and $output.hookSpecificOutput.permissionDecision -eq 'deny') { return 'deny' }
    "unexpected output: $text"
}

$cases = @(foreach ($tool in @('Read', 'Edit', 'Write')) {
        foreach ($name in @('part.sldprt', 'PART.SLDPRT')) { [pscustomobject]@{ Tool = $tool; File = $name; Expected = 'deny' } }
    })
$cases += [pscustomobject]@{ Tool = 'Read'; File = 'part.txt'; Expected = 'allow' }
$cases += [pscustomobject]@{ Tool = 'Write'; File = 'PART.SLDPRT.md'; Expected = 'allow' }

# Each side: where its paths are made, and for WSL the distro and the plugin's path there.
$sides = @([pscustomobject]@{ Name = 'Windows'; Side = 'windows'; Folders = @('C:\SwAgentDenyTest'); Distro = $null; PluginRoot = $null })
if (-not $SkipWsl) {
    $distros = if ($WslDistro) { $WslDistro } else { @((Get-WslDistros).Default | Where-Object { $_ }) }
    foreach ($distro in $distros) {
        $result = Invoke-Wsl $distro @('wslpath', '-u', (Join-Path $dataRoot 'plugin\wsl\sw-agent'))
        if ($result.ExitCode -ne 0) { throw "wslpath in ${distro} failed: $(Format-ProcessOutput $result)" }
        $sides += [pscustomobject]@{ Name = "WSL $distro"; Side = 'wsl'; Folders = @('/tmp/sw-agent-deny-test', '/mnt/c/SwAgentDenyTest'); Distro = $distro; PluginRoot = $result.StdOut.Trim() }
    }
}

$failures = 0
foreach ($side in $sides) {
    foreach ($case in $cases) {
        $hook = Get-Hook $side.Side $case.Tool
        foreach ($folder in $side.Folders) {
            $path = if ($side.Side -eq 'windows') { "$folder\$($case.File)" } else { "$folder/$($case.File)" }
            $hookInput = New-HookInput $case.Tool $path $folder
            if ($side.Side -eq 'windows') {
                $result = Invoke-Process -FilePath $hook.Command -Arguments $hook.Args -InputText $hookInput
            }
            else {
                $command = @($hook.Command) + @($hook.Args | ForEach-Object { $_.Replace('${CLAUDE_PLUGIN_ROOT}', $side.PluginRoot) })
                $result = Invoke-Wsl -Distro $side.Distro -Command $command -InputText $hookInput
            }
            $got = Get-Decision $result
            $ok = $got -eq $case.Expected
            if (-not $ok) { $failures++ }
            $line = '{0,-4} {1,-11} {2,-5} {3,-44} {4}' -f $(if ($ok) { 'ok' } else { 'FAIL' }), $side.Name, $case.Tool, $path, $got
            if (-not $ok -and $result.StdErr.Trim()) { $line += " (stderr: $($result.StdErr.Trim()))" }
            Write-Host $line
        }
    }
}

if ($failures -gt 0) {
    Write-Host "$failures case(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host 'All deny-hook cases passed.'
