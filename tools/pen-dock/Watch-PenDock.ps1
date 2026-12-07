param([ValidatePattern('^[0-9A-Fa-f]{12}$')][string]$PenAddress, [string]$ReplayFile, [switch]$CheckNotification)
$ErrorActionPreference = 'Stop'
$appId = 'Sheng.M80p.PenDock'
$log = Join-Path $env:PUBLIC 'qcom_audio.log'
$batteryTool = Join-Path $PSScriptRoot 'ReadPenBattery.exe'
$lastLevel = $null
$lastLevelAt = $null
$stable = ''
$candidate = ''
$count = 0
$powered = 0
$pending = $null
$batteryProcess = $null
$pairProcess = $null
$bleLevel = $null
$clock = [Diagnostics.Stopwatch]::StartNew()
. "$PSScriptRoot\PenPlacement.ps1"
$placement = @{Count=0; Last=0; Start=0}
$placementReported = $false
$nextLevelCheck = 0L
$placementInfo = $null

function Send-PenToast($title, $detail, [switch]$Silent, [switch]$LongBanner) {
    $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
    $doc = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime]::new()
    $doc.LoadXml('<toast><visual><binding template="ToastGeneric"><text></text><text></text></binding></visual></toast>')
    if ($LongBanner) { $doc.DocumentElement.SetAttribute('duration', 'long') }
    $text = $doc.GetElementsByTagName('text')
    $text.Item(0).InnerText = $title
    $text.Item(1).InnerText = $detail
    $toast = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType=WindowsRuntime]::new($doc)
    $toast.SuppressPopup = $Silent.IsPresent
    $toast.Tag = [guid]::NewGuid().ToString('N').Substring(0,16)
    $toast.Group = 'PenDock'
    $notifier = [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId)
    $notifier.Show($toast)
    if ($Silent) {
        Start-Sleep -Milliseconds 800
        $history = [Windows.UI.Notifications.ToastNotificationManager]::History
        $saved = @($history.GetHistory($appId) | Where-Object Tag -eq $toast.Tag).Count
        $history.Remove($toast.Tag, $toast.Group, $appId)
        "Setting=$($notifier.Setting) HistoryCount=$saved"
    }
}

function Stop-BatteryRead {
    if ($batteryProcess) {
        try { if (!$batteryProcess.HasExited) { $batteryProcess.Kill() } } catch [InvalidOperationException] {} finally { $batteryProcess.Dispose(); $script:batteryProcess = $null }
    }
}

function Start-BatteryRead {
    if (!$PenAddress -or $ReplayFile -or $batteryProcess) { return }
    $info = [Diagnostics.ProcessStartInfo]::new($batteryTool, $PenAddress)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    try {
        $script:batteryProcess = [Diagnostics.Process]::Start($info)
        $script:readStarted = $clock.ElapsedMilliseconds
    } catch { Write-Verbose $_ }
}

function Start-DockPairing($dock) {
    if ($ReplayFile) { "Pairing trigger: $dock"; return }
    if ($pairProcess) {
        if (!$pairProcess.HasExited) { return }
        $pairProcess.Dispose()
        $script:pairProcess = $null
    }
    $arguments = if ($PenAddress) { "--dock-change $PenAddress" } else { '--dock-change' }
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSScriptRoot 'FindFocusPen.exe'), $arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    try {
        $script:pairProcess = [Diagnostics.Process]::Start($info)
        $script:pairStarted = $clock.ElapsedMilliseconds
    } catch { Write-Verbose $_ }
}

function Receive-DockPairing {
    if (!$pairProcess) { return }
    if (!$pairProcess.HasExited) {
        if ($clock.ElapsedMilliseconds - $pairStarted -lt 120000) { return }
        try { $pairProcess.Kill() } catch [InvalidOperationException] {}
    } elseif ($pairProcess.ExitCode -eq 7) {
        Send-PenToast '发现多支焦点笔' '请运行 Pair-FocusPen.ps1 选择要配对的笔。'
    }
    $pairProcess.Dispose()
    $script:pairProcess = $null
}

