using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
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
            case PeArch.X86: return "x86";
            case PeArch.X64: return "x64";
            case PeArch.Arm64: return "ARM64";
            default: return Lang.T("未知架构", "Unknown");
        }
    }

    public string ApiLabel() {
        if (ImportsD3d8) return "DX8";
        if (ImportsD3d9) return "DX9";
        if (ImportsDdraw) return "DX7/DDraw";
        if (ImportsModernApi && !string.IsNullOrEmpty(ModernApiName)) return ModernApiName;
        return Lang.T("动态", "Dynamic");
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
    public string LiveApi;

    public bool IsRecommendedOldDx {
        get {
            if (LoadedOldDxLive) return true;
            if (Analysis != null && (Analysis.ImportsD3d9 || Analysis.ImportsD3d8 || Analysis.ImportsDdraw)) return true;
            return false;
        }
    }
}

public static class PeAnalyzer {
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
                    else if (low == "d3d12.dll") { res.ImportsModernApi = true; res.ModernApiName = "DX12"; }
                    else if (low == "d3d11.dll") { res.ImportsModernApi = true; if (string.IsNullOrEmpty(res.ModernApiName)) res.ModernApiName = "DX11"; }
                    else if (low == "vulkan-1.dll") { res.ImportsModernApi = true; if (string.IsNullOrEmpty(res.ModernApiName)) res.ModernApiName = "Vulkan"; }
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

