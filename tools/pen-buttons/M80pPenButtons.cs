using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// Event-driven bridge for the M80p BLE keyboard collection (F13/F14 via M80pKeys.sys) and
// NovatekTouch feature 0x0C (Barrel Switch / native HID Eraser) + Windows Ink shortcuts.
// Zero polling: uses CM_Register_Notification for PnP arrival/removal and only runs the
// 50ms repeat/double-click timer while a pen button is actively pressed or awaiting click timeout.
// Button assignments are live-configurable via HKCU\Software\Sheng\SurfaceMode:
//   PenMiddleButton (F13, default 1 = Barrel)
//   PenLowerButton  (F14, default 3 = Shortcut)
// Action values: 0 = Disabled, 1 = Barrel (Right-click/Lasso), 2 = Eraser, 3 = Shortcut (Win+F20/F19/F18).
class M80pPenButtons : NativeWindow {
    const string RegPath = @"Software\Sheng\SurfaceMode";
    const string RegMiddle = "PenMiddleButton";
    const string RegLower = "PenLowerButton";

    const int ActionDisabled = 0;
    const int ActionBarrel = 1;
    const int ActionEraser = 2;
    const int ActionShortcut = 3;

    const int WM_APP_REFRESH = 0x8001;
    const uint DIGCF_PRESENT = 0x00000002;
    const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL = 1;

