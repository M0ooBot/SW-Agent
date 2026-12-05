# Run from an idle Windows operator console using PowerShell with the Debug Smoke .NET runtime.
# Supply a separately built package. This launcher does not build.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('32.5.0','34.0.0')][string]$Revision,
    [Parameter(Mandatory)][string]$DebugSmokeBin,
    [Parameter(Mandatory)][string]$PythonExe,
    [switch]$ProbeOnly,
    [switch]$SeededAssembly,
    [switch]$PopulatedAssembly,
    [switch]$SeededTurn,
    [switch]$RebuildOnlyStudy,
    [switch]$SplineAssemblyEdit,
    [switch]$RetireVerifiedScratch,
    [string]$QualifiedPopulationEvidence
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Require($Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}
function Hash([string]$Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash
}
function Canonical([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    Require ($item.FullName -eq [IO.Path]::GetFullPath($Path) -and
        !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) "Unexpected path or reparse point: $Path"
    $item.FullName
}
function CadProcesses {
    Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue
}
function Identity([Diagnostics.Process]$Process, [string]$ExpectedImage) {
    # StartTime is read on the process handle already held by the suspended launcher.
    # Query the actual image and birth independently through a fresh limited-access handle.
    Require (!$Process.HasExited) 'The owned process exited before identity verification.'
    $ticks = $Process.StartTime.ToUniversalTime().Ticks
    $live = [SwAgent.Win32.Processes.ProcessScan]::Read($Process.Id)
    $matches = $live.Pid -eq $Process.Id -and $null -ne $live.Start -and
        $live.Start.UtcTicks -eq $ticks -and [string]::Equals($live.ExePath, $ExpectedImage, [StringComparison]::OrdinalIgnoreCase)
    Require ($matches -and !$Process.HasExited) 'The owned process kernel birth or executable image did not verify.'
    [ordered]@{pid=$live.Pid; ticks=[string]$ticks; image=$live.ExePath}
}
function Test-RunnerGeneration($Generation, $Cad, $Bridge, [string]$DesktopName, [string]$InputName) {
    if ($null -eq $Generation) { return $null }
    if ($Generation -isnot [System.Collections.IDictionary] -or
        $Generation['cad'] -isnot [System.Collections.IDictionary] -or
        $Generation['bridge'] -isnot [System.Collections.IDictionary] -or
        $Generation['desktop'] -isnot [System.Collections.IDictionary]) { return $false }
    foreach ($role in 'cad','bridge') {
        if (!(Test-SavedPairJsonInteger $Generation[$role]['pid']) -or $Generation[$role]['startTicks'] -isnot [string]) {
            return $false
        }
    }
    $reportedDesktop = $Generation['desktop']
    foreach ($name in 'cadDesktop','runnerDesktop','inputDesktop') {
        if ($reportedDesktop[$name] -isnot [string]) { return $false }
    }
    return $Generation['cad']['pid'] -eq $Cad.pid -and $Generation['cad']['startTicks'] -ceq $Cad.ticks -and
        $Generation['bridge']['pid'] -eq $Bridge.pid -and $Generation['bridge']['startTicks'] -ceq $Bridge.ticks -and
        $reportedDesktop['cadDesktop'] -ceq $DesktopName -and
        $reportedDesktop['runnerDesktop'] -ceq $DesktopName -and $reportedDesktop['inputDesktop'] -ceq $InputName
}
function Test-RunnerContinuity($Before, $After) {
    foreach ($role in 'cad','bridge','worker') {
        if ($Before[$role] -isnot [System.Collections.IDictionary] -or $After[$role] -isnot [System.Collections.IDictionary] -or
            $Before[$role]['image'] -isnot [string] -or $After[$role]['image'] -isnot [string] -or
            ![string]::Equals($Before[$role]['image'], $After[$role]['image'], [StringComparison]::Ordinal)) { return $false }
    }
    foreach ($name in 'commandLineSha256','cadWindow') {
        if ($Before[$name] -isnot [string] -or $After[$name] -isnot [string] -or $Before[$name] -cne $After[$name]) {
            return $false
        }
    }
    return (Test-SavedPairJsonInteger $Before['worker']['pid']) -and (Test-SavedPairJsonInteger $After['worker']['pid']) -and
        $Before['worker']['pid'] -gt 0 -and $Before['worker']['pid'] -eq $After['worker']['pid'] -and
        $Before['worker']['startTicks'] -is [string] -and $After['worker']['startTicks'] -is [string] -and
        $Before['worker']['startTicks'] -ceq $After['worker']['startTicks'] -and
        (Test-SavedPairJsonInteger $Before['desktop']['cadThread']) -and (Test-SavedPairJsonInteger $After['desktop']['cadThread']) -and
        $Before['desktop']['cadThread'] -eq $After['desktop']['cadThread']
}

function Test-SeededRunnerGeneration($Generation, $Launch, [string]$DesktopName, [string]$InputName, [int]$LauncherPid) {
    if (!(Test-RunnerGeneration $Generation $Launch.cad $Launch.bridge $DesktopName $InputName)) { return $false }
    $frame = $Generation['nativeFrame']
    $owner = $Generation['windowOwner']
    if ($frame -isnot [System.Collections.IDictionary] -or $owner -isnot [System.Collections.IDictionary] -or
        $Generation['cadWindow'] -isnot [string] -or $Generation['cadWindow'] -cnotmatch '^[1-9][0-9]{0,19}$' -or
        $frame['frame'] -cne $Generation['cadWindow'] -or $owner['visible'] -isnot [bool] -or !$owner['visible'] -or
        !(Test-SavedPairJsonInteger $owner['pid']) -or $owner['pid'] -ne $Launch.cad.pid -or
        !(Test-SavedPairJsonInteger $owner['thread']) -or $owner['thread'] -ne $Generation['desktop']['cadThread'] -or
        $frame['cadPid'] -ne $Launch.cad.pid -or $frame['cadStartTicks'] -cne $Launch.cad.ticks -or
        $frame['instance'] -cne $Launch.instance) { return $false }
    foreach ($role in 'cad','bridge','worker','runner','shim') {
        $item = $Generation[$role]
        if ($item -isnot [System.Collections.IDictionary] -or
            !(Test-SavedPairJsonInteger $item['pid']) -or $item['pid'] -le 0 -or
            !(Test-SavedPairJsonInteger $item['parent']) -or $item['parent'] -le 0 -or
            $item['startTicks'] -isnot [string] -or $item['startTicks'] -cnotmatch '^[0-9]+$' -or
            $item['image'] -isnot [string] -or $item['commandLineSha256'] -isnot [string] -or
            $item['commandLineSha256'] -cnotmatch '^[a-f0-9]{64}$' -or
            !(Test-SavedPairJsonInteger $item['processMachine']) -or $item['processMachine'] -ne 0 -or
            !(Test-SavedPairJsonInteger $item['nativeMachine']) -or $item['nativeMachine'] -ne 0x8664) { return $false }
    }
    return [string]::Equals($Generation['cad']['image'], $Launch.cad.image, [StringComparison]::OrdinalIgnoreCase) -and $Generation['cad']['parent'] -eq $LauncherPid -and
        [string]::Equals($Generation['bridge']['image'], $Launch.bridge.image, [StringComparison]::OrdinalIgnoreCase) -and $Generation['bridge']['parent'] -eq $LauncherPid -and
        $Generation['bridge']['commandLineSha256'] -ceq $Generation['commandLineSha256'] -and
        $Generation['worker']['parent'] -eq $Launch.bridge.pid -and
        $frame['workerPid'] -eq $Generation['worker']['pid'] -and
        $frame['workerStartTicks'] -ceq $Generation['worker']['startTicks'] -and
        $Generation['runner']['pid'] -eq $Launch.runner.pid -and
        $Generation['runner']['startTicks'] -ceq $Launch.runner.ticks -and
        [string]::Equals($Generation['runner']['image'], $Launch.runner.image, [StringComparison]::OrdinalIgnoreCase) -and $Generation['runner']['parent'] -eq $LauncherPid -and
        $Generation['shim']['parent'] -eq $Launch.runner.pid -and
        [string]::Equals($Generation['shim']['image'], (Join-Path (Split-Path $Launch.bridge.image) 'SwAgent.Shim.exe'), [StringComparison]::OrdinalIgnoreCase)
}

function Test-SeededRunnerContinuity($Before, $After) {
    if (!(Test-RunnerContinuity $Before $After)) { return $false }
    foreach ($role in 'cad','bridge','worker','runner','shim') {
        if (![string]::Equals($Before[$role]['image'], $After[$role]['image'], [StringComparison]::Ordinal)) { return $false }
        foreach ($field in 'pid','startTicks','parent','commandLineSha256','processMachine','nativeMachine') {
            if ($Before[$role][$field] -cne $After[$role][$field]) { return $false }
        }
    }
    return $true
}

$package = Canonical $DebugSmokeBin
$python = Canonical $PythonExe
Require ([IO.Path]::GetFileName($python) -ieq 'python.exe') 'Supply the Windows Python executable.'
$versions = @{
    '32.5.0' = @{folder='SOLIDWORKS (2)'; version='32.5.0.0048'}
    '34.0.0' = @{folder='SOLIDWORKS (3)'; version='34.0.0.5070'}
}
$av = $versions[$Revision]
$target = Canonical ("C:\Program Files\SOLIDWORKS Corp\" + $av.folder + '\SLDWORKS.exe')
Require ((Get-Item -LiteralPath $target).VersionInfo.FileVersion -ceq $av.version) 'Installed CAD image version did not match.'
Require (@(CadProcesses).Count -eq 0) 'Start with an empty CAD process slot.'
foreach ($leaf in 'SwAgent.Bridge.exe','SwAgent.Shim.exe','SwAgent.Win32.dll','SwAgent.Core.dll','worker\SwAgent.Host.exe') {
    Require (Test-Path -LiteralPath (Join-Path $package $leaf) -PathType Leaf) "Missing Debug Smoke package file $leaf."
}

Require (@($SeededAssembly, $PopulatedAssembly, $SeededTurn).Where({ $_.IsPresent }).Count -le 1) 'Select one seeded assembly cohort.'
Require (!$RebuildOnlyStudy -or ($SeededTurn -and !$ProbeOnly)) 'The rebuild-only study requires a native seeded-turn cohort.'
Require (!$SplineAssemblyEdit -or ($PopulatedAssembly -and !$ProbeOnly)) 'The spline edit requires a populated native cohort.'
Require (!$RetireVerifiedScratch -or (!$ProbeOnly -and !$RebuildOnlyStudy -and ($SplineAssemblyEdit -or $SeededTurn))) 'Retirement requires a qualifying public edit or driven turn.'
$seededCohort = $SeededAssembly -or $PopulatedAssembly -or $SeededTurn
$prefix = if ($SeededTurn) { 'e3seededturn' }
    elseif ($PopulatedAssembly) { 'e3populatedasm' }
    elseif ($SeededAssembly) { 'e3seededassembly' }
    else { 'e3savedpair' }
$instance = $prefix + [guid]::NewGuid().ToString('N').Substring(0,14)
Require ($instance -cmatch '\A[a-z0-9][a-z0-9-]{0,31}\z') 'The fixture instance must satisfy the bridge and worker --instance name contract.'
$case = Join-Path (Canonical 'C:\SwAgentSpikes') $instance
$bin = Join-Path $case 'bin'
$local = Join-Path $case 'p\AppData\Local'
$data = Join-Path $local "SwAgentData-$instance"
$evidence = Join-Path $case 'evidence'
$tools = Join-Path $case 'tools'
Require (!(Test-Path -LiteralPath $case) -and !(Test-Path -LiteralPath "$case-output")) 'The cohort paths must be vacant.'
New-Item -ItemType Directory -Path $case,$bin,$data,$evidence,$tools,"$case\t","$case\p\AppData\Roaming" | Out-Null
$sealed = @()
function Copy-Sealed([string]$Source,[string]$Destination) {
    $sourcePath = Canonical $Source
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($Destination)) -Force | Out-Null
    $digest = Hash $sourcePath
    Copy-Item -LiteralPath $sourcePath -Destination $Destination
    Require ((Hash $Destination) -ceq $digest) "Source changed during copy: $Source"
    [ordered]@{source=$sourcePath; path=$Destination; sha256=$digest}
}
$packageItems = @(Get-ChildItem -LiteralPath $package -Recurse -Force)
Require (!($packageItems | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) 'Debug Smoke package includes a reparse point.'
foreach ($file in $packageItems | Where-Object { !$_.PSIsContainer }) {
    $sealed += Copy-Sealed $file.FullName (Join-Path $bin ([IO.Path]::GetRelativePath($package, $file.FullName)))
}
foreach ($name in 'e3-saved-gear-pair-baseline.py','e3-u2-assembly.py','e2-holdoff-probe.py','saved-pair-desktop-probe.ps1','saved-pair-readiness.ps1','seeded-turn-evidence.py') {
    $sealed += Copy-Sealed (Join-Path $PSScriptRoot $name) (Join-Path $tools $name)
}
Require (!$SeededTurn -or $ProbeOnly -or ![string]::IsNullOrWhiteSpace($QualifiedPopulationEvidence)) '
    Supply the evidence directory from a passed native populated rehearsal with this exact candidate.'
. "$tools\saved-pair-readiness.ps1"
$priorPopulationHash = $null
$turnTimingPlan = $null
$studyValidated = $false
$studyDrift = $false
if ($SeededTurn -and !$ProbeOnly) {
    $prior = Canonical $QualifiedPopulationEvidence
    $priorLauncher = Get-Content -LiteralPath "$prior\launcher.json" -Raw | ConvertFrom-Json -AsHashtable
    Require ($priorLauncher['passed'] -eq $true -and $priorLauncher['populatedAssembly'] -eq $true -and
        $priorLauncher['probeOnly'] -eq $false -and $priorLauncher['emptyFinalInventoryVerified'] -eq $true -and
        $priorLauncher['cleanTeardownVerified'] -eq $true -and $priorLauncher['revision'] -ceq $Revision -and
        $priorLauncher['launcherSha256'] -ceq (Hash $PSCommandPath) -and
        $priorLauncher['cadImageSha256'] -ceq (Hash $target) -and $priorLauncher['pythonSha256'] -ceq (Hash $python) -and
        $priorLauncher['instance'] -cmatch '\Ae3populatedasm[a-f0-9]{14}\z' -and
        $prior -ceq (Join-Path (Join-Path (Canonical 'C:\SwAgentSpikes') $priorLauncher['instance']) 'evidence')) '
        Prior populated launcher proof did not attest a passed native run with this revision, candidate and original evidence directory.'
    $priorDesktopName = ($priorLauncher['desktop'] -split '\\')[-1]
    Require ($priorLauncher['probe']['desktop'] -ceq $priorLauncher['desktop'] -and
        ![string]::IsNullOrWhiteSpace($priorDesktopName)) 'The prior native desktop proof is inconsistent.'
    $previousRoot = [IO.Path]::GetDirectoryName($prior)
    $previousManifest = @(Get-Content -LiteralPath "$prior\sealed-inputs.json" -Raw | ConvertFrom-Json -AsHashtable)
    Require ($previousManifest.Count -eq $sealed.Count) 'The prior candidate package or runner file inventory differs.'
    $previousByPath = @{}
    foreach ($item in $previousManifest) {
        $relative = [IO.Path]::GetRelativePath($previousRoot, $item['path'])
        Require (!$previousByPath.ContainsKey($relative) -and !(($relative -split '[\\/]') -contains '..')) '
            The prior sealed file inventory contains an alias or escapes its cohort.'
        $previousByPath[$relative] = $item
    }
    foreach ($item in $sealed) {
        $relative = [IO.Path]::GetRelativePath($case, $item.path)
        $previous = $previousByPath[$relative]
        Require ($null -ne $previous -and $previous['sha256'] -ceq $item.sha256 -and
            (Hash $previous['path']) -ceq $item.sha256) "The prior qualified candidate differs at $relative."
    }
    $priorPopulation = Copy-Sealed "$prior\baseline.json" "$evidence\qualified-population.json"
    $priorPopulationHash = $priorPopulation.sha256
    Require ($priorLauncher['baselineSha256'] -ceq $priorPopulationHash -and
        $priorLauncher['initialEmptyVerified'] -eq $true -and $priorLauncher['probe']['exit'] -eq 0 -and
        $priorLauncher['processProofBeforeVerified'] -eq $true -and
        $priorLauncher['processProofAfterVerified'] -eq $true) 'The finalized prior proof does not seal this baseline digest.'
    $baselineProof = Get-Content -LiteralPath $priorPopulation.path -Raw | ConvertFrom-Json -AsHashtable
    Require ($baselineProof['passed'] -eq $true -and $baselineProof['populationForTurnVerified'] -eq $true -and $baselineProof['scratchClosureVerified'] -eq $true -and
        $baselineProof['processProofAfterVerified'] -eq $true -and $baselineProof['revision'] -ceq $Revision -and
        $baselineProof['pid'] -eq $priorLauncher['cad']['pid'] -and
        $baselineProof['processProofAfter']['nativeFrame']['instance'] -ceq $priorLauncher['instance'] -and
        $baselineProof['processProofAfter']['nativeFrame']['cadStartTicks'] -ceq $priorLauncher['cad']['ticks'] -and
        (Test-SeededRunnerGeneration $baselineProof['processProofBefore'] $priorLauncher $priorDesktopName $priorLauncher['inputBefore'] $priorLauncher['launcherPid']) -and
        (Test-SeededRunnerGeneration $baselineProof['processProofAfter'] $priorLauncher $priorDesktopName $priorLauncher['inputBefore'] $priorLauncher['launcherPid']) -and
        (Test-SeededRunnerContinuity $baselineProof['processProofBefore'] $baselineProof['processProofAfter'])) '
        The prior populated runner proof does not bind the completed native launcher generation.'
    $budgetAction = if ($RebuildOnlyStudy) { '--plan-rebuild-budget' } else { '--plan-budget' }
    $budgetOutput = & $python -B "$tools\seeded-turn-evidence.py" $budgetAction $priorPopulation.path
    Require ($LASTEXITCODE -eq 0) 'The prior native timing does not fit the bounded turn diagnostic.'
    $turnTimingPlan = $budgetOutput | ConvertFrom-Json -AsHashtable
    Require ((Test-SavedPairJsonInteger $turnTimingPlan['wholeCohortSeconds']) -and
        $turnTimingPlan['wholeCohortSeconds'] -gt 0) 'The bounded turn cohort timing plan is invalid.'
    $sealed += $priorPopulation
}
ConvertTo-Json -InputObject $sealed -Depth 4 | Set-Content -LiteralPath "$evidence\sealed-inputs.json" -Encoding UTF8
$cli = & $python -B -W error "$tools\e3-saved-gear-pair-baseline.py" --help 2>&1
$cliExit = $LASTEXITCODE
$cli | Set-Content -LiteralPath "$evidence\runner-cli.txt" -Encoding UTF8
Require ($cliExit -eq 0) 'The staged Python runner CLI did not load.'
[Reflection.Assembly]::LoadFrom("$bin\SwAgent.Core.dll") | Out-Null
Require ([SwAgent.Core.InstanceName]::IsValid($instance)) 'The generated fixture instance is not a valid bridge instance name.'
[Reflection.Assembly]::LoadFrom("$bin\SwAgent.Win32.dll") | Out-Null

$inputBefore = [SwAgent.Win32.Windows.PrivateDesktop]::InputName()
$desktop = [SwAgent.Win32.Windows.PrivateDesktop]::Create()
$group = [SwAgent.Core.Processes.KillOnCloseJob]::new()
$owned = [Collections.Generic.List[Diagnostics.Process]]::new()
$cad = $null
$runner = $null
$bridge = $null
$retainedTurn = $false
$knownEmpty = $false
$scratchOnlyAuthority = $false
$runnerReport = Join-Path $evidence 'baseline.json'
$proof = [ordered]@{
    passed=$false; splineAssemblyEdit=$SplineAssemblyEdit.IsPresent; verifiedSplineAssemblyEditRetained=$false; retireVerifiedScratch=$RetireVerifiedScratch.IsPresent; verifiedScratchRetired=$false; scratchRetirement=$null; instance=$instance; revision=$Revision; qualifiedPopulationSha256=$priorPopulationHash; seededTurn=$SeededTurn.IsPresent; rebuildOnlyStudy=$RebuildOnlyStudy.IsPresent; rebuildStudyVerified=$false; rebuildStudyPairedJournalVerified=$false; postDriftOsContinuityVerified=$null; rebuildStudyPostNativeChecks=$null; seededAssembly=$SeededAssembly.IsPresent; populatedAssembly=$PopulatedAssembly.IsPresent; launcherPid=$PID; fileVersion=$av.version; cadImageSha256=(Hash $target)
    pythonSha256=(Hash $python); launcherSha256=(Hash $PSCommandPath); inputBefore=$inputBefore; runnerCliExit=$cliExit
    inputAfter=$null; desktop=$desktop.StartupName; cadSlotEmptyBefore=$true; cadSlotEmptyAfter=$false
    turnTimingPlan=$turnTimingPlan; baselineSha256=$null; turnAuthorityRevoked=$false; partialTurnJournal=$null; verifiedTurnRetained=$false; observedRawRangeDrift=$false; runnerRequestedRetention=$false; ownedProcessesGone=$false; cad=$null; bridge=$null; runner=$null; probe=$null; probeOnly=$ProbeOnly.IsPresent
    bridgeArgv=$null; runnerArgv=$null; runnerExit=$null; runnerFailure=$null
    processProofBeforeVerified=$null; processProofAfterVerified=$null; runnerMayOpenNativeDocuments=$false
    failure=$null; runnerClosureVerified=$null; emptyFinalInventoryVerified=$false; cleanTeardownVerified=$false; uncertainInventory=$false; initialEmptyVerified=$false; preserveForOperator=$false; teardownErrors=@()
}
Write-Output "Saved-pair evidence: $evidence"
function Write-Proof {
    $path = Join-Path $evidence 'launcher.json'
    $temporary = Join-Path $evidence ("launcher-" + [guid]::NewGuid().ToString('N') + '.tmp')
    $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $proof -Depth 7))
    try {
        $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
            $stream.Write($bytes, 0, $bytes.Length)
            $stream.Flush($true)
        } finally { $stream.Dispose() }
        [IO.File]::Move($temporary, $path, $true)
    } finally { [IO.File]::Delete($temporary) }
}
function OwnedStart([string]$Image, [string[]]$Argv, [switch]$ShowWindow, [scriptblock]$BeforeResume) {
    Require ([SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ceq $inputBefore -and
        $desktop.Name -cne $inputBefore) 'The private desktop proof changed.'
    $quoted = foreach ($argument in @($Image) + $Argv) {
        Require (!$argument.Contains('"') -and !$argument.EndsWith('\')) "Invalid process argument: $argument"
        '"' + $argument + '"'
    }
    $command = $quoted -join ' '
    $factory = [Func[System.Runtime.InteropServices.SafeHandle,SwAgent.Win32.Processes.SuspendedDesktopProcess]]{
        param($handle)
        $directory = [IO.Path]::GetDirectoryName($Image)
        if ($ShowWindow) {
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::CreateVisible($Image,$command,$directory,$desktop.StartupName,$handle)
        } else {
            [SwAgent.Win32.Processes.SuspendedDesktopProcess]::Create($Image,$command,$directory,$desktop.StartupName,$handle)
        }
    }
    $start = $group.UseLaunchHandle[SwAgent.Win32.Processes.SuspendedDesktopProcess]($factory)
    try {
        $identity = Identity $start.Process $Image
        if ($null -ne $BeforeResume) { & $BeforeResume $identity | Out-Null }
        $start.Resume()
        $owned.Add($start.Process)
        [ordered]@{process=$start.Process; identity=$identity}
    } finally { $start.Dispose() }
}
function Run-DesktopProbe {
    $source = Join-Path $tools 'saved-pair-desktop-probe.ps1'
    $receipt = Join-Path $evidence 'desktop ready.json'
    $token = 'isolated probe ' + [guid]::NewGuid().ToString('N')
    $shell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $probeStart = OwnedStart $shell @('-NoProfile','-NonInteractive','-Sta','-File',$source,$token,$receipt) -ShowWindow
    $probe = $probeStart.process
    $identity = $probeStart.identity
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $observed = $null
    while (!$probe.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Require ([SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ceq $inputBefore -and
            @(CadProcesses).Count -eq 0) 'The harmless desktop preflight is no longer isolated.'
        if (Test-Path -LiteralPath $receipt) {
            $signal = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json -AsHashtable
            Require ($signal['pid'] -eq $identity.pid -and $signal['token'] -ceq $token -and
                $signal['workingDirectory'] -ieq [IO.Path]::GetDirectoryName($shell)) 'The harmless readiness marker has the wrong process, argv or working directory.'
            $observed = $desktop.Windows() | Where-Object {
                $_.Pid -eq $identity.pid -and $_.Visible -and
                [SwAgent.Win32.Windows.WindowSnapshot]::Caption($_.Hwnd) -ceq $token
            } | Select-Object -First 1
            if ($observed) { break }
        }
        Start-Sleep -Milliseconds 100
    }
    Require ($observed -and $probe.WaitForExit(8000) -and $probe.ExitCode -eq 0 -and
        [SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ceq $inputBefore) 'The harmless private visible process did not verify.'
    $proof.probe = [ordered]@{process=$identity; desktop=$desktop.StartupName; marker=$token;
        window=$observed.Hwnd.ToInt64(); sourceSha256=(Hash $source); exit=$probe.ExitCode}
    Write-Proof
}

function MonitorPrivate {
    $observed = @(CadProcesses)
    Require (!$cad.HasExited -and $observed.Count -eq 1 -and $observed[0].Id -eq $proof.cad.pid -and
        [string]$observed[0].StartTime.ToUniversalTime().Ticks -ceq $proof.cad.ticks) 'The sole owned CAD generation did not verify.'
    $observedIdentity = Identity $cad $target
    Require ($observedIdentity.ticks -ceq $proof.cad.ticks) 'The owned CAD creation time changed.'
    Require ([SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ceq $inputBefore) 'The input desktop changed.'
}

$originalEnvironment = @{}
foreach ($name in 'USERPROFILE','HOME','TEMP','TMP','APPDATA','LOCALAPPDATA','PYTHONDONTWRITEBYTECODE','PYTHONUTF8') {
    $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    $env:USERPROFILE = "$case\p"
    $env:HOME = "$case\p"
    $env:TEMP = "$case\t"
    $env:TMP = "$case\t"
    $env:APPDATA = "$case\p\AppData\Roaming"
    $env:LOCALAPPDATA = $local
    $env:PYTHONDONTWRITEBYTECODE = '1'
    $env:PYTHONUTF8 = '1'

    Run-DesktopProbe
    if (!$ProbeOnly) {
        Require (@(CadProcesses).Count -eq 0) 'Another CAD generation appeared before private launch.'
        $cadStart = OwnedStart $target @() -ShowWindow
        $cad = $cadStart.process
        $proof.cad = $cadStart.identity
        MonitorPrivate
        $proof.bridgeArgv = @('--instance',$instance,'--test-jobs','--sw-pid',[string]$proof.cad.pid,
            '--test-allow',"$($proof.cad.pid)@$($proof.cad.ticks)")
        $bridgeImage = Join-Path $bin 'SwAgent.Bridge.exe'
        $bridgeStart = OwnedStart $bridgeImage $proof.bridgeArgv
        $bridge = $bridgeStart.process
        $proof.bridge = $bridgeStart.identity
        Write-Proof
        $deadline = [DateTime]::UtcNow.AddSeconds(90)
        $ready = $false
        while (!$ready -and [DateTime]::UtcNow -lt $deadline) {
            MonitorPrivate
            Require (!$bridge.HasExited) 'The owned bridge exited before readiness.'
            if (Test-Path -LiteralPath "$data\status.json") {
                $state = Read-SavedPairPublishedStatus "$data\status.json"
                if (Test-SavedPairPublishedReady $state $proof.bridge $proof.cad $Revision) {
                    MonitorPrivate
                    Require (!$bridge.HasExited) 'The owned bridge exited after publishing attachment.'
                    $proof.initialEmptyVerified = $true
                    $scratchOnlyAuthority = $true
                    $ready = $true
                }
            }
            if (!$ready) { Start-Sleep -Milliseconds 500 }
        }
        Require $ready 'The authorized private bridge did not publish its CAD attachment.'
        $proof.runnerArgv = @('-B','-u',"$tools\e3-saved-gear-pair-baseline.py",'--app',$bin,
            '--instance',$instance,'--data-root',$data,'--pid',[string]$proof.cad.pid,'--ticks',$proof.cad.ticks,
            '--revision',$Revision,'--evidence',$runnerReport,'--disposable')
        if ($SeededTurn) { $proof.runnerArgv += @('--qualified-population', $priorPopulation.path) }
        if ($RebuildOnlyStudy) { $proof.runnerArgv += '--rebuild-only-study' }
        if ($SplineAssemblyEdit) { $proof.runnerArgv += '--spline-edit' }
        $runnerStart = OwnedStart $python $proof.runnerArgv -BeforeResume {
            param($identity)
            # Keep the empty readiness authority until the suspended runner is
            # attested and its ability to open native documents is on disk.
            $proof.runner = $identity
            $proof.runnerMayOpenNativeDocuments = $true
            try { Write-Proof } catch {
                $proof.runnerMayOpenNativeDocuments = $false
                throw
            }
            $script:scratchOnlyAuthority = $false
        }
        $runner = $runnerStart.process
        $deadline = if ($SeededTurn) { [DateTime]::UtcNow.AddSeconds($turnTimingPlan['wholeCohortSeconds']) }
            else { [DateTime]::UtcNow.AddMinutes(12) }
        while (!$runner.WaitForExit(500)) {
            MonitorPrivate
            Require (!$bridge.HasExited) 'The owned bridge exited during the rehearsal.'
            Require ([DateTime]::UtcNow -lt $deadline) 'The private runner exceeded its execution window.'
        }
        $proof.runnerExit = $runner.ExitCode
        MonitorPrivate
        Require (Test-Path -LiteralPath $runnerReport -PathType Leaf) 'The runner produced no evidence.'
        $result = Get-Content -LiteralPath $runnerReport -Raw | ConvertFrom-Json -AsHashtable
        $scratchEscaped = $result.Contains('scratchAuthorityEscaped') -and
            ($result['scratchAuthorityEscaped'] -isnot [bool] -or $result['scratchAuthorityEscaped'])
        if ($scratchEscaped) { $scratchOnlyAuthority = $false }
        $proof.observedRawRangeDrift = if ($SeededTurn) {
            $action = if ($RebuildOnlyStudy) { 'measurePopulatedSeededRebuild' } else { 'measurePopulatedSeededTurn' }
            $turnJob = $result[$action]
            $turnJob -is [System.Collections.IDictionary] -and
                $turnJob['value'] -is [System.Collections.IDictionary] -and
                $turnJob['value']['observedRawRangeDrift'] -eq $true
        } else {
            $PopulatedAssembly -and $result['rawRangeDriftObserved'] -is [bool] -and
                $result['rawRangeDriftObserved']
        }
        $proof.runnerRequestedRetention = $PopulatedAssembly -and $result['preserveLiveForOperator'] -is [bool] -and
            $result['preserveLiveForOperator']
        if ($result['failure'] -is [string]) { $proof.runnerFailure = $result['failure'] }
        $proof.processProofBeforeVerified = Test-RunnerGeneration $result['processProofBefore'] $proof.cad $proof.bridge $desktop.Name $inputBefore
        $endGeneration = Test-RunnerGeneration $result['processProofAfter'] $proof.cad $proof.bridge $desktop.Name $inputBefore
        if ($seededCohort) {
            $proof.processProofBeforeVerified = Test-SeededRunnerGeneration $result['processProofBefore'] $proof $desktop.Name $inputBefore $proof.launcherPid
            $endGeneration = Test-SeededRunnerGeneration $result['processProofAfter'] $proof $desktop.Name $inputBefore $proof.launcherPid
        }
        if ($null -ne $endGeneration) {
            $proof.processProofAfterVerified = $endGeneration -and
                $result['processProofAfterVerified'] -is [bool] -and $result['processProofAfterVerified']
        }
        $generationsVerified = (Test-SavedPairJsonInteger $result['pid']) -and $result['pid'] -eq $proof.cad.pid -and
            $result['revision'] -is [string] -and $result['revision'] -ceq $Revision -and
            $proof.processProofBeforeVerified -eq $true -and $proof.processProofAfterVerified -eq $true -and
            (Test-RunnerContinuity $result['processProofBefore'] $result['processProofAfter'])
        if ($seededCohort -and $generationsVerified) {
            $generationsVerified = Test-SeededRunnerContinuity $result['processProofBefore'] $result['processProofAfter']
            $frame = $result['processProofAfter']['cadWindow']
            $nativeWindow = @($desktop.Windows() | Where-Object {
                $_.Pid -eq $proof.cad.pid -and $_.Visible -and [string]$_.Hwnd.ToInt64() -ceq $frame
            })
            $generationsVerified = $generationsVerified -and $nativeWindow.Count -eq 1
        }
        $inventoryAfter = $result['inventoryAfter']
        if ($seededCohort) {
            $proof.runnerClosureVerified = $result['scratchClosureVerified'] -is [bool] -and $result['scratchClosureVerified']
        }
        $knownEmpty = !$scratchEscaped -and !$proof.runnerRequestedRetention -and $generationsVerified -and
            (!$seededCohort -or $proof.runnerClosureVerified -eq $true) -and $inventoryAfter -is [System.Collections.IDictionary] -and
            $inventoryAfter['ok'] -is [bool] -and $inventoryAfter['ok'] -and
            $inventoryAfter['value'] -is [array] -and $inventoryAfter['value'].Count -eq 0
        $proof.emptyFinalInventoryVerified = $knownEmpty
        if ($result.Contains('failure')) {
            Require (![string]::IsNullOrWhiteSpace($proof.runnerFailure)) 'The runner reported a failure without a diagnostic.'
            throw $proof.runnerFailure
        }
        Require (!$result.Contains('scratchAuthorityEscaped')) 'The runner did not verify scratch-only authority.'
        $studyDrift = $RebuildOnlyStudy -and $proof.observedRawRangeDrift -and
            $result['rebuildStudyJournal']['disposition'] -ceq 'observed-drift' -and
            $result['preserveLiveForOperator'] -eq $true -and !$proof.runnerClosureVerified
        Require ($generationsVerified -or ($studyDrift -and $proof.processProofBeforeVerified -eq $true)) 'The runner evidence did not verify both generations and desktops.'
        if ($seededCohort) {
            $editPhases = if ($SeededTurn) { @('processProofBeforeEditTurn') }
                elseif ($PopulatedAssembly) { @('processProofBeforeEditPopulated') }
                else { @('processProofBeforeEditCombined','processProofBeforeEditPinion','processProofBeforeEditWheel') }
            foreach ($phase in @('processProofBeforeStage') + $editPhases) {
                Require ((Test-SeededRunnerGeneration $result[$phase] $proof $desktop.Name $inputBefore $proof.launcherPid) -and
                    (Test-SeededRunnerContinuity $result['processProofBefore'] $result[$phase])) "The runner evidence did not verify $phase."
            }
        }
        if ($PopulatedAssembly -and !$SplineAssemblyEdit) {
            Require ($result['populationForTurnVerified'] -eq $true) 'The durable staged population did not qualify for a turn.'
        }
        $retainedTurn = $SeededTurn -and !$RebuildOnlyStudy -and $result['turnJournal']['verified'] -eq $true -and
            $result['retainedTurnInventoryVerified'] -eq $true -and
            $result['turnDisposition'] -ceq 'verified-motion-and-restoration-retained-dirty-scratch' -and
            $result['preserveLiveForOperator'] -eq $true -and $proof.runnerClosureVerified -eq $false
        $retainedSplineEdit = $SplineAssemblyEdit -and $generationsVerified -and
            $result['splineAssemblyEditVerified'] -eq $true -and $result['retainedTurnInventoryVerified'] -eq $true -and
            $result['preserveLiveForOperator'] -eq $true -and $proof.runnerClosureVerified -eq $false
        if ($RebuildOnlyStudy) {
            $study = $result['rebuildStudyJournal']
            Require ($study -is [System.Collections.IDictionary] -and $study['verified'] -eq $true -and
                $study['sha256'] -ceq (Hash "$case-output\seeded-turn.ndjson") -and
                $study['disposition'] -cin @('no-change','observed-drift')) 'The paired native study journal did not verify.'
            $proof.rebuildStudyPairedJournalVerified = $true
            $proof.rebuildStudyJournalSha256 = $study['sha256']
            Require ($result['passed'] -is [bool] -and !$result['passed'] -and
                $result['rebuildStudyCompleted'] -is [bool] -and $result['rebuildStudyCompleted'] -and
                ($knownEmpty -or $studyDrift -or ($result['retainedTurnInventoryVerified'] -eq $true -and
                    $result['preserveLiveForOperator'] -eq $true -and !$proof.runnerClosureVerified)) -and
                $proof.runnerExit -eq 0) 'The standalone rebuild study could not independently verify its evidence and disposition.'
            $proof.rebuildStudyDisposition = $study['disposition']
            if ($studyDrift) {
                $proof.rebuildStudyPostNativeChecks = $result['rebuildStudyPostNativeChecks']
                $proof.postDriftOsContinuityVerified = $false
                MonitorPrivate
                $stagedFrame = $result['processProofBeforeEditTurn']['cadWindow']
                $ownedFrame = @($desktop.Windows() | Where-Object {
                    $_.Pid -eq $proof.cad.pid -and $_.Visible -and [string]$_.Hwnd.ToInt64() -ceq $stagedFrame
                })
                Require ($ownedFrame.Count -eq 1) 'The OS-only post-drift CAD window and private desktop could not be verified.'
                $proof.postDriftOsContinuityVerified = $true
            }
        } elseif ($SeededTurn) {
            Require ($result['turnJournal']['verified'] -eq $true -and
                $result['turnJournal']['sha256'] -ceq (Hash "$case-output\seeded-turn.ndjson")) 'The sealed terminal turn journal did not verify.'
        }
        Require ($RebuildOnlyStudy -or (($knownEmpty -or $retainedTurn -or $retainedSplineEdit) -and $proof.runnerExit -eq 0 -and
            $result['passed'] -is [bool] -and $result['passed'])) 'Neither clean closure nor the exact retained turn disposition verified.'
        foreach ($file in $sealed) {
            Require ((Hash $file.path) -ceq $file.sha256) "A sealed executable or runner changed: $($file.path)"
        }
        Require ((Hash $target) -ceq $proof.cadImageSha256 -and (Hash $python) -ceq $proof.pythonSha256) 'A bound executable changed.'
        $proof.baselineSha256 = Hash $runnerReport
        $proof.verifiedTurnRetained = $retainedTurn
        $proof.verifiedSplineAssemblyEditRetained = $retainedSplineEdit
        $studyValidated = $RebuildOnlyStudy.IsPresent
        if ($RetireVerifiedScratch -and ($retainedTurn -or $retainedSplineEdit)) {
            $preparationKey = if ($SplineAssemblyEdit) { 'prepareSplineEditSeededAssembly' } else { 'preparePopulatedSeededAssembly' }
            $prepared = $result[$preparationKey]['value']
            Require ($prepared['verified'] -eq $true) 'The disposable fixture preparation receipt did not verify.'
            $scratchRoot = "$case-output"
            $paths = @($prepared['originals'] | ForEach-Object { Canonical $_['path'] })
            $paths += @($prepared['scratch'] | ForEach-Object { Canonical $_['path'] })
            $paths += Canonical (Join-Path $scratchRoot 'U2Drive.sldasm')
            $paths += Canonical $prepared['population']['blankBackup']['path']
            if ($retainedTurn) {
                # Backup paths are fixed by the Debug fixture, which verified independent disk copies.
                $paths += @('Populated.sldasm','Layout.sldprt','P.sldprt','W.sldprt' | ForEach-Object {
                    Canonical (Join-Path $scratchRoot "turn-backup\$_")
                })
            }
            Require (@($paths | Select-Object -Unique).Count -eq $paths.Count -and
                $paths.Count -eq $(if ($retainedTurn) { 14 } else { 10 })) 'The retirement disk pin inventory is incomplete.'
            $watch = [SwAgent.Win32.Files.FileWriteObservation]::Arm([string[]]$paths)
            try {
                $watch.CaptureBaseline()
                MonitorPrivate
                $proof.scratchRetirement = [ordered]@{
                    cad=$proof.cad; preflight=$true; diskPaths=$paths; diskVerified=$false; cadExited=$false
                }
                Write-Proof
                # The held process handle belongs to the attested disposable CAD generation.
                $cad.Kill()
                Require ($cad.WaitForExit(12000)) 'The verified disposable CAD did not retire.'
                $proof.scratchRetirement.cadExited = $true
                $findings = @($watch.Verify())
                Require ($findings.Count -eq 0) "The retirement disk observation found changes: $($findings | ConvertTo-Json -Compress)"
                $proof.scratchRetirement.diskVerified = $true
            } finally {
                $watch.Dispose()
            }
        }
    } else {
        $knownEmpty = $true
    }
} catch {
    $proof.failure = $_.Exception.Message
} finally {
    try {
        if (!$knownEmpty -and (Test-Path -LiteralPath $runnerReport -PathType Leaf)) {
            try {
                $failureReport = Get-Content -LiteralPath $runnerReport -Raw | ConvertFrom-Json -AsHashtable
                if ($failureReport.Contains('scratchAuthorityEscaped') -and
                    ($failureReport['scratchAuthorityEscaped'] -isnot [bool] -or $failureReport['scratchAuthorityEscaped'])) {
                    $scratchOnlyAuthority = $false
                }
                if ($PopulatedAssembly -and $failureReport['preserveLiveForOperator'] -is [bool] -and $failureReport['preserveLiveForOperator']) {
                    $proof.runnerRequestedRetention = $true
                }
                if ($PopulatedAssembly -and $failureReport['rawRangeDriftObserved'] -is [bool] -and $failureReport['rawRangeDriftObserved']) {
                    $proof.observedRawRangeDrift = $true
                }
            } catch {
                $proof.teardownErrors += "The runner evidence could not be read: $($_.Exception.Message)"
            }
        }
        $proof.uncertainInventory = !$knownEmpty -and $null -ne $cad
        $proof.preserveForOperator = $proof.uncertainInventory -and
            (!$scratchOnlyAuthority -or $proof.runnerRequestedRetention -or $proof.observedRawRangeDrift -or $SeededTurn) -and !$cad.HasExited
        if ($proof.preserveForOperator -and $SeededTurn -and !$proof.verifiedTurnRetained) {
            try {
                # Retire the attested automation processes before handing over a retained CAD state.
                foreach ($process in @($runner,$bridge) | Where-Object { $null -ne $_ }) {
                    if (!$process.HasExited) {
                        $process.Kill($true)
                        Require ($process.WaitForExit(12000)) 'An owned turn automation process did not retire.'
                    }
                }
                $turnPeers = @(Get-CimInstance Win32_Process | Where-Object {
                    $_.ExecutablePath -like "$bin\*" -or $_.CommandLine -like "*$tools\e3-saved-gear-pair-baseline.py*"
                })
                Require ($turnPeers.Count -eq 0) 'The turn automation authority could not be verified retired.'
                $proof.turnAuthorityRevoked = $true
            } catch {
                $proof.teardownErrors += $_.Exception.Message
                $proof.failure = 'Could not safely hand over retained CAD while turn automation might still be active.'
            }
        }
        if ($proof.turnAuthorityRevoked) {
            try {
                    $partialPath = "$case-output\seeded-turn.ndjson"
                    if (Test-Path -LiteralPath $partialPath -PathType Leaf) {
                        $partial = & $python -B "$tools\seeded-turn-evidence.py" $partialPath $instance $Revision $proof.cad.pid $proof.cad.ticks $priorPopulationHash "$case-output\Populated.sldasm"
                        if ($LASTEXITCODE -eq 0) {
                            $proof.partialTurnJournal = $partial | ConvertFrom-Json -AsHashtable
                        }
                    }
            } catch {
                $proof.teardownErrors += "Partial turn journal could not be summarized: $($_.Exception.Message)"
            }
        }
        if ($proof.preserveForOperator) {
            $proof.rebuildStudyVerified = $studyValidated -and !$proof.failure -and $proof.turnAuthorityRevoked
            try {
                Write-Proof
            } catch {
                $proof.teardownErrors += $_.Exception.Message
            }
            if ($SeededTurn -and !$proof.verifiedTurnRetained -and !$proof.turnAuthorityRevoked) {
                Write-Warning 'The private CAD remains live, but turn automation retirement is unverified. Keep the launcher open and do not interact with CAD until the owning operator confirms automation retirement.'
            } elseif ($SeededTurn) {
                Write-Warning "Seeded turn diagnostics retained the private CAD. Review baseline.json and the seeded-turn.ndjson receipt in the scratch output."
            } elseif ($proof.observedRawRangeDrift) {
                Write-Warning 'Native raw range drift was observed. The private CAD remains live for operator review of baseline.json and the retained scratch files.'
            } elseif ($proof.verifiedSplineAssemblyEditRetained) {
                Write-Warning 'Verified public spline assembly edits retained the exact scratch family without saving. Review baseline.json before operator retirement.'
            } elseif ($proof.runnerRequestedRetention) {
                Write-Warning 'The populated fixture did not verify. The private CAD remains live for operator review of baseline.json and population-progress.jsonl.'
            } else {
                Write-Warning "The CAD inventory is outside verified scratch-only authority. Keep this launcher console open while the operator inspects or closes the documented private CAD process. Closing the console releases its kill-on-close job."
            }
            while (!$cad.WaitForExit(1000)) {}
        }
    } finally {
        try {
            foreach ($entry in $originalEnvironment.GetEnumerator()) {
                [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
            }
        } catch {
            $proof.teardownErrors += $_.Exception.Message
        }
        try {
            $group.Dispose()
            foreach ($process in $owned) { $process.WaitForExit(12000) | Out-Null }
        } catch {
            $proof.teardownErrors += $_.Exception.Message
        }
        try {
            $proof.inputAfter = [SwAgent.Win32.Windows.PrivateDesktop]::InputName()
        } catch {
            $proof.teardownErrors += $_.Exception.Message
        }
        try {
            $proof.cadSlotEmptyAfter = @(CadProcesses).Count -eq 0
            $peers = @(Get-CimInstance Win32_Process -Filter "Name='SwAgent.Bridge.exe' OR Name='SwAgent.Host.exe' OR Name='SwAgent.Shim.exe'" |
                Where-Object { $_.ExecutablePath -like "$bin\*" })
            $proof.ownedProcessesGone = @($owned | Where-Object { !$_.HasExited }).Count -eq 0 -and $peers.Count -eq 0
        } catch {
            $proof.teardownErrors += $_.Exception.Message
        } finally {
            $proof.cleanTeardownVerified = !$proof.teardownErrors.Count -and $knownEmpty -and
                $proof.ownedProcessesGone -and $proof.cadSlotEmptyAfter -and $proof.inputAfter -ceq $proof.inputBefore
            if ($RebuildOnlyStudy) {
                $proof.rebuildStudyVerified = $studyValidated -and !$proof.failure -and
                    ($proof.cleanTeardownVerified -or ($proof.preserveForOperator -and $proof.turnAuthorityRevoked))
            }
            $proof.verifiedScratchRetired = Test-SavedPairRetirementVerified $proof
            if ($proof.scratchRetirement -and !$proof.verifiedScratchRetired -and !$proof.failure) {
                $proof.failure = 'The scoped disposable retirement did not verify.'
            }
            $proof.passed = !$RebuildOnlyStudy -and !$proof.failure -and
                ($proof.cleanTeardownVerified -or $proof.verifiedScratchRetired)
            if (!$proof.passed -and !$proof.verifiedTurnRetained -and !$proof.verifiedSplineAssemblyEditRetained -and !$proof.rebuildStudyVerified -and !$proof.failure) { $proof.failure = 'Private teardown did not verify.' }
            Write-Proof
            foreach ($process in $owned) { $process.Dispose() }
            $desktop.Dispose()
        }
    }
}
if (!$proof.failure -and ($proof.passed -or $proof.verifiedTurnRetained -or $proof.verifiedSplineAssemblyEditRetained -or $proof.rebuildStudyVerified)) { exit 0 }
Write-Warning $proof.failure
exit 1
