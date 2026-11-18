<#
.SYNOPSIS
    Builds the SW-Macro-Database knowledge package pinned in knowledge.pin and extracts it
    (SPEC/01 section 9).

.DESCRIPTION
    1. Reads the pinned commit from knowledge.pin (one line, 40 hex digits).
    2. Clones SW-Macro-Database from GitHub into -Clone if it is not there yet, otherwise fetches;
       fails if the pinned commit is not on GitHub.
    3. Exports that commit with
           git -c core.autocrlf=false -c core.eol=lf archive <sha>
       into a clean temporary folder. Plain 'git archive' applies the working-tree CRLF
       conversion of a clone with core.autocrlf=true, which would change the package's bytes.
    4. Runs that commit's tools/build_package.py --version 0.0.0+<sha7> --out <tmp>.
    5. Extracts the zip into a staging folder beside the skills folder (<SkillsDir>.staging\, on
       the same volume) and moves it to <SkillsDir>\0.0.0+<sha7>\ only when complete, so nothing
       that reads the skills folder ever sees a half-extracted package. Every move is a single
       directory rename ([System.IO.Directory]::Move), which either happens whole or fails
       cleanly. When -Force replaces a package, the old one is renamed aside first, put back if
       the new one cannot be renamed in (or the run stops between the two renames), and deleted
       only once the new one is in place.

    Safe to re-run: an extracted package whose package.json names the pinned version is left
    alone. Without -Force the script never replaces or deletes anything it did not create in the
    same run: a folder for the pinned version that holds something else is refused, with a
    message to re-run with -Force.
    The package folder is never written after extraction; the bridge builds its search index
    in <data root>\index\ (SPEC/01 section 9).

.PARAMETER Clone
    The dedicated clone this script keeps (the dev install uses <data root>\cache\SW-Macro-Database).

.PARAMETER SkillsDir
    Where packages are extracted (the dev install uses <data root>\skills).

.PARAMETER Python
    The Python command, as the executable followed by its arguments. Default: py -3.12 (SPEC/01 section 9
    names Windows Python 3.12, the version SW-Macro-Database's CI uses).

.PARAMETER Force
    Rebuild and replace whatever is in the pinned version's folder.

.EXAMPLE
    tools\build-knowledge-package.ps1 -Clone "$env:LOCALAPPDATA\SwAgentData\cache\SW-Macro-Database" -SkillsDir "$env:LOCALAPPDATA\SwAgentData\skills"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $Clone,
    [Parameter(Mandatory = $true)] [string] $SkillsDir,
    [string[]] $Python = @('py', '-3.12'),
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoUrl = 'https://github.com/MoZ200701/SW-Macro-Database.git'

function Invoke-Native {
    param([Parameter(Mandatory = $true)] [string] $Exe, [string[]] $Arguments = @())
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "'$Exe $($Arguments -join ' ')' failed with exit code $LASTEXITCODE."
    }
}

