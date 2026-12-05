param(
    [Parameter(Mandatory)][string]$BinaryPath,
    [Parameter(Mandatory)][string]$Launcher,
    [string]$Helper=(Join-Path $PSScriptRoot 'r3-save-coexistence.ps1'),
    [string]$FixtureBitmap
)
$ErrorActionPreference='Stop'
. $Helper
foreach ($file in 'SwAgent.Win32.dll','SwAgent.Core.dll') {
    [Reflection.Assembly]::LoadFrom((Join-Path $BinaryPath $file)) | Out-Null
}
Initialize-R3IsolationProbe
$before=[SwAgent.Win32.Windows.PrivateDesktop]::InputName()
$desktop=[SwAgent.Win32.Windows.PrivateDesktop]::Create()
$job=[SwAgent.Core.Processes.KillOnCloseJob]::new()
$case=Join-Path $env:TEMP ('r3-startup-test-' + [guid]::NewGuid().ToString('N'))
$child=$null

# Reuse only the actual generated function. Never execute top-level launcher code.
$parseErrors=$null
$syntax=[System.Management.Automation.Language.Parser]::ParseFile(
    (Resolve-Path -LiteralPath $Launcher).Path,[ref]$null,[ref]$parseErrors)
if ($parseErrors) { throw ($parseErrors | Out-String) }
$ownedStart=$syntax.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'OwnedStart'
}, $true)
if ($ownedStart.Count -ne 1) { throw 'Expected one generated OwnedStart function.' }
. ([scriptblock]::Create($ownedStart[0].Extent.Text))

