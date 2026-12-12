// SPDX-License-Identifier: Apache-2.0
// Tray & CLI utility for Xiaomi Pad 6S Pro (sheng) Second-screen-only surface modes:
//   0 = Off (all finger & pen input suppressed)
//   1 = Touchpad (12.4" 1:1 Windows Precision Touchpad)
//   2 = Pen Tablet (palm-suppressed hover + 8192-level pressure + aspect-ratio aligned)
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

class ShengSurfaceMode : NativeWindow {
    const string RegPath = @"Software\Sheng\SurfaceMode";
    const string RegValue = "ExtMode";
    const string RegPenArea = "PenAreaPct";
    const string RegPenMiddle = "PenMiddleButton";
    const string RegPenLower = "PenLowerButton";
    const string RegKbdBacklight = "KeyboardBacklight";
    const string RegKbdBacklightOn = "KeyboardBacklightOn";
    const string RegSlatePolicy = "SlatePolicy";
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
    const string MutexName = @"Local\Sheng.M80p.SurfaceMode";
    const byte ReportIdExtMode = 0x0D;
    const byte ReportIdPenAspect = 0x0E;
    const byte ReportIdPenArea = 0x0F;
    const byte ReportIdTouchHighResp = 0x10;
    const byte ReportIdKbdBacklight = 0x1F;
    const ushort NanosicVendorId = 0x15D9;
    const ushort NanosicProductId = 0x00A3;
    const ushort NanosicBacklightUsagePage = 0xFF56;
    const ushort NanosicBacklightUsage = 0x01;
    const int WmDeviceChange = 0x0219;
    const int WmDpiChanged = 0x02E0;
    const int DbtDevNodesChanged = 0x0007;
    const int SmCxSmIcon = 49;
    const double PanelWidthMm = 263.5;
    const double PanelHeightMm = 175.7;
    const int PanelRatioQ12 = 6144; // (30480 * 4096) / 20320

