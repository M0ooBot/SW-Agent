# Install helpers of tools/dev-install.ps1, dot-sourced (tools/test-dev-install.ps1 checks them).
# Every folder the install creates carries a marker file; a folder in its way without one stops it,
# so it never deletes or replaces what it did not create (SPEC/01 section 10).

$InstallMarkerName = '.sw-agent-dev-install'
$InstallMarkerText = "Created by SW-Agent's tools/dev-install.ps1, which may replace or delete this folder.`n"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Note([string] $Text) { Write-Host "   $Text" }

function Test-OwnedFolder([string] $Path) { Test-Path -LiteralPath (Join-Path $Path $InstallMarkerName) -PathType Leaf }

function Set-OwnedMarker([string] $Path) {
    [System.IO.File]::WriteAllText((Join-Path $Path $InstallMarkerName), $InstallMarkerText, $Utf8NoBom)
}

function Assert-OwnedOrMissing([string] $Path) {
    if ((Test-Path -LiteralPath $Path) -and -not (Test-OwnedFolder $Path)) {
        throw "$Path exists and was not created by the dev install (no $InstallMarkerName in it). Move it away and run the install again."
    }
}

# The generator accepts an empty side and otherwise requires the install ownership marker.
function Assert-OwnedPluginSide([string] $Path) {
    if ((Test-Path -LiteralPath $Path -PathType Container) -and
        @(Get-ChildItem -LiteralPath $Path -Force).Count -eq 0) { return }
    Assert-OwnedOrMissing $Path
}

# Claude must validate the current generation, using the Windows view to read its marketplace.
function Get-ClaudeGenerationName([string] $MarketplaceDir) {
    $path = Join-Path $MarketplaceDir '.claude-plugin\marketplace.json'
    $market = Read-JsonFile $path
    $plugins = @($market.plugins)
    if ($plugins.Count -ne 1 -or $plugins[0].source -isnot [string] -or
        $plugins[0].source -cnotmatch '^\./(sw-agent(?:-[1-9][0-9]{0,8})?)\z') {
        throw "$path does not name one SW-Agent generation in its source."
    }
    $Matches[1]
}

# Determine the bridge command before stopping an existing install.
function Get-DevKnowledgeArguments([string] $Instance, [string] $KnowledgeZip) {
    if (-not $Instance) {
        if ($KnowledgeZip) { throw '-KnowledgeZip is available only with -Instance.' }
        return '--install-pinned-knowledge'
    }
    if (-not $KnowledgeZip) { return }
    $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($KnowledgeZip)
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Knowledge ZIP '$path' does not exist." }
    @('--install-knowledge-zip', $path, '--instance', $Instance)
}

# Atomically replace the bridge's generation configuration while the bridge is stopped.
function Write-PluginGenerationConfig([string] $Path, $Configuration) {
    $temporary = "$Path.new-" + [Guid]::NewGuid().ToString('N')
    try {
        Write-JsonFile $temporary $Configuration
        if ([System.IO.File]::Exists($Path)) { [System.IO.File]::Replace($temporary, $Path, [NullString]::Value) }
        else { [System.IO.File]::Move($temporary, $Path) }
    }
    finally {
        if ([System.IO.File]::Exists($temporary)) { [System.IO.File]::Delete($temporary) }
    }
}

# Phase B used --no-checkout at the old origin. Also recognize caches relinked after the GitHub rename.
# Keep any worktree entries or local-only history.
function Remove-LegacyKnowledgeClone([string] $DataRoot) {
    $rootPath = [System.IO.Path]::GetFullPath($DataRoot)
    $legacy = Join-Path $rootPath 'cache\SW-Macro-Database'
    if (-not (Test-Path -LiteralPath $legacy -PathType Container)) { return }
    foreach ($path in @($rootPath, (Split-Path -Parent $legacy), $legacy, (Join-Path $legacy '.git'))) {
        $directory = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if (-not $directory -or -not $directory.PSIsContainer -or
            ($directory.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) { return }
    }

    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $git) { return }
    $origin = Invoke-Process -FilePath $git.Source -Arguments @('-C', $legacy, 'config', '--local', '--get', 'remote.origin.url')
    if ($origin.ExitCode -ne 0 -or $origin.StdOut.Trim() -cnotin @(
        'https://github.com/MoZ200701/SW-Macro-Database.git',
        'https://github.com/M0ooBot/SW-Macro-Database.git'
    )) { return }

    if (@(Get-ChildItem -LiteralPath $legacy -Force | Where-Object { $_.Name -cne '.git' }).Count -gt 0) { return }
    $local = Invoke-Process -FilePath $git.Source -Arguments @('-C', $legacy, 'rev-list', '--max-count=1', '--all', '--not', '--remotes=origin')
    if ($local.ExitCode -ne 0 -or $local.StdOut.Trim()) { return }
    foreach ($entry in @('.git\worktrees', '.git\objects\info\alternates')) {
        if (Test-Path -LiteralPath (Join-Path $legacy $entry)) { return }
    }
    if (@(Get-ChildItem -LiteralPath $legacy -Recurse -Force -Attributes ReparsePoint).Count -gt 0) { return }

    $retired = "$legacy.retired-" + [Guid]::NewGuid().ToString('N')
    [System.IO.Directory]::Move($legacy, $retired)
    Remove-Item -LiteralPath $retired -Recurse -Force
    if (Test-Path -LiteralPath $retired) { throw "Could not remove the old knowledge cache at $retired." }
    Write-Note "Removed the old SW-Macro-Database clone at $legacy."
}