try {
    New-Item -ItemType Directory -Path (Join-Path $case 't') | Out-Null
    $image="$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $code='Start-Sleep -Seconds 3; Add-Type -AssemblyName System.Windows.Forms; $owner=[Windows.Forms.Form]::new(); $owner.Show(); [Windows.Forms.MessageBox]::Show($owner,"R3 disposable modal body","R3 fixture alert") | Out-Null; [Windows.Forms.Application]::Run($owner)'
    $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $child=OwnedStart $image ('"'+$image+'" -NoProfile -Sta -EncodedCommand '+$encoded)
    $facts=[SwAgent.Win32.Processes.ProcessScan]::Read($child.pid)
    $private=[pscustomobject]@{Pid=$child.pid;Ticks=[string]$facts.Start.UtcTicks;Image=$image
        Version=$facts.ExeVersion;Session=$child.process.SessionId;Desktop=$desktop.Name}

    # Keep CAD-specific inventory synthetic. The delay, Windows isolation,
    # exact generations, job membership and observer are exercised natively.
    function Read-R3StartupCohort($External,$PrivateExpected,$PrivateObservation) {
        Read-R3Process $PrivateExpected.Pid -ExpectedPrivate $PrivateExpected -StartupPending -PrivateObservation $PrivateObservation
    }
    $external=@{Pid=$PID}
    try {
        Wait-R3PrivateDesktop $child $external $private $desktop $before 500
        throw 'The startup guard accepted a process before it created a GUI.'
    } catch {
        if ($_.Exception.Message -notlike 'Private desktop evidence timed out*') { throw }
    }
    $result=Wait-R3PrivateDesktop $child $external $private $desktop $before 12000
    if ($result.privateCad.Desktop -cne $desktop.Name) { throw 'The observer did not attest the private GUI.' }
    # Exercise the launcher polling path after startup, with an observer launched
    # from inside the strict process attestation rather than supplied by startup.
    function Assert-StrictPoll($Expected) {
        # Nested callers may use these local names without redefining the launcher scope.
        $before='Unrelated input'
        $desktop=$null
        $job=$null
        $case=$null
        $current=Read-R3Process $Expected.Pid -ExpectedPrivate $Expected
        Assert-R3IdentitySet @($Expected) @($current)
    }
    Assert-StrictPoll $private
    $originalInput=$before
    try {
        $before='Wrong launcher input'
        try {
            Assert-StrictPoll $private
            throw 'The launch guard accepted a different input desktop.'
        } catch {
            if ($_.Exception.Message -cne 'Private desktop proof changed.') { throw }
        }
    } finally { $before=$originalInput }
    $observation=Read-R3PrivateThreadDesktops @($child.pid)
    if ($observation.Desktops.Count -ne 1 -or $observation.Desktops[0] -cne $desktop.Name) {
        throw 'The private observer did not read the exact expected thread desktop.'
    }
    $wrong=$private.PSObject.Copy()
    $wrong.Desktop='UnexpectedDesktop'
    try {
        Read-R3Process $child.pid -ExpectedPrivate $wrong -PrivateObservation $observation
        throw 'The process guard accepted the wrong desktop.'
    } catch {
        if ($_.Exception.Message -notlike 'Cannot attest*desktop evidence unexpected*') { throw }
    }
    $images=[Collections.Generic.HashSet[long]]::new()
    $modalClock=[Diagnostics.Stopwatch]::StartNew()
    do {
        $modal=@(Read-R3StartupModalEvidence $child $private $desktop $before $images)
        if ($modal) { break }
        Start-Sleep -Milliseconds 100
    } while ($modalClock.ElapsedMilliseconds -lt 5000)
    $imageData=$modal[0].bitmap
    if (!$imageData -or $imageData.Length -le 54 -or $imageData[0] -ne 66 -or $imageData[1] -ne 77) {
        throw 'Failed to render the precise private fixture modal.'
    }
    $pixels=($imageData | Select-Object -Skip 54 | Sort-Object -Unique)
    if ($pixels.Count -lt 4) { throw 'The private modal bitmap did not contain rendered pixels.' }
    if ($FixtureBitmap) { [IO.File]::WriteAllBytes($FixtureBitmap,$imageData) }
    $modal[0].Remove('bitmap')
    $archivedModal=ConvertTo-Json -InputObject $modal -Depth 6 -Compress | ConvertFrom-Json
    $controls=@($archivedModal | ForEach-Object { $_.controls })
    if (!($controls | Where-Object { $_.ClassName -ceq 'Static' -and $_.Text -ceq 'R3 disposable modal body' }) -or
        !($controls | Where-Object { $_.ClassName -ceq 'Button' -and $_.Text -ceq 'OK' })) {
        throw 'Failed to read the startup modal text from the exact private fixture.'
    }
    $other=$private.PSObject.Copy()
    $other.Ticks='0'
    if (Read-R3StartupModalEvidence $child $other $desktop $before) {
        throw 'The diagnostic accepted a different process generation.'
    }
    $archive=Join-Path $case 'archive'
    New-Item -ItemType Directory -Path $archive | Out-Null
    $blockedImage=Join-Path $archive "cad-startup-modal-$($modal[0].hwnd).bmp"
    New-Item -ItemType Directory -Path $blockedImage | Out-Null
    $state=''
    $attempted=[Collections.Generic.HashSet[long]]::new()
    Write-R3StartupModalSample $child $private $desktop $before $attempted $archive ([ref]$state)
    $modalArchive=Join-Path $archive 'cad-startup-modals.jsonl'
    $record=Get-Content -Raw -LiteralPath $modalArchive | ConvertFrom-Json
    if (!$record.modals[0].bitmapFailure -or $record.modals[0].hwnd -ne $modal[0].hwnd -or
        $record.modals[0].controls.Text -cnotcontains 'R3 disposable modal body') {
        throw 'Modal metadata was lost when writing the bitmap failed.'
    }
    '{}' | Set-Content (Join-Path $archive 'status.json')
    $attempted.Clear()
    $state=''
    Write-R3StartupModalSample $child $private $desktop $before $attempted $archive ([ref]$state)
    if ($attempted.Count -ne 0 -or @(Get-Content -LiteralPath $modalArchive).Count -ne 1) {
        throw 'The diagnostic still sampled the visible modal after worker readiness.'
    }
    Write-Output 'R3 native delayed private GUI, bounded startup, nested polling, desktop refusal and modal diagnostics verified.'
} finally {
    $job.Dispose()
    if ($child) {
        if (!$child.process.WaitForExit(5000)) { throw 'The owned GUI did not retire.' }
        $child.process.Dispose()
    }
    $desktop.Dispose()
    if ($blockedImage -and (Test-Path -LiteralPath $blockedImage)) { Remove-Item -LiteralPath $blockedImage }
    if ($archive -and (Test-Path -LiteralPath $archive)) {
        foreach ($file in Get-ChildItem -LiteralPath $archive -File) { Remove-Item -LiteralPath $file.FullName }
        Remove-Item -LiteralPath $archive
    }
    if (Test-Path -LiteralPath $case) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $case 't') -File) { Remove-Item -LiteralPath $file.FullName }
        Remove-Item -LiteralPath (Join-Path $case 't')
        Remove-Item -LiteralPath $case
    }
}
