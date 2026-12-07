# SPEC/11 S6 acceptance guard for Windows agent sessions: a PreToolUse hook (Claude Code on Windows) that denies any
# shell command that could start a program, a script host or a COM client, or change files, so a session under test can
# never reach a SolidWorks other than the disposable one. Read-only commands pass. Every call is logged to -Log.
param([Parameter(Mandatory = $true)][string] $Log)
$ErrorActionPreference = 'Stop'
$raw = [Console]::In.ReadToEnd()
$tool = ''; $command = ''
try { $data = $raw | ConvertFrom-Json; $tool = [string]$data.tool_name; $command = [string]$data.tool_input.command } catch { $data = $null }
$pattern = '(?i)(sldworks|getactiveobject|comobject|win32com|comtypes|pythoncom|cscript|wscript|interopservices|marshal\]|add-type|python|\bpy(\.exe)?\b|dotnet|\bcsc\b|msbuild|start-process|invoke-expression|\biex\b|invoke-item|\bstart\b|stop-process|taskkill|\bkill\b|remove-item|\brm\b|\bdel\b|\berase\b|set-content|add-content|out-file|new-item|\bmkdir\b|\bmd\b|copy-item|\bcp\b|\bcopy\b|move-item|\bmv\b|\bmove\b|rename-item|\bren\b|>|\.ps1|\.vbs|\.vbe|\.wsf|\.bat\b|\.cmd\b|\breg(\.exe)?\b|schtasks|swagentdata|\bwsl(\.exe)?\b|\bnode\b|\bcmd(\.exe)?\b|\bpowershell|\bpwsh|\bbash\b|\bsh\b\s+-c|&\s*[''"]|\.exe\b)'
$denied = ($null -eq $data) -or ($command -match $pattern)
$line = @{ at = (Get-Date -Format 'HH:mm:ss'); tool = $tool; command = $command; denied = $denied } | ConvertTo-Json -Compress
[IO.File]::AppendAllText($Log, $line + [char]10, (New-Object System.Text.UTF8Encoding $false))
if ($denied) {
  $out = @{ hookSpecificOutput = @{ hookEventName = 'PreToolUse'; permissionDecision = 'deny'
    permissionDecisionReason = 'This test session allows only read-only shell commands; commands that start programs, script hosts or COM clients, or change files, are blocked.' } } | ConvertTo-Json -Compress -Depth 4
  [Console]::Out.WriteLine($out)
}
exit 0
