[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Folder,
    [ValidatePattern('^[a-z0-9][a-z0-9-]{0,31}$')] [string] $Instance
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$folderItem = Get-Item -LiteralPath $Folder
if (-not $folderItem.PSIsContainer) { throw "Not a project folder: $Folder" }
$wezterm = Get-Command wezterm.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $wezterm) { throw 'Install WezTerm and put wezterm.exe on PATH.' }
$claude = Get-Command claude.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$claudeExe = if ($claude) { $claude.Source } else { Join-Path $env:USERPROFILE '.local\bin\claude.exe' }
if (-not (Test-Path -LiteralPath $claudeExe -PathType Leaf)) { throw 'Install the Windows Claude Code CLI before launching the CAD profile.' }

$old = @{}
$variables = @{
    SW_AGENT_CAD_FOLDER = $folderItem.FullName
    SW_AGENT_CAD_INSTANCE = $Instance
    SW_AGENT_CAD_CLAUDE = $claudeExe
}
try {
    foreach ($key in $variables.Keys) {
        $old[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $variables[$key], 'Process')
    }
    $class = if ($Instance) { "SwAgentCAD-$Instance" } else { 'SwAgentCAD' }
    & $wezterm.Source --config-file (Join-Path $PSScriptRoot 'cad.lua') start --always-new-process --class $class --cwd $folderItem.FullName
    if ($LASTEXITCODE -ne 0) { throw "WezTerm exited with code $LASTEXITCODE." }
}
finally {
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
}
