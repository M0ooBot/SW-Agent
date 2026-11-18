<#
.SYNOPSIS
    Checks the dev install's safety logic (tools/lib/install.ps1 and tools/lib/process.ps1) in a
    scratch folder: ownership refusals, the folder swap and its put-back, the shim's rename-swap,
    idempotent re-runs, argument quoting, the JSON writer and the WSL template fill.

.DESCRIPTION
    Each case sets up folders under <ScratchRoot>, runs one helper, and checks the outcome: whether
    it threw, what the folders hold afterwards, and that nothing it did not own was touched. The
    folder failure cases hold a file open with no sharing, so a rename fails as it would with a
    file in use; the shim's holds it open sharing reads on purpose, so its hash can still be read
    and the failure is the rename's. A failed put-back is checked on Restore-Aside directly. Exits 1
    when any check fails.

    <ScratchRoot> is created by the harness and marked with a file of its own; an existing folder
    without that marker is refused, and the folder is deleted when the run ends. Nothing outside it
    is touched; nothing is built or installed.

.EXAMPLE
    tools\test-dev-install.ps1 -ScratchRoot C:\SwAgentBuild\scratch-dev-install
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ScratchRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\install.ps1')

$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot).TrimEnd('\', '/')
$ownMarker = Join-Path $root '.swagent-test-dev-install-harness'
if ((Test-Path -LiteralPath $root) -and -not (Test-Path -LiteralPath $ownMarker -PathType Leaf)) {
    throw "$root exists and was not made by this harness (no $(Split-Path -Leaf $ownMarker)); give a new or harness-made -ScratchRoot. It is deleted at the end."
}
$script:failures = 0

function Check([string] $Name, [bool] $Ok, [string] $Detail = '') {
    if ($Ok) { Write-Host "ok   $Name" }
    else {
        $script:failures++
        Write-Host "FAIL $Name$(if ($Detail) { ": $Detail" })" -ForegroundColor Red
    }
}

# Runs a block, its notes silenced; returns the exception message, or $null when it did not throw.
function Get-Failure([scriptblock] $Block) {
    try { & $Block 6>&1 | Out-Null; $null } catch { $_.Exception.Message }
}

function Reset-Scratch {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    [System.IO.File]::WriteAllText($ownMarker, 'test-dev-install.ps1 scratch root; deleted at the end of a run.')
}

# A folder holding one file with the given text, owned (with the install's marker) or not.
function New-Folder([string] $Path, [string] $Text, [switch] $Owned) {
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $Path 'content.txt'), $Text)
    if ($Owned) { Set-OwnedMarker $Path }
}

function Get-FolderText([string] $Path) {
    $file = Join-Path $Path 'content.txt'
    if (Test-Path -LiteralPath $file) { [System.IO.File]::ReadAllText($file) } else { '<missing>' }
}

function Get-LeftoverCount([string] $Pattern) { @(Get-ChildItem -LiteralPath $root -Filter $Pattern -Force).Count }

# A file held open with no sharing: renaming it or its folder fails until it is released.
function Lock-File([string] $Path) { [System.IO.File]::Open($Path, 'Open', 'Read', 'None') }

