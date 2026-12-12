// FpsHudForm.cs - Lightweight MSI Afterburner-style top-left click-through FPS & Telemetry OSD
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

namespace ShengFpsHud {

public class FpsHudConfig {
    const string RegSubKey = @"Software\WinSheng\SurfaceMode";

    public bool Enabled = false;
    public bool ShowApi = true;          // D3D11 / D3D12 / VULKAN / OGL / D3D9
    public bool ShowFrameStats = true;   // 1% Low + Frametime ms
    public bool ShowGpuCpuMs = true;     // GPU ms / CPU ms + PresentMode (iFlip/Copy)
    public bool ShowGraph = true;        // Live Frametime Graph (Afterburner signature)
    public bool ShowSystem = true;       // CPU% + RAM + Battery % & Wattage (W) + Perf tier

    static bool ReadBool(RegistryKey k, string name, bool defVal) {
        if (k == null) return defVal;
        object v = k.GetValue(name);
        if (v is int) return ((int)v) != 0;
        return defVal;
    }

    public static FpsHudConfig Load() {
        var c = new FpsHudConfig();
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegSubKey)) {
                c.Enabled = ReadBool(k, "FpsHudEnabled", false);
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

    // SYSTEM_BATTERY_STATE (InformationLevel = 5)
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
        public int Rate; // mW (negative = discharging, positive = charging)
        public uint EstimatedTime;
        public uint DefaultAlert1;
        public uint DefaultAlert2;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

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
    string snapApi = "DXGI";
    string snapMode = "";
    bool hasLiveFrames;
    bool pmMissing;

    Font fontBig, fontApi, fontLabel, fontVal, fontSub;
    readonly Func<string> perfTagProvider;

    int S(int px) { return Math.Max(1, (int)Math.Round(px * uiScale)); }

    public FpsHudConfig Config { get { return cfg; } }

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
        BackColor = Color.FromArgb(15, 19, 26);
        Opacity = 0.88;

        fontBig = new Font("Consolas", Math.Max(15f, 16.5f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontApi = new Font("Consolas", Math.Max(11.5f, 12.2f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontLabel = new Font("Consolas", Math.Max(11f, 11.8f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontVal = new Font("Consolas", Math.Max(11.5f, 12.5f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontSub = new Font("Microsoft YaHei UI", Math.Max(10.5f, 11f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);

        ApplyBounds();

        uiTimer = new System.Windows.Forms.Timer();
        uiTimer.Interval = 400;
        uiTimer.Tick += OnUiTick;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == WM_MOUSEACTIVATE) {
            m.Result = new IntPtr(MA_NOACTIVATE);
            return;
        }
        if (m.Msg == WM_NCHITTEST) {
            m.Result = new IntPtr(HTTRANSPARENT);
            return;
        }
        base.WndProc(ref m);
    }

    public void ApplyConfig(FpsHudConfig updated) {
        if (updated != null) cfg = updated;
        ApplyBounds();
        Invalidate();
    }

    void ApplyBounds() {
        int h = S(10) + S(24); // Top padding + Row 1 (API + FPS + 1%L/ms)
        if (cfg.ShowGpuCpuMs) h += S(21);
        if (cfg.ShowGraph) h += S(30);
        if (cfg.ShowSystem) h += S(21);
        h += S(6);

        int w = (cfg.ShowGpuCpuMs || cfg.ShowSystem || cfg.ShowGraph) ? S(296)
            : (cfg.ShowFrameStats ? S(254) : S(148));

        Size = new Size(w, h);
        Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.Bounds : new Rectangle(0, 0, 1920, 1080);
        Location = new Point(wa.Left + S(12), wa.Top + S(12));
        UpdateRoundedRegion();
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
        if (running) return;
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
        // Fallback: Toolhelp32 snapshot (covers both 64-bit & 32-bit WOW64 modules)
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
            // Native Vulkan apps load vulkan-1.dll + vulkan_freedreno (plus d3d11 via Turnip WSI shell),
            // whereas D3D11 apps load adreno740_d3d11umd without vulkan-1.dll.
            if (hasVk && hasVkIcd) return "VULKAN";
            if (hasD10 && !hasD11) return "DX10";
            if (hasA740D11 || hasD11) return "DX11";
            if (hasOgl) return "OGL";
            if (hasVk) return "VULKAN";
        }
        if (presentRuntime != null) {
            if (presentRuntime.Equals("D3D9", StringComparison.OrdinalIgnoreCase)) return "DX9";
            if (presentRuntime.Equals("DXGI", StringComparison.OrdinalIgnoreCase)) return "DX11";
        }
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
                        if (samples.Count > 1200) {
                            samples.RemoveRange(0, samples.Count - 800);
                        }
                    }
                }
                StopPresentMonProcess();
            } catch {
                StopPresentMonProcess();
            }
            if (running) Thread.Sleep(1000);
        }
    }

    static ulong FtToUlong(FILETIME ft) {
        return (((ulong)ft.High) << 32) | ft.Low;
    }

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
                // Rate is mW (unchecked(0x80000000) == unknown)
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

        if ((tickCounter % 5) == 0 && Visible) {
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
                if (age >= 0 && age <= 1200) {
                    keepFrom = i;
                    break;
                }
                keepFrom = i + 1;
            }
            if (keepFrom > 0 && keepFrom <= samples.Count) {
                samples.RemoveRange(0, keepFrom);
            }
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
        if (chosenPid == 0) {
            chosenPid = recent[recent.Count - 1].Pid;
        }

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
        snapApi = string.IsNullOrEmpty(cachedApiName) ? "DXGI" : cachedApiName;
        if (appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) {
            appName = appName.Substring(0, appName.Length - 4);
        }
        if (appName.Length > 12) appName = appName.Substring(0, 11) + "…";
        snapApp = string.IsNullOrEmpty(appName) ? "App" : appName;
        snapMode = ShortenPresentMode(pMode);

        // Feed real per-frame samples (up to 48 most recent) into the live frametime sparkline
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
        g.Clear(Color.FromArgb(15, 19, 26));

        // Signature subtle MSI Afterburner amber accent border
        using (var pen = new Pen(Color.FromArgb(95, 255, 158, 44), 1f)) {
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        Color colAmber = Color.FromArgb(255, 162, 46);   // Afterburner orange-amber
        Color colCyan = Color.FromArgb(68, 200, 255);    // GPU / API cyan
        Color colViolet = Color.FromArgb(186, 154, 255); // CPU violet
        Color colGreen = Color.FromArgb(88, 232, 134);   // Smooth green
        Color colRed = Color.FromArgb(255, 104, 104);    // Low FPS red
        Color colMuted = Color.FromArgb(164, 178, 198);
        Color colWhite = Color.FromArgb(245, 248, 252);
        Color colFpsVal = !hasLiveFrames ? colMuted
            : (snapFps >= 55.0 ? colGreen : (snapFps >= 30.0 ? colAmber : colRed));

        int padX = S(10);
        int y = S(7);

        // Row 1: [API] FPS + 1%L + Frametime ms
        int x = padX;
        if (cfg.ShowApi) {
            string apiTxt = snapApi;
            Color apiCol = (apiTxt == "VULKAN" || apiTxt == "OGL原生") ? colGreen
                : (apiTxt == "DX11" || apiTxt == "DX12" || apiTxt == "DX10" ? colCyan : colAmber);
            DrawSeg(g, apiTxt, fontApi, apiCol, x, y + S(3));
            Size apiSz = TextRenderer.MeasureText(g, apiTxt, fontApi, new Size(200, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            x += Math.Max(S(46), apiSz.Width + S(8));
        } else {
            DrawSeg(g, "FPS", fontApi, colAmber, x, y + S(3));
            x += S(30);
        }

        string fpsTxt = hasLiveFrames ? string.Format(CultureInfo.InvariantCulture, "{0:0}", snapFps) : "--";
        DrawSeg(g, fpsTxt, fontBig, colFpsVal, x, y - S(1));
        Size fpsSz = TextRenderer.MeasureText(g, fpsTxt, fontBig, new Size(100, 30), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        x += Math.Max(S(32), fpsSz.Width + S(4));
        if (cfg.ShowApi) {
            DrawSeg(g, "FPS", fontLabel, colAmber, x, y + S(3));
            x += S(28);
        }

        if (cfg.ShowFrameStats) {
            string stTxt = hasLiveFrames
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms  1%L {1:0}", snapFrameMs, snapLow1)
                : "-- ms  1%L --";
            Rectangle rSt = new Rectangle(x, y + S(2), Width - x - padX, S(20));
            TextRenderer.DrawText(g, stTxt, fontVal, rSt, colWhite,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        y += S(24);

        // Row 2: GPU ms | CPU ms | App · PresentMode
        if (cfg.ShowGpuCpuMs) {
            string gpuStr = (hasLiveFrames && snapGpuMs >= 0) ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms", snapGpuMs) : "--";
            string cpuStr = (hasLiveFrames && snapCpuMs >= 0) ? string.Format(CultureInfo.InvariantCulture, "{0:0.0}ms", snapCpuMs) : "--";
            DrawSeg(g, "GPU", fontLabel, colCyan, padX, y);
            DrawSeg(g, gpuStr, fontVal, colWhite, padX + S(28), y);
            DrawSeg(g, "CPU", fontLabel, colViolet, padX + S(82), y);
            DrawSeg(g, cpuStr, fontVal, colWhite, padX + S(110), y);

            string rightTag = string.IsNullOrEmpty(snapMode) ? snapApp : (snapApp + "·" + snapMode);
            Rectangle rApp = new Rectangle(padX + S(162), y - S(1), Width - (padX + S(168)), S(18));
            TextRenderer.DrawText(g, rightTag, fontSub, rApp, colMuted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            y += S(21);
        }

        // Row 3: Live Frametime Graph (0..33.3ms)
        if (cfg.ShowGraph) {
            Rectangle gr = new Rectangle(padX, y + S(1), Width - padX * 2, S(24));
            using (var bg = new SolidBrush(Color.FromArgb(24, 30, 40))) g.FillRectangle(bg, gr);
            using (var bd = new Pen(Color.FromArgb(46, 58, 76), 1f)) g.DrawRectangle(bd, gr);

            // 16.7ms (60fps) & 8.3ms (120fps) reference lines
            float y60 = gr.Bottom - (float)(16.67 / 33.33) * gr.Height;
            float y120 = gr.Bottom - (float)(8.33 / 33.33) * gr.Height;
            using (var gp = new Pen(Color.FromArgb(48, 120, 145, 175), 1f)) {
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
            y += S(30);
        }

        // Row 4: System CPU% · RAM · Battery % / Wattage · Perf tier
        if (cfg.ShowSystem) {
            string sysLine = string.Format(CultureInfo.InvariantCulture, "CPU {0,2}% · RAM {1:0.0}G", sysCpuPct, ramUsedGb);
            if (batPct >= 0) {
                if (batHasWatts && Math.Abs(batWatts) >= 0.1) {
                    string wSign = (batCharging || batWatts > 0) ? "+" : "";
                    sysLine += string.Format(CultureInfo.InvariantCulture, " · {0}% {1}{2:0.0}W", batPct, wSign, batWatts);
                } else {
                    sysLine += string.Format(CultureInfo.InvariantCulture, " · {0}%", batPct);
                }
            }
            if (!string.IsNullOrEmpty(perfTag)) sysLine += " · " + perfTag;
            Rectangle rSys = new Rectangle(padX, y - S(1), Width - padX * 2, S(18));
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
