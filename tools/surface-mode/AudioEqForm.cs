// AudioEqForm.cs - Pro 10-Band Parametric EQ & 6-Speaker Acoustic Control Center
// for Xiaomi Pad 6S Pro (sheng, QcomAudio v2.3.9.0+ \\.\WinShengAudioEq IOCTL).
// Compatible with .NET Framework 4.x C# 5.0 (csc.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ShengAudioEq {

public enum EqFilterType : byte {
    Bypass = 0,
    Peaking = 1,
    LowShelf = 2,
    HighShelf = 3,
    HighPass = 4,
    LowPass = 5
}

public class EqBand {
    public EqFilterType Type;
    public bool Enabled;
    public double FreqHz;
    public double GainDb;
    public double Q;

    public EqBand(EqFilterType type, bool enabled, double freqHz, double gainDb, double q) {
        Type = type;
        Enabled = enabled;
        FreqHz = freqHz;
        GainDb = gainDb;
        Q = q;
    }

    public EqBand Clone() {
        return new EqBand(Type, Enabled, FreqHz, GainDb, Q);
    }
}

public class EqProfile {
    public string Name;
    public uint PresetId;
    public bool Active;
    public int TweeterTrimDb;
    public bool AutoPreGain;
    public double ManualPreGainDb;
    public bool SoftLimiter;
    public EqBand[] Bands;

    public EqProfile() {
        Name = "PixelOS 原厂均衡";
        PresetId = 0;
        Active = true;
        TweeterTrimDb = 6;
        AutoPreGain = true;
        ManualPreGainDb = -1.25;
        SoftLimiter = true;
        Bands = new EqBand[10];
    }

    public EqProfile Clone() {
        var p = new EqProfile();
        p.Name = Name;
        p.PresetId = PresetId;
        p.Active = Active;
        p.TweeterTrimDb = TweeterTrimDb;
        p.AutoPreGain = AutoPreGain;
        p.ManualPreGainDb = ManualPreGainDb;
        p.SoftLimiter = SoftLimiter;
        for (int i = 0; i < 10; i++) {
            p.Bands[i] = Bands[i] != null ? Bands[i].Clone() : new EqBand(EqFilterType.Peaking, false, 1000, 0, 1.0);
        }
        return p;
    }
}

public class EqTheme {
    public bool IsDark;
    public Color FormBg, TopBg, PanelBg, StripBg, StatusBg;
    public Color GraphBgTop, GraphBgBot, GraphGrid, GraphZero, GraphBorder, GraphLabel;
    public Color TextPrimary, TextSecondary, TextMuted;
    public Color ControlBg, ControlBorder, ButtonBg, ButtonHover, AccentBg, AccentBorder, AccentText;
    public Color DangerBg, OkText, WarnText, RefCurve, MainCurve, BypassCurve;
    public Color BandSelBg, BandSelBorder, BandOnBg, BandOnBorder, BandOffBg, BandOffBorder, NodeText;

    public static EqTheme CreateDark() {
        return new EqTheme {
            IsDark = true,
            FormBg = Color.FromArgb(20, 24, 33),
            TopBg = Color.FromArgb(28, 34, 46),
            PanelBg = Color.FromArgb(25, 31, 42),
            StripBg = Color.FromArgb(18, 22, 30),
            StatusBg = Color.FromArgb(15, 19, 26),
            GraphBgTop = Color.FromArgb(21, 27, 38),
            GraphBgBot = Color.FromArgb(13, 17, 24),
            GraphGrid = Color.FromArgb(38, 47, 62),
            GraphZero = Color.FromArgb(84, 100, 128),
            GraphBorder = Color.FromArgb(56, 68, 90),
            GraphLabel = Color.FromArgb(152, 166, 190),
            TextPrimary = Color.FromArgb(236, 241, 249),
            TextSecondary = Color.FromArgb(180, 194, 214),
            TextMuted = Color.FromArgb(115, 128, 148),
            ControlBg = Color.FromArgb(38, 46, 62),
            ControlBorder = Color.FromArgb(72, 86, 112),
            ButtonBg = Color.FromArgb(44, 54, 72),
            ButtonHover = Color.FromArgb(58, 70, 94),
            AccentBg = Color.FromArgb(14, 116, 144),
            AccentBorder = Color.FromArgb(56, 189, 248),
            AccentText = Color.FromArgb(56, 189, 248),
            DangerBg = Color.FromArgb(153, 27, 27),
            OkText = Color.FromArgb(74, 222, 128),
            WarnText = Color.FromArgb(248, 113, 113),
            RefCurve = Color.FromArgb(251, 146, 60),
            MainCurve = Color.FromArgb(56, 189, 248),
            BypassCurve = Color.FromArgb(130, 142, 160),
            BandSelBg = Color.FromArgb(14, 116, 144),
            BandSelBorder = Color.FromArgb(56, 189, 248),
            BandOnBg = Color.FromArgb(36, 45, 62),
            BandOnBorder = Color.FromArgb(66, 80, 106),
            BandOffBg = Color.FromArgb(24, 29, 39),
            BandOffBorder = Color.FromArgb(44, 52, 68),
            NodeText = Color.FromArgb(15, 20, 28)
        };
    }

    public static EqTheme CreateLight() {
        return new EqTheme {
            IsDark = false,
            FormBg = Color.FromArgb(244, 246, 250),
            TopBg = Color.FromArgb(255, 255, 255),
            PanelBg = Color.FromArgb(249, 250, 252),
            StripBg = Color.FromArgb(236, 240, 246),
            StatusBg = Color.FromArgb(232, 236, 243),
            GraphBgTop = Color.FromArgb(255, 255, 255),
            GraphBgBot = Color.FromArgb(245, 248, 252),
            GraphGrid = Color.FromArgb(222, 228, 238),
            GraphZero = Color.FromArgb(148, 163, 184),
            GraphBorder = Color.FromArgb(196, 206, 220),
            GraphLabel = Color.FromArgb(71, 85, 105),
            TextPrimary = Color.FromArgb(20, 28, 40),
            TextSecondary = Color.FromArgb(62, 74, 92),
            TextMuted = Color.FromArgb(128, 140, 158),
            ControlBg = Color.FromArgb(242, 246, 251),
            ControlBorder = Color.FromArgb(164, 178, 198),
            ButtonBg = Color.FromArgb(236, 240, 247),
            ButtonHover = Color.FromArgb(220, 228, 240),
            AccentBg = Color.FromArgb(2, 132, 199),
            AccentBorder = Color.FromArgb(3, 105, 161),
            AccentText = Color.FromArgb(2, 110, 175),
            DangerBg = Color.FromArgb(220, 38, 38),
            OkText = Color.FromArgb(21, 128, 61),
            WarnText = Color.FromArgb(185, 28, 28),
            RefCurve = Color.FromArgb(234, 88, 12),
            MainCurve = Color.FromArgb(2, 132, 199),
            BypassCurve = Color.FromArgb(148, 163, 184),
            BandSelBg = Color.FromArgb(2, 132, 199),
            BandSelBorder = Color.FromArgb(3, 105, 161),
            BandOnBg = Color.FromArgb(255, 255, 255),
            BandOnBorder = Color.FromArgb(186, 198, 214),
            BandOffBg = Color.FromArgb(232, 236, 243),
            BandOffBorder = Color.FromArgb(208, 216, 226),
            NodeText = Color.FromArgb(255, 255, 255)
        };
    }
}

public static class EqEngine {
    public const double SampleRate = 48000.0;
    public const double QScale = 134217728.0; // 1 << 27 (Q5.27)
    public const uint Magic = 0x31514551U;    // 'QEQ1'
    public const uint Version = 1U;
    public const uint FlagPersist = 0x00000001U;
    public const uint FlagSoftClip = 0x00000002U;
    public const uint IoctlGetEq = 0x00222004U;
    public const uint IoctlSetEq = 0x00222008U;
    public const uint IoctlResetEq = 0x0022200CU;
    public const int BlobSize = 312;

    const uint GenericRead = 0x80000000U;
    const uint GenericWrite = 0x40000000U;
    const uint FileShareReadWrite = 0x00000003U;
    const uint OpenExisting = 3U;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, int nInBufferSize,
        byte[] lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    public struct BiquadD {
        public double b0, b1, b2, a1, a2; // normalized (a0 = 1)
    }

    public static BiquadD ComputeBiquad(EqBand b) {
        if (b == null || !b.Enabled || b.Type == EqFilterType.Bypass) {
            return new BiquadD { b0 = 1.0, b1 = 0.0, b2 = 0.0, a1 = 0.0, a2 = 0.0 };
        }
        double fc = Math.Max(20.0, Math.Min(20000.0, b.FreqHz));
        double q = Math.Max(0.25, Math.Min(10.0, b.Q));
        double g = Math.Max(-15.0, Math.Min(15.0, b.GainDb));
        if ((b.Type == EqFilterType.Peaking || b.Type == EqFilterType.LowShelf || b.Type == EqFilterType.HighShelf) && Math.Abs(g) < 0.01) {
            return new BiquadD { b0 = 1.0, b1 = 0.0, b2 = 0.0, a1 = 0.0, a2 = 0.0 };
        }

        double w0 = 2.0 * Math.PI * fc / SampleRate;
        double cw = Math.Cos(w0);
        double sw = Math.Sin(w0);
        double alpha = sw / (2.0 * q);
        double b0 = 1.0, b1 = 0.0, b2 = 0.0, a0 = 1.0, a1 = 0.0, a2 = 0.0;

        switch (b.Type) {
            case EqFilterType.HighPass:
                b0 = (1.0 + cw) * 0.5; b1 = -(1.0 + cw); b2 = (1.0 + cw) * 0.5;
                a0 = 1.0 + alpha; a1 = -2.0 * cw; a2 = 1.0 - alpha;
                break;
            case EqFilterType.LowPass:
                b0 = (1.0 - cw) * 0.5; b1 = 1.0 - cw; b2 = (1.0 - cw) * 0.5;
                a0 = 1.0 + alpha; a1 = -2.0 * cw; a2 = 1.0 - alpha;
                break;
            case EqFilterType.Peaking: {
                double A = Math.Pow(10.0, g / 40.0);
                b0 = 1.0 + alpha * A; b1 = -2.0 * cw; b2 = 1.0 - alpha * A;
                a0 = 1.0 + alpha / A; a1 = -2.0 * cw; a2 = 1.0 - alpha / A;
                break;
            }
            case EqFilterType.LowShelf: {
                double A = Math.Pow(10.0, g / 40.0);
                double sq = 2.0 * Math.Sqrt(A) * alpha;
                b0 = A * ((A + 1.0) - (A - 1.0) * cw + sq);
                b1 = 2.0 * A * ((A - 1.0) - (A + 1.0) * cw);
                b2 = A * ((A + 1.0) - (A - 1.0) * cw - sq);
                a0 = (A + 1.0) + (A - 1.0) * cw + sq;
                a1 = -2.0 * ((A - 1.0) + (A + 1.0) * cw);
                a2 = (A + 1.0) + (A - 1.0) * cw - sq;
                break;
            }
            case EqFilterType.HighShelf: {
                double A = Math.Pow(10.0, g / 40.0);
                double sq = 2.0 * Math.Sqrt(A) * alpha;
                b0 = A * ((A + 1.0) + (A - 1.0) * cw + sq);
                b1 = -2.0 * A * ((A - 1.0) + (A + 1.0) * cw);
                b2 = A * ((A + 1.0) + (A - 1.0) * cw - sq);
                a0 = (A + 1.0) - (A - 1.0) * cw + sq;
                a1 = 2.0 * ((A - 1.0) - (A + 1.0) * cw);
                a2 = (A + 1.0) - (A - 1.0) * cw - sq;
                break;
            }
        }
        return new BiquadD { b0 = b0 / a0, b1 = b1 / a0, b2 = b2 / a0, a1 = a1 / a0, a2 = a2 / a0 };
    }

