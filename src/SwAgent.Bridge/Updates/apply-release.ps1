# The running bridge writes a one-use request only after explicit consent and CAD admission closes.
# The stable launcher may recover an interrupted transaction. Recovery never starts a package apply.
[CmdletBinding()]
param([switch] $Apply, [string] $Token)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$install = Join-Path $env:LOCALAPPDATA 'SwAgentRelease'
$transaction = Join-Path $install '.sw-agent-update'
$current = Join-Path $install 'current'
$bridge = Join-Path $current 'SwAgent.Bridge.exe'
$updater = Join-Path $install 'Update.exe'
$packages = Join-Path $install 'packages'
$updates = Join-Path $env:LOCALAPPDATA 'SwAgentData\app-updates'
$requestPath = Join-Path $transaction 'request.json'
$ready = Join-Path $transaction 'ready'
$trialPath = Join-Path $transaction 'trial-process'
$swapping = Join-Path $transaction 'swapping'
$aborting = Join-Path $transaction 'aborting'
$backup = Join-Path $transaction 'previous'
$surfaces = Join-Path $transaction 'surfaces'
$rejected = Join-Path $transaction 'rejected'
$result = Join-Path $updates 'activation-result'

function Copy-Release([string] $source, [string] $destination) {
    & (Join-Path $env:SystemRoot 'System32\robocopy.exe') $source $destination /E /XJ /R:3 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not copy the previous application files (Robocopy $LASTEXITCODE)." }
}

