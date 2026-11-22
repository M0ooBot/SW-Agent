# Run from PowerShell 7 in an interactive Windows session. The bridge and local
# fixture feed must be Debug builds. The bridge runs with its own test instance.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $BridgeExe,
    [Parameter(Mandatory)] [string] $FeedExe,
    [Parameter(Mandatory)] [string] $Evidence,
    [switch] $WithStandInWorker
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\process.ps1')
$bridgePath = (Resolve-Path -LiteralPath $BridgeExe).Path
$feedPath = (Resolve-Path -LiteralPath $FeedExe).Path
if (Test-Path -LiteralPath $Evidence) { throw 'Use a new evidence folder.' }
$evidencePath = (New-Item -ItemType Directory -Path $Evidence).FullName
$instance = 'phasef3toast-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$instance"
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipeName = "SwAgent-$sid-$instance"
$appId = "SwAgent.Bridge.$instance"
$ps51 = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'

function Start-Fixture([string] $Path, [string[]] $Arguments, [bool] $Capture = $false) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $Capture
    $info.RedirectStandardOutput = $Capture
    foreach ($value in $Arguments) { $info.ArgumentList.Add($value) }
    [Diagnostics.Process]::Start($info)
}

function Wait-For([scriptblock] $Condition, [string] $What, [int] $Seconds = 20) {
    $end = [datetime]::UtcNow.AddSeconds($Seconds)
    while ([datetime]::UtcNow -lt $end) {
        $result = & $Condition
        if ($result) { return $result }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for $What. Instance: $instance."
}

function Invoke-BridgeConnection([string] $Role, [scriptblock] $Exchange) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(500)
        $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8, $false, 1024, $true)
        $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 1024, $true)
        $writer.AutoFlush = $true
        try {
            $hello = @{ role = $Role; protocol = 2; client = 'desktop-acceptance'; sessionId = [Guid]::NewGuid().ToString('N') }
            if ($Role -eq 'agent') { $hello.caller = 'windows' }
            $writer.WriteLine(($hello | ConvertTo-Json -Compress))
            if (-not (($reader.ReadLine() | ConvertFrom-Json).ok)) { throw 'Bridge rejected fixture hello.' }
            & $Exchange $reader $writer
        }
        finally { $writer.Dispose(); $reader.Dispose() }
    }
    finally { $pipe.Dispose() }
}

function Invoke-Fixture([string] $Command) {
    Invoke-BridgeConnection test {
        param($reader, $writer)
        $writer.WriteLine($Command)
        $reply = $reader.ReadLine() | ConvertFrom-Json
        if (-not $reply.ok) { throw $reply.error }
        if ($reply.PSObject.Properties['message']) { return $reply.message }
    }
}

function Test-ReadOnlyHandoff {
    Invoke-BridgeConnection agent {
        param($reader, $writer)
        $writer.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"Fixture handoff","version":"1"}}}')
        [void] $reader.ReadLine()
        $writer.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
        $writer.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sw_feature_tree","arguments":{"file":"C:\\Fixture\\finding-read-only.sldprt"}}}')
        $reply = $reader.ReadLine() | ConvertFrom-Json
        $result = $reply.result.content[0].text | ConvertFrom-Json
        $readOnly = @($result.findings | Where-Object kind -eq 'leftReadOnly')
        $other = @($result.findings | Where-Object kind -eq 'shownForUser')
        if ($readOnly.Count -ne 2 -or $readOnly[0].path -ceq $readOnly[1].path -or $other.Count -ne 1) {
            throw 'The MCP result did not preserve the case-variant and unrelated findings.'
        }
    }
    $notice = {
        Get-History | Where-Object { $_.toast.visual.binding.text[0] -eq 'SolidWorks left the document read-only' }
    }
    Wait-For $notice 'read-only handoff notification' | Out-Null
    Wait-For { Get-History | Where-Object { $_.OuterXml -match 'OtherFinding\.sldprt' } } 'unrelated findings notification' | Out-Null
    $history = @(Get-History)
    $entries = @($history | Where-Object { $_.OuterXml -match 'Handoff\.sldprt|SolidWorks still reports the document as read-only' })
    if ($entries.Count -ne 1 -or $entries[0].toast.visual.binding.text[0] -ne 'SolidWorks left the document read-only') {
        throw 'Expected exactly one explanation for the affected document.'
    }
    $entries[0].OuterXml | Set-Content -Encoding utf8 (Join-Path $evidencePath 'read-only-handoff.xml')
    $mixed = @($history | Where-Object { $_.OuterXml -match 'OtherFinding\.sldprt' })
    if ($mixed.Count -ne 1 -or $mixed[0].OuterXml -notmatch 'Shown in SolidWorks') {
        throw 'The unrelated finding did not reach the generic desktop notice.'
    }
    $mixed[0].OuterXml | Set-Content -Encoding utf8 (Join-Path $evidencePath 'other-finding.xml')
}

