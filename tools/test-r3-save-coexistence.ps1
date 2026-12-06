param([string]$Helper=(Join-Path $PSScriptRoot 'r3-save-coexistence.ps1'))
$ErrorActionPreference='Stop'
. $Helper

function Assert-Refuses([scriptblock]$Check) {
    try { & $Check } catch { return }
    throw 'The coexistence guard accepted an invalid process set.'
}

# The two actual SP0 isolation aborts are e3savesetf25c4b3e84a94f and
# e3saveset66108146290842 under spec10-r3-native-calibration-86d3b84-visible.
# Reproduced here as offline PID/birth/image inputs, with synthetic session and
# desktop fields. Neither run attested the foreign desktop and neither can pass.
$recorded = @('55568@639320357725361659','76388@639320361880937081')
$private = [pscustomobject]@{Pid=75600;Ticks='639320361000000000';Session=1;
    Desktop='SwAgentStudy-3906e4b1277b4bc0933303636002a1d3';
    Image='C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\SLDWORKS.exe';Version='34.0.0.5070'}

foreach ($generation in $recorded) {
    $external=New-R3ExternalPin '34.0.0' $generation 1
    Assert-Refuses { Assert-R3IdentitySet @($private) @($private,$external) }
    Assert-R3IdentitySet @($external) @($external)
    Assert-R3IdentitySet @($private,$external) @($external,$private)
    Assert-R3IdentitySet @($external) @($external)

    foreach ($overrides in @(
        @{Ticks='639320362000000000'},
        @{Pid=$external.Pid+1},
        @{Session=2},
        @{Desktop=$private.Desktop},
        @{Desktop=$null},
        @{Image=$private.Image;Version=$private.Version},
        @{Image='C:\unapproved-copy\SLDWORKS.exe'},
        @{Version='32.5.0.47'}
    )) {
        $wrong=$external.PSObject.Copy()
        foreach ($entry in $overrides.GetEnumerator()) {$wrong.($entry.Key)=$entry.Value}
        Assert-Refuses { Assert-R3IdentitySet @($external,$private) @($wrong,$private) }
    }
    Assert-Refuses { Assert-R3IdentitySet @($external,$private) @($private) }
    $extra=$external.PSObject.Copy()
    $extra.Pid++
    Assert-Refuses { Assert-R3IdentitySet @($external,$private) @($external,$extra,$private) }
    Assert-Refuses { Assert-R3IdentitySet @($external,$private) @($external,$external) }
    Assert-Refuses { New-R3ExternalPin '32.5.0' $generation 1 }
}
Assert-Refuses { New-R3ExternalPin '34.0.0' '76388' 1 }
Write-Output 'R3 foreign-coexistence snapshots and both historical isolation aborts verified offline.'