function Receive-BatteryRead {
    if (!$batteryProcess) { return }
    if (!$batteryProcess.HasExited) {
        if ($clock.ElapsedMilliseconds - $readStarted -ge 3500) { Stop-BatteryRead }
        return
    }
    try {
        if ($batteryProcess.ExitCode -eq 0 -and $batteryProcess.StandardOutput.ReadToEnd() -match 'live level=(\d+)%' -and [int]$Matches[1] -le 100) {
            $script:bleLevel = [int]$Matches[1]
            $script:lastLevel = $bleLevel
            $script:lastLevelAt = Get-Date
        }
    } finally { Stop-BatteryRead }
}

function Publish-Move($move) {
    $level = $move.Level
    if ($null -eq $level) { $level = $move.BleLevel }
    if ($null -ne $level) {
        $script:lastLevel = $level
        $script:lastLevelAt = Get-Date
        $battery = "电量 $level%"
    } elseif ($null -ne $move.CachedLevel) {
        $battery = "上次电量 $($move.CachedLevel)%（$($move.CachedAt.ToString('MM-dd HH:mm'))）"
    } else { $battery = '电量暂不可用' }
    $title = if ($move.Dock -eq 'Detached') { '焦点笔已取下' } else { '焦点笔已吸附' }
    $charge = if ($move.Dock -eq 'Detached') { '' } elseif ($level -eq 100) { ' · 已充满' } elseif ($move.Powered -and $null -ne $level -and $level -lt 100) { ' · 正在充电' } else { '' }
    if ($ReplayFile) { "$title | $battery$charge" } else { Send-PenToast $title "$battery$charge" -LongBanner:($move.Dock -eq 'Detached') }
}

function Read-Sample([string]$line) {
    if ($line -notmatch '^\[PEN\] valid=(\d+) iout=(\d+) vout=(\d+) soc=(\d+) hall3=(\d+) hall4=(\d+) ss=(\d+) err=(\d+)\s*$') { return }
    $valid = [int]$Matches[1]
    $offsetPen = Test-PenOffset $valid $Matches[5] $Matches[6] $Matches[8]
    $coilOff = ($valid -band 3) -eq 3 -and [long]$Matches[2] -eq 0 -and [long]$Matches[3] -eq 0
    $dock = if (($valid -band 24) -eq 24 -and $Matches[6] -eq '1') {
        switch ($Matches[5]) { '0' { 'Attached' } '1' { 'Detached' } }
    }
    if ($offsetPen) { $dock = 'Offset' }
    $changed = $dock -ne $candidate
    if ($dock -and !$changed) { $script:count++ } else { $script:candidate = $dock; $script:count = 1 }
    $level = $null
    if ($dock -eq 'Attached' -and ($valid -band 68) -eq 68 -and $Matches[8] -eq '0' -and [long]$Matches[4] -le 100) {
        $level = [int]$Matches[4]
        $script:lastLevel = $level
        $script:lastLevelAt = Get-Date
    }
    if ($null -ne $level -and $level -lt 100 -and ($valid -band 3) -eq 3 -and [long]$Matches[2] -gt 0 -and [long]$Matches[3] -gt 0) { $script:powered++ } else { $script:powered = 0 }
    if ($changed) {
        Stop-BatteryRead
        $script:bleLevel = $null
        $script:nextLevelCheck = $clock.ElapsedMilliseconds + 4000
        if ($stable -and $dock -and $stable -ne $dock -and $null -eq $level) { Start-BatteryRead }
    }
    # Confirm a clean transition immediately if independent telemetry agrees.
    $removed = $dock -eq 'Detached' -and ($valid -band 103) -eq 103 -and $coilOff -and $Matches[4] -eq '255' -and $Matches[7] -eq '0' -and $Matches[8] -eq '0'
    $attached = $dock -eq 'Attached' -and $null -ne $level -and $Matches[7] -ne '0' -and ($valid -band 32) -ne 0
    $requiredSamples = if ($removed -or $attached) { 1 } else { 2 }
    if ($dock -and $dock -ne 'Offset' -and $count -ge $requiredSamples -and $stable -ne $dock) {
        if ($pending) { Publish-Move $pending; $script:pending = $null }
        if ($stable) {
            Start-DockPairing $dock
            $script:pending = @{Dock=$dock; Level=$null; BleLevel=$bleLevel; CachedLevel=$lastLevel; CachedAt=$lastLevelAt; Powered=$false; Since=$clock.ElapsedMilliseconds}
        }
        $script:stable = $dock
        $script:placementReported = $false
    }
    if ($pending -and $pending.Dock -eq $dock) {
        $pending.Level = $level
        $pending.Powered = $powered -ge 2
        $pending.BleLevel = $bleLevel
        $detachReady = $dock -eq 'Detached' -and ($null -ne $bleLevel -or $null -ne $pending.CachedLevel)
        if ($level -eq 100 -or $pending.Powered -or $detachReady) { Publish-Move $pending; $script:pending = $null }
    }
    $now = $clock.ElapsedMilliseconds
    $known = $level
    if ($null -eq $known -and $null -ne $bleLevel -and $now - $readStarted -lt 30000) { $known = $bleLevel }
    $attachedIdle = $dock -eq 'Attached' -and $coilOff
    if (($attachedIdle -or $offsetPen) -and $null -eq $known -and $now -ge $nextLevelCheck -and !$placementReported) {
        $script:nextLevelCheck = $now + 15000
        Start-BatteryRead
    }
    $suspect = $offsetPen -or ($attachedIdle -and $null -ne $known -and $known -lt 100)
    $null = Test-PenPlacementDelay $placement $now $suspect
    $script:placementInfo = if ($suspect) { @{Level=$known;Offset=$offsetPen} }
    Publish-PlacementIfReady
}

