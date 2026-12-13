// GraphicsCompatForm.cs - Global OpenGL Engine Switcher & Per-Game DX9/DX8/DX7 Accelerator
// for Xiaomi Pad 6S Pro (sheng, Adreno 740 WDDM + Mesa Turnip/Zink + DXVK + cnc-ddraw).
// Compatible with .NET Framework 4.x C# 5.0 (csc.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;
using ShengAudioEq;
using ShengFpsHud;

namespace ShengGraphicsCompat {

public enum CompatMode {
    DxvkDx9 = 0,
    DxvkDx8 = 1,
    CncDdraw = 2,
    Auto = 3
}

public enum PeArch {
    Unknown = 0,
    X86 = 1,
    X64 = 2,
    Arm64 = 3
}

public class PeAnalysis {
    public PeArch Arch;
    public bool ImportsD3d9;
    public bool ImportsD3d8;
    public bool ImportsDdraw;
    public bool ImportsModernApi;
    public string ModernApiName;
    public bool HasAntiCheat;
    public string AntiCheatName;
    public string DetectedSource;

    public CompatMode RecommendedMode() {
        return CompatMode.Auto;
    }

    public string ArchLabel() {
        switch (Arch) {
            case PeArch.X86: return "x86 (32位)";
            case PeArch.X64: return "x64 (64位)";
            case PeArch.Arm64: return "ARM64";
            default: return "未知架构";
        }
    }

    public string ApiLabel() {
        if (ImportsD3d8) return "DX8";
        if (ImportsD3d9) return "DX9";
        if (ImportsDdraw) return "DX7/DDraw";
        if (ImportsModernApi && !string.IsNullOrEmpty(ModernApiName)) return ModernApiName;
        return "动态/未显式导入";
    }
}

public class GameCompatEntry {
    public string ExePath;
    public string DisplayName;
    public PeArch Arch;
    public string DetectedApi;
    public CompatMode Mode;
    public bool Enabled;
    public bool HasAntiCheat;
    public string AntiCheatName;
    public string DeployedVersion;

    public string GameDir {
        get {
            try { return Path.GetDirectoryName(ExePath) ?? ""; } catch { return ""; }
        }
    }
}

public class RunningCandidate {
    public int Pid;
    public string ProcessName;
    public string WindowTitle;
    public string ExePath;
    public PeAnalysis Analysis;
    public bool LoadedOldDxLive;
    public string LiveDxName;

    public bool IsRecommendedOldDx {
        get {
            if (LoadedOldDxLive) return true;
            if (Analysis != null && (Analysis.ImportsD3d9 || Analysis.ImportsD3d8 || Analysis.ImportsDdraw)) return true;
            return false;
        }
    }
}

public static class PeInspector {
    static readonly string[] AntiCheatMarkers = new string[] {
        "EasyAntiCheat", "BattlEye", "ACE-Base", "TenProtect",
        "GameGuard", "nProtect", "XignCode", "SGuard64.exe",
        "vgk.sys", "vgc.exe", "AntiCheatExpert"
    };

    static readonly string[] SkipScanDlls = new string[] {
        "d3d8.dll", "d3d9.dll", "d3d10.dll", "d3d10core.dll", "d3d11.dll", "d3d12.dll",
        "dxgi.dll", "ddraw.dll", "vulkan-1.dll", "opengl32.dll"
    };

    public static PeAnalysis Analyze(string exePath) {
        var res = new PeAnalysis();
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return res;

        ScanPeFile(exePath, res, true);

        string dir = "";
        try { dir = Path.GetDirectoryName(exePath) ?? ""; } catch {}
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) {
            DetectAntiCheat(dir, res);
            if (!res.ImportsD3d9 && !res.ImportsD3d8 && !res.ImportsDdraw) {
                try {
                    string[] dlls = Directory.GetFiles(dir, "*.dll");
                    int scanned = 0;
                    for (int i = 0; i < dlls.Length && scanned < 24; i++) {
                        string fn = Path.GetFileName(dlls[i]) ?? "";
                        string low = fn.ToLowerInvariant();
                        bool skip = false;
                        for (int k = 0; k < SkipScanDlls.Length; k++) {
                            if (low == SkipScanDlls[k]) { skip = true; break; }
                        }
                        if (skip) continue;
                        scanned++;
                        ScanPeFile(dlls[i], res, false);
                        if (res.ImportsD3d9 || res.ImportsD3d8 || res.ImportsDdraw) {
                            res.DetectedSource = fn;
                            break;
                        }
                    }
                } catch {}
            }
        }
        return res;
    }

    static void DetectAntiCheat(string dir, PeAnalysis res) {
        try {
            string[] dirs = Directory.GetDirectories(dir);
            for (int i = 0; i < dirs.Length; i++) {
                string name = Path.GetFileName(dirs[i]) ?? "";
                for (int m = 0; m < AntiCheatMarkers.Length; m++) {
                    if (name.IndexOf(AntiCheatMarkers[m], StringComparison.OrdinalIgnoreCase) >= 0) {
                        res.HasAntiCheat = true;
                        res.AntiCheatName = name;
                        return;
                    }
                }
            }
            string[] files = Directory.GetFiles(dir);
            for (int i = 0; i < files.Length; i++) {
                string name = Path.GetFileName(files[i]) ?? "";
                for (int m = 0; m < AntiCheatMarkers.Length; m++) {
                    if (name.IndexOf(AntiCheatMarkers[m], StringComparison.OrdinalIgnoreCase) >= 0) {
                        res.HasAntiCheat = true;
                        res.AntiCheatName = name;
                        return;
                    }
                }
            }
        } catch {}
    }

    struct PeSection {
        public uint VirtualAddress;
        public uint VirtualSize;
        public uint RawSize;
        public uint RawPtr;
    }

    static long RvaToOffset(uint rva, PeSection[] sections) {
        for (int i = 0; i < sections.Length; i++) {
            uint size = sections[i].VirtualSize > 0 ? sections[i].VirtualSize : sections[i].RawSize;
            uint span = Math.Max(size, sections[i].RawSize);
            if (rva >= sections[i].VirtualAddress && rva < sections[i].VirtualAddress + span) {
                return (long)sections[i].RawPtr + (long)(rva - sections[i].VirtualAddress);
            }
        }
        return -1;
    }

    static string ReadAsciiZ(FileStream fs, long offset, int maxLen) {
        if (offset < 0 || offset >= fs.Length) return null;
        fs.Position = offset;
        byte[] buf = new byte[Math.Min(maxLen, (int)Math.Min(maxLen, fs.Length - offset))];
        int read = fs.Read(buf, 0, buf.Length);
        int end = 0;
        while (end < read && buf[end] != 0) end++;
        if (end <= 0) return null;
        return Encoding.ASCII.GetString(buf, 0, end);
    }

    static void ScanPeFile(string path, PeAnalysis res, bool setArch) {
        try {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var br = new BinaryReader(fs)) {
                if (fs.Length < 0x100) return;
                ushort mz = br.ReadUInt16();
                if (mz != 0x5A4D) return;
                fs.Position = 0x3C;
                int peOff = br.ReadInt32();
                if (peOff < 0 || peOff + 24 > fs.Length) return;
                fs.Position = peOff;
                uint sig = br.ReadUInt32();
                if (sig != 0x00004550U) return;

                ushort machine = br.ReadUInt16();
                ushort numSec = br.ReadUInt16();
                br.ReadUInt32(); // TimeDateStamp
                br.ReadUInt32(); // PointerToSymbolTable
                br.ReadUInt32(); // NumberOfSymbols
                ushort optSize = br.ReadUInt16();
                br.ReadUInt16(); // Characteristics

                if (setArch) {
                    if (machine == 0x014C) res.Arch = PeArch.X86;
                    else if (machine == 0x8664) res.Arch = PeArch.X64;
                    else if (machine == 0xAA64) res.Arch = PeArch.Arm64;
                }

                long optStart = fs.Position;
                if (optSize < 0x70 || optStart + optSize > fs.Length) return;
                ushort optMagic = br.ReadUInt16();
                int importDirRel;
                if (optMagic == 0x010B) importDirRel = 104;      // PE32: DataDirectory[1]
                else if (optMagic == 0x020B) importDirRel = 120; // PE32+: DataDirectory[1]
                else return;

                if (optSize < importDirRel + 8) return;
                fs.Position = optStart + importDirRel;
                uint importRva = br.ReadUInt32();
                uint importSize = br.ReadUInt32();
                if (importRva == 0 || importSize == 0 || numSec == 0 || numSec > 128) return;

                fs.Position = optStart + optSize;
                if (fs.Position + (long)numSec * 40 > fs.Length) return;
                var sections = new PeSection[numSec];
                for (int i = 0; i < numSec; i++) {
                    fs.Position += 8; // Name
                    sections[i].VirtualSize = br.ReadUInt32();
                    sections[i].VirtualAddress = br.ReadUInt32();
                    sections[i].RawSize = br.ReadUInt32();
                    sections[i].RawPtr = br.ReadUInt32();
                    fs.Position += 16;
                }

                long impOff = RvaToOffset(importRva, sections);
                if (impOff < 0 || impOff + 20 > fs.Length) return;

                for (int idx = 0; idx < 256; idx++) {
                    long descOff = impOff + (long)idx * 20;
                    if (descOff + 20 > fs.Length) break;
                    fs.Position = descOff;
                    uint origFirstThunk = br.ReadUInt32();
                    uint timeStamp = br.ReadUInt32();
                    uint fwdChain = br.ReadUInt32();
                    uint nameRva = br.ReadUInt32();
                    uint firstThunk = br.ReadUInt32();
                    if (origFirstThunk == 0 && timeStamp == 0 && fwdChain == 0 && nameRva == 0 && firstThunk == 0) break;
                    if (nameRva == 0) continue;

                    long nameOff = RvaToOffset(nameRva, sections);
                    string dll = ReadAsciiZ(fs, nameOff, 128);
                    if (string.IsNullOrEmpty(dll)) continue;
                    string low = dll.ToLowerInvariant();
                    if (low == "d3d9.dll") { res.ImportsD3d9 = true; if (string.IsNullOrEmpty(res.DetectedSource)) res.DetectedSource = Path.GetFileName(path); }
                    else if (low == "d3d8.dll") { res.ImportsD3d8 = true; if (string.IsNullOrEmpty(res.DetectedSource)) res.DetectedSource = Path.GetFileName(path); }
                    else if (low == "ddraw.dll") { res.ImportsDdraw = true; if (string.IsNullOrEmpty(res.DetectedSource)) res.DetectedSource = Path.GetFileName(path); }
                    else if (low == "d3d12.dll") { res.ImportsModernApi = true; res.ModernApiName = "DX12 (已原生加速)"; }
                    else if (low == "d3d11.dll") { res.ImportsModernApi = true; if (string.IsNullOrEmpty(res.ModernApiName)) res.ModernApiName = "DX11 (已走 DXVK)"; }
                    else if (low == "vulkan-1.dll") { res.ImportsModernApi = true; if (string.IsNullOrEmpty(res.ModernApiName)) res.ModernApiName = "Vulkan (已原生加速)"; }
                    else if (low == "opengl32.dll") { res.ImportsModernApi = true; if (string.IsNullOrEmpty(res.ModernApiName)) res.ModernApiName = "OpenGL"; }
                }
            }
        } catch {}
    }
}