try {
    # ------------------------------------------------------------ ownership
    Reset-Scratch
    $foreign = Join-Path $root 'foreign'
    New-Folder $foreign 'theirs'
    Check 'a missing folder is fine' ($null -eq (Get-Failure { Assert-OwnedOrMissing (Join-Path $root 'missing') }))
    Check 'an unowned folder is refused' ($null -ne (Get-Failure { Assert-OwnedOrMissing $foreign }))
    Check 'New-OwnedFolder refuses an unowned folder' ($null -ne (Get-Failure { New-OwnedFolder $foreign }))
    $staged = Join-Path $root 'staged'
    New-Folder $staged 'new' -Owned
    Check 'Install-Folder refuses an unowned target' ($null -ne (Get-Failure { Install-Folder $staged $foreign }))
    Check '...and leaves it and the staged folder as they were' ((Get-FolderText $foreign) -eq 'theirs' -and (Get-FolderText $staged) -eq 'new' -and -not (Test-OwnedFolder $foreign))
    $owned = Join-Path $root 'owned'
    New-Folder $owned 'ours' -Owned
    Check 'an owned folder is accepted' ($null -eq (Get-Failure { Assert-OwnedOrMissing $owned }))
    Check 'New-OwnedFolder empties an owned folder' ($null -eq (Get-Failure { New-OwnedFolder $owned }) -and (Get-FolderText $owned) -eq '<missing>' -and (Test-OwnedFolder $owned))

    # ------------------------------------------------------------ Install-Folder
    Reset-Scratch
    $target = Join-Path $root 'app'
    New-Folder (Join-Path $root 'staged1') 'v1' -Owned
    Check 'a first install moves the staged folder in' ($null -eq (Get-Failure { Install-Folder (Join-Path $root 'staged1') $target }) -and (Get-FolderText $target) -eq 'v1' -and -not (Test-Path (Join-Path $root 'staged1')))
    New-Folder (Join-Path $root 'staged2') 'v2' -Owned
    Check 'a re-run replaces the owned folder' ($null -eq (Get-Failure { Install-Folder (Join-Path $root 'staged2') $target }) -and (Get-FolderText $target) -eq 'v2')
    Check '...and leaves no old copy' ((Get-LeftoverCount 'app.old-*') -eq 0)

    # The new folder cannot be renamed in (a file in it is held open): the old one is put back.
    New-Folder (Join-Path $root 'staged3') 'v3' -Owned
    $lock = Lock-File (Join-Path $root 'staged3\content.txt')
    try { $failure = Get-Failure { Install-Folder (Join-Path $root 'staged3') $target } }
    finally { $lock.Dispose() }
    Check 'a staged folder that cannot be renamed in fails the swap' ($null -ne $failure)
    Check '...and the old folder is put back' ((Get-FolderText $target) -eq 'v2' -and (Test-OwnedFolder $target))
    Check '...with no old copy left and the staged folder kept' ((Get-LeftoverCount 'app.old-*') -eq 0 -and (Get-FolderText (Join-Path $root 'staged3')) -eq 'v3')

    # The old folder cannot be renamed aside (a file in it is held open): nothing changes.
    $lock = Lock-File (Join-Path $target 'content.txt')
    try { $failure = Get-Failure { Install-Folder (Join-Path $root 'staged3') $target } }
    finally { $lock.Dispose() }
    Check 'an old folder in use fails the swap' ($null -ne $failure)
    Check '...and changes nothing' ((Get-FolderText $target) -eq 'v2' -and (Get-FolderText (Join-Path $root 'staged3')) -eq 'v3' -and (Get-LeftoverCount 'app.old-*') -eq 0)

    Check 'once released, the same swap succeeds' ($null -eq (Get-Failure { Install-Folder (Join-Path $root 'staged3') $target }) -and (Get-FolderText $target) -eq 'v3' -and (Get-LeftoverCount 'app.old-*') -eq 0)

    # Old copies a run could not delete go with the next swap; an unowned one is never touched.
    New-Folder (Join-Path $root 'app.old-20000101000000000') 'stale' -Owned
    New-Folder (Join-Path $root 'app.old-foreign') 'theirs'
    New-Folder (Join-Path $root 'staged4') 'v4' -Owned
    $null = Get-Failure { Install-Folder (Join-Path $root 'staged4') $target }
    Check 'a later swap deletes owned old copies only' ((Get-FolderText $target) -eq 'v4' -and -not (Test-Path (Join-Path $root 'app.old-20000101000000000')) -and (Get-FolderText (Join-Path $root 'app.old-foreign')) -eq 'theirs')

    # A put-back that fails too (here: the old copy is not where it was put): the original error
    # is what is thrown, saying where the old copy is, with the original as its inner exception.
    $original = $null
    try { [System.IO.Directory]::Move((Join-Path $root 'no-such-folder'), (Join-Path $root 'anywhere')) } catch { $original = $_ }
    $missingAside = Join-Path $root 'app.old-missing'
    $restoreError = $null
    try { Restore-Aside $original $missingAside $target 'folder' $false } catch { $restoreError = $_.Exception }
    Check 'a failed put-back throws' ($null -ne $original -and $null -ne $restoreError)
    Check '...with the original message' ($null -ne $restoreError -and $restoreError.Message.Contains($original.Exception.Message))
    Check '...and where the old copy is' ($null -ne $restoreError -and $restoreError.Message.Contains($missingAside))
    Check '...and the original as its inner exception' ($null -ne $restoreError -and [object]::ReferenceEquals($restoreError.InnerException, $original.Exception))

    # ------------------------------------------------------------ Install-Shim
    # Two real executables stand in for two shim builds, so one can run from bin\ as a session's
    # shim does: a running image can be renamed but not deleted.
    Reset-Scratch
    $bin = Join-Path $root 'bin'
    $exe = Join-Path $bin 'SwAgent.Shim.exe'
    $v1 = Join-Path $root 'shim-v1.exe'
    $v2 = Join-Path $root 'shim-v2.exe'
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\PING.EXE') -Destination $v1
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\where.exe') -Destination $v2
    $hashOf = { param($p) (Get-FileHash -LiteralPath $p).Hash }
    Check 'the shim is installed' ($null -eq (Get-Failure { Install-Shim $v1 $bin }) -and (& $hashOf $exe) -eq (& $hashOf $v1))
    $written = (Get-Item -LiteralPath $exe).LastWriteTimeUtc
    Check 'the same shim again changes nothing' ($null -eq (Get-Failure { Install-Shim $v1 $bin }) -and (Get-Item -LiteralPath $exe).LastWriteTimeUtc -eq $written -and @(Get-ChildItem -LiteralPath $bin).Count -eq 1)
    $session = Start-Process -FilePath $exe -ArgumentList '-n', '60', '127.0.0.1' -WindowStyle Hidden -PassThru
    try {
        Start-Sleep -Milliseconds 300
        Check 'a new shim replaces a running one' ($null -eq (Get-Failure { Install-Shim $v2 $bin }) -and (& $hashOf $exe) -eq (& $hashOf $v2))
        Check '...whose copy is renamed aside and kept while it runs' (@(Get-ChildItem -LiteralPath $bin -Filter 'SwAgent.Shim.exe.old-*').Count -eq 1)
    }
    finally {
        if (-not $session.HasExited) { $session.Kill() }
        $session.WaitForExit()
    }
    Check 'the next run deletes the copy no longer in use' ($null -eq (Get-Failure { Install-Shim $v2 $bin }) -and @(Get-ChildItem -LiteralPath $bin).Count -eq 1)
    # A shim held open for reading without delete sharing can be read (so its hash differs from the
    # new one's) but not renamed aside: the install fails at the rename, the shim stays, and the
    # copied-in new one is removed.
    $locked = [System.IO.File]::Open($exe, 'Open', 'Read', 'Read')
    try {
        $failure = Get-Failure { Install-Shim $v1 $bin }
        $hashWhileLocked = & $hashOf $exe
    }
    finally { $locked.Dispose() }
    # The lock lets the hash be read (checked while it is held), so the failure is the rename's.
    Check 'a shim that cannot be renamed aside fails at the rename' ($null -ne $failure -and $hashWhileLocked -eq (& $hashOf $v2)) $failure
    Check '...the shim stays' ((& $hashOf $exe) -eq (& $hashOf $v2) -and @(Get-ChildItem -LiteralPath $bin -Filter 'SwAgent.Shim.exe.old-*').Count -eq 0)
    Check '...and no new copy is left' (-not (Test-Path -LiteralPath "$exe.new"))
    Check 'once released, the same install succeeds' ($null -eq (Get-Failure { Install-Shim $v1 $bin }) -and (& $hashOf $exe) -eq (& $hashOf $v1) -and @(Get-ChildItem -LiteralPath $bin).Count -eq 1)

    # ------------------------------------------------------------ argument quoting
    Add-Type -Namespace SwAgentTest -Name Native -MemberDefinition @'
[DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern IntPtr CommandLineToArgvW(string cmdLine, out int argc);
[DllImport("kernel32.dll")]
public static extern IntPtr LocalFree(IntPtr mem);
public static string[] Split(string cmdLine) {
    int argc;
    IntPtr argv = CommandLineToArgvW(cmdLine, out argc);
    try {
        var result = new string[argc];
        for (int i = 0; i < argc; i++) result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
        return result;
    } finally { LocalFree(argv); }
}
'@
    $quoteCases = @('plain', '', 'a b', 'trailing\', 'a b\', 'em"bed', 'x\"y', 'back\\"q', '\\server\share\', '"', '\', "tab`tin", 'C:\Program Files (x86)\x.exe', "C:\path with 'quote'\x")
    foreach ($case in $quoteCases) {
        $line = 'prog.exe ' + (ConvertTo-CommandLineArgument $case) + ' end'
        $argv = [SwAgentTest.Native]::Split($line)
        Check "quoting round-trips [$case]" ($argv.Count -eq 3 -and $argv[1] -ceq $case -and $argv[2] -ceq 'end') "argv: $($argv -join ' | ')"
    }

    # ------------------------------------------------------------ JSON writer
    $tricky = "quote "" back \ apostrophe ' angle <b> & tab`t newline`n cr`r ctl$([char]1) accent " + [char]0xE9
    $value = [ordered]@{
        text   = $tricky
        number = 30
        flag   = $true
        none   = $null
        empty  = @()
        args   = @('--caller', 'windows')
        nested = @([ordered]@{ type = 'command'; args = @('x') }, [ordered]@{})
    }
    $json = ConvertTo-JsonText $value
    $back = $json | ConvertFrom-Json
    Check 'JSON: strings round-trip exactly' ($back.text -ceq $tricky)
    Check 'JSON: numbers, booleans, null' ($back.number -eq 30 -and $back.flag -eq $true -and $null -eq $back.none)
    Check 'JSON: arrays and nested objects' (@($back.empty).Count -eq 0 -and ($back.args -join ',') -eq '--caller,windows' -and $back.nested[0].type -eq 'command' -and @($back.nested[0].args)[0] -eq 'x')
    Check 'JSON: apostrophes and angle brackets are written as they are' ($json.Contains("apostrophe ' angle <b> &"))
    Check 'JSON: control characters are escaped' ($json.Contains('\' + 'u0001') -and $json.Contains('\t') -and $json.Contains('\n') -and $json.Contains('\r') -and -not $json.Contains([string][char]1))
    Check 'JSON: re-writing what was read gives the same text' ((ConvertTo-JsonText $back) -ceq $json)
    Check 'JSON: scalar arrays on one line' ($json.Contains('"args": ["--caller", "windows"]'))

    # ------------------------------------------------------------ WSL template fill
    Reset-Scratch
    $template = Join-Path $root 'template.sh'
    $placeholder = '@DATA' + '_ROOT_WSL@'
    [System.IO.File]::WriteAllText($template, "# a comment`nshim='$placeholder/bin/SwAgent.Shim.exe'`n", $Utf8NoBom)
    $filled = Expand-WslTemplate $template "/mnt/c/Users/O'Brien/SwAgentData"
    Check 'template: a quote in the path is written as an escaped quote' ($filled.Contains("shim='/mnt/c/Users/O'\''Brien/SwAgentData/bin/SwAgent.Shim.exe'"))
    [System.IO.File]::WriteAllText($template, "# $placeholder`nshim='$placeholder'`n", $Utf8NoBom)
    Check 'template: a placeholder named twice is refused' ($null -ne (Get-Failure { Expand-WslTemplate $template '/x' }))
    [System.IO.File]::WriteAllText($template, "shim=none`n", $Utf8NoBom)
    Check 'template: no placeholder is refused' ($null -ne (Get-Failure { Expand-WslTemplate $template '/x' }))
    [System.IO.File]::WriteAllText($template, "shim='$placeholder'`n", (New-Object System.Text.UTF8Encoding($true)))
    Check 'template: a byte order mark is refused' ($null -ne (Get-Failure { Expand-WslTemplate $template '/x' }))
    foreach ($real in @('sw-agent-shim.sh', 'sw-agent-deny-check.sh')) {
        $path = Join-Path (Split-Path -Parent $PSScriptRoot) "src\SwAgent.Shim\wsl\$real"
        Check "template: $real names the placeholder once" ($null -eq (Get-Failure { Expand-WslTemplate $path '/x' })) (Get-Failure { Expand-WslTemplate $path '/x' })
    }
    $out = Join-Path $root 'out.sh'
    Write-TextFile $out "a`r`nb`n"
    $bytes = [System.IO.File]::ReadAllBytes($out)
    Check 'Write-TextFile writes LF without a BOM' (($bytes -join ',') -eq '97,10,98,10')
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($script:failures -gt 0) {
    Write-Host "$($script:failures) check(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host 'All dev-install checks passed.'
