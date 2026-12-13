using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

class ProbePressure {
    const uint DIGCF_PRESENT = 0x00000002;
    const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ_WRITE = 3;
    const uint OPEN_EXISTING = 3;
    const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL = 1;
    const int MAX_TRANSIENT_RETRIES = 3;
    const int TRANSIENT_RETRY_MS = 250;
    const int MAX_BACKOFF_MS = 3000;

    static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    // Exact 64-bit WDK CM_NOTIFY_FILTER (16-byte header + 400-byte InstanceId[200] union = 416 bytes)
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    struct CM_NOTIFY_FILTER {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
    }

    delegate uint CmNotifyCallback(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, [Out] byte[] caps);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] report, int length);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Register_Notification(ref CM_NOTIFY_FILTER filter, IntPtr context, CmNotifyCallback callback, out IntPtr notifyContext);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Unregister_Notification(IntPtr notifyContext);

    static volatile bool g_stopping = false;
    static readonly AutoResetEvent g_deviceChanged = new AutoResetEvent(false);
    static readonly ManualResetEvent g_stopEvent = new ManualResetEvent(false);
    static CmNotifyCallback g_notifyDelegate;

    static void SendPressure(SafeFileHandle handle, int pressure) {
        byte[] report = { 0x0B, (byte)pressure, (byte)(pressure >> 8) };
        if (!HidD_SetFeature(handle, report, report.Length))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    static void TrySendZero(SafeFileHandle handle) {
        if (handle == null || handle.IsInvalid || handle.IsClosed) return;
        try { SendPressure(handle, 0); } catch { }
    }

    static List<string> EnumerateHidPaths() {
        var result = new List<string>();
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);
        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == INVALID_HANDLE_VALUE) return result;
        try {
            var ifData = new SP_DEVICE_INTERFACE_DATA();
            ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (uint index = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, index, ref ifData); ++index) {
                uint requiredSize = 0;
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out requiredSize, IntPtr.Zero);
                if (requiredSize <= 4) continue;
                IntPtr detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    uint ignored;
                    if (SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailBuf, requiredSize, out ignored, IntPtr.Zero)) {
                        string path = Marshal.PtrToStringUni(new IntPtr(detailBuf.ToInt64() + 4));
                        if (!string.IsNullOrEmpty(path)) result.Add(path);
                    }
                } finally {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
        return result;
    }

    static string FindHidPath(List<string> paths, string tokenA, string tokenB) {
        for (int i = 0; i < paths.Count; ++i) {
            string p = paths[i];
            if (p.IndexOf(tokenA, StringComparison.OrdinalIgnoreCase) >= 0 &&
                p.IndexOf(tokenB, StringComparison.OrdinalIgnoreCase) >= 0) {
                return p;
            }
        }
        return null;
    }

    static IntPtr RegisterHidNotifications() {
        Guid hidGuid;
        HidD_GetHidGuid(out hidGuid);
        var filter = new CM_NOTIFY_FILTER {
            cbSize = 416,
            Flags = 0,
            FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
            Reserved = 0,
            ClassGuid = hidGuid
        };
        g_notifyDelegate = delegate(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize) {
            if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL ||
                action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL) {
                g_deviceChanged.Set();
            }
            return 0;
        };
        IntPtr handle;
        uint cr = CM_Register_Notification(ref filter, IntPtr.Zero, g_notifyDelegate, out handle);
        return cr == 0 ? handle : IntPtr.Zero;
    }

    static int Main(string[] args) {
        if (args.Length == 1 && args[0] == "--diag") {
            var paths = EnumerateHidPaths();
            string src = FindHidPath(paths, "vid&010022_pid&4d80", "col03");
            string dst = FindHidPath(paths, "nvtk3653", "col06");
            Console.WriteLine("src=" + (src ?? "NULL"));
            Console.WriteLine("dst=" + (dst ?? "NULL"));
            IntPtr nh = RegisterHidNotifications();
            Console.WriteLine("cmNotify=" + (nh != IntPtr.Zero ? "OK" : "FAIL"));
            if (nh != IntPtr.Zero) CM_Unregister_Notification(nh);
            bool okDst = false, okSrc = false;
            if (dst != null) {
                using (var h = CreateFile(dst, GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero)) {
                    okDst = !h.IsInvalid;
                    Console.WriteLine("openDst=" + okDst + " err=" + Marshal.GetLastWin32Error());
                }
            }
            if (src != null) {
                using (var h = CreateFile(src, GENERIC_READ, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero)) {
                    okSrc = !h.IsInvalid;
                    Console.WriteLine("openSrc=" + okSrc + " err=" + Marshal.GetLastWin32Error());
                }
            }
            return (okDst && okSrc) ? 0 : 1;
        }
        if (args.Length == 1 && args[0] == "--list") {
            var paths = EnumerateHidPaths();
            string src = FindHidPath(paths, "vid&010022_pid&4d80", "col03");
            string dst = FindHidPath(paths, "nvtk3653", "col06");
            if (src != null) Console.WriteLine(src);
            if (dst != null) Console.WriteLine(dst);
            return (src != null && dst != null) ? 0 : 1;
        }
        if (args.Length == 0 || (args.Length == 1 && args[0] == "--watch")) {
            bool created;
            using (var mutex = new Mutex(true, @"Local\Sheng.M80p.PressureBridge", out created)) {
                if (!created) return 0;
                return RunWatchLoop();
            }
        }
        if (args.Length != 1 && args.Length != 2) return 2;
        bool observe = args.Length == 2 && args[1] == "--observe";
        SafeFileHandle destination = null;
        Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) {
            g_stopping = true;
            g_stopEvent.Set();
            TrySendZero(destination);
        };
        try {
            if (args.Length == 2 && !observe) {
                destination = CreateFile(args[1], GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (destination.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            // Do NOT send 0 on startup or unexpected BLE drop: NovatekTouch.sys auto-expires
            // tip pressure in 200ms while preserving 2s BLE hover grace and 8s M80p scan holdoff.
            return Probe(args[0], destination, observe).GetAwaiter().GetResult();
        } catch (Exception e) {
            Console.Error.WriteLine(e.Message);
            return 1;
        } finally {
            if (destination != null) {
                if (g_stopping) TrySendZero(destination);
                destination.Dispose();
            }
        }
    }

    static int RunWatchLoop() {
        SafeFileHandle sink = null;
        string sinkPath = null;
        Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) {
            g_stopping = true;
            g_stopEvent.Set();
            TrySendZero(sink);
        };
        // Register PnP interface notifications and Resume handler BEFORE the initial enumeration.
        IntPtr notifyHandle = RegisterHidNotifications();
        PowerModeChangedEventHandler powerCb = delegate(object s, PowerModeChangedEventArgs e) {
            if (e.Mode == PowerModes.Resume) g_deviceChanged.Set();
        };
        SystemEvents.PowerModeChanged += powerCb;
        WaitHandle[] waitHandles = { g_stopEvent, g_deviceChanged };
        int consecutiveFailures = 0;
        try {
            while (!g_stopping) {
                var paths = EnumerateHidPaths();
                string srcPath = FindHidPath(paths, "vid&010022_pid&4d80", "col03");
                string curSinkPath = FindHidPath(paths, "nvtk3653", "col06");
                if (srcPath == null || curSinkPath == null) {
                    consecutiveFailures = 0;
                    // Zero-polling sleep ONLY when the paired pen or touchscreen interface is genuinely absent.
                    int waitMs = notifyHandle != IntPtr.Zero ? Timeout.Infinite : 2000;
                    if (WaitHandle.WaitAny(waitHandles, waitMs) == 0) break;
                    continue;
                }
                if (sink == null || sink.IsInvalid || sink.IsClosed ||
                    !string.Equals(sinkPath, curSinkPath, StringComparison.OrdinalIgnoreCase)) {
                    if (sink != null) { sink.Dispose(); sink = null; }
                    var opened = CreateFile(curSinkPath, GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (opened.IsInvalid) {
                        opened.Dispose();
                        consecutiveFailures++;
                        int waitMs = Math.Min(TRANSIENT_RETRY_MS * (1 << Math.Min(consecutiveFailures - 1, 4)), MAX_BACKOFF_MS);
                        if (WaitHandle.WaitAny(waitHandles, waitMs) == 0) break;
                        continue;
                    }
                    sink = opened;
                    sinkPath = curSinkPath;
                }
                var runTimer = Stopwatch.StartNew();
                try {
                    Probe(srcPath, sink, false).GetAwaiter().GetResult();
                    consecutiveFailures = 0;
                } catch (Win32Exception) {
                    if (sink != null) {
                        sink.Dispose();
                        sink = null;
                        sinkPath = null;
                    }
                    consecutiveFailures = runTimer.ElapsedMilliseconds > 2000 ? 0 : consecutiveFailures + 1;
                } catch (Exception) {
                    // Transient BLE HID disconnect / IOException: keep sink alive without sending 0
                    // so hover/M80p scan survives brief BLE glitches.
                    consecutiveFailures = runTimer.ElapsedMilliseconds > 2000 ? 0 : consecutiveFailures + 1;
                }
                if (!g_stopping) {
                    // Never sleep Timeout.Infinite while the BLE HID interface is still present:
                    // Windows does not always emit a new PnP arrival when a sleeping BLE pen wakes up.
                    int waitMs = consecutiveFailures <= 1
                        ? TRANSIENT_RETRY_MS
                        : Math.Min(TRANSIENT_RETRY_MS * (1 << Math.Min(consecutiveFailures - 1, 4)), MAX_BACKOFF_MS);
                    if (WaitHandle.WaitAny(waitHandles, waitMs) == 0) break;
                }
            }
            return 0;
        } finally {
            SystemEvents.PowerModeChanged -= powerCb;
            if (notifyHandle != IntPtr.Zero) CM_Unregister_Notification(notifyHandle);
            if (sink != null) {
                if (g_stopping) TrySendZero(sink);
                sink.Dispose();
            }
        }
    }

    static async Task<int> Probe(string path, SafeFileHandle destination, bool observe) {
        using (var handle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero)) {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr data;
            if (!HidD_GetPreparsedData(handle, out data)) throw new IOException("HID descriptor unavailable");
            var caps = new byte[64];
            try { if (HidP_GetCaps(data, caps) != 0x110000) throw new IOException("Invalid HID capabilities"); }
            finally { HidD_FreePreparsedData(data); }
            int len = BitConverter.ToUInt16(caps, 4);
            Console.WriteLine("Opened HID usage page={0:X4} usage={1:X4} inputLength={2}", BitConverter.ToUInt16(caps, 2), BitConverter.ToUInt16(caps, 0), len);
            if (len < 3) return 3;
            using (var input = new FileStream(handle, FileAccess.Read, len, true)) {
                var buffer = new byte[len];
                var deadline = Task.Delay(destination == null ? 120000 : -1);
                int lastPressure = -1;
                bool taggedZero = true;
                var refresh = Stopwatch.StartNew();
                int count = 0, maximum = 0;
                int contacts = 0;
                Task interval = observe ? Task.Delay(3000) : deadline;
                while (!g_stopping && !deadline.IsCompleted) {
                    var read = input.ReadAsync(buffer, 0, buffer.Length);
                    if (observe) {
                        while (interval.IsCompleted || await Task.WhenAny(read, interval) == interval) {
                            Console.WriteLine("{0:HH:mm:ss} report5={1} nonzero={2} peak={3}", DateTime.Now, count, contacts, maximum);
                            count = contacts = maximum = 0;
                            if (deadline.IsCompleted) return 0;
                            interval = Task.Delay(3000);
                        }
                    } else if (destination == null && await Task.WhenAny(read, deadline) == deadline) break;
                    int bytes = await read;
                    if (bytes == 0) break;
                    if (bytes < 3 || buffer[0] != 5) continue;
                    int pressure = buffer[1] | buffer[2] << 8;
                    if (pressure > 8191) continue;
                    if (destination != null) {
                        if (pressure != lastPressure || (refresh.ElapsedMilliseconds >= 50 && (pressure != 0 || taggedZero))) {
                            if (pressure == 0 && taggedZero) {
                                // Feature 0x0B reserves 0 for shutdown. Mark an actual BLE hover sample.
                                try { SendPressure(destination, 0x2000); }
                                catch (Win32Exception) {
                                    // Drivers before 2.3.0.13 accept only 13-bit pressures.
                                    SendPressure(destination, 0);
                                    taggedZero = false;
                                }
                            } else { SendPressure(destination, pressure); }
                            lastPressure = pressure;
                            refresh.Restart();
                        }
                        continue;
                    }
                    ++count;
                    maximum = Math.Max(maximum, pressure);
                    if (observe) { if (pressure > 0) ++contacts; continue; }
                    if (pressure == 0 && maximum > 0) {
                        Console.WriteLine("Pressure and release observed: reports={0} max={1}", count, maximum);
                        return 0;
                    }
                }
                Console.WriteLine("Capture ended: report5={0} maximum={1}", count, maximum);
            }
        }
        return 4;
    }
}