function Wait-Ready {
    Wait-For { try { Invoke-Fixture 'knowledge-status' } catch [TimeoutException] { $null } } 'the isolated bridge pipe' | Out-Null
}

function Get-History {
    $read = @'
$manager = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
@($manager::History.GetHistory('APP_ID') | ForEach-Object { $_.Content.GetXml() }) | ConvertTo-Json -Compress
'@
    $result = Invoke-Process -FilePath $ps51 -Arguments @('-NoProfile', '-NonInteractive', '-Command', $read.Replace('APP_ID', $appId))
    if ($result.ExitCode -ne 0) { throw (Format-ProcessOutput $result) }
    if ($result.StdOut.Trim()) { ($result.StdOut | ConvertFrom-Json) | ForEach-Object { [xml] $_ } }
}

function Find-Notice([string] $Version) {
    Get-History | Where-Object { $_.toast.visual.binding.text[0] -eq "Knowledge update $Version" } | Select-Object -First 1
}

function Find-Review([Diagnostics.Process] $Bridge) {
    $desktop = [Windows.Automation.AutomationElement]::RootElement
    $process = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $Bridge.Id)
    $desktop.FindAll([Windows.Automation.TreeScope]::Children, $process) | Where-Object {
        $_.Current.Name -eq 'SW-Agent: knowledge update'
    } | Select-Object -First 1
}

function Open-Notification([xml] $Notification) {
    $activate = $Notification.toast.actions.action
    if ($activate.content -ne 'Review' -or $activate.activationType -ne 'protocol') { throw 'Review action is absent.' }
    Start-Process -FilePath $activate.arguments
}

function Assert-NoReview([xml] $Notification, [Diagnostics.Process] $Bridge) {
    $token = ([uri] $Notification.toast.actions.action.arguments).AbsolutePath.Substring(1)
    $logs = Get-ChildItem -LiteralPath (Join-Path $root 'logs') -Filter 'bridge-*.log'
    $matches = { @($logs | Select-String -SimpleMatch 'tray.toastStale' | Where-Object { $_.Line.Contains($token) }).Count }
    $old = & $matches
    Open-Notification $Notification
    Wait-For { (& $matches) -gt $old } 'stale activation' | Out-Null
    if (Find-Review $Bridge) { throw 'A stale activation opened a review.' }
}