public class OpenGlEngineState {
    public string AdapterKeyPath;
    public string AdapterDesc;
    public string CurrentOgl64;
    public string CurrentOgl32;
    public bool HasNativeFreedreno64;
    public bool HasNativeFreedreno32;
    public bool HasDispatcher;
    public bool UsesDispatcher;
    public string DispatcherEngine;

    public bool IsNativeFreedrenoActive {
        get {
            if (UsesDispatcher) {
                return string.Equals(DispatcherEngine, "freedreno", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(DispatcherEngine, "native", StringComparison.OrdinalIgnoreCase);
            }
            return !string.IsNullOrEmpty(CurrentOgl64)
                && CurrentOgl64.IndexOf("freedreno", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    public string EffectiveOgl64 {
        get {
            if (!UsesDispatcher) return CurrentOgl64 ?? "";
            return IsNativeFreedrenoActive ? CompatManager.NativeOgl64Name : CompatManager.ZinkBackend64Name;
        }
    }
}

public static class CompatManager {
    public const string CompatRoot = @"C:\WinSheng\compat";
    public const string TagFileName = ".winsheng_compat.tag";
    public const string OrigSuffix = ".winsheng_orig";
    public const string NativeOgl64Name = "adreno740_ogl_freedreno.dll";
    public const string NativeOgl32Name = "adreno740_ogl_freedreno_x86.dll";
    public const string ZinkOgl64Name = "adreno740_ogl.dll";
    public const string ZinkOgl32Name = "adreno740_ogl_x86.dll";
    public const string ZinkBackend64Name = "adreno740_ogl_zink.dll";
    public const string ZinkBackend32Name = "adreno740_ogl_zink_x86.dll";
    public const string OpenGlSettingsKey = @"Software\WinSheng\OpenGL";
    const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    const string ControlVideoKey = @"SYSTEM\CurrentControlSet\Control\Video";

    static string ReadDispatcherEnginePref() {
        RegistryHive[] hives = new RegistryHive[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
        for (int i = 0; i < hives.Length; i++) {
            try {
                using (RegistryKey root = RegistryKey.OpenBaseKey(hives[i], RegistryView.Registry64))
                using (RegistryKey key = root.OpenSubKey(OpenGlSettingsKey, false)) {
                    if (key == null) continue;
                    string val = key.GetValue("Engine") as string;
                    if (string.Equals(val, "freedreno", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(val, "native", StringComparison.OrdinalIgnoreCase)) {
                        return "freedreno";
                    }
                    if (string.Equals(val, "zink", StringComparison.OrdinalIgnoreCase)) {
                        return "zink";
                    }
                }
            } catch {}
        }
        return "zink";
    }

    static bool WriteDispatcherEnginePref(bool useNativeFreedreno, out string error) {
        error = null;
        string val = useNativeFreedreno ? "freedreno" : "zink";
        try {
            using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            using (RegistryKey key = root.CreateSubKey(OpenGlSettingsKey)) {
                if (key == null) {
                    error = "无法写入当前用户 OpenGL 引擎配置。";
                    return false;
                }
                key.SetValue("Engine", val, RegistryValueKind.String);
            }
        } catch (Exception ex) {
            error = "写入 OpenGL 引擎配置失败: " + ex.Message;
            return false;
        }
        try {
            using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey key = root.CreateSubKey(OpenGlSettingsKey)) {
                if (key != null) key.SetValue("Engine", val, RegistryValueKind.String);
            }
        } catch {}
        return true;
    }

    static void WriteOglDriverValues(RegistryKey key, string target64, string target32) {
        if (key == null) return;
        RegistryValueKind k64 = RegistryValueKind.MultiString;
        RegistryValueKind k32 = RegistryValueKind.MultiString;
        try { k64 = key.GetValueKind("OpenGLDriverName"); } catch {}
        try { k32 = key.GetValueKind("OpenGLDriverNameWoW"); } catch {}

        if (k64 == RegistryValueKind.MultiString) key.SetValue("OpenGLDriverName", new string[] { target64 }, RegistryValueKind.MultiString);
        else key.SetValue("OpenGLDriverName", target64, RegistryValueKind.String);

        if (k32 == RegistryValueKind.MultiString) key.SetValue("OpenGLDriverNameWoW", new string[] { target32 }, RegistryValueKind.MultiString);
        else key.SetValue("OpenGLDriverNameWoW", target32, RegistryValueKind.String);
    }

    static bool TryRestartAdrenoDisplayAdapter() {
        string[] candidates = new string[] {
            @"ACPI\QCOM0740\0",
            @"ACPI\SHENG0740\0"
        };
        for (int i = 0; i < candidates.Length; i++) {
            try {
                var psi = new ProcessStartInfo {
                    FileName = "pnputil.exe",
                    Arguments = "/restart-device \"" + candidates[i] + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (Process p = Process.Start(psi)) {
                    if (p != null && p.WaitForExit(10000) && p.ExitCode == 0) {
                        return true;
                    }
                }
            } catch {}
        }
        return false;
    }

    public static string GetModeLabel(CompatMode mode) {
        switch (mode) {
            case CompatMode.Auto: return "智能自动（DX9/DX8/DX7 自动适配）";
            case CompatMode.DxvkDx9: return "仅 DXVK (DX9 -> Vulkan)";
            case CompatMode.DxvkDx8: return "仅 DXVK (DX8 -> Vulkan)";
            case CompatMode.CncDdraw: return "仅 cnc-ddraw (DX7 / DDraw)";
            default: return "智能自动（DX9/DX8/DX7 自动适配）";
        }
    }

    public static string GetModeShortLabel(CompatMode mode) {
        switch (mode) {
            case CompatMode.Auto: return "智能自动";
            case CompatMode.DxvkDx9: return "DXVK DX9";
            case CompatMode.DxvkDx8: return "DXVK DX8";
            case CompatMode.CncDdraw: return "cnc-ddraw DX7";
            default: return "智能自动";
        }
    }

    public static string GetCompatPackVersion() {
        string verPath = Path.Combine(CompatRoot, "version.txt");
        try {
            if (File.Exists(verPath)) return File.ReadAllText(verPath, Encoding.UTF8).Trim();
        } catch {}
        bool hasDxvk = HasDxvkPack();
        bool hasDdraw = HasCncDdrawPack();
        if (hasDxvk && hasDdraw) return "DXVK 3.2.1 / cnc-ddraw 7.1";
        if (hasDxvk) return "DXVK 3.2.1";
        if (hasDdraw) return "cnc-ddraw 7.1";
        return "未安装加速包";
    }

    public static bool HasDxvkPack() {
        return File.Exists(Path.Combine(CompatRoot, @"dxvk\x32\d3d9.dll"))
            && File.Exists(Path.Combine(CompatRoot, @"dxvk\x64\d3d9.dll"));
    }

    public static bool HasCncDdrawPack() {
        return File.Exists(Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.dll"));
    }

    public static OpenGlEngineState ReadOpenGlState() {
        var st = new OpenGlEngineState();
        string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        string wow64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64");
        st.HasNativeFreedreno64 = File.Exists(Path.Combine(sys32, NativeOgl64Name));
        st.HasNativeFreedreno32 = File.Exists(Path.Combine(wow64, NativeOgl32Name));
        st.HasDispatcher = File.Exists(Path.Combine(sys32, ZinkBackend64Name));
        st.DispatcherEngine = ReadDispatcherEnginePref();

        try {
            using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(DisplayClassKey, false)) {
                if (cls != null) {
                    string[] subs = cls.GetSubKeyNames();
                    for (int i = 0; i < subs.Length; i++) {
                        if (subs[i].Length != 4) continue;
                        using (RegistryKey sub = cls.OpenSubKey(subs[i], false)) {
                            if (sub == null) continue;
                            string desc = sub.GetValue("DriverDesc") as string;
                            if (string.IsNullOrEmpty(desc) || desc.IndexOf("Adreno", StringComparison.OrdinalIgnoreCase) < 0) continue;
                            st.AdapterKeyPath = DisplayClassKey + "\\" + subs[i];
                            st.AdapterDesc = desc;
                            st.CurrentOgl64 = ReadRegStringOrMulti(sub.GetValue("OpenGLDriverName"));
                            st.CurrentOgl32 = ReadRegStringOrMulti(sub.GetValue("OpenGLDriverNameWow"));
                            break;
                        }
                    }
                }
            }
        } catch {}
        st.UsesDispatcher = st.HasDispatcher
            && (string.IsNullOrEmpty(st.CurrentOgl64)
                || string.Equals(Path.GetFileName(st.CurrentOgl64.Trim()), ZinkOgl64Name, StringComparison.OrdinalIgnoreCase));
        return st;
    }

    static string ReadRegStringOrMulti(object val) {
        if (val == null) return "";
        string s = val as string;
        if (s != null) return s;
        string[] arr = val as string[];
        if (arr != null && arr.Length > 0) return arr[0] ?? "";
        return val.ToString();
    }

    public static bool TrySetOpenGlEngine(bool useNativeFreedreno, out string error) {
        error = null;
        OpenGlEngineState st = ReadOpenGlState();
        if (string.IsNullOrEmpty(st.AdapterKeyPath)) {
            error = "未找到 Adreno 740 显示驱动注册表项。";
            return false;
        }
        if (useNativeFreedreno && !st.HasNativeFreedreno64) {
            error = "尚未安装原生 Freedreno OpenGL 驱动文件（System32\\" + NativeOgl64Name + "）。";
            return false;
        }
        if (st.HasDispatcher) {
            if (!WriteDispatcherEnginePref(useNativeFreedreno, out error)) {
                return false;
            }
            if (st.UsesDispatcher) {
                return true;
            }
            // One-time restore of OpenGLDriverName to the dispatcher DLL.
            useNativeFreedreno = false;
        }
        string target64 = useNativeFreedreno ? NativeOgl64Name : ZinkOgl64Name;
        string target32 = (useNativeFreedreno && st.HasNativeFreedreno32) ? NativeOgl32Name : ZinkOgl32Name;
        try {
            using (RegistryKey sub = Registry.LocalMachine.OpenSubKey(st.AdapterKeyPath, true)) {
                if (sub == null) {
                    error = "无法以写入模式打开显示驱动注册表项。";
                    return false;
                }
                WriteOglDriverValues(sub, target64, target32);
            }

            // Windows WDDM caches OpenGLDriverName under Control\Video\{GUID}\0000..000N
            // as well as Control\Class\{4d36e968...}\0000; update every matching Adreno subkey.
            try {
                using (RegistryKey videoRoot = Registry.LocalMachine.OpenSubKey(ControlVideoKey, false)) {
                    if (videoRoot != null) {
                        string[] guids = videoRoot.GetSubKeyNames();
                        for (int i = 0; i < guids.Length; i++) {
                            using (RegistryKey guidKey = videoRoot.OpenSubKey(guids[i], false)) {
                                if (guidKey == null) continue;
                                string[] heads = guidKey.GetSubKeyNames();
                                for (int j = 0; j < heads.Length; j++) {
                                    if (heads[j].Length != 4) continue;
                                    string headPath = ControlVideoKey + "\\" + guids[i] + "\\" + heads[j];
                                    bool isAdrenoHead = false;
                                    try {
                                        using (RegistryKey ro = Registry.LocalMachine.OpenSubKey(headPath, false)) {
                                            if (ro != null) {
                                                string cur64 = ReadRegStringOrMulti(ro.GetValue("OpenGLDriverName"));
                                                string chip = ro.GetValue("HardwareInformation.ChipType") as string;
                                                if ((!string.IsNullOrEmpty(cur64) && cur64.IndexOf("adreno740_ogl", StringComparison.OrdinalIgnoreCase) >= 0)
                                                    || (!string.IsNullOrEmpty(chip) && chip.IndexOf("Adreno", StringComparison.OrdinalIgnoreCase) >= 0)) {
                                                    isAdrenoHead = true;
                                                }
                                            }
                                        }
                                    } catch {}
                                    if (!isAdrenoHead) continue;
                                    try {
                                        using (RegistryKey rw = Registry.LocalMachine.OpenSubKey(headPath, true)) {
                                            WriteOglDriverValues(rw, target64, target32);
                                        }
                                    } catch {}
                                }
                            }
                        }
                    }
                }
            } catch {}

            // Do not call pnputil /restart-device ACPI\QCOM0740\0 (blanks DSI panel until power cycle).
            return true;
        } catch (UnauthorizedAccessException) {
            error = "NEED_ADMIN";
            return false;
        } catch (Exception ex) {
            error = "写入 OpenGL 注册表失败: " + ex.Message;
            return false;
        }
    }

    static string GetConfigFile() {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSheng");
        try { Directory.CreateDirectory(dir); } catch {}
        return Path.Combine(dir, "game_compat.tsv");
    }

    public static List<GameCompatEntry> LoadEntries() {
        var list = new List<GameCompatEntry>();
        string path = GetConfigFile();
        if (!File.Exists(path)) return list;
        try {
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] p = line.Split('\t');
                if (p.Length < 6) continue;
                var e = new GameCompatEntry();
                e.ExePath = p[0];
                e.DisplayName = p[1];
                int archInt = 0; int.TryParse(p[2], out archInt);
                e.Arch = (PeArch)archInt;
                e.DetectedApi = p[3];
                int modeInt = 0; int.TryParse(p[4], out modeInt);
                e.Mode = (CompatMode)modeInt;
                e.Enabled = (p[5] == "1");
                if (p.Length >= 7) e.HasAntiCheat = (p[6] == "1");
                if (p.Length >= 8) e.AntiCheatName = p[7];
                if (p.Length >= 9) e.DeployedVersion = p[8];
                SyncEntryDeployState(e);
                list.Add(e);
            }
        } catch {}
        return list;
    }

    public static void SaveEntries(List<GameCompatEntry> list) {
        string path = GetConfigFile();
        var sb = new StringBuilder();
        sb.AppendLine("# WinSheng Per-Game Graphics Compatibility Registry (TSV)");
        for (int i = 0; i < list.Count; i++) {
            GameCompatEntry e = list[i];
            sb.Append((e.ExePath ?? "").Replace("\t", " ").Replace("\r", "").Replace("\n", "")).Append('\t')
              .Append((e.DisplayName ?? "").Replace("\t", " ").Replace("\r", "").Replace("\n", "")).Append('\t')
              .Append(((int)e.Arch).ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append((e.DetectedApi ?? "").Replace("\t", " ")).Append('\t')
              .Append(((int)e.Mode).ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(e.Enabled ? "1" : "0").Append('\t')
              .Append(e.HasAntiCheat ? "1" : "0").Append('\t')
              .Append((e.AntiCheatName ?? "").Replace("\t", " ")).Append('\t')
              .Append((e.DeployedVersion ?? "").Replace("\t", " "))
              .AppendLine();
        }
        try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch {}
    }

    public static void SyncEntryDeployState(GameCompatEntry e) {
        if (e == null || string.IsNullOrEmpty(e.GameDir) || !Directory.Exists(e.GameDir)) {
            if (e != null) e.Enabled = false;
            return;
        }
        string tagPath = Path.Combine(e.GameDir, TagFileName);
        if (!File.Exists(tagPath)) {
            e.Enabled = false;
            return;
        }
        try {
            string[] lines = File.ReadAllLines(tagPath, Encoding.UTF8);
            bool hasFiles = false;
            for (int i = 0; i < lines.Length; i++) {
                string l = lines[i].Trim();
                if (l.StartsWith("file=", StringComparison.OrdinalIgnoreCase)) {
                    string fn = l.Substring(5).Trim();
                    if (fn.Length > 0) {
                        hasFiles = true;
                        if (!File.Exists(Path.Combine(e.GameDir, fn))) {
                            e.Enabled = false;
                            return;
                        }
                    }
                }
            }
            e.Enabled = hasFiles;
        } catch {
            e.Enabled = false;
        }
    }

    public static bool Deploy(GameCompatEntry entry, out string message) {
        message = "";
        if (entry == null || string.IsNullOrEmpty(entry.ExePath) || !File.Exists(entry.ExePath)) {
            message = "找不到游戏主程序，请检查文件是否已移动或删除。";
            return false;
        }
        string dir = entry.GameDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
            message = "游戏目录不存在。";
            return false;
        }

        // Clean any previously deployed WinSheng files first so switching modes leaves zero stale DLLs.
        string dummy;
        Restore(entry, out dummy);

        var fileMap = new List<KeyValuePair<string, string>>();
        if (entry.Mode == CompatMode.Auto) {
            if (entry.Arch == PeArch.Arm64) {
                message = "原生 ARM64 程序已走系统原生硬件加速，无需部署老游戏 DX 转译 DLL。";
                return false;
            }
            string sub = (entry.Arch == PeArch.X64) ? "x64" : "x32";
            string d3d9 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d9.dll");
            string d3d8 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d8.dll");
            string conf = Path.Combine(CompatRoot, @"dxvk\dxvk.conf");
            if (File.Exists(d3d9)) fileMap.Add(new KeyValuePair<string, string>(d3d9, "d3d9.dll"));
            if (entry.Arch != PeArch.X64 && File.Exists(d3d8)) fileMap.Add(new KeyValuePair<string, string>(d3d8, "d3d8.dll"));
            if (File.Exists(conf)) fileMap.Add(new KeyValuePair<string, string>(conf, "dxvk.conf"));
            if (entry.Arch != PeArch.X64) {
                string ddraw = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.dll");
                string ddrawIni = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.ini");
                if (File.Exists(ddraw)) fileMap.Add(new KeyValuePair<string, string>(ddraw, "ddraw.dll"));
                if (File.Exists(ddrawIni)) fileMap.Add(new KeyValuePair<string, string>(ddrawIni, "ddraw.ini"));
            }
            if (fileMap.Count == 0) {
                message = "未找到加速包文件（" + CompatRoot + "），请先更新驱动加速包。";
                return false;
            }
        } else if (entry.Mode == CompatMode.CncDdraw) {
            if (entry.Arch == PeArch.X64 || entry.Arch == PeArch.Arm64) {
                message = "cnc-ddraw 仅支持 32 位 (x86) 老游戏；当前程序为 64 位。";
                return false;
            }
            string srcDll = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.dll");
            string srcIni = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.ini");
            if (!File.Exists(srcDll)) {
                message = "未找到加速包文件：" + srcDll;
                return false;
            }
            fileMap.Add(new KeyValuePair<string, string>(srcDll, "ddraw.dll"));
            if (File.Exists(srcIni)) fileMap.Add(new KeyValuePair<string, string>(srcIni, "ddraw.ini"));
        } else {
            if (entry.Arch == PeArch.Arm64) {
                message = "原生 ARM64 程序通常使用 DX11/12/Vulkan，不支持部署 x86/x64 DXVK DLL。";
                return false;
            }
            string sub = (entry.Arch == PeArch.X64) ? "x64" : "x32";
            string d3d9 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d9.dll");
            string d3d8 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d8.dll");
            string conf = Path.Combine(CompatRoot, @"dxvk\dxvk.conf");
            if (!File.Exists(d3d9)) {
                message = "未找到 DXVK 加速包文件：" + d3d9;
                return false;
            }
            fileMap.Add(new KeyValuePair<string, string>(d3d9, "d3d9.dll"));
            if (entry.Mode == CompatMode.DxvkDx8) {
                if (!File.Exists(d3d8)) {
                    message = "未找到 DXVK DX8 文件：" + d3d8;
                    return false;
                }
                fileMap.Add(new KeyValuePair<string, string>(d3d8, "d3d8.dll"));
            }
            if (File.Exists(conf)) fileMap.Add(new KeyValuePair<string, string>(conf, "dxvk.conf"));
        }

        var deployed = new List<string>();
        try {
            for (int i = 0; i < fileMap.Count; i++) {
                string src = fileMap[i].Key;
                string dstName = fileMap[i].Value;
                string dstPath = Path.Combine(dir, dstName);
                string bakPath = dstPath + OrigSuffix;
                if (File.Exists(dstPath) && !File.Exists(bakPath)) {
                    File.Move(dstPath, bakPath);
                }
                File.Copy(src, dstPath, true);
                deployed.Add(dstName);
            }
            string ver = GetCompatPackVersion();
            var tag = new StringBuilder();
            tag.AppendLine("version=" + ver);
            tag.AppendLine("mode=" + ((int)entry.Mode).ToString(CultureInfo.InvariantCulture));
            tag.AppendLine("arch=" + ((int)entry.Arch).ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < deployed.Count; i++) {
                tag.AppendLine("file=" + deployed[i]);
            }
            File.WriteAllText(Path.Combine(dir, TagFileName), tag.ToString(), Encoding.UTF8);
            entry.Enabled = true;
            entry.DeployedVersion = ver;
            message = string.Format("已为 {0} 启用 {1}（重启游戏生效）", entry.DisplayName, GetModeShortLabel(entry.Mode));
            return true;
        } catch (IOException ioEx) {
            message = "部署失败（游戏可能正在运行，请先关闭游戏后重试）: " + ioEx.Message;
            return false;
        } catch (UnauthorizedAccessException) {
            message = "游戏目录无写入权限（如在 Program Files 下），请以管理员权限运行或移出受保护目录。";
            return false;
        } catch (Exception ex) {
            message = "部署失败: " + ex.Message;
            return false;
        }
    }

    public static bool Restore(GameCompatEntry entry, out string message) {
        message = "";
        if (entry == null) return false;
        string dir = entry.GameDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
            entry.Enabled = false;
            message = "目录不存在，已标记为停用。";
            return true;
        }
        string tagPath = Path.Combine(dir, TagFileName);
        if (!File.Exists(tagPath)) {
            entry.Enabled = false;
            message = "未发现已部署的加速文件，已处于默认状态。";
            return true;
        }
        try {
            string[] lines = File.ReadAllLines(tagPath, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++) {
                string l = lines[i].Trim();
                if (!l.StartsWith("file=", StringComparison.OrdinalIgnoreCase)) continue;
                string fn = l.Substring(5).Trim();
                if (fn.Length == 0 || fn.IndexOfAny(new char[] { '\\', '/', ':' }) >= 0) continue;
                string target = Path.Combine(dir, fn);
                string bak = target + OrigSuffix;
                if (File.Exists(target)) File.Delete(target);
                if (File.Exists(bak)) File.Move(bak, target);
            }
            File.Delete(tagPath);
            entry.Enabled = false;
            message = string.Format("已停用并完整还原 {0} 的游戏目录。", entry.DisplayName);
            return true;
        } catch (IOException ioEx) {
            message = "还原失败（游戏可能仍在运行，请先关闭游戏）: " + ioEx.Message;
            return false;
        } catch (Exception ex) {
            message = "还原失败: " + ex.Message;
            return false;
        }
    }

    static readonly string[] ExcludedProcessNames = new string[] {
        "explorer", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "searchui",
        "applicationframehost", "systemsettings", "textinputhost", "tabtip", "tabtip32", "ctfmon",
        "inputpersonalization", "lockapp", "widgets", "widgetboard", "phoneexperiencehost", "crossdeviceresume",
        "runtimebroker", "dllhost", "sihost", "taskhostw", "smartscreen", "securityhealthsystray",
        "taskmgr", "msedge", "msedgewebview2", "onedrive", "teams", "ms-teams", "copilot",
        "xboxpcapp", "gamebar", "chrome", "firefox", "brave", "opera", "code", "devenv",
        "powershell", "pwsh", "cmd", "windowsterminal", "conhost",
        "shengsurfacemode", "m80ppressurebridge", "m80ppenbuttons",
        "notepad", "mspaint", "calc", "calculatorapp", "snippingtool",
        "antigravity", "codex"
    };

    static readonly string[] ExcludedPathSubstrings = new string[] {
        @"\WindowsApps\",
        @"\Common Files\Microsoft Shared\",
        @"\Microsoft\Edge",
        @"\Microsoft OneDrive\",
        @"\Microsoft Office\",
        @"\Microsoft VS Code\",
        @"\Microsoft Visual Studio\",
        @"\Windows Defender\",
        @"\Windows Security\",
        @"\WindowsPowerShell\",
        @"\PowerShell\",
        @"\Microsoft.NET\",
        @"\WinSheng\"
    };

    static bool IsBuiltInSystemApp(string exePath, bool liveOldDx) {
        for (int i = 0; i < ExcludedPathSubstrings.Length; i++) {
            if (exePath.IndexOf(ExcludedPathSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        try {
            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(exePath);
            string prod = fvi.ProductName ?? "";
            if (prod.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0
                && prod.IndexOf("Operating System", StringComparison.OrdinalIgnoreCase) >= 0) {
                return true;
            }
            string comp = fvi.CompanyName ?? "";
            if (!liveOldDx && comp.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) {
                return true;
            }
        } catch {}
        return false;
    }

    public static List<RunningCandidate> ScanRunningProcesses() {
        var result = new List<RunningCandidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? @"C:\Windows";

        Process[] procs = Process.GetProcesses();
        for (int i = 0; i < procs.Length; i++) {
            Process p = procs[i];
            try {
                if (p.Id <= 4) continue;
                string pname = p.ProcessName ?? "";
                string lowName = pname.ToLowerInvariant();
                bool skip = false;
                for (int k = 0; k < ExcludedProcessNames.Length; k++) {
                    if (lowName == ExcludedProcessNames[k]) { skip = true; break; }
                }
                if (skip) continue;

                string exePath = null;
                try { exePath = p.MainModule != null ? p.MainModule.FileName : null; } catch {}
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) continue;
                if (exePath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;
                if (seenPaths.Contains(exePath)) continue;

                string title = "";
                try { title = p.MainWindowTitle ?? ""; } catch {}

                string liveApi = FpsHudForm.DetectLiveApiForPid(p.Id, "");
                bool liveOldDx = (liveApi == "DX9" || liveApi == "DX9(VK)" || liveApi == "DX8" || liveApi == "DX7");
                string liveDxName = "";
                if (liveApi == "DX8") liveDxName = "DX8 (运行中，推荐加速)";
                else if (liveApi == "DX9" || liveApi == "DX9(VK)") liveDxName = "DX9 (运行中，推荐加速)";
                else if (liveApi == "DX7") liveDxName = "DX7 (运行中，推荐加速)";
                else if (liveApi == "DX10") liveDxName = "DX10 (已走系统加速)";
                else if (liveApi == "DX11") liveDxName = "DX11 (已走系统加速)";
                else if (liveApi == "DX12") liveDxName = "DX12 (已走系统加速)";
                else if (liveApi == "VULKAN") liveDxName = "Vulkan (已原生加速)";
                else if (liveApi == "OGL" || liveApi == "OGL原生") liveDxName = liveApi + " (OpenGL)";

                if (IsBuiltInSystemApp(exePath, liveOldDx)) continue;
                if (string.IsNullOrEmpty(title) && !liveOldDx) continue;

                seenPaths.Add(exePath);
                PeAnalysis ana = PeInspector.Analyze(exePath);
                var cand = new RunningCandidate {
                    Pid = p.Id,
                    ProcessName = pname,
                    WindowTitle = title,
                    ExePath = exePath,
                    Analysis = ana,
                    LoadedOldDxLive = liveOldDx,
                    LiveDxName = liveDxName
                };
                result.Add(cand);
            } catch {}
        }

        result.Sort((a, b) => {
            int ra = a.IsRecommendedOldDx ? 0 : 1;
            int rb = b.IsRecommendedOldDx ? 0 : 1;
            if (ra != rb) return ra.CompareTo(rb);
            return string.Compare(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }
}

public class GraphicsCompatForm : Form {
    readonly float uiScale;
    EqTheme theme;
    bool isDark;

    List<GameCompatEntry> entries = new List<GameCompatEntry>();

    Panel topBar, oglCard, toolbarPanel, actionBar, statusBar;
    Label lblTitle, lblSub, lblOglTitle, lblOglStatus, lblPackBadge, lblActionHint, lblModePrefix, lblStatus, lblEmptyHint;
    M3PillButton btnTheme;
    Button btnRefresh, btnOglZink, btnOglNative;
    Button btnAddExe, btnScanProc, btnSyncAll;
    ComboBox cmbMode;
    bool updatingModeCombo;
    Button btnToggleDeploy, btnOpenDir, btnRemove;
    ListBox listGames;
    Font fontTitle, fontSub, fontBody, fontBold, fontSmall, fontMono;

    int S(int px) { return Math.Max(1, (int)Math.Round(px * uiScale)); }

    public GraphicsCompatForm(uint dpi) {
        float rawScale = Math.Max(1.0f, dpi / 96.0f);
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        float maxWScale = (wa.Width * 0.94f) / 920.0f;
        float maxHScale = (wa.Height * 0.92f) / 620.0f;
        uiScale = Math.Max(0.85f, Math.Min(rawScale, Math.Min(maxWScale, maxHScale)));

        isDark = EqEngine.LoadDarkThemePreference();
        theme = isDark ? EqTheme.CreateDark() : EqTheme.CreateLight();

        Text = "小米平板 6S Pro 图形与单游戏加速中心";
        StartPosition = FormStartPosition.CenterScreen;
        ShowIcon = false;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        ClientSize = new Size(S(920), S(620));
        MinimumSize = new Size(S(760), S(520));
        DoubleBuffered = true;

        string family = SystemFonts.MessageBoxFont.FontFamily.Name;
        fontTitle = new Font(family, Math.Max(15f, 15.5f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontSub = new Font(family, Math.Max(11.5f, 11.5f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);
        fontBody = new Font(family, Math.Max(13f, 13f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);
        fontBold = new Font(family, Math.Max(13f, 13f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontSmall = new Font(family, Math.Max(11.5f, 11.5f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);
        fontMono = new Font("Consolas", Math.Max(11.5f, 11.5f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);

        BuildLayout();
        ApplyTheme();
        LoadDataAndRefresh("就绪，已加载当前图形与游戏加速配置", false);
    }

    Button MakeTouchButton(string text, EventHandler onClick) {
        var b = new Button();
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 1;
        b.Font = fontBody;
        b.Cursor = Cursors.Hand;
        b.AutoEllipsis = true;
        b.UseMnemonic = false;
        b.Padding = new Padding(S(8), 0, S(8), 0);
        b.HandleCreated += (s, e) => TouchInputHelper.EnableDirectTouch(b.Handle);
        b.Paint += (s, pe) => {
            Button btn = s as Button;
            if (btn == null || btn.Enabled) return;
            using (var bg = new SolidBrush(theme.BandOffBg)) pe.Graphics.FillRectangle(bg, btn.ClientRectangle);
            using (var pen = new Pen(theme.BandOffBorder, 1f)) pe.Graphics.DrawRectangle(pen, 0, 0, btn.Width - 1, btn.Height - 1);
            Color mutedFg = theme.IsDark ? Color.FromArgb(136, 150, 174) : Color.FromArgb(130, 144, 164);
            TextRenderer.DrawText(pe.Graphics, btn.Text, btn.Font, btn.ClientRectangle, mutedFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        if (onClick != null) b.Click += onClick;
        return b;
    }

    void BuildLayout() {
        var root = new TableLayoutPanel();
        root.Dock = DockStyle.Fill;
        root.ColumnCount = 1;
        root.RowCount = 6;
        root.Padding = new Padding(0);
        root.Margin = new Padding(0);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(64)));  // topBar
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(84)));  // oglCard
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(54)));  // toolbar
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));    // game list
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(94)));  // action bar
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(34)));  // status bar
        Controls.Add(root);

        // 0. Header bar
        topBar = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(S(16), S(8), S(16), S(8)) };
        var topGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(96)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(82)));
        topGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var titleStack = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        titleStack.RowStyles.Add(new RowStyle(SizeType.Percent, 56f));
        titleStack.RowStyles.Add(new RowStyle(SizeType.Percent, 44f));
        lblTitle = new Label {
            Text = "图形与单游戏加速中心",
            Font = fontTitle,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft
        };
        lblSub = new Label {
            Text = "全局 OpenGL 引擎切换，DX9 / DX8 / DX7 单游戏无损转译（不动 System32）",
            Font = fontSub,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft,
            AutoEllipsis = true
        };
        titleStack.Controls.Add(lblTitle, 0, 0);
        titleStack.Controls.Add(lblSub, 0, 1);

        btnTheme = new M3PillButton(uiScale, theme) {
            Text = isDark ? "浅色" : "深色",
            VectorIcon = isDark ? 1 : 2,
            CustomRadius = 5f,
            Font = fontBody,
            Dock = DockStyle.Fill,
            Margin = new Padding(S(4), S(6), S(4), S(6))
        };
        btnTheme.Click += (s, e) => ToggleTheme();

        btnRefresh = MakeTouchButton("刷新", (s, e) => LoadDataAndRefresh("已刷新驱动状态与游戏目录检测", false));
        btnRefresh.Dock = DockStyle.Fill;
        btnRefresh.Margin = new Padding(S(4), S(6), 0, S(6));

        topGrid.Controls.Add(titleStack, 0, 0);
        topGrid.Controls.Add(btnTheme, 1, 0);
        topGrid.Controls.Add(btnRefresh, 2, 0);
        topBar.Controls.Add(topGrid);
        root.Controls.Add(topBar, 0, 0);

        // 1. Global OpenGL Engine Switcher Card
        oglCard = new Panel { Dock = DockStyle.Fill, Margin = new Padding(S(14), S(10), S(14), S(4)), Padding = new Padding(S(14), S(10), S(14), S(10)) };
        oglCard.Paint += OnCardPaintBorder;
        var oglGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
        oglGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        oglGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(180)));
        oglGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(205)));
        oglGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var oglInfo = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        oglInfo.RowStyles.Add(new RowStyle(SizeType.Percent, 48f));
        oglInfo.RowStyles.Add(new RowStyle(SizeType.Percent, 52f));
        lblOglTitle = new Label {
            Text = "全局 OpenGL 驱动引擎",
            Font = fontBold,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft
        };
        lblOglStatus = new Label {
            Text = "正在检测...",
            Font = fontSmall,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft,
            AutoEllipsis = true
        };
        oglInfo.Controls.Add(lblOglTitle, 0, 0);
        oglInfo.Controls.Add(lblOglStatus, 0, 1);

        btnOglZink = MakeTouchButton("Zink 转译（默认）", (s, e) => SwitchOpenGl(false));
        btnOglZink.Dock = DockStyle.Fill;
        btnOglZink.Margin = new Padding(S(6), S(5), S(4), S(5));

        btnOglNative = MakeTouchButton("原生 Freedreno（实验性）", (s, e) => SwitchOpenGl(true));
        btnOglNative.Dock = DockStyle.Fill;
        btnOglNative.Margin = new Padding(S(4), S(5), 0, S(5));

        oglGrid.Controls.Add(oglInfo, 0, 0);
        oglGrid.Controls.Add(btnOglZink, 1, 0);
        oglGrid.Controls.Add(btnOglNative, 2, 0);
        oglCard.Controls.Add(oglGrid);
        root.Controls.Add(oglCard, 0, 1);

        // 2. Per-Game Toolbar
        toolbarPanel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(S(14), S(4), S(14), S(4)), Padding = new Padding(0) };
        var tbGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1 };
        tbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(182)));
        tbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(176)));
        tbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(156)));
        tbGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tbGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        btnAddExe = MakeTouchButton("＋ 添加游戏 (.exe)", (s, e) => OnAddGameFromFile());
        btnAddExe.Font = fontBold;
        btnAddExe.Dock = DockStyle.Fill;
        btnAddExe.Margin = new Padding(0, S(4), S(8), S(4));

        btnScanProc = MakeTouchButton("扫描运行中程序", (s, e) => OnScanRunningProcesses());
        btnScanProc.Dock = DockStyle.Fill;
        btnScanProc.Margin = new Padding(0, S(4), S(8), S(4));

        btnSyncAll = MakeTouchButton("同步更新全部 DLL", (s, e) => OnSyncAllEnabled());
        btnSyncAll.Dock = DockStyle.Fill;
        btnSyncAll.Margin = new Padding(0, S(4), S(8), S(4));

        lblPackBadge = new Label {
            Text = "加速包检测中...",
            Font = fontSmall,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true
        };

        tbGrid.Controls.Add(btnAddExe, 0, 0);
        tbGrid.Controls.Add(btnScanProc, 1, 0);
        tbGrid.Controls.Add(btnSyncAll, 2, 0);
        tbGrid.Controls.Add(lblPackBadge, 3, 0);
        toolbarPanel.Controls.Add(tbGrid);
        root.Controls.Add(toolbarPanel, 0, 2);

        // 3. Touch-Friendly Owner-Drawn Game List
        var listWrap = new Panel { Dock = DockStyle.Fill, Margin = new Padding(S(14), S(2), S(14), S(6)), Padding = new Padding(1) };
        listWrap.Paint += OnCardPaintBorder;

        listGames = new ListBox();
        listGames.Dock = DockStyle.Fill;
        listGames.BorderStyle = BorderStyle.None;
        listGames.DrawMode = DrawMode.OwnerDrawFixed;
        listGames.ItemHeight = S(68);
        listGames.IntegralHeight = false;
        listGames.DrawItem += OnDrawGameItem;
        listGames.SelectedIndexChanged += (s, e) => UpdateActionBarState();
        listGames.HandleCreated += (s, e) => TouchInputHelper.EnableDirectTouch(listGames.Handle);

        lblEmptyHint = new Label {
            Text = "尚未添加需要单独加速的老游戏\r\n\r\n点击上方「＋ 添加游戏 (.exe)」或「扫描运行中程序」\r\n工具将自动识别 32/64 位与 DX9 / DX8 / DX7，一键无损部署与还原",
            Font = fontBody,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Visible = false
        };

        listWrap.Controls.Add(lblEmptyHint);
        listWrap.Controls.Add(listGames);
        lblEmptyHint.BringToFront();
        root.Controls.Add(listWrap, 0, 3);

        // 4. Selected Game Action Bar (2 rows: info/hint + big touch controls)
        actionBar = new Panel { Dock = DockStyle.Fill, Margin = new Padding(S(14), 0, S(14), S(8)), Padding = new Padding(S(12), S(8), S(12), S(8)) };
        actionBar.Paint += OnCardPaintBorder;

        var actRoot = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        actRoot.RowStyles.Add(new RowStyle(SizeType.Absolute, S(24)));
        actRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        lblActionHint = new Label {
            Text = "选择列表中的游戏以切换模式、启用或一键还原（不影响其他程序与系统目录）",
            Font = fontSmall,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };

        var actBtns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 1 };
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(74)));  // 加速策略:
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(268))); // ComboBox (智能自动 默认)
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));    // spacer
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(156))); // 一键启用加速 / 停用并还原
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(96)));  // 打开目录
        actBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(84)));  // 移除
        actBtns.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        lblModePrefix = new Label {
            Text = "加速策略",
            Font = fontBody,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        cmbMode = new ComboBox {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            Font = fontBody,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, S(10), 0, S(2))
        };
        cmbMode.Items.Add("智能自动（推荐，免判断 DX7/8/9）");
        cmbMode.Items.Add("仅 DXVK DX9（手动指定）");
        cmbMode.Items.Add("仅 DXVK DX8（手动指定）");
        cmbMode.Items.Add("仅 cnc-ddraw DX7（手动指定）");
        cmbMode.SelectedIndexChanged += (s, e) => {
            if (updatingModeCombo || cmbMode.SelectedIndex < 0) return;
            CompatMode[] map = new CompatMode[] { CompatMode.Auto, CompatMode.DxvkDx9, CompatMode.DxvkDx8, CompatMode.CncDdraw };
            OnSelectEntryMode(map[cmbMode.SelectedIndex]);
        };

        btnToggleDeploy = MakeTouchButton("一键启用加速", (s, e) => OnToggleSelectedDeploy());
        btnToggleDeploy.Font = fontBold;
        btnOpenDir = MakeTouchButton("打开目录", (s, e) => OnOpenSelectedDir());
        btnRemove = MakeTouchButton("移除", (s, e) => OnRemoveSelected());

        Button[] rowBtns = new Button[] { btnToggleDeploy, btnOpenDir, btnRemove };
        for (int i = 0; i < rowBtns.Length; i++) {
            rowBtns[i].Dock = DockStyle.Fill;
            rowBtns[i].Margin = new Padding(S(6), S(6), 0, S(2));
        }

        actBtns.Controls.Add(lblModePrefix, 0, 0);
        actBtns.Controls.Add(cmbMode, 1, 0);
        actBtns.Controls.Add(new Panel { Dock = DockStyle.Fill }, 2, 0);
        actBtns.Controls.Add(btnToggleDeploy, 3, 0);
        actBtns.Controls.Add(btnOpenDir, 4, 0);
        actBtns.Controls.Add(btnRemove, 5, 0);

        actRoot.Controls.Add(lblActionHint, 0, 0);
        actRoot.Controls.Add(actBtns, 0, 1);
        actionBar.Controls.Add(actRoot);
        root.Controls.Add(actionBar, 0, 4);

        // 5. Status bar
        statusBar = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(S(16), 0, S(16), 0) };
        lblStatus = new Label {
            Text = "就绪",
            Font = fontSmall,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
        statusBar.Controls.Add(lblStatus);
        root.Controls.Add(statusBar, 0, 5);
    }

    void OnCardPaintBorder(object sender, PaintEventArgs e) {
        Control c = sender as Control;
        if (c == null) return;
        using (var pen = new Pen(theme.ControlBorder, 1f)) {
            e.Graphics.DrawRectangle(pen, 0, 0, c.Width - 1, c.Height - 1);
        }
    }

    void OnDrawGameItem(object sender, DrawItemEventArgs e) {
        if (e.Index < 0 || e.Index >= entries.Count) return;
        GameCompatEntry item = entries[e.Index];
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        bool sel = (e.State & DrawItemState.Selected) != 0;
        Color rowBg = sel
            ? (theme.IsDark ? Color.FromArgb(30, 54, 74) : Color.FromArgb(224, 242, 254))
            : ((e.Index % 2 == 0) ? theme.PanelBg : theme.FormBg);
        using (var bg = new SolidBrush(rowBg)) g.FillRectangle(bg, e.Bounds);

        if (sel) {
            using (var bar = new SolidBrush(theme.AccentBorder)) {
                g.FillRectangle(bar, e.Bounds.X, e.Bounds.Y + S(4), S(4), e.Bounds.Height - S(8));
            }
        }
        using (var sep = new Pen(theme.GraphGrid, 1f)) {
            g.DrawLine(sep, e.Bounds.X + S(10), e.Bounds.Bottom - 1, e.Bounds.Right - S(10), e.Bounds.Bottom - 1);
        }

        int padX = S(14);
        int topY = e.Bounds.Y + S(10);
        int botY = e.Bounds.Y + S(38);
        bool exists = File.Exists(item.ExePath);

        // Status pill on right
        string badgeText = !exists ? "文件缺失" : (item.Enabled ? "已启用" : "已停用");
        Color badgeBg = !exists
            ? theme.DangerBg
            : (item.Enabled ? (theme.IsDark ? Color.FromArgb(20, 83, 45) : Color.FromArgb(220, 252, 231)) : theme.ControlBg);
        Color badgeFg = !exists
            ? Color.White
            : (item.Enabled ? theme.OkText : theme.TextMuted);

        int badgeW = S(74);
        int badgeH = S(26);
        Rectangle badgeRect = new Rectangle(e.Bounds.Right - badgeW - S(14), e.Bounds.Y + (e.Bounds.Height - badgeH) / 2, badgeW, badgeH);
        using (var bb = new SolidBrush(badgeBg)) g.FillRectangle(bb, badgeRect);
        using (var bp = new Pen(item.Enabled && exists ? theme.OkText : theme.ControlBorder, 1f)) g.DrawRectangle(bp, badgeRect);
        TextRenderer.DrawText(g, badgeText, fontSmall, badgeRect, badgeFg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        // Mode & Arch tags right beside status pill
        string modeTag = CompatManager.GetModeShortLabel(item.Mode);
        string archTag = (item.Arch == PeArch.X64) ? "64位" : (item.Arch == PeArch.X86 ? "32位" : "未知");
        string metaText = archTag + " / " + (string.IsNullOrEmpty(item.DetectedApi) ? "DX" : item.DetectedApi) + "  |  " + modeTag;
        int metaW = S(240);
        Rectangle metaRect = new Rectangle(badgeRect.X - metaW - S(12), e.Bounds.Y + S(12), metaW, e.Bounds.Height - S(24));
        TextRenderer.DrawText(g, metaText, fontSmall, metaRect, theme.AccentText, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Left: Title + optional anti-cheat tag
        int textMaxW = Math.Max(S(140), metaRect.X - (e.Bounds.X + padX) - S(10));
        string titleLine = item.DisplayName;
        if (item.HasAntiCheat) titleLine += "  [含反作弊: " + item.AntiCheatName + "]";
        Rectangle titleRect = new Rectangle(e.Bounds.X + padX, topY, textMaxW, S(24));
        TextRenderer.DrawText(g, titleLine, fontBold, titleRect, item.HasAntiCheat ? theme.RefCurve : theme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        Rectangle pathRect = new Rectangle(e.Bounds.X + padX, botY, textMaxW, S(22));
        TextRenderer.DrawText(g, item.ExePath, fontSmall, pathRect, theme.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    void StyleButton(Button b, bool accent, bool danger, bool enabled) {
        if (b == null) return;
        b.Enabled = enabled;
        if (!enabled) {
            b.BackColor = theme.BandOffBg;
            b.ForeColor = theme.TextMuted;
            b.FlatAppearance.BorderColor = theme.BandOffBorder;
            b.FlatAppearance.MouseOverBackColor = theme.BandOffBg;
            return;
        }
        if (danger) {
            b.BackColor = theme.IsDark ? Color.FromArgb(95, 28, 34) : Color.FromArgb(254, 226, 226);
            b.ForeColor = theme.IsDark ? Color.FromArgb(254, 202, 202) : Color.FromArgb(153, 27, 27);
            b.FlatAppearance.BorderColor = theme.WarnText;
            b.FlatAppearance.MouseOverBackColor = theme.DangerBg;
        } else if (accent) {
            b.BackColor = theme.AccentBg;
            b.ForeColor = Color.White;
            b.FlatAppearance.BorderColor = theme.AccentBorder;
            b.FlatAppearance.MouseOverBackColor = theme.AccentBorder;
        } else {
            b.BackColor = theme.ButtonBg;
            b.ForeColor = theme.TextPrimary;
            b.FlatAppearance.BorderColor = theme.ControlBorder;
            b.FlatAppearance.MouseOverBackColor = theme.ButtonHover;
        }
    }

    void ApplyTheme() {
        BackColor = theme.FormBg;
        ForeColor = theme.TextPrimary;
        topBar.BackColor = theme.TopBg;
        oglCard.BackColor = theme.PanelBg;
        toolbarPanel.BackColor = theme.FormBg;
        actionBar.BackColor = theme.PanelBg;
        statusBar.BackColor = theme.StatusBg;
        listGames.BackColor = theme.PanelBg;
        listGames.ForeColor = theme.TextPrimary;
        lblEmptyHint.BackColor = theme.PanelBg;
        lblEmptyHint.ForeColor = theme.TextMuted;

        lblTitle.ForeColor = theme.TextPrimary;
        lblSub.ForeColor = theme.TextSecondary;
        lblOglTitle.ForeColor = theme.TextPrimary;
        lblOglStatus.ForeColor = theme.TextSecondary;
        lblActionHint.ForeColor = theme.TextSecondary;
        if (lblModePrefix != null) lblModePrefix.ForeColor = theme.TextSecondary;
        if (cmbMode != null) { cmbMode.BackColor = theme.ControlBg; cmbMode.ForeColor = theme.TextPrimary; }
        lblStatus.ForeColor = theme.TextSecondary;

        btnTheme.Theme = theme;
        btnTheme.Text = isDark ? "浅色" : "深色";
        btnTheme.VectorIcon = isDark ? 1 : 2;
        btnTheme.Invalidate();
        StyleButton(btnRefresh, false, false, true);
        StyleButton(btnAddExe, true, false, true);
        StyleButton(btnScanProc, false, false, true);
        StyleButton(btnSyncAll, false, false, true);
        StyleButton(btnOpenDir, false, false, listGames.SelectedIndex >= 0);
        StyleButton(btnRemove, false, true, listGames.SelectedIndex >= 0);

        RefreshOpenGlCard();
        UpdateActionBarState();
        Invalidate(true);
    }

    void ToggleTheme() {
        isDark = !isDark;
        EqEngine.SaveDarkThemePreference(isDark);
        theme = isDark ? EqTheme.CreateDark() : EqTheme.CreateLight();
        ApplyTheme();
    }

    void SetStatus(string text, bool isError) {
        lblStatus.Text = text ?? "";
        lblStatus.ForeColor = isError ? theme.WarnText : theme.OkText;
    }

    void RefreshOpenGlCard() {
        OpenGlEngineState st = CompatManager.ReadOpenGlState();
        bool nativeActive = st.IsNativeFreedrenoActive;
        string modeDesc = nativeActive ? "原生 Freedreno" : "Zink 转译";
        string dll64 = string.IsNullOrEmpty(st.EffectiveOgl64) ? "未检测到" : st.EffectiveOgl64;
        if (!st.HasNativeFreedreno64) {
            lblOglStatus.Text = string.Format("当前: {0} ({1})，原生 Freedreno 未安装", modeDesc, dll64);
        } else if (st.UsesDispatcher) {
            lblOglStatus.Text = string.Format("当前: {0} ({1})，免重启即时生效", modeDesc, dll64);
        } else {
            lblOglStatus.Text = string.Format("当前: {0} ({1})，切换后重启平板生效", modeDesc, dll64);
        }
        StyleButton(btnOglZink, !nativeActive, false, !string.IsNullOrEmpty(st.AdapterKeyPath));
        StyleButton(btnOglNative, nativeActive, false, !string.IsNullOrEmpty(st.AdapterKeyPath) && st.HasNativeFreedreno64);
    }

    void SwitchOpenGl(bool useNative) {
        string err;
        if (CompatManager.TrySetOpenGlEngine(useNative, out err)) {
            RefreshOpenGlCard();
            OpenGlEngineState after = CompatManager.ReadOpenGlState();
            if (after.UsesDispatcher) {
                SetStatus(useNative
                    ? "已立即切换为「原生 Freedreno」，重新启动游戏即可生效（无需重启平板）"
                    : "已立即切换为「Zink 转译（默认）」，重新启动游戏即可生效（无需重启平板）", false);
            } else {
                SetStatus(useNative
                    ? "已切换为「原生 Freedreno（实验性）」，重启平板后生效"
                    : "已恢复为「Zink 转译（默认）」，重启平板后生效", false);
            }
            return;
        }
        if (err == "NEED_ADMIN") {
            try {
                var psi = new ProcessStartInfo {
                    FileName = Application.ExecutablePath,
                    Arguments = "--gfx-set-ogl " + (useNative ? "freedreno" : "zink"),
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process proc = Process.Start(psi);
                if (proc != null) {
                    proc.WaitForExit(15000);
                    RefreshOpenGlCard();
                    if (proc.ExitCode == 0) {
                        SetStatus("已通过管理员权限切换 OpenGL 引擎（新开程序生效）", false);
                    } else {
                        SetStatus("切换 OpenGL 引擎失败（exit=" + proc.ExitCode + "）", true);
                    }
                }
            } catch (Exception ex) {
                SetStatus("已取消或提权失败: " + ex.Message, true);
            }
            return;
        }
        SetStatus(err ?? "切换 OpenGL 引擎失败", true);
    }

    public void LoadDataAndRefresh(string statusMsg, bool isErr) {
        int prevIdx = listGames.SelectedIndex;
        entries = CompatManager.LoadEntries();
        listGames.BeginUpdate();
        listGames.Items.Clear();
        for (int i = 0; i < entries.Count; i++) {
            listGames.Items.Add(entries[i].DisplayName ?? entries[i].ExePath);
        }
        if (entries.Count > 0) {
            listGames.SelectedIndex = (prevIdx >= 0 && prevIdx < entries.Count) ? prevIdx : 0;
        }
        listGames.EndUpdate();

        bool okPack = CompatManager.HasDxvkPack() || CompatManager.HasCncDdrawPack();
        lblPackBadge.Text = (okPack ? "加速包就绪: " : "⚠ ") + CompatManager.GetCompatPackVersion();
        lblPackBadge.ForeColor = okPack ? theme.OkText : theme.WarnText;

        RefreshOpenGlCard();
        UpdateActionBarState();
        bool empty = (entries.Count == 0);
        listGames.Visible = !empty;
        lblEmptyHint.Visible = empty;
        if (empty) lblEmptyHint.BringToFront();
        listGames.Invalidate();
        if (!string.IsNullOrEmpty(statusMsg)) SetStatus(statusMsg, isErr);
    }

    GameCompatEntry SelectedEntry() {
        int idx = listGames.SelectedIndex;
        if (idx < 0 || idx >= entries.Count) return null;
        return entries[idx];
    }

    void UpdateActionBarState() {
        GameCompatEntry sel = SelectedEntry();
        bool has = (sel != null);
        if (!has) {
            lblActionHint.Text = "点上方「＋ 添加游戏 (.exe)」或「扫描运行中程序」，无需判断 DX 几，自动识别并一键加速";
            updatingModeCombo = true;
            cmbMode.SelectedIndex = 0;
            cmbMode.Enabled = false;
            updatingModeCombo = false;
            btnToggleDeploy.Text = "一键启用加速";
            StyleButton(btnToggleDeploy, false, false, false);
            StyleButton(btnOpenDir, false, false, false);
            StyleButton(btnRemove, false, true, false);
            return;
        }

        string archStr = (sel.Arch == PeArch.X64) ? "x64 (64位)" : (sel.Arch == PeArch.X86 ? "x86 (32位)" : "未知架构");
        lblActionHint.Text = string.Format("当前选中：{0}  |  架构：{1}  |  识别图形接口：{2}",
            sel.DisplayName, archStr, sel.DetectedApi);

        updatingModeCombo = true;
        int idx = 0;
        if (sel.Mode == CompatMode.DxvkDx9) idx = 1;
        else if (sel.Mode == CompatMode.DxvkDx8) idx = 2;
        else if (sel.Mode == CompatMode.CncDdraw) idx = 3;
        cmbMode.SelectedIndex = idx;
        cmbMode.Enabled = (sel.Arch != PeArch.Arm64);
        updatingModeCombo = false;

        btnToggleDeploy.Text = sel.Enabled ? "停用并还原" : "一键启用加速";
        StyleButton(btnToggleDeploy, !sel.Enabled, sel.Enabled, sel.Arch != PeArch.Arm64);
        StyleButton(btnOpenDir, false, false, Directory.Exists(sel.GameDir));
        StyleButton(btnRemove, false, true, true);
    }

    void AddOrFocusGame(string exePath, bool autoDeploy) {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;
        for (int i = 0; i < entries.Count; i++) {
            if (string.Equals(entries[i].ExePath, exePath, StringComparison.OrdinalIgnoreCase)) {
                listGames.SelectedIndex = i;
                SetStatus("该游戏已在列表中，已为你定位。", false);
                return;
            }
        }

        PeAnalysis ana = PeInspector.Analyze(exePath);
        if (ana.Arch == PeArch.Arm64) {
            MessageBox.Show(this,
                "检测到该程序为原生 ARM64 程序（通常直接走系统原生加速），无需添加 DX8/DX9/DX7 兼容 DLL。",
                "无需添加", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (ana.ImportsModernApi && !ana.ImportsD3d9 && !ana.ImportsD3d8 && !ana.ImportsDdraw) {
            DialogResult dr = MessageBox.Show(this,
                string.Format("检测到 {0} 使用 {1}，系统已自带原生加速，通常不需要额外 DXVK DX9 DLL。\n\n如果你确定它运行时会动态加载 d3d9.dll，仍可点「是」继续添加。",
                    Path.GetFileName(exePath), ana.ModernApiName),
                "检测到现代图形接口", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (dr != DialogResult.Yes) return;
        }
        if (ana.HasAntiCheat) {
            DialogResult dr = MessageBox.Show(this,
                string.Format("警告：在游戏目录检测到反作弊组件（{0}）。\n\n向带反作弊的网游目录放置第三方 d3d9.dll / ddraw.dll 可能导致游戏报错或风控！\n是否仅加入列表（暂不自动部署）？",
                    ana.AntiCheatName),
                "反作弊安全提醒", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dr != DialogResult.Yes) return;
            autoDeploy = false;
        }

        var entry = new GameCompatEntry {
            ExePath = exePath,
            DisplayName = Path.GetFileNameWithoutExtension(exePath),
            Arch = ana.Arch,
            DetectedApi = ana.ApiLabel(),
            Mode = ana.RecommendedMode(),
            Enabled = false,
            HasAntiCheat = ana.HasAntiCheat,
            AntiCheatName = ana.AntiCheatName ?? "",
            DeployedVersion = ""
        };
        entries.Add(entry);
        CompatManager.SaveEntries(entries);
        LoadDataAndRefresh(null, false);
        listGames.SelectedIndex = entries.Count - 1;

        if (autoDeploy) {
            string msg;
            bool ok = CompatManager.Deploy(entry, out msg);
            CompatManager.SaveEntries(entries);
            listGames.Invalidate();
            UpdateActionBarState();
            SetStatus(msg, !ok);
        } else {
            SetStatus("已添加 " + entry.DisplayName + "（暂未启用，可手动检查后启用）", false);
        }
    }

    void OnAddGameFromFile() {
        using (var ofd = new OpenFileDialog()) {
            ofd.Title = "选择要开启单游戏图形加速的游戏主程序 (.exe)";
            ofd.Filter = "游戏主程序 (*.exe)|*.exe|所有文件 (*.*)|*.*";
            ofd.CheckFileExists = true;
            if (ofd.ShowDialog(this) == DialogResult.OK) {
                AddOrFocusGame(ofd.FileName, true);
            }
        }
    }

    void OnScanRunningProcesses() {
        Cursor = Cursors.WaitCursor;
        List<RunningCandidate> list;
        try {
            list = CompatManager.ScanRunningProcesses();
        } finally {
            Cursor = Cursors.Default;
        }
        if (list.Count == 0) {
            SetStatus("当前未检测到运行中的非系统桌面程序/游戏，可直接点「＋ 添加游戏 (.exe)」手动选择。", false);
            return;
        }
        using (var dlg = new RunningProcessPickerForm(list, uiScale, theme)) {
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Selected != null) {
                // Process is currently running, so add to list and inform user if file locked during deploy
                AddOrFocusGame(dlg.Selected.ExePath, !dlg.Selected.LoadedOldDxLive);
                if (dlg.Selected.LoadedOldDxLive) {
                    SetStatus("已添加运行中的 " + dlg.Selected.ProcessName + "：请先关闭该游戏，再点「一键启用加速」即可生效。", false);
                }
            }
        }
    }

    void OnSelectEntryMode(CompatMode mode) {
        GameCompatEntry sel = SelectedEntry();
        if (sel == null || sel.Mode == mode) return;
        bool wasEnabled = sel.Enabled;
        sel.Mode = mode;
        if (wasEnabled) {
            string msg;
            bool ok = CompatManager.Deploy(sel, out msg);
            CompatManager.SaveEntries(entries);
            listGames.Invalidate();
            UpdateActionBarState();
            SetStatus(msg, !ok);
        } else {
            CompatManager.SaveEntries(entries);
            listGames.Invalidate();
            UpdateActionBarState();
            SetStatus("已将 " + sel.DisplayName + " 模式设为 " + CompatManager.GetModeShortLabel(mode) + "（尚未启用）", false);
        }
    }

    void OnToggleSelectedDeploy() {
        GameCompatEntry sel = SelectedEntry();
        if (sel == null) return;
        string msg;
        bool ok;
        if (sel.Enabled) {
            ok = CompatManager.Restore(sel, out msg);
        } else {
            if (sel.HasAntiCheat) {
                DialogResult dr = MessageBox.Show(this,
                    "该目录包含反作弊文件（" + sel.AntiCheatName + "），强行部署第三方 DLL 存在风险，确定继续？",
                    "确认部署", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (dr != DialogResult.Yes) return;
            }
            ok = CompatManager.Deploy(sel, out msg);
        }
        CompatManager.SaveEntries(entries);
        listGames.Invalidate();
        UpdateActionBarState();
        SetStatus(msg, !ok);
    }

    void OnSyncAllEnabled() {
        int updated = 0, failed = 0;
        for (int i = 0; i < entries.Count; i++) {
            if (!entries[i].Enabled) continue;
            string msg;
            if (CompatManager.Deploy(entries[i], out msg)) updated++;
            else failed++;
        }
        CompatManager.SaveEntries(entries);
        listGames.Invalidate();
        UpdateActionBarState();
        if (updated == 0 && failed == 0) {
            SetStatus("当前没有已启用的游戏需要同步。", false);
        } else {
            SetStatus(string.Format("同步完成：已更新 {0} 个游戏，失败 {1} 个。", updated, failed), failed > 0);
        }
    }

    void OnOpenSelectedDir() {
        GameCompatEntry sel = SelectedEntry();
        if (sel == null || !Directory.Exists(sel.GameDir)) return;
        try {
            Process.Start("explorer.exe", "\"" + sel.GameDir + "\"");
        } catch (Exception ex) {
            SetStatus("打开目录失败: " + ex.Message, true);
        }
    }

    void OnRemoveSelected() {
        GameCompatEntry sel = SelectedEntry();
        if (sel == null) return;
        if (sel.Enabled) {
            string msg;
            if (!CompatManager.Restore(sel, out msg)) {
                SetStatus("无法移除：" + msg, true);
                return;
            }
        }
        string name = sel.DisplayName;
        entries.Remove(sel);
        CompatManager.SaveEntries(entries);
        LoadDataAndRefresh("已还原并移除 " + name, false);
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            if (fontTitle != null) fontTitle.Dispose();
            if (fontSub != null) fontSub.Dispose();
            if (fontBody != null) fontBody.Dispose();
            if (fontBold != null) fontBold.Dispose();
            if (fontSmall != null) fontSmall.Dispose();
            if (fontMono != null) fontMono.Dispose();
        }
        base.Dispose(disposing);
    }
}

class RunningProcessPickerForm : Form {
    readonly List<RunningCandidate> candidates;
    readonly float uiScale;
    readonly EqTheme theme;
    ListBox list;
    public RunningCandidate Selected;
    Font fontBold, fontSmall, fontBody;

    int S(int px) { return Math.Max(1, (int)Math.Round(px * uiScale)); }

    public RunningProcessPickerForm(List<RunningCandidate> items, float scale, EqTheme th) {
        candidates = items;
        uiScale = scale;
        theme = th;

        Text = "选择运行中的程序 / 游戏";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(S(680), S(420));
        BackColor = theme.FormBg;
        ForeColor = theme.TextPrimary;

        string family = SystemFonts.MessageBoxFont.FontFamily.Name;
        fontBold = new Font(family, Math.Max(13f, 13f * uiScale), FontStyle.Bold, GraphicsUnit.Pixel);
        fontBody = new Font(family, Math.Max(12.5f, 12.5f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);
        fontSmall = new Font(family, Math.Max(11f, 11f * uiScale), FontStyle.Regular, GraphicsUnit.Pixel);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(S(14)) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(30)));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(48)));

        var lbl = new Label {
            Text = "已按是否检测到 DX9 / DX8 / DX7 排序（推荐项置顶）：",
            Font = fontBody,
            ForeColor = theme.TextSecondary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        list = new ListBox {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = S(58),
            IntegralHeight = false,
            BackColor = theme.PanelBg,
            ForeColor = theme.TextPrimary
        };
        list.HandleCreated += (s, e) => TouchInputHelper.EnableDirectTouch(list.Handle);
        for (int i = 0; i < candidates.Count; i++) list.Items.Add(candidates[i].ProcessName);
        if (candidates.Count > 0) list.SelectedIndex = 0;
        list.DrawItem += (s, e) => {
            if (e.Index < 0 || e.Index >= candidates.Count) return;
            RunningCandidate c = candidates[e.Index];
            bool sel = (e.State & DrawItemState.Selected) != 0;
            Color bg = sel ? (theme.IsDark ? Color.FromArgb(30, 54, 74) : Color.FromArgb(224, 242, 254)) : theme.PanelBg;
            using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
            string tag = !string.IsNullOrEmpty(c.LiveDxName) ? c.LiveDxName : (c.Analysis != null ? c.Analysis.ApiLabel() : "");
            string arch = c.Analysis != null ? c.Analysis.ArchLabel() : "";
            string head = c.ProcessName + (string.IsNullOrEmpty(c.WindowTitle) ? "" : (" — " + c.WindowTitle));
            Rectangle r1 = new Rectangle(e.Bounds.X + S(10), e.Bounds.Y + S(6), e.Bounds.Width - S(190), S(24));
            Rectangle rTag = new Rectangle(e.Bounds.Right - S(180), e.Bounds.Y + S(6), S(170), S(24));
            Rectangle r2 = new Rectangle(e.Bounds.X + S(10), e.Bounds.Y + S(32), e.Bounds.Width - S(20), S(20));
            TextRenderer.DrawText(e.Graphics, head, fontBold, r1, theme.TextPrimary, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(e.Graphics, arch + " / " + tag, fontSmall, rTag, c.IsRecommendedOldDx ? theme.OkText : theme.TextMuted, TextFormatFlags.Right | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(e.Graphics, c.ExePath, fontSmall, r2, theme.TextMuted, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        list.DoubleClick += (s, e) => ConfirmPick();

        var btnRow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, S(8), 0, 0) };
        var btnOk = new Button {
            Text = "添加选中程序",
            Width = S(136),
            Height = S(36),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.AccentBg,
            ForeColor = Color.White,
            Font = fontBold,
            Cursor = Cursors.Hand
        };
        btnOk.FlatAppearance.BorderColor = theme.AccentBorder;
        btnOk.Click += (s, e) => ConfirmPick();

        var btnCancel = new Button {
            Text = "取消",
            Width = S(88),
            Height = S(36),
            FlatStyle = FlatStyle.Flat,
            BackColor = theme.ButtonBg,
            ForeColor = theme.TextPrimary,
            Font = fontBody,
            Cursor = Cursors.Hand
        };
        btnCancel.FlatAppearance.BorderColor = theme.ControlBorder;
        btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

        btnRow.Controls.Add(btnOk);
        btnRow.Controls.Add(btnCancel);

        root.Controls.Add(lbl, 0, 0);
        root.Controls.Add(list, 0, 1);
        root.Controls.Add(btnRow, 0, 2);
        Controls.Add(root);
    }

    void ConfirmPick() {
        if (list.SelectedIndex >= 0 && list.SelectedIndex < candidates.Count) {
            Selected = candidates[list.SelectedIndex];
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            if (fontBold != null) fontBold.Dispose();
            if (fontBody != null) fontBody.Dispose();
            if (fontSmall != null) fontSmall.Dispose();
        }
        base.Dispose(disposing);
    }
}

}
