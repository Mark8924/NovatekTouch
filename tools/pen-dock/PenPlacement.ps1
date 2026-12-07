# Keep elapsed time and consecutive observations: a stalled log is not evidence.
function Test-PenPlacementDelay($window, [long]$now, [bool]$suspect) {
    if (!$suspect -or $now - $window.Last -gt 6000) { $window.Count = 0 }
    $window.Last = $now
    if (!$suspect) { return $false }
    if ($window.Count -eq 0) { $window.Start = $now }
    $window.Count++
    return $window.Count -ge 2 -and $now - $window.Start -ge 6000
}

# Hall detects the pen even while the transmitter is idle. An idle coil or a
# sub-100% battery alone says nothing about alignment.
function Get-PenPlacement([int]$valid, [int]$hall3, [int]$hall4, [int]$placeError) {
    if (($valid -band 24) -ne 24) { return 'Unknown' }
    if ($hall3 -eq 1 -and $hall4 -eq 1) { return 'Detached' }
    if (($valid -band 64) -eq 0) { return 'Unknown' }
    $onMagnet = $hall3 -eq 0 -and $hall4 -eq 1
    $otherMagnet = $hall3 -eq 1 -and $hall4 -eq 0
    if ($placeError -eq 2 -and ($onMagnet -or $otherMagnet)) { return 'Offset' }
    if ($placeError -eq 0 -and $onMagnet) { return 'Attached' }
    return 'Unknown'
}