# .NET resolves relative paths against the process directory, not PowerShell's location.
$Clone = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Clone)
$SkillsDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SkillsDir).TrimEnd('\', '/')

$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = (Get-Content -LiteralPath (Join-Path $repoRoot 'knowledge.pin') -Raw).Trim()
if ($pin -cnotmatch '^[0-9a-f]{40}$') {
    throw "knowledge.pin must hold one 40-hex-digit commit id (got '$pin')."
}
# The package version and folder name; the bridge derives the same name from the pin.
$version = '0.0.0+' + $pin.Substring(0, 7)
$dest = Join-Path $SkillsDir $version

# Leftovers of other runs in the staging folder (this run has created nothing yet). They are not
# touched: a "-replaced" folder may be the only copy of a previous package.
$stagingRoot = $SkillsDir + '.staging'
if (Test-Path -LiteralPath $stagingRoot) {
    $foreign = @(Get-ChildItem -LiteralPath $stagingRoot -Force | ForEach-Object Name)
    if ($foreign.Count -gt 0) {
        Write-Warning "$stagingRoot holds entries from other runs, left alone: $($foreign -join ', '). An interrupted run may have left them; a '-replaced' folder holds a previous package. Delete them by hand once checked."
    }
}

# What the pinned version's folder holds now: the package (done unless -Force), nothing, or
# something else, which only -Force replaces.
if (Test-Path -LiteralPath $dest) {
    $installedManifest = Join-Path $dest 'package.json'
    $problem = $null
    if (-not (Test-Path -LiteralPath $installedManifest -PathType Leaf)) {
        $problem = "$dest exists but has no package.json"
    } else {
        try {
            $manifest = Get-Content -LiteralPath $installedManifest -Raw -Encoding UTF8 | ConvertFrom-Json
            $versionProperty = $manifest.PSObject.Properties['version']
            if ($null -eq $versionProperty) {
                $problem = "$installedManifest names no version"
            } elseif (-not ([string]$versionProperty.Value -ceq $version)) {
                $problem = "$dest holds package '$($versionProperty.Value)' (its package.json), not $version"
            }
        } catch {
            $problem = "$installedManifest cannot be read ($($_.Exception.Message))"
        }
    }
    if ($null -eq $problem -and -not $Force) {
        Write-Host "Knowledge package $version is already at $dest."
        return
    }
    if ($null -ne $problem -and -not $Force) {
        throw "$problem. Re-run with -Force to replace it with package $version."
    }
}

if (-not (Test-Path -LiteralPath (Join-Path $Clone '.git'))) {
    Write-Host "Cloning $RepoUrl into $Clone"
    Invoke-Native git @('clone', '--quiet', '--no-checkout', $RepoUrl, $Clone)
} else {
    Invoke-Native git @('-C', $Clone, 'fetch', '--quiet', 'origin')
}
# Windows PowerShell turns a native command's stderr into errors under 'Stop'; this probe's
# failure is an answer, not an error.
$ErrorActionPreference = 'Continue'
& git -C $Clone cat-file -e "$pin^{commit}" 2>$null
$found = $LASTEXITCODE -eq 0
$ErrorActionPreference = 'Stop'
if (-not $found) {
    throw "Commit $pin (knowledge.pin) is not in $RepoUrl."
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('swagent-knowledge-' + [guid]::NewGuid().ToString('N'))
$runId = [guid]::NewGuid().ToString('N')
$staging = Join-Path $stagingRoot "$version-$runId"
# Holds the old package between the two renames of a replace; unique to this run, so if it exists
# this run moved it there.
$replaced = Join-Path $stagingRoot "$version-$runId-replaced"

function Remove-Leftover {
    param([Parameter(Mandatory = $true)] [string] $Path, [switch] $OnlyIfEmpty)
    try {
        if (-not (Test-Path -LiteralPath $Path)) { return }
        if ($OnlyIfEmpty -and (Get-ChildItem -LiteralPath $Path -Force)) { return }
        Remove-Item -LiteralPath $Path -Recurse -Force
    } catch {
        Write-Warning "Could not remove $Path; delete it by hand. ($($_.Exception.Message))"
    }
}

try {
    $src = Join-Path $temp 'src'
    $out = Join-Path $temp 'out'
    New-Item -ItemType Directory -Path $src, $out | Out-Null

    $archive = Join-Path $temp 'src.zip'
    Invoke-Native git @('-C', $Clone, '-c', 'core.autocrlf=false', '-c', 'core.eol=lf', 'archive', '--format=zip', '-o', $archive, $pin)
    Expand-Archive -LiteralPath $archive -DestinationPath $src

    $pyExe = $Python[0]
    $pyArgs = @($Python | Select-Object -Skip 1)
    Write-Host "Building package $version with: $($Python -join ' ') ($(& $pyExe @pyArgs --version))"
    Invoke-Native $pyExe ($pyArgs + @((Join-Path $src 'tools\build_package.py'), '--version', $version, '--out', $out))

    $zip = Join-Path $out "swfm-skills-$version.zip"
    if (-not (Test-Path -LiteralPath $zip)) {
        throw "build_package.py did not produce $zip."
    }

    New-Item -ItemType Directory -Path $SkillsDir, $stagingRoot -Force | Out-Null
    Expand-Archive -LiteralPath $zip -DestinationPath $staging

    if (Test-Path -LiteralPath $dest) {
        if (-not $Force) {
            throw "$dest appeared while the package was being built; re-run with -Force to replace it."
        }
        # Directory renames: each happens whole or fails with nothing moved (Move-Item would fall
        # back to moving files one by one).
        [System.IO.Directory]::Move($dest, $replaced)
    }
    [System.IO.Directory]::Move($staging, $dest)
    Write-Host "Knowledge package $version extracted to $dest"
} finally {
    # Each step on its own, so one that fails does not skip the rest.
    # 1. No package in place but the old one aside (the new one could not be renamed in, or the
    #    run stopped between the renames): put the old one back.
    try {
        if ((Test-Path -LiteralPath $replaced) -and -not (Test-Path -LiteralPath $dest)) {
            [System.IO.Directory]::Move($replaced, $dest)
            Write-Warning "The new package was not installed; the previous one is back at $dest."
        }
    } catch {
        Write-Warning "The previous package could not be put back: it is at $replaced; move it to $dest. ($($_.Exception.Message))"
    }
    # 2. The old package is deleted only while a package is in place; otherwise it is all there is.
    if ((Test-Path -LiteralPath $replaced) -and (Test-Path -LiteralPath (Join-Path $dest 'package.json'))) {
        Remove-Leftover $replaced
    }
    Remove-Leftover $staging
    Remove-Leftover $temp
    Remove-Leftover $stagingRoot -OnlyIfEmpty
}
