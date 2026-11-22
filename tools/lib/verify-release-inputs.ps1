# Runs under Windows PowerShell in a child process, which releases the reflection-only file handles.
param(
    [Parameter(Mandatory)] [string] $Worker,
    [Parameter(Mandatory)] [string] $Reference,
    [Parameter(Mandatory)] [string] $KitVersion,
    [Parameter(Mandatory)] [string] $Wrapper
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$runtimeKit = Join-Path $Worker 'SwAgent.Kit.dll'
$workerAssembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom((Join-Path $Worker 'SwAgent.Host.dll'))
$kitRef = [Reflection.AssemblyName]::GetAssemblyName($Reference)
$kitRuntime = [Reflection.AssemblyName]::GetAssemblyName($runtimeKit)
$expected = [Version]::new(([Version]$KitVersion).Major, ([Version]$KitVersion).Minor, ([Version]$KitVersion).Build, 0)
if ($kitRuntime.Name -cne 'SwAgent.Kit' -or $kitRuntime.Version -ne $expected -or $kitRuntime.FullName -cne $kitRef.FullName) {
    throw "Kit identities must match the configured $expected version: runtime '$kitRuntime', reference '$kitRef'"
}
$workerKit = $workerAssembly.GetReferencedAssemblies() | Where-Object Name -ceq 'SwAgent.Kit'
if ($workerKit.FullName -cne $kitRuntime.FullName) { throw "Worker expects a different Kit identity: $workerKit" }

$piaReferences = @($workerAssembly.GetReferencedAssemblies() | Where-Object Name -like 'SolidWorks.Interop.*')
$expectedNames = @('SolidWorks.Interop.sldworks', 'SolidWorks.Interop.swconst', 'SolidWorks.Interop.swcommands')
if (@(Compare-Object -ReferenceObject $expectedNames -DifferenceObject @($piaReferences.Name) -CaseSensitive).Count) {
    throw "Worker PIA references changed. Review the installed resolver for: $($piaReferences.Name -join ', ')"
}
foreach ($pia in $piaReferences) {
    $source = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $Worker ($pia.Name + '.dll')))
    if ($pia.FullName -cne $source.FullName -or $source.Version.Major -ne 32) {
        throw "Worker does not reference the controlled SolidWorks 2024 PIA: $pia"
    }
}
$embedded = $workerAssembly.GetManifestResourceStream('SwAgent.ScriptWrapper.cs')
if ($null -eq $embedded) { throw 'The worker is missing its embedded script wrapper.' }
$hash = [Security.Cryptography.SHA256]::Create()
try {
    $embeddedHash = [BitConverter]::ToString($hash.ComputeHash($embedded))
    $wrapperHash = [BitConverter]::ToString($hash.ComputeHash([IO.File]::ReadAllBytes($Wrapper)))
}
finally { $hash.Dispose(); $embedded.Dispose() }
if ($embeddedHash -cne $wrapperHash) {
    throw 'The exported script wrapper differs from the worker resource.'
}
