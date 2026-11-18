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
       that reads the skills folder ever sees a half-extracted package.

    Safe to re-run: an already extracted package is left alone unless -Force is given.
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
    Rebuild and replace an already extracted package.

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

$repoRoot = Split-Path -Parent $PSScriptRoot
$pin = (Get-Content -LiteralPath (Join-Path $repoRoot 'knowledge.pin') -Raw).Trim()
if ($pin -cnotmatch '^[0-9a-f]{40}$') {
    throw "knowledge.pin must hold one 40-hex-digit commit id (got '$pin')."
}
# The package version and folder name; the bridge derives the same name from the pin.
$version = '0.0.0+' + $pin.Substring(0, 7)
$dest = Join-Path $SkillsDir $version

if ((Test-Path -LiteralPath (Join-Path $dest 'package.json')) -and -not $Force) {
    Write-Host "Knowledge package $version is already at $dest."
    return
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
$stagingRoot = $SkillsDir.TrimEnd('\', '/') + '.staging'
$runId = [guid]::NewGuid().ToString('N')
$staging = Join-Path $stagingRoot "$version-$runId"
$replaced = Join-Path $stagingRoot "$version-$runId-replaced"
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
        # -Force: move the old package out of the skills folder first, delete it afterwards.
        Move-Item -LiteralPath $dest -Destination $replaced
    }
    Move-Item -LiteralPath $staging -Destination $dest
    Write-Host "Knowledge package $version extracted to $dest"
} finally {
    foreach ($leftover in @($staging, $replaced, $temp)) {
        if (Test-Path -LiteralPath $leftover) { Remove-Item -LiteralPath $leftover -Recurse -Force }
    }
    if ((Test-Path -LiteralPath $stagingRoot) -and -not (Get-ChildItem -LiteralPath $stagingRoot -Force)) {
        Remove-Item -LiteralPath $stagingRoot -Force
    }
}