function Approve-Pending([string] $Version) {
    $receipt = Get-Content -LiteralPath (Join-Path $root "skills.pending\$Version.release.json") -Raw | ConvertFrom-Json
    Invoke-Fixture "knowledge-install-pending $Version $($receipt.packageSha256)" | Out-Null
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$feed = Start-Fixture $feedPath @((Join-Path $evidencePath 'feed')) $true
$bridge = $null
try {
    $url = $feed.StandardOutput.ReadLine()
    $pin = $feed.StandardOutput.ReadLine().Substring(5)
    $zip = $feed.StandardOutput.ReadLine().Substring(5)
    [void] $feed.StandardOutput.ReadLine()
    $feed.StandardInput.AutoFlush = $true
    $install = Start-Fixture $bridgePath @('--instance', $instance, '--install-knowledge-zip', $zip)
    $install.WaitForExit()
    if ($install.ExitCode) { throw "Fixture package setup exited $($install.ExitCode)." }
    $install.Dispose()

    $options = @('--instance', $instance, '--test-allow-none', '--test-commands', '--test-dialog-no-activate',
        '--test-knowledge-feed', $url, '--test-knowledge-pin', $pin)
    $bridge = Start-Fixture $bridgePath $options
    Wait-Ready
    if ($WithStandInWorker) { Test-ReadOnlyHandoff }
    foreach ($version in @('2.1.0', '2.2.0')) {
        $feed.StandardInput.WriteLine("latest $version changed")
        [void] $feed.StandardOutput.ReadLine()
        $report = Invoke-Fixture 'knowledge-check'
        if (-not $report.Contains($version) -or -not $report.Contains('pending')) { throw $report }
        Wait-For { Find-Notice $version } "native toast $version" | Out-Null
    }
    Start-Sleep -Seconds 8
    $noticeA = Find-Notice '2.1.0'
    $noticeB = Find-Notice '2.2.0'
    if (-not $noticeA -or -not $noticeB) { throw 'The overlapping notifications were not retained.' }
    @($noticeA.OuterXml, $noticeB.OuterXml) | Set-Content -Encoding utf8 (Join-Path $evidencePath 'notification-history.txt')
    Assert-NoReview $noticeA $bridge
    Open-Notification $noticeB
    $review = Wait-For { Find-Review $bridge } 'review window B'
    $id = [Windows.Automation.AutomationElement]::AutomationIdProperty
    $scope = [Windows.Automation.TreeScope]::Descendants
    $header = $review.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($id, 'KnowledgeHeader'))
    if ($header.Current.Name -notmatch '2\.2\.0') { throw "The live action did not open the expected review: $($header.Current.Name)" }
    $header.Current.Name | Set-Content -Encoding utf8 (Join-Path $evidencePath 'review-header.txt')
    $later = $review.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($id, 'KnowledgeLater'))
    $later.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Wait-For { -not (Find-Review $bridge) } 'closing the review' | Out-Null

    $feed.StandardInput.WriteLine('latest 2.3.0 changed')
    [void] $feed.StandardOutput.ReadLine()
    Invoke-Fixture 'knowledge-check' | Out-Null
    $noticeC = Wait-For { Find-Notice '2.3.0' } 'native toast C'
    Approve-Pending '2.3.0'
    Assert-NoReview $noticeC $bridge

    $feed.StandardInput.WriteLine('latest 2.4.0 changed')
    [void] $feed.StandardOutput.ReadLine()
    Invoke-Fixture 'knowledge-check' | Out-Null
    $noticeD = Wait-For { Find-Notice '2.4.0' } 'native toast D'

    Invoke-Fixture 'quit-by-user' | Out-Null
    if (-not $bridge.WaitForExit(10000)) { throw 'Fixture bridge did not stop on request.' }
    $bridge.Dispose()
    $bridge = Start-Fixture $bridgePath $options
    Wait-Ready
    Wait-For { (Invoke-Fixture 'knowledge-status') -match '2\.4\.0 waiting for review' } 'the same pending package on restart' | Out-Null
    Assert-NoReview $noticeD $bridge

    Invoke-Fixture 'quit-by-user' | Out-Null
    if (-not $bridge.WaitForExit(10000)) { throw 'Fixture bridge did not stop before warning verification.' }
    $bridge.Dispose()
    $bridge = Start-Fixture $bridgePath ($options + '--test-crash-at-start')
    Wait-Ready
    $failureNotice = {
        Get-History | Where-Object { $_.toast.visual.binding.text[1] -like '*worker failed to start*' } | Select-Object -First 1
    }
    Wait-For $failureNotice 'worker-start warning' 55 | Out-Null
    Start-Sleep -Seconds 8
    $retainedWarning = & $failureNotice
    if (-not $retainedWarning) { throw 'The worker-start warning left native history with its banner.' }
    $retainedWarning.OuterXml | Set-Content -Encoding utf8 (Join-Path $evidencePath 'retained-warning.xml')
    Copy-Item -Path (Join-Path $root 'logs\bridge-*.log') -Destination $evidencePath
    Write-Host "Retained overlapping native notices, current review and stale activations passed for $instance."
}
finally {
    if ($bridge) {
        if (-not $bridge.HasExited) { $bridge.Kill($true); $bridge.WaitForExit() }
        $bridge.Dispose()
    }
    if (-not $feed.HasExited) {
        $feed.StandardInput.WriteLine('quit')
        if (-not $feed.WaitForExit(5000)) { $feed.Kill($true) }
    }
    $feed.Dispose()
    # Scope cleanup to the exact generated registration and native history.
    $cleanup = @'
$manager = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
$manager::History.Clear('APP_ID')
'@
    $removed = Invoke-Process -FilePath $ps51 -Arguments @('-NoProfile', '-NonInteractive', '-Command', $cleanup.Replace('APP_ID', $appId))
    if ($removed.ExitCode -ne 0) { Write-Warning (Format-ProcessOutput $removed) }
    $registry = [Microsoft.Win32.Registry]::CurrentUser
    $registry.DeleteSubKeyTree("Software\Classes\AppUserModelId\$appId", $false)
    $registry.DeleteSubKeyTree("Software\Classes\sw-agent-notice-$instance", $false)
}
