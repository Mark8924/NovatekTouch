$ErrorActionPreference = 'Stop'
$out = Join-Path (Split-Path $PSScriptRoot) 'out'
New-Item -ItemType Directory -Force $out | Out-Null
$fw = "$env:windir\Microsoft.NET\FrameworkArm64\v4.0.30319"
if (!(Test-Path -LiteralPath "$fw\csc.exe")) { $fw = "$env:windir\Microsoft.NET\Framework64\v4.0.30319" }
$meta = "$env:windir\System32\WinMetadata"
$manifest = Join-Path $PSScriptRoot 'arm64-preferred.manifest'
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" /target:winexe "/out:$out\M80pPressureBridge.exe" "$PSScriptRoot\M80pPressureBridge.cs"
if ($LASTEXITCODE) { throw 'Pressure bridge build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" /target:winexe /reference:System.Windows.Forms.dll "/out:$out\M80pPenButtons.exe" "$PSScriptRoot\pen-buttons\M80pPenButtons.cs"
if ($LASTEXITCODE) { throw 'Pen button bridge build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" /target:winexe /codepage:65001 "/out:$out\M80pPenDock.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Data.winmd" "/r:$meta\Windows.UI.winmd" "/r:$meta\Windows.Devices.winmd" "/r:$meta\Windows.Storage.winmd" "$PSScriptRoot\pen-dock\M80pPenDock.cs"
if ($LASTEXITCODE) { throw 'Pen dock notifier build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" /codepage:65001 /reference:System.Windows.Forms.dll "/out:$out\FindFocusPen.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Devices.winmd" "$PSScriptRoot\FindFocusPen.cs"
if ($LASTEXITCODE) { throw 'BLE pairing helper build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" "/out:$out\ReadPenBattery.exe" "/r:$fw\System.Runtime.dll" "/r:$fw\System.Runtime.InteropServices.WindowsRuntime.dll" "/r:$fw\System.Runtime.WindowsRuntime.dll" "/r:$meta\Windows.Foundation.winmd" "/r:$meta\Windows.Devices.winmd" "/r:$meta\Windows.Storage.winmd" "$PSScriptRoot\pen-dock\ReadPenBattery.cs"
if ($LASTEXITCODE) { throw 'Pen battery helper build failed' }
& "$fw\csc.exe" /nologo /platform:anycpu "/win32manifest:$manifest" /target:winexe /codepage:65001 /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/out:$out\ShengSurfaceMode.exe" "$PSScriptRoot\surface-mode\ShengSurfaceMode.cs" "$PSScriptRoot\surface-mode\AudioEqForm.cs" "$PSScriptRoot\surface-mode\GraphicsCompatForm.cs" "$PSScriptRoot\surface-mode\FpsHudForm.cs"
if ($LASTEXITCODE) { throw 'Surface mode switcher build failed' }
