using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// Bridge for the M80p BLE keyboard collection (F13/F14 via M80pKeys.sys) and
// NovatekTouch feature 0x0C (Barrel Switch / native HID Eraser) + Windows Ink shortcuts.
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

    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort page, usage; public uint flags; public IntPtr target; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public uint type, size; public IntPtr device, wparam; }
    delegate IntPtr HookProc(int code, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", SetLastError=true)] static extern bool RegisterRawInputDevices(Device[] list, uint count, uint size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr dev, uint cmd, StringBuilder path, ref uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr raw, uint cmd, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll", SetLastError=true)] static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr hMod, uint threadId);
    [DllImport("user32.dll", SetLastError=true)] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int code, IntPtr wparam, IntPtr lparam);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sec, uint open, uint flags, IntPtr tmpl);
    [DllImport("hid.dll", SetLastError=true)] static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int size);

    readonly SafeFileHandle sink;
    readonly string sourceCollection;
    readonly Timer timer = new Timer { Interval=50 };
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly HookProc hookDelegate;
    IntPtr keyHook;
    const int MiddleKey = 0x7c, LowerKey = 0x7d; // F13/F14 from M80pKeys.sys
    int cfgMiddle = ActionBarrel, cfgLower = ActionShortcut;
    bool middleDown, lowerDown;
    int middleActiveAction = ActionDisabled, lowerActiveAction = ActionDisabled;
    byte currentPenMod;
    bool shortcutDown, longSent;
    long pressedAt, nextRefresh, clickDeadline = -1;
    IntPtr currentDevice;

    M80pPenButtons(string keyboard, SafeFileHandle destination) {
        sourceCollection=KeyboardCollection(bootstrapPath: keyboard); sink=destination;
        if (sourceCollection == null) throw new ArgumentException("Invalid M80p keyboard interface path");
        ReloadConfig();
        CreateHandle(new CreateParams { Caption="M80p pen buttons" });
        var devices=new Device[] { new Device { page=1, usage=6, flags=0x2100, target=Handle } };
        if (!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf(typeof(Device)))) throw new Win32Exception();
        // Swallow hardware F13/F14 before win32k queues WM_KEYDOWN/WM_KEYUP (and 31ms
        // typematic repeats) to the foreground app; otherwise OneNote aborts Barrel Lasso
        // or Eraser mid-stroke when typematic repeats arrive.
        hookDelegate = KeyboardHook;
        keyHook = SetWindowsHookEx(13, hookDelegate, GetModuleHandle(null), 0);
        timer.Tick+=(s,e)=>Tick(); timer.Start();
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
        if (code >= 0) {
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

    static string KeyboardCollection(string bootstrapPath) {
        const string prefix = @"\\?\HID#";
        const string keyboardGuid = "#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}";
        if (!bootstrapPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !bootstrapPath.EndsWith(keyboardGuid, StringComparison.OrdinalIgnoreCase)) return null;
        int end = bootstrapPath.IndexOf('#', prefix.Length);
        if (end < 0 || end >= bootstrapPath.Length - keyboardGuid.Length - 1) return null;
        string collection = bootstrapPath.Substring(prefix.Length, end - prefix.Length);
        return collection.EndsWith("&Col02", StringComparison.OrdinalIgnoreCase) ? collection : null;
    }

    void SendPenMod(byte mode) {
        var feature=new byte[] {0x0C, mode, 0};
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
    }

    static void Shortcut(byte vk) {
        bool ownWin=(GetAsyncKeyState(0x5B) & 0x8000)==0 && (GetAsyncKeyState(0x5C) & 0x8000)==0;
        if (ownWin) keybd_event(0x5B,0,1,UIntPtr.Zero);
        keybd_event(vk,0,0,UIntPtr.Zero); keybd_event(vk,0,2,UIntPtr.Zero);
        if (ownWin) keybd_event(0x5B,0,3,UIntPtr.Zero);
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
        uint header=(uint)Marshal.SizeOf(typeof(Header)), size=0;
        if (GetRawInputData(raw,0x10000003,IntPtr.Zero,ref size,header)!=0 || size<header+16 || size>65536) return;
        IntPtr p=Marshal.AllocHGlobal((int)size);
        try {
            if (GetRawInputData(raw,0x10000003,p,ref size,header)!=size) return;
            var h=(Header)Marshal.PtrToStructure(p,typeof(Header));
            if (h.type!=1) return;
            int key=Marshal.ReadInt16(p,(int)header+6);
            if (key!=MiddleKey && key!=LowerKey) return;
            uint chars=1024; var path=new StringBuilder((int)chars);
            if (GetRawInputDeviceInfo(h.device,0x20000007,path,ref chars)==uint.MaxValue ||
                !String.Equals(KeyboardCollection(path.ToString()),sourceCollection,StringComparison.OrdinalIgnoreCase)) return;
            currentDevice=h.device;
            bool down=(Marshal.ReadInt16(p,(int)header+2)&1)==0;
            Key(key,down);
        } finally { Marshal.FreeHGlobal(p); }
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg==0xff) ReadKey(m.LParam);
        if (m.Msg==0xfe && m.WParam.ToInt32()==2 && m.LParam==currentDevice) {
            if (currentPenMod != 0) { currentPenMod = 0; SendPenMod(0); }
            middleDown = lowerDown = shortcutDown = false;
            middleActiveAction = lowerActiveAction = ActionDisabled;
            clickDeadline = -1; currentDevice = IntPtr.Zero;
        }
        base.WndProc(ref m);
    }

    [STAThread] static int Main(string[] args) {
        if (args.Length!=2) return 2;
        using (var dest=CreateFile(args[1],0x40000000,3,IntPtr.Zero,3,0,IntPtr.Zero)) {
            if (dest.IsInvalid) return 3;
            if (!HidD_SetFeature(dest,new byte[]{0x0C,0,0},3)) return 4;
            var window=new M80pPenButtons(args[0],dest);
            try { Application.Run(); } finally { window.DisposeHook(); window.timer.Dispose(); window.SendPenMod(0); window.DestroyHandle(); }
        }
        return 0;
    }
}
