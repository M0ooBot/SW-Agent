# Process helpers shared by tools/dev-install.ps1 and tools/test-deny-hook.ps1 (dot-sourced).
# Windows PowerShell 5.1 mangles quotes in the arguments of native commands and turns their stderr
# into errors, so these start processes directly, with exact arguments, and read stdout and stderr
# as UTF-8.

# One argument as the Windows C runtime and CommandLineToArgvW read it back.
function ConvertTo-CommandLineArgument([string] $Argument) {
    if ($Argument.Length -gt 0 -and $Argument -notmatch '[\s"]') { return $Argument }
    '"' + ($Argument -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
}

# Cancel the process and any child CLI. Windows PowerShell/.NET Framework Process.Kill only
# stops the immediate process (an npm wrapper can have a CLI child writing client settings).
function Stop-ProcessTree($Process) {
    if ($Process.HasExited) { return }
    $stop = New-Object System.Diagnostics.ProcessStartInfo
    $stop.FileName = Join-Path ([Environment]::SystemDirectory) 'taskkill.exe'
    $stop.Arguments = "/F /T /PID $($Process.Id)"
    $stop.UseShellExecute = $false
    $stop.CreateNoWindow = $true
    $stop.RedirectStandardOutput = $true
    $stop.RedirectStandardError = $true
    try {
        $killer = [System.Diagnostics.Process]::Start($stop)
        try {
            if (-not $killer.WaitForExit(2000)) { $killer.Kill() }
        }
        finally { $killer.Dispose() }
    }
    finally {
        if (-not $Process.HasExited) { $Process.Kill() }
    }
}

# Runs a program and returns its exit code, stdout and stderr; -InputText is written to its stdin
# as UTF-8, which is then closed.
function Invoke-Process {
    param(
        [Parameter(Mandatory = $true)] [string] $FilePath,
        [string[]] $Arguments = @(),
        [hashtable] $Environment = @{},
        [string] $WorkingDirectory,
        [datetime] $Deadline = [datetime]::MaxValue,
        $InputText = $null  # untyped: a [string] parameter would turn null into ''
    )
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = (@($Arguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    if ($WorkingDirectory) { $psi.WorkingDirectory = $WorkingDirectory }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $null -ne $InputText
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    foreach ($name in $Environment.Keys) { $psi.EnvironmentVariables[$name] = [string] $Environment[$name] }
    if ([datetime]::UtcNow -ge $Deadline) { throw "$FilePath did not start before the operation timed out." }
    $process = [System.Diagnostics.Process]::Start($psi)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($null -ne $InputText) {
            $bytes = $utf8.GetBytes($InputText)
            # A process that exits without reading its input closes the pipe; its exit code tells.
            try { $process.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length) } catch [System.IO.IOException] { }
            try { $process.StandardInput.Close() } catch [System.IO.IOException] { }
        }
        if ($Deadline -eq [datetime]::MaxValue) { $process.WaitForExit() }
        else {
            $milliseconds = [Math]::Max(0, ($Deadline - [datetime]::UtcNow).TotalMilliseconds)
            if (-not $process.WaitForExit([int] $milliseconds)) {
                try { Stop-ProcessTree $process } catch [InvalidOperationException] { }
                throw "$FilePath timed out. Retry this target to complete its registration."
            }
            # After exit, a descendant may still hold one of the inherited handles.
            $milliseconds = [Math]::Max(0, ($Deadline - [datetime]::UtcNow).TotalMilliseconds)
            if (-not [System.Threading.Tasks.Task]::WaitAll(@($stdout, $stderr), [int] $milliseconds)) {
                throw "$FilePath timed out while closing its output."
            }
        }
        [pscustomobject]@{ ExitCode = $process.ExitCode; StdOut = $stdout.Result; StdErr = $stderr.Result }
    }
    finally {
        $process.Dispose()
    }
}

# A command run inside a WSL distro. --exec: no Linux shell reads the arguments again.
# WSL_UTF8: wsl.exe's own messages in UTF-8, like the Linux side's output.
function Invoke-Wsl {
    param(
        [Parameter(Mandatory = $true)] [string] $Distro,
        [Parameter(Mandatory = $true)] [string[]] $Command,
        [datetime] $Deadline = [datetime]::MaxValue,
        $InputText = $null  # untyped: a [string] parameter would turn null into ''
    )
    if ($Deadline -ne [datetime]::MaxValue) {
        # Stop Linux commands as a group even if a CLI forks. Fall back to the
        # outer WSL process deadline on minimal distributions without timeout.
        $seconds = [Math]::Max(1, [Math]::Floor(($Deadline - [datetime]::UtcNow).TotalSeconds) - 1)
        $Command = @('sh', '-c', 'if command -v timeout >/dev/null 2>&1; then limit=$1; shift; exec timeout -k 1 "$limit" "$@"; fi; shift; exec "$@"',
            'sw-agent-deadline', [string] $seconds) + $Command
    }
    Invoke-Process -FilePath 'wsl.exe' -Arguments (@('-d', $Distro, '--exec') + $Command) -Environment @{ WSL_UTF8 = '1' } -Deadline $Deadline -InputText $InputText
}

# stdout and stderr of a result, trimmed, for messages.
function Format-ProcessOutput($Result) {
    (@($Result.StdOut.Trim(), $Result.StdErr.Trim()) | Where-Object { $_ }) -join [Environment]::NewLine
}

# The installed WSL distros, and the default one, from the registry (wsl.exe --list writes UTF-16).
function Get-WslDistros {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    $names = @()
    $default = $null
    if (-not (Test-Path $key)) { return [pscustomobject]@{ Names = $names; Default = $default } }
    $defaultId = (Get-ItemProperty -Path $key).PSObject.Properties['DefaultDistribution']
    foreach ($sub in @(Get-ChildItem -Path $key)) {
        $name = (Get-ItemProperty -LiteralPath $sub.PSPath).PSObject.Properties['DistributionName']
        if (-not $name) { continue }
        $names += $name.Value
        if ($defaultId -and $sub.PSChildName -eq $defaultId.Value) { $default = $name.Value }
    }
    [pscustomobject]@{ Names = $names; Default = $default }
}
