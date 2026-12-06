$ErrorActionPreference = 'Stop'
function Find-CollectionPath($pattern, $interfaceGuid) {
    $devices = @(Get-PnpDevice -PresentOnly | Where-Object InstanceId -like $pattern)
    if ($devices.Count -ne 1) { throw 'Waiting for the paired pen or touchscreen' }
    $interfaces = pnputil /enum-devices /instanceid $devices[0].InstanceId /interfaces
    $path = [regex]::Match(($interfaces -join "`n"), '(?im)\\\\\?\\HID#[^\r\n]*?#\{' + $interfaceGuid + '\}')
    if (!$path.Success) { throw 'Waiting for the HID interface' }
    $path.Value
}
while ($true) {
    try {
        $source = Find-CollectionPath 'HID\*DEV_VID&010022_PID&4D80*&Col02\*' '884b96c3-56ef-11d1-bc8c-00a0c91405dd'
        $sink = Find-CollectionPath 'HID\NVTK3653&Col03\*' '4d1e55b2-f16f-11cf-88cb-001111000030'
        & "$PSScriptRoot\M80pPenButtons.exe" $source $sink
    } catch {
        # Interfaces may not have appeared yet at sign-in.
    }
    Start-Sleep -Seconds 5
}
