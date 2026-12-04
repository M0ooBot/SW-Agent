# Private saved-pair launcher readiness. This consumes the on-disk schema 1, not sw_status.
function Test-SavedPairPublishedReady([System.Collections.IDictionary]$Status, $Bridge, $Cad, [string]$Revision) {
    if ($Status['schema'] -ne 1 -or $Status['bridge']['pid'] -ne $Bridge.pid -or
        [string]([DateTimeOffset]::Parse($Status['bridge']['start']).UtcTicks) -cne $Bridge.ticks) {
        throw 'The published marker is not from the exact private bridge generation.'
    }
    $solidWorks = $Status['solidWorks']
    if ($solidWorks['state'] -cne 'ready' -or $solidWorks['connection'] -cne 'attached') { return $false }
    if ($solidWorks['pid'] -ne $Cad.pid -or $solidWorks['revision'] -cne $Revision) {
        throw 'The published marker names the wrong SolidWorks PID or revision.'
    }
    if ($null -ne $Status['openDocuments'] -and $Status['openDocuments'] -ne 0) {
        throw 'The attached private CAD inventory is nonempty.'
    }
    return $null -ne $Status['openDocuments'] -and $null -eq $Status['activeDocument'] -and
        $solidWorks['health'] -ceq 'ok' -and !$solidWorks['notResponding'] -and
        !$solidWorks['dialog'] -and !$solidWorks['userDialog'] -and !$Status['running'] -and
        !$Status['writeChange'] -and !$Status['pendingConfirmation']
}
