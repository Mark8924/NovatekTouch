using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

// Event-driven Xiaomi Focus Pen dock / charging / placement watcher.
// Zero polling: blocks indefinitely on RegNotifyChangeKeyValue for
// HKLM\SYSTEM\CurrentControlSet\Services\QcomAudio\PenTelemetry (SampleV1) and only uses
// bounded waits while an active dock transition, placement window, or BLE child helper is running.
class M80pPenDock {
    const string AppId = "Sheng.M80p.PenDock";
    const string TelemetrySubKey = @"SYSTEM\CurrentControlSet\Services\QcomAudio\PenTelemetry";
    const string ParentSubKey    = @"SYSTEM\CurrentControlSet\Services\QcomAudio";
    const uint KEY_QUERY_VALUE   = 0x0001;
    const uint KEY_NOTIFY        = 0x0010;
    const uint REG_NOTIFY_CHANGE_NAME     = 0x00000001;
    const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

    static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));
    static readonly Regex SampleLineRx = new Regex(
        @"^\[PEN\] valid=(\d+) iout=(\d+) vout=(\d+) soc=(\d+) hall3=(\d+) hall4=(\d+) ss=(\d+) err=(\d+)\s*$",
        RegexOptions.Compiled);
    static readonly Regex BleLevelRx = new Regex(@"live level=(\d+)%", RegexOptions.Compiled);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);
    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(IntPtr hKey);
    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(IntPtr hKey, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint notifyFilter, IntPtr hEvent, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    sealed class PendingMove {
        public string Dock;
        public int? Level;
        public int? BleLevel;
        public int? CachedLevel;
        public DateTime? CachedAt;
        public bool Powered;
        public long Since;
    }

    sealed class PlacementWindow {
        public int Count;
        public long Last;
        public long Start;
    }

    readonly string baseDir;
    readonly string penAddress;
    readonly string replayFile;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly PlacementWindow placement = new PlacementWindow();

    int? lastLevel;
    DateTime? lastLevelAt;
    string stable = "";
    string candidate = "";
    int count;
    int powered;
    PendingMove pending;
    Process batteryProcess;
    long readStarted;
    Process pairProcess;
    long pairStarted;
    int? bleLevel;
    bool placementReported;
    long nextLevelCheck;
    bool hasPlacementInfo;
    int? placementKnownLevel;
    ulong? lastStamp;

    M80pPenDock(string dir, string addr, string replay) {
        baseDir = dir;
        penAddress = addr;
        replayFile = replay;
    }

    static void EnsureAumid() {
        try {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId)) {
                if (key != null) {
                    key.SetValue("DisplayName", "Xiaomi Focus Pen", RegistryValueKind.String);
                    key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
                }
            }
        } catch { }
    }

    static string SendPenToast(string title, string detail, bool silent, bool longBanner) {
        try {
            var doc = new XmlDocument();
            doc.LoadXml("<toast><visual><binding template=\"ToastGeneric\"><text></text><text></text></binding></visual></toast>");
            if (longBanner) doc.DocumentElement.SetAttribute("duration", "long");
            var texts = doc.GetElementsByTagName("text");
            texts.Item(0).InnerText = title;
            texts.Item(1).InnerText = detail;
            var toast = new ToastNotification(doc);
            toast.SuppressPopup = silent;
            toast.Tag = Guid.NewGuid().ToString("N").Substring(0, 16);
            toast.Group = "PenDock";
            var notifier = ToastNotificationManager.CreateToastNotifier(AppId);
            notifier.Show(toast);
            if (silent) {
                Thread.Sleep(800);
                var history = ToastNotificationManager.History;
                int saved = 0;
                foreach (var item in history.GetHistory(AppId)) {
                    if (item.Tag == toast.Tag) saved++;
                }
                history.Remove(toast.Tag, toast.Group, AppId);
                return "Setting=" + notifier.Setting + " HistoryCount=" + saved;
            }
        } catch { }
        return null;
    }

    static string GetPenPlacement(int valid, int hall3, int hall4, int placeError) {
        if ((valid & 24) != 24) return "Unknown";
        if (hall3 == 1 && hall4 == 1) return "Detached";
        if ((valid & 64) == 0) return "Unknown";
        bool onMagnet = hall3 == 0 && hall4 == 1;
        bool otherMagnet = hall3 == 1 && hall4 == 0;
        if (placeError == 2 && (onMagnet || otherMagnet)) return "Offset";
        if (placeError == 0 && onMagnet) return "Attached";
        return "Unknown";
    }

    static bool TestPenPlacementDelay(PlacementWindow win, long now, bool suspect) {
        if (!suspect || now - win.Last > 6000) win.Count = 0;
        win.Last = now;
        if (!suspect) return false;
        if (win.Count == 0) win.Start = now;
        win.Count++;
        return win.Count >= 2 && now - win.Start >= 6000;
    }

    void StopBatteryRead() {
        if (batteryProcess == null) return;
        try {
            if (!batteryProcess.HasExited) batteryProcess.Kill();
        } catch { }
        try { batteryProcess.Dispose(); } catch { }
        batteryProcess = null;
    }

    void StartBatteryRead() {
        if (string.IsNullOrEmpty(penAddress) || !string.IsNullOrEmpty(replayFile) || batteryProcess != null) return;
        string tool = Path.Combine(baseDir, "ReadPenBattery.exe");
        if (!File.Exists(tool)) return;
        var info = new ProcessStartInfo(tool, penAddress) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        try {
            batteryProcess = Process.Start(info);
            readStarted = clock.ElapsedMilliseconds;
        } catch { }
    }

    void StartDockPairing(string dock) {
        if (!string.IsNullOrEmpty(replayFile)) {
            Console.WriteLine("Pairing trigger: " + dock);
            return;
        }
        if (pairProcess != null) {
            if (!pairProcess.HasExited) return;
            try { pairProcess.Dispose(); } catch { }
            pairProcess = null;
        }
        string tool = Path.Combine(baseDir, "FindFocusPen.exe");
        if (!File.Exists(tool)) return;
        string args = !string.IsNullOrEmpty(penAddress) ? ("--dock-change " + penAddress) : "--dock-change";
        var info = new ProcessStartInfo(tool, args) {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        try {
            pairProcess = Process.Start(info);
            pairStarted = clock.ElapsedMilliseconds;
        } catch { }
    }

    void ReceiveDockPairing() {
        if (pairProcess == null) return;
        if (!pairProcess.HasExited) {
            if (clock.ElapsedMilliseconds - pairStarted < 120000) return;
            try { pairProcess.Kill(); } catch { }
        } else if (pairProcess.ExitCode == 7) {
            SendPenToast("发现多支焦点笔", "请运行 Pair-FocusPen.bat 选择要配对的笔。", false, false);
        }
        try { pairProcess.Dispose(); } catch { }
        pairProcess = null;
    }

    void ReceiveBatteryRead() {
        if (batteryProcess == null) return;
        if (!batteryProcess.HasExited) {
            if (clock.ElapsedMilliseconds - readStarted >= 3500) StopBatteryRead();
            return;
        }
        try {
            if (batteryProcess.ExitCode == 0) {
                string output = batteryProcess.StandardOutput.ReadToEnd();
                var m = BleLevelRx.Match(output);
                int lv;
                if (m.Success && int.TryParse(m.Groups[1].Value, out lv) && lv <= 100) {
                    bleLevel = lv;
                    lastLevel = lv;
                    lastLevelAt = DateTime.Now;
                }
            }
        } catch { }
        finally { StopBatteryRead(); }
    }

    void PublishMove(PendingMove move) {
        int? level = move.Level ?? move.BleLevel;
        string battery;
        if (level.HasValue) {
            lastLevel = level.Value;
            lastLevelAt = DateTime.Now;
            battery = "电量 " + level.Value + "%";
        } else if (move.CachedLevel.HasValue && move.CachedAt.HasValue) {
            battery = "上次电量 " + move.CachedLevel.Value + "%（" + move.CachedAt.Value.ToString("MM-dd HH:mm") + "）";
        } else {
            battery = "电量暂不可用";
        }
        string title = move.Dock == "Detached" ? "焦点笔已取下" : "焦点笔已吸附";
        string charge = "";
        if (move.Dock != "Detached") {
            if (level == 100) charge = "  已充满";
            else if (move.Powered && level.HasValue && level.Value < 100) charge = "  正在充电";
        }
        if (!string.IsNullOrEmpty(replayFile)) {
            Console.WriteLine(title + " | " + battery + charge);
        } else {
            SendPenToast(title, battery + charge, false, move.Dock == "Detached");
        }
    }

    void PublishPlacementIfReady() {
        long now = clock.ElapsedMilliseconds;
        if (hasPlacementInfo && !placementReported && placement.Count >= 2 &&
            now - placement.Start >= 6000 && now - placement.Last <= 1500) {
            int? known = placementKnownLevel ?? lastLevel;
            string title = "焦点笔可能未放好";
            string battery = known.HasValue ? ("电量 " + known.Value + "%") : "电量暂不可用";
            string detail = battery + "  请调整笔的位置，对准充电区";
            if (!string.IsNullOrEmpty(replayFile)) {
                Console.WriteLine(title + " | " + detail);
            } else {
                SendPenToast(title, detail, false, true);
            }
            placementReported = true;
            stable = "Offset";
        }
    }

    void ReadSampleValues(int valid, uint iout, uint vout, uint soc, int hall3, int hall4, uint ss, int err) {
        string dock = GetPenPlacement(valid, hall3, hall4, err);
        bool offsetPen = dock == "Offset";
        bool coilOff = (valid & 3) == 3 && iout == 0 && vout == 0;
        if (dock == "Unknown") dock = null;

        bool changed = dock != candidate;
        if (dock != null && !changed) count++;
        else { candidate = dock; count = 1; }

        int? level = null;
        if (dock == "Attached" && (valid & 68) == 68 && err == 0 && soc <= 100) {
            level = (int)soc;
            lastLevel = level;
            lastLevelAt = DateTime.Now;
        }
        if (level.HasValue && level.Value < 100 && (valid & 3) == 3 && iout > 0 && vout > 0) powered++;
        else powered = 0;

        if (changed) {
            if (pending != null && pending.Dock == "Attached" && dock != "Attached") pending = null;
            StopBatteryRead();
            bleLevel = null;
            nextLevelCheck = clock.ElapsedMilliseconds + 4000;
            if (!string.IsNullOrEmpty(stable) && dock != null && stable != dock && !level.HasValue) {
                StartBatteryRead();
            }
        }

        bool removed = dock == "Detached" && (valid & 103) == 103 && coilOff && soc == 255 && ss == 0 && err == 0;
        bool attached = dock == "Attached" && level.HasValue && ss != 0 && (valid & 32) != 0;
        int requiredSamples = (removed || attached) ? 1 : 2;

        if (dock != null && dock != "Offset" && count >= requiredSamples && stable != dock) {
            if (pending != null) { PublishMove(pending); pending = null; }
            if (!string.IsNullOrEmpty(stable)) {
                StartDockPairing(dock);
                pending = new PendingMove {
                    Dock = dock,
                    Level = null,
                    BleLevel = bleLevel,
                    CachedLevel = lastLevel,
                    CachedAt = lastLevelAt,
                    Powered = false,
                    Since = clock.ElapsedMilliseconds
                };
            }
            stable = dock;
            placementReported = false;
        }

        if (pending != null && pending.Dock == dock) {
            pending.Level = level;
            pending.Powered = powered >= 2;
            pending.BleLevel = bleLevel;
            bool detachReady = dock == "Detached" && (bleLevel.HasValue || pending.CachedLevel.HasValue);
            if (level == 100 || pending.Powered || detachReady) {
                PublishMove(pending);
                pending = null;
            }
        }

        long now = clock.ElapsedMilliseconds;
        int? known = level;
        if (!known.HasValue && bleLevel.HasValue && now - readStarted < 30000) known = bleLevel;
        bool attachedIdle = dock == "Attached" && coilOff;
        if ((attachedIdle || offsetPen) && !known.HasValue && now >= nextLevelCheck && !placementReported) {
            nextLevelCheck = now + 15000;
            StartBatteryRead();
        }

        TestPenPlacementDelay(placement, now, offsetPen);
        hasPlacementInfo = offsetPen;
        placementKnownLevel = offsetPen ? known : null;
        PublishPlacementIfReady();
    }

    void ReadSampleLine(string line) {
        if (string.IsNullOrEmpty(line)) return;
        var m = SampleLineRx.Match(line);
        if (!m.Success) return;
        ReadSampleValues(
            int.Parse(m.Groups[1].Value),
            uint.Parse(m.Groups[2].Value),
            uint.Parse(m.Groups[3].Value),
            uint.Parse(m.Groups[4].Value),
            int.Parse(m.Groups[5].Value),
            int.Parse(m.Groups[6].Value),
            uint.Parse(m.Groups[7].Value),
            int.Parse(m.Groups[8].Value));
    }

    void PollTelemetrySnapshot() {
        try {
            object raw = Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + TelemetrySubKey, "SampleV1", null);
            byte[] buf = raw as byte[];
            if (buf == null || buf.Length != 40) return;
            ulong stamp = BitConverter.ToUInt64(buf, 0);
            ulong? prev = lastStamp;
            lastStamp = stamp;
            // Ignore the initial snapshot on startup (may be stale), matching Watch-PenDock.ps1.
            if (!prev.HasValue || stamp == prev.Value) return;
            int valid = (int)BitConverter.ToUInt32(buf, 8);
            uint iout = BitConverter.ToUInt32(buf, 12);
            uint vout = BitConverter.ToUInt32(buf, 16);
            uint soc  = BitConverter.ToUInt32(buf, 20);
            int hall3 = (int)BitConverter.ToUInt32(buf, 24);
            int hall4 = (int)BitConverter.ToUInt32(buf, 28);
            uint ss   = BitConverter.ToUInt32(buf, 32);
            int err   = (int)BitConverter.ToUInt32(buf, 36);
            ReadSampleValues(valid, iout, vout, soc, hall3, hall4, ss, err);
        } catch { }
    }

    int ComputeNextTimeoutMs() {
        long now = clock.ElapsedMilliseconds;
        int minWait = Timeout.Infinite;
        Action<long> consider = delegate(long ms) {
            int clamped = ms <= 0 ? 25 : (ms > int.MaxValue ? int.MaxValue : (int)ms);
            if (minWait == Timeout.Infinite || clamped < minWait) minWait = clamped;
        };
        if (pending != null) {
            consider(250 - (now - pending.Since));
        }
        if (batteryProcess != null) {
            consider(batteryProcess.HasExited ? 10 : Math.Min(100, 3500 - (now - readStarted)));
        }
        if (pairProcess != null) {
            consider(pairProcess.HasExited ? 10 : Math.Min(1000, 120000 - (now - pairStarted)));
        }
        if (hasPlacementInfo && !placementReported && placement.Count >= 2) {
            long rem = 6000 - (now - placement.Start);
            if (rem <= 0 && now - placement.Last <= 1500) consider(10);
            else if (rem > 0 && rem <= 6000) consider(rem);
        }
        return minWait;
    }

    void RunEventLoop() {
        using (var regEvent = new AutoResetEvent(false)) {
            IntPtr hKey = IntPtr.Zero;
            bool watchingParent = false;
            try {
                // Capture initial stamp once so we only react to genuinely new kernel samples.
                PollTelemetrySnapshot();

                while (true) {
                    if (hKey == IntPtr.Zero) {
                        if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, TelemetrySubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out hKey) == 0) {
                            watchingParent = false;
                        } else if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ParentSubKey, 0, KEY_NOTIFY, out hKey) == 0) {
                            watchingParent = true;
                        }
                    }

                    bool armed = false;
                    if (hKey != IntPtr.Zero) {
                        uint filter = watchingParent ? REG_NOTIFY_CHANGE_NAME : REG_NOTIFY_CHANGE_LAST_SET;
                        int rc = RegNotifyChangeKeyValue(hKey, false, filter, regEvent.SafeWaitHandle.DangerousGetHandle(), true);
                        if (rc == 0) {
                            armed = true;
                        } else {
                            RegCloseKey(hKey);
                            hKey = IntPtr.Zero;
                        }
                    }

                    // Always read AFTER arming notification so a write concurrent with reading is never lost.
                    if (!watchingParent) {
                        PollTelemetrySnapshot();
                    } else {
                        // Check if PenTelemetry subkey was just created.
                        IntPtr sub;
                        if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, TelemetrySubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out sub) == 0) {
                            RegCloseKey(hKey);
                            hKey = sub;
                            watchingParent = false;
                            PollTelemetrySnapshot();
                            continue;
                        }
                    }

                    ReceiveBatteryRead();
                    ReceiveDockPairing();
                    PublishPlacementIfReady();
                    if (pending != null) {
                        if (pending.Dock == candidate) pending.BleLevel = bleLevel;
                        if (pending.BleLevel.HasValue || clock.ElapsedMilliseconds - pending.Since >= 250) {
                            PublishMove(pending);
                            pending = null;
                        }
                    }

                    int waitMs = ComputeNextTimeoutMs();
                    if (!armed) {
                        // Only happens if QcomAudio service registry key itself doesn't exist yet.
                        Thread.Sleep(waitMs == Timeout.Infinite ? 5000 : Math.Min(waitMs, 5000));
                    } else {
                        // Zero-polling kernel wait: wakes immediately when QcomAudio.sys updates SampleV1,
                        // or at the exact pending transition deadline when one is active.
                        regEvent.WaitOne(waitMs);
                    }
                }
            } finally {
                StopBatteryRead();
                if (pairProcess != null) {
                    try { if (!pairProcess.HasExited) pairProcess.Kill(); } catch { }
                    try { pairProcess.Dispose(); } catch { }
                    pairProcess = null;
                }
                if (hKey != IntPtr.Zero) RegCloseKey(hKey);
            }
        }
    }

    static int Main(string[] args) {
        string penAddr = null;
        string replay = null;
        bool checkNotification = false;

        for (int i = 0; i < args.Length; i++) {
            string a = args[i];
            if ((a == "--pen-address" || a == "-PenAddress") && i + 1 < args.Length) {
                penAddr = args[++i];
            } else if ((a == "--replay" || a == "-ReplayFile") && i + 1 < args.Length) {
                replay = args[++i];
            } else if (a == "--check-notification" || a == "-CheckNotification") {
                checkNotification = true;
            }
        }

        EnsureAumid();
        if (checkNotification) {
            string res = SendPenToast("焦点笔", "通知通道测试", true, false);
            if (res != null) Console.WriteLine(res);
            return 0;
        }

        string dir = AppDomain.CurrentDomain.BaseDirectory;
        var watcher = new M80pPenDock(dir, penAddr, replay);
        if (!string.IsNullOrEmpty(replay)) {
            foreach (string line in File.ReadAllLines(replay)) {
                watcher.ReadSampleLine(line);
            }
            if (watcher.pending != null) watcher.PublishMove(watcher.pending);
            return 0;
        }

        bool created;
        using (var mutex = new Mutex(true, @"Local\Sheng.M80p.PenDock", out created)) {
            if (!created) return 0;
            watcher.RunEventLoop();
        }
        return 0;
    }
}
