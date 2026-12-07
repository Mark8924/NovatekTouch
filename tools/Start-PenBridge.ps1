param([switch]$ListOnly, [switch]$Watch)
$ErrorActionPreference = 'Stop'
function Find-HidPath([string]$pattern) {
    $devices = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -like $pattern })
    if ($devices.Count -ne 1) { throw "Expected one present device matching $pattern, found $($devices.Count)" }
    $lines = pnputil /enum-devices /instanceid $devices[0].InstanceId /interfaces
    $path = [regex]::Match(($lines -join "`n"), '(?im)\\\\\?\\HID#[^\r\n]*?#\{4d1e55b2-f16f-11cf-88cb-001111000030\}')
    if (!$path.Success) { throw "No HID interface found for $pattern" }
    $path.Value
}
$exe = Join-Path (Split-Path $PSScriptRoot) 'out\M80pPressureBridge.exe'
do {
    try {
        if ($Watch) {
            # A bridge started manually can keep serving the current session.
            $existing = Get-Process M80pPressureBridge -ErrorAction SilentlyContinue |
                Where-Object SessionId -eq (Get-Process -Id $PID).SessionId
            if ($existing) { $existing | Wait-Process -ErrorAction SilentlyContinue; continue }
        }
        $source = Find-HidPath 'HID\*DEV_VID&010022_PID&4D80*COL03\*'
        $sink = Find-HidPath 'HID\NVTK3653&COL06\*'
        if ($ListOnly) { $source; $sink; return }
        & $exe $source $sink
        if (!$Watch) { exit $LASTEXITCODE }
    } catch {
        if (!$Watch) { throw }
    }
    Start-Sleep -Seconds 5
} while ($Watch)