# A fresh, empty folder the install owns (an earlier run's leftover of the same name is removed).
function New-OwnedFolder([string] $Path) {
    Assert-OwnedOrMissing $Path
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    Set-OwnedMarker $Path
}

# Removes the owned leftovers <Path>.old-* of earlier swaps; one still in use stays for a later run.
function Remove-OldCopies([string] $Path) {
    $parent = Split-Path -Parent $Path
    $leaf = Split-Path -Leaf $Path
    foreach ($old in @(Get-ChildItem -LiteralPath $parent -Directory -Filter "$leaf.old-*" -ErrorAction SilentlyContinue)) {
        if (-not (Test-OwnedFolder $old.FullName)) { continue }
        try { Remove-Item -LiteralPath $old.FullName -Recurse -Force -ErrorAction Stop }
        catch { Write-Note "Could not delete $($old.FullName) yet ($($_.Exception.Message)); a later run will." }
    }
}

# Puts back what an install renamed aside, after the install failed with Original. When that
# fails too, the original error is what is thrown, saying where the old copy now is.
function Restore-Aside($Original, [string] $Aside, [string] $Target, [string] $What, [bool] $IsFile) {
    try {
        if ($IsFile) { [System.IO.File]::Move($Aside, $Target) } else { [System.IO.Directory]::Move($Aside, $Target) }
    }
    catch {
        $message = "$($Original.Exception.Message) Putting the old $What back failed too ($($_.Exception.Message)): it is at $Aside; rename it to $Target."
        throw (New-Object System.IO.IOException($message, $Original.Exception))
    }
}

# Moves the finished folder Staged into Target with directory renames only: the old Target is
# renamed aside first and put back if the new one cannot be renamed in, so Target is never half
# written. Target must be missing or owned.
function Install-Folder([string] $Staged, [string] $Target) {
    Assert-OwnedOrMissing $Target
    $aside = $null
    if (Test-Path -LiteralPath $Target) {
        $aside = "$Target.old-" + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff')
        [System.IO.Directory]::Move($Target, $aside)
    }
    try {
        [System.IO.Directory]::Move($Staged, $Target)
    }
    catch {
        $original = $_
        if ($aside) { Restore-Aside $original $aside $Target 'folder' $false }
        throw $original
    }
    Remove-OldCopies $Target
}

# <BinDir>\SwAgent.Shim.exe by rename-swap (DESIGN.md section 5): a running copy can be renamed
# but not overwritten, so it is renamed aside and deleted once nothing runs it. Returns the path.
function Install-Shim([string] $NewExe, [string] $BinDir) {
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
    $target = Join-Path $BinDir 'SwAgent.Shim.exe'
    if ((Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $NewExe).Hash) {
        Write-Note "$target is up to date."
    }
    else {
        $incoming = "$target.new"
        Copy-Item -LiteralPath $NewExe -Destination $incoming -Force
        $aside = $null
        try {
            if (Test-Path -LiteralPath $target) {
                $asidePath = "$target.old-" + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff')
                [System.IO.File]::Move($target, $asidePath)
                $aside = $asidePath
            }
            [System.IO.File]::Move($incoming, $target)
        }
        catch {
            $original = $_
            # The new copy goes; the old one comes back if it was moved.
            Remove-Item -LiteralPath $incoming -Force -ErrorAction SilentlyContinue
            if ($aside) { Restore-Aside $original $aside $target 'shim' $true }
            throw $original
        }
        Write-Note "Installed $target."
    }
    foreach ($old in @(Get-ChildItem -LiteralPath $BinDir -File -Filter 'SwAgent.Shim.exe.old-*')) {
        try { Remove-Item -LiteralPath $old.FullName -Force -ErrorAction Stop }
        catch { Write-Note "$($old.Name) is still in use by a session; a later run deletes it." }
    }
    $target
}

