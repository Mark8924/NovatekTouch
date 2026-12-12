// FpsHudForm.cs - Lightweight MSI Afterburner-style draggable & lockable FPS/Telemetry OSD
// Powered by Intel PresentMon ETW (zero DLL injection, works across DX9/11/12, Vulkan, OpenGL, ARM64/x64/x86).
// Compatible with .NET Framework 4.x C# 5.0 (csc.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using ShengAudioEq;

namespace ShengFpsHud {

public class FpsHudConfig {
    const string RegSubKey = @"Software\WinSheng\SurfaceMode";

    public bool Enabled = false;
    public bool IsDark = false;          // Default Light theme
    public bool Locked = false;          // false = mouse/touch draggable; true = click-through locked
    public int PosX = -1;                // -1 = default top-left
    public int PosY = -1;
    public bool ShowApi = true;          // DX12 / DX11 / DX10 / DX9 / DX8 / DX7 / VULKAN / OGL
    public bool ShowFrameStats = true;   // 1% Low + Frametime ms
    public bool ShowGpuCpuMs = true;     // GPU ms / CPU ms + PresentMode
    public bool ShowGraph = true;        // Live Frametime Graph
    public bool ShowSystem = true;       // CPU% + RAM + Battery % & Wattage (W) + Perf tier

    static bool ReadBool(RegistryKey k, string name, bool defVal) {
        if (k == null) return defVal;
        object v = k.GetValue(name);
        if (v is int) return ((int)v) != 0;
        return defVal;
    }

    static int ReadInt(RegistryKey k, string name, int defVal) {
        if (k == null) return defVal;
        object v = k.GetValue(name);
        if (v is int) return (int)v;
        return defVal;
    }

    public static FpsHudConfig Load() {
        var c = new FpsHudConfig();
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegSubKey)) {
                c.Enabled = ReadBool(k, "FpsHudEnabled", false);
                c.IsDark = ReadBool(k, "FpsHudIsDark", false);
                c.Locked = ReadBool(k, "FpsHudLocked", false);
                c.PosX = ReadInt(k, "FpsHudPosX", -1);
                c.PosY = ReadInt(k, "FpsHudPosY", -1);
                c.ShowApi = ReadBool(k, "FpsHudShowApi", true);
                c.ShowFrameStats = ReadBool(k, "FpsHudShowFrameStats", true);
                c.ShowGpuCpuMs = ReadBool(k, "FpsHudShowGpuCpuMs", true);
                c.ShowGraph = ReadBool(k, "FpsHudShowGraph", true);
                c.ShowSystem = ReadBool(k, "FpsHudShowSystem", true);
            }
        } catch {}
        return c;
    }

    public void Save() {
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegSubKey)) {
                if (k != null) {
                    k.SetValue("FpsHudEnabled", Enabled ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudIsDark", IsDark ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudLocked", Locked ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudPosX", PosX, RegistryValueKind.DWord);
                    k.SetValue("FpsHudPosY", PosY, RegistryValueKind.DWord);
                    k.SetValue("FpsHudShowApi", ShowApi ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudShowFrameStats", ShowFrameStats ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudShowGpuCpuMs", ShowGpuCpuMs ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudShowGraph", ShowGraph ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("FpsHudShowSystem", ShowSystem ? 1 : 0, RegistryValueKind.DWord);
                }
            }
        } catch {}
    }
}

