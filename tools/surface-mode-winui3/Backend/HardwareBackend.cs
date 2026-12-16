// SPDX-License-Identifier: Apache-2.0
// Tray & CLI utility for Xiaomi Pad 6S Pro (sheng) Second-screen-only surface modes:
//   0 = Off (all finger & pen input suppressed)
//   1 = Touchpad (12.4" 1:1 Windows Precision Touchpad)
//   2 = Pen Tablet (palm-suppressed hover + 8192-level pressure + aspect-ratio aligned)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal sealed class HardwareBackend {
    const string RegPath = @"Software\Sheng\SurfaceMode";
    const string RegValue = "ExtMode";
    const string RegPenArea = "PenAreaPct";
    const string RegPenMiddle = "PenMiddleButton";
    const string RegPenLower = "PenLowerButton";
    const string RegKbdBacklight = "KeyboardBacklight";
    const string RegKbdBacklightOn = "KeyboardBacklightOn";
    const string RegSlatePolicy = "SlatePolicy";
    const string RegTouchpadSmooth = "TouchpadSmooth";
    const string RegTouchHighResp = "TouchHighResponse";
    const string RegPrimeCapKhz = "PrimeCapKhz";
    const uint IoctlPerfSetPrimeCap = 0x80002018U;
    const uint IoctlPerfGetPrimeCap = 0x8000201CU;
    const uint PrimeCapFull = 0U;          // 3.19 GHz uncapped
    const uint PrimeCapBalanced = 2726400U; // 2.73 GHz (drops 1 L3 tier 1689->1478 MHz)
    const uint PrimeCapQuiet = 2342400U;    // 2.34 GHz quiet/battery
    const string DriverSlateRegPath = @"SYSTEM\CurrentControlSet\Services\NanosicKeyboard\Parameters";
    const string PriorityControlRegPath = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    const string LegacyTabletSwitchRegPath = @"Software\ShengTabletSwitch";
    const int PolicyAuto = 0;
    const int PolicyDesktop = 1;
    const int PolicyTablet = 2;
    const int SmConvertibleSlateMode = 0x2003;
    const int SpiGetIconMetrics = 0x002D;
    const int SpiSetIconMetrics = 0x002E;
    const int LvmSetIconSpacing = 0x1035;
    const int DefaultIconTwips = -1128;
    const int PenActionDisabled = 0;
    const int PenActionBarrel = 1;
    const int PenActionEraser = 2;
    const int PenActionShortcut = 3;
    internal const string MutexName = @"Local\Sheng.M80p.SurfaceMode";
    const byte ReportIdExtMode = 0x0D;
    const byte ReportIdPenAspect = 0x0E;
    const byte ReportIdPenArea = 0x0F;
    const byte ReportIdTouchHighResp = 0x10;
    const byte ReportIdKbdBacklight = 0x1F;
    const byte ReportIdTpSmooth = 0x20;
    const ushort NanosicVendorId = 0x15D9;
    const ushort NanosicProductId = 0x00A3;
    const ushort NanosicBacklightUsagePage = 0xFF56;
    const ushort NanosicBacklightUsage = 0x01;
    const double PanelWidthMm = 263.5;
    const double PanelHeightMm = 175.7;
    const int PanelRatioQ12 = 6144; // (30480 * 4096) / 20320

    static readonly Guid HidGuid = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
    static readonly Guid LaptopSlateGuid = new Guid("317fc439-3f77-41c8-b09e-08ad63272aa3");
    internal static readonly uint WmSyncMsg = RegisterWindowMessage("ShengSurfaceModeSync");

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        // Complete the 220-byte DEVMODEW for EnumDisplaySettings and mode changes.
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType;
        public int dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDD_ATTRIBUTES {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LOGFONTW {
        public int lfHeight, lfWidth, lfEscapement, lfOrientation, lfWeight;
        public byte lfItalic, lfUnderline, lfStrikeOut, lfCharSet, lfOutPrecision, lfClipPrecision, lfQuality, lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ICONMETRICSW {
        public int cbSize;
        public int iHorzSpacing;
        public int iVertSpacing;
        public int iTitleWrap;
        public LOGFONTW lfFont;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr devInfo, IntPtr devInfoData, ref Guid guid, uint index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr devInfo, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, out uint requiredSize, IntPtr devInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfo);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sec, uint open, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);
    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SystemParametersInfo(int uiAction, int uiParam, ref ICONMETRICSW pvParam, int fWinIni);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
    [DllImport("user32.dll")]
    static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);
    [StructLayout(LayoutKind.Sequential)]
    struct POINT_API {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(POINT_API pt, uint dwFlags);
    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("shell32.dll")]
    static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int size);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] data, int size);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HIDD_ATTRIBUTES attributes);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsedData);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
    [DllImport("hid.dll", SetLastError = true)]
    static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string lpString);
    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    static void EnableCrispDpi() {
        try {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        } catch {}
        try {
            SetProcessDPIAware();
        } catch {}
    }

    static string FindCol06Path() {
        Guid g = HidGuid;
        IntPtr info = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (info == IntPtr.Zero || info == new IntPtr(-1)) return null;
        try {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(info, IntPtr.Zero, ref g, i, ref data); i++) {
                uint req = 0;
                SetupDiGetDeviceInterfaceDetail(info, ref data, IntPtr.Zero, 0, out req, IntPtr.Zero);
                if (req < 8 || req > 4096) continue;
                IntPtr buf = Marshal.AllocHGlobal((int)req);
                try {
                    // On 64-bit Windows, SP_DEVICE_INTERFACE_DETAIL_DATAW.cbSize is 8 (4-byte DWORD + 2-byte WCHAR + 2-byte pad).
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(info, ref data, buf, req, out req, IntPtr.Zero)) {
                        string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                        if (path != null && path.IndexOf("nvtk3653&col06", StringComparison.OrdinalIgnoreCase) >= 0) {
                            return path;
                        }
                    }
                } finally {
                    Marshal.FreeHGlobal(buf);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(info);
        }
        return null;
    }

    static bool IsBacklightHidCollection(string path) {
        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (h.IsInvalid) return false;
            var attrs = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(HIDD_ATTRIBUTES)) };
            if (!HidD_GetAttributes(h, ref attrs)) return false;
            if (attrs.VendorID != NanosicVendorId || attrs.ProductID != NanosicProductId) return false;
            IntPtr ppd;
            if (!HidD_GetPreparsedData(h, out ppd) || ppd == IntPtr.Zero) return false;
            try {
                HIDP_CAPS caps;
                if (HidP_GetCaps(ppd, out caps) != 0x00110000) return false; // HIDP_STATUS_SUCCESS
                return caps.UsagePage == NanosicBacklightUsagePage
                    && caps.Usage == NanosicBacklightUsage
                    && caps.FeatureReportByteLength >= 2;
            } finally {
                HidD_FreePreparsedData(ppd);
            }
        }
    }

    static string FindBacklightHidPath() {
        Guid g = HidGuid;
        IntPtr info = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (info == IntPtr.Zero || info == new IntPtr(-1)) return null;
        try {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(info, IntPtr.Zero, ref g, i, ref data); i++) {
                uint req = 0;
                SetupDiGetDeviceInterfaceDetail(info, ref data, IntPtr.Zero, 0, out req, IntPtr.Zero);
                if (req < 8 || req > 4096) continue;
                IntPtr buf = Marshal.AllocHGlobal((int)req);
                try {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(info, ref data, buf, req, out req, IntPtr.Zero)) {
                        string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                        if (path != null && IsBacklightHidCollection(path)) {
                            return path;
                        }
                    }
                } finally {
                    Marshal.FreeHGlobal(buf);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(info);
        }
        return null;
    }

    static SafeFileHandle OpenHidForFeature(string path) {
        var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!h.IsInvalid) return h;
        h.Dispose();
        return CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
    }

    static bool PushBacklightToDriver(string path, int level) {
        if (path == null) return false;
        if (level < 0) level = 0;
        if (level > 100) level = 100;
        using (var h = OpenHidForFeature(path)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdKbdBacklight, (byte)level };
            return HidD_SetFeature(h, feat, 2);
        }
    }

    static bool ReadBacklightFromDriver(string path, out int level) {
        level = -1;
        if (path == null) return false;
        using (var h = OpenHidForFeature(path)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdKbdBacklight, 0 };
            if (!HidD_GetFeature(h, feat, 2)) return false;
            level = feat[1] > 100 ? 100 : feat[1];
            return true;
        }
    }

    static int LoadSavedKbdBacklight() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegKbdBacklight);
                    if (v is int && (int)v >= 0 && (int)v <= 100) return (int)v;
                }
            }
        } catch {}
        return -1; // Unset: preserve driver's current default (40%) until user changes it
    }

    static int LoadSavedKbdBacklightOn() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegKbdBacklightOn);
                    if (v is int && (int)v >= 1 && (int)v <= 100) return (int)v;
                }
            }
        } catch {}
        return 40;
    }

    static void SaveKbdBacklight(int level) {
        if (level < 0) level = 0;
        if (level > 100) level = 100;
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) {
                    k.SetValue(RegKbdBacklight, level, RegistryValueKind.DWord);
                    if (level > 0) {
                        k.SetValue(RegKbdBacklightOn, level, RegistryValueKind.DWord);
                    }
                }
            }
        } catch {}
    }

    static string KbdBacklightLabel(int level) {
        if (level <= 0) return Lang.T("关闭 (0%)", "Off (0%)");
        return level + "%";
    }

    // ---- Nanosic WN8030 Precision Touchpad 288 Hz Smoothing (Feature 0x20, default OFF) ----
    static bool PushTouchpadSmoothToDriver(string path, bool enabled) {
        if (path == null) return false;
        using (var h = OpenHidForFeature(path)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdTpSmooth, enabled ? (byte)1 : (byte)0 };
            return HidD_SetFeature(h, feat, 2);
        }
    }

    static bool ReadTouchpadSmoothFromDriver(string path, out bool enabled) {
        enabled = false;
        if (path == null) return false;
        using (var h = OpenHidForFeature(path)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdTpSmooth, 0 };
            if (!HidD_GetFeature(h, feat, 2) || feat[1] > 1) return false;
            enabled = feat[1] == 1;
            return true;
        }
    }

    internal static bool LoadSavedTouchpadSmooth() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegTouchpadSmooth);
                    if (v is int iv) return iv == 1;
                }
            }
        } catch {}
        try {
            using (var k = Registry.LocalMachine.OpenSubKey(DriverSlateRegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegTouchpadSmooth);
                    if (v is int iv) return iv == 1;
                }
            }
        } catch {}
        return false; // Default OFF: native hardware WN8030 PTP passthrough
    }

    internal static bool SaveTouchpadSmooth(bool enabled) {
        int val = enabled ? 1 : 0;
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegTouchpadSmooth, val, RegistryValueKind.DWord);
            }
        } catch {}
        try {
            using (var k = Registry.LocalMachine.CreateSubKey(DriverSlateRegPath)) {
                if (k != null) {
                    k.SetValue(RegTouchpadSmooth, val, RegistryValueKind.DWord);
                    return true;
                }
            }
        } catch {}
        return false;
    }

    // ---- Tablet / Desktop Posture (PNP0C60 + NanosicKeyboard SlatePolicy + Icon Spacing) ----
    static int ReadConvertibleSlateMode() {
        try {
            using (var k = Registry.LocalMachine.OpenSubKey(PriorityControlRegPath)) {
                if (k != null) {
                    object v = k.GetValue("ConvertibleSlateMode");
                    if (v is int && ((int)v == 0 || (int)v == 1)) return (int)v;
                }
            }
        } catch {}
        return GetSystemMetrics(SmConvertibleSlateMode) != 0 ? 1 : 0;
    }

    static void EnsureConvertibilityEnabled() {
        try {
            using (var k = Registry.LocalMachine.OpenSubKey(PriorityControlRegPath, true)) {
                if (k != null) {
                    object v = k.GetValue("ConvertibilityEnabled");
                    if (!(v is int) || (int)v != 1) {
                        k.SetValue("ConvertibilityEnabled", 1, RegistryValueKind.DWord);
                    }
                }
            }
        } catch {}
    }

    static int LoadSavedSlatePolicy() {
        try {
            using (var k = Registry.LocalMachine.OpenSubKey(DriverSlateRegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegSlatePolicy);
                    if (v is int && (int)v >= PolicyAuto && (int)v <= PolicyTablet) return (int)v;
                }
            }
        } catch {}
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegSlatePolicy);
                    if (v is int && (int)v >= PolicyAuto && (int)v <= PolicyTablet) return (int)v;
                }
            }
        } catch {}
        return PolicyAuto;
    }

    static bool SaveSlatePolicy(int policy) {
        if (policy < PolicyAuto || policy > PolicyTablet) policy = PolicyAuto;
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegSlatePolicy, policy, RegistryValueKind.DWord);
            }
        } catch {}
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(LegacyTabletSwitchRegPath)) {
                if (k != null) k.SetValue("Policy", policy, RegistryValueKind.DWord);
            }
        } catch {}
        try {
            using (var k = Registry.LocalMachine.CreateSubKey(DriverSlateRegPath)) {
                if (k != null) {
                    k.SetValue(RegSlatePolicy, policy, RegistryValueKind.DWord);
                    return true;
                }
            }
        } catch {}
        return false;
    }

    static string SlatePolicyLabel(int policy) {
        switch (policy) {
            case PolicyDesktop: return Lang.T("锁定桌面", "Desktop");
            case PolicyTablet: return Lang.T("锁定平板", "Tablet");
            default: return Lang.T("跟随键盘", "Auto");
        }
    }

    static string SlatePolicyArgName(int policy) {
        switch (policy) {
            case PolicyDesktop: return "desktop";
            case PolicyTablet: return "tablet";
            default: return "auto";
        }
    }

    static string PostureStateLabel(int slate) {
        return slate == 0 ? Lang.T("平板模式", "Tablet") : Lang.T("桌面模式", "Desktop");
    }

    static bool SendPnp0c60Toggle() {
        Guid g = LaptopSlateGuid;
        IntPtr info = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (info == IntPtr.Zero || info == new IntPtr(-1)) return false;
        try {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
            if (!SetupDiEnumDeviceInterfaces(info, IntPtr.Zero, ref g, 0, ref data)) return false;
            uint req = 0;
            SetupDiGetDeviceInterfaceDetail(info, ref data, IntPtr.Zero, 0, out req, IntPtr.Zero);
            if (req < 8 || req > 4096) return false;
            IntPtr buf = Marshal.AllocHGlobal((int)req);
            try {
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetail(info, ref data, buf, req, out req, IntPtr.Zero)) return false;
                string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4));
                if (string.IsNullOrEmpty(path)) return false;
                using (var h = CreateFile(path, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                    if (h.IsInvalid) return false;
                    uint written;
                    return WriteFile(h, new byte[] { 0 }, 1, out written, IntPtr.Zero) && written == 1;
                }
            } finally {
                Marshal.FreeHGlobal(buf);
            }
        } finally {
            SetupDiDestroyDeviceInfoList(info);
        }
    }

    static uint QueryLiveDpi(POINT_API screenPt) {
        try {
            IntPtr hmon = MonitorFromPoint(screenPt, 1u); // MONITOR_DEFAULTTOPRIMARY
            if (hmon != IntPtr.Zero) {
                uint dx, dy;
                if (GetDpiForMonitor(hmon, 0, out dx, out dy) == 0 && dy >= 96 && dy <= 480) {
                    return dy;
                }
            }
        } catch {}
        try {
            uint d = GetDpiForSystem();
            if (d >= 96 && d <= 480) return d;
        } catch {}
        return 96u;
    }

    static int GetTargetIconPx() {
        uint dpi = QueryLiveDpi(default);
        return (int)((75L * dpi + 48L) / 96L);
    }

    static bool IsIconSpacingPolluted(out int targetPx) {
        targetPx = GetTargetIconPx();
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics")) {
                if (k != null) {
                    int rh, rv;
                    if (int.TryParse(k.GetValue("IconSpacing") as string, out rh) &&
                        int.TryParse(k.GetValue("IconVerticalSpacing") as string, out rv)) {
                        if (rh < -1250 || rv < -1250 || rh > -900 || rv > -900) return true;
                    }
                }
            }
        } catch {}
        var im = new ICONMETRICSW { cbSize = Marshal.SizeOf(typeof(ICONMETRICSW)) };
        if (SystemParametersInfo(SpiGetIconMetrics, im.cbSize, ref im, 0)) {
            if (im.iHorzSpacing > targetPx + 8 || im.iVertSpacing > targetPx + 8 ||
                im.iHorzSpacing < targetPx - 16 || im.iVertSpacing < targetPx - 16) {
                return true;
            }
        }
        return false;
    }

    internal static int ToggleTarget() => ReadConvertibleSlateMode() == 0 ? PolicyDesktop : PolicyTablet;

    internal static bool FixDesktopIconSpacing(bool force) {
        int targetPx;
        bool polluted = IsIconSpacingPolluted(out targetPx);
        if (!force && !polluted) return false;
        var im = new ICONMETRICSW { cbSize = Marshal.SizeOf(typeof(ICONMETRICSW)) };
        if (SystemParametersInfo(SpiGetIconMetrics, im.cbSize, ref im, 0)) {
            im.iHorzSpacing = targetPx;
            im.iVertSpacing = targetPx;
            SystemParametersInfo(SpiSetIconMetrics, im.cbSize, ref im, 3); // SPIF_UPDATEINIFILE | SPIF_SENDCHANGE
        }
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics", true)) {
                if (k != null) {
                    string s = DefaultIconTwips.ToString(CultureInfo.InvariantCulture);
                    k.SetValue("IconSpacing", s, RegistryValueKind.String);
                    k.SetValue("IconVerticalSpacing", s, RegistryValueKind.String);
                }
            }
        } catch {}
        UIntPtr res;
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, (UIntPtr)SpiSetIconMetrics, "WindowMetrics", 2, 800, out res);
        IntPtr defView = IntPtr.Zero;
        IntPtr progman = FindWindow("Progman", null);
        if (progman != IntPtr.Zero) defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero) {
            IntPtr worker = IntPtr.Zero;
            while ((worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero) {
                defView = FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero) break;
            }
        }
        if (defView != IntPtr.Zero) {
            IntPtr lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
            if (lv != IntPtr.Zero) {
                IntPtr lp = new IntPtr((targetPx & 0xFFFF) | ((targetPx & 0xFFFF) << 16));
                SendMessageTimeout(lv, LvmSetIconSpacing, UIntPtr.Zero, lp, 2, 500, out res);
                InvalidateRect(lv, IntPtr.Zero, true);
            }
            SendMessageTimeout(defView, 0x0111, (UIntPtr)0x7103, IntPtr.Zero, 2, 500, out res);
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    static bool ApplyPosturePolicyOnce(int policy, bool userInitiated, bool kbdPresent, ref int pendingTarget, ref long lastToggleTick) {
        SaveSlatePolicy(policy);
        int desired = -1;
        if (policy == PolicyDesktop) desired = 1;
        else if (policy == PolicyTablet) desired = 0;
        else if (userInitiated) desired = kbdPresent ? 1 : 0;
        if (desired < 0) return true;

        EnsureConvertibilityEnabled();
        long now = Environment.TickCount & 0x7FFFFFFFL;
        int cur = ReadConvertibleSlateMode();
        if (pendingTarget >= 0) {
            if (cur == pendingTarget) {
                pendingTarget = -1;
            } else if (!userInitiated && now >= lastToggleTick && (now - lastToggleTick) < 1500) {
                return true;
            } else {
                pendingTarget = -1;
            }
        }
        if (cur == desired) return true;
        if (!SendPnp0c60Toggle()) return false;
        pendingTarget = desired;
        lastToggleTick = now;
        return true;
    }

    static int LoadSavedMode() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegValue);
                    if (v is int && (int)v >= 0 && (int)v <= 2) return (int)v;
                }
            }
        } catch {}
        return 1; // Default: Touchpad (backwards-compatible)
    }

    internal static void SaveMode(int mode) {
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegValue, mode, RegistryValueKind.DWord);
            }
        } catch {}
    }

    static int LoadSavedAreaPct() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegPenArea);
                    if (v is int && (int)v >= 25 && (int)v <= 100) return (int)v;
                }
            }
        } catch {}
        return 100;
    }

    internal static void SaveAreaPct(int pct) {
        if (pct < 25) pct = 25;
        if (pct > 100) pct = 100;
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegPenArea, pct, RegistryValueKind.DWord);
            }
        } catch {}
    }

    static bool LoadSavedTouchHighResp() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegTouchHighResp);
                    if (v is int) return ((int)v) != 0;
                }
            }
        } catch {}
        return true;
    }

    internal static void SaveTouchHighResp(bool enabled) {
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegTouchHighResp, enabled ? 1 : 0, RegistryValueKind.DWord);
            }
        } catch {}
    }

    static uint LoadSavedPrimeCapKhz() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(RegPrimeCapKhz);
                    if (v is int && (int)v >= 0) return (uint)(int)v;
                }
            }
        } catch {}
        return PrimeCapFull;
    }

    static void SavePrimeCapKhz(uint capKhz) {
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(RegPrimeCapKhz, unchecked((int)capKhz), RegistryValueKind.DWord);
            }
        } catch {}
    }

    static bool PushPrimeCapToDriver(uint capKhz) {
        try {
            using (var h = CreateFile(@"\\.\SM8550Perf", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                if (h.IsInvalid) return false;
                byte[] buf = BitConverter.GetBytes(capKhz);
                int ret;
                return DeviceIoControl(h, IoctlPerfSetPrimeCap, buf, 4, null, 0, out ret, IntPtr.Zero);
            }
        } catch {
            return false;
        }
    }

    static bool ReadPrimeCapFromDriver(out uint capKhz) {
        capKhz = PrimeCapFull;
        try {
            using (var h = CreateFile(@"\\.\SM8550Perf", 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                if (h.IsInvalid) return false;
                byte[] buf = new byte[4];
                int ret;
                if (!DeviceIoControl(h, IoctlPerfGetPrimeCap, null, 0, buf, 4, out ret, IntPtr.Zero) || ret < 4) return false;
                capKhz = BitConverter.ToUInt32(buf, 0);
                return true;
            }
        } catch {
            return false;
        }
    }

    static string PrimeCapShortLabel(uint capKhz) {
        if (capKhz == 0U || capKhz >= 3000000U) return Lang.T("性能 (3.19 GHz)", "Performance (3.19 GHz)");
        if (capKhz >= 2500000U) return Lang.T("均衡 (2.73 GHz)", "Balanced (2.73 GHz)");
        return Lang.T("省电 (2.34 GHz)", "Power Saver (2.34 GHz)");
    }

    static bool PushTouchHighRespToDriver(bool enabled) {
        string path = FindCol06Path();
        if (path == null) return false;
        using (var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdTouchHighResp, (byte)(enabled ? 1 : 0), 0 };
            return HidD_SetFeature(h, feat, 3);
        }
    }

    static bool ReadTouchHighRespFromDriver(out bool wanted, out bool applied) {
        wanted = false; applied = false;
        string path = FindCol06Path();
        if (path == null) return false;
        using (var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (h.IsInvalid) return false;
            byte[] feat = new byte[] { ReportIdTouchHighResp, 0, 0 };
            if (!HidD_GetFeature(h, feat, 3)) return false;
            wanted = feat[1] != 0;
            applied = feat[2] != 0;
            return true;
        }
    }

    static int LoadPenButtonAction(string valueName, int fallback) {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    object v = k.GetValue(valueName);
                    if (v is int && (int)v >= PenActionDisabled && (int)v <= PenActionShortcut) return (int)v;
                }
            }
        } catch {}
        return fallback;
    }

    static void SavePenButtonAction(string valueName, int action) {
        try {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath)) {
                if (k != null) k.SetValue(valueName, action, RegistryValueKind.DWord);
            }
        } catch {}
    }

    internal static string PenActionLabel(int action) {
        switch (action) {
            case PenActionDisabled: return Lang.T("禁用", "Disabled");
            case PenActionBarrel: return Lang.T("右键 / 圈选", "Right-Click / Lasso");
            case PenActionEraser: return Lang.T("橡皮擦", "Eraser");
            case PenActionShortcut: return Lang.T("快捷方式", "Shortcut");
            default: return Lang.T("未知", "Unknown");
        }
    }

    static int ParsePenActionArg(string s) {
        string v = s.Trim().ToLowerInvariant();
        if (v == "0" || v == "off" || v == "none" || v == "disable" || v == "disabled") return PenActionDisabled;
        if (v == "1" || v == "barrel" || v == "right" || v == "lasso") return PenActionBarrel;
        if (v == "2" || v == "eraser" || v == "erase") return PenActionEraser;
        if (v == "3" || v == "shortcut" || v == "note" || v == "quicknote") return PenActionShortcut;
        return -1;
    }

    static void QueryPrimaryPixels(out int width, out int height) {
        var dm = CurrentDisplay();
        width = dm.dmPelsWidth > 0 ? dm.dmPelsWidth : GetSystemMetrics(0);
        height = dm.dmPelsHeight > 0 ? dm.dmPelsHeight : GetSystemMetrics(1);
    }

    static ushort EncodeRatioQ12(int width, int height) {
        if (width <= 0 || height <= 0) return 0;
        long q = ((long)width * 4096L + (height / 2)) / height;
        if (q < 512) q = 512;
        if (q > 32767) q = 32767;
        return (ushort)q;
    }

    static void ComputeActiveMm(ushort q12, out double wMm, out double hMm) {
        wMm = PanelWidthMm;
        hMm = PanelHeightMm;
        if (q12 < 512 || q12 > 32767 || q12 == PanelRatioQ12) return;
        if (q12 > PanelRatioQ12) {
            hMm = PanelWidthMm * 4096.0 / q12;
        } else {
            wMm = PanelHeightMm * q12 / 4096.0;
        }
    }

    static bool PushToDriver(int extMode, ushort ratioQ12, int areaPct, out byte activeFlags, out ushort readBackQ12) {
        activeFlags = 0;
        readBackQ12 = 0;
        string path = FindCol06Path();
        if (path == null) return false;
        using (var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (h.IsInvalid) return false;
            byte[] aspect = new byte[] { ReportIdPenAspect, (byte)(ratioQ12 & 0xFF), (byte)(ratioQ12 >> 8) };
            byte[] area = new byte[] { ReportIdPenArea, (byte)(areaPct & 0xFF), (byte)(areaPct >> 8) };
            byte[] highResp = new byte[] { ReportIdTouchHighResp, (byte)(LoadSavedTouchHighResp() ? 1 : 0), 0 };
            byte[] mode = new byte[] { ReportIdExtMode, (byte)extMode, 0 };
            if (!HidD_SetFeature(h, aspect, 3)) return false;
            HidD_SetFeature(h, area, 3); // Tolerate older driver builds without 0x0F
            HidD_SetFeature(h, highResp, 3); // Tolerate older driver builds without 0x10
            if (!HidD_SetFeature(h, mode, 3)) return false;
            byte[] qMode = new byte[] { ReportIdExtMode, 0, 0 };
            if (HidD_GetFeature(h, qMode, 3)) activeFlags = qMode[2];
            byte[] qAsp = new byte[] { ReportIdPenAspect, 0, 0 };
            if (HidD_GetFeature(h, qAsp, 3)) readBackQ12 = (ushort)(qAsp[1] | (qAsp[2] << 8));
            return true;
        }
    }

    static bool ReadFromDriver(out int extMode, out byte activeFlags, out ushort ratioQ12) {
        extMode = -1; activeFlags = 0; ratioQ12 = 0;
        string path = FindCol06Path();
        if (path == null) return false;
        using (var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
            if (h.IsInvalid) return false;
            byte[] qMode = new byte[] { ReportIdExtMode, 0, 0 };
            byte[] qAsp = new byte[] { ReportIdPenAspect, 0, 0 };
            if (!HidD_GetFeature(h, qMode, 3)) return false;
            if (!HidD_GetFeature(h, qAsp, 3)) return false;
            extMode = qMode[1];
            activeFlags = qMode[2];
            ratioQ12 = (ushort)(qAsp[1] | (qAsp[2] << 8));
            return true;
        }
    }

    static string ModeLabel(int mode) {
        switch (mode) {
            case 0: return Lang.T("关闭", "Off");
            case 1: return Lang.T("触摸板", "Touchpad");
            case 2: return Lang.T("数位板", "Pen Tablet");
            default: return Lang.T("未知", "Unknown");
        }
    }

    static string EmitModeLabel(int emit) {
        switch (emit) {
            case 0: return Lang.T("内屏直显", "Panel");
            case 1: return Lang.T("触摸板", "Touchpad");
            case 2: return Lang.T("已关闭", "Off");
            case 3: return Lang.T("数位板", "Pen Tablet");
            default: return Lang.T("未知(", "Unknown(") + emit + ")";
        }
    }

    internal static readonly int[] AreaPresets = new int[] { 100, 65, 50, 35, 28 };
    internal static readonly int[] BacklightPresets = new int[] { 0, 20, 40, 70, 100 };
    internal static readonly uint[] PerfCapPresets = new uint[] { PrimeCapFull, PrimeCapBalanced, PrimeCapQuiet };
    int lastSlateState = 1;
    int pendingSlateTarget = -1;
    long lastSlateToggleTick;
    internal static string LaunchFocusPenPairing() {
        try {
            string appDir = System.IO.Path.GetDirectoryName(Environment.ProcessPath) ?? "";
            string parentDir = string.IsNullOrEmpty(appDir) ? "" : (System.IO.Path.GetDirectoryName(appDir) ?? "");
            string[] batCands = new string[] {
                @"C:\WinSheng\tools\pen\Pair-FocusPen.bat",
                System.IO.Path.Combine(parentDir, @"pen\Pair-FocusPen.bat"),
                System.IO.Path.Combine(appDir, "Pair-FocusPen.bat")
            };
            foreach (string p in batCands) {
                if (!string.IsNullOrEmpty(p) && System.IO.File.Exists(p)) {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                        FileName = p,
                        WorkingDirectory = System.IO.Path.GetDirectoryName(p),
                        UseShellExecute = true
                    });
                    return null;
                }
            }
            string[] exeCands = new string[] {
                @"C:\WinSheng\tools\pen\FindFocusPen.exe",
                System.IO.Path.Combine(parentDir, @"pen\FindFocusPen.exe"),
                System.IO.Path.Combine(appDir, "FindFocusPen.exe")
            };
            foreach (string p in exeCands) {
                if (!string.IsNullOrEmpty(p) && System.IO.File.Exists(p)) {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
                        FileName = "cmd.exe",
                        Arguments = "/k \"\"" + p + "\" --select\"",
                        WorkingDirectory = System.IO.Path.GetDirectoryName(p),
                        UseShellExecute = true
                    });
                    return null;
                }
            }
            return Lang.T(@"未找到配对工具 (C:\WinSheng\tools\pen)", @"Pairing tool not found (C:\WinSheng\tools\pen)");
        } catch (Exception ex) {
            return Lang.T("启动配对工具失败: ", "Failed to launch pairing tool: ") + ex.Message;
        }
    }

    static int ParseModeArg(string s) {
        string v = s.Trim().ToLowerInvariant();
        if (v == "0" || v == "off" || v == "none" || v == "close") return 0;
        if (v == "1" || v == "touchpad" || v == "ptp" || v == "pad") return 1;
        if (v == "2" || v == "pen" || v == "tablet" || v == "pentablet" || v == "stylus") return 2;
        return -1;
    }

    internal static int? RunCli(string[] args) {
        EnableCrispDpi();
        if (args.Length > 0 && args[0].Equals("--perf-set", StringComparison.OrdinalIgnoreCase))
            args[0] = "--perf";
        if (args.Length >= 1 && args[0].Equals("--eq-status", StringComparison.OrdinalIgnoreCase)) {
            ShengAudioEq.EqProfile ep;
            string eerr;
            if (!ShengAudioEq.EqEngine.TryGetFromDriver(out ep, out eerr) || ep == null) {
                Console.Error.WriteLine(eerr ?? "QcomAudio EQ IOCTL unavailable");
                return 1;
            }
            double liveVol;
            bool hasVol = ShengAudioEq.EqEngine.TryGetLiveVolumeDb(out liveVol);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "EQ_OK active={0} preset={1} tweeterTrim=-{2}dB softClip={3} preGain={4:+0.00;-0.00;0.00}dB loudness={5}:{6} vbass={7}:{8} wide={9}:{10} volDb={11}",
                ep.Active ? 1 : 0, ep.PresetId, ep.TweeterTrimDb, ep.SoftLimiter ? 1 : 0,
                ShengAudioEq.EqEngine.ComputeEffectivePreGainDb(ep),
                ep.LoudnessEnabled ? 1 : 0, ep.LoudnessLevel,
                ep.VbassEnabled ? 1 : 0, ep.VbassLevel,
                ep.WideEnabled ? 1 : 0, ep.WideLevel,
                hasVol ? liveVol.ToString("0.0", CultureInfo.InvariantCulture) : "n/a"));
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--gfx-status", StringComparison.OrdinalIgnoreCase)) {
            ShengGraphicsCompat.OpenGlEngineState ogl = ShengGraphicsCompat.CompatManager.ReadOpenGlState();
            var list = ShengGraphicsCompat.CompatManager.LoadEntries();
            int en = 0;
            for (int i = 0; i < list.Count; i++) if (list[i].Enabled) en++;
            Console.WriteLine("GFX_OK ogl64={0} ogl32={1} dispatcher={2} engine={3} nativeAvail={4} dxvkPack={5} ddrawPack={6} games={7} enabled={8}",
                ogl.EffectiveOgl64, ogl.EffectiveOgl32, ogl.UsesDispatcher ? 1 : 0,
                ogl.IsNativeFreedrenoActive ? "freedreno" : "zink",
                ogl.HasNativeFreedreno64 ? 1 : 0,
                ShengGraphicsCompat.CompatManager.HasDxvkPack() ? 1 : 0,
                ShengGraphicsCompat.CompatManager.HasCncDdrawPack() ? 1 : 0,
                list.Count, en);
            return 0;
        }
        if (args.Length >= 2 && args[0].Equals("--gfx-set-ogl", StringComparison.OrdinalIgnoreCase)) {
            string mode = args[1].Trim().ToLowerInvariant();
            bool useNative = (mode == "freedreno" || mode == "native" || mode == "1");
            string err;
            if (!ShengGraphicsCompat.CompatManager.TrySetOpenGlEngine(useNative, out err)) {
                Console.Error.WriteLine(err ?? "failed");
                return 1;
            }
            Console.WriteLine("OGL_SET_OK mode={0}", useNative ? "freedreno" : "zink");
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--stretch-status", StringComparison.OrdinalIgnoreCase)) {
            bool online = TryQueryPanelStretchFill(out bool stretch);
            if (!online) stretch = LoadSavedPanelStretchFill();
            Console.WriteLine("STRETCH_OK stretch={0} online={1}", stretch ? 1 : 0, online ? 1 : 0);
            return 0;
        }
        if (args.Length >= 2 && args[0].Equals("--stretch-fill", StringComparison.OrdinalIgnoreCase)) {
            string mode = args[1].Trim().ToLowerInvariant();
            bool stretch = (mode == "1" || mode == "on" || mode == "true" || mode == "stretch");
            string err = SetPanelStretchFill(stretch);
            if (err != null) {
                Console.Error.WriteLine(err);
                return 1;
            }
            Console.WriteLine("STRETCH_SET_OK stretch={0}", stretch ? 1 : 0);
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--status", StringComparison.OrdinalIgnoreCase)) {
            int saved = LoadSavedMode();
            int drvMode; byte flags; ushort q12;
            int w, h;
            QueryPrimaryPixels(out w, out h);
            if (!ReadFromDriver(out drvMode, out flags, out q12)) {
                Console.Error.WriteLine("NovatekTouch COL06 unavailable (or older driver without 0x0D/0x0E).");
                return 1;
            }
            double wMm, hMm;
            ComputeActiveMm(q12, out wMm, out hMm);
            int areaPct = LoadSavedAreaPct();
            int mid = LoadPenButtonAction(RegPenMiddle, PenActionBarrel);
            int low = LoadPenButtonAction(RegPenLower, PenActionShortcut);
            int savedKbd = LoadSavedKbdBacklight();
            string kbdPath = FindBacklightHidPath();
            int liveKbd = -1;
            string kbdStr = (kbdPath != null && ReadBacklightFromDriver(kbdPath, out liveKbd))
                ? (liveKbd + "%")
                : "detached";
            int slate = ReadConvertibleSlateMode();
            int pol = LoadSavedSlatePolicy();
            bool hrWanted, hrApplied;
            bool hasHr = ReadTouchHighRespFromDriver(out hrWanted, out hrApplied);
            string hrStr = hasHr ? ((hrWanted ? "on" : "off") + (hrApplied == hrWanted ? "" : "(pending)")) : "unsupported";
            Console.WriteLine("savedMode={0} ({1}) driverExtMode={2} ({3}) activeEmit={4} ({5}) panelOn={6} dpSecondOnly={7} display={8}x{9} aspectQ12={10} activeMm={11:F1}x{12:F1} penAreaPct={13}% ({14:F1}x{15:F1}mm) penMiddle={16} ({17}) penLower={18} ({19}) kbdBacklight={20} (saved={21}) posture={22} slatePolicy={23} touchHighResp={24}",
                saved, ModeLabel(saved), drvMode, ModeLabel(drvMode),
                flags & 0x0F, EmitModeLabel(flags & 0x0F),
                (flags & 0x10) != 0 ? 1 : 0, (flags & 0x20) != 0 ? 1 : 0,
                w, h, q12, wMm, hMm, areaPct, wMm * areaPct / 100.0, hMm * areaPct / 100.0,
                mid, PenActionLabel(mid), low, PenActionLabel(low),
                kbdStr, savedKbd >= 0 ? (savedKbd + "%") : "default",
                slate == 0 ? "tablet" : "desktop", SlatePolicyArgName(pol), hrStr);
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--perf", StringComparison.OrdinalIgnoreCase)) {
            uint live;
            bool ok = ReadPrimeCapFromDriver(out live);
            if (args.Length == 1 || args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) {
                Console.WriteLine("primeCapKhz={0} saved={1} driver={2}", ok ? live : 0U, LoadSavedPrimeCapKhz(), ok ? "ok" : "unavailable");
                return ok ? 0 : 1;
            }
            string raw = args[1].Trim().ToLowerInvariant();
            uint target;
            if (raw == "full" || raw == "max" || raw == "0") target = PrimeCapFull;
            else if (raw == "balanced" || raw == "cool" || raw == "1") target = PrimeCapBalanced;
            else if (raw == "saver" || raw == "powersaver" || raw == "quiet" || raw == "battery" || raw == "2") target = PrimeCapQuiet;
            else {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --perf full|balanced|saver|status");
                return 2;
            }
            SavePrimeCapKhz(target);
            bool pushed = PushPrimeCapToDriver(target);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            Console.WriteLine("Perf profile set: {0} ({1} kHz, applied={2})", PrimeCapShortLabel(target), target, pushed ? 1 : 0);
            return pushed ? 0 : 3;
        }
        if (args.Length >= 1 && args[0].Equals("--touch-high", StringComparison.OrdinalIgnoreCase)) {
            bool wHr, aHr;
            bool hasHr = ReadTouchHighRespFromDriver(out wHr, out aHr);
            if (args.Length == 1 || args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) {
                Console.WriteLine("touchHighResp={0} applied={1} saved={2}",
                    hasHr ? (wHr ? "on" : "off") : "unsupported",
                    hasHr ? (aHr ? "1" : "0") : "0",
                    LoadSavedTouchHighResp() ? "on" : "off");
                return hasHr ? 0 : 1;
            }
            string raw = args[1].Trim().ToLowerInvariant();
            bool target;
            if (raw == "1" || raw == "on" || raw == "enable" || raw == "true") target = true;
            else if (raw == "0" || raw == "off" || raw == "disable" || raw == "false") target = false;
            else if (raw == "toggle") target = !(hasHr ? wHr : LoadSavedTouchHighResp());
            else {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --touch-high on|off|toggle|status");
                return 2;
            }
            SaveTouchHighResp(target);
            bool pushed = PushTouchHighRespToDriver(target);
            Thread.Sleep(150);
            ReadTouchHighRespFromDriver(out wHr, out aHr);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            if (!pushed) {
                Console.Error.WriteLine("Saved touchHighResp={0}, but NovatekTouch COL06 did not accept feature 0x10.", target ? "on" : "off");
                return 3;
            }
            Console.WriteLine("Touch high-response set: {0} (applied={1})", target ? "on" : "off", aHr ? 1 : 0);
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--fix-icons", StringComparison.OrdinalIgnoreCase)) {
            FixDesktopIconSpacing(true);
            Console.WriteLine("Desktop icon spacing repaired (-1128 / {0}px).", GetTargetIconPx());
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--posture", StringComparison.OrdinalIgnoreCase)) {
            int cur = ReadConvertibleSlateMode();
            int curPol = LoadSavedSlatePolicy();
            if (args.Length == 1 || args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) {
                Console.WriteLine("posture={0} slatePolicy={1}", cur == 0 ? "tablet" : "desktop", SlatePolicyArgName(curPol));
                return 0;
            }
            string raw = args[1].Trim().ToLowerInvariant();
            int nextPol;
            if (raw == "auto" || raw == "0") nextPol = PolicyAuto;
            else if (raw == "desktop" || raw == "1") nextPol = PolicyDesktop;
            else if (raw == "tablet" || raw == "2") nextPol = PolicyTablet;
            else if (raw == "toggle") nextPol = (cur == 0) ? PolicyDesktop : PolicyTablet;
            else {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --posture auto|desktop|tablet|toggle|status");
                return 2;
            }
            int pt = -1; long lt = 0;
            bool kbdNow = FindBacklightHidPath() != null;
            bool ok = ApplyPosturePolicyOnce(nextPol, true, kbdNow, ref pt, ref lt);
            Thread.Sleep(250);
            FixDesktopIconSpacing(false);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            int after = ReadConvertibleSlateMode();
            Console.WriteLine("Posture policy set: {0}, current={1}, toggleOk={2}", SlatePolicyArgName(nextPol), after == 0 ? "tablet" : "desktop", ok ? 1 : 0);
            return ok ? 0 : 3;
        }
        if (args.Length >= 1 && args[0].Equals("--touchpad-smooth", StringComparison.OrdinalIgnoreCase)) {
            string kbdPath = FindBacklightHidPath();
            bool live = false;
            bool hasLive = (kbdPath != null && ReadTouchpadSmoothFromDriver(kbdPath, out live));
            bool savedSmooth = LoadSavedTouchpadSmooth();
            if (args.Length == 1 || args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) {
                Console.WriteLine("touchpadSmooth={0} saved={1}",
                    hasLive ? (live ? "on" : "off") : (kbdPath == null ? "detached" : "unsupported"),
                    savedSmooth ? "on" : "off");
                return hasLive ? 0 : 1;
            }
            string raw = args[1].Trim().ToLowerInvariant();
            bool target;
            if (raw == "1" || raw == "on" || raw == "enable" || raw == "true") target = true;
            else if (raw == "0" || raw == "off" || raw == "disable" || raw == "false") target = false;
            else if (raw == "toggle") target = !(hasLive ? live : savedSmooth);
            else {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --touchpad-smooth on|off|toggle|status");
                return 2;
            }
            SaveTouchpadSmooth(target);
            bool pushed = (kbdPath != null) && PushTouchpadSmoothToDriver(kbdPath, target);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            if (kbdPath == null) {
                Console.WriteLine("Touchpad 288 Hz smoothing saved: {0} (keyboard detached; will apply on attach)", target ? "on" : "off");
                return 0;
            }
            if (!pushed) {
                Console.Error.WriteLine("Saved touchpadSmooth={0}, but NanosicKeyboard HID feature 0x20 rejected the request.", target ? "on" : "off");
                return 3;
            }
            Console.WriteLine("Touchpad 288 Hz smoothing set: {0}", target ? "on" : "off");
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--backlight", StringComparison.OrdinalIgnoreCase)) {
            string kbdPath = FindBacklightHidPath();
            int live = -1;
            bool hasLive = (kbdPath != null && ReadBacklightFromDriver(kbdPath, out live));
            if (args.Length == 1 || args[1].Equals("status", StringComparison.OrdinalIgnoreCase)) {
                int savedKbd = LoadSavedKbdBacklight();
                Console.WriteLine("kbdBacklight={0} saved={1}",
                    hasLive ? (live + "%") : "detached",
                    savedKbd >= 0 ? (savedKbd + "%") : "default");
                return hasLive ? 0 : 1;
            }
            string raw = args[1].Trim().ToLowerInvariant();
            int target = -1;
            if (raw == "off") {
                target = 0;
            } else if (raw == "on") {
                target = LoadSavedKbdBacklightOn();
            } else if (raw == "toggle") {
                int cur = hasLive ? live : LoadSavedKbdBacklight();
                target = (cur > 0) ? 0 : LoadSavedKbdBacklightOn();
            } else if ((raw.StartsWith("+") || raw.StartsWith("-")) && raw.Length >= 2) {
                int delta;
                if (!int.TryParse(raw, out delta)) {
                    Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --backlight <0..100|off|on|toggle|+N|-N|status>");
                    return 2;
                }
                int cur = hasLive ? live : LoadSavedKbdBacklight();
                if (cur < 0) cur = 40;
                target = cur + delta;
                if (target < 0) target = 0;
                if (target > 100) target = 100;
            } else {
                if (raw.EndsWith("%")) raw = raw.Substring(0, raw.Length - 1);
                if (!int.TryParse(raw, out target) || target < 0 || target > 100) {
                    Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --backlight <0..100|off|on|toggle|+N|-N|status>");
                    return 2;
                }
            }
            SaveKbdBacklight(target);
            bool pushed = (kbdPath != null) && PushBacklightToDriver(kbdPath, target);
            int rb = target;
            if (pushed) ReadBacklightFromDriver(kbdPath, out rb);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            if (kbdPath == null) {
                Console.WriteLine("Keyboard backlight saved: {0}% (keyboard detached; will apply on attach)", target);
                return 0;
            }
            if (!pushed) {
                Console.Error.WriteLine("Saved keyboard backlight={0}%, but NanosicKeyboard HID feature 0x1F rejected the request.", target);
                return 3;
            }
            Console.WriteLine("Keyboard backlight set: {0}% (readback={1}%)", target, rb);
            return 0;
        }
        if (args.Length == 2 && (args[0].Equals("--middle", StringComparison.OrdinalIgnoreCase) || args[0].Equals("--lower", StringComparison.OrdinalIgnoreCase))) {
            int act = ParsePenActionArg(args[1]);
            if (act < 0) {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --middle|--lower barrel|eraser|shortcut|off");
                return 2;
            }
            bool isMid = args[0].Equals("--middle", StringComparison.OrdinalIgnoreCase);
            SavePenButtonAction(isMid ? RegPenMiddle : RegPenLower, act);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            Console.WriteLine("{0} button set: {1} ({2})", isMid ? "Middle" : "Lower", act, PenActionLabel(act));
            return 0;
        }
        if (args.Length == 2 && args[0].Equals("--area", StringComparison.OrdinalIgnoreCase)) {
            int pct;
            if (!int.TryParse(args[1], out pct) || pct < 25 || pct > 100) {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --area <25..100>");
                return 2;
            }
            SaveAreaPct(pct);
            int m = LoadSavedMode();
            int w, h;
            QueryPrimaryPixels(out w, out h);
            ushort q12 = EncodeRatioQ12(w, h);
            byte flags; ushort rb;
            PushToDriver(m, q12, pct, out flags, out rb);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
            double wMm, hMm;
            ComputeActiveMm(q12, out wMm, out hMm);
            Console.WriteLine("Area set: {0}% ({1:F1}x{2:F1}mm)", pct, wMm * pct / 100.0, hMm * pct / 100.0);
            return 0;
        }
        if (args.Length == 2 && args[0].Equals("--mode", StringComparison.OrdinalIgnoreCase)) {
            int m = ParseModeArg(args[1]);
            if (m < 0) {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --mode off|touchpad|pen");
                return 2;
            }
            SaveMode(m);
            int pct = LoadSavedAreaPct();
            int w, h;
            QueryPrimaryPixels(out w, out h);
            ushort q12 = EncodeRatioQ12(w, h);
            byte flags; ushort rb;
            bool ok = PushToDriver(m, q12, pct, out flags, out rb);
            PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero); // HWND_BROADCAST
            if (!ok) {
                Console.Error.WriteLine("Saved mode={0} ({1}), but NovatekTouch COL06 did not accept feature 0x0D/0x0E.", m, ModeLabel(m));
                return 3;
            }
            Console.WriteLine("Mode set: {0} ({1}), display={2}x{3}, aspectQ12={4}, activeEmit={5} ({6})",
                m, ModeLabel(m), w, h, rb, flags & 0x0F, EmitModeLabel(flags & 0x0F));
            return 0;
        }

        return null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ChangeDisplaySettingsEx(string device, ref DEVMODE mode, nint hwnd, uint flags, nint param);
    [DllImport("user32.dll")]
    static extern int SetDisplayConfig(uint paths, nint pathArray, uint modes, nint modeArray, uint flags);
    [DllImport("user32.dll")]
    static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    static extern int QueryDisplayConfig(uint flags, ref uint paths, nint pathArray,
        ref uint modes, nint modeArray, out uint topology);
    [DllImport("user32.dll", EntryPoint = "QueryDisplayConfig")]
    static extern int QueryDisplayConfigNoTopo(uint flags, ref uint paths, nint pathArray,
        ref uint modes, nint modeArray, nint topology);

    static DEVMODE CurrentDisplay() {
        var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        EnumDisplaySettings(null, -1, ref dm);
        return dm;
    }

    // Only topology is consumed. Allocate native path/mode arrays at the Win64 ABI sizes.
    static unsafe int Topology() {
        const uint QDC_DATABASE_CURRENT = 4;
        for (int attempt = 0; attempt < 3; attempt++) {
            if (GetDisplayConfigBufferSizes(QDC_DATABASE_CURRENT, out uint paths, out uint modes) != 0) break;
            fixed (byte* p = new byte[checked(paths * 72)])
            fixed (byte* m = new byte[checked(modes * 64)]) {
                int result = QueryDisplayConfig(QDC_DATABASE_CURRENT, ref paths, (nint)p, ref modes, (nint)m, out uint id);
                if (result == 0) return Array.IndexOf(TopologyIds, id);
                if (result != 122) break; // ERROR_INSUFFICIENT_BUFFER on hotplug
            }
        }
        return -1;
    }

    // Detect whether at least one external display target is physically connected (even in Tablet Only mode).
    internal static unsafe bool HasExternalDisplay() {
        const uint QDC_ALL_PATHS = 1;
        const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS = 6;
        const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED = 11;
        const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED = 13;
        const uint DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL = 0x80000000u;
        for (int attempt = 0; attempt < 3; attempt++) {
            if (GetDisplayConfigBufferSizes(QDC_ALL_PATHS, out uint paths, out uint modes) != 0) break;
            if (paths == 0) return false;
            fixed (byte* p = new byte[checked(paths * 72)])
            fixed (byte* m = new byte[checked(Math.Max(modes, 1u) * 64)]) {
                int result = QueryDisplayConfigNoTopo(QDC_ALL_PATHS, ref paths, (nint)p, ref modes, (nint)m, 0);
                if (result == 122) continue; // ERROR_INSUFFICIENT_BUFFER on hotplug
                if (result != 0) break;
                var availTargets = new HashSet<(long Adapter, uint Target)>();
                for (uint i = 0; i < paths; i++) {
                    byte* entry = p + i * 72;
                    int avail = *(int*)(entry + 60); // targetInfo.targetAvailable
                    if (avail == 0) continue;
                    long adapter = *(long*)(entry + 20); // targetInfo.adapterId
                    uint target = *(uint*)(entry + 28);  // targetInfo.id
                    uint tech = *(uint*)(entry + 36);    // targetInfo.outputTechnology
                    bool isInternal = tech == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL
                        || tech == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED
                        || tech == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED
                        || tech == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS;
                    if (!isInternal) return true;
                    availTargets.Add((adapter, target));
                }
                return availTargets.Count >= 2;
            }
        }
        return false;
    }

    internal static readonly (int Width, int Height)[] Resolutions = {
        (3048, 2032), (2560, 1706), (1920, 1280), (1524, 1016), (1920, 1080)
    };
    internal static readonly int[] Rates = { 60, 120, 144 };
    static readonly uint[] TopologyIds = { 1, 2, 4, 8 }; // internal, clone, extend, external

    internal static string SetDisplay(int resolution = -1, int rate = -1, int rotation = -1, int topology = -1) {
        int result;
        if (topology >= 0) {
            if (!HasExternalDisplay()) {
                if (topology == 0) return null; // Already in Tablet Only mode
                return Lang.T("仅在插入外接显示器时可用", "Available only when an external display is connected");
            }
            const uint SDC_APPLY = 0x80;
            result = SetDisplayConfig(0, 0, 0, 0, SDC_APPLY | TopologyIds[topology]);
            if (result != 0 && !HasExternalDisplay()) {
                return Lang.T("仅在插入外接显示器时可用", "Available only when an external display is connected");
            }
        } else {
            var dm = CurrentDisplay();
            if (dm.dmPelsWidth <= 0) return Lang.T("无法读取主显示器模式", "Failed to read display mode");
            dm.dmFields = 0;
            if (resolution >= 0) {
                var (w, h) = Resolutions[resolution];
                (dm.dmPelsWidth, dm.dmPelsHeight) = dm.dmPelsWidth < dm.dmPelsHeight ? (h, w) : (w, h);
                dm.dmFields |= 0x180000; // DM_PELSWIDTH | DM_PELSHEIGHT
            }
            if (rate >= 0) {
                dm.dmDisplayFrequency = Rates[rate];
                dm.dmFields |= 0x400000;
            }
            if (rotation >= 0) {
                if (((dm.dmDisplayOrientation ^ rotation) & 1) != 0)
                    (dm.dmPelsWidth, dm.dmPelsHeight) = (dm.dmPelsHeight, dm.dmPelsWidth);
                dm.dmDisplayOrientation = rotation;
                dm.dmFields |= 0x180080;
            }
            result = ChangeDisplaySettingsEx(null, ref dm, 0, 2, 0); // CDS_TEST
            if (result == 0) result = ChangeDisplaySettingsEx(null, ref dm, 0, 1, 0); // CDS_UPDATEREGISTRY
        }
        return result == 0 ? null : Lang.T($"切换显示模式失败 ({result})", $"Failed to switch display mode ({result})");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_OPENADAPTERFROMHDC {
        public IntPtr hDc;
        public uint hAdapter;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint VidPnSourceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_CLOSEADAPTER {
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D3DKMT_ESCAPE {
        public uint hAdapter;
        public uint hDevice;
        public int Type;
        public uint Flags;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
        public uint hContext;
    }

    [DllImport("gdi32.dll")]
    static extern int D3DKMTOpenAdapterFromHdc(ref D3DKMT_OPENADAPTERFROMHDC data);

    [DllImport("gdi32.dll")]
    static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER data);

    [DllImport("gdi32.dll")]
    static extern int D3DKMTEscape(ref D3DKMT_ESCAPE data);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("user32.dll")]
    static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    const uint TopazEscMagic = 0x55504754u;
    const uint TopazNrPanelScaling = 0x1008u;
    const int TopazEscStructSize = 16 + 1024;
    const string RegAdrenoParams = @"SYSTEM\CurrentControlSet\Services\Adreno740\Parameters";
    const string RegPanelStretch = "PanelStretchFill";

    static bool TryPanelScalingEscape(uint op, bool setStretch, bool persist, out bool curStretch) {
        curStretch = false;
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return false;
        uint hAdapter = 0;
        IntPtr buf = IntPtr.Zero;
        try {
            var oa = new D3DKMT_OPENADAPTERFROMHDC { hDc = hdc };
            if (D3DKMTOpenAdapterFromHdc(ref oa) != 0 || oa.hAdapter == 0) return false;
            hAdapter = oa.hAdapter;

            buf = Marshal.AllocHGlobal(TopazEscStructSize);
            byte[] zeros = new byte[TopazEscStructSize];
            Marshal.Copy(zeros, 0, buf, TopazEscStructSize);
            Marshal.WriteInt32(buf, 0, unchecked((int)TopazEscMagic));
            Marshal.WriteInt32(buf, 4, unchecked((int)TopazNrPanelScaling));
            Marshal.WriteInt32(buf, 8, 16);
            Marshal.WriteInt32(buf, 12, -1);
            Marshal.WriteInt32(buf, 16, unchecked((int)op));
            Marshal.WriteInt32(buf, 20, setStretch ? 1 : 0);
            Marshal.WriteInt32(buf, 24, persist ? 1 : 0);
            Marshal.WriteInt32(buf, 28, 0);

            var esc = new D3DKMT_ESCAPE {
                hAdapter = hAdapter,
                hDevice = 0,
                Type = 0,
                Flags = 0,
                pPrivateDriverData = buf,
                PrivateDriverDataSize = (uint)TopazEscStructSize,
                hContext = 0
            };
            if (D3DKMTEscape(ref esc) != 0) return false;
            if (Marshal.ReadInt32(buf, 12) != 0) return false;
            curStretch = Marshal.ReadInt32(buf, 20) != 0;
            return true;
        } catch {
            return false;
        } finally {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (hAdapter != 0) {
                var ca = new D3DKMT_CLOSEADAPTER { hAdapter = hAdapter };
                try { D3DKMTCloseAdapter(ref ca); } catch { }
            }
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    internal static bool TryQueryPanelStretchFill(out bool stretch) =>
        TryPanelScalingEscape(0u, false, false, out stretch);

    internal static bool LoadSavedPanelStretchFill() {
        try {
            using (var k = Registry.LocalMachine.OpenSubKey(RegAdrenoParams, false)) {
                if (k != null) {
                    object v = k.GetValue(RegPanelStretch);
                    if (v is int iv) return iv != 0;
                }
            }
        } catch { }
        return false;
    }

    internal static string SetPanelStretchFill(bool stretch) {
        if (TryPanelScalingEscape(1u, stretch, true, out _)) {
            RedrawWindow(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x0085u);
            return null;
        }
        try {
            using (var k = Registry.LocalMachine.CreateSubKey(RegAdrenoParams)) {
                k?.SetValue(RegPanelStretch, stretch ? 1 : 0, RegistryValueKind.DWord);
            }
            return Lang.T("已保存，需更新 Adreno740 驱动生效", "Saved; update Adreno740 driver to apply live");
        } catch {
            return Lang.T("未检测到 Adreno740 驱动", "Adreno740 driver not found");
        }
    }

    internal sealed record State(int Width, int Height, int Rate, int Rotation, int TopologyIndex,
        bool HasExternalDisplay, bool StretchFill,
        int Tier, bool PerfOnline, int Mode, string Surface, int Area, bool HighResponse,
        int Middle, int Lower, int Backlight, bool Attached, bool TouchpadSmooth, int Posture, string PostureName,
        ShengGraphicsCompat.OpenGlEngineState Graphics);

    bool attached;
    long lastTpSmoothSwitchTick;

    internal void SetBacklight(int level) {
        SaveKbdBacklight(level);
        attached = false; // force reapply on this sync
    }

    internal string SetTouchpadSmooth(bool enabled) {
        SaveTouchpadSmooth(enabled);
        string path = FindBacklightHidPath();
        if (path == null) return null;
        lastTpSmoothSwitchTick = Environment.TickCount64;
        if (PushTouchpadSmoothToDriver(path, enabled)) {
            attached = false; // reapply saved backlight after child HID PDO finishes re-enumerating
            return null;
        }
        return Lang.T("已保存，需更新 NanosicKeyboard 驱动生效", "Saved; update NanosicKeyboard driver to apply live");
    }

    internal string SetPosture(int policy) {
        bool ok = ApplyPosturePolicyOnce(policy, true, attached, ref pendingSlateTarget, ref lastSlateToggleTick);
        FixDesktopIconSpacing(false);
        return ok ? null : Lang.T("无法切换系统形态", "Failed to toggle posture");
    }

    internal static void SetPen(bool middle, int action) =>
        SavePenButtonAction(middle ? RegPenMiddle : RegPenLower, action);

    internal static string SetTier(int tier) {
        uint cap = PerfCapPresets[2 - tier];
        SavePrimeCapKhz(cap);
        return PushPrimeCapToDriver(cap) ? null : Lang.T("已保存，等待 SM8550Perf 驱动", "Saved; waiting for SM8550Perf driver");
    }

    // Called serially from the hardware queue, including on display and keyboard changes.
    internal State Sync() {
        int saved = LoadSavedKbdBacklight();
        bool savedSmooth = LoadSavedTouchpadSmooth();
        string path = FindBacklightHidPath();
        bool smoothSettling = lastTpSmoothSwitchTick != 0 && (Environment.TickCount64 - lastTpSmoothSwitchTick) < 1500;
        bool triggeredSmoothSwap = false;
        if (path != null && !attached && !smoothSettling && saved >= 0) PushBacklightToDriver(path, saved);
        if (path != null && !smoothSettling &&
            ReadTouchpadSmoothFromDriver(path, out bool liveSmooth) && liveSmooth != savedSmooth) {
            lastTpSmoothSwitchTick = Environment.TickCount64;
            triggeredSmoothSwap = PushTouchpadSmoothToDriver(path, savedSmooth);
        }
        attached = path != null && !smoothSettling && !triggeredSmoothSwap;
        int brightness = path != null && ReadBacklightFromDriver(path, out int live) ? live :
            (path != null && saved < 0 ? 40 : saved);

        int policy = LoadSavedSlatePolicy();
        if (policy != PolicyAuto)
            ApplyPosturePolicyOnce(policy, false, attached, ref pendingSlateTarget, ref lastSlateToggleTick);
        int slate = ReadConvertibleSlateMode();
        if (slate != lastSlateState) {
            lastSlateState = slate;
            FixDesktopIconSpacing(false);
        }

        uint target = LoadSavedPrimeCapKhz();
        bool online = ReadPrimeCapFromDriver(out uint cap);
        if (online && target != cap && PushPrimeCapToDriver(target)) online = ReadPrimeCapFromDriver(out cap);
        if (!online) cap = target;
        int tier = cap == 0 || cap >= 3000000 ? 2 : cap >= 2500000 ? 1 : 0;

        var dm = CurrentDisplay();
        QueryPrimaryPixels(out int w, out int h);
        int mode = LoadSavedMode(), area = LoadSavedAreaPct();
        ushort ratio = EncodeRatioQ12(w, h);
        bool ok = PushToDriver(mode, ratio, area, out byte flags, out _);
        ComputeActiveMm(ratio, out double mmX, out double mmY);
        string surface = ok ? EmitModeLabel(flags & 15) : Lang.T("等待 NovatekTouch 驱动", "Waiting for NovatekTouch");
        if (ok && (flags & 0x20) != 0)
            surface += $"   {mmX * area / 100:F1} × {mmY * area / 100:F1} mm";
        bool stretch = TryQueryPanelStretchFill(out bool liveStretch) ? liveStretch : LoadSavedPanelStretchFill();
        bool hasExternal = HasExternalDisplay();
        int topo = Topology();
        if (!hasExternal && topo < 0) topo = 0;
        return new(w, h, dm.dmDisplayFrequency, dm.dmDisplayOrientation, topo, hasExternal, stretch, tier, online,
            mode, surface, area, LoadSavedTouchHighResp(),
            LoadPenButtonAction(RegPenMiddle, PenActionBarrel), LoadPenButtonAction(RegPenLower, PenActionShortcut),
            brightness, attached, savedSmooth, policy, PostureStateLabel(slate), ShengGraphicsCompat.CompatManager.ReadOpenGlState());
    }

    internal static void NotifyLegacy() => PostMessage(new IntPtr(0xffff), WmSyncMsg, 0, 0);
}
