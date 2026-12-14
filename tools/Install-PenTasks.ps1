param([switch]$Pressure, [switch]$Dock, [switch]$Buttons, [switch]$SurfaceMode, [ValidatePattern('^[0-9A-Fa-f]{12}$')][string]$PenAddress)
$ErrorActionPreference = 'Stop'
if (!$Pressure -and !$Dock -and !$Buttons -and !$SurfaceMode) { throw 'Specify -Pressure, -Dock, -Buttons and/or -SurfaceMode' }
$flat = (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'M80pPenButtons.cs')) -and
        -not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'pen-buttons\M80pPenButtons.cs'))
$out = if ($flat) { $PSScriptRoot } else { Join-Path (Split-Path $PSScriptRoot) 'out' }
function Resolve-ToolFile([string]$NestedRel, [string]$FlatName) {
    $nested = Join-Path $PSScriptRoot $NestedRel
    if (Test-Path -LiteralPath $nested) { return $nested }
    return (Join-Path $PSScriptRoot $FlatName)
}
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
function Install-DirectTask($name, $exePath, $arguments) {
    $action = if ([string]::IsNullOrWhiteSpace($arguments)) {
        New-ScheduledTaskAction -Execute $exePath
    } else {
        New-ScheduledTaskAction -Execute $exePath -Argument $arguments
    }
    if ((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State -eq 'Running') { Stop-ScheduledTask -TaskName $name }
    Register-ScheduledTask -TaskName $name -Trigger $trigger -Action $action -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $name
}
function Stop-LegacyPenScript($scriptName) {
    $pattern = '(?i)' + [regex]::Escape($scriptName)
    $session = (Get-Process -Id $PID).SessionId
    Get-CimInstance Win32_Process -Filter "(Name='powershell.exe' OR Name='wscript.exe') AND SessionId=$session" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match $pattern } | ForEach-Object {
            $worker = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
            if ($worker) { $worker.Kill(); $worker.WaitForExit() }
        }
}
if ($Pressure) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pPressure'
    New-Item -ItemType Directory -Force "$dir\tools", "$dir\out" | Out-Null
    $binary = "$out\M80pPressureBridge.exe"
    $target = "$dir\out\M80pPressureBridge.exe"
    Stop-LegacyPenScript 'Start-PenBridge.ps1'
    $hash = (Get-FileHash $binary).Hash
    if (!(Test-Path $target) -or (Get-FileHash $target).Hash -ne $hash) {
        $task = Get-ScheduledTask -TaskName 'Sheng M80p Pressure Bridge' -ErrorAction SilentlyContinue
        if ($task.State -eq 'Running') { $task | Stop-ScheduledTask }
        Get-Process M80pPressureBridge -ErrorAction SilentlyContinue | Where-Object Path -eq $target | Stop-Process -Force
        Copy-Item $binary $target -Force
    }
    Copy-Item "$PSScriptRoot\Start-PenBridge.ps1" "$dir\tools" -Force
    Install-DirectTask 'Sheng M80p Pressure Bridge' $target '--watch'
}
if ($Dock) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pPenDock'
    $name = 'Sheng M80p Pen Dock Notifications'
    $task = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    if ($task.State -eq 'Running') { $task | Stop-ScheduledTask }
    Stop-LegacyPenScript 'Watch-PenDock.ps1'
    Get-Process M80pPenDock -ErrorAction SilentlyContinue | Stop-Process -Force
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item (Resolve-ToolFile 'pen-dock\PenTelemetry.ps1' 'PenTelemetry.ps1') $dir -Force
    Copy-Item "$out\M80pPenDock.exe", "$out\ReadPenBattery.exe", "$out\FindFocusPen.exe", (Resolve-ToolFile 'pen-dock\Watch-PenDock.ps1' 'Watch-PenDock.ps1'), (Resolve-ToolFile 'pen-dock\Get-PenDockState.ps1' 'Get-PenDockState.ps1'), (Resolve-ToolFile 'pen-dock\PenPlacement.ps1' 'PenPlacement.ps1') $dir -Force
    $key = 'HKCU:\Software\Classes\AppUserModelId\Sheng.M80p.PenDock'
    New-Item $key -Force | Out-Null
    New-ItemProperty $key DisplayName -Value 'Xiaomi Focus Pen' -PropertyType String -Force | Out-Null
    New-ItemProperty $key ShowInSettings -Value 1 -PropertyType DWord -Force | Out-Null
    $options = if ($PenAddress) { "--pen-address $PenAddress" } else { '' }
    Install-DirectTask $name "$dir\M80pPenDock.exe" $options
}
if ($Buttons) {
    $dir = Join-Path $env:LOCALAPPDATA 'Sheng\M80pButtons'
    New-Item -ItemType Directory -Force $dir | Out-Null
    $name = 'Sheng M80p Pen Buttons'
    $exe = "$out\M80pPenButtons.exe"
    $hash = (Get-FileHash $exe).Hash
    $target = "$dir\M80pPenButtons.exe"
    Stop-LegacyPenScript 'Start-PenButtons.ps1'
    if ((Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue).State -eq 'Running') { Stop-ScheduledTask -TaskName $name }
    Get-Process M80pPenButtons -ErrorAction SilentlyContinue | Where-Object Path -eq $target | Stop-Process -Force
    if (!(Test-Path $target) -or $hash -ne (Get-FileHash $target).Hash) { Copy-Item $exe $target -Force }
    Copy-Item (Resolve-ToolFile 'pen-buttons\Start-PenButtons.ps1' 'Start-PenButtons.ps1') $dir -Force
    Install-DirectTask $name $target '--watch'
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
