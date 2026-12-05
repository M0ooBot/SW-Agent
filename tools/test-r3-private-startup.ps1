param(
    [Parameter(Mandatory)][string]$BinaryPath,
    [string]$Helper=(Join-Path $PSScriptRoot 'r3-save-coexistence.ps1')
)
$ErrorActionPreference='Stop'
. $Helper
foreach ($file in 'SwAgent.Win32.dll','SwAgent.Core.dll') {
    [Reflection.Assembly]::LoadFrom((Join-Path $BinaryPath $file)) | Out-Null
}
Initialize-R3IsolationProbe
$inputBefore=[SwAgent.Win32.Windows.PrivateDesktop]::InputName()
$desktop=[SwAgent.Win32.Windows.PrivateDesktop]::Create()
$job=[SwAgent.Core.Processes.KillOnCloseJob]::new()
$case=Join-Path $env:TEMP ('r3-startup-test-' + [guid]::NewGuid().ToString('N'))
$child=$null

function OwnedStart([string]$image,[string]$command) {
    $factory=[Func[System.Runtime.InteropServices.SafeHandle,SwAgent.Win32.Processes.SuspendedDesktopProcess]]{
        param($handle)
        [SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create(
            $image,$command,$case,$desktop.StartupName,$handle)
    }
    $launch=$job.UseLaunchHandle[SwAgent.Win32.Processes.SuspendedDesktopProcess]($factory)
    try {
        $process=$launch.Process
        $launch.Resume()
        @{process=$process;pid=$process.Id}
    } finally { $launch.Dispose() }
}

try {
    New-Item -ItemType Directory -Path (Join-Path $case 't') | Out-Null
    $image="$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $code='Start-Sleep -Seconds 3; Add-Type -AssemblyName System.Windows.Forms; [Windows.Forms.Application]::Run([Windows.Forms.Form]::new())'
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
        Wait-R3PrivateDesktop $child $external $private $desktop $inputBefore 500
        throw 'The startup guard accepted a process before it created a GUI.'
    } catch {
        if ($_.Exception.Message -notlike 'Private desktop evidence timed out*') { throw }
    }
    $result=Wait-R3PrivateDesktop $child $external $private $desktop $inputBefore 12000
    if ($result.privateCad.Desktop -cne $desktop.Name) { throw 'The observer did not attest the private GUI.' }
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
    Write-Output 'R3 native delayed private GUI, strict desktop conflict and bounded startup verified.'
} finally {
    $job.Dispose()
    if ($child) {
        if (!$child.process.WaitForExit(5000)) { throw 'The owned GUI did not retire.' }
        $child.process.Dispose()
    }
    $desktop.Dispose()
    if (Test-Path -LiteralPath $case) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $case 't') -File) { Remove-Item -LiteralPath $file.FullName }
        Remove-Item -LiteralPath (Join-Path $case 't')
        Remove-Item -LiteralPath $case
    }
}