    public static double EvalBiquadDb(BiquadD c, double freqHz) {
        double w = 2.0 * Math.PI * freqHz / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double c2w = Math.Cos(2.0 * w), s2w = Math.Sin(2.0 * w);
        double nr = c.b0 + c.b1 * cw + c.b2 * c2w;
        double ni = -(c.b1 * sw + c.b2 * s2w);
        double dr = 1.0 + c.a1 * cw + c.a2 * c2w;
        double di = -(c.a1 * sw + c.a2 * s2w);
        double mag2 = (nr * nr + ni * ni) / Math.Max(1e-24, dr * dr + di * di);
        return 10.0 * Math.Log10(Math.Max(1e-12, mag2));
    }

    public static double EvalProfileDb(EqProfile p, double freqHz, bool includePreGain) {
        if (p == null || !p.Active) return 0.0;
        double db = includePreGain ? ComputeEffectivePreGainDb(p) : 0.0;
        for (int i = 0; i < 10; i++) {
            if (p.Bands[i] != null && p.Bands[i].Enabled && p.Bands[i].Type != EqFilterType.Bypass) {
                db += EvalBiquadDb(ComputeBiquad(p.Bands[i]), freqHz);
            }
        }
        return db;
    }

    public static double ComputePeakRawDb(EqProfile p) {
        if (p == null || !p.Active) return 0.0;
        BiquadD[] cs = new BiquadD[10];
        int n = 0;
        for (int i = 0; i < 10; i++) {
            if (p.Bands[i] != null && p.Bands[i].Enabled && p.Bands[i].Type != EqFilterType.Bypass) {
                cs[n++] = ComputeBiquad(p.Bands[i]);
            }
        }
        if (n == 0) return 0.0;
        double peak = -100.0;
        const int steps = 200;
        double logMin = Math.Log10(20.0), logMax = Math.Log10(22000.0);
        for (int s = 0; s <= steps; s++) {
            double f = Math.Pow(10.0, logMin + (logMax - logMin) * s / steps);
            double db = 0.0;
            for (int k = 0; k < n; k++) db += EvalBiquadDb(cs[k], f);
            if (db > peak) peak = db;
        }
        return peak;
    }

    public static double ComputeEffectivePreGainDb(EqProfile p) {
        if (p == null || !p.Active) return 0.0;
        if (p.AutoPreGain) {
            double peak = ComputePeakRawDb(p);
            return peak > 0.0 ? -(peak + 0.15) : 0.0;
        }
        return Math.Max(-15.0, Math.Min(6.0, p.ManualPreGainDb));
    }

    public static byte[] SerializeBlob(EqProfile p, bool persist) {
        byte[] buf = new byte[BlobSize];
        using (var ms = new MemoryStream(buf))
        using (var bw = new BinaryWriter(ms)) {
            uint flags = (p.SoftLimiter ? FlagSoftClip : 0U) | (persist ? FlagPersist : 0U);
            double preDb = ComputeEffectivePreGainDb(p);
            uint preQ15 = (uint)Math.Max(0, Math.Min(65536, (int)Math.Round(Math.Pow(10.0, preDb / 20.0) * 32768.0)));
            uint trim = (uint)Math.Max(0, Math.Min(18, p.TweeterTrimDb));

            var activeCoeffs = new List<BiquadD>();
            for (int i = 0; i < 10; i++) {
                if (p.Bands[i] != null && p.Bands[i].Enabled && p.Bands[i].Type != EqFilterType.Bypass) {
                    activeCoeffs.Add(ComputeBiquad(p.Bands[i]));
                }
            }

            bw.Write(Magic);
            bw.Write(Version);
            bw.Write(flags);
            bw.Write(p.Active ? 1U : 0U);
            bw.Write(trim);
            bw.Write(preQ15);
            bw.Write((uint)activeCoeffs.Count);
            bw.Write(p.PresetId);

            for (int i = 0; i < 10; i++) {
                if (i < activeCoeffs.Count) {
                    BiquadD c = activeCoeffs[i];
                    bw.Write((int)Math.Round(c.b0 * QScale));
                    bw.Write((int)Math.Round(c.b1 * QScale));
                    bw.Write((int)Math.Round(c.b2 * QScale));
                    bw.Write((int)Math.Round(-c.a1 * QScale));
                    bw.Write((int)Math.Round(-c.a2 * QScale));
                } else {
                    bw.Write((int)QScale);
                    bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                }
            }

            for (int i = 0; i < 10; i++) {
                EqBand b = p.Bands[i] ?? new EqBand(EqFilterType.Peaking, false, 1000, 0, 1.0);
                bw.Write((byte)b.Type);
                bw.Write((byte)(b.Enabled ? 1 : 0));
                bw.Write((ushort)Math.Max(20, Math.Min(22000, (int)Math.Round(b.FreqHz))));
                bw.Write((short)Math.Max(-180, Math.Min(180, (int)Math.Round(b.GainDb * 10.0))));
                bw.Write((ushort)Math.Max(20, Math.Min(1200, (int)Math.Round(b.Q * 100.0))));
            }
        }
        return buf;
    }

    public static EqProfile DeserializeBlob(byte[] buf) {
        if (buf == null || buf.Length < BlobSize) return null;
        using (var ms = new MemoryStream(buf))
        using (var br = new BinaryReader(ms)) {
            uint magic = br.ReadUInt32();
            uint ver = br.ReadUInt32();
            if (magic != Magic || ver != Version) return null;
            uint flags = br.ReadUInt32();
            uint mode = br.ReadUInt32();
            uint trim = br.ReadUInt32();
            uint preQ15 = br.ReadUInt32();
            br.ReadUInt32();
            uint presetId = br.ReadUInt32();

            ms.Seek(32 + 200, SeekOrigin.Begin);

            var p = new EqProfile();
            p.PresetId = presetId;
            p.Active = (mode != 0U);
            p.TweeterTrimDb = (int)Math.Min(18U, trim);
            p.SoftLimiter = ((flags & FlagSoftClip) != 0U);
            double preDb = (preQ15 > 0U) ? 20.0 * Math.Log10(preQ15 / 32768.0) : -30.0;
            p.ManualPreGainDb = Math.Round(preDb, 2);
            for (int i = 0; i < 10; i++) {
                byte ft = br.ReadByte();
                byte en = br.ReadByte();
                ushort freq = br.ReadUInt16();
                short gain10 = br.ReadInt16();
                ushort q100 = br.ReadUInt16();
                if (freq < 20) freq = 1000;
                if (q100 < 25) q100 = 100;
                p.Bands[i] = new EqBand((EqFilterType)ft, en != 0, freq, gain10 / 10.0, q100 / 100.0);
            }
            double autoDb = Math.Round(ComputeEffectivePreGainDb(p), 1);
            p.AutoPreGain = Math.Abs(autoDb - Math.Round(preDb, 1)) <= 0.35;
            p.Name = GetPresetNameById(presetId);
            return p;
        }
    }

    public static bool TryGetFromDriver(out EqProfile profile, out string err) {
        profile = null;
        err = null;
        IntPtr h = CreateFile(@"\\.\WinShengAudioEq", GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0U, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) {
            err = "未检测到 QcomAudio v2.3.9.0+ 实时调音接口（code=" + Marshal.GetLastWin32Error() + "）";
            return false;
        }
        try {
            byte[] outBuf = new byte[BlobSize];
            int ret = 0;
            if (!DeviceIoControl(h, IoctlGetEq, null, 0, outBuf, outBuf.Length, out ret, IntPtr.Zero) || ret < BlobSize) {
                err = "读取驱动 EQ 配置失败（code=" + Marshal.GetLastWin32Error() + "）";
                return false;
            }
            profile = DeserializeBlob(outBuf);
            return profile != null;
        } finally {
            CloseHandle(h);
        }
    }

    public static bool TrySetToDriver(EqProfile profile, bool persist, out string err) {
        err = null;
        byte[] inBuf = SerializeBlob(profile, persist);
        IntPtr h = CreateFile(@"\\.\WinShengAudioEq", GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0U, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) {
            err = "未检测到 QcomAudio v2.3.9.0+ 实时调音接口（请先升级驱动）";
            return false;
        }
        try {
            byte[] outBuf = new byte[BlobSize];
            int ret = 0;
            if (!DeviceIoControl(h, IoctlSetEq, inBuf, inBuf.Length, outBuf, outBuf.Length, out ret, IntPtr.Zero)) {
                err = "应用 EQ 失败（code=" + Marshal.GetLastWin32Error() + "）";
                return false;
            }
            return true;
        } finally {
            CloseHandle(h);
        }
    }

    public static string GetPresetNameById(uint id) {
        switch (id) {
            case 0: return "PixelOS 原厂均衡";
            case 1: return "流行人声";
            case 2: return "音游清脆";
            case 3: return "影院低音";
            case 4: return "柔和护耳";
            case 5: return "原始直出 (Bypass)";
            default: return "自定义";
        }
    }

