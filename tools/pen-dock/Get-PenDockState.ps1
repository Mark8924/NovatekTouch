param([ValidatePattern('^[0-9A-Fa-f]{12}$')][string]$PenAddress, [ValidateRange(1,120)][int]$TimeoutSeconds = 20)

# Read only new diagnostics so a stopped driver cannot return stale state.
$path = Join-Path $env:PUBLIC 'qcom_audio.log'
$batteryTool = Join-Path $PSScriptRoot 'ReadPenBattery.exe'
$batteryRead = $null
$result = [ordered]@{ Dock = 'Unknown'; Charge = 'Unknown'; BatteryPercent = $null }
. "$PSScriptRoot\PenPlacement.ps1"
$placement = @{Count=0; Last=0; Start=0}
$bleLevel = $null
$stream = [IO.File]::Open($path, 'Open', 'Read', 'ReadWrite')
try {
    $stream.Position = $stream.Length
    $reader = [IO.StreamReader]::new($stream)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $previous = 'Unknown'
    $count = 0
    $poweredSamples = 0
    $pending = ''
    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $lines = ($pending + $reader.ReadToEnd()) -split "`n"
        $pending = $lines[-1]
        for ($i = 0; $i -lt $lines.Count - 1; $i++) {
            if ($lines[$i] -notmatch '^\[PEN\] valid=(\d+) iout=(\d+) vout=(\d+) soc=(\d+) hall3=(\d+) hall4=(\d+) ss=(\d+) err=(\d+)\s*$') { continue }
            $dock = 'Unknown'
            if (([int]$Matches[1] -band 24) -eq 24) {
                switch ("$($Matches[5])/$($Matches[6])") {
                    '0/1' { $dock = 'Attached' }
                    '1/1' { $dock = 'Detached' }
                }
            }
            if ($dock -eq $previous) { $count++ } else { $count = 1 }
            $previous = $dock
            $valid = [int]$Matches[1]
            if (Test-PenOffset $valid $Matches[5] $Matches[6] $Matches[8]) {
                $result.Dock = 'Unknown'; $result.Charge = 'Unknown'; $result.BatteryPercent = $null
                if (Test-PenPlacementDelay $placement $clock.ElapsedMilliseconds $true) {
                    $result.Dock = 'Offset'; $result.Charge = 'CheckPlacement'
                }
                continue
            }
            $coilOff = ($valid -band 3) -eq 3 -and [long]$Matches[2] -eq 0 -and [long]$Matches[3] -eq 0
            $soc = [long]$Matches[4]
            $powerValid = ($valid -band 95) -eq 95 -and $dock -eq 'Attached' -and [long]$Matches[8] -eq 0
            if ($powerValid -and $soc -lt 100 -and [long]$Matches[2] -gt 0 -and [long]$Matches[3] -gt 0) {
                $poweredSamples++
            } else { $poweredSamples = 0 }
            $result.Dock = 'Unknown'
            $result.Charge = 'Unknown'
            $result.BatteryPercent = $null
            if ($dock -ne 'Attached') { $placement.Count = 0; $bleLevel = $null }
            if ($dock -eq 'Unknown' -or $count -lt 3) { continue }
            $result.Dock = $dock
            if ($dock -eq 'Detached') { $result.Charge = 'NotCharging'; continue }
            if (($valid -band 68) -eq 68 -and [long]$Matches[8] -eq 0 -and $soc -le 100) {
                $result.BatteryPercent = $soc
                if ($result.BatteryPercent -eq 100) { $result.Charge = 'Full' }
                elseif ($poweredSamples -ge 2) { $result.Charge = 'Charging' }
            }
            else {
                # The transmitter can stop reporting SOC while a full pen stays docked.
                if ($PenAddress -and !$batteryRead -and (Test-Path -LiteralPath $batteryTool)) {
                    $info = [Diagnostics.ProcessStartInfo]::new($batteryTool, $PenAddress)
                    $info.UseShellExecute = $false
                    $info.CreateNoWindow = $true
                    $info.RedirectStandardOutput = $true
                    $batteryRead = [Diagnostics.Process]::Start($info)
                }
                if ($batteryRead -and $batteryRead.HasExited -and $batteryRead.ExitCode -eq 0) {
                    $output = $batteryRead.StandardOutput.ReadToEnd()
                    if ($output -match 'live level=(\d+)%' -and [int]$Matches[1] -le 100) {
                        $bleLevel = [int]$Matches[1]
                    }
                }
                $result.BatteryPercent = $bleLevel
                if ($bleLevel -eq 100) { $result.Charge = 'Full' }
            }
            $suspect = $coilOff -and $null -ne $result.BatteryPercent -and $result.BatteryPercent -lt 100
            if (Test-PenPlacementDelay $placement $clock.ElapsedMilliseconds $suspect) { $result.Charge = 'CheckPlacement' }
        }
        if ($result.Charge -ne 'Unknown') { break }
        Start-Sleep -Milliseconds 200
    }
} finally {
    if ($batteryRead) {
        try { if (!$batteryRead.HasExited) { $batteryRead.Kill() } } finally { $batteryRead.Dispose() }
    }
    $stream.Dispose()
}
[pscustomobject]$result
