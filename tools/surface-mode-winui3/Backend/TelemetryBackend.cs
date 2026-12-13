using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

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

    public bool ShowFps = true, ShowCpu = true, ShowRam = true, ShowPower = true;
    public int Opacity = 92, Scale = 100;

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
                c.ShowFps = ReadBool(k, "FpsHudShowFps", true);
                c.ShowCpu = ReadBool(k, "FpsHudShowCpu", c.ShowSystem);
                c.ShowRam = ReadBool(k, "FpsHudShowRam", c.ShowSystem);
                c.ShowPower = ReadBool(k, "FpsHudShowPower", c.ShowSystem);
                c.Opacity = Math.Clamp(ReadInt(k, "FpsHudOpacity", 92), 35, 100);
                c.Scale = Math.Clamp(ReadInt(k, "FpsHudScale", 100), 75, 175);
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
                    ShowSystem = ShowCpu || ShowRam || ShowPower;
                    k.SetValue("FpsHudShowFps", ShowFps ? 1 : 0);
                    k.SetValue("FpsHudShowCpu", ShowCpu ? 1 : 0);
                    k.SetValue("FpsHudShowRam", ShowRam ? 1 : 0);
                    k.SetValue("FpsHudShowPower", ShowPower ? 1 : 0);
                    k.SetValue("FpsHudOpacity", Opacity);
                    k.SetValue("FpsHudScale", Scale);
                    k.SetValue("FpsHudShowSystem", ShowSystem ? 1 : 0, RegistryValueKind.DWord);
                }
            }
        } catch {}
    }
}

internal sealed class TelemetryBackend {
    const string PresentMonPath = @"C:\WinSheng\tools\PresentMon.exe";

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
    readonly Queue<double> graphHistory = new Queue<double>(MaxGraphPoints);
    const int MaxGraphPoints = 48;

    volatile bool running;
    Process pmProc;
    Thread readerThread;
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

    // Rendered snapshot
    double snapFps;
    double snapLow1;
    double snapFrameMs;
    double snapGpuMs;
    double snapCpuMs;
    string snapApp = "";
    string snapApi = "IDLE";
    bool hasLiveFrames;
    bool pmMissing;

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
        return low == "shengcontrolcenter.exe" || low == "dwm.exe" || low == "explorer.exe" || low == "shengsurfacemode.exe"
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
            if (hasOglNative) return "OGL Native";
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
                if (!running) { StopPresentMonProcess(); break; }
                p.BeginErrorReadLine();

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
                        TickMs = Environment.TickCount64,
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

    }

    void ComputeMetrics() {
        long now = Environment.TickCount64;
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
            snapApp = pmMissing ? Lang.T("缺少 PresentMon", "PresentMon missing") : "";
            snapApi = "IDLE";
            graphHistory.Clear();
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
            // Never report our own preview or overlay as the active application.
            for (int i = recent.Count - 1; i >= 0; i--) {
                if (recent[i].Pid == Environment.ProcessId) continue;
                chosenPid = recent[i].Pid;
                break;
            }
            if (chosenPid == 0) {
                hasLiveFrames = false;
                snapApp = "";
                graphHistory.Clear();
                return;
            }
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
        snapApi = string.IsNullOrEmpty(cachedApiName) ? "DX11" : cachedApiName;
        if (appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) appName = appName.Substring(0, appName.Length - 4);
        snapApp = string.IsNullOrEmpty(appName) ? "App" : appName;


        graphHistory.Clear();
        int rawStart = Math.Max(0, recent.Count - MaxGraphPoints * 2);
        for (int i = rawStart; i < recent.Count; i++) {
            if (recent[i].Pid != chosenPid) continue;
            if (graphHistory.Count == MaxGraphPoints) graphHistory.Dequeue();
            graphHistory.Enqueue(recent[i].MsBetween);
        }
    }

    internal sealed record Reading(string Fps, string Low, string Api, string Times, string App,
        string Cpu, string Ram, string Battery, double[] History);

    // Each reader belongs to one capture session. Never let a retiring reader kill its successor.
    readonly object lifecycle = new();
    bool disposed;

    internal void Stop() {
        lock (lifecycle) {
            disposed = true;
            running = false;
            StopPresentMonProcess();
        }
    }

    internal Reading Sample(bool capture) {
        lock (lifecycle) {
            if (!disposed && capture && !running && (readerThread == null || !readerThread.IsAlive)) {
                pmMissing = !File.Exists(PresentMonPath);
                if (!pmMissing) {
                    running = true;
                    readerThread = new Thread(PresentMonLoop) { IsBackground = true, Name = "PresentMonHudReader" };
                    readerThread.Start();
                }
            } else if (!capture && running) {
                running = false;
                StopPresentMonProcess();
                lock (dataLock) samples.Clear();
            }
        }
        if (tickCounter++ % 2 == 0) SampleSystemStats();
        if (capture) ComputeMetrics();
        else { hasLiveFrames = false; graphHistory.Clear(); }
        string Ms(double ms) => hasLiveFrames && ms >= 0 ? $"{ms:0.0} ms" : "--";
        string power = batPct < 0 ? Lang.T("电池 --", "BAT --") : $"{batPct}%";
        if (batPct >= 0 && batHasWatts) {
            double watts = Math.Abs(batWatts) < 0.05 ? 0.0 : batWatts;
            power += $"  {(batCharging && watts > 0.0 ? "+" : "")}{watts:0.0} W";
        }
        return new(hasLiveFrames ? $"{snapFps:0} FPS" : "-- FPS",
            hasLiveFrames ? Lang.T($"低帧 {snapLow1:0}   {snapFrameMs:0.0} ms", $"1% {snapLow1:0}   {snapFrameMs:0.0} ms") : Lang.T("低帧 --", "1% --"),
            hasLiveFrames ? snapApi : Lang.T("空闲", "IDLE"), $"GPU {Ms(snapGpuMs)}   CPU {Ms(snapCpuMs)}",
            snapApp, $"CPU {sysCpuPct}%", Lang.T($"内存 {ramUsedGb:0.0} GB", $"RAM {ramUsedGb:0.0} GB"), power, graphHistory.ToArray());
    }
}
}