    public string EffectiveOgl32 {
        get {
            if (!UsesDispatcher) return CurrentOgl32 ?? "";
            return (IsNativeFreedrenoActive && HasNativeFreedreno32)
                ? CompatManager.NativeOgl32Name
                : CompatManager.ZinkBackend32Name;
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
                    error = Lang.T("无法写入 OpenGL 配置", "Failed to write OpenGL config");
                    return false;
                }
                key.SetValue("Engine", val, RegistryValueKind.String);
            }
        } catch (Exception ex) {
            error = Lang.T("写入 OpenGL 配置失败: ", "Failed to write OpenGL config: ") + ex.Message;
            return false;
        }
        // Best-effort mirror to HKLM so elevated apps share the same default; never fail if non-admin.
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

    static bool WriteAdapterOglRegistry(string adapterKeyPath, string target64, string target32, out string error) {
        error = null;
        try {
            using (RegistryKey sub = Registry.LocalMachine.OpenSubKey(adapterKeyPath, true)) {
                if (sub == null) {
                    error = Lang.T("无法打开驱动注册表", "Failed to open driver registry key");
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

            return true;
        } catch (UnauthorizedAccessException) {
            error = "NEED_ADMIN";
            return false;
        } catch (Exception ex) {
            error = Lang.T("写入 OpenGL 注册表失败: ", "Failed to write OpenGL registry: ") + ex.Message;
            return false;
        }
    }

    public static string GetModeLabel(CompatMode mode) {
        switch (mode) {
            case CompatMode.Auto: return Lang.T("自动", "Auto");
            case CompatMode.DxvkDx9: return "DXVK DX9";
            case CompatMode.DxvkDx8: return "DXVK DX8";
            case CompatMode.CncDdraw: return "cnc-ddraw DX7";
            default: return Lang.T("自动", "Auto");
        }
    }

    public static string GetModeShortLabel(CompatMode mode) {
        switch (mode) {
            case CompatMode.Auto: return Lang.T("自动", "Auto");
            case CompatMode.DxvkDx9: return "DXVK DX9";
            case CompatMode.DxvkDx8: return "DXVK DX8";
            case CompatMode.CncDdraw: return "cnc-ddraw DX7";
            default: return Lang.T("自动", "Auto");
        }
    }

    public static string GetCompatPackVersion() {
        string verPath = Path.Combine(CompatRoot, "version.txt");
        try {
            if (File.Exists(verPath)) return File.ReadAllText(verPath, Encoding.UTF8).Trim().Replace("\u00B7", "/");
        } catch {}
        bool hasDxvk = HasDxvkPack();
        bool hasDdraw = HasCncDdrawPack();
        if (hasDxvk && hasDdraw) return "DXVK 3.2.1 / cnc-ddraw 7.1";
        if (hasDxvk) return "DXVK 3.2.1";
        if (hasDdraw) return "cnc-ddraw 7.1";
        return Lang.T("未安装", "Not installed");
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
            error = Lang.T("未找到 Adreno 740 驱动", "Adreno 740 driver not found");
            return false;
        }
        if (useNativeFreedreno && !st.HasNativeFreedreno64) {
            error = Lang.T("未安装 Freedreno 驱动文件 (System32\\" + NativeOgl64Name + ")", "Freedreno driver file not found (System32\\" + NativeOgl64Name + ")");
            return false;
        }
        if (st.HasDispatcher) {
            if (!WriteDispatcherEnginePref(useNativeFreedreno, out error)) {
                return false;
            }
            // If an older driver install left OpenGLDriverName pointing directly at
            // adreno740_ogl_freedreno.dll instead of the dispatcher adreno740_ogl.dll,
            // restore it to the dispatcher so future switches are instant without UAC.
            if (!st.UsesDispatcher) {
                if (!WriteAdapterOglRegistry(st.AdapterKeyPath, ZinkOgl64Name, ZinkOgl32Name, out error)) {
                    return false;
                }
            }
            return true;
        }
        string target64 = useNativeFreedreno ? NativeOgl64Name : ZinkOgl64Name;
        string target32 = (useNativeFreedreno && st.HasNativeFreedreno32) ? NativeOgl32Name : ZinkOgl32Name;
        return WriteAdapterOglRegistry(st.AdapterKeyPath, target64, target32, out error);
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
            message = Lang.T("找不到游戏主程序", "Game executable not found");
            return false;
        }
        string dir = entry.GameDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
            message = Lang.T("游戏目录不存在", "Game folder not found");
            return false;
        }

        var fileMap = new List<KeyValuePair<string, string>>();
        if (entry.Mode == CompatMode.Auto) {
            if (entry.Arch == PeArch.Arm64) {
                message = Lang.T("原生 ARM64 无需兼容层", "Native ARM64 needs no compatibility layer");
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
                message = Lang.T("未找到加速包 (", "Compat pack not found (") + CompatRoot + ")";
                return false;
            }
        } else if (entry.Mode == CompatMode.CncDdraw) {
            if (entry.Arch == PeArch.X64 || entry.Arch == PeArch.Arm64) {
                message = Lang.T("cnc-ddraw 仅支持 32 位 (x86)", "cnc-ddraw supports 32-bit (x86) only");
                return false;
            }
            string srcDll = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.dll");
            string srcIni = Path.Combine(CompatRoot, @"cnc-ddraw\ddraw.ini");
            if (!File.Exists(srcDll)) {
                message = Lang.T("未找到文件: ", "File not found: ") + srcDll;
                return false;
            }
            fileMap.Add(new KeyValuePair<string, string>(srcDll, "ddraw.dll"));
            if (File.Exists(srcIni)) fileMap.Add(new KeyValuePair<string, string>(srcIni, "ddraw.ini"));
        } else {
            if (entry.Arch == PeArch.Arm64) {
                message = Lang.T("原生 ARM64 不支持部署 DXVK DLL", "Native ARM64 does not support DXVK DLLs");
                return false;
            }
            string sub = (entry.Arch == PeArch.X64) ? "x64" : "x32";
            string d3d9 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d9.dll");
            string d3d8 = Path.Combine(CompatRoot, @"dxvk\" + sub + @"\d3d8.dll");
            string conf = Path.Combine(CompatRoot, @"dxvk\dxvk.conf");
            if (!File.Exists(d3d9)) {
                message = Lang.T("未找到文件: ", "File not found: ") + d3d9;
                return false;
            }
            fileMap.Add(new KeyValuePair<string, string>(d3d9, "d3d9.dll"));
            if (entry.Mode == CompatMode.DxvkDx8) {
                if (!File.Exists(d3d8)) {
                    message = Lang.T("未找到文件: ", "File not found: ") + d3d8;
                    return false;
                }
                fileMap.Add(new KeyValuePair<string, string>(d3d8, "d3d8.dll"));
            }
            if (File.Exists(conf)) fileMap.Add(new KeyValuePair<string, string>(conf, "dxvk.conf"));
        }

        // Validate the new pack before touching the current installation.
        if (!Restore(entry, out message)) return false;
        var deployed = new List<string>();
        try {
            for (int i = 0; i < fileMap.Count; i++) {
                string src = fileMap[i].Key;
                string dstName = fileMap[i].Value;
                string dstPath = Path.Combine(dir, dstName);
                string bakPath = dstPath + OrigSuffix;
                if (File.Exists(bakPath)) throw new IOException(Lang.T("已有未还原的备份 ", "Existing backup: ") + bakPath);
                if (File.Exists(dstPath)) File.Move(dstPath, bakPath);
                deployed.Add(dstName);
                File.Copy(src, dstPath, false);
            }
            string ver = GetCompatPackVersion();
            var tag = new StringBuilder();
            tag.AppendLine("version=" + ver);
            tag.AppendLine("mode=" + ((int)entry.Mode).ToString(CultureInfo.InvariantCulture));
            tag.AppendLine("arch=" + ((int)entry.Arch).ToString(CultureInfo.InvariantCulture));
            for (int i = 0; i < deployed.Count; i++) {
                tag.AppendLine("file=" + deployed[i]);
            }
            WriteTag(Path.Combine(dir, TagFileName), tag.ToString());
            entry.Enabled = true;
            entry.DeployedVersion = ver;
            message = "";
            return true;
        } catch (IOException ioEx) {
            message = Lang.T("部署失败（请先关闭游戏）: ", "Deploy failed (close game first): ") + ioEx.Message;
            return false;
        } catch (UnauthorizedAccessException) {
            message = Lang.T("目录无写入权限", "No write permission for game folder");
            return false;
        } catch (Exception ex) {
            message = Lang.T("部署失败: ", "Deploy failed: ") + ex.Message;
            return false;
        } finally {
            if (!entry.Enabled && deployed.Count > 0) {
                try {
                    WriteTag(Path.Combine(dir, TagFileName), "file=" + string.Join("\r\nfile=", deployed));
                    if (!Restore(entry, out string recovery)) message += " " + recovery;
                } catch (Exception ex) {
                    message += " " + ex.Message;
                }
            }
        }
    }

    static void WriteTag(string path, string text) {
        string tmp = path + "." + Guid.NewGuid().ToString("N");
        try {
            File.WriteAllText(tmp, text, Encoding.UTF8);
            File.Move(tmp, path, true);
        } finally {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static bool Restore(GameCompatEntry entry, out string message) {
        message = "";
        if (entry == null) return false;
        string dir = entry.GameDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
            entry.Enabled = false;
            return true;
        }
        string tagPath = Path.Combine(dir, TagFileName);
        if (!File.Exists(tagPath)) {
            entry.Enabled = false;
            return true;
        }
        try {
            // Accept only files the compatibility packs can install. Keep a pending
            // list so a retry after a sharing violation cannot delete restored originals.
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in File.ReadAllLines(tagPath, Encoding.UTF8)) {
                string line = raw.Trim();
                if (!line.StartsWith("file=", StringComparison.OrdinalIgnoreCase)) continue;
                string name = line.Substring(5).Trim().ToLowerInvariant();
                if (name is not ("d3d8.dll" or "d3d9.dll" or "ddraw.dll" or "ddraw.ini" or "dxvk.conf"))
                    throw new InvalidDataException(Lang.T("无法识别文件 ", "Unknown file: ") + name);
                pending.Add(name);
            }
            foreach (string name in new List<string>(pending)) {
                string target = Path.Combine(dir, name);
                string bak = target + OrigSuffix;
                if (File.Exists(target)) File.Delete(target);
                pending.Remove(name);
                WriteTag(tagPath, pending.Count == 0 ? "" : "file=" + string.Join("\r\nfile=", pending));
                if (File.Exists(bak)) {
                    try { File.Move(bak, target); }
                    catch {
                        pending.Add(name);
                        WriteTag(tagPath, "file=" + string.Join("\r\nfile=", pending));
                        throw;
                    }
                }
            }
            File.Delete(tagPath);
            entry.Enabled = false;
            return true;
        } catch (IOException ioEx) {
            message = Lang.T("还原失败（请先关闭游戏）: ", "Restore failed (close game first): ") + ioEx.Message;
            return false;
        } catch (Exception ex) {
            message = Lang.T("还原失败: ", "Restore failed: ") + ex.Message;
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
        "shengcontrolcenter", "shengsurfacemode", "m80ppressurebridge", "m80ppenbuttons",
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
            using Process p = procs[i];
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

                string liveApi = TelemetryBackend.DetectLiveApiForPid(p.Id, "");
                bool liveOldDx = (liveApi == "DX9" || liveApi == "DX9(VK)" || liveApi == "DX8" || liveApi == "DX7");
                string liveDxName = "";
                if (liveApi == "DX8") liveDxName = "DX8";
                else if (liveApi == "DX9" || liveApi == "DX9(VK)") liveDxName = "DX9";
                else if (liveApi == "DX7") liveDxName = "DX7";
                else if (liveApi == "DX10") liveDxName = "DX10";
                else if (liveApi == "DX11") liveDxName = "DX11";
                else if (liveApi == "DX12") liveDxName = "DX12";
                else if (liveApi == "VULKAN") liveDxName = "Vulkan";
                else if (liveApi == "OGL" || liveApi == "OGL Native") liveDxName = liveApi;

                if (IsBuiltInSystemApp(exePath, liveOldDx)) continue;
                if (string.IsNullOrEmpty(title) && !liveOldDx) continue;

                seenPaths.Add(exePath);
                PeAnalysis ana = PeAnalyzer.Analyze(exePath);
                var cand = new RunningCandidate {
                    Pid = p.Id,
                    ProcessName = pname,
                    WindowTitle = title,
                    ExePath = exePath,
                    Analysis = ana,
                    LoadedOldDxLive = liveOldDx,
                    LiveApi = liveApi,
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

}
