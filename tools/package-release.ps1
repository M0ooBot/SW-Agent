#requires -Version 5.1
<#
.SYNOPSIS
Build the unsigned Windows x64 SW-Agent release candidate locally.
.DESCRIPTION
Requires .NET 10 SDK, MSVC Native AOT tooling, and the SolidWorks 2024 interop.
Provide a cached knowledge ZIP to package without accessing the knowledge feed.
The output directory must be empty and is never published by this script.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')] [string] $Version,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string] $ReleaseNotes,
    [string] $KnowledgeZip,
    [switch] $EnableQualifiedDevMigration
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'lib\process.ps1')
$dotnet = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$notes = (Resolve-Path -LiteralPath $ReleaseNotes).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ((Test-Path -LiteralPath $output) -and @(Get-ChildItem -LiteralPath $output -Force).Count -ne 0) {
    throw "Release output must be empty: $output"
}
$pin = (Get-Content -LiteralPath (Join-Path $repo 'knowledge.pin') -Raw).Trim()
if ($pin -cnotmatch '^(v(?<version>[0-9A-Za-z.+-]+)) sha256:(?<digest>[0-9a-f]{64})$') { throw "Invalid knowledge.pin: $pin" }
$knowledgeVersion = $Matches.version
$knowledgeDigest = $Matches.digest
$work = Join-Path ([IO.Path]::GetTempPath()) ('sw-agent-package-' + [guid]::NewGuid().ToString('N'))
$work = [IO.Path]::GetFullPath($work)
$publish = Join-Path $work 'app'
$assets = Join-Path $publish 'release-assets'
$worker = Join-Path $publish 'worker'

function Invoke-PackCommand([string] $Exe, [string[]] $Arguments) {
    $result = Invoke-Process -FilePath $Exe -Arguments $Arguments -WorkingDirectory $repo
    if ($result.StdOut) { Write-Host $result.StdOut.TrimEnd() }
    if ($result.StdErr) { Write-Host $result.StdErr.TrimEnd() }
    if ($result.ExitCode -ne 0) { throw "$Exe $($Arguments -join ' ') failed with exit $($result.ExitCode)." }
}

