# Keep elapsed time and consecutive observations: a stalled log is not evidence.
function Test-PenPlacementDelay($window, [long]$now, [bool]$suspect) {
    if (!$suspect -or $now - $window.Last -gt 6000) { $window.Count = 0 }
    $window.Last = $now
    if (!$suspect) { return $false }
    if ($window.Count -eq 0) { $window.Start = $now }
    $window.Count++
    return $window.Count -ge 2 -and $now - $window.Start -ge 6000
}

# The offset pen can energize the transmitter while the firmware reports a placement error.
function Test-PenOffset($valid, $hall3, $hall4, $placeError) {
    return ($valid -band 88) -eq 88 -and $hall3 -eq 1 -and $hall4 -eq 0 -and $placeError -eq 2
}