    static readonly Guid HidGuid = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
    static readonly Guid LaptopSlateGuid = new Guid("317fc439-3f77-41c8-b09e-08ad63272aa3");
    static readonly uint WmSyncMsg = RegisterWindowMessage("ShengSurfaceModeSync");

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
    static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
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
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    const int SwShowNormal = 1;
    const int SwRestore = 9;
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr hIcon);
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
        if (level <= 0) return "关闭 (0%)";
        return level + "%";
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
            case PolicyDesktop: return "锁定桌面模式";
            case PolicyTablet: return "锁定平板模式";
            default: return "自动跟随键盘";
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
        return slate == 0 ? "平板模式" : "桌面模式";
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

    static uint QueryLiveDpi(Point screenPt) {
        try {
            var pt = new POINT_API { X = screenPt.X, Y = screenPt.Y };
            IntPtr hmon = MonitorFromPoint(pt, 1u); // MONITOR_DEFAULTTOPRIMARY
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
        uint dpi = QueryLiveDpi(new Point(0, 0));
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

    static bool FixDesktopIconSpacing(bool force) {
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

    static void SaveMode(int mode) {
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

    static void SaveAreaPct(int pct) {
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

    static void SaveTouchHighResp(bool enabled) {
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
        if (capKhz == 0U || capKhz >= 3000000U) return "满血性能 (3.19 GHz)";
        if (capKhz >= 2500000U) return "冷静均衡 (2.73 GHz)";
        return "静音省电 (2.34 GHz)";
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

    static string PenActionLabel(int action) {
        switch (action) {
            case PenActionDisabled: return "禁用";
            case PenActionBarrel: return "右键 / 圈选";
            case PenActionEraser: return "橡皮擦";
            case PenActionShortcut: return "Windows 笔快捷方式";
            default: return "未知";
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
        width = 0; height = 0;
        try {
            var primary = Screen.PrimaryScreen;
            if (primary != null) {
                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
                if (EnumDisplaySettings(primary.DeviceName, -1, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0) {
                    width = dm.dmPelsWidth;
                    height = dm.dmPelsHeight;
                    return;
                }
                width = primary.Bounds.Width;
                height = primary.Bounds.Height;
            }
        } catch {}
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
            case 0: return "关闭";
            case 1: return "触摸板";
            case 2: return "数位板";
            default: return "未知";
        }
    }

    static string EmitModeLabel(int emit) {
        switch (emit) {
            case 0: return "内屏直显";
            case 1: return "仅外接屏 (触摸板)";
            case 2: return "已关闭/熄屏";
            case 3: return "仅外接屏 (数位板)";
            default: return "未知(" + emit + ")";
        }
    }

    static Icon BuildTrayIcon(int mode, uint dpi) {
        Color accent = mode == 2 ? Color.FromArgb(16, 185, 129)
                     : mode == 1 ? Color.FromArgb(56, 189, 248)
                                 : Color.FromArgb(148, 163, 184);
        int sm = 0;
        try { sm = GetSystemMetricsForDpi(SmCxSmIcon, dpi); } catch {}
        if (sm < 16) sm = Math.Max(SystemInformation.SmallIconSize.Width, SystemInformation.SmallIconSize.Height);
        int sz = Math.Max(32, sm);
        float s = sz / 32.0f;
        using (var bmp = new Bitmap(sz, sz))
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.ScaleTransform(s, s);
            using (var bg = new SolidBrush(Color.FromArgb(30, 41, 59)))
            using (var border = new Pen(accent, 2.5f)) {
                g.FillRectangle(bg, 3, 6, 26, 20);
                g.DrawRectangle(border, 3, 6, 26, 20);
            }
            if (mode == 2) {
                // Stylus diagonal stroke inside tablet frame
                using (var pen = new Pen(accent, 2.8f)) {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawLine(pen, 9, 21, 22, 10);
                }
                using (var dot = new SolidBrush(Color.White)) {
                    g.FillEllipse(dot, 7, 19, 4, 4);
                }
            } else if (mode == 1) {
                // Touchpad divider line + cursor dot
                using (var pen = new Pen(accent, 2.0f)) {
                    g.DrawLine(pen, 5, 21, 27, 21);
                    g.DrawLine(pen, 16, 21, 16, 25);
                }
                using (var dot = new SolidBrush(accent)) {
                    g.FillEllipse(dot, 13, 11, 6, 6);
                }
            } else {
                // Off cross
                using (var pen = new Pen(accent, 2.4f)) {
                    g.DrawLine(pen, 11, 11, 21, 21);
                    g.DrawLine(pen, 21, 11, 11, 21);
                }
            }
            IntPtr hIcon = bmp.GetHicon();
            try {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            } finally {
                DestroyIcon(hIcon);
            }
        }
    }

    readonly NotifyIcon tray;
    readonly ContextMenuStrip menu;
    readonly ToolStripMenuItem statusItem;
    readonly ToolStripMenuItem areaItem;
    readonly ToolStripMenuItem itemOff, itemTouchpad, itemPen;
    readonly ToolStripMenuItem menuPenArea;
    static readonly int[] AreaPresets = new int[] { 100, 65, 50, 35, 28 };
    readonly ToolStripMenuItem[] areaItems = new ToolStripMenuItem[5];
    readonly ToolStripMenuItem menuPenMiddle, menuPenLower;
    readonly ToolStripMenuItem[] midItems = new ToolStripMenuItem[4];
    readonly ToolStripMenuItem[] lowItems = new ToolStripMenuItem[4];
    readonly ToolStripMenuItem menuKbdBacklight;
    static readonly int[] BacklightPresets = new int[] { 0, 20, 40, 70, 100 };
    readonly ToolStripMenuItem[] kbdItems = new ToolStripMenuItem[5];
    readonly ToolStripMenuItem menuPosture;
    readonly ToolStripMenuItem[] postureItems = new ToolStripMenuItem[3];
    readonly ToolStripMenuItem menuPerfMode;
    readonly ToolStripMenuItem[] perfItems = new ToolStripMenuItem[3];
    static readonly uint[] PerfCapPresets = new uint[] { PrimeCapFull, PrimeCapBalanced, PrimeCapQuiet };
    readonly ToolStripMenuItem itemTouchHighResp;
    readonly ToolStripMenuItem menuAudioPreset;
    readonly ToolStripMenuItem[] audioPresetItems = new ToolStripMenuItem[7];
    readonly ToolStripMenuItem itemAudioEq;
    ShengAudioEq.AudioEqForm eqForm;
    readonly ToolStripMenuItem itemGraphicsCompat;
    ShengGraphicsCompat.GraphicsCompatForm gfxForm;
    readonly ToolStripMenuItem menuFpsHud;
    readonly ToolStripMenuItem itemHudEnable;
    readonly ToolStripMenuItem itemHudDark;
    readonly ToolStripMenuItem itemHudLock;
    readonly ToolStripMenuItem itemHudResetPos;
    readonly ToolStripMenuItem itemHudApi;
    readonly ToolStripMenuItem itemHudFrameStats;
    readonly ToolStripMenuItem itemHudGpuCpu;
    readonly ToolStripMenuItem itemHudGraph;
    readonly ToolStripMenuItem itemHudSystem;
    bool keepMenuOpenOnHudToggle;
    ShengFpsHud.FpsHudConfig hudCfg;
    ShengFpsHud.FpsHudForm hudForm;
    readonly ToolStripMenuItem[] boldHeaders;
    readonly System.Windows.Forms.Timer syncTimer;
    uint lastMenuDpi;
    Font menuRegularFont;
    Font menuBoldFont;
    int currentMode;
    int currentAreaPct;
    bool lastKbdPresent;
    int lastKbdLevel = -1;
    int lastSlatePolicy = PolicyAuto;
    int lastSlateState = 1;
    int pendingSlateTarget = -1;
    long lastSlateToggleTick;
    int lastDeviceChangeTick;
    Icon currentIcon;

    static ToolStripMenuItem BuildPenButtonSubmenu(string prefix, ToolStripMenuItem[] slots, Action<int> onPick) {
        var root = new ToolStripMenuItem(prefix);
        string[] labels = new string[] {
            "禁用",
            "右键 / 套索圈选",
            "橡皮擦（按住擦除）",
            "Windows 笔快捷方式（可在系统设置中自定义）"
        };
        int[] order = new int[] { PenActionBarrel, PenActionEraser, PenActionShortcut, PenActionDisabled };
        foreach (int act in order) {
            int captured = act;
            var it = new ToolStripMenuItem(labels[act], null, (s, e) => onPick(captured));
            slots[act] = it;
            root.DropDownItems.Add(it);
        }
        return root;
    }

    static bool IsSystemDarkTheme() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) {
                if (k != null) {
                    object v = k.GetValue("SystemUsesLightTheme");
                    if (v is int) return ((int)v) == 0;
                    v = k.GetValue("AppsUseLightTheme");
                    if (v is int) return ((int)v) == 0;
                }
            }
        } catch {}
        return false;
    }

    sealed class FluentMenuRenderer : ToolStripProfessionalRenderer {
        public bool IsDark;

        public Color MenuBg { get { return IsDark ? Color.FromArgb(43, 45, 49) : Color.FromArgb(255, 255, 255); } }
        public Color MenuBorder { get { return IsDark ? Color.FromArgb(68, 72, 80) : Color.FromArgb(204, 210, 218); } }
        public Color HoverBg { get { return IsDark ? Color.FromArgb(58, 64, 74) : Color.FromArgb(232, 242, 252); } }
        public Color TextPrimary { get { return IsDark ? Color.FromArgb(241, 243, 246) : Color.FromArgb(26, 29, 34); } }
        public Color TitleText { get { return IsDark ? Color.FromArgb(255, 255, 255) : Color.FromArgb(20, 24, 30); } }
        public Color HeaderText { get { return IsDark ? Color.FromArgb(156, 166, 180) : Color.FromArgb(100, 110, 122); } }
        public Color MutedText { get { return IsDark ? Color.FromArgb(142, 152, 166) : Color.FromArgb(110, 120, 132); } }
        public Color SepColor { get { return IsDark ? Color.FromArgb(62, 66, 74) : Color.FromArgb(230, 234, 239); } }
        public Color CheckStroke { get { return IsDark ? Color.FromArgb(96, 205, 255) : Color.FromArgb(0, 103, 192); } }
        public Color ChevronNormal { get { return IsDark ? Color.FromArgb(156, 166, 180) : Color.FromArgb(108, 118, 130); } }

        public void RefreshTheme() {
            IsDark = IsSystemDarkTheme();
        }

        public FluentMenuRenderer() {
            RoundedEdges = false;
            RefreshTheme();
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {
            if (e == null || e.Graphics == null) return;
            using (var br = new SolidBrush(MenuBg)) {
                e.Graphics.FillRectangle(br, e.AffectedBounds);
            }
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) {
            // Remove the legacy grey left gutter strip so the menu has a clean unified background.
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
            if (e == null || e.Graphics == null) return;
            Rectangle r = e.AffectedBounds;
            if (r.Width <= 1 || r.Height <= 1) return;
            using (var pen = new Pen(MenuBorder, 1f)) {
                e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
            if (e == null || e.Graphics == null || e.Item == null) return;
            if (!e.Item.Enabled || !e.Item.Selected) return;
            Rectangle rect = new Rectangle(2, 0, Math.Max(1, e.Item.Width - 4), Math.Max(1, e.Item.Height));
            using (var fill = new SolidBrush(HoverBg)) {
                e.Graphics.FillRectangle(fill, rect);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
            if (e == null || e.Graphics == null || e.Item == null) return;
            int w = e.Item.Width;
            int y = e.Item.Height / 2;
            using (var pen = new Pen(SepColor, 1f)) {
                e.Graphics.DrawLine(pen, 8, y, w - 8, y);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
            if (e == null || e.Graphics == null || e.Item == null) return;
            Color c;
            if (!e.Item.Enabled) {
                if (e.Item.Tag as string == "title") {
                    c = TitleText;
                } else if (e.Item.Font != null && e.Item.Font.Bold) {
                    c = HeaderText;
                } else {
                    c = MutedText;
                }
            } else {
                c = TextPrimary;
            }
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, c, e.TextFormat);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) {
            if (e == null || e.Graphics == null) return;
            Graphics g = e.Graphics;
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try {
                Rectangle r = e.ArrowRectangle;
                float s = Math.Max(6f, Math.Min(r.Height * 0.34f, 12f));
                float cx = r.X + r.Width * 0.52f;
                float cy = r.Y + r.Height * 0.5f;
                float stroke = Math.Max(1.4f, s * 0.19f);
                Color col = (e.Item != null && e.Item.Selected && e.Item.Enabled) ? CheckStroke : ChevronNormal;
                using (var pen = new Pen(col, stroke)) {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx - s * 0.25f, cy - s * 0.48f),
                        new PointF(cx + s * 0.28f, cy),
                        new PointF(cx - s * 0.25f, cy + s * 0.48f)
                    });
                }
            } finally {
                g.SmoothingMode = prev;
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
            if (e == null || e.Graphics == null) return;
            Rectangle box = e.ImageRectangle;
            int itemH = (e.Item != null && e.Item.Height > 0) ? e.Item.Height : box.Height;
            // Clean standalone accent-blue checkmark: no circle, no box, crisp and unmistakable.
            float glyph = Math.Max(11f, Math.Min(itemH * 0.44f, Math.Max(box.Width, box.Height) * 0.56f));
            float cx = box.X + box.Width * 0.5f + 1f;
            float cy = itemH * 0.5f;

            Graphics g = e.Graphics;
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try {
                float stroke = Math.Max(1.9f, glyph * 0.155f);
                PointF p1 = new PointF(cx - glyph * 0.44f, cy + glyph * 0.04f);
                PointF p2 = new PointF(cx - glyph * 0.11f, cy + glyph * 0.36f);
                PointF p3 = new PointF(cx + glyph * 0.46f, cy - glyph * 0.33f);
                using (var pen = new Pen(CheckStroke, stroke)) {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, new PointF[] { p1, p2, p3 });
                }
            } finally {
                g.SmoothingMode = prev;
            }
        }
    }

    static readonly FluentMenuRenderer MenuRenderer = new FluentMenuRenderer();

    ShengSurfaceMode() {
        CreateHandle(new CreateParams { Caption = "ShengSurfaceModeWindow" });
        currentMode = LoadSavedMode();
        currentAreaPct = LoadSavedAreaPct();

        menu = new ContextMenuStrip();
        menu.Renderer = MenuRenderer;
        menu.BackColor = MenuRenderer.MenuBg;
        var title = new ToolStripMenuItem("小米平板 6S Pro 硬件助手") { Enabled = false, Tag = "title" };
        statusItem = new ToolStripMenuItem("正在检测驱动...") { Enabled = false };
        areaItem = new ToolStripMenuItem("有效区: --") { Enabled = false };

        var postureTitle = new ToolStripMenuItem("系统形态") { Enabled = false };
        menuPosture = new ToolStripMenuItem("平板 / 桌面: 检测中...");
        string[] postureLabels = new string[] {
            "自动跟随磁吸键盘",
            "锁定桌面模式",
            "锁定平板模式"
        };
        for (int i = 0; i < 3; i++) {
            int pol = i;
            var it = new ToolStripMenuItem(postureLabels[i], null, (s, e) => SelectSlatePolicy(pol));
            postureItems[i] = it;
            menuPosture.DropDownItems.Add(it);
        }
        menuPosture.DropDownItems.Add(new ToolStripSeparator());
        menuPosture.DropDownItems.Add(new ToolStripMenuItem("一键切换（平板 ↔ 桌面）", null, (s, e) => TogglePosture()));
        menuPosture.DropDownItems.Add(new ToolStripMenuItem("修复桌面图标间距", null, (s, e) => FixDesktopIconSpacing(true)));

        menuPerfMode = new ToolStripMenuItem("性能与温控: 检测中...");
        string[] perfLabels = new string[] {
            "满血性能 (3.19 GHz)",
            "冷静均衡 (2.73 GHz 降温)",
            "静音省电 (2.34 GHz)"
        };
        for (int i = 0; i < PerfCapPresets.Length; i++) {
            uint cap = PerfCapPresets[i];
            var it = new ToolStripMenuItem(perfLabels[i], null, (s, e) => SelectPerfCap(cap));
            perfItems[i] = it;
            menuPerfMode.DropDownItems.Add(it);
        }

        var touchTitle = new ToolStripMenuItem("触控屏") { Enabled = false };
        itemTouchHighResp = new ToolStripMenuItem("触控高响应（防休眠常驻）", null, (s, e) => ToggleTouchHighResp());

        var extTitle = new ToolStripMenuItem("外接显示器副屏模式（仅第二屏幕时生效）") { Enabled = false };
        itemOff = new ToolStripMenuItem("关闭触控与手写笔", null, (s, e) => SelectMode(0));
        itemTouchpad = new ToolStripMenuItem("触摸板模式", null, (s, e) => SelectMode(1));
        itemPen = new ToolStripMenuItem("数位板模式（防误触 + 等比映射）", null, (s, e) => SelectMode(2));
        menuPenArea = new ToolStripMenuItem("数位板有效区域");
        string[] areaLabels = new string[] {
            "100% 全幅（手写 / 绘画，约 264×148mm）",
            "65% 中等（约 171×96mm）",
            "50% 紧凑（约 132×74mm）",
            "35% 音游标准（约 92×52mm）",
            "28% 极小手腕流（约 74×42mm）"
        };
        for (int i = 0; i < AreaPresets.Length; i++) {
            int pct = AreaPresets[i];
            var it = new ToolStripMenuItem(areaLabels[i], null, (s, e) => SelectAreaPct(pct));
            areaItems[i] = it;
            menuPenArea.DropDownItems.Add(it);
        }
        var penTitle = new ToolStripMenuItem("手写笔（Xiaomi Focus Pen）") { Enabled = false };
        var itemPairPen = new ToolStripMenuItem("配对 / 连接焦点触控笔", null, (s, e) => LaunchFocusPenPairing());
        menuPenMiddle = BuildPenButtonSubmenu("中键（上侧键）", midItems, a => SelectPenButton(RegPenMiddle, a));
        menuPenLower = BuildPenButtonSubmenu("下键（近笔尖）", lowItems, a => SelectPenButton(RegPenLower, a));
        var itemPenSettings = new ToolStripMenuItem("打开 Windows 笔设置", null, (s, e) => {
            try { System.Diagnostics.Process.Start("ms-settings:pen"); } catch {}
        });
        var kbdTitle = new ToolStripMenuItem("磁吸键盘") { Enabled = false };
        menuKbdBacklight = new ToolStripMenuItem("键盘背光: 检测中...");
        string[] kbdLabels = new string[] {
            "关闭 (0%)",
            "微亮 (20%)",
            "中亮 (40%)",
            "较亮 (70%)",
            "最亮 (100%)"
        };
        for (int i = 0; i < BacklightPresets.Length; i++) {
            int lvl = BacklightPresets[i];
            var it = new ToolStripMenuItem(kbdLabels[i], null, (s, e) => SelectKbdBacklight(lvl));
            kbdItems[i] = it;
            menuKbdBacklight.DropDownItems.Add(it);
        }
        menuKbdBacklight.DropDownItems.Add(new ToolStripSeparator());
        menuKbdBacklight.DropDownItems.Add(new ToolStripMenuItem("调亮 (+10%)", null, (s, e) => AdjustKbdBacklight(10)));
        menuKbdBacklight.DropDownItems.Add(new ToolStripMenuItem("调暗 (-10%)", null, (s, e) => AdjustKbdBacklight(-10)));

        var audioTitle = new ToolStripMenuItem("外放音效（6 扬声器）") { Enabled = false };
        menuAudioPreset = new ToolStripMenuItem("音效预设: 检测中...");
        uint[] presetOrder = new uint[] { 6, 0, 1, 2, 3, 4, 5 };
        for (int idx = 0; idx < presetOrder.Length; idx++) {
            uint pid = presetOrder[idx];
            var it = new ToolStripMenuItem(ShengAudioEq.EqEngine.GetPresetNameById(pid), null, (s, e) => SelectAudioPreset(pid));
            audioPresetItems[pid] = it;
            menuAudioPreset.DropDownItems.Add(it);
        }
        itemAudioEq = new ToolStripMenuItem("打开调音台 (10 段 EQ)", null, (s, e) => OpenAudioEqWindow());

        var gfxTitle = new ToolStripMenuItem("图形与游戏加速") { Enabled = false };
        itemGraphicsCompat = new ToolStripMenuItem("打开图形与游戏加速中心", null, (s, e) => OpenGraphicsCompatWindow());

        hudCfg = ShengFpsHud.FpsHudConfig.Load();
        menuFpsHud = new ToolStripMenuItem("性能监控浮窗");
        itemHudEnable = new ToolStripMenuItem("开启性能监控浮窗", null, (s, e) => ToggleFpsHudOption(10));
        itemHudDark = new ToolStripMenuItem("深色外观", null, (s, e) => ToggleFpsHudOption(11));
        itemHudLock = new ToolStripMenuItem("锁定位置（防误触穿透）", null, (s, e) => ToggleFpsHudOption(12));
        itemHudResetPos = new ToolStripMenuItem("重置位置到左上角", null, (s, e) => ResetFpsHudPosition());
        itemHudApi = new ToolStripMenuItem("显示图形接口 (DX/Vulkan/OGL)", null, (s, e) => ToggleFpsHudOption(0));
        itemHudFrameStats = new ToolStripMenuItem("显示帧时间与最低帧", null, (s, e) => ToggleFpsHudOption(1));
        itemHudGpuCpu = new ToolStripMenuItem("显示 GPU / CPU 单帧耗时", null, (s, e) => ToggleFpsHudOption(2));
        itemHudGraph = new ToolStripMenuItem("显示帧率波动曲线", null, (s, e) => ToggleFpsHudOption(3));
        itemHudSystem = new ToolStripMenuItem("显示硬件占用与电池功耗", null, (s, e) => ToggleFpsHudOption(4));
        menuFpsHud.DropDownItems.Add(itemHudEnable);
        menuFpsHud.DropDownItems.Add(itemHudDark);
        menuFpsHud.DropDownItems.Add(itemHudLock);
        menuFpsHud.DropDownItems.Add(itemHudResetPos);
        menuFpsHud.DropDownItems.Add(new ToolStripSeparator());
        menuFpsHud.DropDownItems.Add(itemHudApi);
        menuFpsHud.DropDownItems.Add(itemHudFrameStats);
        menuFpsHud.DropDownItems.Add(itemHudGpuCpu);
        menuFpsHud.DropDownItems.Add(itemHudGraph);
        menuFpsHud.DropDownItems.Add(itemHudSystem);
        // Keep submenu and parent tray menu open while toggling multiple HUD switches in one go
        menuFpsHud.DropDown.Closing += (s, e) => {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) {
                keepMenuOpenOnHudToggle = true;
                e.Cancel = true;
            }
        };
        menu.Closing += (s, e) => {
            if (keepMenuOpenOnHudToggle && e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) {
                keepMenuOpenOnHudToggle = false;
                e.Cancel = true;
            }
        };

        var itemExit = new ToolStripMenuItem("退出", null, (s, e) => {
            if (hudForm != null && !hudForm.IsDisposed) { hudForm.Dispose(); hudForm = null; }
            Application.Exit();
        });

        boldHeaders = new ToolStripMenuItem[] { title, postureTitle, touchTitle, audioTitle, gfxTitle, extTitle, penTitle, kbdTitle };
        menu.Items.Add(title);
        menu.Items.Add(statusItem);
        menu.Items.Add(areaItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(postureTitle);
        menu.Items.Add(menuPosture);
        menu.Items.Add(menuPerfMode);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(touchTitle);
        menu.Items.Add(itemTouchHighResp);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(audioTitle);
        menu.Items.Add(menuAudioPreset);
        menu.Items.Add(itemAudioEq);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(gfxTitle);
        menu.Items.Add(itemGraphicsCompat);
        menu.Items.Add(menuFpsHud);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(extTitle);
        menu.Items.Add(itemOff);
        menu.Items.Add(itemTouchpad);
        menu.Items.Add(itemPen);
        menu.Items.Add(menuPenArea);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(penTitle);
        menu.Items.Add(itemPairPen);
        menu.Items.Add(menuPenMiddle);
        menu.Items.Add(menuPenLower);
        menu.Items.Add(itemPenSettings);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(kbdTitle);
        menu.Items.Add(menuKbdBacklight);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(itemExit);

        ApplyMenuDpi(Cursor.Position, true);
        menu.Opening += (s, e) => ApplyMenuDpi(Cursor.Position, true);

        currentIcon = BuildTrayIcon(currentMode, lastMenuDpi);
        tray = new NotifyIcon {
            Icon = currentIcon,
            Visible = true,
            ContextMenuStrip = menu,
            Text = "小米平板 6S Pro 硬件助手"
        };
        tray.MouseUp += (s, e) => {
            if (e.Button == MouseButtons.Left) {
                SyncWithDriver();
                ApplyMenuDpi(Cursor.Position, true);
                SetForegroundWindow(Handle);
                menu.Show(Cursor.Position);
            }
        };

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        syncTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        syncTimer.Tick += (s, e) => SyncWithDriver();
        syncTimer.Start();

        SyncWithDriver();
        SyncFpsHudState();
        Application.ApplicationExit += (s, e) => {
            if (hudForm != null && !hudForm.IsDisposed) { hudForm.Dispose(); hudForm = null; }
        };
    }

    static void ApplyDropDownStyle(ToolStripMenuItem parent, Font font, int imgPx, int padY, int padOuter, int sepPad) {
        if (parent == null || parent.DropDown == null) return;
        ToolStripDropDown dd = parent.DropDown;
        dd.Renderer = MenuRenderer;
        dd.BackColor = MenuRenderer.MenuBg;
        dd.Padding = new Padding(0, padOuter, 0, padOuter);
        dd.Font = font;
        dd.ImageScalingSize = new Size(imgPx, imgPx);
        foreach (ToolStripItem sub in parent.DropDownItems) {
            sub.Font = font;
            if (sub is ToolStripSeparator) {
                sub.Margin = new Padding(0, sepPad, 0, sepPad);
            } else {
                sub.Padding = new Padding(0, padY, 0, padY);
            }
        }
        dd.AutoSize = false;
        dd.AutoSize = true;
        dd.PerformLayout();
    }

    void ApplyMenuDpi(Point anchorPt, bool forceLayout) {
        MenuRenderer.RefreshTheme();
        uint dpi = QueryLiveDpi(anchorPt);
        bool dpiChanged = (dpi != lastMenuDpi || menuRegularFont == null || menuBoldFont == null);
        if (!dpiChanged && !forceLayout) return;
        int imgPx = Math.Max(16, (int)Math.Round(16.0 * dpi / 96.0));
        int padY = Math.Max(2, (int)Math.Round(2.0 * dpi / 96.0));
        int padOuter = Math.Max(4, (int)Math.Round(4.0 * dpi / 96.0));
        int sepPad = Math.Max(1, (int)Math.Round(1.5 * dpi / 96.0));
        if (dpiChanged) {
            lastMenuDpi = dpi;
            // Use GraphicsUnit.Pixel so .NET Framework 4.x WinForms never gets stuck on
            // process-startup LOGPIXELSY after switching 3K (200%) -> 1080p (125%) -> 3K (200%).
            float px = (float)Math.Round(9.0 * dpi / 72.0);
            if (px < 11f) px = 11f;
            string family = SystemFonts.MessageBoxFont.FontFamily.Name;
            Font oldReg = menuRegularFont;
            Font oldBold = menuBoldFont;
            menuRegularFont = new Font(family, px, FontStyle.Regular, GraphicsUnit.Pixel);
            menuBoldFont = new Font(family, px, FontStyle.Bold, GraphicsUnit.Pixel);
            menu.SuspendLayout();
            menu.BackColor = MenuRenderer.MenuBg;
            menu.Padding = new Padding(0, padOuter, 0, padOuter);
            menu.ImageScalingSize = new Size(imgPx, imgPx);
            menu.Font = menuRegularFont;
            foreach (ToolStripItem item in menu.Items) {
                item.Font = menuRegularFont;
                if (item is ToolStripSeparator) {
                    item.Margin = new Padding(0, sepPad, 0, sepPad);
                } else {
                    item.Padding = new Padding(0, padY, 0, padY);
                }
            }
            if (boldHeaders != null) {
                foreach (ToolStripMenuItem h in boldHeaders) {
                    if (h != null) h.Font = menuBoldFont;
                }
            }
            ApplyDropDownStyle(menuPosture, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPerfMode, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuAudioPreset, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuFpsHud, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenArea, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenMiddle, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenLower, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuKbdBacklight, menuRegularFont, imgPx, padY, padOuter, sepPad);
            menu.AutoSize = false;
            menu.AutoSize = true;
            menu.ResumeLayout(true);
            menu.PerformLayout();
            if (oldReg != null) oldReg.Dispose();
            if (oldBold != null) oldBold.Dispose();
        } else {
            menu.BackColor = MenuRenderer.MenuBg;
            ApplyDropDownStyle(menuPosture, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPerfMode, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuAudioPreset, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuFpsHud, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenArea, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenMiddle, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuPenLower, menuRegularFont, imgPx, padY, padOuter, sepPad);
            ApplyDropDownStyle(menuKbdBacklight, menuRegularFont, imgPx, padY, padOuter, sepPad);
            menu.AutoSize = false;
            menu.AutoSize = true;
            menu.PerformLayout();
        }
    }

    void OnDisplayChanged(object sender, EventArgs e) {
        IntPtr hwnd = Handle;
        if (hwnd != IntPtr.Zero) {
            PostMessage(hwnd, WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
        }
    }

    void SelectMode(int mode) {
        currentMode = mode;
        SaveMode(mode);
        SyncWithDriver();
        SyncFpsHudState();
        Application.ApplicationExit += (s, e) => {
            if (hudForm != null && !hudForm.IsDisposed) { hudForm.Dispose(); hudForm = null; }
        };
    }

    void SelectAreaPct(int pct) {
        currentAreaPct = pct;
        SaveAreaPct(pct);
        SyncWithDriver();
        SyncFpsHudState();
        Application.ApplicationExit += (s, e) => {
            if (hudForm != null && !hudForm.IsDisposed) { hudForm.Dispose(); hudForm = null; }
        };
    }

    void SelectPenButton(string regName, int action) {
        SavePenButtonAction(regName, action);
        SyncPenButtonMenu();
    }

    void SelectKbdBacklight(int level) {
        if (level < 0) level = 0;
        if (level > 100) level = 100;
        SaveKbdBacklight(level);
        SyncKeyboardBacklight(true);
        UpdateTrayTooltip();
    }

    void SelectSlatePolicy(int policy) {
        lastSlatePolicy = policy;
        ApplyPosturePolicyOnce(policy, true, lastKbdPresent, ref pendingSlateTarget, ref lastSlateToggleTick);
        FixDesktopIconSpacing(false);
        SyncPostureMenu(false);
        UpdateTrayTooltip();
    }

    void TogglePosture() {
        int cur = ReadConvertibleSlateMode();
        int nextPolicy = (cur == 0) ? PolicyDesktop : PolicyTablet;
        SelectSlatePolicy(nextPolicy);
    }

    void ToggleTouchHighResp() {
        bool next = !LoadSavedTouchHighResp();
        SaveTouchHighResp(next);
        PushTouchHighRespToDriver(next);
        itemTouchHighResp.Checked = next;
    }

    void LaunchFocusPenPairing() {
        try {
            string appDir = System.IO.Path.GetDirectoryName(Application.ExecutablePath) ?? "";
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
                    return;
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
                    return;
                }
            }
            MessageBox.Show(
                "未找到焦点触控笔配对工具（C:\\WinSheng\\tools\\pen\\FindFocusPen.exe）。\n请重新运行最新版安装包中的 Update-OnTablet.bat。",
                "小米焦点触控笔配对",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
        } catch (Exception ex) {
            MessageBox.Show("启动焦点触控笔配对工具失败: " + ex.Message, "小米焦点触控笔配对", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void SelectAudioPreset(uint presetId) {
        ShengAudioEq.EqProfile p = ShengAudioEq.EqEngine.BuildPreset(presetId);
        string err;
        ShengAudioEq.EqEngine.TrySetToDriver(p, true, out err);
        if (eqForm != null && !eqForm.IsDisposed) {
            eqForm.LoadExternalProfile(p);
        }
        SyncAudioEqMenu();
    }

    void OpenAudioEqWindow() {
        try {
            if (eqForm != null && !eqForm.IsDisposed) {
                if (eqForm.WindowState == FormWindowState.Minimized) {
                    ShowWindow(eqForm.Handle, SwRestore);
                    eqForm.WindowState = FormWindowState.Normal;
                } else {
                    ShowWindow(eqForm.Handle, SwShowNormal);
                }
                eqForm.TopMost = true;
                eqForm.TopMost = false;
                eqForm.BringToFront();
                SetForegroundWindow(eqForm.Handle);
                eqForm.Activate();
                return;
            }
            uint dpi = QueryLiveDpi(Cursor.Position);
            eqForm = new ShengAudioEq.AudioEqForm(dpi);
            eqForm.ProfileApplied += p => SyncAudioEqMenu();
            eqForm.FormClosed += (s, e) => { eqForm = null; SyncAudioEqMenu(); };
            // Scheduled task launches via Run-PenTask.vbs with wShowWindow=SW_HIDE, which can swallow
            // the process's first Form.Show(); force explicit SW_SHOWNORMAL + foreground activation.
            eqForm.Show();
            ShowWindow(eqForm.Handle, SwShowNormal);
            eqForm.TopMost = true;
            eqForm.TopMost = false;
            eqForm.BringToFront();
            SetForegroundWindow(eqForm.Handle);
            eqForm.Activate();
        } catch (Exception ex) {
            try {
                System.IO.Directory.CreateDirectory(@"C:\WinSheng\logs");
                System.IO.File.AppendAllText(@"C:\WinSheng\logs\eq_ui.log",
                    DateTime.Now.ToString("s") + " " + ex.ToString() + Environment.NewLine);
            } catch {}
            MessageBox.Show("无法打开调音台: " + ex.Message, "小米平板 6S Pro 硬件助手", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void OpenGraphicsCompatWindow() {
        try {
            if (gfxForm != null && !gfxForm.IsDisposed) {
                if (gfxForm.WindowState == FormWindowState.Minimized) {
                    ShowWindow(gfxForm.Handle, SwRestore);
                    gfxForm.WindowState = FormWindowState.Normal;
                } else {
                    ShowWindow(gfxForm.Handle, SwShowNormal);
                }
                gfxForm.TopMost = true;
                gfxForm.TopMost = false;
                gfxForm.BringToFront();
                SetForegroundWindow(gfxForm.Handle);
                gfxForm.Activate();
                return;
            }
            uint dpi = QueryLiveDpi(Cursor.Position);
            gfxForm = new ShengGraphicsCompat.GraphicsCompatForm(dpi);
            gfxForm.FormClosed += (s, e) => { gfxForm = null; };
            gfxForm.Show();
            ShowWindow(gfxForm.Handle, SwShowNormal);
            gfxForm.TopMost = true;
            gfxForm.TopMost = false;
            gfxForm.BringToFront();
            SetForegroundWindow(gfxForm.Handle);
            gfxForm.Activate();
        } catch (Exception ex) {
            try {
                System.IO.Directory.CreateDirectory(@"C:\WinSheng\logs");
                System.IO.File.AppendAllText(@"C:\WinSheng\logs\gfx_ui.log",
                    DateTime.Now.ToString("s") + " " + ex.ToString() + Environment.NewLine);
            } catch {}
            MessageBox.Show("无法打开图形与单游戏加速中心: " + ex.Message, "小米平板 6S Pro 硬件助手", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void ResetFpsHudPosition() {
        keepMenuOpenOnHudToggle = true;
        if (hudForm != null && !hudForm.IsDisposed) {
            hudForm.ResetPosition();
        } else {
            hudCfg.PosX = -1;
            hudCfg.PosY = -1;
            hudCfg.Save();
        }
    }

    void ToggleFpsHudOption(int which) {
        keepMenuOpenOnHudToggle = true;
        if (which == 10) hudCfg.Enabled = !hudCfg.Enabled;
        else if (which == 11) hudCfg.IsDark = !hudCfg.IsDark;
        else if (which == 12) hudCfg.Locked = !hudCfg.Locked;
        else if (which == 0) hudCfg.ShowApi = !hudCfg.ShowApi;
        else if (which == 1) hudCfg.ShowFrameStats = !hudCfg.ShowFrameStats;
        else if (which == 2) hudCfg.ShowGpuCpuMs = !hudCfg.ShowGpuCpuMs;
        else if (which == 3) hudCfg.ShowGraph = !hudCfg.ShowGraph;
        else if (which == 4) hudCfg.ShowSystem = !hudCfg.ShowSystem;
        hudCfg.Save();
        SyncFpsHudState();
    }

    string GetShortPerfTag() {
        uint cap = LoadSavedPrimeCapKhz();
        if (cap == 0U || cap >= 3000000U) return "满血";
        if (cap >= 2500000U) return "均衡";
        return "省电";
    }

    void SyncFpsHudState() {
        if (hudCfg == null) hudCfg = ShengFpsHud.FpsHudConfig.Load();
        menuFpsHud.Text = hudCfg.Enabled ? "性能监控浮窗 (已开启)" : "性能监控浮窗 (已关闭)";
        itemHudEnable.Checked = hudCfg.Enabled;
        itemHudDark.Checked = hudCfg.IsDark;
        itemHudLock.Checked = hudCfg.Locked;
        itemHudApi.Checked = hudCfg.ShowApi;
        itemHudFrameStats.Checked = hudCfg.ShowFrameStats;
        itemHudGpuCpu.Checked = hudCfg.ShowGpuCpuMs;
        itemHudGraph.Checked = hudCfg.ShowGraph;
        itemHudSystem.Checked = hudCfg.ShowSystem;

        if (hudCfg.Enabled) {
            if (hudForm == null || hudForm.IsDisposed) {
                uint dpi = QueryLiveDpi(new Point(20, 20));
                hudForm = new ShengFpsHud.FpsHudForm(dpi, hudCfg, GetShortPerfTag);
            } else {
                hudForm.ApplyConfig(hudCfg);
            }
            hudForm.StartOverlay();
        } else {
            if (hudForm != null && !hudForm.IsDisposed) {
                hudForm.StopOverlay();
            }
        }
    }

    void SyncAudioEqMenu() {
        ShengAudioEq.EqProfile p;
        string err;
        if (!ShengAudioEq.EqEngine.TryGetFromDriver(out p, out err) || p == null) {
            menuAudioPreset.Text = "音效预设: 需 QcomAudio v2.3.9+";
            for (int i = 0; i < audioPresetItems.Length; i++) {
                if (audioPresetItems[i] != null) audioPresetItems[i].Checked = false;
            }
            return;
        }
        string label = p.Active
            ? string.Format("{0}（高音 -{1}dB）", ShengAudioEq.EqEngine.GetPresetNameById(p.PresetId), p.TweeterTrimDb)
            : "原始直出 (Bypass)";
        menuAudioPreset.Text = "音效预设: " + label;
        for (int i = 0; i < audioPresetItems.Length; i++) {
            if (audioPresetItems[i] != null) {
                audioPresetItems[i].Checked = (p.Active ? (p.PresetId == (uint)i) : (i == 5));
            }
        }
    }

    void SyncPostureMenu(bool enforcePolicy) {
        lastSlatePolicy = LoadSavedSlatePolicy();
        if (enforcePolicy && (lastSlatePolicy == PolicyDesktop || lastSlatePolicy == PolicyTablet)) {
            ApplyPosturePolicyOnce(lastSlatePolicy, false, lastKbdPresent, ref pendingSlateTarget, ref lastSlateToggleTick);
        }
        int cur = ReadConvertibleSlateMode();
        if (cur != lastSlateState) {
            lastSlateState = cur;
            FixDesktopIconSpacing(false);
        }
        menuPosture.Text = string.Format("平板 / 桌面: {0}（{1}）", PostureStateLabel(cur), SlatePolicyLabel(lastSlatePolicy));
        for (int i = 0; i < 3; i++) {
            if (postureItems[i] != null) postureItems[i].Checked = (lastSlatePolicy == i);
        }
    }

    void AdjustKbdBacklight(int delta) {
        int baseLevel = lastKbdLevel >= 0 ? lastKbdLevel : LoadSavedKbdBacklight();
        if (baseLevel < 0) baseLevel = 40;
        int next = baseLevel + delta;
        if (next < 0) next = 0;
        if (next > 100) next = 100;
        SelectKbdBacklight(next);
    }

    void SyncKeyboardBacklight(bool forcePush) {
        int saved = LoadSavedKbdBacklight();
        string path = FindBacklightHidPath();
        if (path == null) {
            lastKbdPresent = false;
            lastKbdLevel = -1;
            menuKbdBacklight.Text = saved >= 0
                ? string.Format("键盘背光: 未连接（预设 {0}）", KbdBacklightLabel(saved))
                : "键盘背光（未连接）";
            for (int i = 0; i < BacklightPresets.Length; i++) {
                if (kbdItems[i] != null) kbdItems[i].Checked = (saved == BacklightPresets[i]);
            }
            return;
        }
        bool justAttached = !lastKbdPresent;
        if ((justAttached || forcePush) && saved >= 0) {
            PushBacklightToDriver(path, saved);
        }
        int live;
        if (!ReadBacklightFromDriver(path, out live)) {
            live = saved >= 0 ? saved : 40;
        }
        lastKbdPresent = true;
        lastKbdLevel = live;
        menuKbdBacklight.Text = "键盘背光: " + KbdBacklightLabel(live);
        for (int i = 0; i < BacklightPresets.Length; i++) {
            if (kbdItems[i] != null) kbdItems[i].Checked = (live == BacklightPresets[i]);
        }
    }

    bool lastDriverOk;
    int lastActiveEmit;

    void UpdateTrayTooltip() {
        string tip;
        if (lastDriverOk) {
            tip = lastKbdPresent
                ? string.Format("小米平板 6S Pro 助手 ({0} | 背光 {1})", ModeLabel(currentMode), KbdBacklightLabel(lastKbdLevel))
                : string.Format("小米平板 6S Pro 助手 ({0})", ModeLabel(currentMode));
        } else {
            tip = lastKbdPresent
                ? string.Format("小米平板 6S Pro 助手 (背光 {0})", KbdBacklightLabel(lastKbdLevel))
                : "小米平板 6S Pro 助手 (等待驱动)";
        }
        tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    void SyncPenButtonMenu() {
        int mid = LoadPenButtonAction(RegPenMiddle, PenActionBarrel);
        int low = LoadPenButtonAction(RegPenLower, PenActionShortcut);
        menuPenMiddle.Text = "中键（上侧键）: " + PenActionLabel(mid);
        menuPenLower.Text = "下键（近笔尖）: " + PenActionLabel(low);
        for (int i = 0; i < 4; i++) {
            if (midItems[i] != null) midItems[i].Checked = (mid == i);
            if (lowItems[i] != null) lowItems[i].Checked = (low == i);
        }
    }

    void SelectPerfCap(uint capKhz) {
        SavePrimeCapKhz(capKhz);
        PushPrimeCapToDriver(capKhz);
        SyncPerfMenu();
    }

    void SyncPerfMenu() {
        uint saved = LoadSavedPrimeCapKhz();
        uint live;
        bool ok = ReadPrimeCapFromDriver(out live);
        if (ok && live != saved) {
            PushPrimeCapToDriver(saved);
            live = saved;
        }
        uint shown = ok ? live : saved;
        menuPerfMode.Text = ok ? ("性能与温控: " + PrimeCapShortLabel(shown)) : "性能与温控: 等待 SM8550Perf v2.3.3+";
        for (int i = 0; i < PerfCapPresets.Length; i++) {
            if (perfItems[i] != null) {
                if (i == 0) perfItems[i].Checked = (shown == 0U || shown >= 3000000U);
                else if (i == 1) perfItems[i].Checked = (shown >= 2500000U && shown < 3000000U);
                else perfItems[i].Checked = (shown > 0U && shown < 2500000U);
            }
        }
    }

    void SyncWithDriver() {
        currentMode = LoadSavedMode();
        currentAreaPct = LoadSavedAreaPct();
        SyncPenButtonMenu();
        SyncKeyboardBacklight(false);
        SyncPostureMenu(true);
        SyncPerfMenu();
        SyncAudioEqMenu();
        int w, h;
        QueryPrimaryPixels(out w, out h);
        ushort q12 = EncodeRatioQ12(w, h);
        byte flags; ushort rbQ12;
        bool ok = PushToDriver(currentMode, q12, currentAreaPct, out flags, out rbQ12);

        itemOff.Checked = (currentMode == 0);
        itemTouchpad.Checked = (currentMode == 1);
        itemPen.Checked = (currentMode == 2);
        itemTouchHighResp.Checked = LoadSavedTouchHighResp();
        menuPenArea.Text = string.Format("数位板有效区域: {0}%", currentAreaPct);
        for (int i = 0; i < AreaPresets.Length; i++) {
            if (areaItems[i] != null) areaItems[i].Checked = (currentAreaPct == AreaPresets[i]);
        }

        ApplyMenuDpi(Cursor.Position, false);
        Icon nextIcon = BuildTrayIcon(currentMode, lastMenuDpi);
        tray.Icon = nextIcon;
        if (currentIcon != null) currentIcon.Dispose();
        currentIcon = nextIcon;

        double wMm, hMm;
        ComputeActiveMm(q12, out wMm, out hMm);
        wMm = wMm * currentAreaPct / 100.0;
        hMm = hMm * currentAreaPct / 100.0;

        lastDriverOk = ok;
        if (ok) {
            int activeEmit = flags & 0x0F;
            lastActiveEmit = activeEmit;
            bool dpSecond = (flags & 0x20) != 0;
            statusItem.Text = "状态: " + EmitModeLabel(activeEmit);
            if (dpSecond) {
                areaItem.Text = string.Format(CultureInfo.InvariantCulture,
                    "外接屏 {0}x{1}  数位板有效区 {2:F1}x{3:F1}mm", w, h, wMm, hMm);
            } else {
                areaItem.Text = string.Format(CultureInfo.InvariantCulture,
                    "当前屏幕 {0}x{1} (仅外接屏时按「{2}」生效)", w, h, ModeLabel(currentMode));
            }
        } else {
            statusItem.Text = "状态: 等待 NovatekTouch 驱动...";
            areaItem.Text = "未检测到 NVTK3653 COL06 接口";
        }
        UpdateTrayTooltip();
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == (int)WmSyncMsg) {
            ApplyMenuDpi(Cursor.Position, true);
            SyncWithDriver();
            return;
        }
        if (m.Msg == WmDpiChanged) {
            ApplyMenuDpi(Cursor.Position, true);
        }
        if (m.Msg == WmDeviceChange && m.WParam == (IntPtr)DbtDevNodesChanged) {
            int now = Environment.TickCount;
            if (unchecked(now - lastDeviceChangeTick) >= 400) {
                lastDeviceChangeTick = now;
                SyncKeyboardBacklight(false);
                UpdateTrayTooltip();
            }
        }
        base.WndProc(ref m);
    }

    void Cleanup() {
        if (eqForm != null && !eqForm.IsDisposed) {
            try { eqForm.Close(); } catch {}
        }
        if (gfxForm != null && !gfxForm.IsDisposed) {
            try { gfxForm.Close(); } catch {}
        }
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        syncTimer.Stop();
        syncTimer.Dispose();
        tray.Visible = false;
        tray.Dispose();
        if (currentIcon != null) currentIcon.Dispose();
        if (menuRegularFont != null) menuRegularFont.Dispose();
        if (menuBoldFont != null) menuBoldFont.Dispose();
        DestroyHandle();
    }

    static int ParseModeArg(string s) {
        string v = s.Trim().ToLowerInvariant();
        if (v == "0" || v == "off" || v == "none" || v == "close") return 0;
        if (v == "1" || v == "touchpad" || v == "ptp" || v == "pad") return 1;
        if (v == "2" || v == "pen" || v == "tablet" || v == "pentablet" || v == "stylus") return 2;
        return -1;
    }

    [STAThread]
    static int Main(string[] args) {
        EnableCrispDpi();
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
        if (args.Length >= 1 && args[0].Equals("--eq", StringComparison.OrdinalIgnoreCase)) {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            uint dpi = QueryLiveDpi(Cursor.Position);
            using (var f = new ShengAudioEq.AudioEqForm(dpi)) {
                Application.Run(f);
            }
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--gfx", StringComparison.OrdinalIgnoreCase)) {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            uint dpi = QueryLiveDpi(Cursor.Position);
            using (var f = new ShengGraphicsCompat.GraphicsCompatForm(dpi)) {
                Application.Run(f);
            }
            return 0;
        }
        if (args.Length >= 1 && args[0].Equals("--gfx-status", StringComparison.OrdinalIgnoreCase)) {
            ShengGraphicsCompat.OpenGlEngineState ogl = ShengGraphicsCompat.CompatManager.ReadOpenGlState();
            var list = ShengGraphicsCompat.CompatManager.LoadEntries();
            int en = 0;
            for (int i = 0; i < list.Count; i++) if (list[i].Enabled) en++;
            Console.WriteLine("GFX_OK ogl64={0} ogl32={1} nativeAvail={2} dxvkPack={3} ddrawPack={4} games={5} enabled={6}",
                ogl.CurrentOgl64, ogl.CurrentOgl32, ogl.HasNativeFreedreno64 ? 1 : 0,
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
            else if (raw == "quiet" || raw == "battery" || raw == "2") target = PrimeCapQuiet;
            else {
                Console.Error.WriteLine("Usage: ShengSurfaceMode.exe --perf full|balanced|quiet|status");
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

        bool created;
        using (var mutex = new Mutex(true, MutexName, out created)) {
            if (!created) {
                PostMessage(new IntPtr(0xFFFF), WmSyncMsg, IntPtr.Zero, IntPtr.Zero);
                return 0;
            }
            Application.EnableVisualStyles();
            var app = new ShengSurfaceMode();
            try {
                Application.Run();
            } finally {
                app.Cleanup();
            }
        }
        return 0;
    }
}