function Publish-Project([string] $Name, [string] $Destination, [string[]] $Extra = @()) {
    $project = Join-Path $repo "src\SwAgent.$Name\SwAgent.$Name.csproj"
    Invoke-PackCommand $dotnet (@('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        "-p:SwAgentReleaseVersion=$Version", '--artifacts-path', (Join-Path $work 'build'), '-p:SwInteropAllowOtherMajor=false', '-o', $Destination, '--nologo') + $Extra)
}

try {
    New-Item -ItemType Directory -Path $work, $output -Force | Out-Null
    if (-not $KnowledgeZip) {
        $KnowledgeZip = Join-Path $work "sw-macro-database-$knowledgeVersion.zip"
        $uri = "https://github.com/M0ooBot/SW-Macro-Database/releases/download/v$knowledgeVersion/sw-macro-database-$knowledgeVersion.zip"
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $KnowledgeZip
    }
    $KnowledgeZip = (Resolve-Path -LiteralPath $KnowledgeZip).Path
    if ((Get-FileHash -LiteralPath $KnowledgeZip -Algorithm SHA256).Hash -ine $knowledgeDigest) {
        throw "The knowledge ZIP does not match knowledge.pin: $KnowledgeZip"
    }

    Publish-Project 'Bridge' $publish
    Publish-Project 'Host' $worker
    Publish-Project 'Shim' (Join-Path $work 'shim')
    Publish-Project 'Monitor' (Join-Path $work 'monitor') @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
    $kitProject = Join-Path $repo 'src\SwAgent.Kit\SwAgent.Kit.csproj'
    # A separate build into the same controlled artifacts directory explicitly emits the Kit ref assembly.
    $kitArguments = @('-p:Configuration=Release', '-p:SwInteropAllowOtherMajor=false',
        "-p:SwAgentReleaseVersion=$Version", "-p:ArtifactsPath=$(Join-Path $work 'build')")
    Invoke-PackCommand $dotnet (@('build', $kitProject, '--nologo') + $kitArguments)
    $refResult = Invoke-Process -FilePath $dotnet -WorkingDirectory $repo -Arguments (
        @('msbuild', $kitProject, '-getProperty:TargetRefPath', '-nologo') + $kitArguments)
    $versionResult = Invoke-Process -FilePath $dotnet -WorkingDirectory $repo -Arguments (
        @('msbuild', $kitProject, '-getProperty:SwAgentKitVersion', '-nologo') + $kitArguments)
    $refAssembly = $refResult.StdOut.Trim()
    if ($refResult.ExitCode -ne 0 -or $versionResult.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $refAssembly -PathType Leaf)) {
        throw "Could not identify the controlled Kit reference build: $refAssembly"
    }
    $extensionsProject = Join-Path $repo 'src\SwAgent.Extensions\SwAgent.Extensions.csproj'
    Invoke-PackCommand $dotnet (@('build', $extensionsProject, '--nologo') + $kitArguments)
    $extensionsRefResult = Invoke-Process -FilePath $dotnet -WorkingDirectory $repo -Arguments (
        @('msbuild', $extensionsProject, '-getProperty:TargetRefPath', '-nologo') + $kitArguments)
    $extensionsRef = $extensionsRefResult.StdOut.Trim()
    if ($extensionsRefResult.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $extensionsRef -PathType Leaf)) {
        throw "Could not identify the controlled extension API reference build: $extensionsRef"
    }
    $extensionsTargetResult = Invoke-Process -FilePath $dotnet -WorkingDirectory $repo -Arguments (
        @('msbuild', $extensionsProject, '-getProperty:TargetPath', '-nologo') + $kitArguments)
    $extensionsDocs = [IO.Path]::ChangeExtension($extensionsTargetResult.StdOut.Trim(), '.xml')
    if ($extensionsTargetResult.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $extensionsDocs -PathType Leaf)) {
        throw "Could not identify the controlled extension API XML documentation: $extensionsDocs"
    }
    $packagingProject = Join-Path $repo 'src\SwAgent.Extensions.Packaging\SwAgent.Extensions.Packaging.csproj'
    $packaging = Join-Path $work 'extension-packaging'
    Invoke-PackCommand $dotnet (@('publish', $packagingProject, '--no-self-contained', '-o', $packaging, '--nologo') + $kitArguments)
    foreach ($required in @('SwAgent.Extensions.Packaging.dll', 'SwAgent.Extensions.Packaging.deps.json',
            'SwAgent.Extensions.Packaging.xml', 'SwAgent.Core.dll', 'SwAgent.Core.xml', 'JsonSchema.Net.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $packaging $required) -PathType Leaf)) {
            throw "Missing portable packaging library input: $required"
        }
    }
    $packagingFiles = @(Get-ChildItem -LiteralPath $packaging -Recurse -File |
        Where-Object { $_.Extension -ne '.pdb' } | Sort-Object FullName)
    if ($packagingFiles.Name -match '^(SolidWorks\.Interop\.|SwAgent\.(Bridge|Win32|Host|Kit)\.)') {
        throw 'The portable packaging library has a Windows bridge or worker dependency.'
    }
    $wrapper = Join-Path $worker 'ScriptWrapper.cs.template'
    $windowsPowerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    Invoke-PackCommand $windowsPowerShell @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
        (Join-Path $PSScriptRoot 'lib\verify-release-inputs.ps1'), '-Worker', $worker, '-Reference', $refAssembly,
        '-KitVersion', $versionResult.StdOut.Trim(), '-Wrapper', $wrapper)

    New-Item -ItemType Directory -Path $assets -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $worker 'SwAgent.Kit.xml') -Destination $publish
    Copy-Item -LiteralPath (Join-Path $work 'shim\SwAgent.Shim.exe'), (Join-Path $work 'monitor\SwAgent.Monitor.exe') -Destination $assets
    Copy-Item -LiteralPath $KnowledgeZip -Destination (Join-Path $assets 'knowledge.zip')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'lib\release-lifecycle.ps1'), (Join-Path $PSScriptRoot 'lib\start-release.ps1') -Destination $assets
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'lib\task.ps1'), (Join-Path $PSScriptRoot 'lib\bridge-task.xml') -Destination (Join-Path $publish 'agent-setup\lib')
    if ($EnableQualifiedDevMigration) { New-Item -ItemType File -Path (Join-Path $assets 'migration-enabled') | Out-Null }
    foreach ($interop in @(Get-ChildItem -LiteralPath $publish -Recurse -File -Filter 'SolidWorks.Interop.*.dll')) {
        Remove-Item -LiteralPath $interop.FullName
    }
    $appFiles = @(Get-ChildItem -LiteralPath $publish -Recurse -File |
        ForEach-Object { $_.FullName.Substring($publish.Length + 1).Replace('\', '/') } |
        Where-Object { $_ -notlike '*.pdb' -and $_ -notmatch '(^|/)createdump\.exe$' } | Sort-Object)
    foreach ($required in @('SwAgent.Bridge.exe', 'worker/SwAgent.Host.exe', 'SwAgent.Kit.xml', 'release-assets/SwAgent.Shim.exe',
            'release-assets/SwAgent.Monitor.exe', 'release-assets/knowledge.zip', 'release-assets/release-lifecycle.ps1',
            'release-assets/start-release.ps1', 'updates/apply-release.ps1',
            'agent-setup/agent-setup.ps1', 'agent-setup/lib/bridge-task.xml', 'notifications/show-toast.ps1')) {
        if ($required -notin $appFiles) { throw "Missing package input: $required" }
    }

    $toolDir = Join-Path $work 'tools'
    Invoke-PackCommand $dotnet @('tool', 'install', 'vpk', '--version', '1.2.161', '--tool-path', $toolDir)
    Invoke-PackCommand (Join-Path $toolDir 'vpk.exe') @('pack', '--packId', 'SwAgentRelease', '--packTitle', 'SW-Agent',
        '--packVersion', $Version, '--packDir', $publish, '--mainExe', 'SwAgent.Bridge.exe', '--runtime', 'win-x64',
        '--channel', 'win', '--delta', 'None', '--shortcuts', 'None', '--noPortable', '--outputDir', $output, '--releaseNotes', $notes,
        '--icon', (Join-Path $repo 'src\SwAgent.Bridge\Tray\SwAgent.ico'))
    if (-not (Test-Path -LiteralPath (Join-Path $output 'releases.win.json'))) { throw 'Missing win channel feed metadata.' }
    $full = @(Get-ChildItem -LiteralPath $output -File -Filter '*-full.nupkg')
    if ($full.Count -ne 1) { throw 'Expected exactly one full release package.' }
    $metadata = (Get-Content -LiteralPath (Join-Path $output 'releases.win.json') -Raw | ConvertFrom-Json).Assets
    if (@($metadata).Count -ne 1 -or $metadata.FileName -cne $full[0].Name -or $metadata.Version -cne $Version -or
        $metadata.Size -ne $full[0].Length -or $metadata.SHA256 -ine (Get-FileHash -LiteralPath $full[0].FullName).Hash) {
        throw 'The stable feed manifest does not match the generated full package.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($full[0].FullName)
    try {
        $entries = @($zip.Entries | Where-Object { $_.Name } | ForEach-Object { $_.FullName.Replace('\', '/') } | Sort-Object)
        if ($entries -match '(^|/)SolidWorks\.Interop\..*\.dll$') { throw 'SolidWorks interop leaked into the release package.' }
        foreach ($file in $appFiles) {
            if ("lib/app/$file" -cnotin $entries) {
                throw "Missing release package input: $file"
            }
        }
        $hash = [Security.Cryptography.SHA256]::Create()
        try {
            foreach ($payload in @{
                'release-assets/knowledge.zip' = $knowledgeDigest
                'worker/ScriptWrapper.cs.template' = (Get-FileHash -LiteralPath $wrapper).Hash
            }.GetEnumerator()) {
                $stream = $zip.GetEntry("lib/app/$($payload.Key)").Open()
                try { $packaged = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
                finally { $stream.Dispose() }
                if ($packaged -ine $payload.Value) { throw "Packaged bytes differ from required release input: $($payload.Key)" }
            }
        }
        finally { $hash.Dispose() }
    }
    finally { $zip.Dispose() }
    if (@(Get-ChildItem -LiteralPath $output -File -Filter '*-Portable.zip').Count) { throw 'Unexpected portable bundle.' }

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    [IO.File]::WriteAllLines((Join-Path $output 'package-files.txt'), [string[]] $entries, $utf8)
    Copy-Item -LiteralPath $refAssembly -Destination (Join-Path $output "SwAgent.Kit.dll")
    Copy-Item -LiteralPath $extensionsRef -Destination (Join-Path $output "SwAgent.Extensions.dll")
    Copy-Item -LiteralPath $extensionsDocs -Destination $output
    Copy-Item -LiteralPath (Join-Path $worker 'SwAgent.Kit.xml') -Destination $output
    Copy-Item -LiteralPath $wrapper -Destination $output
    Copy-Item -LiteralPath $notes -Destination (Join-Path $output 'release-notes.md')
    $packageSdk = [IO.Compression.ZipFile]::Open(
        (Join-Path $output 'SwAgent.Extensions.Packaging.zip'), [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $packagingFiles) {
            $name = $file.FullName.Substring($packaging.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($packageSdk, $file.FullName, $name)
        }
    }
    finally { $packageSdk.Dispose() }
    $checksums = @(Get-ChildItem -LiteralPath $output -File | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
    })
    [IO.File]::WriteAllLines((Join-Path $output 'SHA256SUMS.txt'), [string[]] $checksums, $utf8)
    Write-Host "Release candidate written to $output."
}
finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if ($work.StartsWith($tempRoot + 'sw-agent-package-', [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $work)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
