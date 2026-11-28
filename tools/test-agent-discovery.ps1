# Exercise the tray's discovery script with disposable stand-ins. No client CLI is invoked.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scratch = Join-Path ([IO.Path]::GetTempPath()) "sw-agent-discovery-$([Guid]::NewGuid().ToString('N'))"
try {
    $lib = (New-Item -ItemType Directory -Path (Join-Path $scratch 'lib') -Force).FullName
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'agent-setup.ps1'), (Join-Path $PSScriptRoot 'dev-install-wsl.sh') -Destination $scratch
    New-Item -ItemType File -Path (Join-Path $lib 'install.ps1') | Out-Null
    @'
function Find-WindowsClaude {
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot "claude-probe-failure")) { throw "Claude probe failed" }
    "stand-in"
}
'@ | Set-Content -LiteralPath (Join-Path $lib 'claude.ps1')
    'function Find-WindowsCodex { if (Test-Path -LiteralPath (Join-Path $PSScriptRoot "codex-installed")) { "stand-in" } }' |
        Set-Content -LiteralPath (Join-Path $lib 'codex.ps1')
    @'
function Get-WslDistros {
    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot "registry-unavailable")) { throw "Registry unavailable" }
    @{ Names = @("Debian", "Broken distro", "Ubuntu", "No clients") }
}
function Invoke-Wsl($Distro, $Command, $InputText, $Deadline) {
    if (($Command -join " ") -ne "sh -s -- discover-clients" -or !$InputText.Contains("locate_cli") -or $Deadline -le [datetime]::UtcNow) {
        throw "Unexpected WSL command."
    }
    if ($Distro -eq "Broken distro") { throw "Distro unavailable" }
    $output = switch ($Distro) {
        "Debian" { "Codex" }
        "Ubuntu" { "Claude" }
        default { "" }
    }
    [pscustomobject] @{ ExitCode = 0; StdOut = $output }
}
'@ | Set-Content -LiteralPath (Join-Path $lib 'process.ps1')

    $powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $script = Join-Path $scratch 'agent-setup.ps1'
    function Discover {
        $json = & $powershell -NoProfile -NonInteractive -File $script -Action Discover
        if ($LASTEXITCODE -ne 0) { throw "Discovery script exited with $LASTEXITCODE." }
        $json | ConvertFrom-Json
    }

    $first = Discover
    $pairs = @($first.Targets | ForEach-Object { "$($_.Client)/$($_.Distro)" }) -join ','
    if ($pairs -cne 'Claude/,Codex/Debian,Claude/Ubuntu' -or $first.Issues.Count -ne 1 -or
        $first.Issues[0] -notlike "*Broken distro*Distro unavailable*") {
        throw "Discovery did not isolate targets and the failing distro. $($first | ConvertTo-Json -Compress)"
    }

    New-Item -ItemType File -Path (Join-Path $lib 'codex-installed'), (Join-Path $lib 'registry-unavailable') | Out-Null
    $rescan = Discover
    $pairs = @($rescan.Targets | ForEach-Object { "$($_.Client)/$($_.Distro)" }) -join ','
    if ($pairs -cne 'Claude/,Codex/' -or $rescan.Issues.Count -ne 1 -or $rescan.Issues[0] -notlike 'WSL discovery failed.*') {
        throw "Rescan did not add the new Windows client independently of WSL. $($rescan | ConvertTo-Json -Compress)"
    }

    Remove-Item -LiteralPath (Join-Path $lib 'registry-unavailable'), (Join-Path $scratch 'dev-install-wsl.sh')
    New-Item -ItemType File -Path (Join-Path $lib 'claude-probe-failure') | Out-Null
    $isolated = Discover
    $pairs = @($isolated.Targets | ForEach-Object { "$($_.Client)/$($_.Distro)" }) -join ','
    if ($pairs -cne 'Codex/' -or $isolated.Issues.Count -ne 2 -or
        $isolated.Issues[0] -notlike '*Claude probe failed*' -or $isolated.Issues[1] -notlike '*WSL discovery helper*') {
        throw "A Windows locator or WSL helper failure hid another Windows client. $($isolated | ConvertTo-Json -Compress)"
    }
    Write-Output 'Agent discovery verified independent targets, WSL and locator failures, and Windows rescan.'
}
finally {
    if (Test-Path -LiteralPath $scratch) {
        $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
        if ($resolved -ne $scratch) { throw "Unexpected test directory '$resolved'." }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
