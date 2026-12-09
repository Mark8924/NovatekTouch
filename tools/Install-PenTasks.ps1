param([switch]$Pressure, [switch]$Dock, [switch]$Buttons, [switch]$SurfaceMode, [ValidatePattern('^[0-9A-Fa-f]{12}$')][string]$PenAddress)
$ErrorActionPreference = 'Stop'
if (!$Pressure -and !$Dock -and !$Buttons -and !$SurfaceMode) { throw 'Specify -Pressure, -Dock, -Buttons and/or -SurfaceMode' }
$out = Join-Path (Split-Path $PSScriptRoot) 'out'
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([timespan]::Zero) -MultipleInstances IgnoreNew -RestartInterval (New-TimeSpan -Minutes 1) -RestartCount 5
function Install-Task($name, $scriptPath, $options) {
    $launcher = Join-Path (Split-Path $scriptPath) 'Run-PenTask.vbs'
    Copy-Item "$PSScriptRoot\Run-PenTask.vbs" $launcher -Force
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\wscript.exe" -Argument "//B //Nologo `"$launcher`" `"$scriptPath`" $options"
    if ((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State -eq 'Running') { Stop-ScheduledTask -TaskName $name }
    Register-ScheduledTask -TaskName $name -Trigger $trigger -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $name
}
if ($Pressure) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pPressure'
    New-Item -ItemType Directory -Force "$dir\tools", "$dir\out" | Out-Null
    $binary = "$out\M80pPressureBridge.exe"
    $target = "$dir\out\M80pPressureBridge.exe"
    $hash = (Get-FileHash $binary).Hash
    if (!(Test-Path $target) -or (Get-FileHash $target).Hash -ne $hash) {
        $task = Get-ScheduledTask -TaskName 'Sheng M80p Pressure Bridge' -ErrorAction SilentlyContinue
        if ($task.State -eq 'Running') { $task | Stop-ScheduledTask }
        Get-Process M80pPressureBridge -ErrorAction SilentlyContinue | Where-Object Path -eq $target | Stop-Process -Force
        Copy-Item $binary $target -Force
    }
    Copy-Item "$PSScriptRoot\Start-PenBridge.ps1" "$dir\tools" -Force
    Install-Task 'Sheng M80p Pressure Bridge' "$dir\tools\Start-PenBridge.ps1" '-Watch'
}
if ($Dock) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pPenDock'
    $name = 'Sheng M80p Pen Dock Notifications'
    $task = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    if ($task.State -eq 'Running') { $task | Stop-ScheduledTask }
    # Stopping wscript can leave its PowerShell child holding the watcher mutex.
    $fileArgument = '(?i)\s-File\s+"' + [regex]::Escape("$dir\Watch-PenDock.ps1") + '"(?:\s|$)'
    $session = (Get-Process -Id $PID).SessionId
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe' AND SessionId=$session" |
        Where-Object { $_.CommandLine -match $fileArgument } | ForEach-Object {
            $worker = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
            if ($worker) { $worker.Kill(); $worker.WaitForExit() }
        }
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item "$PSScriptRoot\pen-dock\PenTelemetry.ps1" $dir -Force
    Copy-Item "$out\ReadPenBattery.exe", "$out\FindFocusPen.exe", "$PSScriptRoot\pen-dock\Watch-PenDock.ps1", "$PSScriptRoot\pen-dock\Get-PenDockState.ps1", "$PSScriptRoot\pen-dock\PenPlacement.ps1" $dir -Force
    $key = 'HKCU:\Software\Classes\AppUserModelId\Sheng.M80p.PenDock'
    New-Item $key -Force | Out-Null
    New-ItemProperty $key DisplayName -Value 'Xiaomi Focus Pen' -PropertyType String -Force | Out-Null
    New-ItemProperty $key ShowInSettings -Value 1 -PropertyType DWord -Force | Out-Null
    $options = if ($PenAddress) { "-PenAddress $PenAddress" } else { '' }
    Install-Task $name "$dir\Watch-PenDock.ps1" $options
}
if ($Buttons) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pButtons'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $name = 'Sheng M80p Pen Buttons'
    $exe = "$out\M80pPenButtons.exe"
    $hash = (Get-FileHash $exe).Hash
    $target = "$dir\M80pPenButtons.exe"
    if ((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State -eq 'Running') { Stop-ScheduledTask -TaskName $name }
    if (!(Test-Path $target) -or $hash -ne (Get-FileHash $target).Hash) { Copy-Item $exe $target -Force }
    Copy-Item "$PSScriptRoot\pen-buttons\Start-PenButtons.ps1" $dir -Force
    Install-Task $name "$dir\Start-PenButtons.ps1" ''
}
if ($SurfaceMode) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pSurfaceMode'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $name = 'Sheng M80p Surface Mode'
    $exe = "$out\ShengSurfaceMode.exe"
    $hash = (Get-FileHash $exe).Hash
    $target = "$dir\ShengSurfaceMode.exe"
    if ((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State -eq 'Running') { Stop-ScheduledTask -TaskName $name }
    Get-Process ShengSurfaceMode -ErrorAction SilentlyContinue | Where-Object Path -eq $target | Stop-Process -Force
    if (!(Test-Path $target) -or $hash -ne (Get-FileHash $target).Hash) { Copy-Item $exe $target -Force }
    Copy-Item "$PSScriptRoot\surface-mode\Start-SurfaceMode.ps1" $dir -Force
    Install-Task $name "$dir\Start-SurfaceMode.ps1" ''
}
