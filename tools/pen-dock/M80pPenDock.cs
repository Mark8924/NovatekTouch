using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Notifications;

// Event-driven Xiaomi Focus Pen dock / charging / placement watcher.
// Zero polling: blocks on RegNotifyChangeKeyValue for QcomAudio\PenTelemetry (SampleV1)
// and in-process BLE GATT Battery Service (0x180F / 0x2A19) ValueChanged notifications.
class M80pPenDock {
    const string AppId = "Sheng.M80p.PenDock";
    const string TelemetrySubKey = @"SYSTEM\CurrentControlSet\Services\QcomAudio\PenTelemetry";
    const string ParentSubKey    = @"SYSTEM\CurrentControlSet\Services\QcomAudio";
    const string StateSubKey     = @"Software\Sheng\PenDock";
    const uint KEY_QUERY_VALUE   = 0x0001;
    const uint KEY_NOTIFY        = 0x0010;
    const uint REG_NOTIFY_CHANGE_NAME     = 0x00000001;
    const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

    static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));
    static readonly Guid BatteryServiceUuid = new Guid("0000180f-0000-1000-8000-00805f9b34fb");
    static readonly Guid BatteryLevelUuid   = new Guid("00002a19-0000-1000-8000-00805f9b34fb");

    static readonly Regex SampleLineRx = new Regex(
        @"^\[PEN\] valid=(\d+) iout=(\d+) vout=(\d+) soc=(\d+) hall3=(\d+) hall4=(\d+) ss=(\d+) err=(\d+)\s*$",
        RegexOptions.Compiled);
    static readonly Regex FocusPenIdRx = new Regex(
        @"VID&010022_PID&4D80(?:_REV&[0-9A-Fa-f]{4})?_([0-9A-Fa-f]{12})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly Regex BthleDevRx = new Regex(
        @"^DEV_([0-9A-Fa-f]{12})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);
    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(IntPtr hKey);
    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(IntPtr hKey, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint notifyFilter, IntPtr hEvent, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
    [DllImport("kernelbase.dll")]
    static extern void QueryInterruptTime(out ulong interruptTime);

    sealed class PendingMove {
        public string Dock;
        public int? Level;
        public int? BleLevel;
        public int? CachedLevel;
        public DateTime? CachedAt;
        public bool Powered;
        public long Since;
        public int MaxWaitMs;
    }

    sealed class PlacementWindow {
        public int Count;
        public long Last;
        public long Start;
    }

    readonly string baseDir;
    readonly string replayFile;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly PlacementWindow placement = new PlacementWindow();
    readonly AutoResetEvent bleEvent = new AutoResetEvent(false);
    readonly object bleLock = new object();

    string penAddress;
    ulong? penMac;
    int? lastLevel;
    DateTime? lastLevelAt;
    string stable = "";
    string candidate = "";
    int count;
    int powered;
    PendingMove pending;
    Process pairProcess;
    long pairStarted;

    // In-process BLE battery state (protected by bleLock)
    BluetoothLEDevice bleDevice;
    GattDeviceService bleBatterySvc;
    GattCharacteristic bleBatteryChar;
    bool bleSubscribed;
    bool bleReadInFlight;
    long bleReadStarted;
    int? bleLevel;
    long bleLevelAtMs = -1;

    bool placementReported;
    long nextLevelCheck;
    bool hasPlacementInfo;
    int? placementKnownLevel;
    ulong? lastStamp;
    bool seededStartup;

    // Track last published Attach toast so post-snap Qi charging status can silently enrich it
    long lastAttachToastAt = -1;
    string lastAttachChargeTag = "";
    int? lastAttachLevel;

    M80pPenDock(string dir, string addr, string replay) {
        baseDir = dir;
        replayFile = replay;
        if (string.IsNullOrEmpty(replay)) {
            LoadPersistedBattery();
        }
        SetPenAddress(addr);
        if (string.IsNullOrEmpty(penAddress) && string.IsNullOrEmpty(replay)) {
            SetPenAddress(DiscoverPairedFocusPenAddress());
        }
    }

    void SetPenAddress(string addr) {
        if (string.IsNullOrWhiteSpace(addr)) return;
        string clean = addr.Replace(":", "").Replace("-", "").Trim().ToUpperInvariant();
        ulong parsed;
        if (clean.Length == 12 && ulong.TryParse(clean, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed)) {
            penAddress = clean;
            penMac = parsed;
        }
    }

    static string DiscoverPairedFocusPenAddress() {
        // 1. Check Enum\HID and Enum\BTHLEDevice for VID&010022_PID&4D80 (Xiaomi Focus Pen M80p)
        string[] roots = {
            @"SYSTEM\CurrentControlSet\Enum\HID",
            @"SYSTEM\CurrentControlSet\Enum\BTHLEDevice"
        };
        foreach (string rootPath in roots) {
            try {
                using (var root = Registry.LocalMachine.OpenSubKey(rootPath)) {
                    if (root == null) continue;
                    foreach (string sub in root.GetSubKeyNames()) {
                        var m = FocusPenIdRx.Match(sub);
                        if (m.Success) return m.Groups[1].Value.ToUpperInvariant();
                    }
                }
            } catch { }
        }
        // 2. Fallback: Enum\BTHLE\DEV_<12HEX> with FriendlyName containing "Xiaomi Focus Pen"
        try {
            using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\BTHLE")) {
                if (root != null) {
                    foreach (string dev in root.GetSubKeyNames()) {
                        var m = BthleDevRx.Match(dev);
                        if (!m.Success) continue;
                        using (var devKey = root.OpenSubKey(dev)) {
                            if (devKey == null) continue;
                            foreach (string inst in devKey.GetSubKeyNames()) {
                                using (var ik = devKey.OpenSubKey(inst)) {
                                    string fn = ik != null ? (ik.GetValue("FriendlyName") as string) : null;
                                    if (!string.IsNullOrEmpty(fn) && fn.IndexOf("Focus Pen", StringComparison.OrdinalIgnoreCase) >= 0) {
                                        return m.Groups[1].Value.ToUpperInvariant();
                                    }
                                }
                            }
                        }
                    }
                }
            }
        } catch { }
        return null;
    }

    void LoadPersistedBattery() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(StateSubKey)) {
                if (k == null) return;
                object lvObj = k.GetValue("LastLevel");
                object utcObj = k.GetValue("LastLevelUtc");
                if (lvObj is int && (int)lvObj >= 0 && (int)lvObj <= 100 && utcObj is string) {
                    DateTime utc;
                    if (DateTime.TryParse((string)utcObj, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out utc)) {
                        // Ignore persisted battery older than 7 days
                        if ((DateTime.UtcNow - utc.ToUniversalTime()).TotalDays <= 7.0) {
                            lastLevel = (int)lvObj;
                            lastLevelAt = utc.ToLocalTime();
                        }
                    }
                }
            }
        } catch { }
    }

    void SavePersistedBattery(int level, DateTime at) {
        if (!string.IsNullOrEmpty(replayFile)) return;
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(StateSubKey)) {
                if (k != null) {
                    k.SetValue("LastLevel", level, RegistryValueKind.DWord);
                    k.SetValue("LastLevelUtc", at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture), RegistryValueKind.String);
                }
            }
        } catch { }
    }

    void RecordBatteryLevel(int lv, bool fromBle) {
        if (lv < 0 || lv > 100) return;
        DateTime nowWall = DateTime.Now;
        long nowMs = clock.ElapsedMilliseconds;
        lock (bleLock) {
            if (fromBle) {
                bleLevel = lv;
                bleLevelAtMs = nowMs;
            }
            lastLevel = lv;
            lastLevelAt = nowWall;
        }
        SavePersistedBattery(lv, nowWall);
    }

    static Task<T> AwaitWinRt<T>(IAsyncOperation<T> op) {
        var tcs = new TaskCompletionSource<T>();
        op.Completed = (sender, status) => {
            try { tcs.TrySetResult(sender.GetResults()); }
            catch (Exception e) { tcs.TrySetException(e); }
        };
        return tcs.Task;
    }

    void DisposeBleObjects() {
        lock (bleLock) {
            if (bleBatteryChar != null) {
                try { bleBatteryChar.ValueChanged -= OnBleBatteryValueChanged; } catch { }
                bleBatteryChar = null;
            }
            if (bleBatterySvc != null) {
                try { bleBatterySvc.Dispose(); } catch { }
                bleBatterySvc = null;
            }
            if (bleDevice != null) {
                try { bleDevice.ConnectionStatusChanged -= OnBleConnectionStatusChanged; } catch { }
                try { bleDevice.Dispose(); } catch { }
                bleDevice = null;
            }
            bleSubscribed = false;
        }
    }

    void OnBleBatteryValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args) {
        try {
            var buf = args.CharacteristicValue;
            if (buf != null && buf.Length >= 1) {
                using (var dr = DataReader.FromBuffer(buf)) {
                    byte lv = dr.ReadByte();
                    if (lv <= 100) {
                        RecordBatteryLevel(lv, true);
                        bleEvent.Set();
                    }
                }
            }
        } catch { }
    }

    void OnBleConnectionStatusChanged(BluetoothLEDevice sender, object args) {
        try {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected) {
                StartBatteryRead(false);
            }
        } catch { }
    }

    void StartBatteryRead(bool uncached) {
        if (!string.IsNullOrEmpty(replayFile)) return;
        if (!penMac.HasValue) {
            SetPenAddress(DiscoverPairedFocusPenAddress());
            if (!penMac.HasValue) return;
        }
        ulong mac = penMac.Value;
        lock (bleLock) {
            if (bleReadInFlight) return;
            bleReadInFlight = true;
            bleReadStarted = clock.ElapsedMilliseconds;
        }
        Task.Run(async () => {
            try {
                await ReadBleBatteryCoreAsync(mac, uncached).ConfigureAwait(false);
            } catch {
                // Re-open on next attempt if GATT handle went stale
                DisposeBleObjects();
            } finally {
                lock (bleLock) { bleReadInFlight = false; }
                bleEvent.Set();
            }
        });
    }

    async Task<int?> ReadBleBatteryCoreAsync(ulong mac, bool uncached) {
        BluetoothLEDevice dev;
        GattCharacteristic ch;
        bool needSub;
        lock (bleLock) {
            dev = bleDevice;
            ch = bleBatteryChar;
            needSub = !bleSubscribed;
        }
        if (dev == null) {
            dev = await AwaitWinRt(BluetoothLEDevice.FromBluetoothAddressAsync(mac, BluetoothAddressType.Public)).ConfigureAwait(false);
            if (dev == null) return null;
            dev.ConnectionStatusChanged += OnBleConnectionStatusChanged;
            lock (bleLock) { bleDevice = dev; }
        }
        if (ch == null) {
            var mode = uncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
            var svcs = await AwaitWinRt(dev.GetGattServicesForUuidAsync(BatteryServiceUuid, mode)).ConfigureAwait(false);
            if ((svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0) && !uncached) {
                svcs = await AwaitWinRt(dev.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Uncached)).ConfigureAwait(false);
            }
            if (svcs.Status != GattCommunicationStatus.Success || svcs.Services.Count == 0) return null;
            var svc = svcs.Services[0];
            for (int i = 1; i < svcs.Services.Count; i++) svcs.Services[i].Dispose();
            var chs = await AwaitWinRt(svc.GetCharacteristicsForUuidAsync(BatteryLevelUuid, mode)).ConfigureAwait(false);
            if ((chs.Status != GattCommunicationStatus.Success || chs.Characteristics.Count == 0) && !uncached) {
                chs = await AwaitWinRt(svc.GetCharacteristicsForUuidAsync(BatteryLevelUuid, BluetoothCacheMode.Uncached)).ConfigureAwait(false);
            }
            if (chs.Status != GattCommunicationStatus.Success || chs.Characteristics.Count == 0) {
                svc.Dispose();
                return null;
            }
            ch = chs.Characteristics[0];
            lock (bleLock) {
                bleBatterySvc = svc;
                bleBatteryChar = ch;
            }
        }

        // First grab cached value immediately (~5ms) so we always have a fallback even if uncached times out
        if (!uncached) {
            var rCached = await AwaitWinRt(ch.ReadValueAsync(BluetoothCacheMode.Cached)).ConfigureAwait(false);
            if (rCached.Status == GattCommunicationStatus.Success && rCached.Value != null && rCached.Value.Length >= 1) {
                using (var dr = DataReader.FromBuffer(rCached.Value)) {
                    byte lv = dr.ReadByte();
                    if (lv <= 100) RecordBatteryLevel(lv, true);
                }
            }
        }

        // Subscribe to Notify once so Windows delivers battery changes automatically with zero polling
        if (needSub && (ch.CharacteristicProperties & GattCharacteristicProperties.Notify) != 0) {
            try {
                ch.ValueChanged += OnBleBatteryValueChanged;
                var st = await AwaitWinRt(ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify)).ConfigureAwait(false);
                lock (bleLock) { bleSubscribed = (st == GattCommunicationStatus.Success); }
            } catch { }
        }

        var readMode = uncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
        var read = await AwaitWinRt(ch.ReadValueAsync(readMode)).ConfigureAwait(false);
        if (read.Status == GattCommunicationStatus.Success && read.Value != null && read.Value.Length >= 1) {
            using (var dr = DataReader.FromBuffer(read.Value)) {
                byte lv = dr.ReadByte();
                if (lv <= 100) {
                    RecordBatteryLevel(lv, true);
                    return (int)lv;
                }
            }
        }
        return null;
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

    static string SendPenToast(string title, string detail, bool silent, bool longBanner, string tag = "DockState", bool replacePrior = true) {
        try {
            var doc = new XmlDocument();
            doc.LoadXml("<toast><visual><binding template=\"ToastGeneric\"><text></text><text></text></binding></visual></toast>");
            if (longBanner) doc.DocumentElement.SetAttribute("duration", "long");
            var texts = doc.GetElementsByTagName("text");
            texts.Item(0).InnerText = title;
            texts.Item(1).InnerText = detail;
            var toast = new ToastNotification(doc);
            toast.SuppressPopup = silent;
            toast.Tag = tag;
            toast.Group = "PenDock";
            var notifier = ToastNotificationManager.CreateToastNotifier(AppId);
            if (replacePrior && !silent) {
                try { ToastNotificationManager.History.Remove(tag, "PenDock", AppId); } catch { }
            }
            notifier.Show(toast);
            if (silent && tag != "DockState") {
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

    void StartDockPairing(string dock) {
        if (!string.IsNullOrEmpty(replayFile)) {
            Console.WriteLine("Pairing trigger: " + dock);
            return;
        }
        // Only run FindFocusPen auto-pairing when NO paired Focus Pen exists yet, OR if BLE isn't connected.
        if (!penMac.HasValue) SetPenAddress(DiscoverPairedFocusPenAddress());
        lock (bleLock) {
            if (bleDevice != null && bleDevice.ConnectionStatus == BluetoothConnectionStatus.Connected) return;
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
        } else {
            if (pairProcess.ExitCode == 7) {
                SendPenToast("发现多支焦点笔", "请运行 Pair-FocusPen.bat 选择要配对的笔。", false, false, "MultiPen", true);
            } else if (pairProcess.ExitCode == 0 && !penMac.HasValue) {
                SetPenAddress(DiscoverPairedFocusPenAddress());
                if (penMac.HasValue) StartBatteryRead(false);
            }
        }
        try { pairProcess.Dispose(); } catch { }
        pairProcess = null;
    }

    void GetBleSnapshot(out int? curBle, out long curBleAgeMs, out bool inFlight, out int? curLast, out DateTime? curLastAt) {
        long now = clock.ElapsedMilliseconds;
        lock (bleLock) {
            curBle = bleLevel;
            curBleAgeMs = bleLevelAtMs >= 0 ? (now - bleLevelAtMs) : long.MaxValue;
            inFlight = bleReadInFlight;
            curLast = lastLevel;
            curLastAt = lastLevelAt;
        }
    }

    void PublishMove(PendingMove move) {
        int? curBle, curLast;
        DateTime? curLastAt;
        long bleAgeMs;
        bool inFlight;
        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt);

        int? level = move.Level ?? move.BleLevel;
        if (!level.HasValue && curBle.HasValue && bleAgeMs < 15 * 60 * 1000) {
            level = curBle;
        }
        string battery;
        if (level.HasValue) {
            if (move.Level.HasValue) RecordBatteryLevel(level.Value, false);
            battery = "电量 " + level.Value + "%";
        } else {
            int? cached = move.CachedLevel ?? curLast;
            DateTime? cachedAt = move.CachedAt ?? curLastAt;
            if (cached.HasValue && cachedAt.HasValue) {
                battery = "上次电量 " + cached.Value + "%（" + cachedAt.Value.ToString("MM-dd HH:mm") + "）";
            } else {
                battery = "电量暂不可用";
            }
        }
        string title = move.Dock == "Detached" ? "焦点笔已取下" : "焦点笔已吸附";
        string charge = "";
        if (move.Dock != "Detached") {
            if (level == 100) charge = "  已充满";
            else if (move.Powered && level.HasValue && level.Value < 100) charge = "  正在充电";
            lastAttachToastAt = clock.ElapsedMilliseconds;
            lastAttachChargeTag = charge;
            lastAttachLevel = level;
        } else {
            lastAttachToastAt = -1;
            lastAttachChargeTag = "";
            lastAttachLevel = null;
        }
        if (!string.IsNullOrEmpty(replayFile)) {
            Console.WriteLine(title + " | " + battery + charge);
        } else {
            SendPenToast(title, battery + charge, false, false, "DockState", true);
        }
    }

    void PublishPlacementIfReady() {
        long now = clock.ElapsedMilliseconds;
        if (hasPlacementInfo && !placementReported && placement.Count >= 2 &&
            now - placement.Start >= 6000 && now - placement.Last <= 1500) {
            int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight;
            GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt);
            int? known = placementKnownLevel ?? curLast;
            string title = "焦点笔可能未放好";
            string battery = known.HasValue ? ("电量 " + known.Value + "%") : "电量暂不可用";
            string detail = battery + "  请调整笔的位置，对准充电区";
            if (!string.IsNullOrEmpty(replayFile)) {
                Console.WriteLine(title + " | " + detail);
            } else {
                SendPenToast(title, detail, false, true, "DockState", true);
            }
            placementReported = true;
            stable = "Offset";
        }
    }

    void ReadSampleValues(int valid, uint iout, uint vout, uint soc, int hall3, int hall4, uint ss, int err, bool seedOnly = false) {
        string dock = GetPenPlacement(valid, hall3, hall4, err);
        bool offsetPen = dock == "Offset";
        bool coilOff = (valid & 3) == 3 && iout == 0 && vout == 0;
        if (dock == "Unknown") dock = null;

        int? level = null;
        if (dock == "Attached" && (valid & 68) == 68 && err == 0 && soc <= 100) {
            level = (int)soc;
            RecordBatteryLevel(level.Value, false);
        }
        if (seedOnly) {
            if (dock == "Attached" || dock == "Detached") {
                stable = dock;
                candidate = dock;
                count = 2;
            }
            if (level.HasValue && level.Value < 100 && (valid & 3) == 3 && iout > 0 && vout > 0) powered = 1;
            return;
        }

        bool changed = dock != candidate;
        if (dock != null && !changed) count++;
        else { candidate = dock; count = 1; }

        if (level.HasValue && level.Value < 100 && (valid & 3) == 3 && iout > 0 && vout > 0) powered++;
        else powered = 0;

        int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight;
        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt);

        if (changed) {
            if (pending != null && pending.Dock == "Attached" && dock != "Attached") pending = null;
            nextLevelCheck = clock.ElapsedMilliseconds + 4000;
            if (!string.IsNullOrEmpty(stable) && dock != null && stable != dock && !level.HasValue) {
                StartBatteryRead(true);
            }
        }

        // Unambiguous Hall state transitions confirm in 1 sample for instant attach/detach response.
        bool cleanHallTransition = (dock == "Detached") || (dock == "Attached");
        int requiredSamples = cleanHallTransition ? 1 : 2;

        if (dock != null && dock != "Offset" && count >= requiredSamples && stable != dock) {
            if (pending != null) { PublishMove(pending); pending = null; }
            if (!string.IsNullOrEmpty(stable)) {
                StartDockPairing(dock);
                bool hasFreshBattery = level.HasValue || (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) || curLast.HasValue;
                pending = new PendingMove {
                    Dock = dock,
                    Level = level,
                    BleLevel = (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) ? curBle : null,
                    CachedLevel = curLast,
                    CachedAt = curLastAt,
                    Powered = powered >= 1,
                    Since = clock.ElapsedMilliseconds,
                    // If we already have fresh battery, allow brief 300ms for live uncached/Qi SOC;
                    // if no battery is known at all yet, wait up to 1500ms for live BLE GATT read!
                    MaxWaitMs = hasFreshBattery ? 300 : 1500
                };
            }
            stable = dock;
            placementReported = false;
        }

        if (pending != null && pending.Dock == dock) {
            if (level.HasValue) pending.Level = level;
            pending.Powered = powered >= 1;
            if (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) pending.BleLevel = curBle;
            bool detachReady = dock == "Detached" && pending.BleLevel.HasValue;
            bool attachReady = dock == "Attached" && (level == 100 || pending.Powered);
            if (detachReady || attachReady) {
                PublishMove(pending);
                pending = null;
            }
        } else if (string.IsNullOrEmpty(replayFile) && dock == "Attached" && stable == "Attached" &&
                   lastAttachToastAt >= 0 && clock.ElapsedMilliseconds - lastAttachToastAt <= 6000 &&
                   level.HasValue) {
            // Silently enrich the just-shown Attach notification once Qi charger reports charging/full!
            string newCharge = level.Value == 100 ? "  已充满" : (powered >= 1 ? "  正在充电" : "");
            if (newCharge != lastAttachChargeTag || lastAttachLevel != level) {
                lastAttachChargeTag = newCharge;
                lastAttachLevel = level;
                SendPenToast("焦点笔已吸附", "电量 " + level.Value + "%" + newCharge, true, false, "DockState", false);
            }
        }

        long now = clock.ElapsedMilliseconds;
        int? known = level ?? ((curBle.HasValue && bleAgeMs < 60000) ? curBle : null);
        bool attachedIdle = dock == "Attached" && coilOff;
        if ((attachedIdle || offsetPen) && !known.HasValue && now >= nextLevelCheck && !placementReported) {
            nextLevelCheck = now + 15000;
            StartBatteryRead(true);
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

    static bool TryReadSampleV1(out ulong stamp, out int valid, out uint iout, out uint vout, out uint soc, out int hall3, out int hall4, out uint ss, out int err) {
        stamp = 0; valid = 0; iout = vout = soc = ss = 0; hall3 = hall4 = err = 0;
        try {
            object raw = Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + TelemetrySubKey, "SampleV1", null);
            byte[] buf = raw as byte[];
            if (buf == null || buf.Length != 40) return false;
            stamp = BitConverter.ToUInt64(buf, 0);
            valid = (int)BitConverter.ToUInt32(buf, 8);
            iout  = BitConverter.ToUInt32(buf, 12);
            vout  = BitConverter.ToUInt32(buf, 16);
            soc   = BitConverter.ToUInt32(buf, 20);
            hall3 = (int)BitConverter.ToUInt32(buf, 24);
            hall4 = (int)BitConverter.ToUInt32(buf, 28);
            ss    = BitConverter.ToUInt32(buf, 32);
            err   = (int)BitConverter.ToUInt32(buf, 36);
            return true;
        } catch {
            return false;
        }
    }

    void PollTelemetrySnapshot(bool isStartupSeed = false) {
        ulong stamp; int valid, hall3, hall4, err; uint iout, vout, soc, ss;
        if (!TryReadSampleV1(out stamp, out valid, out iout, out vout, out soc, out hall3, out hall4, out ss, out err)) return;
        ulong? prev = lastStamp;
        lastStamp = stamp;
        if (isStartupSeed) {
            bool fresh = false;
            try {
                ulong now100ns;
                QueryInterruptTime(out now100ns);
                fresh = (now100ns >= stamp && (now100ns - stamp) < 300000000UL); // < 30s old
            } catch { fresh = (valid != 0); }
            if (fresh && valid != 0) {
                seededStartup = true;
                ReadSampleValues(valid, iout, vout, soc, hall3, hall4, ss, err, true);
            }
            return;
        }
        if (!prev.HasValue || stamp == prev.Value) return;
        ReadSampleValues(valid, iout, vout, soc, hall3, hall4, ss, err, false);
    }

    int ComputeNextTimeoutMs() {
        long now = clock.ElapsedMilliseconds;
        int minWait = Timeout.Infinite;
        Action<long> consider = delegate(long ms) {
            int clamped = ms <= 0 ? 25 : (ms > int.MaxValue ? int.MaxValue : (int)ms);
            if (minWait == Timeout.Infinite || clamped < minWait) minWait = clamped;
        };
        if (pending != null) {
            consider(pending.MaxWaitMs - (now - pending.Since));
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
        PowerModeChangedEventHandler powerCb = delegate(object s, PowerModeChangedEventArgs e) {
            if (e.Mode == PowerModes.Resume) {
                DisposeBleObjects();
                StartBatteryRead(false);
            }
        };
        SystemEvents.PowerModeChanged += powerCb;

        using (var regEvent = new AutoResetEvent(false)) {
            IntPtr hKey = IntPtr.Zero;
            bool watchingParent = false;
            WaitHandle[] waitHandles = { regEvent, bleEvent };
            try {
                // Seed initial dock state if SampleV1 is fresh, and warm BLE battery cache + Notify subscription immediately!
                PollTelemetrySnapshot(true);
                StartBatteryRead(false);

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

                    // Always read AFTER arming notification so a concurrent write is never lost.
                    if (!watchingParent) {
                        PollTelemetrySnapshot(false);
                    } else {
                        IntPtr sub;
                        if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, TelemetrySubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out sub) == 0) {
                            RegCloseKey(hKey);
                            hKey = sub;
                            watchingParent = false;
                            PollTelemetrySnapshot(!seededStartup);
                            continue;
                        }
                    }

                    ReceiveDockPairing();
                    PublishPlacementIfReady();
                    if (pending != null) {
                        int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight;
                        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt);
                        if (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) pending.BleLevel = curBle;
                        bool liveBleArrived = curBle.HasValue && bleAgeMs < 5000 && !inFlight;
                        bool timedOut = (clock.ElapsedMilliseconds - pending.Since) >= pending.MaxWaitMs;
                        if (liveBleArrived || timedOut || (!inFlight && pending.BleLevel.HasValue && (clock.ElapsedMilliseconds - pending.Since) >= 120)) {
                            PublishMove(pending);
                            pending = null;
                        }
                    }

                    int waitMs = ComputeNextTimeoutMs();
                    if (!armed) {
                        bleEvent.WaitOne(waitMs == Timeout.Infinite ? 5000 : Math.Min(waitMs, 5000));
                    } else {
                        // Zero-polling kernel wait: wakes immediately on QcomAudio SampleV1 update or BLE battery completion.
                        WaitHandle.WaitAny(waitHandles, waitMs);
                    }
                }
            } finally {
                SystemEvents.PowerModeChanged -= powerCb;
                DisposeBleObjects();
                if (pairProcess != null) {
                    try { if (!pairProcess.HasExited) pairProcess.Kill(); } catch { }
                    try { pairProcess.Dispose(); } catch { }
                    pairProcess = null;
                }
                if (hKey != IntPtr.Zero) RegCloseKey(hKey);
            }
        }
    }

    int RunDiag() {
        Console.WriteLine("PenAddress(auto/cli)=" + (penAddress ?? "NONE"));
        ulong stamp; int valid, hall3, hall4, err; uint iout, vout, soc, ss;
        if (TryReadSampleV1(out stamp, out valid, out iout, out vout, out soc, out hall3, out hall4, out ss, out err)) {
            Console.WriteLine("SampleV1: stamp={0} valid={1} iout={2} vout={3} soc={4} hall3={5} hall4={6} ss={7} err={8} placement={9}",
                stamp, valid, iout, vout, soc, hall3, hall4, ss, err, GetPenPlacement(valid, hall3, hall4, err));
        } else {
            Console.WriteLine("SampleV1: MISSING");
        }
        if (penMac.HasValue) {
            var sw = Stopwatch.StartNew();
            int? c = ReadBleBatteryCoreAsync(penMac.Value, false).GetAwaiter().GetResult();
            long t1 = sw.ElapsedMilliseconds;
            sw.Restart();
            int? u = ReadBleBatteryCoreAsync(penMac.Value, true).GetAwaiter().GetResult();
            long t2 = sw.ElapsedMilliseconds;
            Console.WriteLine("BLE Cached={0}% ({1}ms) Uncached={2}% ({3}ms) Subscribed={4}",
                c.HasValue ? c.Value.ToString() : "null", t1,
                u.HasValue ? u.Value.ToString() : "null", t2, bleSubscribed);
            DisposeBleObjects();
        }
        Console.WriteLine("PersistedLastLevel={0}", lastLevel.HasValue ? (lastLevel.Value + "%") : "null");
        return 0;
    }

    static int Main(string[] args) {
        string penAddr = null;
        string replay = null;
        bool checkNotification = false;
        bool diag = false;

        for (int i = 0; i < args.Length; i++) {
            string a = args[i];
            if ((a == "--pen-address" || a == "-PenAddress") && i + 1 < args.Length) {
                penAddr = args[++i];
            } else if ((a == "--replay" || a == "-ReplayFile") && i + 1 < args.Length) {
                replay = args[++i];
            } else if (a == "--check-notification" || a == "-CheckNotification") {
                checkNotification = true;
            } else if (a == "--diag") {
                diag = true;
            }
        }

        EnsureAumid();
        if (checkNotification) {
            string res = SendPenToast("焦点笔", "通知通道测试", true, false, Guid.NewGuid().ToString("N").Substring(0, 16), false);
            if (res != null) Console.WriteLine(res);
            return 0;
        }

        string dir = AppDomain.CurrentDomain.BaseDirectory;
        var watcher = new M80pPenDock(dir, penAddr, replay);
        if (diag) return watcher.RunDiag();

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