function Clear-Transaction {
    # The marker is the commit point. Old staging files are removed only after it is gone.
    Remove-Item -LiteralPath $requestPath
    foreach ($path in @($swapping, $aborting, $ready, $trialPath, $backup, $surfaces, $rejected, $script:request.Package)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

function Record-Result([string] $text) {
    try { [IO.File]::WriteAllText($result, $text) }
    catch { Write-Warning $text }
}

function Wait-ForKnownProcess([string] $path, [int] $pidToWait, [int] $seconds) {
    $process = Get-Process -Id $pidToWait -ErrorAction SilentlyContinue
    if ($process -and $process.Path -ieq $path -and -not $process.WaitForExit($seconds * 1000)) {
        throw "The running application did not exit within $seconds seconds."
    }
}

function Test-ThisSwap {
    (Test-Path -LiteralPath $swapping) -and [IO.File]::ReadAllText($swapping) -ceq $script:request.Token
}

function Assert-BundleIdentity([string] $path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $manifests = @($zip.Entries | Where-Object { $_.Name -like '*.nuspec' })
        if ($manifests.Count -ne 1 -or $manifests[0].FullName -cne 'SwAgentRelease.nuspec') {
            throw 'The approved package has an unexpected application manifest.'
        }
        $stream = $manifests[0].Open()
        try {
            $settings = [Xml.XmlReaderSettings]::new()
            $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
            $settings.MaxCharactersInDocument = 1000000
            $reader = [Xml.XmlReader]::Create($stream, $settings)
            try {
                $document = [Xml.XmlDocument]::new()
                $document.Load($reader)
                $metadata = $document.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
                foreach ($pair in @(@('id', 'SwAgentRelease'), @('version', $script:request.Version),
                    @('channel', 'win'), @('mainExe', 'SwAgent.Bridge.exe'))) {
                    $element = @($metadata.SelectNodes("*[local-name()='$($pair[0])']"))
                    if ($element.Count -ne 1 -or $element[0].InnerText -cne $pair[1]) {
                        throw "The approved package manifest has an unexpected $($pair[0])."
                    }
                }
                if (@($metadata.SelectNodes("*[local-name()='shortcutLocations']") |
                    Where-Object { $_.InnerText -and $_.InnerText -cne 'None' }).Count -gt 0) {
                    throw 'The approved package would replace the recovery-aware launch shortcuts.'
                }
            }
            finally { $reader.Dispose() }
        }
        finally { $stream.Dispose() }
    }
    finally { $zip.Dispose() }
}

function App-Entry {
    $path = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\SwAgentRelease'
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($path, $true)
    if ($key) {
        if ($key.GetValue('InstallLocation') -ieq $install) { return $key }
        $key.Dispose()
    }
}

function Stable-Files {
    $data = Split-Path -Parent $updates
    @((Join-Path $data 'bin\SwAgent.Shim.exe'), (Join-Path $data 'bin\SwAgent.Monitor.exe'),
        (Join-Path $data 'bin\start-release.ps1'), (Join-Path $data 'tools.json'),
        (Join-Path $data 'cache\release-provisioned'))
}

function Snapshot-Integration {
    $rootFiles = Join-Path $surfaces 'root'
    [void][IO.Directory]::CreateDirectory($rootFiles)
    foreach ($file in Get-ChildItem -LiteralPath $install -File -Filter '*.exe') {
        [IO.File]::Copy($file.FullName, (Join-Path $rootFiles $file.Name))
    }
    foreach ($path in Stable-Files) {
        if ([IO.File]::Exists($path)) {
            [IO.File]::Copy($path, (Join-Path $surfaces ([IO.Path]::GetFileName($path))))
        }
    }
    $key = App-Entry
    if ($key) {
        try {
            $values = foreach ($name in $key.GetValueNames()) {
                [pscustomobject]@{ Name = $name; Value = $key.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
                    Kind = [int]$key.GetValueKind($name) }
            }
            @($values) | Export-Clixml -LiteralPath (Join-Path $surfaces 'arp.xml')
        }
        finally { $key.Dispose() }
    }
}

function Restore-Integration {
    $rootFiles = Join-Path $surfaces 'root'
    foreach ($file in Get-ChildItem -LiteralPath $install -File -Filter '*.exe') {
        if (-not [IO.File]::Exists((Join-Path $rootFiles $file.Name))) { Remove-Item -LiteralPath $file.FullName -Force }
    }
    foreach ($file in Get-ChildItem -LiteralPath $rootFiles -File) {
        $target = Join-Path $install $file.Name
        if (-not [IO.File]::Exists($target) -or (Get-FileHash -LiteralPath $target).Hash -cne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            [IO.File]::Copy($file.FullName, $target, $true)
        }
    }
    foreach ($path in Stable-Files) {
        $previous = Join-Path $surfaces ([IO.Path]::GetFileName($path))
        if ([IO.File]::Exists($previous)) {
            if (-not [IO.File]::Exists($path) -or (Get-FileHash -LiteralPath $path).Hash -cne (Get-FileHash -LiteralPath $previous).Hash) {
                # A connected shim may still hold the old executable. Rename before replacing its stable path.
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
                $token = [Guid]::NewGuid().ToString('N')
                $incoming = $path + '.update-restoring-' + $token
                $aside = $path + '.update-rejected-' + $token
                [IO.File]::Copy($previous, $incoming)
                try {
                    if ([IO.File]::Exists($path)) { [IO.File]::Move($path, $aside) }
                    [IO.File]::Move($incoming, $path)
                }
                finally {
                    Remove-Item -LiteralPath $incoming, $aside -Force -ErrorAction SilentlyContinue
                }
            }
        }
        elseif ([IO.File]::Exists($path)) {
            Remove-Item -LiteralPath $path -Force
        }
    }
    $arp = Join-Path $surfaces 'arp.xml'
    $key = App-Entry
    if ($key) {
        try {
            $values = if ([IO.File]::Exists($arp)) { @(Import-Clixml -LiteralPath $arp) } else { @() }
            $names = @($values | ForEach-Object Name)
            foreach ($name in $key.GetValueNames()) {
                if ($name -notin $names) { $key.DeleteValue($name, $false) }
            }
            foreach ($value in $values) {
                $data = switch ([Microsoft.Win32.RegistryValueKind]$value.Kind) {
                    'Binary' { ,([byte[]]$value.Value) }
                    'MultiString' { ,([string[]]$value.Value) }
                    default { $value.Value }
                }
                $key.SetValue($value.Name, $data, [Microsoft.Win32.RegistryValueKind]$value.Kind)
            }
        }
        finally { $key.Dispose() }
        if (-not [IO.File]::Exists($arp)) {
            [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall\SwAgentRelease', $false)
        }
    }
}

function Restore-Previous {
    if (-not (Test-ThisSwap)) { return }
    # If the helper died while Update.exe was running, let the native swap finish before restoring.
    foreach ($process in Get-Process -Name Update -ErrorAction SilentlyContinue) {
        if ($process.Path -ieq $updater -and -not $process.WaitForExit(120000)) {
            throw 'The Velopack updater is still running. Recovery will resume on the next start.'
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $backup 'SwAgent.Bridge.exe'))) {
        throw 'The previous application snapshot is incomplete. Repair with the installed release installer.'
    }
    # Fence a candidate provisioning command that was launched but had not yet acquired its lease.
    [IO.File]::WriteAllText($aborting, $script:request.Token)
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $startup = [Threading.Mutex]::new($false, "Local\SwAgent.ReleaseStartup.SwAgent-Bridge-$sid")
    $held = $false
    try {
        try { $held = $startup.WaitOne(30000) }
        catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { throw 'Candidate startup provisioning is still running. Recovery will resume on the next start.' }
        if (Test-Path -LiteralPath $rejected) {
            Remove-Item -LiteralPath $rejected -Recurse -Force
        }
        if (Test-Path -LiteralPath $current) {
            [IO.Directory]::Move($current, $rejected)
        }
        Copy-Release $backup $current
        Restore-Integration
    }
    finally {
        if ($held) { $startup.ReleaseMutex() }
        $startup.Dispose()
    }
}

function Get-TrialProcess([string] $path) {
    if (-not (Test-Path -LiteralPath $path)) { return }
    $content = [IO.File]::ReadAllText($path)
    if ($content -cmatch '^([0-9a-f]{32}) ([0-9]+) ([0-9]+)$' -and $Matches[1] -ceq $script:request.Token) {
        $trial = Get-Process -Id ([int] $Matches[2]) -ErrorAction SilentlyContinue
        if ($trial -and $trial.Path -ieq $bridge -and $trial.StartTime.ToUniversalTime().Ticks -eq [long] $Matches[3]) {
            return $trial
        }
    }
}

if (-not (Test-Path -LiteralPath $requestPath)) { exit 0 }
try {
    $lock = [IO.File]::Open((Join-Path $transaction 'activation.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
}
catch [IO.IOException] { exit 3 } # Another helper owns the restart and transaction.

try {
    if (-not (Test-Path -LiteralPath $requestPath)) { exit 0 }
    $script:request = Get-Content -LiteralPath $requestPath -Raw | ConvertFrom-Json
    $package = [IO.Path]::GetFullPath([string] $script:request.Package)
    if ([IO.Path]::GetDirectoryName($package) -ine $updates -or
        [IO.Path]::GetFileName($package) -cnotmatch '^[0-9a-f]{32}\.nupkg$' -or
        $script:request.Token -cnotmatch '^[0-9a-f]{32}$') {
        throw 'Invalid application update transaction.'
    }

    if (-not $Apply) {
        $trial = Get-TrialProcess $ready
        if ($trial -and -not [IO.File]::Exists($aborting)) {
            Record-Result "SW-Agent $($script:request.Version) installed."
            Clear-Transaction
            exit 3 # The trial bridge is alive and becomes the active bridge.
        }
        Wait-ForKnownProcess $bridge $script:request.ParentPid 45
        $trial = Get-TrialProcess $trialPath
        if ($trial) {
            $trial.Kill()
            $trial.WaitForExit()
        }
        Restore-Previous
        Record-Result "Update to $($script:request.Version) was interrupted. The previous release is active."
        Clear-Transaction
        exit 0
    }
    if ($Token -cne $script:request.Token -or (Test-ThisSwap)) { exit 3 }

    $trial = $null
    try {
        Wait-ForKnownProcess $bridge $script:request.ParentPid 45
        if ((Get-Item -LiteralPath $package).Length -ne $script:request.Size -or
            (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -cne $script:request.Sha256) {
            throw 'The staged package failed SHA-256 or size verification.'
        }
        Assert-BundleIdentity $package
        foreach ($path in @($backup, $surfaces, $ready, $trialPath, $rejected, $swapping, $aborting)) {
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
        }
        Copy-Release $current $backup
        Snapshot-Integration
        # From here a newly invoked helper may only recover the existing swap.
        $marker = [IO.File]::Create($swapping)
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($Token)
            $marker.Write($bytes, 0, $bytes.Length)
            $marker.Flush($true)
        }
        finally { $marker.Dispose() }
        $arguments = @('--silent', 'apply', '--norestart', '--rootDir', ('"' + $install + '"'),
            '--packageDir', ('"' + $packages + '"'), '--package', ('"' + $package + '"'))
        $applyProcess = Start-Process -FilePath $updater -ArgumentList $arguments -WindowStyle Hidden -PassThru
        if (-not $applyProcess.WaitForExit(120000)) { throw 'The updater did not finish within two minutes.' }
        if ($applyProcess.ExitCode -ne 0) { throw "Velopack reported exit code $($applyProcess.ExitCode)." }

        $env:SWAGENT_UPDATE_TRIAL = $Token
        try { $trial = Start-Process -FilePath $bridge -ArgumentList '--started-by-task' -PassThru }
        finally { Remove-Item Env:SWAGENT_UPDATE_TRIAL -ErrorAction SilentlyContinue }
        $deadline = [DateTime]::UtcNow.AddSeconds(65)
        while (-not $trial.HasExited -and [DateTime]::UtcNow -lt $deadline) {
            if (Get-TrialProcess $ready) {
                Record-Result "SW-Agent $($script:request.Version) installed."
                Clear-Transaction
                exit 0
            }
            Start-Sleep -Milliseconds 150
        }
        throw 'The replacement bridge and its worker did not complete startup verification.'
    }
    catch {
        $failure = $_.Exception.Message
        if ($trial -and -not $trial.HasExited) {
            $trial.Kill()
            $trial.WaitForExit()
        }
        Restore-Previous
        Record-Result "Update to $($script:request.Version) failed. The previous release is active. $failure"
        Clear-Transaction
        Start-Process -FilePath $bridge -ArgumentList '--started-by-task'
        exit 1
    }
}
catch {
    Record-Result "SW-Agent update recovery is pending. $($_.Exception.Message)"
    exit 2
}
finally { $lock.Dispose() }
