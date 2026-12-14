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
        public int Generation;
        public string PenAddress;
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
    readonly bool explicitPenAddress;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly PlacementWindow placement = new PlacementWindow();
    readonly AutoResetEvent bleEvent = new AutoResetEvent(false);
    readonly object bleLock = new object();
    readonly object addrRefreshLock = new object();
    readonly object persistLock = new object();

    string penAddress;
    ulong? penMac;
    int bleGeneration;
    long batteryWriteSeq;
    long persistedWriteSeq;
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
    int placementKnownGen;
    string placementKnownAddr;
    ulong? lastStamp;
    bool seededStartup;

    // Track last published Attach toast so post-snap Qi charging status can silently enrich it
    long lastAttachToastAt = -1;
    string lastAttachChargeTag = "";
    int? lastAttachLevel;

    static bool TryParsePenAddress(string addr, out string clean, out ulong parsed) {
        clean = null;
        parsed = 0;
        if (string.IsNullOrWhiteSpace(addr)) return false;
        string trimmed = addr.Trim();
        // Accept ONLY canonical 12-hex, AA:BB:CC:DD:EE:FF, or AA-BB-CC-DD-EE-FF formats before normalizing.
        if (!Regex.IsMatch(trimmed, @"^([0-9A-Fa-f]{12}|[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(-[0-9A-Fa-f]{2}){5})$")) {
            return false;
        }
        string c = trimmed.Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (c.Length == 12 && ulong.TryParse(c, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed)) {
            clean = c;
            return true;
        }
        return false;
    }

    M80pPenDock(string dir, string addr, bool hasExplicitAddr, string replay) {
        baseDir = dir;
        replayFile = replay;
        if (hasExplicitAddr) {
            if (!SetPenAddress(addr)) {
                throw new ArgumentException("Invalid --pen-address (expected 12 hex digits): " + (addr ?? "<missing>"));
            }
            explicitPenAddress = true;
        } else {
            explicitPenAddress = false;
        }
        if (!explicitPenAddress && string.IsNullOrEmpty(penAddress) && string.IsNullOrEmpty(replay)) {
            SetPenAddress(LoadPersistedPenAddress());
        }
        if (!explicitPenAddress && string.IsNullOrEmpty(penAddress) && string.IsNullOrEmpty(replay)) {
            SetPenAddress(DiscoverPairedFocusPenAddress());
        }
        if (string.IsNullOrEmpty(replay)) {
            LoadPersistedBattery();
        }
    }

    static string LoadPersistedPenAddress() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(StateSubKey)) {
                if (k != null) return k.GetValue("PenAddress") as string;
            }
        } catch { }
        return null;
    }

    bool SetPenAddress(string addr) {
        string clean;
        ulong parsed;
        if (!TryParsePenAddress(addr, out clean, out parsed)) return false;
        lock (bleLock) {
            penAddress = clean;
            penMac = parsed;
        }
        return true;
    }

    void SwitchPenAddress(string cleanAddr) {
        ulong parsed;
        if (!ulong.TryParse(cleanAddr, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed)) return;
        BluetoothLEDevice oldDev = null;
        GattDeviceService oldSvc = null;
        GattCharacteristic oldCh = null;
        bool changed = false;
        lock (bleLock) {
            if (string.Equals(cleanAddr, penAddress, StringComparison.OrdinalIgnoreCase)) return;
            changed = true;
            bleGeneration++;
            penAddress = cleanAddr;
            penMac = parsed;
            bleLevel = null;
            bleLevelAtMs = -1;
            lastLevel = null;
            lastLevelAt = null;
            bleReadInFlight = false;
            oldCh = bleBatteryChar; bleBatteryChar = null;
            oldSvc = bleBatterySvc; bleBatterySvc = null;
            oldDev = bleDevice; bleDevice = null;
            bleSubscribed = false;
        }
        if (changed) {
            DisposeDetachedBleObjects(oldDev, oldSvc, oldCh);
            LoadPersistedBattery();
        }
    }

    string RefreshPenAddressFromState() {
        if (explicitPenAddress) return "";
        lock (addrRefreshLock) {
            string persisted = LoadPersistedPenAddress();
            string clean;
            ulong parsed;
            if (TryParsePenAddress(persisted, out clean, out parsed)) {
                SwitchPenAddress(clean);
                return clean;
            }
            bool hasMac;
            lock (bleLock) { hasMac = penMac.HasValue; }
            if (!hasMac) {
                string discovered = DiscoverPairedFocusPenAddress();
                if (!string.IsNullOrWhiteSpace(discovered)) {
                    SwitchPenAddress(discovered);
                }
            }
            return "";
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
        lock (persistLock) {
            try {
                string curAddr;
                int gen;
                lock (bleLock) {
                    curAddr = penAddress;
                    gen = bleGeneration;
                }
                if (string.IsNullOrEmpty(curAddr)) return;
                using (var k = Registry.CurrentUser.OpenSubKey(StateSubKey)) {
                    if (k == null) return;
                    // Single atomic registry value ("ADDR|LEVEL|UTC_O") prevents torn reads across
                    // concurrent writers or process crashes during pen switches.
                    string snap = k.GetValue("LastBatterySnapshot") as string;
                    if (string.IsNullOrEmpty(snap)) return;
                    string[] parts = snap.Split('|');
                    if (parts.Length != 3) return;
                    if (!string.Equals(parts[0], curAddr, StringComparison.OrdinalIgnoreCase)) return;
                    int lv;
                    DateTime utc;
                    if (int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out lv) &&
                        lv >= 0 && lv <= 100 &&
                        DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out utc)) {
                        // Ignore persisted battery older than 7 days
                        if ((DateTime.UtcNow - utc.ToUniversalTime()).TotalDays <= 7.0) {
                            lock (bleLock) {
                                if (bleGeneration == gen) {
                                    lastLevel = lv;
                                    lastLevelAt = utc.ToLocalTime();
                                }
                            }
                        }
                    }
                }
            } catch { }
        }
    }

    void SavePersistedBattery(int level, DateTime at, string addrSnapshot, int expectedGen, long writeSeq) {
        if (!string.IsNullOrEmpty(replayFile) || string.IsNullOrEmpty(addrSnapshot)) return;
        lock (persistLock) {
            lock (bleLock) {
                if (bleGeneration != expectedGen || writeSeq < batteryWriteSeq) return;
            }
            if (writeSeq <= persistedWriteSeq) return;
            try {
                using (var k = Registry.CurrentUser.CreateSubKey(StateSubKey)) {
                    if (k != null) {
                        string snap = string.Format(
                            CultureInfo.InvariantCulture,
                            "{0}|{1}|{2}",
                            addrSnapshot,
                            level,
                            at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                        k.SetValue("LastBatterySnapshot", snap, RegistryValueKind.String);
                        persistedWriteSeq = writeSeq;
                    }
                }
            } catch { }
        }
    }

    void RecordBatteryLevel(int lv, bool fromBle, int? expectedGen = null) {
        if (lv < 0 || lv > 100) return;
        DateTime nowWall = DateTime.Now;
        long nowMs = clock.ElapsedMilliseconds;
        string addrSnapshot;
        int genSnapshot;
        long seqSnapshot;
        lock (bleLock) {
            if (expectedGen.HasValue && bleGeneration != expectedGen.Value) return;
            if (fromBle) {
                bleLevel = lv;
                bleLevelAtMs = nowMs;
            }
            lastLevel = lv;
            lastLevelAt = nowWall;
            addrSnapshot = penAddress;
            genSnapshot = bleGeneration;
            seqSnapshot = ++batteryWriteSeq;
        }
        SavePersistedBattery(lv, nowWall, addrSnapshot, genSnapshot, seqSnapshot);
    }

    static Task<T> AwaitWinRt<T>(IAsyncOperation<T> op) {
        var tcs = new TaskCompletionSource<T>();
        op.Completed = (sender, status) => {
            try { tcs.TrySetResult(sender.GetResults()); }
            catch (Exception e) { tcs.TrySetException(e); }
        };
        return tcs.Task;
    }

    void DisposeDetachedBleObjects(BluetoothLEDevice oldDev, GattDeviceService oldSvc, GattCharacteristic oldCh) {
        if (oldCh != null) {
            try { oldCh.ValueChanged -= OnBleBatteryValueChanged; } catch { }
        }
        if (oldSvc != null) {
            try { oldSvc.Dispose(); } catch { }
        }
        if (oldDev != null) {
            try { oldDev.ConnectionStatusChanged -= OnBleConnectionStatusChanged; } catch { }
            try { oldDev.Dispose(); } catch { }
        }
    }

    void DisposeBleObjects(int? expectedGen = null, bool invalidateGeneration = false) {
        BluetoothLEDevice oldDev = null;
        GattDeviceService oldSvc = null;
        GattCharacteristic oldCh = null;
        lock (bleLock) {
            if (expectedGen.HasValue && bleGeneration != expectedGen.Value) return;
            if (invalidateGeneration) {
                bleGeneration++;
                bleReadInFlight = false;
            }
            oldCh = bleBatteryChar; bleBatteryChar = null;
            oldSvc = bleBatterySvc; bleBatterySvc = null;
            oldDev = bleDevice; bleDevice = null;
            bleSubscribed = false;
        }
        DisposeDetachedBleObjects(oldDev, oldSvc, oldCh);
    }

    void OnBleBatteryValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args) {
        try {
            int gen;
            lock (bleLock) {
                if (!ReferenceEquals(sender, bleBatteryChar)) return;
                gen = bleGeneration;
            }
            var buf = args.CharacteristicValue;
            if (buf != null && buf.Length >= 1) {
                using (var dr = DataReader.FromBuffer(buf)) {
                    byte lv = dr.ReadByte();
                    if (lv <= 100) {
                        RecordBatteryLevel(lv, true, gen);
                        bleEvent.Set();
                    }
                }
            }
        } catch { }
    }

    void OnBleConnectionStatusChanged(BluetoothLEDevice sender, object args) {
        try {
            lock (bleLock) {
                if (!ReferenceEquals(sender, bleDevice)) return;
            }
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected) {
                StartBatteryRead(false);
            }
        } catch { }
    }

    void StartBatteryRead(bool uncached) {
        if (!string.IsNullOrEmpty(replayFile)) return;
        RefreshPenAddressFromState();
        ulong mac;
        int gen;
        lock (bleLock) {
            if (!penMac.HasValue || bleReadInFlight) return;
            mac = penMac.Value;
            gen = bleGeneration;
            bleReadInFlight = true;
            bleReadStarted = clock.ElapsedMilliseconds;
        }
        Task.Run(async () => {
            try {
                await ReadBleBatteryCoreAsync(mac, gen, uncached).ConfigureAwait(false);
            } catch {
                DisposeBleObjects(gen);
            } finally {
                lock (bleLock) {
                    if (bleGeneration == gen) bleReadInFlight = false;
                }
                bleEvent.Set();
            }
        });
    }

    async Task<int?> ReadBleBatteryCoreAsync(ulong mac, int gen, bool uncached) {
        BluetoothLEDevice dev;
        GattCharacteristic ch;
        bool needSub;
        lock (bleLock) {
            if (bleGeneration != gen) return null;
            dev = bleDevice;
            ch = bleBatteryChar;
            needSub = !bleSubscribed;
        }
        if (dev == null) {
            var newDev = await AwaitWinRt(BluetoothLEDevice.FromBluetoothAddressAsync(mac, BluetoothAddressType.Public)).ConfigureAwait(false);
            if (newDev == null) return null;
            bool accepted = false;
            lock (bleLock) {
                if (bleGeneration == gen && bleDevice == null) {
                    bleDevice = newDev;
                    accepted = true;
                } else if (bleGeneration == gen) {
                    dev = bleDevice;
                }
            }
            if (accepted) {
                newDev.ConnectionStatusChanged += OnBleConnectionStatusChanged;
                dev = newDev;
            } else {
                newDev.Dispose();
                if (dev == null) return null;
            }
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
            var newCh = chs.Characteristics[0];
            bool accepted = false;
            lock (bleLock) {
                if (bleGeneration == gen && bleBatteryChar == null) {
                    bleBatterySvc = svc;
                    bleBatteryChar = newCh;
                    accepted = true;
                } else if (bleGeneration == gen) {
                    ch = bleBatteryChar;
                }
            }
            if (accepted) {
                ch = newCh;
            } else {
                svc.Dispose();
                if (ch == null) return null;
            }
        }

        // First grab cached value immediately (~5ms) so we always have a fallback even if uncached times out
        if (!uncached) {
            var rCached = await AwaitWinRt(ch.ReadValueAsync(BluetoothCacheMode.Cached)).ConfigureAwait(false);
            if (rCached.Status == GattCommunicationStatus.Success && rCached.Value != null && rCached.Value.Length >= 1) {
                using (var dr = DataReader.FromBuffer(rCached.Value)) {
                    byte lv = dr.ReadByte();
                    if (lv <= 100) RecordBatteryLevel(lv, true, gen);
                }
            }
        }

        // Subscribe to Notify once so Windows delivers battery changes automatically with zero polling
        if (needSub && (ch.CharacteristicProperties & GattCharacteristicProperties.Notify) != 0) {
            try {
                ch.ValueChanged += OnBleBatteryValueChanged;
                var st = await AwaitWinRt(ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify)).ConfigureAwait(false);
                lock (bleLock) {
                    if (bleGeneration == gen) bleSubscribed = (st == GattCommunicationStatus.Success);
                }
            } catch { }
        }

        var readMode = uncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
        var read = await AwaitWinRt(ch.ReadValueAsync(readMode)).ConfigureAwait(false);
        if (read.Status == GattCommunicationStatus.Success && read.Value != null && read.Value.Length >= 1) {
            using (var dr = DataReader.FromBuffer(read.Value)) {
                byte lv = dr.ReadByte();
                if (lv <= 100) {
                    RecordBatteryLevel(lv, true, gen);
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
        // Capture persisted PenAddress ONCE and derive BOTH preferred address and --expected
        // CAS baseline from that exact same read (eliminating any two-read race window).
        string persistedSnap = RefreshPenAddressFromState();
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
        string curAddr;
        lock (bleLock) { curAddr = penAddress; }
        string args;
        if (explicitPenAddress) {
            args = "--dock-change-strict " + curAddr;
        } else {
            string preferredAddr = !string.IsNullOrEmpty(persistedSnap) ? persistedSnap : curAddr;
            string expectedFlag = string.IsNullOrEmpty(persistedSnap) ? " --expected-empty" : (" --expected " + persistedSnap);
            args = (!string.IsNullOrEmpty(preferredAddr) ? ("--dock-change " + preferredAddr) : "--dock-change") + expectedFlag;
        }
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
            } else if (pairProcess.ExitCode == 0) {
                RefreshPenAddressFromState();
                if (penMac.HasValue) StartBatteryRead(false);
            }
        }
        try { pairProcess.Dispose(); } catch { }
        pairProcess = null;
    }

    void GetBleSnapshot(out int? curBle, out long curBleAgeMs, out bool inFlight, out int? curLast, out DateTime? curLastAt, out int curGen, out string curAddr) {
        long now = clock.ElapsedMilliseconds;
        lock (bleLock) {
            curBle = bleLevel;
            curBleAgeMs = bleLevelAtMs >= 0 ? (now - bleLevelAtMs) : long.MaxValue;
            inFlight = bleReadInFlight;
            curLast = lastLevel;
            curLastAt = lastLevelAt;
            curGen = bleGeneration;
            curAddr = penAddress;
        }
    }

    void PublishMove(PendingMove move) {
        int? curBle, curLast;
        DateTime? curLastAt;
        long bleAgeMs;
        bool inFlight;
        int curGen;
        string curAddr;
        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt, out curGen, out curAddr);

        bool samePen = (move.Generation == curGen) &&
            string.Equals(move.PenAddress ?? "", curAddr ?? "", StringComparison.OrdinalIgnoreCase);
        int? moveQi = samePen ? move.Level : null;
        int? moveBle = samePen ? move.BleLevel : null;
        int? moveCached = samePen ? move.CachedLevel : null;
        DateTime? moveCachedAt = samePen ? move.CachedAt : null;
        bool movePowered = samePen && move.Powered;

        int? level = moveQi ?? moveBle;
        if (!level.HasValue && curBle.HasValue && bleAgeMs < 15 * 60 * 1000) {
            level = curBle;
        }
        string battery;
        if (level.HasValue) {
            // Do NOT re-record moveQi here: live Qi SOC is recorded once at sample arrival
            // when pen identity is confirmed, so publishing a pending move can never overwrite
            // a newer BLE battery reading.
            battery = "电量 " + level.Value + "%";
        } else {
            int? cached = moveCached ?? curLast;
            DateTime? cachedAt = moveCached.HasValue ? moveCachedAt : curLastAt;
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
            else if (movePowered && level.HasValue && level.Value < 100) charge = "  正在充电";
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
            if (string.IsNullOrEmpty(replayFile)) {
                // Refresh persisted manual pen selection before timer-driven placement warning so
                // a pen switch during the 6s delay never displays the previous pen's battery.
                RefreshPenAddressFromState();
            }
            int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight; int curGen; string curAddr;
            GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt, out curGen, out curAddr);
            bool samePlacementPen = (placementKnownGen == curGen) &&
                string.Equals(placementKnownAddr ?? "", curAddr ?? "", StringComparison.OrdinalIgnoreCase);
            int? known = (samePlacementPen ? placementKnownLevel : null) ??
                         ((curBle.HasValue && bleAgeMs < 60000) ? curBle : null) ??
                         curLast;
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
        // Refresh any manual pen selection BEFORE recording Qi battery or snapshotting BLE state.
        if (string.IsNullOrEmpty(replayFile)) {
            RefreshPenAddressFromState();
        }
        string dock = GetPenPlacement(valid, hall3, hall4, err);
        bool offsetPen = dock == "Offset";
        bool coilOff = (valid & 3) == 3 && iout == 0 && vout == 0;
        if (dock == "Unknown") dock = null;

        int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight; int curGen; string curAddr;
        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt, out curGen, out curAddr);
        int sampleGen = curGen;
        string sampleAddr = curAddr;

        int? level = null;
        if (dock == "Attached" && (valid & 68) == 68 && err == 0 && soc <= 100) {
            // The Qi charging coil telemetry reports SOC without a BLE MAC address. Use it ONLY for
            // the live dock/placement notification, and never persist it under penAddress (which could
            // misattribute a docked second pen's Qi level to a different BLE-connected pen).
            level = (int)soc;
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
                // Re-snapshot battery AFTER StartDockPairing -> RefreshPenAddressFromState so pen switches never leak stale battery or Qi SOC.
                GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt, out curGen, out curAddr);
                bool sameSamplePen = (curGen == sampleGen && string.Equals(curAddr ?? "", sampleAddr ?? "", StringComparison.OrdinalIgnoreCase));
                int? moveLevel = sameSamplePen ? level : null;
                bool movePowered = sameSamplePen && (powered >= 1);
                bool hasFreshBattery = moveLevel.HasValue || (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) || curLast.HasValue;
                pending = new PendingMove {
                    Dock = dock,
                    Generation = curGen,
                    PenAddress = curAddr,
                    Level = moveLevel,
                    BleLevel = (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) ? curBle : null,
                    CachedLevel = curLast,
                    CachedAt = curLastAt,
                    Powered = movePowered,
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
            if (pending.Generation != curGen || !string.Equals(pending.PenAddress ?? "", curAddr ?? "", StringComparison.OrdinalIgnoreCase)) {
                pending.Generation = curGen;
                pending.PenAddress = curAddr;
                pending.Level = null;
                pending.BleLevel = null;
                pending.CachedLevel = curLast;
                pending.CachedAt = curLastAt;
                pending.Powered = false;
            }
            bool sameSamplePen = (curGen == sampleGen && string.Equals(curAddr ?? "", sampleAddr ?? "", StringComparison.OrdinalIgnoreCase));
            if (sameSamplePen) {
                if (level.HasValue) pending.Level = level;
                pending.Powered = powered >= 1;
            }
            if (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) pending.BleLevel = curBle;
            bool detachReady = dock == "Detached" && pending.BleLevel.HasValue;
            bool attachReady = dock == "Attached" && (pending.Level == 100 || pending.Powered);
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
        bool sameEndPen = (curGen == sampleGen && string.Equals(curAddr ?? "", sampleAddr ?? "", StringComparison.OrdinalIgnoreCase));
        placementKnownLevel = (offsetPen && sameEndPen) ? known : null;
        placementKnownGen = curGen;
        placementKnownAddr = curAddr;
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
                DisposeBleObjects(invalidateGeneration: true);
                StartBatteryRead(false);
            }
        };
        SystemEvents.PowerModeChanged += powerCb;

        using (var regEvent = new AutoResetEvent(false)) {
            IntPtr hKey = IntPtr.Zero;
            bool watchingParent = false;
            bool regArmed = false;
            WaitHandle[] waitHandles = { regEvent, bleEvent };
            try {
                // Seed initial dock state if SampleV1 is fresh, and warm BLE battery cache + Notify subscription immediately!
                PollTelemetrySnapshot(true);
                StartBatteryRead(false);

                while (true) {
                    if (hKey == IntPtr.Zero) {
                        regArmed = false;
                        if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, TelemetrySubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out hKey) == 0) {
                            watchingParent = false;
                        } else if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ParentSubKey, 0, KEY_NOTIFY, out hKey) == 0) {
                            watchingParent = true;
                        }
                    }

                    if (hKey != IntPtr.Zero && !regArmed) {
                        uint filter = watchingParent ? REG_NOTIFY_CHANGE_NAME : REG_NOTIFY_CHANGE_LAST_SET;
                        int rc = RegNotifyChangeKeyValue(hKey, false, filter, regEvent.SafeWaitHandle.DangerousGetHandle(), true);
                        if (rc == 0) {
                            regArmed = true;
                        } else {
                            RegCloseKey(hKey);
                            hKey = IntPtr.Zero;
                            regArmed = false;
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
                            regArmed = false;
                            regEvent.Reset();
                            PollTelemetrySnapshot(!seededStartup);
                            continue;
                        }
                    }

                    ReceiveDockPairing();
                    PublishPlacementIfReady();
                    if (pending != null) {
                        if (string.IsNullOrEmpty(replayFile)) {
                            RefreshPenAddressFromState();
                        }
                        int? curBle, curLast; DateTime? curLastAt; long bleAgeMs; bool inFlight; int curGen; string curAddr;
                        GetBleSnapshot(out curBle, out bleAgeMs, out inFlight, out curLast, out curLastAt, out curGen, out curAddr);
                        if (pending.Generation != curGen || !string.Equals(pending.PenAddress ?? "", curAddr ?? "", StringComparison.OrdinalIgnoreCase)) {
                            pending.Generation = curGen;
                            pending.PenAddress = curAddr;
                            pending.Level = null;
                            pending.BleLevel = null;
                            pending.CachedLevel = curLast;
                            pending.CachedAt = curLastAt;
                            pending.Powered = false;
                        }
                        if (curBle.HasValue && bleAgeMs < 15 * 60 * 1000) pending.BleLevel = curBle;
                        bool liveBleArrived = curBle.HasValue && bleAgeMs < 5000 && !inFlight;
                        bool timedOut = (clock.ElapsedMilliseconds - pending.Since) >= pending.MaxWaitMs;
                        if (liveBleArrived || timedOut || (!inFlight && pending.BleLevel.HasValue && (clock.ElapsedMilliseconds - pending.Since) >= 120)) {
                            PublishMove(pending);
                            pending = null;
                        }
                    }

                    int waitMs = ComputeNextTimeoutMs();
                    if (!regArmed) {
                        bleEvent.WaitOne(waitMs == Timeout.Infinite ? 5000 : Math.Min(waitMs, 5000));
                    } else {
                        // Zero-polling kernel wait: wakes immediately on QcomAudio SampleV1 update or BLE battery completion.
                        int signaled = WaitHandle.WaitAny(waitHandles, waitMs);
                        if (signaled == 0) regArmed = false;
                    }
                }
            } finally {
                SystemEvents.PowerModeChanged -= powerCb;
                DisposeBleObjects(invalidateGeneration: true);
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
            int gen;
            lock (bleLock) { gen = bleGeneration; }
            var sw = Stopwatch.StartNew();
            int? c = ReadBleBatteryCoreAsync(penMac.Value, gen, false).GetAwaiter().GetResult();
            long t1 = sw.ElapsedMilliseconds;
            sw.Restart();
            int? u = ReadBleBatteryCoreAsync(penMac.Value, gen, true).GetAwaiter().GetResult();
            long t2 = sw.ElapsedMilliseconds;
            Console.WriteLine("BLE Cached={0}% ({1}ms) Uncached={2}% ({3}ms) Subscribed={4}",
                c.HasValue ? c.Value.ToString() : "null", t1,
                u.HasValue ? u.Value.ToString() : "null", t2, bleSubscribed);
            DisposeBleObjects();
        }
        Console.WriteLine("PersistedLastLevel={0}", lastLevel.HasValue ? (lastLevel.Value + "%") : "null");
        return 0;
    }

    [MTAThread]
    static int Main(string[] args) {
        string penAddr = null;
        bool hasPenAddrArg = false;
        string replay = null;
        bool checkNotification = false;
        bool diag = false;

        for (int i = 0; i < args.Length; i++) {
            string a = args[i];
            if (a == "--pen-address" || a == "-PenAddress") {
                hasPenAddrArg = true;
                if (i + 1 >= args.Length) {
                    Console.Error.WriteLine("Missing value for " + a + " (expected 12 hex digits).");
                    return 2;
                }
                penAddr = args[++i];
                string cleanCheck;
                ulong macCheck;
                if (!TryParsePenAddress(penAddr, out cleanCheck, out macCheck)) {
                    Console.Error.WriteLine("Invalid --pen-address (expected 12 hex digits): " + penAddr);
                    return 2;
                }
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
        M80pPenDock watcher;
        try {
            watcher = new M80pPenDock(dir, penAddr, hasPenAddrArg, replay);
        } catch (ArgumentException ex) {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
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
