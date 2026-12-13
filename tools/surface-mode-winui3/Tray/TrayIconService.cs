using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace ShengControlCenter;

internal sealed class TrayIconService : IDisposable
{
    const string ClassName = "WinSheng.ControlCenter.Tray";
    const uint Callback = 0x8001;
    static readonly uint ActivateMessage = RegisterWindowMessage("ShengControlCenter.Activate");
    static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly WindowProc proc;
    readonly Action<int> launch;
    readonly Action toggleFlyout, refresh, displayChanged, shutdown;
    NotifyData data;
    long lastDeviceChange;

    delegate nint WindowProc(nint hwnd, uint msg, nint w, nint l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        public uint Style;
        public WindowProc Proc;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string Menu, Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid GuidItem;
        public nint BalloonIcon;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClass(ref WindowClass wc);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(int ex, string cls, string name, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern nint DefWindowProc(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool UnregisterClass(string name, nint instance);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint FindWindow(string cls, string title);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool PostMessage(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] static extern bool DestroyIcon(nint icon);
    [DllImport("user32")] static extern nint CreateIconFromResourceEx(byte[] bytes, uint size, bool icon,
        uint version, int width, int height, uint flags);
    [DllImport("shell32", ExactSpelling = true)]
    static extern bool Shell_NotifyIconW(uint message, ref NotifyData data);

    internal static bool Forward(int request)
    {
        for (int i = 0; i < 40; i++)
        {
            nint window = FindWindow(ClassName, null);
            if (window != 0) return PostMessage(window, ActivateMessage, request, 0);
            Thread.Sleep(75);
        }
        return false;
    }

    internal TrayIconService(Action<int> launch, Action toggleFlyout, Action refresh, Action displayChanged, Action shutdown)
    {
        this.launch = launch;
        this.toggleFlyout = toggleFlyout;
        this.refresh = refresh;
        this.displayChanged = displayChanged;
        this.shutdown = shutdown;
        proc = ProcessMessage;
        var wc = new WindowClass { Name = ClassName, Proc = proc, Instance = GetModuleHandle(null) };
        if (RegisterClass(ref wc) == 0) throw new Win32Exception();
        // Hidden top-level HWND receives Explorer restart, display and legacy broadcasts.
        nint hwnd = CreateWindowEx(0, ClassName, "ShengSurfaceModeWindow", 0, 0, 0, 0, 0, 0, 0, wc.Instance, 0);
        if (hwnd == 0) throw new Win32Exception();
        data = new NotifyData
        {
            Size = (uint)Marshal.SizeOf<NotifyData>(), Window = hwnd, Id = 1,
            Flags = 7, Message = Callback, Icon = CreateTabletIcon(),
            Tip = Lang.T("小米平板 6S Pro 控制中心", "Xiaomi Pad 6S Pro Control Center")
        };
        if (!Shell_NotifyIconW(0, ref data)) dispatcher.TryEnqueue(() => launch(1));
    }

    internal void UpdateTip()
    {
        data.Tip = Lang.T("小米平板 6S Pro 控制中心", "Xiaomi Pad 6S Pro Control Center");
        Shell_NotifyIconW(1, ref data);
    }

    nint ProcessMessage(nint hwnd, uint msg, nint w, nint l)
    {
        if (msg == Callback)
        {
            if (l == 0x202 || l == 0x205 || l == 0x400 || l == 0x401)
                dispatcher.TryEnqueue(() => toggleFlyout());
        }
        else if (msg == ActivateMessage && (long)w is > 0 and < 512)
            dispatcher.TryEnqueue(() => launch((int)w));
        else if (msg == TaskbarCreated) Shell_NotifyIconW(0, ref data);
        else if (msg == 0x7e || msg == 0x2e0 || (msg == 0x1a && w == 0x2f))
            dispatcher.TryEnqueue(() => displayChanged());
        else if (msg == HardwareBackend.WmSyncMsg)
            dispatcher.TryEnqueue(() => refresh());
        else if (msg == 0x219 && w == 7)
        {
            long now = Environment.TickCount64;
            if (now - lastDeviceChange >= 400)
            {
                lastDeviceChange = now;
                dispatcher.TryEnqueue(() => refresh());
            }
        }
        else if (msg == 0x16 && w != 0) shutdown();
        else return DefWindowProc(hwnd, msg, w, l);
        return 0;
    }

    static nint CreateTabletIcon()
    {
        // 32-bit bottom-up icon DIB followed by the monochrome AND mask.
        const int size = 32;
        byte[] dib = new byte[40 + size * size * 4 + size * 4];
        void Word(int offset, int value) => BitConverter.GetBytes(value).CopyTo(dib, offset);
        Word(0, 40);
        Word(4, size);
        Word(8, size * 2);
        Word(12, (32 << 16) | 1);
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            double dx = Math.Abs(x - 15.5), dy = Math.Abs(y - 15.5);
            double corner = Math.Pow(Math.Max(dx - 10, 0), 2) + Math.Pow(Math.Max(dy - 6, 0), 2);
            if (corner > 25) continue;
            int color = corner > 4 ? 0x49c8ff : (y is 8 or 9 && dx < 5) ||
                Math.Abs(y - x) < 2 && dx < 5 ? 0xffffff : 0x13365d;
            Word(40 + (size * y + x) * 4, color | unchecked((int)0xff000000));
        }
        return CreateIconFromResourceEx(dib, (uint)dib.Length, true, 0x30000, size, size, 0);
    }

    public void Dispose()
    {
        Shell_NotifyIconW(2, ref data);
        DestroyIcon(data.Icon);
        DestroyWindow(data.Window);
        UnregisterClass(ClassName, GetModuleHandle(null));
        GC.KeepAlive(proc);
    }
}