function Publish-PlacementIfReady {
    $now = $clock.ElapsedMilliseconds
    # Between samples, a second corroborating reading can finish the six-second window.
    if ($placementInfo -and !$placementReported -and $placement.Count -ge 2 -and
        $now - $placement.Start -ge 6000 -and $now - $placement.Last -le 1500) {
        $known = $placementInfo.Level
        $title = '焦点笔可能未放好'
        $battery = if ($null -ne $known) { "电量 $known%" } elseif ($null -ne $lastLevel) { "上次电量 $lastLevel%" } else { '电量暂不可用' }
        $detail = "$battery · 请调整笔的位置，对准充电区"
        if ($ReplayFile) { "$title | $detail" } else { Send-PenToast $title $detail -LongBanner }
        $script:placementReported = $true
        if ($placementInfo.Offset) { $script:stable = 'Offset' }
    }
}

if ($CheckNotification) { Send-PenToast '焦点笔' '通知通道测试' -Silent; return }
if ($ReplayFile) {
    Get-Content -LiteralPath $ReplayFile | ForEach-Object { Read-Sample $_ }
    if ($pending) { Publish-Move $pending }
    return
}
$mutex = [Threading.Mutex]::new($false, 'Local\Sheng.M80p.PenDock')
try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
if (!$owned) { $mutex.Dispose(); return }
try {
    $watcher = [IO.FileSystemWatcher]::new((Split-Path $log), (Split-Path $log -Leaf))
    $watcher.NotifyFilter = [IO.NotifyFilters]'Size,LastWrite'
    $offset = -1L
    $partial = ''
    while ($true) {
        try {
            $file = [IO.File]::Open($log,'Open','Read',([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            try {
                if ($offset -lt 0) { $offset = $file.Length }
                if ($file.Length -lt $offset) { $offset = 0L; $partial = ''; $count = 0 }
                $file.Position = $offset
                $reader = [IO.StreamReader]::new($file)
                $chunk = $reader.ReadToEnd()
                $offset = $file.Position
            } finally { $file.Dispose() }
            if ($chunk) {
                $lines = ($partial + $chunk) -split "`n"
                $partial = $lines[-1]
                for ($i = 0; $i -lt $lines.Count - 1; $i++) { Read-Sample $lines[$i] }
            }
            Receive-BatteryRead
            Receive-DockPairing
            Publish-PlacementIfReady
            if ($pending) {
                if ($pending.Dock -eq $candidate) { $pending.BleLevel = $bleLevel }
                if ($null -ne $pending.BleLevel -or $clock.ElapsedMilliseconds - $pending.Since -ge 250) { Publish-Move $pending; $pending = $null }
            }
        } catch [IO.IOException] { Write-Verbose $_ }
        $waitMs = if ($pending) { 50 } else { 500 }
        $null = $watcher.WaitForChanged([IO.WatcherChangeTypes]::Changed, $waitMs)
    }
} finally {
    Stop-BatteryRead
    if ($pairProcess) {
        try { if (!$pairProcess.HasExited) { $pairProcess.Kill() } } catch [InvalidOperationException] {} finally { $pairProcess.Dispose() }
    }
    if ($watcher) { $watcher.Dispose() }
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
