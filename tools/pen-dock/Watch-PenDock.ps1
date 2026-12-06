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
$bleLevel = $null
$clock = [Diagnostics.Stopwatch]::StartNew()

function Send-PenToast($title, $detail, [switch]$Silent) {
    $null = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
    $doc = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime]::new()
    $doc.LoadXml('<toast><visual><binding template="ToastGeneric"><text></text><text></text></binding></visual></toast>')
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
    if ($ReplayFile) { "$title | $battery$charge" } else { Send-PenToast $title "$battery$charge" }
}

function Read-Sample([string]$line) {
    if ($line -notmatch '^\[PEN\] valid=(\d+) iout=(\d+) vout=(\d+) soc=(\d+) hall3=(\d+) hall4=(\d+) ss=(\d+) err=(\d+)\s*$') { return }
    $valid = [int]$Matches[1]
    $dock = if (($valid -band 24) -eq 24 -and $Matches[6] -eq '1') {
        switch ($Matches[5]) { '0' { 'Attached' } '1' { 'Detached' } }
    }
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
        if ($stable -and $dock -and $stable -ne $dock -and $null -eq $level) { Start-BatteryRead }
    }
    if ($dock -and $count -ge 3 -and $stable -ne $dock) {
        if ($pending) { Publish-Move $pending; $script:pending = $null }
        if ($stable) { $script:pending = @{Dock=$dock; Level=$null; BleLevel=$bleLevel; CachedLevel=$lastLevel; CachedAt=$lastLevelAt; Powered=$false; Since=$clock.ElapsedMilliseconds} }
        $script:stable = $dock
    }
    if ($pending -and $pending.Dock -eq $dock) {
        $pending.Level = $level
        $pending.Powered = $powered -ge 2
        $pending.BleLevel = $bleLevel
        if ($level -eq 100 -or $pending.Powered -or ($dock -eq 'Detached' -and $null -ne $bleLevel)) { Publish-Move $pending; $script:pending = $null }
    }
}

if ($CheckNotification) { Send-PenToast '焦点笔' '通知通道测试' -Silent; return }
if ($ReplayFile) {
    Get-Content -LiteralPath $ReplayFile | ForEach-Object { Read-Sample $_ }
    if ($pending) { Publish-Move $pending }
    return
}
$mutex = [Threading.Mutex]::new($false, 'Local\Sheng.M80p.PenDock')
if (!$mutex.WaitOne(0)) { $mutex.Dispose(); return }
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
            if ($pending) {
                if ($pending.Dock -eq $candidate) { $pending.BleLevel = $bleLevel }
                if ($null -ne $pending.BleLevel -or $clock.ElapsedMilliseconds - $pending.Since -ge 250) { Publish-Move $pending; $pending = $null }
            }
        } catch [IO.IOException] { Write-Verbose $_ }
        $waitMs = if ($pending) { 50 } else { 500 }
        $null = $watcher.WaitForChanged([IO.WatcherChangeTypes]::Changed, $waitMs)
    }
} finally { Stop-BatteryRead; if ($watcher) { $watcher.Dispose() }; $mutex.ReleaseMutex(); $mutex.Dispose() }
