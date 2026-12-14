$ErrorActionPreference = 'Stop'
$flat = (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'M80pPenButtons.cs')) -and
        -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'pen-buttons\M80pPenButtons.cs'))
$out = if ($flat) { $PSScriptRoot } else { Join-Path (Split-Path $PSScriptRoot) 'out' }
New-Item -ItemType Directory -Force $out | Out-Null

$fw = "$env:windir\Microsoft.NET\FrameworkArm64\v4.0.30319"
if (!(Test-Path -LiteralPath "$fw\csc.exe")) { $fw = "$env:windir\Microsoft.NET\Framework64\v4.0.30319" }
$meta = "$env:windir\System32\WinMetadata"
$manifest = Join-Path $PSScriptRoot 'arm64-preferred.manifest'
$manifestArg = @()
if (Test-Path -LiteralPath $manifest) {
    $manifestArg = @("/win32manifest:$manifest")
}

function Resolve-PenSource([string]$RelNested, [string]$FlatName) {
    $nested = Join-Path $PSScriptRoot $RelNested
    if (Test-Path -LiteralPath $nested) { return $nested }
    $flatPath = Join-Path $PSScriptRoot $FlatName
    if (Test-Path -LiteralPath $flatPath) { return $flatPath }
    throw "Required pen tool source not found: $RelNested or $FlatName"
}

$srcPressure = Resolve-PenSource 'M80pPressureBridge.cs' 'M80pPressureBridge.cs'
$srcButtons  = Resolve-PenSource 'pen-buttons\M80pPenButtons.cs' 'M80pPenButtons.cs'
$srcDock     = Resolve-PenSource 'pen-dock\M80pPenDock.cs' 'M80pPenDock.cs'
$srcFind     = Resolve-PenSource 'FindFocusPen.cs' 'FindFocusPen.cs'
$srcBattery  = Resolve-PenSource 'pen-dock\ReadPenBattery.cs' 'ReadPenBattery.cs'

& "$fw\csc.exe" /nologo /platform:anycpu @manifestArg /target:winexe "/out:$out\M80pPressureBridge.exe" "$srcPressure"
if ($LASTEXITCODE) { throw 'Pressure bridge build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu @manifestArg /target:winexe /reference:System.Windows.Forms.dll "/out:$out\M80pPenButtons.exe" "$srcButtons"
if ($LASTEXITCODE) { throw 'Pen button bridge build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu @manifestArg /target:winexe /codepage:65001 "/out:$out\M80pPenDock.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Data.winmd" "/r:$meta\Windows.UI.winmd" "/r:$meta\Windows.Devices.winmd" "/r:$meta\Windows.Storage.winmd" "$srcDock"
if ($LASTEXITCODE) { throw 'Pen dock notifier build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu @manifestArg /codepage:65001 /reference:System.Windows.Forms.dll "/out:$out\FindFocusPen.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Devices.winmd" "$srcFind"
if ($LASTEXITCODE) { throw 'BLE pairing helper build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu @manifestArg "/out:$out\ReadPenBattery.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Devices.winmd" "/r:$meta\Windows.Storage.winmd" "$srcBattery"
if ($LASTEXITCODE) { throw 'Pen battery helper build failed' }

$smMain = Join-Path $PSScriptRoot 'surface-mode\ShengSurfaceMode.cs'
if (Test-Path -LiteralPath $smMain) {
    & "$fw\csc.exe" /nologo /platform:anycpu @manifestArg /target:winexe /codepage:65001 /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/out:$out\ShengSurfaceMode.exe" "$PSScriptRoot\surface-mode\ShengSurfaceMode.cs" "$PSScriptRoot\surface-mode\AudioEqForm.cs" "$PSScriptRoot\surface-mode\GraphicsCompatForm.cs" "$PSScriptRoot\surface-mode\FpsHudForm.cs"
    if ($LASTEXITCODE) { throw 'Surface mode switcher build failed' }
}
