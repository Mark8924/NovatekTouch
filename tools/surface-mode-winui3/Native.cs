using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace ShengControlCenter;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Rect Monitor, rcWork; public int Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct AppBarData { public int Size; public nint Hwnd; public uint Callback; public uint Edge; public Rect Rc; public nint LParam; }

    [DllImport("user32")] static extern bool GetCursorPos(out PointInt32 pt);
    [DllImport("user32")] static extern nint MonitorFromPoint(PointInt32 pt, uint flags);
    [DllImport("user32")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("shell32")] static extern nuint SHAppBarMessage(uint msg, ref AppBarData data);
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] internal static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32")] static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32")] static extern bool SetWindowPos(nint hwnd, nint order, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] static extern bool ClientToScreen(nint hwnd, ref PointInt32 pt);
    [DllImport("gdi32")] static extern nint CreateRoundRectRgn(int x, int y, int right, int bottom, int w, int h);
    [DllImport("gdi32")] static extern bool DeleteObject(nint obj);
    [DllImport("user32")] static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    internal static nint Handle(Window window) => WinRT.Interop.WindowNative.GetWindowHandle(window);

    internal static void ApplyWindowChrome(Window window, bool dark, bool noBorder = false)
    {
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_BORDER_COLOR = 34;
        const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
        const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);
        nint h = Handle(window);
        if (h == 0) return;
        int useDark = dark ? 1 : 0;
        DwmSetWindowAttribute(h, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
        int borderColor = noBorder
            ? DWMWA_COLOR_NONE
            : (dark ? 0x00343434 : DWMWA_COLOR_DEFAULT);
        DwmSetWindowAttribute(h, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    internal static (Rect Area, double Scale) WorkArea(PointInt32? anchor = null)
    {
        var (area, _, scale) = WorkAreaWithMonitor(anchor);
        return (area, scale);
    }

    internal static (Rect Work, Rect Monitor, double Scale) WorkAreaWithMonitor(PointInt32? anchor = null)
    {
        if (!GetCursorPos(out var cursor)) cursor = default;
        nint monitor = MonitorFromPoint(anchor ?? cursor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfoW(monitor, ref info);
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96d : 1;
        return (info.rcWork, info.Monitor, scale);
    }

    internal static int TaskbarEdge(Rect monitor, Rect work)
    {
        if (work.Top > monitor.Top) return 1;       // ABE_TOP
        if (work.Bottom < monitor.Bottom) return 3; // ABE_BOTTOM
        if (work.Left > monitor.Left) return 0;     // ABE_LEFT
        if (work.Right < monitor.Right) return 2;   // ABE_RIGHT
        var abd = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
        if (SHAppBarMessage(5, ref abd) != 0 && abd.Edge <= 3) return (int)abd.Edge;
        return 3;
    }

    internal static void Floating(Window window, bool hud)
    {
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(!hud, false);
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        window.AppWindow.SetPresenter(presenter);
        window.AppWindow.IsShownInSwitchers = false;
        const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000, WS_EX_LAYERED = 0x80000;
        nint h = Handle(window);
        var style = GetWindowLongPtrW(h, -20) | WS_EX_TOOLWINDOW;
        SetWindowLongPtrW(h, -20, hud ? style | WS_EX_NOACTIVATE | WS_EX_LAYERED : style);
    }

    internal static void HudStyle(nint hwnd, bool locked, int opacity, int width, int height, int diameter)
    {
        const int WS_EX_TRANSPARENT = 0x20;
        var style = GetWindowLongPtrW(hwnd, -20);
        SetWindowLongPtrW(hwnd, -20, locked ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT);
        SetLayeredWindowAttributes(hwnd, 0, (byte)(opacity * 255 / 100), 2);
        // Clip strictly to the client rect so OverlappedPresenter's 3px WS_DLGFRAME border
        // never leaks as a white rim around the dark-mode HUD.
        int x0 = 0, y0 = 0, x1 = width, y1 = height;
        if (GetWindowRect(hwnd, out var wr) && GetClientRect(hwnd, out var cr))
        {
            var origin = new PointInt32(0, 0);
            if (ClientToScreen(hwnd, ref origin))
            {
                int cw = cr.Right - cr.Left;
                int ch = cr.Bottom - cr.Top;
                if (cw > 0 && ch > 0)
                {
                    x0 = Math.Max(0, origin.X - wr.Left);
                    y0 = Math.Max(0, origin.Y - wr.Top);
                    x1 = x0 + cw;
                    y1 = y0 + ch;
                }
            }
        }
        var region = CreateRoundRectRgn(x0, y0, x1 + 1, y1 + 1, diameter, diameter);
        if (region != 0 && SetWindowRgn(hwnd, region, true) == 0) DeleteObject(region);
        SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x33); // no activate, no move/size, frame changed
    }
}
