<#
.SYNOPSIS
    Checks the dev install's safety logic (tools/lib/install.ps1, tools/lib/process.ps1 and
    tools/lib/task.ps1) in a scratch folder: ownership refusals, the folder swap and its put-back, the
    shim's rename-swap, idempotent re-runs, argument quoting, the JSON writer, the WSL template fill, the
    scheduled task's XML (filled in and checked against the fields SPEC/02 section 11.1 fixes, never
    registered) with the test-task argument guard, and the quit-event path with a stand-in process.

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
. (Join-Path $PSScriptRoot 'lib\task.ps1')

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

    # ------------------------------------------------------------ knowledge and generation
    Reset-Scratch
    $zip = Join-Path $root 'knowledge test.zip'
    [System.IO.File]::WriteAllText($zip, 'the bridge verifies the contents')
    Check 'a production install calls the pinned install' ((Get-DevKnowledgeArguments) -ceq '--install-pinned-knowledge')
    Check 'a test instance without a zip makes no knowledge install call' (@(Get-DevKnowledgeArguments -Instance test).Count -eq 0)
    $zipArgs = @(Get-DevKnowledgeArguments -Instance test -KnowledgeZip $zip)
    Check 'a test instance passes the zip path and instance to the bridge' ($zipArgs.Count -eq 4 -and $zipArgs[0] -ceq '--install-knowledge-zip' -and $zipArgs[1] -ceq $zip -and $zipArgs[2] -ceq '--instance' -and $zipArgs[3] -ceq 'test')
    Check 'a production install refuses a local zip' ($null -ne (Get-Failure { Get-DevKnowledgeArguments -KnowledgeZip $zip }))
    Check 'a missing zip is refused at preflight' ($null -ne (Get-Failure { Get-DevKnowledgeArguments -Instance test -KnowledgeZip "$zip.missing" }))

    $side = Join-Path $root 'market'
    New-Item -ItemType Directory $side | Out-Null
    Check 'a previously empty marketplace root is accepted' ($null -eq (Get-Failure { Assert-OwnedPluginSide $side }))
    $marketDir = Join-Path $side '.claude-plugin'
    New-Item -ItemType Directory $marketDir | Out-Null
    Check 'an unowned nonempty marketplace root is refused' ($null -ne (Get-Failure { Assert-OwnedPluginSide $side }))
    Write-TextFile (Join-Path $marketDir 'marketplace.json') '{"plugins":[{"source":"./sw-agent-12"}]}'
    Check 'Claude validation follows the current generation' ((Get-ClaudeGenerationName $side) -ceq 'sw-agent-12')
    Write-TextFile (Join-Path $marketDir 'marketplace.json') '{"plugins":[{"source":"../someone-else"}]}'
    Check 'a displaced generation is refused' ($null -ne (Get-Failure { Get-ClaudeGenerationName $side }))
    $generate = Join-Path $side 'generate.json'
    Write-PluginGenerationConfig $generate ([ordered] @{ windows = $true; wsl = $null })
    $locked = Lock-File $generate
    try { $failure = Get-Failure { Write-PluginGenerationConfig $generate ([ordered] @{ windows = $false; wsl = $null }) } }
    finally { $locked.Dispose() }
    Check 'a locked generation config preserves the previous file' ($failure -and (Read-JsonFile $generate).windows)
    Check 'failed config replace leaves no temporary file' (@(Get-ChildItem -LiteralPath $side -Filter 'generate.json.new-*').Count -eq 0)
    Write-PluginGenerationConfig $generate ([ordered] @{ windows = $false; wsl = $null })
    Check 'valid config can be written again' (-not (Read-JsonFile $generate).windows)

    $legacy = Join-Path $root 'cache\SW-Macro-Database'
    New-Folder $legacy 'local data'
    Remove-LegacyKnowledgeClone $root
    Check 'legacy cleanup leaves a same-named ordinary directory' ((Get-FolderText $legacy) -ceq 'local data')
    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($git) {
        Remove-Item -LiteralPath (Join-Path $legacy 'content.txt') -Force
        foreach ($expectedOrigin in @(
            'https://github.com/MoZ200701/SW-Macro-Database.git',
            'https://github.com/M0ooBot/SW-Macro-Database.git'
        )) {
            New-Folder $legacy 'local data'
            $init = Invoke-Process $git.Source @('-C', $legacy, 'init', '--quiet')
            if ($init.ExitCode -ne 0) { throw (Format-ProcessOutput $init) }
            $remote = Invoke-Process $git.Source @('-C', $legacy, 'remote', 'add', 'origin', $expectedOrigin)
            if ($remote.ExitCode -ne 0) { throw (Format-ProcessOutput $remote) }
            Remove-LegacyKnowledgeClone $root
            Check "legacy cleanup preserves working-tree entries at $expectedOrigin" ((Get-FolderText $legacy) -ceq 'local data')
            Remove-Item -LiteralPath (Join-Path $legacy 'content.txt') -Force
            $commit = Invoke-Process $git.Source @('-C', $legacy, '-c', 'user.name=Scratch', '-c', 'user.email=scratch@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '--quiet', '--allow-empty', '-m', 'Local scratch commit')
            if ($commit.ExitCode -ne 0) { throw (Format-ProcessOutput $commit) }
            Remove-LegacyKnowledgeClone $root
            Check "legacy cleanup preserves local-only Git history at $expectedOrigin" (Test-Path -LiteralPath $legacy)
            $remoteRef = Invoke-Process $git.Source @('-C', $legacy, 'update-ref', 'refs/remotes/origin/main', 'HEAD')
            if ($remoteRef.ExitCode -ne 0) { throw (Format-ProcessOutput $remoteRef) }
            $remote = Invoke-Process $git.Source @('-C', $legacy, 'remote', 'set-url', 'origin', 'https://example.invalid/unrelated.git')
            if ($remote.ExitCode -ne 0) { throw (Format-ProcessOutput $remote) }
            Remove-LegacyKnowledgeClone $root
            Check 'legacy cleanup leaves a no-checkout repository with another origin' (Test-Path -LiteralPath $legacy)
            $remote = Invoke-Process $git.Source @('-C', $legacy, 'remote', 'set-url', 'origin', $expectedOrigin)
            if ($remote.ExitCode -ne 0) { throw (Format-ProcessOutput $remote) }
            Remove-LegacyKnowledgeClone $root
            Check "legacy cleanup removes the old no-checkout cache at $expectedOrigin" (-not (Test-Path -LiteralPath $legacy))
        }
    }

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

    # ------------------------------------------------------------ scheduled task XML (never registered)
    $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    Check 'task name: product' ((Get-BridgeTaskName $sid '') -ceq "SwAgent-Bridge-$sid")
    Check 'task name: test instance' ((Get-BridgeTaskName $sid 'e2e-1') -ceq "SwAgent-Bridge-$sid-e2e-1")
    Check 'quit event name' ((Get-BridgeQuitEventName $sid 'e2e-1') -ceq "Local\SwAgent.Bridge.Quit.$sid-e2e-1")
    Check 'mutex name' ((Get-BridgeMutexName $sid '') -ceq "Local\SwAgent.Bridge.$sid")

    $productArgs = Get-BridgeTaskArguments '' $null
    Check 'the product task runs --started-by-task' ((@($productArgs) -join ' ') -ceq '--started-by-task')
    Check 'the product task takes no -TaskArguments' ($null -ne (Get-Failure { Get-BridgeTaskArguments '' @('--sw-pid', '1') }))
    Check 'a test task without --sw-pid or an allow list is refused' ($null -ne (Get-Failure { Get-BridgeTaskArguments 'e2e-1' @('--test-sleep-job') }))
    Check 'a test task with no arguments is refused' ($null -ne (Get-Failure { Get-BridgeTaskArguments 'e2e-1' @() }))
    foreach ($guard in @(@('--sw-pid', '42'), @('--test-allow', '42@1'), @('--test-allow-none'))) {
        $testArgs = Get-BridgeTaskArguments 'e2e-1' $guard
        Check "a test task with $($guard[0]) is accepted" ((@($testArgs) -join ' ') -ceq ((@('--instance', 'e2e-1', '--test-headless') + $guard) -join ' '))
    }

    $exe = "C:\Users\O'Brien & Co\AppData\Local\SwAgent-e2e-1\app\SwAgent.Bridge.exe"
    $xmlText = New-BridgeTaskXml -TaskName (Get-BridgeTaskName $sid 'e2e-1') -Sid $sid -BridgeExe $exe -Arguments @('--instance', 'e2e-1', '--test-headless', '--sw-pid', '42', '--note', 'a "b" <c>') -Description 'test & <check>'
    $xml = [xml] $xmlText
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
    function Get-TaskField([string] $Path) { $node = $xml.SelectSingleNode($Path, $ns); if ($node) { $node.InnerText } else { '<missing>' } }
    Check 'task XML: no placeholder left' (-not ($xmlText -match '\{\{'))
    Check 'task XML: URI at the root folder' ((Get-TaskField '/t:Task/t:RegistrationInfo/t:URI') -ceq "\SwAgent-Bridge-$sid-e2e-1")
    Check 'task XML: the description, escaped' ((Get-TaskField '/t:Task/t:RegistrationInfo/t:Description') -ceq 'test & <check>')
    Check 'task XML: the user SID' ((Get-TaskField '/t:Task/t:Principals/t:Principal/t:UserId') -ceq $sid)
    Check 'task XML: interactive token' ((Get-TaskField '/t:Task/t:Principals/t:Principal/t:LogonType') -ceq 'InteractiveToken')
    Check 'task XML: not elevated' ((Get-TaskField '/t:Task/t:Principals/t:Principal/t:RunLevel') -ceq 'LeastPrivilege')
    Check 'task XML: no trigger' ($xml.SelectSingleNode('/t:Task/t:Triggers', $ns).ChildNodes.Count -eq 0)
    Check 'task XML: IgnoreNew' ((Get-TaskField '/t:Task/t:Settings/t:MultipleInstancesPolicy') -ceq 'IgnoreNew')
    Check 'task XML: starts on battery' ((Get-TaskField '/t:Task/t:Settings/t:DisallowStartIfOnBatteries') -ceq 'false')
    Check 'task XML: keeps running on battery' ((Get-TaskField '/t:Task/t:Settings/t:StopIfGoingOnBatteries') -ceq 'false')
    Check 'task XML: no time limit' ((Get-TaskField '/t:Task/t:Settings/t:ExecutionTimeLimit') -ceq 'PT0S')
    Check 'task XML: normal priority (5)' ((Get-TaskField '/t:Task/t:Settings/t:Priority') -ceq '5')
    Check 'task XML: enabled' ((Get-TaskField '/t:Task/t:Settings/t:Enabled') -ceq 'true')
    Check 'task XML: the bridge exe' ((Get-TaskField '/t:Task/t:Actions/t:Exec/t:Command') -ceq $exe)
    Check 'task XML: its folder as the working directory' ((Get-TaskField '/t:Task/t:Actions/t:Exec/t:WorkingDirectory') -ceq (Split-Path -Parent $exe))
    $argLine = Get-TaskField '/t:Task/t:Actions/t:Exec/t:Arguments'
    $argv = [SwAgentTest.Native]::Split('prog.exe ' + $argLine)
    Check 'task XML: the arguments round-trip' ((($argv | Select-Object -Skip 1) -join '|') -ceq '--instance|e2e-1|--test-headless|--sw-pid|42|--note|a "b" <c>') "argv: $($argv -join ' | ')"
    Check 'task XML: one Exec action' ($xml.SelectNodes('/t:Task/t:Actions/t:Exec', $ns).Count -eq 1)

    # ------------------------------------------------------------ enabling the task again (stubbed Task Scheduler)
    # Review B2 #8: the install's finally enables the task whenever it exists disabled, whoever disabled it.
    foreach ($case in @(@{ State = 'Disabled'; Enables = $true }, @{ State = 'Ready'; Enables = $false }, @{ State = $null; Enables = $false })) {
        $result = & {
            $script:enableCalls = 0
            $state = $case.State
            function Get-BridgeTask([string] $TaskName) { if ($state) { [pscustomobject] @{ State = $state } } }
            function Enable-ScheduledTask { $script:enableCalls++ }
            Enable-BridgeTask 'SwAgent-Bridge-test'
        }
        $label = if ($case.State) { $case.State } else { 'missing' }
        Check "enable task: $label -> $(if ($case.Enables) { 'enabled' } else { 'left alone' })" ($result -eq $case.Enables -and $script:enableCalls -eq [int] $case.Enables) "returned $result, Enable-ScheduledTask called $($script:enableCalls) time(s)"
    }

    # ------------------------------------------------------------ quit event (a stand-in bridge)
    # A stand-in holds the bridge's mutex and waits on its quit event, as the bridge does, or ignores it.
    $instance = 'devinstall-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $eventName = Get-BridgeQuitEventName $sid $instance
    $mutexName = Get-BridgeMutexName $sid $instance
    # Mode: 'listens' (quits when the event is set), 'late' (listens, but creates its event 1.5 s after its mutex: a
    # bridge just starting), 'ignores' (has the event, never quits: a call held by a dialog), 'none' (no event: a
    # Phase A bridge).
    function Start-StandIn([string] $Mode) {
        $ready = Join-Path $root ("ready-" + [Guid]::NewGuid().ToString('N'))
        $script = @"
`$m = New-Object System.Threading.Mutex(`$true, '$mutexName')
if ('$Mode' -eq 'late') { [System.IO.File]::WriteAllText('$ready', 'ready'); Start-Sleep -Milliseconds 1500 }
`$e = if ('$Mode' -ne 'none') { New-Object System.Threading.EventWaitHandle(`$false, 'AutoReset', '$eventName') } else { `$null }
[System.IO.File]::WriteAllText('$ready', 'ready')
if ('$Mode' -in 'listens', 'late') { [void] `$e.WaitOne(60000) } else { Start-Sleep -Seconds 60 }
`$m.ReleaseMutex()
"@
        $process = Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile', '-NonInteractive', '-Command', $script -WindowStyle Hidden -PassThru
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath $ready) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        $process
    }

    Check 'quit event: no bridge is not running' ((Stop-BridgeByEvent -EventName $eventName -MutexName $mutexName -TimeoutSeconds 5) -eq 'not-running')
    $standIn = Start-StandIn 'listens'
    try {
        Check 'quit event: the stand-in holds the mutex' (Test-NamedMutex $mutexName)
        $outcome = Stop-BridgeByEvent -EventName $eventName -MutexName $mutexName -TimeoutSeconds 20
        Check 'quit event: a listening bridge is stopped' ($outcome -eq 'stopped') "outcome: $outcome"
        Check '...and has exited' ($standIn.WaitForExit(10000))
    }
    finally { if (-not $standIn.HasExited) { $standIn.Kill() } }

    # Review B2 #5: a bridge with its mutex but not yet its event is just starting, not a Phase A one.
    $standIn = Start-StandIn 'late'
    try {
        $outcome = Stop-BridgeByEvent -EventName $eventName -MutexName $mutexName -TimeoutSeconds 20
        Check 'quit event: a bridge that creates its event a moment after its mutex is stopped' ($outcome -eq 'stopped') "outcome: $outcome"
        Check '...and has exited' ($standIn.WaitForExit(10000))
    }
    finally { if (-not $standIn.HasExited) { $standIn.Kill() } }

    $standIn = Start-StandIn 'none'
    try {
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        Check 'quit event: a bridge without the event (Phase A) is reported' ((Stop-BridgeByEvent -EventName $eventName -MutexName $mutexName -TimeoutSeconds 5 -EventWaitSeconds 2) -eq 'no-event')
        Check '...after looking for the event for -EventWaitSeconds' ($clock.Elapsed.TotalSeconds -ge 2) "$($clock.Elapsed)"
    }
    finally { if (-not $standIn.HasExited) { $standIn.Kill() } }

    # A bridge that has the event but does not quit in time (a SolidWorks dialog holding a call): the install stops with that reason.
    $standIn = Start-StandIn 'ignores'
    try {
        $clock = [System.Diagnostics.Stopwatch]::StartNew()
        $failure = Get-Failure { Stop-BridgeByEvent -EventName $eventName -MutexName $mutexName -TimeoutSeconds 2 }
        Check 'quit event: a bridge that does not quit in time fails the install' ($null -ne $failure)
        Check '...after the timeout' ($clock.Elapsed.TotalSeconds -ge 2 -and $clock.Elapsed.TotalSeconds -lt 10) "$($clock.Elapsed)"
        Check '...naming a SolidWorks dialog as the likely reason' ($null -ne $failure -and $failure.Contains('dialog')) $failure
    }
    finally { if (-not $standIn.HasExited) { $standIn.Kill() } }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($script:failures -gt 0) {
    Write-Host "$($script:failures) check(s) failed." -ForegroundColor Red
    exit 1
}
Write-Host 'All dev-install checks passed.'
