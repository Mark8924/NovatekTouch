$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\..\tools\pen-dock\PenPlacement.ps1"

foreach ($case in @(
    @(127,0,1,0,'Attached'), @(127,0,1,2,'Offset'), @(127,1,0,2,'Offset'),
    @(127,1,1,2,'Detached'), @(127,1,1,0,'Detached'), @(127,1,0,0,'Unknown'),
    @(24,0,1,0,'Unknown'), @(64,0,1,2,'Unknown')
)) {
    $state = Get-PenPlacement $case[0] $case[1] $case[2] $case[3]
    if ($state -ne $case[4]) { throw "Expected $($case[4]), got $state for $case" }
}
$w = @{Count=0; Last=0; Start=0}
foreach ($t in 0,2000,4000) {
    if (Test-PenPlacementDelay $w $t $true) { throw 'Early warning' }
}
if (!(Test-PenPlacementDelay $w 6000 $true)) { throw 'Missed persistent error' }
$null = Test-PenPlacementDelay $w 6100 $false
if (Test-PenPlacementDelay $w 6200 $true) { throw 'Reused cleared error' }

# Exercise the same notification and auto-pair entry point as the sign-in task.
$file = [IO.Path]::GetTempFileName()
try {
    $off = '[PEN] valid=127 iout=0 vout=0 soc=255 hall3=1 hall4=1 ss=0 err=0'
    $idle = '[PEN] valid=127 iout=0 vout=0 soc=98 hall3=0 hall4=1 ss=0 err=0'
    $bad = $idle.Replace('err=0','err=2')
    @($off,$bad,$bad,$bad) | Set-Content -LiteralPath $file
    $watch = "$PSScriptRoot\..\tools\pen-dock\Watch-PenDock.ps1"
    if (@(& $watch -ReplayFile $file).Count) { throw 'Fault produced an immediate notification or pairing attempt' }
    @($off,$idle,$idle,$idle) | Set-Content -LiteralPath $file
    $events = @(& $watch -ReplayFile $file)
    if ($events.Count -ne 2 -or $events[0] -ne 'Pairing trigger: Attached') { throw 'Normal idle attachment lost' }
} finally { Remove-Item -LiteralPath $file }
'Pen placement tests passed.'