    static readonly Guid GUID_DEVINTERFACE_KEYBOARD = new Guid("884b96c3-56ef-11d1-bc8c-00a0c91405dd");
    static readonly Guid GUID_DEVINTERFACE_HID      = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
    static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort page, usage; public uint flags; public IntPtr target; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public uint type, size; public IntPtr device, wparam; }
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    struct CM_NOTIFY_FILTER {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
    }

    delegate IntPtr HookProc(int code, IntPtr wparam, IntPtr lparam);
    delegate uint CmNotifyCallback(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

    [DllImport("user32.dll", SetLastError=true)] static extern bool RegisterRawInputDevices(Device[] list, uint count, uint size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr dev, uint cmd, StringBuilder path, ref uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr raw, uint cmd, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll", SetLastError=true)] static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll", SetLastError=true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wparam, IntPtr lparam);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wparam, IntPtr lparam);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sec, uint open, uint flags, IntPtr tmpl);
    [DllImport("hid.dll", SetLastError=true)] static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int size);

    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Register_Notification(ref CM_NOTIFY_FILTER filter, IntPtr context, CmNotifyCallback callback, out IntPtr notifyContext);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Unregister_Notification(IntPtr notifyContext);

    SafeFileHandle sink;
    string sinkPath;
    string sourceCollection;
    readonly bool watchMode;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 50 };
    readonly System.Windows.Forms.Timer retryTimer = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly HookProc hookDelegate;
    readonly CmNotifyCallback notifyDelegate;
    readonly PowerModeChangedEventHandler powerHandler;
    int retryCount;
    IntPtr keyHook;
    IntPtr notifyKbd, notifyHid;
    bool rawRegistered;
    const int MiddleKey = 0x7c, LowerKey = 0x7d; // F13/F14 from M80pKeys.sys
    int cfgMiddle = ActionBarrel, cfgLower = ActionShortcut;
    bool middleDown, lowerDown;
    int middleActiveAction = ActionDisabled, lowerActiveAction = ActionDisabled;
    byte currentPenMod;
    bool shortcutDown, longSent;
    long pressedAt, nextRefresh, clickDeadline = -1;
    IntPtr currentDevice;

    M80pPenButtons(string keyboard, SafeFileHandle destination, bool watch) {
        watchMode = watch;
        hookDelegate = KeyboardHook;
        notifyDelegate = OnDeviceNotify;
        powerHandler = OnPowerModeChanged;
        ReloadConfig();
        CreateHandle(new CreateParams { Caption = "M80p pen buttons" });
        timer.Tick += (s, e) => Tick();
        retryTimer.Tick += (s, e) => {
            retryTimer.Stop();
            if (watchMode) RefreshDevices();
        };

        if (!watch) {
            sourceCollection = KeyboardCollection(keyboard);
            if (sourceCollection == null) throw new ArgumentException("Invalid M80p keyboard interface path");
            sink = destination;
            ActivateBridge();
        } else {
            // Register PnP interface notifications + Resume listener BEFORE initial scan so zero arrivals are missed.
            SystemEvents.PowerModeChanged += powerHandler;
            notifyKbd = RegisterInterfaceNotification(GUID_DEVINTERFACE_KEYBOARD);
            notifyHid = RegisterInterfaceNotification(GUID_DEVINTERFACE_HID);
            RefreshDevices();
        }
    }

    static List<string> EnumerateInterfacePaths(Guid classGuid) {
        var result = new List<string>();
        IntPtr devInfo = SetupDiGetClassDevs(ref classGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == INVALID_HANDLE_VALUE) return result;
        try {
            var ifData = new SP_DEVICE_INTERFACE_DATA();
            ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (uint i = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref classGuid, i, ref ifData); ++i) {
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

    static string FindPath(List<string> paths, string tokenA, string tokenB) {
        for (int i = 0; i < paths.Count; ++i) {
            string p = paths[i];
            if (p.IndexOf(tokenA, StringComparison.OrdinalIgnoreCase) >= 0 &&
                p.IndexOf(tokenB, StringComparison.OrdinalIgnoreCase) >= 0) {
                return p;
            }
        }
        return null;
    }

    IntPtr RegisterInterfaceNotification(Guid classGuid) {
        var filter = new CM_NOTIFY_FILTER {
            cbSize = 416,
            Flags = 0,
            FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
            Reserved = 0,
            ClassGuid = classGuid
        };
        IntPtr h;
        uint cr = CM_Register_Notification(ref filter, IntPtr.Zero, notifyDelegate, out h);
        return cr == 0 ? h : IntPtr.Zero;
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e) {
        if (e.Mode == PowerModes.Resume && Handle != IntPtr.Zero) {
            PostMessage(Handle, WM_APP_REFRESH, IntPtr.Zero, IntPtr.Zero);
        }
    }

    uint OnDeviceNotify(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize) {
        if ((action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL ||
             action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL) && Handle != IntPtr.Zero) {
            PostMessage(Handle, WM_APP_REFRESH, IntPtr.Zero, IntPtr.Zero);
        }
        return 0;
    }

    void RefreshDevices() {
        ReloadConfig();
        string kbd = FindPath(EnumerateInterfacePaths(GUID_DEVINTERFACE_KEYBOARD), "vid&010022_pid&4d80", "col02");
        string hid = FindPath(EnumerateInterfacePaths(GUID_DEVINTERFACE_HID), "nvtk3653", "col06");
        string newCollection = kbd != null ? KeyboardCollection(kbd) : null;

        if (newCollection == null || hid == null) {
            retryCount = 0;
            retryTimer.Stop();
            DeactivateBridge();
            return;
        }

        if (sink == null || sink.IsInvalid || sink.IsClosed ||
            !string.Equals(sinkPath, hid, StringComparison.OrdinalIgnoreCase)) {
            CloseSink();
            var opened = CreateFile(hid, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (opened.IsInvalid) {
                opened.Dispose();
                DeactivateBridge();
                if (retryCount < 5) { retryCount++; retryTimer.Start(); }
                return;
            }
            if (!HidD_SetFeature(opened, new byte[] { 0x0C, 0, 0 }, 3)) {
                opened.Dispose();
                DeactivateBridge();
                if (retryCount < 5) { retryCount++; retryTimer.Start(); }
                return;
            }
            sink = opened;
            sinkPath = hid;
        }

        retryCount = 0;
        retryTimer.Stop();
        sourceCollection = newCollection;
        ActivateBridge();
    }

    void ActivateBridge() {
        if (!rawRegistered) {
            var devices = new Device[] { new Device { page = 1, usage = 6, flags = 0x2100, target = Handle } };
            if (RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf(typeof(Device)))) {
                rawRegistered = true;
            } else if (!watchMode) {
                throw new Win32Exception();
            }
        }
        if (keyHook == IntPtr.Zero) {
            // Swallow hardware F13/F14 before win32k queues WM_KEYDOWN/WM_KEYUP (and 31ms
            // typematic repeats) to the foreground app; otherwise OneNote aborts Barrel Lasso
            // or Eraser mid-stroke when typematic repeats arrive.
            keyHook = SetWindowsHookEx(13, hookDelegate, GetModuleHandle(null), 0);
        }
    }

    void DeactivateBridge() {
        ResetButtonState();
        DisposeHook();
        sourceCollection = null;
        CloseSink();
    }

    void ResetButtonState() {
        if (currentPenMod != 0) {
            currentPenMod = 0;
            SendPenMod(0);
        }
        middleDown = lowerDown = shortcutDown = false;
        middleActiveAction = lowerActiveAction = ActionDisabled;
        clickDeadline = -1;
        currentDevice = IntPtr.Zero;
        SyncTimer();
    }

    void CloseSink() {
        if (sink != null) {
            if (!sink.IsInvalid && !sink.IsClosed) {
                try { HidD_SetFeature(sink, new byte[] { 0x0C, 0, 0 }, 3); } catch { }
            }
            sink.Dispose();
            sink = null;
            sinkPath = null;
        }
    }

    void SyncTimer() {
        bool needed = currentPenMod != 0 || shortcutDown || clickDeadline >= 0;
        if (needed && !timer.Enabled) timer.Start();
        else if (!needed && timer.Enabled) timer.Stop();
    }

    static int ReadRegAction(RegistryKey k, string name, int fallback) {
        try {
            object v = k.GetValue(name);
            if (v is int && (int)v >= ActionDisabled && (int)v <= ActionShortcut) return (int)v;
        } catch {}
        return fallback;
    }

    void ReloadConfig() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    cfgMiddle = ReadRegAction(k, RegMiddle, ActionBarrel);
                    cfgLower = ReadRegAction(k, RegLower, ActionShortcut);
                    return;
                }
            }
        } catch {}
        cfgMiddle = ActionBarrel;
        cfgLower = ActionShortcut;
    }

    IntPtr KeyboardHook(int code, IntPtr wparam, IntPtr lparam) {
        if (code >= 0 && sourceCollection != null) {
            int vk = Marshal.ReadInt32(lparam, 0);
            int flags = Marshal.ReadInt32(lparam, 8);
            if ((flags & 0x10) == 0 && (vk == MiddleKey || vk == LowerKey)) {
                int msg = wparam.ToInt32();
                bool down = (msg == 0x0100 || msg == 0x0104) && (flags & 0x80) == 0;
                Key(vk, down);
                return (IntPtr)1;
            }
        }
        return CallNextHookEx(keyHook, code, wparam, lparam);
    }

    void DisposeHook() {
        if (keyHook != IntPtr.Zero) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
    }

    void Cleanup() {
        if (watchMode) SystemEvents.PowerModeChanged -= powerHandler;
        retryTimer.Stop();
        retryTimer.Dispose();
        if (notifyKbd != IntPtr.Zero) { CM_Unregister_Notification(notifyKbd); notifyKbd = IntPtr.Zero; }
        if (notifyHid != IntPtr.Zero) { CM_Unregister_Notification(notifyHid); notifyHid = IntPtr.Zero; }
        DeactivateBridge();
        timer.Dispose();
        DestroyHandle();
    }

    static string KeyboardCollection(string bootstrapPath) {
        const string prefix = @"\\?\HID#";
        const string keyboardGuid = "#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}";
        if (string.IsNullOrEmpty(bootstrapPath) ||
            !bootstrapPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !bootstrapPath.EndsWith(keyboardGuid, StringComparison.OrdinalIgnoreCase)) return null;
        int end = bootstrapPath.IndexOf('#', prefix.Length);
        if (end < 0 || end >= bootstrapPath.Length - keyboardGuid.Length - 1) return null;
        string collection = bootstrapPath.Substring(prefix.Length, end - prefix.Length);
        return collection.EndsWith("&Col02", StringComparison.OrdinalIgnoreCase) ? collection : null;
    }

    void SendPenMod(byte mode) {
        if (sink == null || sink.IsInvalid || sink.IsClosed) return;
        var feature = new byte[] { 0x0C, mode, 0 };
        if (!HidD_SetFeature(sink, feature, 3) && mode != 0)
            Console.Error.WriteLine("Pen modifier feature unavailable: " + Marshal.GetLastWin32Error());
        nextRefresh = clock.ElapsedMilliseconds + 150;
    }

    void UpdatePenMod() {
        byte desired = 0;
        if ((middleDown && middleActiveAction == ActionEraser) || (lowerDown && lowerActiveAction == ActionEraser))
            desired = 2;
        else if ((middleDown && middleActiveAction == ActionBarrel) || (lowerDown && lowerActiveAction == ActionBarrel))
            desired = 1;
        if (desired != currentPenMod) {
            currentPenMod = desired;
            SendPenMod(desired);
        }
        SyncTimer();
    }

    static void Shortcut(byte vk) {
        bool ownWin = (GetAsyncKeyState(0x5B) & 0x8000) == 0 && (GetAsyncKeyState(0x5C) & 0x8000) == 0;
        if (ownWin) keybd_event(0x5B, 0, 1, UIntPtr.Zero);
        keybd_event(vk, 0, 0, UIntPtr.Zero); keybd_event(vk, 0, 2, UIntPtr.Zero);
        if (ownWin) keybd_event(0x5B, 0, 3, UIntPtr.Zero);
    }

    void HandleShortcut(bool down) {
        if (shortcutDown == down) return;
        long now = clock.ElapsedMilliseconds;
        Tick();
        shortcutDown = down;
        if (down) { pressedAt = now; longSent = false; }
        else if (!longSent) {
            if (clickDeadline >= 0) { clickDeadline = -1; Shortcut(0x82); } // Win+F19
            else clickDeadline = now + SystemInformation.DoubleClickTime;
        }
        SyncTimer();
    }

    void Tick() {
        long now = clock.ElapsedMilliseconds;
        if (currentPenMod != 0 && now >= nextRefresh) SendPenMod(currentPenMod);
        if (shortcutDown && !longSent && now - pressedAt >= 700) {
            longSent = true; clickDeadline = -1; Shortcut(0x81); // Win+F18
        }
        if (!shortcutDown && clickDeadline >= 0 && now >= clickDeadline) {
            clickDeadline = -1; Shortcut(0x83); // Win+F20
        }
        SyncTimer();
    }

    void Key(int key, bool down) {
        if (down && !middleDown && !lowerDown) ReloadConfig();
        if (key == MiddleKey) {
            if (middleDown == down) return;
            middleDown = down;
            if (down) {
                middleActiveAction = cfgMiddle;
                if (middleActiveAction == ActionShortcut) HandleShortcut(true);
                else UpdatePenMod();
            } else {
                int act = middleActiveAction;
                middleActiveAction = ActionDisabled;
                if (act == ActionShortcut) HandleShortcut(false);
                else UpdatePenMod();
            }
            return;
        }
        if (key == LowerKey) {
            if (lowerDown == down) return;
            lowerDown = down;
            if (down) {
                lowerActiveAction = cfgLower;
                if (lowerActiveAction == ActionShortcut) HandleShortcut(true);
                else UpdatePenMod();
            } else {
                int act = lowerActiveAction;
                lowerActiveAction = ActionDisabled;
                if (act == ActionShortcut) HandleShortcut(false);
                else UpdatePenMod();
            }
        }
    }

    void ReadKey(IntPtr raw) {
        if (sourceCollection == null) return;
        uint header = (uint)Marshal.SizeOf(typeof(Header)), size = 0;
        if (GetRawInputData(raw, 0x10000003, IntPtr.Zero, ref size, header) != 0 || size < header + 16 || size > 65536) return;
        IntPtr p = Marshal.AllocHGlobal((int)size);
        try {
            if (GetRawInputData(raw, 0x10000003, p, ref size, header) != size) return;
            var h = (Header)Marshal.PtrToStructure(p, typeof(Header));
            if (h.type != 1) return;
            int key = Marshal.ReadInt16(p, (int)header + 6);
            if (key != MiddleKey && key != LowerKey) return;
            uint chars = 1024; var path = new StringBuilder((int)chars);
            if (GetRawInputDeviceInfo(h.device, 0x20000007, path, ref chars) == uint.MaxValue ||
                !String.Equals(KeyboardCollection(path.ToString()), sourceCollection, StringComparison.OrdinalIgnoreCase)) return;
            currentDevice = h.device;
            bool down = (Marshal.ReadInt16(p, (int)header + 2) & 1) == 0;
            Key(key, down);
        } finally { Marshal.FreeHGlobal(p); }
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == WM_APP_REFRESH && watchMode) {
            RefreshDevices();
            return;
        }
        if (m.Msg == 0xff) ReadKey(m.LParam);
        if (m.Msg == 0xfe && m.WParam.ToInt32() == 2 && m.LParam == currentDevice) {
            ResetButtonState();
        }
        base.WndProc(ref m);
    }

    [STAThread] static int Main(string[] args) {
        if (args.Length == 1 && args[0] == "--diag") {
            var window = new M80pPenButtons(null, null, true);
            try {
                Console.WriteLine("sourceCollection=" + (window.sourceCollection ?? "NULL"));
                Console.WriteLine("sinkPath=" + (window.sinkPath ?? "NULL"));
                Console.WriteLine("rawRegistered=" + window.rawRegistered + " keyHook=" + (window.keyHook != IntPtr.Zero));
                Console.WriteLine("notifyKbd=" + (window.notifyKbd != IntPtr.Zero) + " notifyHid=" + (window.notifyHid != IntPtr.Zero));
                Console.WriteLine("cfgMiddle=" + window.cfgMiddle + " cfgLower=" + window.cfgLower);
                return (window.sourceCollection != null && window.sink != null && !window.sink.IsInvalid && window.keyHook != IntPtr.Zero) ? 0 : 1;
            } finally {
                window.Cleanup();
            }
        }
        if (args.Length == 0 || (args.Length == 1 && args[0] == "--watch")) {
            bool created;
            using (var mutex = new Mutex(true, @"Local\Sheng.M80p.PenButtons", out created)) {
                if (!created) return 0;
                var window = new M80pPenButtons(null, null, true);
                try { Application.Run(); } finally { window.Cleanup(); }
            }
            return 0;
        }
        if (args.Length != 2) return 2;
        using (var dest = CreateFile(args[1], 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (dest.IsInvalid) return 3;
            if (!HidD_SetFeature(dest, new byte[] { 0x0C, 0, 0 }, 3)) return 4;
            var window = new M80pPenButtons(args[0], dest, false);
            try { Application.Run(); } finally { window.Cleanup(); }
        }
        return 0;
    }
}