public class FpsHudForm : Form {
    const string PresentMonPath = @"C:\WinSheng\tools\PresentMon.exe";

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_TOPMOST = 0x00000008;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    const int WM_NCHITTEST = 0x0084;
    const int HTTRANSPARENT = -1;

    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_FRAMECHANGED = 0x0020;
    const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    struct FILETIME { public uint Low; public uint High; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MEMORYSTATUSEX {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_BATTERY_STATE {
        public byte AcOnLine;
        public byte BatteryPresent;
        public byte Charging;
        public byte Discharging;
        public byte Spare1_0, Spare1_1, Spare1_2;
        public byte Tag;
        public uint MaxCapacity;
        public uint RemainingCapacity;
        public int Rate;
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MODULEENTRY32W {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("powrprof.dll")]
    static extern uint CallNtPowerInformation(int InformationLevel, IntPtr InputBuffer, uint InputBufferLength,
        out SYSTEM_BATTERY_STATE OutputBuffer, uint OutputBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("psapi.dll", SetLastError = true)]
    static extern bool EnumProcessModulesEx(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded, uint dwFilterFlag);

    [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint GetModuleBaseNameW(IntPtr hProcess, IntPtr hModule, System.Text.StringBuilder lpBaseName, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);

    const uint TH32CS_SNAPMODULE = 0x00000008;
    const uint TH32CS_SNAPMODULE32 = 0x00000010;
    const uint PROCESS_QUERY_INFORMATION = 0x0400;
    const uint PROCESS_VM_READ = 0x0010;
    const uint LIST_MODULES_ALL = 0x03;

    struct FrameSample {
        public long TickMs;
        public int Pid;
        public string App;
        public string Runtime;
        public string PresentMode;
        public double MsBetween;
        public double MsCpu;
        public double MsGpu;
    }

    readonly object dataLock = new object();
    readonly List<FrameSample> samples = new List<FrameSample>(512);
    readonly List<double> graphHistory = new List<double>(64);
    const int MaxGraphPoints = 48;

    readonly float uiScale;
    FpsHudConfig cfg;
    volatile bool running;
    Process pmProc;
    Thread readerThread;
    System.Windows.Forms.Timer uiTimer;
    int tickCounter;

    // Drag state (works smoothly for mouse & direct finger touch without stealing focus)
    bool dragging;
    Point dragStartScreen;
    Point dragStartForm;

    // Cached per-PID API detection
    int cachedApiPid;
    long cachedApiTick;
    string cachedApiName = "";

    // System stats
    ulong prevIdle, prevKernel, prevUser;
    bool hasPrevCpu;
    int sysCpuPct;
    double ramUsedGb;
    int batPct = -1;
    double batWatts = 0.0;
    bool batHasWatts;
    bool batCharging;
    string perfTag = "";

    // Rendered snapshot
    double snapFps;
    double snapLow1;
    double snapFrameMs;
    double snapGpuMs;
    double snapCpuMs;
    string snapApp = "等待画面";
    string snapApi = "IDLE";
    string snapMode = "";
    bool hasLiveFrames;
    bool pmMissing;

    Font fontBig, fontApi, fontLabel, fontVal, fontSub;
    readonly Func<string> perfTagProvider;

    int S(int px) { return Math.Max(1, (int)Math.Round(px * uiScale)); }

    public FpsHudConfig Config { get { return cfg; } }

    static long GetExStyle(IntPtr h) {
        return IntPtr.Size == 8 ? GetWindowLongPtr64(h, GWL_EXSTYLE).ToInt64() : (long)GetWindowLong32(h, GWL_EXSTYLE);
    }

    static void SetExStyle(IntPtr h, long ex) {
        if (IntPtr.Size == 8) SetWindowLongPtr64(h, GWL_EXSTYLE, new IntPtr(ex));
        else SetWindowLong32(h, GWL_EXSTYLE, (int)ex);
    }

    public FpsHudForm(uint dpi, FpsHudConfig config, Func<string> getPerfTag) {
        uiScale = Math.Max(1.0f, dpi / 96.0f);
        cfg = config ?? new FpsHudConfig();
        perfTagProvider = getPerfTag;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        Opacity = 0.92;
        Cursor = cfg.Locked ? Cursors.Default : Cursors.SizeAll;

        fontBig = new Font("Consolas", Math.Max(15f, 16.5f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontApi = new Font("Consolas", Math.Max(11.5f, 12.2f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontLabel = new Font("Consolas", Math.Max(11f, 11.8f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontVal = new Font("Consolas", Math.Max(11.5f, 12.5f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontSub = new Font("Microsoft YaHei UI", Math.Max(10.5f, 11f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);

        ApplyBounds(false);

        uiTimer = new System.Windows.Forms.Timer();
        uiTimer.Interval = 400;
        uiTimer.Tick += OnUiTick;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (cfg != null && cfg.Locked) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
        SyncClickThroughStyle();
    }

    void SyncClickThroughStyle() {
        if (!IsHandleCreated) return;
        long ex = GetExStyle(Handle);
        if (cfg.Locked) ex |= WS_EX_TRANSPARENT;
        else ex &= ~((long)WS_EX_TRANSPARENT);
        SetExStyle(Handle, ex);
        SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_FRAMECHANGED);
        Cursor = cfg.Locked ? Cursors.Default : Cursors.SizeAll;
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == WM_MOUSEACTIVATE) {
            m.Result = new IntPtr(MA_NOACTIVATE);
            return;
        }
        if (m.Msg == WM_NCHITTEST && cfg != null && cfg.Locked) {
            m.Result = new IntPtr(HTTRANSPARENT);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        if (cfg.Locked || e.Button != MouseButtons.Left) return;
        dragging = true;
        dragStartScreen = Cursor.Position;
        dragStartForm = Location;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        if (!dragging || cfg.Locked) return;
        Point cur = Cursor.Position;
        int nx = dragStartForm.X + (cur.X - dragStartScreen.X);
        int ny = dragStartForm.Y + (cur.Y - dragStartScreen.Y);
        Point clamped = ClampToScreen(nx, ny, Width, Height);
        Location = clamped;
        if (IsHandleCreated) {
            SetWindowPos(Handle, HWND_TOPMOST, clamped.X, clamped.Y, Width, Height, SWP_NOACTIVATE | SWP_NOSIZE);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        if (!dragging) return;
        dragging = false;
        Capture = false;
        cfg.PosX = Left;
        cfg.PosY = Top;
        cfg.Save();
    }

    Point ClampToScreen(int x, int y, int w, int h) {
        Rectangle bounds = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : new Rectangle(0, 0, 1920, 1080);
        int minX = bounds.Left + S(4);
        int minY = bounds.Top + S(4);
        int maxX = Math.Max(minX, bounds.Right - w - S(4));
        int maxY = Math.Max(minY, bounds.Bottom - h - S(4));
        return new Point(Math.Max(minX, Math.Min(maxX, x)), Math.Max(minY, Math.Min(maxY, y)));
    }

    public void ApplyConfig(FpsHudConfig updated) {
        if (updated != null) cfg = updated;
        ApplyBounds(false);
        SyncClickThroughStyle();
        Invalidate();
    }

    public void ResetPosition() {
        cfg.PosX = -1;
        cfg.PosY = -1;
        cfg.Save();
        ApplyBounds(true);
    }

    void ApplyBounds(bool forceTopLeft) {
        bool hasMultiRow = cfg.ShowGpuCpuMs || cfg.ShowGraph || cfg.ShowSystem;

        int w;
        if (hasMultiRow) {
            w = S(276);
        } else if (cfg.ShowFrameStats) {
            w = cfg.ShowApi ? S(238) : S(190);
        } else if (cfg.ShowApi) {
            w = S(116);
        } else {
            // Pure FPS-only ultra-tight compact pill
            w = S(72);
        }

        int h;
        if (!hasMultiRow) {
            h = S(28);
        } else {
            h = S(7) + S(22);
            if (cfg.ShowGpuCpuMs) h += S(20);
            if (cfg.ShowGraph) h += S(28);
            if (cfg.ShowSystem) h += S(20);
            h += S(6);
        }

        Size = new Size(w, h);

        Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : new Rectangle(0, 0, 1920, 1080);
        int tx = (!forceTopLeft && cfg.PosX >= 0) ? cfg.PosX : (wa.Left + S(12));
        int ty = (!forceTopLeft && cfg.PosY >= 0) ? cfg.PosY : (wa.Top + S(12));
        Location = ClampToScreen(tx, ty, w, h);
        UpdateRoundedRegion();
        if (IsHandleCreated) {
            SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE);
        }
    }

    void UpdateRoundedRegion() {
        int r = S(7);
        using (var path = new GraphicsPath()) {
            int d = r * 2;
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(Width - d, 0, d, d, 270, 90);
            path.AddArc(Width - d, Height - d, d, d, 0, 90);
            path.AddArc(0, Height - d, d, d, 90, 90);
            path.CloseFigure();
            Region = new Region(path);
        }
    }

    public void StartOverlay() {
        if (running) {
            ApplyConfig(cfg);
            return;
        }
        running = true;
        pmMissing = !File.Exists(PresentMonPath);
        if (!pmMissing) {
            readerThread = new Thread(PresentMonLoop);
            readerThread.IsBackground = true;
            readerThread.Name = "PresentMonHudReader";
            readerThread.Start();
        }
        SampleSystemStats();
        uiTimer.Start();
        if (!Visible) Show();
        SyncClickThroughStyle();
        SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Invalidate();
    }

    public void StopOverlay() {
        running = false;
        try { uiTimer.Stop(); } catch {}
        StopPresentMonProcess();
        try { if (Visible) Hide(); } catch {}
    }

    void StopPresentMonProcess() {
        Process p = Interlocked.Exchange(ref pmProc, null);
        if (p != null) {
            try { if (!p.HasExited) p.Kill(); } catch {}
            try { p.Dispose(); } catch {}
        }
    }

    static bool IsIgnoredSystemApp(string app) {
        if (string.IsNullOrEmpty(app)) return true;
        string low = app.ToLowerInvariant();
        return low == "dwm.exe" || low == "explorer.exe" || low == "shengsurfacemode.exe"
            || low == "shellexperiencehost.exe" || low == "startmenuexperiencehost.exe"
            || low == "textinputhost.exe" || low == "searchhost.exe" || low == "tabtip.exe"
            || low == "tabtip32.exe";
    }

    static double ParseDoubleSafe(string[] cols, int idx) {
        if (idx < 0 || idx >= cols.Length) return -1.0;
        string s = cols[idx];
        if (string.IsNullOrEmpty(s) || s == "NA") return -1.0;
        double v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : -1.0;
    }

    static string ShortenPresentMode(string pm) {
        if (string.IsNullOrEmpty(pm)) return "";
        if (pm.IndexOf("Independent Flip", StringComparison.OrdinalIgnoreCase) >= 0) return "iFlip";
        if (pm.IndexOf("Composed: Flip", StringComparison.OrdinalIgnoreCase) >= 0) return "cFlip";
        if (pm.IndexOf("Legacy Flip", StringComparison.OrdinalIgnoreCase) >= 0) return "Flip";
        if (pm.IndexOf("Composed: Copy", StringComparison.OrdinalIgnoreCase) >= 0) return "Copy";
        return "";
    }

    static List<string> EnumLoadedModuleNames(int pid) {
        var names = new List<string>(128);
        IntPtr hProc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (hProc != IntPtr.Zero) {
            try {
                IntPtr[] mods = new IntPtr[512];
                uint needed = 0;
                if (EnumProcessModulesEx(hProc, mods, (uint)(mods.Length * IntPtr.Size), out needed, LIST_MODULES_ALL) && needed > 0) {
                    int count = (int)Math.Min((long)mods.Length, (long)(needed / (uint)IntPtr.Size));
                    var sb = new System.Text.StringBuilder(260);
                    for (int i = 0; i < count; i++) {
                        sb.Length = 0;
                        if (GetModuleBaseNameW(hProc, mods[i], sb, (uint)sb.Capacity) > 0) {
                            names.Add(sb.ToString().ToLowerInvariant());
                        }
                    }
                    if (names.Count > 0) return names;
                }
            } catch {
            } finally {
                CloseHandle(hProc);
            }
        }
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)pid);
        if (snap != IntPtr.Zero && snap != new IntPtr(-1)) {
            try {
                var me = new MODULEENTRY32W();
                me.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                if (Module32FirstW(snap, ref me)) {
                    do {
                        if (!string.IsNullOrEmpty(me.szModule)) names.Add(me.szModule.ToLowerInvariant());
                    } while (Module32NextW(snap, ref me));
                }
            } catch {
            } finally {
                CloseHandle(snap);
            }
        }
        return names;
    }

    public static string DetectLiveApiForPid(int pid, string presentRuntime) {
        if (pid <= 4) return string.IsNullOrEmpty(presentRuntime) ? "DX11" : presentRuntime;
        List<string> mods = EnumLoadedModuleNames(pid);
        if (mods.Count > 0) {
            bool hasD12 = false, hasD11 = false, hasD10 = false, hasD9 = false, hasD8 = false, hasDdraw = false;
            bool hasOgl = false, hasOglZink = false, hasOglNative = false, hasVk = false, hasVkIcd = false;
            bool hasA740D11 = false, hasA740D12 = false;
            for (int i = 0; i < mods.Count; i++) {
                string n = mods[i];
                if (n == "d3d12.dll" || n == "d3d12core.dll") hasD12 = true;
                else if (n == "adreno740_d3d12umd.dll" || n == "adreno740_d3d12umd_x86.dll") hasA740D12 = true;
                else if (n == "d3d11.dll") hasD11 = true;
                else if (n == "adreno740_d3d11umd.dll" || n == "adreno740_d3d11umd_x86.dll") hasA740D11 = true;
                else if (n == "d3d10.dll" || n == "d3d10_1.dll" || n == "d3d10core.dll") hasD10 = true;
                else if (n == "d3d9.dll") hasD9 = true;
                else if (n == "d3d8.dll") hasD8 = true;
                else if (n == "ddraw.dll") hasDdraw = true;
                else if (n == "opengl32.dll") hasOgl = true;
                else if (n == "adreno740_ogl_freedreno.dll" || n == "adreno740_ogl_freedreno_x86.dll") hasOglNative = true;
                else if (n == "adreno740_ogl.dll" || n == "adreno740_ogl_x86.dll") hasOglZink = true;
                else if (n == "vulkan-1.dll") hasVk = true;
                else if (n == "vulkan_freedreno.dll" || n == "vulkan_freedreno_x86.dll") hasVkIcd = true;
            }
            bool rtD3d9 = (presentRuntime != null && presentRuntime.Equals("D3D9", StringComparison.OrdinalIgnoreCase));
            if (hasD8) return "DX8";
            if (rtD3d9) return "DX9";
            if (hasOglNative) return "OGL原生";
            if (hasOglZink) return "OGL";
            if (hasD9 && hasVk) return "DX9(VK)";
            if (hasD9 && !hasD11 && !hasD12 && !hasA740D11 && !hasA740D12) return "DX9";
            if (hasDdraw && !hasD11 && !hasD12 && !hasOgl && !hasVk) return "DX7";
            if (hasA740D12 || hasD12) return "DX12";
            if (hasVk && hasVkIcd) return "VULKAN";
            if (hasD10 && !hasD11) return "DX10";
            if (hasA740D11 || hasD11) return "DX11";
            if (hasOgl) return "OGL";
            if (hasVk) return "VULKAN";
        }
        if (presentRuntime != null && presentRuntime.Equals("D3D9", StringComparison.OrdinalIgnoreCase)) return "DX9";
        return "DX11";
    }

    void PresentMonLoop() {
        while (running) {
            try {
                var psi = new ProcessStartInfo();
                psi.FileName = PresentMonPath;
                psi.Arguments = "--output_stdout --stop_existing_session --no_console_stats";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                Process p = Process.Start(psi);
                if (p == null) { Thread.Sleep(1500); continue; }
                Interlocked.Exchange(ref pmProc, p);

                int idxApp = -1, idxPid = -1, idxRt = -1, idxMode = -1, idxMsBetween = -1, idxCpu = -1, idxGpu = -1;
                string line;
                while (running && (line = p.StandardOutput.ReadLine()) != null) {
                    if (line.Length == 0) continue;
                    string[] cols = line.Split(',');
                    if (idxMsBetween < 0) {
                        for (int i = 0; i < cols.Length; i++) {
                            string h = cols[i].Trim();
                            if (h.Equals("Application", StringComparison.OrdinalIgnoreCase)) idxApp = i;
                            else if (h.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)) idxPid = i;
                            else if (h.Equals("PresentRuntime", StringComparison.OrdinalIgnoreCase)) idxRt = i;
                            else if (h.Equals("PresentMode", StringComparison.OrdinalIgnoreCase)) idxMode = i;
                            else if (h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)) idxMsBetween = i;
                            else if (h.Equals("MsCPUBusy", StringComparison.OrdinalIgnoreCase)) idxCpu = i;
                            else if (h.Equals("MsGPUBusy", StringComparison.OrdinalIgnoreCase)) idxGpu = i;
                        }
                        continue;
                    }
                    double ms = ParseDoubleSafe(cols, idxMsBetween);
                    if (ms <= 0.05 || ms > 5000.0) continue;

                    int pid = 0;
                    if (idxPid >= 0 && idxPid < cols.Length) int.TryParse(cols[idxPid], out pid);
                    string app = (idxApp >= 0 && idxApp < cols.Length) ? cols[idxApp].Trim() : "";
                    string rt = (idxRt >= 0 && idxRt < cols.Length) ? cols[idxRt].Trim() : "";
                    string pmode = (idxMode >= 0 && idxMode < cols.Length) ? cols[idxMode].Trim() : "";
                    double cpuMs = ParseDoubleSafe(cols, idxCpu);
                    double gpuMs = ParseDoubleSafe(cols, idxGpu);

                    var sample = new FrameSample {
                        TickMs = Environment.TickCount,
                        Pid = pid,
                        App = app,
                        Runtime = rt,
                        PresentMode = pmode,
                        MsBetween = ms,
                        MsCpu = cpuMs,
                        MsGpu = gpuMs
                    };

                    lock (dataLock) {
                        samples.Add(sample);
                        if (samples.Count > 1200) samples.RemoveRange(0, samples.Count - 800);
                    }
                }
                StopPresentMonProcess();
            } catch {
                StopPresentMonProcess();
            }
            if (running) Thread.Sleep(1000);
        }
    }

    static ulong FtToUlong(FILETIME ft) { return (((ulong)ft.High) << 32) | ft.Low; }

    void SampleSystemStats() {
        try {
            FILETIME idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user)) {
                ulong i = FtToUlong(idle), k = FtToUlong(kernel), u = FtToUlong(user);
                if (hasPrevCpu) {
                    ulong di = i - prevIdle;
                    ulong dt = (k - prevKernel) + (u - prevUser);
                    if (dt > 0) {
                        double busy = 100.0 * (1.0 - ((double)di / (double)dt));
                        sysCpuPct = Math.Max(0, Math.Min(100, (int)Math.Round(busy)));
                    }
                }
                prevIdle = i; prevKernel = k; prevUser = u;
                hasPrevCpu = true;
            }
        } catch {}

        try {
            MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref ms)) {
                ramUsedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            }
        } catch {}

        try {
            SYSTEM_BATTERY_STATE sbs;
            if (CallNtPowerInformation(5, IntPtr.Zero, 0, out sbs, (uint)Marshal.SizeOf(typeof(SYSTEM_BATTERY_STATE))) == 0
                && sbs.BatteryPresent != 0 && sbs.MaxCapacity > 0) {
                batPct = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 * sbs.RemainingCapacity / sbs.MaxCapacity)));
                batCharging = (sbs.Charging != 0);
                if (sbs.Rate != int.MinValue && Math.Abs(sbs.Rate) <= 150000) {
                    batWatts = sbs.Rate / 1000.0;
                    batHasWatts = true;
                } else {
                    batHasWatts = false;
                }
            }
        } catch {}

        try {
            if (perfTagProvider != null) perfTag = perfTagProvider() ?? "";
        } catch {}
    }

    void OnUiTick(object sender, EventArgs e) {
        if (!running) return;
        tickCounter++;
        if ((tickCounter % 2) == 1) SampleSystemStats();
        ComputeMetrics();
        Invalidate();

        if (!dragging && (tickCounter % 5) == 0 && Visible) {
            SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
        }
    }

    void ComputeMetrics() {
        long now = Environment.TickCount;
        uint fgPid = 0;
        try {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
        } catch {}

        List<FrameSample> recent = new List<FrameSample>(256);
        lock (dataLock) {
            int keepFrom = 0;
            for (int i = 0; i < samples.Count; i++) {
                long age = unchecked(now - samples[i].TickMs);
                if (age >= 0 && age <= 1200) { keepFrom = i; break; }
                keepFrom = i + 1;
            }
            if (keepFrom > 0 && keepFrom <= samples.Count) samples.RemoveRange(0, keepFrom);
            recent.AddRange(samples);
        }

        if (recent.Count == 0) {
            hasLiveFrames = false;
            snapApp = pmMissing ? "缺少 PresentMon" : "桌面空闲";
            snapApi = "IDLE";
            snapMode = "";
            return;
        }

        int chosenPid = 0;
        if (fgPid != 0) {
            for (int i = recent.Count - 1; i >= 0; i--) {
                if (recent[i].Pid == (int)fgPid && !IsIgnoredSystemApp(recent[i].App)) {
                    chosenPid = recent[i].Pid;
                    break;
                }
            }
        }
        if (chosenPid == 0) {
            var counts = new Dictionary<int, int>();
            int bestPid = 0, bestCount = 0;
            for (int i = 0; i < recent.Count; i++) {
                if (IsIgnoredSystemApp(recent[i].App)) continue;
                int c;
                counts.TryGetValue(recent[i].Pid, out c);
                c++;
                counts[recent[i].Pid] = c;
                if (c > bestCount) { bestCount = c; bestPid = recent[i].Pid; }
            }
            chosenPid = bestPid;
        }
        if (chosenPid == 0) chosenPid = recent[recent.Count - 1].Pid;

        var ftList = new List<double>(128);
        double sumMs = 0, sumGpu = 0, sumCpu = 0;
        int cntGpu = 0, cntCpu = 0;
        string appName = "", pMode = "", rt = "";
        for (int i = 0; i < recent.Count; i++) {
            FrameSample fs = recent[i];
            if (fs.Pid != chosenPid) continue;
            ftList.Add(fs.MsBetween);
            sumMs += fs.MsBetween;
            if (fs.MsGpu >= 0) { sumGpu += fs.MsGpu; cntGpu++; }
            if (fs.MsCpu >= 0) { sumCpu += fs.MsCpu; cntCpu++; }
            if (!string.IsNullOrEmpty(fs.App)) appName = fs.App;
            if (!string.IsNullOrEmpty(fs.PresentMode)) pMode = fs.PresentMode;
            if (!string.IsNullOrEmpty(fs.Runtime)) rt = fs.Runtime;
        }

        if (ftList.Count == 0 || sumMs <= 0) {
            hasLiveFrames = false;
            return;
        }

        double avgMs = sumMs / ftList.Count;
        ftList.Sort();
        int idx99 = Math.Min(ftList.Count - 1, (int)Math.Floor(ftList.Count * 0.99));
        double p99Ms = ftList[idx99];

        if (chosenPid != cachedApiPid || unchecked(now - cachedApiTick) > 2500) {
            cachedApiPid = chosenPid;
            cachedApiTick = now;
            cachedApiName = appName.Equals("dwm.exe", StringComparison.OrdinalIgnoreCase)
                ? "DWM"
                : DetectLiveApiForPid(chosenPid, rt);
        }

        hasLiveFrames = true;
        snapFrameMs = avgMs;
        snapFps = Math.Min(999.0, 1000.0 / avgMs);
        snapLow1 = (p99Ms > 0.1) ? Math.Min(snapFps, 1000.0 / p99Ms) : snapFps;
        snapGpuMs = (cntGpu > 0) ? (sumGpu / cntGpu) : -1.0;
        snapCpuMs = (cntCpu > 0) ? (sumCpu / cntCpu) : -1.0;
        snapApi = string.IsNullOrEmpty(cachedApiName) ? "DX11" : cachedApiName;
        if (appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) appName = appName.Substring(0, appName.Length - 4);
        if (appName.Length > 12) appName = appName.Substring(0, 11) + "…";
        snapApp = string.IsNullOrEmpty(appName) ? "App" : appName;
        snapMode = ShortenPresentMode(pMode);

        graphHistory.Clear();
        int rawStart = Math.Max(0, recent.Count - MaxGraphPoints * 2);
        for (int i = rawStart; i < recent.Count; i++) {
            if (recent[i].Pid != chosenPid) continue;
            graphHistory.Add(recent[i].MsBetween);
            if (graphHistory.Count > MaxGraphPoints) graphHistory.RemoveAt(0);
        }
    }

    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        bool dark = cfg.IsDark;
        Color bgCol = dark ? Color.FromArgb(15, 19, 26) : Color.FromArgb(245, 248, 252);
        Color bdCol = dark ? Color.FromArgb(95, 255, 158, 44) : Color.FromArgb(202, 214, 229);
        Color colAmber = dark ? Color.FromArgb(255, 162, 46) : Color.FromArgb(196, 92, 0);
        Color colCyan = dark ? Color.FromArgb(68, 200, 255) : Color.FromArgb(15, 108, 189);
        Color colViolet = dark ? Color.FromArgb(186, 154, 255) : Color.FromArgb(109, 64, 204);
        Color colGreen = dark ? Color.FromArgb(88, 232, 134) : Color.FromArgb(21, 128, 61);
        Color colRed = dark ? Color.FromArgb(255, 104, 104) : Color.FromArgb(204, 41, 41);
        Color colMuted = dark ? Color.FromArgb(164, 178, 198) : Color.FromArgb(92, 106, 126);
        Color colText = dark ? Color.FromArgb(245, 248, 252) : Color.FromArgb(20, 28, 38);
        Color graphBg = dark ? Color.FromArgb(24, 30, 40) : Color.FromArgb(232, 239, 248);
        Color graphBd = dark ? Color.FromArgb(46, 58, 76) : Color.FromArgb(205, 218, 234);
        Color gripCol = dark ? Color.FromArgb(90, 140, 160, 185) : Color.FromArgb(140, 156, 176);

        g.Clear(bgCol);
        using (var pen = new Pen(bdCol, 1f)) {
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        Color colFpsVal = !hasLiveFrames ? colMuted
            : (snapFps >= 55.0 ? colGreen : (snapFps >= 30.0 ? colAmber : colRed));

        bool hasMultiRow = cfg.ShowGpuCpuMs || cfg.ShowGraph || cfg.ShowSystem;
        string fpsTxt = hasLiveFrames ? string.Format(CultureInfo.InvariantCulture, "{0:0}", snapFps) : "--";

        // Ultra-compact single-row mode (FPS only, or API + FPS only): pixel-perfect centered both X & Y
        if (!hasMultiRow && !cfg.ShowFrameStats) {
            if (!cfg.ShowApi) {
                Size sLbl = TextRenderer.MeasureText(g, "FPS", fontApi, new Size(100, 40), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                Size sVal = TextRenderer.MeasureText(g, fpsTxt, fontBig, new Size(100, 40), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                int gap = S(5);
                int totW = sLbl.Width + gap + sVal.Width;
                int sx = (Width - totW) / 2;
                Rectangle rLbl = new Rectangle(sx, 0, sLbl.Width + S(2), Height);
                Rectangle rVal = new Rectangle(sx + sLbl.Width + gap, 0, sVal.Width + S(2), Height);
                TextRenderer.DrawText(g, "FPS", fontApi, rLbl, colAmber, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, fpsTxt, fontBig, rVal, colFpsVal, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            } else {
                string apiTxt = snapApi;
                Color apiCol = (apiTxt == "VULKAN" || apiTxt == "OGL原生") ? colGreen
                    : (apiTxt == "DX11" || apiTxt == "DX12" || apiTxt == "DX10" ? colCyan : colAmber);
                Size sApi = TextRenderer.MeasureText(g, apiTxt, fontApi, new Size(120, 40), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                Size sVal = TextRenderer.MeasureText(g, fpsTxt, fontBig, new Size(100, 40), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                Size sFps = TextRenderer.MeasureText(g, "FPS", fontLabel, new Size(80, 40), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                int gap1 = S(6), gap2 = S(4);
                int totW = sApi.Width + gap1 + sVal.Width + gap2 + sFps.Width;
                int sx = Math.Max(S(6), (Width - totW) / 2);
                TextRenderer.DrawText(g, apiTxt, fontApi, new Rectangle(sx, 0, sApi.Width + S(2), Height), apiCol, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                sx += sApi.Width + gap1;
                TextRenderer.DrawText(g, fpsTxt, fontBig, new Rectangle(sx, 0, sVal.Width + S(2), Height), colFpsVal, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                sx += sVal.Width + gap2;
                TextRenderer.DrawText(g, "FPS", fontLabel, new Rectangle(sx, 0, sFps.Width + S(2), Height), colAmber, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            return;
        }

        int padX = S(10);
        int padR = S(10);
        int row1H = hasMultiRow ? S(22) : Height;
        int y = hasMultiRow ? S(6) : 0;

        // Row 1: [API] FPS [+ ms 低帧]
        int x = padX;
        if (cfg.ShowApi) {
            string apiTxt = snapApi;
            Color apiCol = (apiTxt == "VULKAN" || apiTxt == "OGL原生") ? colGreen
                : (apiTxt == "DX11" || apiTxt == "DX12" || apiTxt == "DX10" ? colCyan : colAmber);
            Size apiSz = TextRenderer.MeasureText(g, apiTxt, fontApi, new Size(200, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, apiTxt, fontApi, new Rectangle(x, y, apiSz.Width + S(2), row1H), apiCol,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            x += Math.Max(S(36), apiSz.Width + S(7));
        } else {
            Size lSz = TextRenderer.MeasureText(g, "FPS", fontApi, new Size(80, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "FPS", fontApi, new Rectangle(x, y, lSz.Width + S(2), row1H), colAmber,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            x += lSz.Width + S(6);
        }

        Size fpsSz = TextRenderer.MeasureText(g, fpsTxt, fontBig, new Size(100, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, fpsTxt, fontBig, new Rectangle(x, y, fpsSz.Width + S(2), row1H), colFpsVal,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        x += Math.Max(S(24), fpsSz.Width + S(4));
        if (cfg.ShowApi) {
            Size uSz = TextRenderer.MeasureText(g, "FPS", fontLabel, new Size(80, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "FPS", fontLabel, new Rectangle(x, y, uSz.Width + S(2), row1H), colAmber,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            x += uSz.Width + S(4);
        }

        if (cfg.ShowFrameStats) {
            string stTxt = hasLiveFrames
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms  \u4F4E\u5E27 {1:0}", snapFrameMs, snapLow1)
                : "--ms  \u4F4E\u5E27 --";
            Rectangle rSt = new Rectangle(x, y, Math.Max(10, Width - x - padR), row1H);
            TextRenderer.DrawText(g, stTxt, fontSub, rSt, colText,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        if (!hasMultiRow) return;
        y += S(22);

        // Row 2: GPU ms | CPU ms | App name (clean, no cryptic Copy/Flip tags)
        if (cfg.ShowGpuCpuMs) {
            string gpuStr = (hasLiveFrames && snapGpuMs >= 0) ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms", snapGpuMs) : "--";
            string cpuStr = (hasLiveFrames && snapCpuMs >= 0) ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms", snapCpuMs) : "--";
            DrawSeg(g, "GPU", fontLabel, colCyan, padX, y);
            DrawSeg(g, gpuStr, fontVal, colText, padX + S(26), y);
            DrawSeg(g, "CPU", fontLabel, colViolet, padX + S(78), y);
            DrawSeg(g, cpuStr, fontVal, colText, padX + S(104), y);

            Rectangle rApp = new Rectangle(padX + S(152), y - S(1), Math.Max(10, Width - (padX + S(152)) - padR), S(18));
            TextRenderer.DrawText(g, snapApp, fontSub, rApp, colMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += S(20);
        }

        // Row 3: Live Frametime Graph (0..33.3ms)
        if (cfg.ShowGraph) {
            Rectangle gr = new Rectangle(padX, y + S(1), Math.Max(20, Width - padX - padR), S(23));
            using (var bg = new SolidBrush(graphBg)) g.FillRectangle(bg, gr);
            using (var bd = new Pen(graphBd, 1f)) g.DrawRectangle(bd, gr);

            float y60 = gr.Bottom - (float)(16.67 / 33.33) * gr.Height;
            float y120 = gr.Bottom - (float)(8.33 / 33.33) * gr.Height;
            using (var gp = new Pen(Color.FromArgb(dark ? 48 : 85, 120, 145, 175), 1f)) {
                gp.DashStyle = DashStyle.Dot;
                g.DrawLine(gp, gr.Left + 1, y60, gr.Right - 1, y60);
                g.DrawLine(gp, gr.Left + 1, y120, gr.Right - 1, y120);
            }

            if (graphHistory.Count >= 2) {
                PointF[] pts = new PointF[graphHistory.Count];
                float dx = (float)(gr.Width - 2) / Math.Max(1, MaxGraphPoints - 1);
                int offset = MaxGraphPoints - graphHistory.Count;
                for (int i = 0; i < graphHistory.Count; i++) {
                    double clamped = Math.Max(1.0, Math.Min(33.33, graphHistory[i]));
                    float px = gr.Left + 1 + (offset + i) * dx;
                    float py = gr.Bottom - 1 - (float)((clamped / 33.33) * (gr.Height - 2));
                    pts[i] = new PointF(px, py);
                }
                using (var lp = new Pen(colFpsVal, Math.Max(1.3f, 1.4f * uiScale))) {
                    g.DrawLines(lp, pts);
                }
            }
            y += S(29);
        }

        // Row 4: System CPU%  RAM  Battery % / Wattage  Perf tier (zero middle-dots!)
        if (cfg.ShowSystem) {
            string sysLine = string.Format(CultureInfo.InvariantCulture, "CPU {0,2}%  RAM {1:0.0}G", sysCpuPct, ramUsedGb);
            if (batPct >= 0) {
                if (batHasWatts && Math.Abs(batWatts) >= 0.1) {
                    string wSign = (batCharging || batWatts > 0) ? "+" : "";
                    sysLine += string.Format(CultureInfo.InvariantCulture, "  {0}% {1}{2:0.0}W", batPct, wSign, batWatts);
                } else {
                    sysLine += string.Format(CultureInfo.InvariantCulture, "  {0}%", batPct);
                }
            }
            if (!string.IsNullOrEmpty(perfTag)) sysLine += "  " + perfTag;
            Rectangle rSys = new Rectangle(padX, y - S(1), Math.Max(20, Width - padX - padR), S(18));
            TextRenderer.DrawText(g, sysLine, fontSub, rSys, colMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    static void DrawSeg(Graphics g, string text, Font f, Color c, int x, int y) {
        TextRenderer.DrawText(g, text, f, new Point(x, y), c, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            StopOverlay();
            if (uiTimer != null) uiTimer.Dispose();
            if (fontBig != null) fontBig.Dispose();
            if (fontApi != null) fontApi.Dispose();
            if (fontLabel != null) fontLabel.Dispose();
            if (fontVal != null) fontVal.Dispose();
            if (fontSub != null) fontSub.Dispose();
        }
        base.Dispose(disposing);
    }
}

}