    public static EqProfile BuildPreset(uint id) {
        var p = new EqProfile();
        p.PresetId = id;
        p.Name = GetPresetNameById(id);
        p.Active = (id != 5U);
        p.AutoPreGain = true;
        p.SoftLimiter = true;

        switch (id) {
            case 0:
                p.TweeterTrimDb = 6;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    70,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   190,  2.0, 0.90),
                    new EqBand(EqFilterType.Peaking,   true,   520, -6.0, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  4600, -2.5, 1.40),
                    new EqBand(EqFilterType.Peaking,   true,  9000, -5.0, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  7800, -6.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  120,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 2500,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 1:
                p.TweeterTrimDb = 5;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    75,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   180,  1.5, 0.90),
                    new EqBand(EqFilterType.Peaking,   true,   520, -6.5, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  1800,  2.2, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  3200,  1.5, 1.30),
                    new EqBand(EqFilterType.Peaking,   true,  5200, -3.0, 1.50),
                    new EqBand(EqFilterType.Peaking,   true,  9000, -5.5, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  8000, -5.5, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  120,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 2:
                p.TweeterTrimDb = 4;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    80,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   150,  2.5, 1.00),
                    new EqBand(EqFilterType.Peaking,   true,   520, -6.0, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  2600,  1.8, 1.20),
                    new EqBand(EqFilterType.Peaking,   true,  5500, -2.0, 1.50),
                    new EqBand(EqFilterType.Peaking,   true,  9000, -4.5, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  9500, -4.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 4000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 3:
                p.TweeterTrimDb = 7;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    55,  0.0, 0.71),
                    new EqBand(EqFilterType.LowShelf,  true,   160,  4.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   true,   500, -6.5, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  2000,  1.5, 1.00),
                    new EqBand(EqFilterType.Peaking,   true,  4800, -3.0, 1.40),
                    new EqBand(EqFilterType.Peaking,   true,  9000, -5.5, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  7500, -6.5, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  100,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 4:
                p.TweeterTrimDb = 8;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    70,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   200,  2.0, 0.90),
                    new EqBand(EqFilterType.Peaking,   true,   520, -6.0, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  3500, -2.5, 1.20),
                    new EqBand(EqFilterType.Peaking,   true,  6500, -4.0, 1.30),
                    new EqBand(EqFilterType.Peaking,   true,  9000, -6.0, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  7000, -7.5, 0.70),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 2200,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            default:
                p = BuildPreset(0);
                p.PresetId = 5;
                p.Name = GetPresetNameById(5);
                p.Active = false;
                p.TweeterTrimDb = 0;
                break;
        }
        return p;
    }

    public static EqProfile ImportEqualizerApo(string text, string name) {
        var p = BuildPreset(0);
        p.PresetId = 255;
        p.Name = string.IsNullOrEmpty(name) ? "导入配置" : name;
        p.Active = true;
        for (int i = 0; i < 10; i++) {
            p.Bands[i] = new EqBand(EqFilterType.Peaking, false, 1000, 0, 1.0);
        }
        int slot = 0;
        string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var rxPre = new Regex(@"^\s*Preamp:\s*([+-]?\d+(?:\.\d+)?)\s*dB", RegexOptions.IgnoreCase);
        var rxFlt = new Regex(@"^\s*Filter\s+\d+:\s*(ON|OFF)\s+(PK|PEQ|LS|LSC|HS|HSC|HP|HPQ|LP|LPQ)\s+Fc\s+(\d+(?:\.\d+)?)\s*Hz(?:\s+Gain\s+([+-]?\d+(?:\.\d+)?)\s*dB)?(?:\s+Q\s+(\d+(?:\.\d+)?))?", RegexOptions.IgnoreCase);
        foreach (string line in lines) {
            Match mp = rxPre.Match(line);
            if (mp.Success) {
                double v;
                if (double.TryParse(mp.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) {
                    p.AutoPreGain = false;
                    p.ManualPreGainDb = Math.Max(-15.0, Math.Min(6.0, v));
                }
                continue;
            }
            Match mf = rxFlt.Match(line);
            if (mf.Success && slot < 10) {
                bool on = mf.Groups[1].Value.Equals("ON", StringComparison.OrdinalIgnoreCase);
                string t = mf.Groups[2].Value.ToUpperInvariant();
                EqFilterType ft = EqFilterType.Peaking;
                if (t == "LS" || t == "LSC") ft = EqFilterType.LowShelf;
                else if (t == "HS" || t == "HSC") ft = EqFilterType.HighShelf;
                else if (t == "HP" || t == "HPQ") ft = EqFilterType.HighPass;
                else if (t == "LP" || t == "LPQ") ft = EqFilterType.LowPass;
                double fc = 1000.0, g = 0.0, q = 0.71;
                double.TryParse(mf.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fc);
                if (mf.Groups[4].Success) double.TryParse(mf.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out g);
                if (mf.Groups[5].Success) double.TryParse(mf.Groups[5].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out q);
                p.Bands[slot++] = new EqBand(ft, on, Math.Max(20.0, Math.Min(20000.0, fc)), Math.Max(-15.0, Math.Min(15.0, g)), Math.Max(0.25, Math.Min(8.0, q)));
            }
        }
        return p;
    }

    public static string ExportEqualizerApo(EqProfile p) {
        var sb = new StringBuilder();
        sb.AppendLine("# Xiaomi Pad 6S Pro (sheng) QcomAudio Pro EQ Export");
        sb.AppendLine("# TweeterTrimDb: " + p.TweeterTrimDb.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Preamp: {0:0.00} dB", ComputeEffectivePreGainDb(p)));
        for (int i = 0; i < 10; i++) {
            EqBand b = p.Bands[i];
            string tok = "PK";
            if (b.Type == EqFilterType.LowShelf) tok = "LSC";
            else if (b.Type == EqFilterType.HighShelf) tok = "HSC";
            else if (b.Type == EqFilterType.HighPass) tok = "HPQ";
            else if (b.Type == EqFilterType.LowPass) tok = "LPQ";
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "Filter {0}: {1} {2} Fc {3:0} Hz Gain {4:0.0} dB Q {5:0.00}",
                i + 1, b.Enabled ? "ON" : "OFF", tok, b.FreqHz, b.GainDb, b.Q));
        }
        return sb.ToString();
    }

    static string GetUserDir() {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSheng");
        try { Directory.CreateDirectory(dir); } catch {}
        return dir;
    }

    public static bool LoadDarkThemePreference() {
        try {
            string p = Path.Combine(GetUserDir(), "audio_eq_theme.txt");
            if (File.Exists(p)) {
                string s = File.ReadAllText(p, Encoding.UTF8).Trim().ToLowerInvariant();
                if (s == "light") return false;
                if (s == "dark") return true;
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false)) {
                if (k != null) {
                    object v = k.GetValue("AppsUseLightTheme");
                    if (v is int) return ((int)v == 0);
                }
            }
        } catch {}
        return true;
    }

    public static void SaveDarkThemePreference(bool isDark) {
        try {
            File.WriteAllText(Path.Combine(GetUserDir(), "audio_eq_theme.txt"), isDark ? "dark" : "light", Encoding.UTF8);
        } catch {}
    }

    public static List<EqProfile> LoadCustomPresets() {
        var list = new List<EqProfile>();
        string path = Path.Combine(GetUserDir(), "audio_eq_presets.ini");
        if (!File.Exists(path)) return list;
        try {
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            foreach (string raw in lines) {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] parts = line.Split('|');
                if (parts.Length < 16) continue;
                var p = new EqProfile();
                p.PresetId = 255;
                p.Name = parts[0];
                p.Active = (parts[1] == "1");
                int.TryParse(parts[2], out p.TweeterTrimDb);
                p.AutoPreGain = (parts[3] == "1");
                double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out p.ManualPreGainDb);
                p.SoftLimiter = (parts[5] == "1");
                for (int i = 0; i < 10; i++) {
                    string[] bp = parts[6 + i].Split(',');
                    if (bp.Length < 5) {
                        p.Bands[i] = new EqBand(EqFilterType.Peaking, false, 1000, 0, 1.0);
                    } else {
                        int ft = 1; int.TryParse(bp[0], out ft);
                        bool en = (bp[1] == "1");
                        double fc = 1000, g = 0, q = 1;
                        double.TryParse(bp[2], NumberStyles.Float, CultureInfo.InvariantCulture, out fc);
                        double.TryParse(bp[3], NumberStyles.Float, CultureInfo.InvariantCulture, out g);
                        double.TryParse(bp[4], NumberStyles.Float, CultureInfo.InvariantCulture, out q);
                        p.Bands[i] = new EqBand((EqFilterType)ft, en, fc, g, q);
                    }
                }
                list.Add(p);
            }
        } catch {}
        return list;
    }

    public static void SaveCustomPresets(List<EqProfile> list) {
        string path = Path.Combine(GetUserDir(), "audio_eq_presets.ini");
        var sb = new StringBuilder();
        sb.AppendLine("# WinSheng Custom Speaker EQ Presets");
        foreach (EqProfile p in list) {
            string safeName = (p.Name ?? "自定义").Replace("|", "-").Replace("\r", "").Replace("\n", "");
            sb.Append(safeName).Append('|')
              .Append(p.Active ? "1" : "0").Append('|')
              .Append(p.TweeterTrimDb.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(p.AutoPreGain ? "1" : "0").Append('|')
              .Append(p.ManualPreGainDb.ToString("0.00", CultureInfo.InvariantCulture)).Append('|')
              .Append(p.SoftLimiter ? "1" : "0");
            for (int i = 0; i < 10; i++) {
                EqBand b = p.Bands[i] ?? new EqBand(EqFilterType.Peaking, false, 1000, 0, 1.0);
                sb.Append('|')
                  .Append(((int)b.Type).ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(b.Enabled ? "1" : "0").Append(',')
                  .Append(b.FreqHz.ToString("0", CultureInfo.InvariantCulture)).Append(',')
                  .Append(b.GainDb.ToString("0.0", CultureInfo.InvariantCulture)).Append(',')
                  .Append(b.Q.ToString("0.00", CultureInfo.InvariantCulture));
            }
            sb.AppendLine();
        }
        try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch {}
    }
}

public static class TouchInputHelper {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SetProp(IntPtr hWnd, string lpString, IntPtr hData);

    [StructLayout(LayoutKind.Sequential)]
    struct GESTURECONFIG {
        public uint dwID;
        public uint dwWant;
        public uint dwBlock;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetGestureConfig(IntPtr hWnd, uint dwReserved, uint cIDs, GESTURECONFIG[] pGestureConfig, int cbSize);

    // Disable press-and-hold right-click delay, flicks, and pen tap rings so finger drags are instant 1:1.
    const int TabletFlags = 0x00000001 | 0x00000008 | 0x00000010 | 0x00010000 | 0x01000000;

    public static void EnableDirectTouch(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return;
        try { SetProp(hwnd, "MicrosoftTabletPenServiceProperty", new IntPtr(TabletFlags)); } catch {}
        try {
            // Block GID_PAN (4), GID_ZOOM (3), GID_ROTATE (5), GID_PRESSANDTAP (7) so Windows never steals drags
            var cfg = new GESTURECONFIG[] {
                new GESTURECONFIG { dwID = 0, dwWant = 0, dwBlock = 1 }
            };
            SetGestureConfig(hwnd, 0U, (uint)cfg.Length, cfg, Marshal.SizeOf(typeof(GESTURECONFIG)));
        } catch {}
    }
}

public class TouchSlider : Control {
    int minVal = 0;
    int maxVal = 100;
    int val = 0;
    public int DefaultValue = 0;
    public bool CenterOrigin = false;
    public EqTheme Theme;
    readonly float uiScale;
    bool dragging;
    bool hovering;

    public event EventHandler Scroll;
    public event EventHandler Committed;

    public int Minimum { get { return minVal; } set { minVal = value; if (val < minVal) val = minVal; Invalidate(); } }
    public int Maximum { get { return maxVal; } set { maxVal = value; if (val > maxVal) val = maxVal; Invalidate(); } }
    public int Value {
        get { return val; }
        set {
            int c = Math.Max(minVal, Math.Min(maxVal, value));
            if (val != c) { val = c; Invalidate(); }
        }
    }

    public TouchSlider(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    float PadX() { return 12f * uiScale; }

    int XToVal(int x) {
        float pad = PadX();
        float span = Math.Max(1f, Width - 2f * pad);
        double t = Math.Max(0.0, Math.Min(1.0, (x - pad) / span));
        return minVal + (int)Math.Round(t * (maxVal - minVal));
    }

    float ValToX(int v) {
        float pad = PadX();
        float span = Math.Max(1f, Width - 2f * pad);
        double t = (maxVal > minVal) ? (double)(v - minVal) / (maxVal - minVal) : 0.0;
        return pad + (float)(t * span);
    }

    void UpdateFromX(int x) {
        int next = XToVal(x);
        if (next != val) {
            val = next;
            Invalidate();
            if (Scroll != null) Scroll(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        dragging = true;
        Capture = true;
        UpdateFromX(e.X);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        if (dragging && Capture && Enabled) {
            UpdateFromX(e.X);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        if (dragging) {
            dragging = false;
            Capture = false;
            Invalidate();
            if (Committed != null) Committed(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e) {
        base.OnMouseDoubleClick(e);
        if (!Enabled) return;
        int target = Math.Max(minVal, Math.Min(maxVal, DefaultValue));
        if (target != val) {
            val = target;
            Invalidate();
            if (Scroll != null) Scroll(this, EventArgs.Empty);
            if (Committed != null) Committed(this, EventArgs.Empty);
        }
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        EqTheme th = Theme ?? EqTheme.CreateDark();
        using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);

        float pad = PadX();
        float cy = Height * 0.5f;
        float trackH = Math.Max(4f, 5f * uiScale);
        float x0 = pad;
        float x1 = Math.Max(x0 + 4f, Width - pad);
        float vx = ValToX(val);

        Color trackCol = th.IsDark ? Color.FromArgb(54, 66, 88) : Color.FromArgb(204, 214, 228);
        Color fillCol = Enabled ? th.MainCurve : th.TextMuted;

        // Track background
        using (var tp = new Pen(trackCol, trackH)) {
            tp.StartCap = LineCap.Round;
            tp.EndCap = LineCap.Round;
            g.DrawLine(tp, x0, cy, x1, cy);
        }

        // Active fill bar
        float fx0 = CenterOrigin ? ValToX(0) : x0;
        if (Math.Abs(vx - fx0) >= 1f) {
            using (var fp = new Pen(fillCol, trackH)) {
                fp.StartCap = LineCap.Round;
                fp.EndCap = LineCap.Round;
                g.DrawLine(fp, Math.Min(fx0, vx), cy, Math.Max(fx0, vx), cy);
            }
        }

        // Center tick for bipolar sliders
        if (CenterOrigin && minVal < 0 && maxVal > 0) {
            float zx = ValToX(0);
            using (var zp = new Pen(th.TextMuted, 1.2f)) {
                g.DrawLine(zp, zx, cy - 8f * uiScale, zx, cy + 8f * uiScale);
            }
        }

        // Thumb + drag halo
        float r = (dragging ? 9.5f : (hovering ? 8.5f : 7.8f)) * uiScale;
        if (dragging && Enabled) {
            using (var halo = new SolidBrush(Color.FromArgb(64, fillCol))) {
                float hr = r + 5.5f * uiScale;
                g.FillEllipse(halo, vx - hr, cy - hr, hr * 2f, hr * 2f);
            }
        }
        using (var tb = new SolidBrush(Enabled ? Color.White : trackCol))
        using (var tp = new Pen(fillCol, 2.2f * uiScale)) {
            g.FillEllipse(tb, vx - r, cy - r, r * 2f, r * 2f);
            g.DrawEllipse(tp, vx - r, cy - r, r * 2f, r * 2f);
        }
    }
}

public class EqGraphControl : Control {
    public EqProfile Profile;
    public EqProfile ReferenceProfile;
    public EqTheme Theme;
    public bool ShowReference = true;
    public int SelectedBand = 0;
    public event Action<int> BandSelected;
    public event Action<int, bool> BandChanged;

    int dragBand = -1;
    int hoverBand = -1;
    readonly float uiScale;

    static readonly double[] FreqGrid = new double[] { 20, 30, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 20000 };
    static readonly string[] FreqLabels = new string[] { "20", "30", "50", "100", "200", "500", "1k", "2k", "5k", "10k", "20k" };
    static readonly double[] DbGrid = new double[] { -15, -10, -5, 0, 5, 10, 15 };
    const double MinFreq = 20.0;
    const double MaxFreq = 20000.0;
    const double MinDb = -16.0;
    const double MaxDb = 16.0;

    static readonly Color[] BandColors = new Color[] {
        Color.FromArgb(239, 68, 68),   Color.FromArgb(249, 115, 22),
        Color.FromArgb(234, 179, 8),   Color.FromArgb(34, 197, 94),
        Color.FromArgb(20, 184, 166),  Color.FromArgb(14, 165, 233),
        Color.FromArgb(99, 102, 241),  Color.FromArgb(168, 85, 247),
        Color.FromArgb(236, 72, 153),  Color.FromArgb(100, 116, 139)
    };

    public EqGraphControl(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    RectangleF PlotRect() {
        float ml = 46f * uiScale;
        float mr = 18f * uiScale;
        float mt = 28f * uiScale; // dedicated top space for HUD readout (never overlaps nodes)
        float mb = 26f * uiScale;
        return new RectangleF(ml, mt, Math.Max(80f, Width - ml - mr), Math.Max(60f, Height - mt - mb));
    }

    float FreqToX(double f, RectangleF r) {
        double lf = Math.Log10(Math.Max(MinFreq, Math.Min(MaxFreq, f)));
        double t = (lf - Math.Log10(MinFreq)) / (Math.Log10(MaxFreq) - Math.Log10(MinFreq));
        return r.Left + (float)(t * r.Width);
    }

    double XToFreq(float x, RectangleF r) {
        double t = Math.Max(0.0, Math.Min(1.0, (x - r.Left) / r.Width));
        return Math.Pow(10.0, Math.Log10(MinFreq) + t * (Math.Log10(MaxFreq) - Math.Log10(MinFreq)));
    }

    float DbToY(double db, RectangleF r) {
        double t = (MaxDb - Math.Max(MinDb, Math.Min(MaxDb, db))) / (MaxDb - MinDb);
        return r.Top + (float)(t * r.Height);
    }

    double YToDb(float y, RectangleF r) {
        double t = Math.Max(0.0, Math.Min(1.0, (y - r.Top) / r.Height));
        return Math.Max(-15.0, Math.Min(15.0, MaxDb - t * (MaxDb - MinDb)));
    }

    PointF BandNodePos(int idx, RectangleF r) {
        EqBand b = Profile.Bands[idx];
        double yDb = (b.Type == EqFilterType.HighPass || b.Type == EqFilterType.LowPass) ? -3.0 : b.GainDb;
        return new PointF(FreqToX(b.FreqHz, r), DbToY(yDb, r));
    }

    int HitTestBand(Point pt, float radiusPx) {
        if (Profile == null) return -1;
        RectangleF r = PlotRect();
        int best = -1;
        float bestD = radiusPx * radiusPx;
        for (int i = 0; i < 10; i++) {
            EqBand b = Profile.Bands[i];
            if (b == null) continue;
            if (!b.Enabled && i != SelectedBand) continue;
            PointF p = BandNodePos(i, r);
            float dx = pt.X - p.X, dy = pt.Y - p.Y;
            float d2 = dx * dx + dy * dy;
            if (d2 <= bestD) { bestD = d2; best = i; }
        }
        return best;
    }

    protected override void OnMouseDown(MouseEventArgs e) {
        base.OnMouseDown(e);
        if (Profile == null || e.Button != MouseButtons.Left) return;
        // Generous finger-friendly hit radius (34px direct, fallback 64px to nearest active node)
        int hit = HitTestBand(e.Location, 34f * uiScale);
        if (hit < 0) hit = HitTestBand(e.Location, 64f * uiScale);
        if (hit >= 0) {
            SelectedBand = hit;
            dragBand = hit;
            Capture = true;
            if (BandSelected != null) BandSelected(hit);
            Invalidate();
        }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e) {
        base.OnMouseDoubleClick(e);
        if (Profile == null) return;
        int hit = HitTestBand(e.Location, 34f * uiScale);
        if (hit >= 0) {
            Profile.Bands[hit].Enabled = !Profile.Bands[hit].Enabled;
            Profile.PresetId = 255;
            if (BandChanged != null) BandChanged(hit, true);
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        if (Profile == null) return;
        RectangleF r = PlotRect();
        if (dragBand >= 0 && Capture) {
            EqBand b = Profile.Bands[dragBand];
            b.FreqHz = Math.Round(XToFreq(e.X, r));
            if (b.Type != EqFilterType.HighPass && b.Type != EqFilterType.LowPass) {
                b.GainDb = Math.Round(YToDb(e.Y, r) * 10.0) / 10.0;
            }
            if (!b.Enabled) b.Enabled = true;
            Profile.Active = true;
            Profile.PresetId = 255;
            if (BandChanged != null) BandChanged(dragBand, false);
            Invalidate();
        } else {
            int h = HitTestBand(e.Location, 28f * uiScale);
            if (h != hoverBand) {
                hoverBand = h;
                Cursor = (h >= 0) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        if (dragBand >= 0) {
            int b = dragBand;
            dragBand = -1;
            Capture = false;
            if (BandChanged != null) BandChanged(b, true);
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e) {
        base.OnMouseWheel(e);
        if (Profile == null) return;
        int target = (hoverBand >= 0) ? hoverBand : SelectedBand;
        if (target < 0 || target >= 10) return;
        EqBand b = Profile.Bands[target];
        double factor = (e.Delta > 0) ? 1.12 : (1.0 / 1.12);
        b.Q = Math.Round(Math.Max(0.25, Math.Min(8.0, b.Q * factor)), 2);
        Profile.PresetId = 255;
        if (BandChanged != null) BandChanged(target, true);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        EqTheme th = Theme ?? EqTheme.CreateDark();
        RectangleF r = PlotRect();
        if (ClientRectangle.Width > 0 && ClientRectangle.Height > 0) {
            using (var bg = new LinearGradientBrush(ClientRectangle, th.GraphBgTop, th.GraphBgBot, 90f)) {
                g.FillRectangle(bg, ClientRectangle);
            }
        }

        // Top HUD line cleanly above the plot box
        if (Profile != null) {
            double peak = EqEngine.ComputePeakRawDb(Profile);
            double pre = EqEngine.ComputeEffectivePreGainDb(Profile);
            string leftHint = "拖拽节点调频点/增益 · 滚轮调 Q · 双击开关";
            string hud = Profile.Active
                ? string.Format(CultureInfo.InvariantCulture, "峰值 {0:+0.0;-0.0;0.0} dB  |  前级 {1:+0.0;-0.0;0.0} dB  |  高音 -{2} dB", peak, pre, Profile.TweeterTrimDb)
                : "当前：原始直出 Bypass（已关闭全部 EQ 与高音衰减）";
            using (var hf = new Font("Microsoft YaHei UI", 11.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var hb = new SolidBrush(th.TextSecondary))
            using (var mb = new SolidBrush(th.TextMuted)) {
                SizeF szR = g.MeasureString(hud, hf);
                g.DrawString(hud, hf, hb, r.Right - szR.Width, 5f * uiScale);
                SizeF szL = g.MeasureString(leftHint, hf);
                if (r.Left + szL.Width + 16f * uiScale < r.Right - szR.Width) {
                    g.DrawString(leftHint, hf, mb, r.Left, 5f * uiScale);
                }
            }
        }

        using (var gridPen = new Pen(th.GraphGrid, 1f))
        using (var zeroPen = new Pen(th.GraphZero, 1.3f))
        using (var labelFont = new Font("Segoe UI", 11f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var labelBrush = new SolidBrush(th.GraphLabel)) {
            foreach (double db in DbGrid) {
                float y = DbToY(db, r);
                g.DrawLine(Math.Abs(db) < 0.01 ? zeroPen : gridPen, r.Left, y, r.Right, y);
                string s = (db > 0 ? "+" : "") + ((int)db).ToString();
                SizeF sz = g.MeasureString(s, labelFont);
                g.DrawString(s, labelFont, labelBrush, r.Left - sz.Width - 6f * uiScale, y - sz.Height * 0.5f);
            }
            for (int i = 0; i < FreqGrid.Length; i++) {
                float x = FreqToX(FreqGrid[i], r);
                g.DrawLine(gridPen, x, r.Top, x, r.Bottom);
                SizeF sz = g.MeasureString(FreqLabels[i], labelFont);
                g.DrawString(FreqLabels[i], labelFont, labelBrush, x - sz.Width * 0.5f, r.Bottom + 4f * uiScale);
            }
            using (var borderPen = new Pen(th.GraphBorder, 1f)) {
                g.DrawRectangle(borderPen, r.Left, r.Top, r.Width, r.Height);
            }
        }

        if (Profile == null) return;

        g.SetClip(r);
        int samples = Math.Max(140, (int)(r.Width / 2));

        // 1. PixelOS reference dashed curve
        if (ShowReference && ReferenceProfile != null) {
            PointF[] refPts = new PointF[samples + 1];
            for (int i = 0; i <= samples; i++) {
                float x = r.Left + r.Width * i / samples;
                double db = EqEngine.EvalProfileDb(ReferenceProfile, XToFreq(x, r), false);
                refPts[i] = new PointF(x, DbToY(db, r));
            }
            using (var refPen = new Pen(Color.FromArgb(th.IsDark ? 150 : 185, th.RefCurve), 1.5f * uiScale)) {
                refPen.DashStyle = DashStyle.Dash;
                g.DrawLines(refPen, refPts);
            }
        }

        // 2. Selected band fill & outline
        if (SelectedBand >= 0 && SelectedBand < 10 && Profile.Bands[SelectedBand] != null && Profile.Bands[SelectedBand].Enabled) {
            EqEngine.BiquadD sbq = EqEngine.ComputeBiquad(Profile.Bands[SelectedBand]);
            PointF[] bPts = new PointF[samples + 3];
            float y0 = DbToY(0, r);
            bPts[0] = new PointF(r.Left, y0);
            for (int i = 0; i <= samples; i++) {
                float x = r.Left + r.Width * i / samples;
                double db = EqEngine.EvalBiquadDb(sbq, XToFreq(x, r));
                bPts[i + 1] = new PointF(x, DbToY(db, r));
            }
            bPts[samples + 2] = new PointF(r.Right, y0);
            Color bc = BandColors[SelectedBand % BandColors.Length];
            using (var br = new SolidBrush(Color.FromArgb(th.IsDark ? 42 : 34, bc))) g.FillPolygon(br, bPts);
            using (var bp = new Pen(Color.FromArgb(175, bc), 1.4f * uiScale)) {
                PointF[] linePts = new PointF[samples + 1];
                Array.Copy(bPts, 1, linePts, 0, samples + 1);
                g.DrawLines(bp, linePts);
            }
        }

        // 3. Combined EQ response curve
        PointF[] totPts = new PointF[samples + 1];
        PointF[] fillPts = new PointF[samples + 3];
        float zeroY = DbToY(0, r);
        fillPts[0] = new PointF(r.Left, zeroY);
        for (int i = 0; i <= samples; i++) {
            float x = r.Left + r.Width * i / samples;
            double db = EqEngine.EvalProfileDb(Profile, XToFreq(x, r), false);
            PointF pt = new PointF(x, DbToY(db, r));
            totPts[i] = pt;
            fillPts[i + 1] = pt;
        }
        fillPts[samples + 2] = new PointF(r.Right, zeroY);
        Color mainCol = Profile.Active ? th.MainCurve : th.BypassCurve;
        using (var fb = new SolidBrush(Color.FromArgb(th.IsDark ? 34 : 26, mainCol))) g.FillPolygon(fb, fillPts);
        using (var glow = new Pen(Color.FromArgb(th.IsDark ? 70 : 48, mainCol), 4.5f * uiScale)) g.DrawLines(glow, totPts);
        using (var mp = new Pen(mainCol, 2.3f * uiScale)) g.DrawLines(mp, totPts);

        // 4. Band control nodes
        using (var numFont = new Font("Segoe UI", 10.5f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel)) {
            for (int i = 0; i < 10; i++) {
                EqBand b = Profile.Bands[i];
                if (b == null) continue;
                if (!b.Enabled && i != SelectedBand) continue;
                PointF pt = BandNodePos(i, r);
                bool sel = (i == SelectedBand);
                bool hov = (i == hoverBand || i == dragBand);
                float rad = (i == dragBand ? 13.0f : (sel || hov ? 11.5f : 9.5f)) * uiScale;
                Color c = b.Enabled ? BandColors[i % BandColors.Length] : th.TextMuted;
                if (i == dragBand) {
                    using (var halo = new SolidBrush(Color.FromArgb(72, c))) {
                        float hr = rad + 9f * uiScale;
                        g.FillEllipse(halo, pt.X - hr, pt.Y - hr, hr * 2f, hr * 2f);
                    }
                }
                if (sel) {
                    using (var ring = new Pen(th.IsDark ? Color.White : Color.FromArgb(20, 28, 40), 2.2f * uiScale)) {
                        g.DrawEllipse(ring, pt.X - rad - 2f, pt.Y - rad - 2f, (rad + 2f) * 2f, (rad + 2f) * 2f);
                    }
                }
                using (var nb = new SolidBrush(c)) {
                    g.FillEllipse(nb, pt.X - rad, pt.Y - rad, rad * 2f, rad * 2f);
                }
                string txt = (i + 1).ToString();
                SizeF sz = g.MeasureString(txt, numFont);
                using (var tb = new SolidBrush(th.NodeText)) {
                    g.DrawString(txt, numFont, tb, pt.X - sz.Width * 0.5f, pt.Y - sz.Height * 0.5f);
                }
            }
            if (dragBand >= 0 && dragBand < 10 && Profile.Bands[dragBand] != null) {
                EqBand db = Profile.Bands[dragBand];
                PointF pt = BandNodePos(dragBand, r);
                string tip = string.Format(CultureInfo.InvariantCulture, "B{0} · {1:0} Hz · {2:+0.0;-0.0;0.0} dB · Q {3:0.00}", dragBand + 1, db.FreqHz, db.GainDb, db.Q);
                SizeF tsz = g.MeasureString(tip, numFont);
                float bx = Math.Max(r.Left + 6, Math.Min(r.Right - tsz.Width - 14, pt.X - tsz.Width * 0.5f - 6));
                float by = Math.Max(r.Top + 6, pt.Y - 38f * uiScale);
                using (var pbg = new SolidBrush(Color.FromArgb(225, th.ControlBg)))
                using (var pbd = new Pen(th.AccentBorder, 1.2f))
                using (var ptx = new SolidBrush(th.TextPrimary)) {
                    g.FillRectangle(pbg, bx, by, tsz.Width + 12, tsz.Height + 6);
                    g.DrawRectangle(pbd, bx, by, tsz.Width + 12, tsz.Height + 6);
                    g.DrawString(tip, numFont, ptx, bx + 6, by + 3);
                }
            }
        }
        g.ResetClip();
    }
}

public class ThemedPicker : Button {
    public readonly List<string> Items = new List<string>();
    int selectedIndex = -1;
    public EqTheme Theme;
    public string EmptyText = "自定义";
    public event EventHandler SelectedIndexChanged;

    public int SelectedIndex {
        get { return selectedIndex; }
        set {
            int next = (value >= -1 && value < Items.Count) ? value : -1;
            if (selectedIndex != next) {
                selectedIndex = next;
                UpdateCaption();
                if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty);
            } else {
                UpdateCaption();
            }
        }
    }

    public ThemedPicker() {
        FlatStyle = FlatStyle.Flat;
        TextAlign = ContentAlignment.MiddleLeft;
        Padding = new Padding(8, 0, 22, 0);
        Click += OnOpenMenu;
    }

    public void UpdateCaption() {
        string label = (selectedIndex >= 0 && selectedIndex < Items.Count) ? Items[selectedIndex] : EmptyText;
        Text = label;
        Invalidate();
    }

    public void ApplyTheme(EqTheme th) {
        Theme = th;
        BackColor = th.ControlBg;
        ForeColor = th.TextPrimary;
        FlatAppearance.BorderColor = th.ControlBorder;
        FlatAppearance.MouseOverBackColor = th.ButtonHover;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs pevent) {
        base.OnPaint(pevent);
        EqTheme th = Theme ?? EqTheme.CreateDark();
        int ax = Width - 16;
        int ay = Height / 2 - 2;
        Point[] tri = new Point[] { new Point(ax - 4, ay), new Point(ax + 4, ay), new Point(ax, ay + 5) };
        pevent.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var br = new SolidBrush(th.TextSecondary)) {
            pevent.Graphics.FillPolygon(br, tri);
        }
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    void OnOpenMenu(object sender, EventArgs e) {
        if (Items.Count == 0) return;
        EqTheme th = Theme ?? EqTheme.CreateDark();
        var cm = new ContextMenuStrip {
            Font = Font,
            BackColor = th.ControlBg,
            ForeColor = th.TextPrimary,
            ShowImageMargin = false
        };
        for (int i = 0; i < Items.Count; i++) {
            int idx = i;
            var it = new ToolStripMenuItem(Items[i]) {
                BackColor = (idx == selectedIndex) ? th.AccentBg : th.ControlBg,
                ForeColor = (idx == selectedIndex) ? Color.White : th.TextPrimary,
                Padding = new Padding(10, 7, 18, 7)
            };
            it.Click += (s, ev) => { SelectedIndex = idx; };
            cm.Items.Add(it);
        }
        cm.Show(this, new Point(0, Height));
    }
}

public class AudioEqForm : Form {
    EqProfile profile;
    readonly EqProfile refPixelOs;
    List<EqProfile> customPresets;
    EqProfile abBackup;
    bool abBypassActive;
    bool suppressEvents;
    int selectedBand;
    int lastPushTick;
    EqTheme theme;

    readonly float uiScale;
    readonly TableLayoutPanel topGrid, inspGrid, hwGrid;
    readonly Panel statusPanel;
    readonly TableLayoutPanel bandStrip;
    readonly Label lblPreset, lblType, lblF, lblG, lblQ, lblHwTitle, lblTweeterVal, lblPreGainVal, lblStatus;
    readonly ThemedPicker cbPreset, cbFilterType;
    readonly Button btnSavePreset, btnDelPreset, btnImportApo, btnExportApo, btnReset, btnTheme, btnAb;
    readonly EqGraphControl graph;
    readonly Button[] bandButtons = new Button[10];

    readonly CheckBox chkBandEn, chkAutoPre, chkSoftClip, chkShowRef;
    readonly TouchSlider tbFreq, tbGain, tbQ, tbTweeter, tbPreGain;
    readonly NumericUpDown nudFreq, nudGain, nudQ;

    public event Action<EqProfile> ProfileApplied;

    static int S(int v, float s) { return (int)Math.Round(v * s); }

    public AudioEqForm(uint liveDpi) {
        AutoScaleMode = AutoScaleMode.None;
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        float rawScale = Math.Max(1.0f, liveDpi / 96.0f);
        // Fit comfortably inside the monitor working area (leaves margin so nothing ever gets clipped)
        float maxScaleW = Math.Max(0.85f, (wa.Width - 60f) / 1020f);
        float maxScaleH = Math.Max(0.85f, (wa.Height - 60f) / 700f);
        uiScale = Math.Max(0.85f, Math.Min(rawScale, Math.Min(maxScaleW, maxScaleH)));

        theme = EqEngine.LoadDarkThemePreference() ? EqTheme.CreateDark() : EqTheme.CreateLight();
        refPixelOs = EqEngine.BuildPreset(0);
        customPresets = EqEngine.LoadCustomPresets();

        string initErr;
        if (!EqEngine.TryGetFromDriver(out profile, out initErr) || profile == null) {
            profile = EqEngine.BuildPreset(0);
        }

        Text = "小米平板 6S Pro · 外放专业参量调音台 (10 段 PEQ + 6 扬声器硬件控制)";
        StartPosition = FormStartPosition.CenterScreen;
        int wantW = Math.Min(S(1020, uiScale), Math.Max(760, wa.Width - 40));
        int wantH = Math.Min(S(700, uiScale), Math.Max(560, wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(880, uiScale), wantW), Math.Min(S(580, uiScale), wantH));
        ClientSize = new Size(wantW, wantH);
        Font = new Font("Microsoft YaHei UI", 12.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel);

        // 1. Top responsive toolbar (TableLayoutPanel: never clips at any width/DPI)
        topGrid = new TableLayoutPanel {
            Dock = DockStyle.Top,
            Height = S(52, uiScale),
            ColumnCount = 9,
            RowCount = 1,
            Padding = new Padding(S(8, uiScale), S(7, uiScale), S(8, uiScale), S(7, uiScale))
        };
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));           // 0: label
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));      // 1: preset combo stretches cleanly
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(82, uiScale)));  // 2: Save
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(58, uiScale)));  // 3: Del
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(84, uiScale)));  // 4: Import
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(84, uiScale)));  // 5: Export
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(82, uiScale)));  // 6: Reset
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(82, uiScale)));  // 7: Theme
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(146, uiScale))); // 8: A/B

        lblPreset = new Label { Text = "预设:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(2, 0, S(6, uiScale), 0) };
        cbPreset = MakeOwnerDrawCombo();
        btnSavePreset = MakeGridBtn("保存预设");
        btnDelPreset = MakeGridBtn("删除");
        btnImportApo = MakeGridBtn("导入 APO");
        btnExportApo = MakeGridBtn("导出 APO");
        btnReset = MakeGridBtn("恢复原厂");
        btnTheme = MakeGridBtn(theme.IsDark ? "浅色模式" : "深色模式");
        btnAb = MakeGridBtn("A/B: 调音生效");

        topGrid.Controls.Add(lblPreset, 0, 0);
        topGrid.Controls.Add(cbPreset, 1, 0);
        topGrid.Controls.Add(btnSavePreset, 2, 0);
        topGrid.Controls.Add(btnDelPreset, 3, 0);
        topGrid.Controls.Add(btnImportApo, 4, 0);
        topGrid.Controls.Add(btnExportApo, 5, 0);
        topGrid.Controls.Add(btnReset, 6, 0);
        topGrid.Controls.Add(btnTheme, 7, 0);
        topGrid.Controls.Add(btnAb, 8, 0);

        // 2. Status bar (Bottom)
        statusPanel = new Panel { Dock = DockStyle.Bottom, Height = S(28, uiScale) };
        lblStatus = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(S(12, uiScale), 0, S(12, uiScale), 0) };
        statusPanel.Controls.Add(lblStatus);

        // 3. Hardware & master acoustic panel (Bottom, responsive 2-row TableLayoutPanel)
        hwGrid = new TableLayoutPanel {
            Dock = DockStyle.Bottom,
            Height = S(96, uiScale),
            ColumnCount = 4,
            RowCount = 2,
            Padding = new Padding(S(12, uiScale), S(6, uiScale), S(12, uiScale), S(6, uiScale))
        };
        hwGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        hwGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(240, uiScale)));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45f));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(185, uiScale)));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55f));

        lblHwTitle = new Label { Text = "6S Pro 硬件高音衰减 (TLH/BLH):", AutoSize = true, Anchor = AnchorStyles.Left };
        tbTweeter = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 18, DefaultValue = 6, Margin = new Padding(S(4, uiScale), S(2, uiScale), S(6, uiScale), S(2, uiScale)) };
        lblTweeterVal = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(8, uiScale), 0) };
        chkSoftClip = new CheckBox { Text = "透明软限幅 (防大动态破音)", AutoSize = true, Anchor = AnchorStyles.Left };

        chkAutoPre = new CheckBox { Text = "自动防削波前级 (Auto Pre-Gain)", AutoSize = true, Anchor = AnchorStyles.Left };
        tbPreGain = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = -120, Maximum = 60, DefaultValue = 0, CenterOrigin = true, Margin = new Padding(S(4, uiScale), S(2, uiScale), S(6, uiScale), S(2, uiScale)) };
        lblPreGainVal = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(8, uiScale), 0) };
        chkShowRef = new CheckBox { Text = "显示 PixelOS 原厂参考曲线 (橙色虚线)", AutoSize = true, Checked = true, Anchor = AnchorStyles.Left };

        hwGrid.Controls.Add(lblHwTitle, 0, 0);
        hwGrid.Controls.Add(tbTweeter, 1, 0);
        hwGrid.Controls.Add(lblTweeterVal, 2, 0);
        hwGrid.Controls.Add(chkSoftClip, 3, 0);
        hwGrid.Controls.Add(chkAutoPre, 0, 1);
        hwGrid.Controls.Add(tbPreGain, 1, 1);
        hwGrid.Controls.Add(lblPreGainVal, 2, 1);
        hwGrid.Controls.Add(chkShowRef, 3, 1);

        // 4. Band inspector panel (Bottom, responsive 2-row x 9-col TableLayoutPanel)
        inspGrid = new TableLayoutPanel {
            Dock = DockStyle.Bottom,
            Height = S(104, uiScale),
            ColumnCount = 9,
            RowCount = 2,
            Padding = new Padding(S(12, uiScale), S(6, uiScale), S(12, uiScale), S(6, uiScale))
        };
        inspGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(42, uiScale)));
        inspGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(82, uiScale)));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(78, uiScale)));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(78, uiScale)));

        chkBandEn = new CheckBox { Text = "启用本段", AutoSize = true, Anchor = AnchorStyles.Left };
        lblType = new Label { Text = "滤波器类型:", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(S(12, uiScale), 0, S(6, uiScale), 0) };
        cbFilterType = MakeOwnerDrawCombo();
        cbFilterType.Items.AddRange(new string[] { "Bypass (直通)", "Peaking (峰值)", "Low-Shelf (低架)", "High-Shelf (高架)", "High-Pass (高通)", "Low-Pass (低通)" });

        lblF = new Label { Text = "频率 (Hz):", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(4, uiScale), 0) };
        tbFreq = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, DefaultValue = 566, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudFreq = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 20, Maximum = 20000, Increment = 10, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, S(8, uiScale), S(10, uiScale), 2) };

        lblG = new Label { Text = "增益 (dB):", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(4, uiScale), 0) };
        tbGain = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = -150, Maximum = 150, DefaultValue = 0, CenterOrigin = true, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudGain = new NumericUpDown { Dock = DockStyle.Fill, Minimum = -15, Maximum = 15, DecimalPlaces = 1, Increment = 0.5m, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, S(8, uiScale), S(10, uiScale), 2) };

        lblQ = new Label { Text = "Q 值:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(4, uiScale), 0) };
        tbQ = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, DefaultValue = 400, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudQ = new NumericUpDown { Dock = DockStyle.Fill, Minimum = 0.25m, Maximum = 8.00m, DecimalPlaces = 2, Increment = 0.05m, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, S(8, uiScale), 2, 2) };

        inspGrid.Controls.Add(chkBandEn, 0, 0);
        inspGrid.SetColumnSpan(chkBandEn, 2);
        inspGrid.Controls.Add(lblType, 2, 0);
        inspGrid.SetColumnSpan(lblType, 2);
        inspGrid.Controls.Add(cbFilterType, 4, 0);
        inspGrid.SetColumnSpan(cbFilterType, 3);

        inspGrid.Controls.Add(lblF, 0, 1);
        inspGrid.Controls.Add(tbFreq, 1, 1);
        inspGrid.Controls.Add(nudFreq, 2, 1);
        inspGrid.Controls.Add(lblG, 3, 1);
        inspGrid.Controls.Add(tbGain, 4, 1);
        inspGrid.Controls.Add(nudGain, 5, 1);
        inspGrid.Controls.Add(lblQ, 6, 1);
        inspGrid.Controls.Add(tbQ, 7, 1);
        inspGrid.Controls.Add(nudQ, 8, 1);

        // 5. Band selector strip (10 clean equal-width touch-friendly buttons)
        bandStrip = new TableLayoutPanel {
            Dock = DockStyle.Bottom,
            Height = S(58, uiScale),
            ColumnCount = 10,
            RowCount = 1,
            Padding = new Padding(S(8, uiScale), S(5, uiScale), S(8, uiScale), S(5, uiScale))
        };
        for (int i = 0; i < 10; i++) {
            bandStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10f));
            int idx = i;
            var btn = new Button {
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(S(3, uiScale), 0, S(3, uiScale), 0),
                Font = new Font("Segoe UI", 10.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel),
                TextAlign = ContentAlignment.MiddleCenter
            };
            btn.Click += (s, e) => SelectBand(idx);
            bandButtons[i] = btn;
            bandStrip.Controls.Add(btn, i, 0);
        }

        // 6. Main frequency response graph (fills remaining center area)
        graph = new EqGraphControl(uiScale, theme) { Dock = DockStyle.Fill, Profile = profile, ReferenceProfile = refPixelOs };

        Controls.Add(graph);
        Controls.Add(bandStrip);
        Controls.Add(inspGrid);
        Controls.Add(hwGrid);
        Controls.Add(statusPanel);
        Controls.Add(topGrid);

        // Wire events
        cbPreset.SelectedIndexChanged += OnPresetPicked;
        btnSavePreset.Click += OnSavePreset;
        btnDelPreset.Click += OnDeletePreset;
        btnImportApo.Click += OnImportApo;
        btnExportApo.Click += OnExportApo;
        btnReset.Click += OnReset;
        btnTheme.Click += OnToggleTheme;
        btnAb.Click += OnToggleAb;

        graph.BandSelected += idx => SelectBand(idx);
        graph.BandChanged += (idx, commit) => {
            selectedBand = idx;
            RefreshBandControls();
            RefreshBandButtons();
            PushToDriver(commit);
        };

        chkBandEn.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].Enabled = chkBandEn.Checked; MarkCustomAndPush(true); } };
        cbFilterType.SelectedIndexChanged += (s, e) => { if (!suppressEvents && cbFilterType.SelectedIndex >= 0) { profile.Bands[selectedBand].Type = (EqFilterType)cbFilterType.SelectedIndex; MarkCustomAndPush(true); } };
        tbFreq.Scroll += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].FreqHz = Math.Round(Math.Pow(10.0, Math.Log10(20.0) + (tbFreq.Value / 1000.0) * (Math.Log10(20000.0) - Math.Log10(20.0)))); MarkCustomAndPush(false); } };
        tbFreq.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        nudFreq.ValueChanged += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].FreqHz = (double)nudFreq.Value; MarkCustomAndPush(true); } };

        tbGain.Scroll += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].GainDb = tbGain.Value / 10.0; MarkCustomAndPush(false); } };
        tbGain.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        nudGain.ValueChanged += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].GainDb = (double)nudGain.Value; MarkCustomAndPush(true); } };

        tbQ.Scroll += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].Q = Math.Round(Math.Pow(10.0, Math.Log10(0.25) + (tbQ.Value / 1000.0) * (Math.Log10(8.0) - Math.Log10(0.25))), 2); MarkCustomAndPush(false); } };
        tbQ.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        nudQ.ValueChanged += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].Q = (double)nudQ.Value; MarkCustomAndPush(true); } };

        tbTweeter.Scroll += (s, e) => { if (!suppressEvents) { profile.TweeterTrimDb = tbTweeter.Value; MarkCustomAndPush(false); } };
        tbTweeter.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        chkAutoPre.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.AutoPreGain = chkAutoPre.Checked; MarkCustomAndPush(true); } };
        tbPreGain.Scroll += (s, e) => { if (!suppressEvents) { profile.AutoPreGain = false; profile.ManualPreGainDb = tbPreGain.Value / 10.0; MarkCustomAndPush(false); } };
        tbPreGain.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        chkSoftClip.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.SoftLimiter = chkSoftClip.Checked; MarkCustomAndPush(true); } };
        chkShowRef.CheckedChanged += (s, e) => { graph.ShowReference = chkShowRef.Checked; graph.Invalidate(); };

        RebuildPresetCombo();
        SelectBand(0);
        ApplyTheme();
        RefreshAllUi();
        lblStatus.Text = string.IsNullOrEmpty(initErr) ? @"已实时连接 QcomAudio 内核调音引擎 (\\.\WinShengAudioEq)" : ("离线预览: " + initErr);
    }

    Button MakeGridBtn(string text) {
        return new Button {
            Text = text,
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            Margin = new Padding(S(3, uiScale), 0, S(3, uiScale), 0),
            TextAlign = ContentAlignment.MiddleCenter
        };
    }

    ThemedPicker MakeOwnerDrawCombo() {
        return new ThemedPicker {
            Dock = DockStyle.Fill,
            Margin = new Padding(S(2, uiScale), 0, S(6, uiScale), 0),
            Padding = new Padding(S(8, uiScale), 0, S(22, uiScale), 0)
        };
    }

    public void SetDarkTheme(bool isDark, bool save) {
        theme = isDark ? EqTheme.CreateDark() : EqTheme.CreateLight();
        if (save) EqEngine.SaveDarkThemePreference(isDark);
        ApplyTheme();
        RefreshAllUi();
    }

    void OnToggleTheme(object sender, EventArgs e) {
        SetDarkTheme(!theme.IsDark, true);
    }

    void ApplyTheme() {
        BackColor = theme.FormBg;
        ForeColor = theme.TextPrimary;
        topGrid.BackColor = theme.TopBg;
        bandStrip.BackColor = theme.StripBg;
        inspGrid.BackColor = theme.PanelBg;
        hwGrid.BackColor = theme.TopBg;
        statusPanel.BackColor = theme.StatusBg;
        graph.Theme = theme;

        lblPreset.ForeColor = theme.TextSecondary;
        lblType.ForeColor = theme.TextSecondary;
        lblF.ForeColor = theme.TextSecondary;
        lblG.ForeColor = theme.TextSecondary;
        lblQ.ForeColor = theme.TextSecondary;
        lblHwTitle.ForeColor = theme.TextSecondary;
        lblTweeterVal.ForeColor = theme.AccentText;
        lblPreGainVal.ForeColor = theme.AccentText;
        lblStatus.ForeColor = theme.TextSecondary;

        chkBandEn.ForeColor = theme.TextPrimary;
        chkAutoPre.ForeColor = theme.TextPrimary;
        chkSoftClip.ForeColor = theme.TextPrimary;
        chkShowRef.ForeColor = theme.RefCurve;

        cbPreset.ApplyTheme(theme);
        cbFilterType.ApplyTheme(theme);
        foreach (NumericUpDown nud in new NumericUpDown[] { nudFreq, nudGain, nudQ }) {
            nud.BackColor = theme.ControlBg;
            nud.ForeColor = theme.TextPrimary;
        }
        foreach (TouchSlider tb in new TouchSlider[] { tbFreq, tbGain, tbQ }) { tb.Theme = theme; tb.BackColor = theme.PanelBg; tb.Invalidate(); }
        foreach (TouchSlider tb in new TouchSlider[] { tbTweeter, tbPreGain }) { tb.Theme = theme; tb.BackColor = theme.TopBg; tb.Invalidate(); }

        foreach (Button b in new Button[] { btnSavePreset, btnDelPreset, btnImportApo, btnExportApo, btnReset, btnTheme }) {
            b.BackColor = theme.ButtonBg;
            b.ForeColor = theme.TextPrimary;
            b.FlatAppearance.BorderColor = theme.ControlBorder;
            b.FlatAppearance.MouseOverBackColor = theme.ButtonHover;
        }
        btnTheme.Text = theme.IsDark ? "浅色模式" : "深色模式";
        btnAb.ForeColor = Color.White;
        btnAb.FlatAppearance.BorderColor = theme.AccentBorder;

        RefreshBandButtons();
        RefreshHwControls();
        graph.Invalidate();
    }

    public void LoadExternalProfile(EqProfile p) {
        if (p == null) return;
        abBypassActive = false;
        profile = p.Clone();
        graph.Profile = profile;
        RebuildPresetCombo();
        RefreshAllUi();
    }

    void RebuildPresetCombo() {
        suppressEvents = true;
        cbPreset.Items.Clear();
        for (uint i = 0; i <= 5; i++) cbPreset.Items.Add(EqEngine.GetPresetNameById(i));
        foreach (EqProfile cp in customPresets) cbPreset.Items.Add("[自定义] " + cp.Name);
        if (profile.PresetId <= 5) {
            cbPreset.SelectedIndex = (int)profile.PresetId;
        } else {
            int match = customPresets.FindIndex(x => string.Equals(x.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            cbPreset.SelectedIndex = (match >= 0) ? (6 + match) : -1;
        }
        cbPreset.Invalidate();
        suppressEvents = false;
    }

    void SelectBand(int idx) {
        selectedBand = Math.Max(0, Math.Min(9, idx));
        graph.SelectedBand = selectedBand;
        RefreshBandControls();
        RefreshBandButtons();
        graph.Invalidate();
    }

    void RefreshAllUi() {
        RefreshBandControls();
        RefreshBandButtons();
        RefreshHwControls();
        graph.Profile = profile;
        graph.Invalidate();
    }

    void RefreshBandButtons() {
        for (int i = 0; i < 10; i++) {
            EqBand b = profile.Bands[i];
            string fStr = b.FreqHz >= 1000 ? string.Format(CultureInfo.InvariantCulture, "{0:0.#}k", b.FreqHz / 1000.0) : ((int)b.FreqHz).ToString();
            string gStr = (b.Type == EqFilterType.HighPass) ? "HP" : (b.Type == EqFilterType.LowPass ? "LP" : string.Format(CultureInfo.InvariantCulture, "{0:+0.#;-0.#;0}dB", b.GainDb));
            bandButtons[i].Text = string.Format("B{0} {1}\n{2}", i + 1, fStr, b.Enabled ? gStr : "OFF");
            if (i == selectedBand) {
                bandButtons[i].BackColor = theme.BandSelBg;
                bandButtons[i].FlatAppearance.BorderColor = theme.BandSelBorder;
                bandButtons[i].ForeColor = Color.White;
            } else if (b.Enabled) {
                bandButtons[i].BackColor = theme.BandOnBg;
                bandButtons[i].FlatAppearance.BorderColor = theme.BandOnBorder;
                bandButtons[i].ForeColor = theme.TextPrimary;
            } else {
                bandButtons[i].BackColor = theme.BandOffBg;
                bandButtons[i].FlatAppearance.BorderColor = theme.BandOffBorder;
                bandButtons[i].ForeColor = theme.TextMuted;
            }
        }
    }

    void RefreshBandControls() {
        suppressEvents = true;
        EqBand b = profile.Bands[selectedBand];
        chkBandEn.Checked = b.Enabled;
        cbFilterType.SelectedIndex = Math.Max(0, Math.Min(5, (int)b.Type));
        cbFilterType.Invalidate();
        int fPos = (int)Math.Round(1000.0 * (Math.Log10(Math.Max(20.0, b.FreqHz)) - Math.Log10(20.0)) / (Math.Log10(20000.0) - Math.Log10(20.0)));
        tbFreq.Value = Math.Max(0, Math.Min(1000, fPos));
        nudFreq.Value = (decimal)Math.Max(20.0, Math.Min(20000.0, Math.Round(b.FreqHz)));

        bool hasGain = (b.Type != EqFilterType.HighPass && b.Type != EqFilterType.LowPass);
        tbGain.Enabled = hasGain;
        nudGain.Enabled = hasGain;
        tbGain.Value = Math.Max(-150, Math.Min(150, (int)Math.Round(b.GainDb * 10.0)));
        nudGain.Value = (decimal)Math.Max(-15.0, Math.Min(15.0, Math.Round(b.GainDb, 1)));

        int qPos = (int)Math.Round(1000.0 * (Math.Log10(Math.Max(0.25, b.Q)) - Math.Log10(0.25)) / (Math.Log10(8.0) - Math.Log10(0.25)));
        tbQ.Value = Math.Max(0, Math.Min(1000, qPos));
        nudQ.Value = (decimal)Math.Max(0.25, Math.Min(8.0, Math.Round(b.Q, 2)));
        suppressEvents = false;
    }

    void RefreshHwControls() {
        suppressEvents = true;
        tbTweeter.Value = Math.Max(0, Math.Min(18, profile.TweeterTrimDb));
        lblTweeterVal.Text = string.Format("-{0} dB (实得 +{1:0.0} dB)", profile.TweeterTrimDb, 18.5 - profile.TweeterTrimDb);
        chkAutoPre.Checked = profile.AutoPreGain;
        double effPre = EqEngine.ComputeEffectivePreGainDb(profile);
        tbPreGain.Enabled = !profile.AutoPreGain;
        tbPreGain.Value = Math.Max(-120, Math.Min(60, (int)Math.Round(effPre * 10.0)));
        lblPreGainVal.Text = string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} dB", effPre);
        chkSoftClip.Checked = profile.SoftLimiter;
        btnAb.Text = profile.Active ? "A/B: 调音生效" : "A/B: 原始直出";
        btnAb.BackColor = profile.Active ? theme.AccentBg : theme.DangerBg;
        btnAb.ForeColor = Color.White;
        suppressEvents = false;
    }

    void MarkCustomAndPush(bool persist) {
        abBypassActive = false;
        profile.Active = true;
        profile.PresetId = 255;
        suppressEvents = true;
        cbPreset.SelectedIndex = -1;
        cbPreset.Invalidate();
        suppressEvents = false;
        RefreshAllUi();
        PushToDriver(persist);
    }

    void PushToDriver(bool persist) {
        int now = Environment.TickCount;
        if (!persist && unchecked(now - lastPushTick) < 25) return;
        lastPushTick = now;
        string err;
        if (EqEngine.TrySetToDriver(profile, persist, out err)) {
            lblStatus.ForeColor = theme.OkText;
            lblStatus.Text = persist
                ? "已实时应用并保存（重启自动生效） | 高音 -" + profile.TweeterTrimDb + " dB"
                : "实时调节中...";
            if (ProfileApplied != null) ProfileApplied(profile.Clone());
        } else {
            lblStatus.ForeColor = theme.WarnText;
            lblStatus.Text = err;
        }
    }

    void OnPresetPicked(object sender, EventArgs e) {
        if (suppressEvents || cbPreset.SelectedIndex < 0) return;
        abBypassActive = false;
        int idx = cbPreset.SelectedIndex;
        if (idx <= 5) {
            profile = EqEngine.BuildPreset((uint)idx);
        } else {
            int cidx = idx - 6;
            if (cidx >= 0 && cidx < customPresets.Count) profile = customPresets[cidx].Clone();
        }
        RefreshAllUi();
        PushToDriver(true);
    }

    void OnSavePreset(object sender, EventArgs e) {
        string name = PromptName("保存自定义调音预设", "请输入预设名称:", "我的调音 " + (customPresets.Count + 1));
        if (string.IsNullOrEmpty(name)) return;
        EqProfile copy = profile.Clone();
        copy.Name = name;
        copy.PresetId = 255;
        int existing = customPresets.FindIndex(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) customPresets[existing] = copy;
        else customPresets.Add(copy);
        EqEngine.SaveCustomPresets(customPresets);
        RebuildPresetCombo();
        suppressEvents = true;
        cbPreset.SelectedIndex = 6 + (existing >= 0 ? existing : customPresets.Count - 1);
        cbPreset.Invalidate();
        suppressEvents = false;
        PushToDriver(true);
    }

    void OnDeletePreset(object sender, EventArgs e) {
        int idx = cbPreset.SelectedIndex;
        if (idx < 6) {
            MessageBox.Show(this, "内置预设不可删除，仅可删除自定义预设。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int cidx = idx - 6;
        if (cidx >= 0 && cidx < customPresets.Count) {
            customPresets.RemoveAt(cidx);
            EqEngine.SaveCustomPresets(customPresets);
            RebuildPresetCombo();
        }
    }

    void OnImportApo(object sender, EventArgs e) {
        using (var ofd = new OpenFileDialog { Title = "导入 EqualizerAPO / AutoEQ 配置文件", Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*" }) {
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            try {
                string txt = File.ReadAllText(ofd.FileName, Encoding.UTF8);
                profile = EqEngine.ImportEqualizerApo(txt, Path.GetFileNameWithoutExtension(ofd.FileName));
                abBypassActive = false;
                RebuildPresetCombo();
                RefreshAllUi();
                PushToDriver(true);
            } catch (Exception ex) {
                MessageBox.Show(this, "导入失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    void OnExportApo(object sender, EventArgs e) {
        using (var sfd = new SaveFileDialog { Title = "导出 EqualizerAPO / AutoEQ 配置", Filter = "Text Files (*.txt)|*.txt", FileName = "Sheng_Speaker_EQ.txt" }) {
            if (sfd.ShowDialog(this) != DialogResult.OK) return;
            try {
                File.WriteAllText(sfd.FileName, EqEngine.ExportEqualizerApo(profile), Encoding.UTF8);
                lblStatus.ForeColor = theme.OkText;
                lblStatus.Text = "已导出配置至 " + sfd.FileName;
            } catch (Exception ex) {
                MessageBox.Show(this, "导出失败: " + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    void OnReset(object sender, EventArgs e) {
        abBypassActive = false;
        profile = EqEngine.BuildPreset(0);
        RebuildPresetCombo();
        RefreshAllUi();
        PushToDriver(true);
    }

    void OnToggleAb(object sender, EventArgs e) {
        if (!abBypassActive && profile.Active) {
            abBackup = profile.Clone();
            profile.Active = false;
            abBypassActive = true;
        } else {
            if (abBackup != null) profile = abBackup.Clone();
            profile.Active = true;
            abBypassActive = false;
        }
        RefreshAllUi();
        PushToDriver(false);
    }

    string PromptName(string title, string prompt, string defVal) {
        using (var dlg = new Form {
            AutoScaleMode = AutoScaleMode.None,
            Text = title,
            ClientSize = new Size(S(340, uiScale), S(130, uiScale)),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = theme.FormBg,
            ForeColor = theme.TextPrimary,
            Font = Font
        }) {
            var lbl = new Label { Text = prompt, Left = S(14, uiScale), Top = S(14, uiScale), AutoSize = true, ForeColor = theme.TextPrimary };
            var tb = new TextBox { Text = defVal, Left = S(14, uiScale), Top = S(42, uiScale), Width = S(310, uiScale), BackColor = theme.ControlBg, ForeColor = theme.TextPrimary };
            var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Left = S(164, uiScale), Top = S(84, uiScale), Width = S(76, uiScale), Height = S(30, uiScale), FlatStyle = FlatStyle.Flat, BackColor = theme.AccentBg, ForeColor = Color.White };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = S(248, uiScale), Top = S(84, uiScale), Width = S(76, uiScale), Height = S(30, uiScale), FlatStyle = FlatStyle.Flat, BackColor = theme.ButtonBg, ForeColor = theme.TextPrimary };
            dlg.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;
            return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text.Trim() : null;
        }
    }
}

}