# LF line endings, UTF-8 without a BOM: the WSL scripts need both (SPEC/01 section 11).
function Write-TextFile([string] $Path, [string] $Text) {
    [System.IO.File]::WriteAllText($Path, $Text.Replace("`r`n", "`n"), $Utf8NoBom)
}

function Read-JsonFile([string] $Path) {
    [System.IO.File]::ReadAllText($Path, $Utf8NoBom) | ConvertFrom-Json
}

function ConvertTo-JsonString([string] $Text) {
    $builder = New-Object System.Text.StringBuilder
    [void] $builder.Append('"')
    foreach ($c in $Text.ToCharArray()) {
        $code = [int] $c
        if ($code -eq 34) { [void] $builder.Append('\"') }
        elseif ($code -eq 92) { [void] $builder.Append('\\') }
        elseif ($code -eq 10) { [void] $builder.Append('\n') }
        elseif ($code -eq 13) { [void] $builder.Append('\r') }
        elseif ($code -eq 9) { [void] $builder.Append('\t') }
        elseif ($code -lt 32) { [void] $builder.Append(('\' + 'u{0:x4}' -f $code)) }
        else { [void] $builder.Append($c) }
    }
    [void] $builder.Append('"')
    $builder.ToString()
}

# JSON with two-space indentation, arrays of scalars on one line. Not ConvertTo-Json: Windows
# PowerShell's indents erratically and writes quotes and angle brackets as escapes.
function ConvertTo-JsonText($Value, [int] $Depth = 0) {
    $inner = '  ' * ($Depth + 1)
    $outer = '  ' * $Depth
    if ($null -eq $Value) { return 'null' }
    if ($Value -is [string]) { return ConvertTo-JsonString $Value }
    if ($Value -is [bool]) { if ($Value) { return 'true' } else { return 'false' } }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
        return [Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ($Value -is [System.Management.Automation.PSCustomObject] -or $Value -is [System.Collections.IDictionary]) {
        $names = @(if ($Value -is [System.Collections.IDictionary]) { $Value.Keys } else { $Value.PSObject.Properties | ForEach-Object { $_.Name } })
        if ($names.Count -eq 0) { return '{}' }
        $members = foreach ($name in $names) { $inner + (ConvertTo-JsonString $name) + ': ' + (ConvertTo-JsonText $Value.$name ($Depth + 1)) }
        return "{`n" + ($members -join ",`n") + "`n$outer}"
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = @($Value)
        if ($items.Count -eq 0) { return '[]' }
        $scalars = @($items | Where-Object { $null -eq $_ -or $_ -is [string] -or $_ -is [ValueType] }).Count -eq $items.Count
        if ($scalars) { return '[' + (@($items | ForEach-Object { ConvertTo-JsonText $_ }) -join ', ') + ']' }
        $elements = foreach ($item in $items) { $inner + (ConvertTo-JsonText $item ($Depth + 1)) }
        return "[`n" + ($elements -join ",`n") + "`n$outer]"
    }
    throw "Cannot write a $($Value.GetType().FullName) as JSON."
}

function Write-JsonFile([string] $Path, $Value) { Write-TextFile $Path ((ConvertTo-JsonText $Value) + "`n") }

# The JSON array or object in a command's output (some print notices before it).
function ConvertFrom-JsonOutput([string] $Text, [string] $What) {
    $start = $Text.IndexOfAny([char[]] '[{')
    if ($start -lt 0) { throw "$What printed no JSON: $Text" }
    # Assigned first: Windows PowerShell's ConvertFrom-Json writes an array as one object, and a
    # function's output enumerates it.
    $parsed = $Text.Substring($start) | ConvertFrom-Json
    $parsed
}

# Fills a WSL template (launcher or deny hook), which names the data root once, in single quotes,
# so each ' in the path is written '\'' (SPEC/01 section 11).
function Expand-WslTemplate([string] $Template, [string] $WslDataRoot) {
    $placeholder = '@DATA_ROOT_WSL@'
    $bytes = [System.IO.File]::ReadAllBytes($Template)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { throw "$Template starts with a byte order mark." }
    $text = $Utf8NoBom.GetString($bytes)
    $count = ($text.Length - $text.Replace($placeholder, '').Length) / $placeholder.Length
    if ($count -ne 1) { throw "$Template names the data root placeholder $count times, not once." }
    $text.Replace($placeholder, $WslDataRoot.Replace("'", "'\''"))
}
