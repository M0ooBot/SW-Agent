# The bridge publishes round-trip timestamps; keep all seven fractional digits in JSON.
function Read-SavedPairPublishedStatus([string]$Path) {
    $json = Get-Content -LiteralPath $Path -Raw
    if ($PSVersionTable.PSVersion -ge [version]'7.5') {
        return ConvertFrom-Json -InputObject $json -AsHashtable -DateKind String
    }
    # Earlier PowerShell versions lack DateKind. The validator also accepts typed timestamps.
    return ConvertFrom-Json -InputObject $json -AsHashtable
}

function Test-SavedPairJsonInteger($Value) {
    return $Value -is [long] -or $Value -is [int]
}

# Private saved-pair launcher readiness. This consumes the on-disk schema 1, not sw_status.
function Test-SavedPairPublishedReady([System.Collections.IDictionary]$Status, $Bridge, $Cad, [string]$Revision) {
    $publishedBridge = $Status['bridge']
    $wrongBridge = 'The published marker is not from the exact private bridge generation.'
    if (!(Test-SavedPairJsonInteger $Status['schema']) -or $Status['schema'] -ne 1 -or
        $publishedBridge -isnot [System.Collections.IDictionary] -or
        !(Test-SavedPairJsonInteger $publishedBridge['pid']) -or $publishedBridge['pid'] -ne $Bridge.pid) {
        throw $wrongBridge
    }
    $start = $publishedBridge['start']
    $started = [DateTimeOffset]::MinValue
    if ($start -is [datetime] -and $start.Kind -ne [DateTimeKind]::Unspecified) {
        $started = [DateTimeOffset]$start
    } elseif ($start -isnot [string] -or
        ![DateTimeOffset]::TryParseExact($start, "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None, [ref]$started)) {
        throw $wrongBridge
    }
    if ([string]$started.UtcTicks -cne $Bridge.ticks) { throw $wrongBridge }
    $solidWorks = $Status['solidWorks']
    if ($solidWorks -isnot [System.Collections.IDictionary] -or
        $solidWorks['state'] -isnot [string] -or $solidWorks['state'] -cne 'ready' -or
        $solidWorks['connection'] -isnot [string] -or $solidWorks['connection'] -cne 'attached') { return $false }
    if (!(Test-SavedPairJsonInteger $solidWorks['pid']) -or $solidWorks['pid'] -ne $Cad.pid -or
        $solidWorks['revision'] -isnot [string] -or $solidWorks['revision'] -cne $Revision) {
        throw 'The published marker names the wrong SolidWorks PID or revision.'
    }
    $openDocuments = $Status['openDocuments']
    if (!(Test-SavedPairJsonInteger $openDocuments)) { return $false }
    if ($openDocuments -ne 0) {
        throw 'The attached private CAD inventory is nonempty.'
    }
    foreach ($key in 'activeDocument','running','writeChange','pendingConfirmation') {
        if (!$Status.Contains($key) -or $null -ne $Status[$key]) { return $false }
    }
    foreach ($key in 'dialog','userDialog') {
        if (!$solidWorks.Contains($key) -or $null -ne $solidWorks[$key]) { return $false }
    }
    return $solidWorks['health'] -is [string] -and $solidWorks['health'] -ceq 'ok' -and
        $solidWorks['notResponding'] -is [bool] -and !$solidWorks['notResponding']
}

# Opt-in disposal verifies retirement of the exact dirty scratch generation without claiming clean closure.
function Test-SavedPairRetirementVerified([System.Collections.IDictionary]$Proof) {
    $retirement = $Proof['scratchRetirement']
    return $Proof['retireVerifiedScratch'] -eq $true -and !$Proof['failure'] -and
        ($Proof['verifiedTurnRetained'] -eq $true -or $Proof['verifiedSplineAssemblyEditRetained'] -eq $true) -and
        $retirement -is [System.Collections.IDictionary] -and $retirement['preflight'] -eq $true -and
        $retirement['cadExited'] -eq $true -and $retirement['diskVerified'] -eq $true -and
        $Proof['teardownErrors'] -is [array] -and $Proof['teardownErrors'].Count -eq 0 -and $Proof['ownedProcessesGone'] -eq $true -and
        $Proof['cadSlotEmptyAfter'] -eq $true -and $Proof['inputAfter'] -ceq $Proof['inputBefore']
}
