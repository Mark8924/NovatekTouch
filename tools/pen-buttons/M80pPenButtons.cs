using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// Bridge for the M80p BLE keyboard collection and NovatekTouch feature 0x0C.
class M80pPenButtons : NativeWindow {
    [StructLayout(LayoutKind.Sequential)] struct Device { public ushort page, usage; public uint flags; public IntPtr target; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public uint type, size; public IntPtr device, wparam; }
    [DllImport("user32.dll", SetLastError=true)] static extern bool RegisterRawInputDevices(Device[] list, uint count, uint size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr dev, uint cmd, StringBuilder path, ref uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr raw, uint cmd, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sec, uint open, uint flags, IntPtr tmpl);
    [DllImport("hid.dll", SetLastError=true)] static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int size);
    readonly SafeFileHandle sink;
    readonly string sourceCollection;
    readonly Timer timer = new Timer { Interval=50 };
    readonly Stopwatch clock = Stopwatch.StartNew();
    const int BarrelKey = 0x7c, ShortcutKey = 0x7d; // F13/F14 from the M80p collection filter
    bool barrel, shortcutDown, longSent;
    long pressedAt, nextRefresh, clickDeadline = -1;
    IntPtr currentDevice;

    M80pPenButtons(string keyboard, SafeFileHandle destination) {
        sourceCollection=KeyboardCollection(bootstrapPath: keyboard); sink=destination;
        if (sourceCollection == null) throw new ArgumentException("Invalid M80p keyboard interface path");
        CreateHandle(new CreateParams { Caption="M80p pen buttons" });
        var devices=new Device[] { new Device { page=1, usage=6, flags=0x2100, target=Handle } };
        if (!RegisterRawInputDevices(devices,1,(uint)Marshal.SizeOf(typeof(Device)))) throw new Win32Exception();
        timer.Tick+=(s,e)=>Tick(); timer.Start();
    }
    // The HID collection includes the BLE address. Windows can replace the
    // PnP instance segment after unpairing, even for the same physical pen.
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
    void SendBarrel(bool down) {
        var feature=new byte[] {0x0C,(byte)(down ? 1 : 0),0};
        if (!HidD_SetFeature(sink,feature,3) && down) Console.Error.WriteLine("Barrel feature unavailable: " + Marshal.GetLastWin32Error());
        nextRefresh=clock.ElapsedMilliseconds+150;
    }
    static void Shortcut(byte vk) {
        bool ownWin=(GetAsyncKeyState(0x5B) & 0x8000)==0 && (GetAsyncKeyState(0x5C) & 0x8000)==0;
        if (ownWin) keybd_event(0x5B,0,1,UIntPtr.Zero);
        keybd_event(vk,0,0,UIntPtr.Zero); keybd_event(vk,0,2,UIntPtr.Zero);
        if (ownWin) keybd_event(0x5B,0,3,UIntPtr.Zero);
    }
    void Tick() {
        long now=clock.ElapsedMilliseconds;
        if (barrel && now>=nextRefresh) SendBarrel(true);
        if (shortcutDown && !longSent && now-pressedAt>=700) {
            longSent=true; clickDeadline=-1; Shortcut(0x81); // Win+F18
        }
        if (!shortcutDown && clickDeadline>=0 && now>=clickDeadline) {
            clickDeadline=-1; Shortcut(0x83); // Win+F20
        }
    }
    void Key(int key, bool down) {
        if (key==BarrelKey) {
            if (barrel!=down) { barrel=down; SendBarrel(down); }
            return;
        }
        if (shortcutDown==down) return;
        long now=clock.ElapsedMilliseconds;
        Tick();
        shortcutDown=down;
        if (down) { pressedAt=now; longSent=false; }
        else if (!longSent) {
            if (clickDeadline>=0) { clickDeadline=-1; Shortcut(0x82); } // Win+F19
            else clickDeadline=now+SystemInformation.DoubleClickTime;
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
            if (key!=BarrelKey && key!=ShortcutKey) return;
            uint chars=1024; var path=new StringBuilder((int)chars);
            if (GetRawInputDeviceInfo(h.device,0x20000007,path,ref chars)==uint.MaxValue ||
                !String.Equals(KeyboardCollection(path.ToString()),sourceCollection,StringComparison.OrdinalIgnoreCase)) return;
            currentDevice=h.device;
            bool down=(Marshal.ReadInt16(p,(int)header+2)&1)==0;
            Console.WriteLine("{0:HH:mm:ss.fff} {1} {2}", DateTime.Now, key==BarrelKey?"barrel":"shortcut", down?"down":"up");
            Key(key,down);
        } finally { Marshal.FreeHGlobal(p); }
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg==0xff) ReadKey(m.LParam);
        if (m.Msg==0xfe && m.WParam.ToInt32()==2 && m.LParam==currentDevice) {
            if (barrel) SendBarrel(false);
            barrel=shortcutDown=false; clickDeadline=-1; currentDevice=IntPtr.Zero;
        }
        base.WndProc(ref m);
    }
    [STAThread] static int Main(string[] args) {
        if (args.Length!=2) return 2;
        using (var dest=CreateFile(args[1],0x40000000,3,IntPtr.Zero,3,0,IntPtr.Zero)) {
            if (dest.IsInvalid) return 3;
            if (!HidD_SetFeature(dest,new byte[]{0x0C,0,0},3)) return 4;
            var window=new M80pPenButtons(args[0],dest);
            try { Application.Run(); } finally { window.timer.Dispose(); window.SendBarrel(false); window.DestroyHandle(); }
        }
        return 0;
    }
}
