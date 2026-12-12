// AudioEqForm.cs - Material 3 (Material You) 10-Band Parametric EQ & Dynamic Equal-Loudness
// Acoustic Control Center for Xiaomi Pad 6S Pro (sheng, QcomAudio v2.4.0.0+ \\.\WinShengAudioEq).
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
    public bool LoudnessEnabled;
    public int LoudnessLevel; // 1..10
    public bool VbassEnabled;
    public int VbassLevel;    // 1..10
    public bool WideEnabled;
    public int WideLevel;     // 1..10
    public EqBand[] Bands;

    public EqProfile() {
        Name = "PixelOS 原厂均衡";
        PresetId = 0;
        Active = true;
        TweeterTrimDb = 6;
        AutoPreGain = true;
        ManualPreGainDb = -1.25;
        SoftLimiter = true;
        LoudnessEnabled = true;
        LoudnessLevel = 7;
        VbassEnabled = true;
        VbassLevel = 5;
        WideEnabled = true;
        WideLevel = 4;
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
        p.LoudnessEnabled = LoudnessEnabled;
        p.LoudnessLevel = LoudnessLevel;
        p.VbassEnabled = VbassEnabled;
        p.VbassLevel = VbassLevel;
        p.WideEnabled = WideEnabled;
        p.WideLevel = WideLevel;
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
    public Color TonalBg, TonalText, LoudCurve;
    public Color DangerBg, OkText, WarnText, RefCurve, MainCurve, BypassCurve;
    public Color BandSelBg, BandSelBorder, BandOnBg, BandOnBorder, BandOffBg, BandOffBorder, NodeText;

    public static EqTheme CreateDark() {
        return new EqTheme {
            IsDark = true,
            FormBg = Color.FromArgb(20, 24, 30),
            TopBg = Color.FromArgb(20, 24, 30),
            PanelBg = Color.FromArgb(28, 33, 42),
            StripBg = Color.FromArgb(20, 24, 30),
            StatusBg = Color.FromArgb(24, 29, 37),
            GraphBgTop = Color.FromArgb(28, 33, 42),
            GraphBgBot = Color.FromArgb(23, 27, 35),
            GraphGrid = Color.FromArgb(42, 50, 62),
            GraphZero = Color.FromArgb(88, 102, 122),
            GraphBorder = Color.FromArgb(50, 60, 74),
            GraphLabel = Color.FromArgb(152, 164, 182),
            TextPrimary = Color.FromArgb(232, 236, 242),
            TextSecondary = Color.FromArgb(174, 184, 200),
            TextMuted = Color.FromArgb(116, 126, 142),
            ControlBg = Color.FromArgb(35, 42, 53),
            ControlBorder = Color.FromArgb(56, 66, 82),
            ButtonBg = Color.FromArgb(35, 42, 53),
            ButtonHover = Color.FromArgb(46, 55, 69),
            AccentBg = Color.FromArgb(37, 118, 210),
            AccentBorder = Color.FromArgb(26, 98, 182),
            AccentText = Color.FromArgb(120, 178, 245),
            TonalBg = Color.FromArgb(28, 56, 88),
            TonalText = Color.FromArgb(196, 224, 255),
            LoudCurve = Color.FromArgb(72, 182, 168),
            DangerBg = Color.FromArgb(182, 52, 46),
            OkText = Color.FromArgb(124, 198, 144),
            WarnText = Color.FromArgb(236, 134, 126),
            RefCurve = Color.FromArgb(232, 146, 72),
            MainCurve = Color.FromArgb(106, 168, 242),
            BypassCurve = Color.FromArgb(124, 134, 150),
            BandSelBg = Color.FromArgb(28, 56, 88),
            BandSelBorder = Color.FromArgb(106, 168, 242),
            BandOnBg = Color.FromArgb(32, 38, 48),
            BandOnBorder = Color.FromArgb(54, 64, 80),
            BandOffBg = Color.FromArgb(24, 28, 36),
            BandOffBorder = Color.FromArgb(42, 50, 62),
            NodeText = Color.FromArgb(255, 255, 255)
        };
    }

    public static EqTheme CreateLight() {
        // Harmonious Windows 11 Fluent + Clean Soft-Card Light Palette
        return new EqTheme {
            IsDark = false,
            FormBg = Color.FromArgb(243, 245, 248),        // calm neutral cool-white canvas
            TopBg = Color.FromArgb(243, 245, 248),
            PanelBg = Color.FromArgb(255, 255, 255),       // crisp white cards
            StripBg = Color.FromArgb(243, 245, 248),
            StatusBg = Color.FromArgb(238, 241, 246),
            GraphBgTop = Color.FromArgb(255, 255, 255),
            GraphBgBot = Color.FromArgb(249, 250, 253),
            GraphGrid = Color.FromArgb(233, 237, 244),
            GraphZero = Color.FromArgb(174, 184, 198),
            GraphBorder = Color.FromArgb(222, 228, 236),
            GraphLabel = Color.FromArgb(104, 114, 130),
            TextPrimary = Color.FromArgb(28, 33, 40),
            TextSecondary = Color.FromArgb(82, 92, 106),
            TextMuted = Color.FromArgb(136, 145, 158),
            ControlBg = Color.FromArgb(247, 249, 252),
            ControlBorder = Color.FromArgb(218, 224, 233),
            ButtonBg = Color.FromArgb(255, 255, 255),      // clean airy white secondary buttons
            ButtonHover = Color.FromArgb(238, 243, 249),
            AccentBg = Color.FromArgb(15, 108, 189),       // calm Fluent Blue (#0F6CBD)
            AccentBorder = Color.FromArgb(11, 88, 156),
            AccentText = Color.FromArgb(15, 108, 189),
            TonalBg = Color.FromArgb(235, 243, 252),       // gentle tonal selection tint
            TonalText = Color.FromArgb(12, 74, 132),
            LoudCurve = Color.FromArgb(14, 138, 125),      // calm refined teal for live loudness
            DangerBg = Color.FromArgb(186, 48, 42),
            OkText = Color.FromArgb(22, 122, 62),
            WarnText = Color.FromArgb(186, 48, 42),
            RefCurve = Color.FromArgb(216, 120, 28),
            MainCurve = Color.FromArgb(15, 108, 189),
            BypassCurve = Color.FromArgb(152, 162, 176),
            BandSelBg = Color.FromArgb(235, 243, 252),
            BandSelBorder = Color.FromArgb(15, 108, 189),
            BandOnBg = Color.FromArgb(255, 255, 255),
            BandOnBorder = Color.FromArgb(218, 224, 233),
            BandOffBg = Color.FromArgb(247, 249, 252),
            BandOffBorder = Color.FromArgb(228, 233, 240),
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
    public const uint FlagLoudness = 0x00000004U;
    public const uint FlagVbass = 0x00000100U;
    public const uint FlagWide = 0x00010000U;
    public const uint IoctlGetEq = 0x00222004U;
    public const uint IoctlSetEq = 0x00222008U;
    public const uint IoctlResetEq = 0x0022200CU;
    public const uint IoctlGetVol = 0x00222010U;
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

    // Mirrors qcomaud_spk_eq_loudness_factor_q12 exactly (Huawei 5-tier -31/-18/-10/-3.5/0 dB curve)
    public static double ComputeLoudnessFactor(double volDb) {
        if (volDb <= -31.0) return 1.0;
        if (volDb >= 0.0) return 0.05;
        if (volDb < -18.0) return 1.0 - (volDb + 31.0) * (1.0 - 0.85) / 13.0;
        if (volDb < -10.0) return 0.85 - (volDb + 18.0) * (0.85 - 0.58) / 8.0;
        if (volDb < -3.5) return 0.58 - (volDb + 10.0) * (0.58 - 0.22) / 6.5;
        return 0.22 - (volDb + 3.5) * (0.22 - 0.05) / 3.5;
    }

    static void EvalBiquadComplex(double b0, double b1, double b2, double a1, double a2, double freqHz, out double re, out double im) {
        double w = 2.0 * Math.PI * freqHz / SampleRate;
        double cw = Math.Cos(w), sw = Math.Sin(w);
        double c2w = Math.Cos(2.0 * w), s2w = Math.Sin(2.0 * w);
        double nr = b0 + b1 * cw + b2 * c2w;
        double ni = -(b1 * sw + b2 * s2w);
        double dr = 1.0 + a1 * cw + a2 * c2w;
        double di = -(a1 * sw + a2 * s2w);
        double denom = Math.Max(1e-24, dr * dr + di * di);
        re = (nr * dr + ni * di) / denom;
        im = (ni * dr - nr * di) / denom;
    }

    // Exact frequency response delta of the kernel Equal-Loudness parallel bank at live volDb
    public static double EvalLoudnessDeltaDb(EqProfile p, double freqHz, double volDb) {
        if (p == null || !p.Active || !p.LoudnessEnabled || p.LoudnessLevel <= 0) return 0.0;
        double comp = ComputeLoudnessFactor(volDb);
        double lvl = Math.Max(1, Math.Min(10, p.LoudnessLevel)) / 10.0;
        double gLow = 1.45 * comp * lvl;
        double gMid = -(0.08 + (1.0 - comp) * 0.23) * lvl;
        double gAir = 0.41 * comp * lvl;

        double rL, iL, rM, iM, rA, iA;
        EvalBiquadComplex(1304826.0 / QScale, 0.0, -1304826.0 / QScale, -265799241.0 / QScale, 131608076.0 / QScale, freqHz, out rL, out iL);
        EvalBiquadComplex(4473174.0 / QScale, 0.0, -4473174.0 / QScale, -258741604.0 / QScale, 125271380.0 / QScale, freqHz, out rM, out iM);
        EvalBiquadComplex(87466115.0 / QScale, -87466115.0 / QScale, 0.0, -40714503.0 / QScale, 0.0, freqHz, out rA, out iA);

        double totRe = 1.0 + gLow * rL + gMid * rM + gAir * rA;
        double totIm = gLow * iL + gMid * iM + gAir * iA;
        double mag2 = totRe * totRe + totIm * totIm;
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
            if (p.LoudnessEnabled) {
                uint lv = (uint)Math.Max(1, Math.Min(10, p.LoudnessLevel));
                flags |= FlagLoudness | ((lv & 0xFU) << 4);
            }
            if (p.VbassEnabled) {
                uint vv = (uint)Math.Max(1, Math.Min(10, p.VbassLevel));
                flags |= FlagVbass | ((vv & 0xFU) << 12);
            }
            if (p.WideEnabled) {
                uint wv = (uint)Math.Max(1, Math.Min(10, p.WideLevel));
                flags |= FlagWide | ((wv & 0xFU) << 20);
            }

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
            p.LoudnessEnabled = ((flags & FlagLoudness) != 0U);
            int ld = (int)((flags >> 4) & 0xFU);
            p.LoudnessLevel = (ld >= 1 && ld <= 10) ? ld : 7;
            p.VbassEnabled = ((flags & FlagVbass) != 0U);
            int vb = (int)((flags >> 12) & 0xFU);
            p.VbassLevel = (vb >= 1 && vb <= 10) ? vb : 5;
            p.WideEnabled = ((flags & FlagWide) != 0U);
            int wd = (int)((flags >> 20) & 0xFU);
            p.WideLevel = (wd >= 1 && wd <= 10) ? wd : 4;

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

    public static bool TryGetLiveVolumeDb(out double volDb) {
        volDb = -16.0;
        IntPtr h = CreateFile(@"\\.\WinShengAudioEq", GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0U, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        try {
            byte[] outBuf = new byte[4];
            int ret = 0;
            if (!DeviceIoControl(h, IoctlGetVol, null, 0, outBuf, outBuf.Length, out ret, IntPtr.Zero) || ret < 4) {
                return false;
            }
            int fixedDb = BitConverter.ToInt32(outBuf, 0);
            volDb = fixedDb / 65536.0;
            return true;
        } finally {
            CloseHandle(h);
        }
    }

    public static bool TryGetFromDriver(out EqProfile profile, out string err) {
        profile = null;
        err = null;
        IntPtr h = CreateFile(@"\\.\WinShengAudioEq", GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0U, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) {
            err = "未检测到 QcomAudio v2.3.9+ 实时调音接口（code=" + Marshal.GetLastWin32Error() + "）";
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
            err = "未检测到 QcomAudio v2.3.9+ 实时调音接口（请先升级驱动）";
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
            case 0: return "PixelOS 原厂均衡 + 等响";
            case 1: return "流行人声";
            case 2: return "音游清脆";
            case 3: return "影院低音";
            case 4: return "柔和护耳";
            case 5: return "原始直出 (Bypass)";
            case 6: return "Hi-Fi 音响等响";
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
                p.LoudnessEnabled = true; p.LoudnessLevel = 7;
                p.VbassEnabled = true; p.VbassLevel = 5;
                p.WideEnabled = true; p.WideLevel = 4;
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
                p.LoudnessEnabled = true; p.LoudnessLevel = 6;
                p.VbassEnabled = true; p.VbassLevel = 3;
                p.WideEnabled = true; p.WideLevel = 3;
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
                p.LoudnessEnabled = true; p.LoudnessLevel = 5;
                p.VbassEnabled = false; p.VbassLevel = 3;
                p.WideEnabled = false; p.WideLevel = 2;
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
                p.LoudnessEnabled = true; p.LoudnessLevel = 8;
                p.VbassEnabled = true; p.VbassLevel = 8;
                p.WideEnabled = true; p.WideLevel = 7;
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
                p.LoudnessEnabled = true; p.LoudnessLevel = 7;
                p.VbassEnabled = true; p.VbassLevel = 4;
                p.WideEnabled = true; p.WideLevel = 3;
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
            case 6:
                // Hi-Fi Bookshelf Speaker Equal-Loudness Preset (Huawei-inspired flagship tablet tuning)
                p.TweeterTrimDb = 6;
                p.LoudnessEnabled = true; p.LoudnessLevel = 9;
                p.VbassEnabled = true; p.VbassLevel = 7;
                p.WideEnabled = true; p.WideLevel = 6;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    62,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   135,  3.2, 0.85),
                    new EqBand(EqFilterType.Peaking,   true,   220,  1.8, 1.00),
                    new EqBand(EqFilterType.Peaking,   true,   540, -5.5, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  1600,  1.2, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  4800, -2.8, 1.45),
                    new EqBand(EqFilterType.Peaking,   true,  8800, -4.5, 1.50),
                    new EqBand(EqFilterType.HighShelf, true,  8200, -5.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            default:
                p = BuildPreset(0);
                p.PresetId = 5;
                p.Name = GetPresetNameById(5);
                p.Active = false;
                p.TweeterTrimDb = 0;
                p.LoudnessEnabled = false;
                p.VbassEnabled = false;
                p.WideEnabled = false;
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
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "# Loudness={0}:{1} VirtualBass={2}:{3} Soundstage={4}:{5}",
            p.LoudnessEnabled ? 1 : 0, p.LoudnessLevel, p.VbassEnabled ? 1 : 0, p.VbassLevel, p.WideEnabled ? 1 : 0, p.WideLevel));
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

    // Default to Light Mode (Material 3 Light) unless user explicitly saved dark mode.
    public static bool LoadDarkThemePreference() {
        try {
            string p = Path.Combine(GetUserDir(), "audio_eq_theme.txt");
            if (File.Exists(p)) {
                string s = File.ReadAllText(p, Encoding.UTF8).Trim().ToLowerInvariant();
                if (s == "dark") return true;
                if (s == "light") return false;
            }
        } catch {}
        return false;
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
                if (parts.Length >= 17) {
                    string[] ep = parts[16].Split(',');
                    if (ep.Length >= 6) {
                        p.LoudnessEnabled = (ep[0] == "1");
                        int.TryParse(ep[1], out p.LoudnessLevel);
                        p.VbassEnabled = (ep[2] == "1");
                        int.TryParse(ep[3], out p.VbassLevel);
                        p.WideEnabled = (ep[4] == "1");
                        int.TryParse(ep[5], out p.WideLevel);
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
            sb.Append('|')
              .Append(p.LoudnessEnabled ? "1" : "0").Append(',').Append(p.LoudnessLevel).Append(',')
              .Append(p.VbassEnabled ? "1" : "0").Append(',').Append(p.VbassLevel).Append(',')
              .Append(p.WideEnabled ? "1" : "0").Append(',').Append(p.WideLevel);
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

    const int TabletFlags = 0x00000001 | 0x00000008 | 0x00000010 | 0x00010000 | 0x01000000;

    public static void EnableDirectTouch(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return;
        try { SetProp(hwnd, "MicrosoftTabletPenServiceProperty", new IntPtr(TabletFlags)); } catch {}
        try {
            var cfg = new GESTURECONFIG[] {
                new GESTURECONFIG { dwID = 0, dwWant = 0, dwBlock = 1 }
            };
            SetGestureConfig(hwnd, 0U, (uint)cfg.Length, cfg, Marshal.SizeOf(typeof(GESTURECONFIG)));
        } catch {}
    }

    public static GraphicsPath BuildRoundRect(RectangleF r, float radius) {
        var path = new GraphicsPath();
        float d = radius * 2f;
        if (d > r.Width) d = r.Width;
        if (d > r.Height) d = r.Height;
        if (d <= 0.5f) {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180f, 90f);
        path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
        path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}

public class M3CardPanel : Panel {
    public EqTheme Theme;
    readonly float uiScale;
    public float CornerRadius = 9f;

    public M3CardPanel(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e) {
        EqTheme th = Theme ?? EqTheme.CreateLight();
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var canvas = new SolidBrush(th.FormBg)) {
            g.FillRectangle(canvas, ClientRectangle);
        }
        RectangleF r = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1.5f), Math.Max(1f, Height - 1.5f));
        using (var path = TouchInputHelper.BuildRoundRect(r, CornerRadius * uiScale)) {
            using (var fill = new SolidBrush(th.PanelBg)) g.FillPath(fill, path);
            using (var pen = new Pen(th.ControlBorder, 1f)) g.DrawPath(pen, path);
        }
    }
}

public class RoundedFieldHost : Panel {
    public EqTheme Theme;
    readonly float uiScale;

    public RoundedFieldHost(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e) {
        EqTheme th = Theme ?? EqTheme.CreateLight();
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentBg = (Parent != null) ? Parent.BackColor : th.PanelBg;
        using (var bg = new SolidBrush(parentBg)) g.FillRectangle(bg, ClientRectangle);
        RectangleF r = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1.5f), Math.Max(1f, Height - 1.5f));
        using (var path = TouchInputHelper.BuildRoundRect(r, 6.5f * uiScale)) {
            using (var fill = new SolidBrush(th.ControlBg)) g.FillPath(fill, path);
            using (var pen = new Pen(th.ControlBorder, 1f)) g.DrawPath(pen, path);
        }
    }
}

public class M3PillButton : Control {
    public EqTheme Theme;
    public bool FilledPrimary;
    public bool FilledDanger;
    public bool TonalActive;
    public bool MutedStyle;
    public int VectorIcon; // 0 = none, 1 = crisp sun (switch to light), 2 = crisp crescent moon (switch to dark)
    public bool PillShape = false;
    public float CustomRadius = 7f;
    readonly float uiScale;
    bool hovering;
    bool pressing;

    public M3PillButton(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; pressing = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { pressing = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressing = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e) {
        EqTheme th = Theme ?? EqTheme.CreateLight();
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentBg = (Parent != null) ? Parent.BackColor : th.FormBg;
        using (var bg = new SolidBrush(parentBg)) g.FillRectangle(bg, ClientRectangle);

        Color fill, fg, border;
        if (!Enabled) {
            fill = th.BandOffBg; fg = th.TextMuted; border = th.BandOffBorder;
        } else if (FilledDanger) {
            fill = pressing ? ControlPaint.Dark(th.DangerBg, 0.1f) : th.DangerBg;
            fg = Color.White; border = fill;
        } else if (FilledPrimary) {
            fill = pressing ? th.AccentBorder : (hovering ? ControlPaint.Light(th.AccentBg, 0.08f) : th.AccentBg);
            fg = Color.White; border = fill;
        } else if (TonalActive) {
            fill = pressing ? ControlPaint.Dark(th.TonalBg, 0.05f) : th.TonalBg;
            fg = th.TonalText; border = th.AccentBg;
        } else if (MutedStyle) {
            fill = hovering ? th.ButtonHover : th.BandOffBg;
            fg = th.TextMuted; border = th.BandOffBorder;
        } else {
            fill = pressing ? th.ButtonHover : (hovering ? th.ButtonHover : th.ButtonBg);
            fg = th.TextPrimary; border = th.ControlBorder;
        }

        RectangleF r = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1.5f), Math.Max(1f, Height - 1.5f));
        float rad = PillShape ? (r.Height * 0.5f) : (CustomRadius * uiScale);
        using (var path = TouchInputHelper.BuildRoundRect(r, rad)) {
            using (var br = new SolidBrush(fill)) g.FillPath(br, path);
            if (!FilledPrimary && !FilledDanger) {
                using (var pen = new Pen(border, TonalActive ? 1.3f : 1f)) g.DrawPath(pen, path);
            }
        }

        TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;
        if (VectorIcon == 1 || VectorIcon == 2) {
            float ic = 11.5f * uiScale;
            float gap = 5f * uiScale;
            Size txtSz = TextRenderer.MeasureText(g, Text ?? "", Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            float totalW = ic + gap + txtSz.Width;
            float startX = (Width - totalW) * 0.5f;
            float cy = Height * 0.5f;
            float cx = startX + ic * 0.5f;
            if (VectorIcon == 1) {
                // Crisp vector Sun icon
                float rCore = ic * 0.25f;
                float rIn = ic * 0.37f;
                float rOut = ic * 0.50f;
                using (var sp = new Pen(fg, Math.Max(1.3f, 1.35f * uiScale))) {
                    sp.StartCap = LineCap.Round;
                    sp.EndCap = LineCap.Round;
                    g.DrawEllipse(sp, cx - rCore, cy - rCore, rCore * 2f, rCore * 2f);
                    for (int k = 0; k < 8; k++) {
                        double a = k * Math.PI / 4.0;
                        float ca = (float)Math.Cos(a), sa = (float)Math.Sin(a);
                        g.DrawLine(sp, cx + ca * rIn, cy + sa * rIn, cx + ca * rOut, cy + sa * rOut);
                    }
                }
            } else {
                // Crisp vector Crescent Moon icon
                float rM = ic * 0.44f;
                using (var mb = new SolidBrush(fg))
                using (var cut = new SolidBrush(fill)) {
                    g.FillEllipse(mb, cx - rM, cy - rM, rM * 2f, rM * 2f);
                    g.FillEllipse(cut, cx - rM * 0.38f, cy - rM * 1.12f, rM * 1.72f, rM * 1.72f);
                }
            }
            Rectangle tr = new Rectangle((int)Math.Round(startX + ic + gap), 0, Math.Max(10, Width - (int)Math.Round(startX + ic + gap)), Height);
            TextRenderer.DrawText(g, Text ?? "", Font, tr, fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        } else {
            TextRenderer.DrawText(g, Text ?? "", Font, ClientRectangle, fg, flags);
        }
    }
}

public class M3Switch : Control {
    bool isChecked;
    public EqTheme Theme;
    readonly float uiScale;
    bool hovering;

    public event EventHandler CheckedChanged;

    public bool Checked {
        get { return isChecked; }
        set {
            if (isChecked != value) {
                isChecked = value;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }
    }

    public M3Switch(float scale, EqTheme theme) {
        uiScale = scale;
        Theme = theme;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }
    protected override void OnClick(EventArgs e) { base.OnClick(e); if (Enabled) Checked = !Checked; }

    protected override void OnPaint(PaintEventArgs e) {
        EqTheme th = Theme ?? EqTheme.CreateLight();
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);

        // Sleek, balanced Windows 11 Fluent toggle proportions (never bulky)
        float trackH = Math.Min(Height - 6f * uiScale, 18.5f * uiScale);
        float trackW = trackH * 1.92f;
        float tx = 1.5f * uiScale;
        float ty = (Height - trackH) * 0.5f;
        RectangleF tr = new RectangleF(tx, ty, trackW, trackH);

        Color trackFill = isChecked
            ? (hovering ? ControlPaint.Light(th.AccentBg, 0.08f) : th.AccentBg)
            : (th.IsDark ? Color.FromArgb(40, 48, 60) : Color.FromArgb(241, 244, 248));
        Color trackBorder = isChecked
            ? trackFill
            : (th.IsDark ? Color.FromArgb(108, 120, 138) : Color.FromArgb(148, 158, 174));
        using (var path = TouchInputHelper.BuildRoundRect(tr, trackH * 0.5f)) {
            using (var br = new SolidBrush(trackFill)) g.FillPath(br, path);
            using (var pen = new Pen(trackBorder, 1.15f * uiScale)) g.DrawPath(pen, path);
        }

        float thumbD = trackH * (isChecked ? 0.68f : 0.60f);
        float thumbCx = isChecked ? (tx + trackW - trackH * 0.5f) : (tx + trackH * 0.5f);
        float thumbCy = ty + trackH * 0.5f;
        Color thumbCol = isChecked ? Color.White : (th.IsDark ? Color.FromArgb(164, 174, 190) : Color.FromArgb(110, 120, 136));
        using (var tb = new SolidBrush(thumbCol)) {
            g.FillEllipse(tb, thumbCx - thumbD * 0.5f, thumbCy - thumbD * 0.5f, thumbD, thumbD);
        }

        if (!string.IsNullOrEmpty(Text)) {
            int textX = (int)Math.Ceiling(tx + trackW + 8f * uiScale);
            Rectangle textRect = new Rectangle(textX, 0, Math.Max(10, Width - textX), Height);
            TextRenderer.DrawText(g, Text, Font, textRect, Enabled ? th.TextPrimary : th.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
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

    float PadX() { return 11f * uiScale; }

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
        if (dragging && Capture && Enabled) UpdateFromX(e.X);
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
        EqTheme th = Theme ?? EqTheme.CreateLight();
        using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, ClientRectangle);

        float pad = PadX();
        float cy = Height * 0.5f;
        float inactiveH = Math.Max(3f, 3.4f * uiScale);
        float activeH = Math.Max(3.5f, 4.0f * uiScale);
        float x0 = pad;
        float x1 = Math.Max(x0 + 4f, Width - pad);
        float vx = ValToX(val);

        Color trackCol = th.IsDark ? Color.FromArgb(54, 64, 80) : Color.FromArgb(220, 226, 236);
        Color fillCol = Enabled ? th.MainCurve : th.ControlBorder;

        using (var tp = new Pen(trackCol, inactiveH)) {
            tp.StartCap = LineCap.Round;
            tp.EndCap = LineCap.Round;
            g.DrawLine(tp, x0, cy, x1, cy);
        }

        float fx0 = CenterOrigin ? ValToX(0) : x0;
        if (Math.Abs(vx - fx0) >= 1f) {
            using (var fp = new Pen(fillCol, activeH)) {
                fp.StartCap = LineCap.Round;
                fp.EndCap = LineCap.Round;
                g.DrawLine(fp, Math.Min(fx0, vx), cy, Math.Max(fx0, vx), cy);
            }
        }

        if (CenterOrigin && minVal < 0 && maxVal > 0) {
            float zx = ValToX(0);
            using (var zp = new Pen(th.ControlBorder, 1.2f)) {
                g.DrawLine(zp, zx, cy - 6f * uiScale, zx, cy + 6f * uiScale);
            }
        }

        // Refined Fluent circular thumb: crisp white cap with accent center dot
        float r = (dragging ? 8.0f : (hovering ? 7.4f : 6.8f)) * uiScale;
        if ((dragging || hovering) && Enabled) {
            using (var halo = new SolidBrush(Color.FromArgb(dragging ? 42 : 22, fillCol))) {
                float hr = r + 4.5f * uiScale;
                g.FillEllipse(halo, vx - hr, cy - hr, hr * 2f, hr * 2f);
            }
        }
        using (var outer = new SolidBrush(th.PanelBg))
        using (var border = new Pen(Enabled ? th.ControlBorder : trackCol, 1.2f * uiScale)) {
            g.FillEllipse(outer, vx - r, cy - r, r * 2f, r * 2f);
            g.DrawEllipse(border, vx - r, cy - r, r * 2f, r * 2f);
        }
        float ir = r * (dragging ? 0.62f : 0.54f);
        using (var dot = new SolidBrush(Enabled ? fillCol : trackCol)) {
            g.FillEllipse(dot, vx - ir, cy - ir, ir * 2f, ir * 2f);
        }
    }
}

public class EqGraphControl : Control {
    public EqProfile Profile;
    public EqProfile ReferenceProfile;
    public EqTheme Theme;
    public bool ShowReference = true;
    public double LiveVolumeDb = -16.0;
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
        Color.FromArgb(217, 48, 37),   Color.FromArgb(232, 113, 10),
        Color.FromArgb(242, 153, 0),   Color.FromArgb(24, 128, 56),
        Color.FromArgb(0, 137, 123),   Color.FromArgb(11, 87, 208),
        Color.FromArgb(63, 81, 181),   Color.FromArgb(147, 52, 230),
        Color.FromArgb(208, 24, 132),  Color.FromArgb(95, 99, 104)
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
        float mt = 28f * uiScale;
        float mb = 24f * uiScale;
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

        EqTheme th = Theme ?? EqTheme.CreateLight();
        RectangleF r = PlotRect();
        using (var bg = new SolidBrush(th.PanelBg)) g.FillRectangle(bg, ClientRectangle);

        if (Profile != null) {
            double peak = EqEngine.ComputePeakRawDb(Profile);
            double pre = EqEngine.ComputeEffectivePreGainDb(Profile);
            double ld108 = EqEngine.EvalLoudnessDeltaDb(Profile, 108.0, LiveVolumeDb);
            string volTag = (LiveVolumeDb <= -60.0) ? "静音" : string.Format(CultureInfo.InvariantCulture, "音量 {0:0.0} dB", LiveVolumeDb);
            string leftHint = Profile.Active && Profile.LoudnessEnabled
                ? string.Format(CultureInfo.InvariantCulture, "蓝线: 静态 EQ   ·   青线: 实时等响总曲线（{0}，低频 {1:+0.0;-0.0;0.0} dB）", volTag, ld108)
                : "拖拽节点调频点/增益 · 滚轮调 Q · 双击开关";
            string hud = Profile.Active
                ? string.Format(CultureInfo.InvariantCulture, "峰值 {0:+0.0;-0.0;0.0} dB · 前级 {1:+0.0;-0.0;0.0} dB · 高音 -{2} dB", peak, pre, Profile.TweeterTrimDb)
                : "原始直出 Bypass（已关闭全部 EQ 与增强）";
            using (var hf = new Font("Microsoft YaHei UI", 11.2f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var hb = new SolidBrush(th.TextSecondary))
            using (var lb = new SolidBrush(Profile.Active && Profile.LoudnessEnabled ? th.LoudCurve : th.TextMuted)) {
                SizeF szR = g.MeasureString(hud, hf);
                g.DrawString(hud, hf, hb, r.Right - szR.Width, 5f * uiScale);
                SizeF szL = g.MeasureString(leftHint, hf);
                if (r.Left + szL.Width + 12f * uiScale < r.Right - szR.Width) {
                    g.DrawString(leftHint, hf, lb, r.Left, 5f * uiScale);
                }
            }
        }

        // Rounded inner plot box
        using (var plotBg = new LinearGradientBrush(r, th.GraphBgTop, th.GraphBgBot, 90f))
        using (var gridPen = new Pen(th.GraphGrid, 1f))
        using (var zeroPen = new Pen(th.GraphZero, 1.3f))
        using (var labelFont = new Font("Segoe UI", 10.8f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var labelBrush = new SolidBrush(th.GraphLabel)) {
            g.FillRectangle(plotBg, r);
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
                g.DrawString(FreqLabels[i], labelFont, labelBrush, x - sz.Width * 0.5f, r.Bottom + 3f * uiScale);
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
            using (var refPen = new Pen(Color.FromArgb(th.IsDark ? 140 : 165, th.RefCurve), 1.4f * uiScale)) {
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
            using (var br = new SolidBrush(Color.FromArgb(th.IsDark ? 36 : 26, bc))) g.FillPolygon(br, bPts);
            using (var bp = new Pen(Color.FromArgb(165, bc), 1.3f * uiScale)) {
                PointF[] linePts = new PointF[samples + 1];
                Array.Copy(bPts, 1, linePts, 0, samples + 1);
                g.DrawLines(bp, linePts);
            }
        }

        // 3. Static EQ curve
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
        using (var fb = new SolidBrush(Color.FromArgb(th.IsDark ? 28 : 22, mainCol))) g.FillPolygon(fb, fillPts);
        using (var mp = new Pen(mainCol, 2.2f * uiScale)) g.DrawLines(mp, totPts);

        // 4. Live Dynamic Equal-Loudness Combined Response Curve (Teal)
        if (Profile.Active && Profile.LoudnessEnabled) {
            PointF[] ldPts = new PointF[samples + 1];
            for (int i = 0; i <= samples; i++) {
                float x = r.Left + r.Width * i / samples;
                double f = XToFreq(x, r);
                double db = EqEngine.EvalProfileDb(Profile, f, false) + EqEngine.EvalLoudnessDeltaDb(Profile, f, LiveVolumeDb);
                ldPts[i] = new PointF(x, DbToY(db, r));
            }
            using (var glow = new Pen(Color.FromArgb(th.IsDark ? 55 : 40, th.LoudCurve), 5.0f * uiScale)) g.DrawLines(glow, ldPts);
            using (var lp = new Pen(th.LoudCurve, 2.3f * uiScale)) g.DrawLines(lp, ldPts);
        }

        // 5. Band control nodes
        using (var numFont = new Font("Segoe UI", 10.2f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel)) {
            for (int i = 0; i < 10; i++) {
                EqBand b = Profile.Bands[i];
                if (b == null) continue;
                if (!b.Enabled && i != SelectedBand) continue;
                PointF pt = BandNodePos(i, r);
                bool sel = (i == SelectedBand);
                bool hov = (i == hoverBand || i == dragBand);
                float rad = (i == dragBand ? 12.5f : (sel || hov ? 11.2f : 9.4f)) * uiScale;
                Color c = b.Enabled ? BandColors[i % BandColors.Length] : th.TextMuted;
                if (i == dragBand) {
                    using (var halo = new SolidBrush(Color.FromArgb(64, c))) {
                        float hr = rad + 8f * uiScale;
                        g.FillEllipse(halo, pt.X - hr, pt.Y - hr, hr * 2f, hr * 2f);
                    }
                }
                if (sel) {
                    using (var ring = new Pen(th.IsDark ? Color.White : th.TextPrimary, 2.0f * uiScale)) {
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
                float bx = Math.Max(r.Left + 6, Math.Min(r.Right - tsz.Width - 16, pt.X - tsz.Width * 0.5f - 8));
                float by = Math.Max(r.Top + 6, pt.Y - 36f * uiScale);
                RectangleF tipRect = new RectangleF(bx, by, tsz.Width + 14, tsz.Height + 6);
                using (var path = TouchInputHelper.BuildRoundRect(tipRect, 8f * uiScale))
                using (var pbg = new SolidBrush(Color.FromArgb(240, th.PanelBg)))
                using (var pbd = new Pen(th.AccentBg, 1.2f))
                using (var ptx = new SolidBrush(th.TextPrimary)) {
                    g.FillPath(pbg, path);
                    g.DrawPath(pbd, path);
                    g.DrawString(tip, numFont, ptx, bx + 7, by + 3);
                }
            }
        }
        g.ResetClip();
    }
}

public class ThemedPicker : Control {
    public readonly List<string> Items = new List<string>();
    int selectedIndex = -1;
    public EqTheme Theme;
    public string EmptyText = "自定义";
    public event EventHandler SelectedIndexChanged;
    bool hovering;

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
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Click += OnOpenMenu;
    }

    public void UpdateCaption() {
        string label = (selectedIndex >= 0 && selectedIndex < Items.Count) ? Items[selectedIndex] : EmptyText;
        Text = label;
        Invalidate();
    }

    public void ApplyTheme(EqTheme th) {
        Theme = th;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovering = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovering = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e) {
        EqTheme th = Theme ?? EqTheme.CreateLight();
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentBg = (Parent != null) ? Parent.BackColor : th.FormBg;
        using (var bg = new SolidBrush(parentBg)) g.FillRectangle(bg, ClientRectangle);

        RectangleF r = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1.5f), Math.Max(1f, Height - 1.5f));
        float rad = Math.Min(r.Height * 0.28f, Math.Max(6f, r.Height * 0.21f));
        using (var path = TouchInputHelper.BuildRoundRect(r, rad)) {
            using (var fill = new SolidBrush(hovering ? th.ButtonHover : th.PanelBg)) g.FillPath(fill, path);
            using (var pen = new Pen(th.ControlBorder, 1f)) g.DrawPath(pen, path);
        }

        int padL = Math.Max(12, Height / 3);
        int padR = Math.Max(26, Height * 2 / 3);
        Rectangle textRect = new Rectangle(padL, 0, Math.Max(20, Width - padL - padR), Height);
        TextRenderer.DrawText(g, Text ?? EmptyText, Font, textRect, th.TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        float cx = Width - padR * 0.55f;
        float cy = Height * 0.5f;
        float s = Math.Max(4f, Height * 0.14f);
        using (var pen = new Pen(th.TextSecondary, Math.Max(1.6f, Height * 0.055f))) {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            g.DrawLines(pen, new PointF[] {
                new PointF(cx - s, cy - s * 0.45f),
                new PointF(cx, cy + s * 0.55f),
                new PointF(cx + s, cy - s * 0.45f)
            });
        }
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        TouchInputHelper.EnableDirectTouch(Handle);
    }

    void OnOpenMenu(object sender, EventArgs e) {
        if (Items.Count == 0) return;
        EqTheme th = Theme ?? EqTheme.CreateLight();
        var cm = new ContextMenuStrip {
            Font = Font,
            BackColor = th.PanelBg,
            ForeColor = th.TextPrimary,
            ShowImageMargin = false
        };
        for (int i = 0; i < Items.Count; i++) {
            int idx = i;
            var it = new ToolStripMenuItem(Items[i]) {
                BackColor = (idx == selectedIndex) ? th.TonalBg : th.PanelBg,
                ForeColor = (idx == selectedIndex) ? th.TonalText : th.TextPrimary,
                Padding = new Padding(12, 7, 18, 7)
            };
            it.Click += (s, ev) => { SelectedIndex = idx; };
            cm.Items.Add(it);
        }
        cm.Show(this, new Point(0, Height + 2));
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
    double liveVolDb = -16.0;
    EqTheme theme;

    readonly float uiScale;
    readonly TableLayoutPanel topGrid, enhanceGrid, inspGrid, hwGrid, bandStrip;
    readonly M3CardPanel graphCard, enhanceCard, inspCard, hwCard;
    readonly Panel statusPanel, centerWrap;
    readonly Label lblPreset, lblType, lblF, lblG, lblQ, lblHwTitle, lblTweeterVal, lblPreGainVal, lblStatus;
    readonly Label lblEnhTitle, lblLoudVal, lblVbassVal, lblWideVal;
    readonly ThemedPicker cbPreset, cbFilterType;
    readonly M3PillButton btnSavePreset, btnDelPreset, btnImportApo, btnExportApo, btnReset, btnTheme, btnAb;
    readonly EqGraphControl graph;
    readonly M3PillButton[] bandButtons = new M3PillButton[10];

    readonly M3Switch swLoudness, swVbass, swWide, swBandEn, swAutoPre, swSoftClip, swShowRef;
    readonly TouchSlider tbLoudness, tbVbass, tbWide, tbFreq, tbGain, tbQ, tbTweeter, tbPreGain;
    readonly NumericUpDown nudFreq, nudGain, nudQ;
    readonly RoundedFieldHost boxFreq, boxGain, boxQ;
    readonly System.Windows.Forms.Timer volTimer;

    public event Action<EqProfile> ProfileApplied;

    static int S(int v, float s) { return (int)Math.Round(v * s); }

    public AudioEqForm(uint liveDpi) {
        AutoScaleMode = AutoScaleMode.None;
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        float rawScale = Math.Max(1.0f, liveDpi / 96.0f);
        float maxScaleW = Math.Max(0.82f, (wa.Width - 60f) / 1060f);
        float maxScaleH = Math.Max(0.82f, (wa.Height - 60f) / 770f);
        uiScale = Math.Max(0.82f, Math.Min(rawScale, Math.Min(maxScaleW, maxScaleH)));

        theme = EqEngine.LoadDarkThemePreference() ? EqTheme.CreateDark() : EqTheme.CreateLight();
        refPixelOs = EqEngine.BuildPreset(0);
        customPresets = EqEngine.LoadCustomPresets();

        string initErr;
        if (!EqEngine.TryGetFromDriver(out profile, out initErr) || profile == null) {
            profile = EqEngine.BuildPreset(0);
        }
        double probedVol;
        if (EqEngine.TryGetLiveVolumeDb(out probedVol)) liveVolDb = probedVol;

        Text = "小米平板 6S Pro · 声学等响与 10 段参量调音台";
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterScreen;
        int wantW = Math.Min(S(1060, uiScale), Math.Max(780, wa.Width - 40));
        int wantH = Math.Min(S(786, uiScale), Math.Max(600, wa.Height - 40));
        MinimumSize = new Size(Math.Min(S(900, uiScale), wantW), Math.Min(S(620, uiScale), wantH));
        ClientSize = new Size(wantW, wantH);
        Font = new Font("Microsoft YaHei UI", 12.0f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel);
        Padding = new Padding(S(12, uiScale), S(6, uiScale), S(12, uiScale), S(4, uiScale));

        // 1. Unified Top Toolbar
        topGrid = new TableLayoutPanel {
            Dock = DockStyle.Top,
            Height = S(44, uiScale),
            ColumnCount = 9,
            RowCount = 1,
            Padding = new Padding(0, S(4, uiScale), 0, S(6, uiScale))
        };
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(80, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(56, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(84, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(84, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(80, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(78, uiScale)));
        topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(132, uiScale)));

        lblPreset = new Label { Text = "音效预设", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(2, 0, S(8, uiScale), 0) };
        cbPreset = MakePicker();
        btnSavePreset = MakePillBtn("保存预设", false);
        btnDelPreset = MakePillBtn("删除", false);
        btnImportApo = MakePillBtn("导入 APO", false);
        btnExportApo = MakePillBtn("导出 APO", false);
        btnReset = MakePillBtn("恢复默认", false);
        btnTheme = MakePillBtn(theme.IsDark ? "浅色" : "深色", false);
        btnAb = MakePillBtn("A/B 调音生效", true);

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
        statusPanel = new Panel { Dock = DockStyle.Bottom, Height = S(26, uiScale), Margin = new Padding(0, S(6, uiScale), 0, 0) };
        lblStatus = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(S(6, uiScale), 0, S(6, uiScale), 0) };
        statusPanel.Controls.Add(lblStatus);

        // 3. Hardware & Master Card (Bottom)
        hwCard = new M3CardPanel(uiScale, theme) { Dock = DockStyle.Bottom, Height = S(88, uiScale), Padding = new Padding(S(14, uiScale), S(8, uiScale), S(14, uiScale), S(8, uiScale)) };
        hwGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 2 };
        hwGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        hwGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(230, uiScale)));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46f));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(168, uiScale)));
        hwGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54f));

        lblHwTitle = new Label { Text = "高音单元衰减 (TLH/BLH)", AutoSize = true, Anchor = AnchorStyles.Left };
        tbTweeter = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 18, DefaultValue = 6, Margin = new Padding(S(4, uiScale), S(2, uiScale), S(6, uiScale), S(2, uiScale)) };
        lblTweeterVal = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(8, uiScale), 0) };
        swSoftClip = new M3Switch(uiScale, theme) { Text = "防破音软限幅", Dock = DockStyle.Fill };

        swAutoPre = new M3Switch(uiScale, theme) { Text = "自动防削波前级", Dock = DockStyle.Fill };
        tbPreGain = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = -120, Maximum = 60, DefaultValue = 0, CenterOrigin = true, Margin = new Padding(S(4, uiScale), S(2, uiScale), S(6, uiScale), S(2, uiScale)) };
        lblPreGainVal = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(8, uiScale), 0) };
        swShowRef = new M3Switch(uiScale, theme) { Text = "显示 PixelOS 参考虚线", Dock = DockStyle.Fill, Checked = true };

        hwGrid.Controls.Add(lblHwTitle, 0, 0);
        hwGrid.Controls.Add(tbTweeter, 1, 0);
        hwGrid.Controls.Add(lblTweeterVal, 2, 0);
        hwGrid.Controls.Add(swSoftClip, 3, 0);
        hwGrid.Controls.Add(swAutoPre, 0, 1);
        hwGrid.Controls.Add(tbPreGain, 1, 1);
        hwGrid.Controls.Add(lblPreGainVal, 2, 1);
        hwGrid.Controls.Add(swShowRef, 3, 1);
        hwCard.Controls.Add(hwGrid);

        // 4. Band Inspector Card
        inspCard = new M3CardPanel(uiScale, theme) { Dock = DockStyle.Bottom, Height = S(96, uiScale), Padding = new Padding(S(14, uiScale), S(8, uiScale), S(14, uiScale), S(8, uiScale)) };
        inspGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 9, RowCount = 2 };
        inspGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(36, uiScale)));
        inspGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(80, uiScale)));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(76, uiScale)));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        inspGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(76, uiScale)));

        swBandEn = new M3Switch(uiScale, theme) { Text = "启用本段", Dock = DockStyle.Fill };
        lblType = new Label { Text = "滤波器类型", AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(S(10, uiScale), 0, S(6, uiScale), 0) };
        cbFilterType = MakePicker();
        cbFilterType.Items.AddRange(new string[] { "Bypass (直通)", "Peaking (峰值)", "Low-Shelf (低架)", "High-Shelf (高架)", "High-Pass (高通)", "Low-Pass (低通)" });

        lblF = new Label { Text = "频率", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, S(4, uiScale), 0) };
        tbFreq = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, DefaultValue = 566, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudFreq = new NumericUpDown { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, Minimum = 20, Maximum = 20000, Increment = 10 };
        boxFreq = WrapNumeric(nudFreq, S(10, uiScale));

        lblG = new Label { Text = "增益", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(4, uiScale), 0) };
        tbGain = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = -150, Maximum = 150, DefaultValue = 0, CenterOrigin = true, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudGain = new NumericUpDown { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, Minimum = -15, Maximum = 15, DecimalPlaces = 1, Increment = 0.5m };
        boxGain = WrapNumeric(nudGain, S(10, uiScale));

        lblQ = new Label { Text = "Q 值", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(S(4, uiScale), 0, S(4, uiScale), 0) };
        tbQ = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, DefaultValue = 400, Margin = new Padding(2, S(2, uiScale), 4, 2) };
        nudQ = new NumericUpDown { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, Minimum = 0.25m, Maximum = 8.00m, DecimalPlaces = 2, Increment = 0.05m };
        boxQ = WrapNumeric(nudQ, 2);

        inspGrid.Controls.Add(swBandEn, 0, 0);
        inspGrid.SetColumnSpan(swBandEn, 2);
        inspGrid.Controls.Add(lblType, 2, 0);
        inspGrid.SetColumnSpan(lblType, 2);
        inspGrid.Controls.Add(cbFilterType, 4, 0);
        inspGrid.SetColumnSpan(cbFilterType, 3);

        inspGrid.Controls.Add(lblF, 0, 1);
        inspGrid.Controls.Add(tbFreq, 1, 1);
        inspGrid.Controls.Add(boxFreq, 2, 1);
        inspGrid.Controls.Add(lblG, 3, 1);
        inspGrid.Controls.Add(tbGain, 4, 1);
        inspGrid.Controls.Add(boxGain, 5, 1);
        inspGrid.Controls.Add(lblQ, 6, 1);
        inspGrid.Controls.Add(tbQ, 7, 1);
        inspGrid.Controls.Add(boxQ, 8, 1);
        inspCard.Controls.Add(inspGrid);

        // 5. Dynamic Equal-Loudness & Acoustic Enhancement Card
        enhanceCard = new M3CardPanel(uiScale, theme) { Dock = DockStyle.Bottom, Height = S(94, uiScale), Padding = new Padding(S(14, uiScale), S(7, uiScale), S(14, uiScale), S(7, uiScale)) };
        enhanceGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3 };
        enhanceGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(20, uiScale)));
        enhanceGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, S(28, uiScale)));
        enhanceGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        enhanceGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36f));
        enhanceGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        enhanceGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));

        lblEnhTitle = new Label {
            Text = "动态等响与声学增强（随音量自适应 · 内核 DSP）",
            AutoSize = true, Anchor = AnchorStyles.Left,
            Font = new Font("Microsoft YaHei UI", 11.4f * uiScale, FontStyle.Bold, GraphicsUnit.Pixel)
        };
        enhanceGrid.Controls.Add(lblEnhTitle, 0, 0);
        enhanceGrid.SetColumnSpan(lblEnhTitle, 3);

        swLoudness = new M3Switch(uiScale, theme) { Text = "动态等响补偿", Dock = DockStyle.Fill };
        swVbass = new M3Switch(uiScale, theme) { Text = "虚拟低音增强", Dock = DockStyle.Fill };
        swWide = new M3Switch(uiScale, theme) { Text = "横向声场拓宽", Dock = DockStyle.Fill };

        tbLoudness = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 1, Maximum = 10, DefaultValue = 7 };
        tbVbass = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 1, Maximum = 10, DefaultValue = 5 };
        tbWide = new TouchSlider(uiScale, theme) { Dock = DockStyle.Fill, Minimum = 1, Maximum = 10, DefaultValue = 4 };

        lblLoudVal = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(S(6, uiScale), 0, S(12, uiScale), 0) };
        lblVbassVal = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(S(6, uiScale), 0, S(12, uiScale), 0) };
        lblWideVal = new Label { AutoSize = true, Anchor = AnchorStyles.Right, Margin = new Padding(S(6, uiScale), 0, 0, 0) };

        Panel pLoud = MakeSliderRow(tbLoudness, lblLoudVal, S(116, uiScale));
        Panel pVbass = MakeSliderRow(tbVbass, lblVbassVal, S(54, uiScale));
        Panel pWide = MakeSliderRow(tbWide, lblWideVal, S(54, uiScale));

        enhanceGrid.Controls.Add(swLoudness, 0, 1);
        enhanceGrid.Controls.Add(swVbass, 1, 1);
        enhanceGrid.Controls.Add(swWide, 2, 1);
        enhanceGrid.Controls.Add(pLoud, 0, 2);
        enhanceGrid.Controls.Add(pVbass, 1, 2);
        enhanceGrid.Controls.Add(pWide, 2, 2);
        enhanceCard.Controls.Add(enhanceGrid);

        // 6. 10-Band Tonal Chip Strip
        bandStrip = new TableLayoutPanel {
            Dock = DockStyle.Bottom,
            Height = S(54, uiScale),
            ColumnCount = 10,
            RowCount = 1,
            Padding = new Padding(0, S(6, uiScale), 0, S(6, uiScale))
        };
        for (int i = 0; i < 10; i++) {
            bandStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10f));
            int idx = i;
            var btn = new M3PillButton(uiScale, theme) {
                Dock = DockStyle.Fill,
                PillShape = false,
                CustomRadius = 7f,
                Margin = new Padding(S(3, uiScale), 0, S(3, uiScale), 0),
                Font = new Font("Segoe UI", 10.5f * uiScale, FontStyle.Regular, GraphicsUnit.Pixel)
            };
            btn.Click += (s, e) => SelectBand(idx);
            bandButtons[i] = btn;
            bandStrip.Controls.Add(btn, i, 0);
        }

        // 7. Main Frequency Response Graph inside Material 3 Card
        graphCard = new M3CardPanel(uiScale, theme) { Dock = DockStyle.Fill, Padding = new Padding(S(10, uiScale), S(6, uiScale), S(10, uiScale), S(6, uiScale)) };
        graph = new EqGraphControl(uiScale, theme) { Dock = DockStyle.Fill, Profile = profile, ReferenceProfile = refPixelOs, LiveVolumeDb = liveVolDb };
        graphCard.Controls.Add(graph);

        centerWrap = new Panel { Dock = DockStyle.Fill };
        centerWrap.Controls.Add(graphCard);
        centerWrap.Controls.Add(bandStrip);
        centerWrap.Controls.Add(MakeSpacer(S(8, uiScale)));
        centerWrap.Controls.Add(enhanceCard);
        centerWrap.Controls.Add(MakeSpacer(S(8, uiScale)));
        centerWrap.Controls.Add(inspCard);
        centerWrap.Controls.Add(MakeSpacer(S(8, uiScale)));
        centerWrap.Controls.Add(hwCard);

        Controls.Add(centerWrap);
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

        swLoudness.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.LoudnessEnabled = swLoudness.Checked; MarkCustomAndPush(true); } };
        tbLoudness.Scroll += (s, e) => { if (!suppressEvents) { profile.LoudnessLevel = tbLoudness.Value; profile.LoudnessEnabled = true; MarkCustomAndPush(false); } };
        tbLoudness.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };

        swVbass.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.VbassEnabled = swVbass.Checked; MarkCustomAndPush(true); } };
        tbVbass.Scroll += (s, e) => { if (!suppressEvents) { profile.VbassLevel = tbVbass.Value; profile.VbassEnabled = true; MarkCustomAndPush(false); } };
        tbVbass.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };

        swWide.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.WideEnabled = swWide.Checked; MarkCustomAndPush(true); } };
        tbWide.Scroll += (s, e) => { if (!suppressEvents) { profile.WideLevel = tbWide.Value; profile.WideEnabled = true; MarkCustomAndPush(false); } };
        tbWide.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };

        swBandEn.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.Bands[selectedBand].Enabled = swBandEn.Checked; MarkCustomAndPush(true); } };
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
        swAutoPre.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.AutoPreGain = swAutoPre.Checked; MarkCustomAndPush(true); } };
        tbPreGain.Scroll += (s, e) => { if (!suppressEvents) { profile.AutoPreGain = false; profile.ManualPreGainDb = tbPreGain.Value / 10.0; MarkCustomAndPush(false); } };
        tbPreGain.Committed += (s, e) => { if (!suppressEvents) PushToDriver(true); };
        swSoftClip.CheckedChanged += (s, e) => { if (!suppressEvents) { profile.SoftLimiter = swSoftClip.Checked; MarkCustomAndPush(true); } };
        swShowRef.CheckedChanged += (s, e) => { graph.ShowReference = swShowRef.Checked; graph.Invalidate(); };

        volTimer = new System.Windows.Forms.Timer { Interval = 400 };
        volTimer.Tick += (s, e) => PollLiveVolume();
        volTimer.Start();

        RebuildPresetCombo();
        SelectBand(0);
        ApplyTheme();
        RefreshAllUi();
        lblStatus.Text = string.IsNullOrEmpty(initErr) ? @"已实时连接 QcomAudio 内核等响调音引擎 (\\.\WinShengAudioEq)" : ("离线预览: " + initErr);
    }

    protected override void OnFormClosed(FormClosedEventArgs e) {
        if (volTimer != null) { volTimer.Stop(); volTimer.Dispose(); }
        base.OnFormClosed(e);
    }

    void PollLiveVolume() {
        double v;
        if (EqEngine.TryGetLiveVolumeDb(out v) && Math.Abs(v - liveVolDb) >= 0.15) {
            liveVolDb = v;
            graph.LiveVolumeDb = liveVolDb;
            RefreshEnhanceControls();
            graph.Invalidate();
        }
    }

    RoundedFieldHost WrapNumeric(NumericUpDown nud, int rightMargin) {
        var host = new RoundedFieldHost(uiScale, theme) {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Height = S(28, uiScale),
            Padding = new Padding(S(6, uiScale), S(4, uiScale), S(4, uiScale), S(3, uiScale)),
            Margin = new Padding(2, S(6, uiScale), rightMargin, S(2, uiScale))
        };
        host.Controls.Add(nud);
        return host;
    }

    Panel MakeSpacer(int h) {
        return new Panel { Dock = DockStyle.Bottom, Height = h, BackColor = Color.Transparent };
    }

    Panel MakeSliderRow(TouchSlider slider, Label valLabel, int valW) {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, S(8, uiScale), 0) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, valW));
        row.Controls.Add(slider, 0, 0);
        row.Controls.Add(valLabel, 1, 0);
        return row;
    }

    M3PillButton MakePillBtn(string text, bool primary) {
        return new M3PillButton(uiScale, theme) {
            Text = text,
            FilledPrimary = primary,
            Dock = DockStyle.Fill,
            Margin = new Padding(S(3, uiScale), 0, S(3, uiScale), 0)
        };
    }

    ThemedPicker MakePicker() {
        return new ThemedPicker {
            Dock = DockStyle.Fill,
            Margin = new Padding(S(2, uiScale), 0, S(6, uiScale), 0)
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
        topGrid.BackColor = theme.FormBg;
        centerWrap.BackColor = theme.FormBg;
        bandStrip.BackColor = theme.FormBg;
        statusPanel.BackColor = theme.StatusBg;

        foreach (M3CardPanel card in new M3CardPanel[] { graphCard, enhanceCard, inspCard, hwCard }) {
            card.Theme = theme;
            card.BackColor = theme.PanelBg;
            card.Invalidate();
        }
        enhanceGrid.BackColor = theme.PanelBg;
        inspGrid.BackColor = theme.PanelBg;
        hwGrid.BackColor = theme.PanelBg;
        graph.Theme = theme;

        lblPreset.ForeColor = theme.TextSecondary;
        lblType.ForeColor = theme.TextSecondary;
        lblF.ForeColor = theme.TextSecondary;
        lblG.ForeColor = theme.TextSecondary;
        lblQ.ForeColor = theme.TextSecondary;
        lblHwTitle.ForeColor = theme.TextSecondary;
        lblEnhTitle.ForeColor = theme.TextPrimary;
        lblLoudVal.ForeColor = theme.LoudCurve;
        lblVbassVal.ForeColor = theme.AccentText;
        lblWideVal.ForeColor = theme.AccentText;
        lblTweeterVal.ForeColor = theme.AccentText;
        lblPreGainVal.ForeColor = theme.TextSecondary;
        lblStatus.ForeColor = theme.TextSecondary;

        foreach (RoundedFieldHost box in new RoundedFieldHost[] { boxFreq, boxGain, boxQ }) {
            box.Theme = theme;
            box.Invalidate();
        }
        foreach (M3Switch sw in new M3Switch[] { swLoudness, swVbass, swWide, swBandEn, swAutoPre, swSoftClip, swShowRef }) {
            sw.Theme = theme;
            sw.BackColor = theme.PanelBg;
            sw.Invalidate();
        }

        cbPreset.ApplyTheme(theme);
        cbFilterType.ApplyTheme(theme);
        foreach (NumericUpDown nud in new NumericUpDown[] { nudFreq, nudGain, nudQ }) {
            nud.BackColor = theme.ControlBg;
            nud.ForeColor = theme.TextPrimary;
        }
        foreach (TouchSlider tb in new TouchSlider[] { tbLoudness, tbVbass, tbWide, tbFreq, tbGain, tbQ, tbTweeter, tbPreGain }) {
            tb.Theme = theme;
            tb.BackColor = theme.PanelBg;
            tb.Invalidate();
        }
        foreach (M3PillButton b in new M3PillButton[] { btnSavePreset, btnDelPreset, btnImportApo, btnExportApo, btnReset, btnTheme, btnAb }) {
            b.Theme = theme;
            b.Invalidate();
        }
        btnTheme.Text = theme.IsDark ? "浅色" : "深色";
        btnTheme.VectorIcon = theme.IsDark ? 1 : 2;
        btnTheme.Invalidate();

        RefreshBandButtons();
        RefreshEnhanceControls();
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
        cbPreset.Items.Add(EqEngine.GetPresetNameById(6)); // Featured: Hi-Fi 音响等响
        for (uint i = 0; i <= 5; i++) cbPreset.Items.Add(EqEngine.GetPresetNameById(i));
        foreach (EqProfile cp in customPresets) cbPreset.Items.Add("[自定义] " + cp.Name);
        if (profile.PresetId == 6) {
            cbPreset.SelectedIndex = 0;
        } else if (profile.PresetId <= 5) {
            cbPreset.SelectedIndex = 1 + (int)profile.PresetId;
        } else {
            int match = customPresets.FindIndex(x => string.Equals(x.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            cbPreset.SelectedIndex = (match >= 0) ? (7 + match) : -1;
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
        RefreshEnhanceControls();
        RefreshBandControls();
        RefreshBandButtons();
        RefreshHwControls();
        graph.Profile = profile;
        graph.LiveVolumeDb = liveVolDb;
        graph.Invalidate();
    }

    void RefreshEnhanceControls() {
        suppressEvents = true;
        swLoudness.Checked = profile.LoudnessEnabled;
        tbLoudness.Enabled = profile.LoudnessEnabled;
        tbLoudness.Value = Math.Max(1, Math.Min(10, profile.LoudnessLevel));
        double ld108 = EqEngine.EvalLoudnessDeltaDb(profile, 108.0, liveVolDb);
        lblLoudVal.ForeColor = profile.LoudnessEnabled ? theme.LoudCurve : theme.TextMuted;
        lblLoudVal.Text = profile.LoudnessEnabled
            ? string.Format(CultureInfo.InvariantCulture, "{0}/10 ({1:+0.0;-0.0;0.0}dB)", profile.LoudnessLevel, ld108)
            : "已关闭";

        swVbass.Checked = profile.VbassEnabled;
        tbVbass.Enabled = profile.VbassEnabled;
        tbVbass.Value = Math.Max(1, Math.Min(10, profile.VbassLevel));
        lblVbassVal.ForeColor = profile.VbassEnabled ? theme.AccentText : theme.TextMuted;
        lblVbassVal.Text = profile.VbassEnabled ? (profile.VbassLevel + "/10") : "关闭";

        swWide.Checked = profile.WideEnabled;
        tbWide.Enabled = profile.WideEnabled;
        tbWide.Value = Math.Max(1, Math.Min(10, profile.WideLevel));
        lblWideVal.ForeColor = profile.WideEnabled ? theme.AccentText : theme.TextMuted;
        lblWideVal.Text = profile.WideEnabled ? (profile.WideLevel + "/10") : "关闭";
        suppressEvents = false;
    }

    void RefreshBandButtons() {
        for (int i = 0; i < 10; i++) {
            EqBand b = profile.Bands[i];
            string fStr = b.FreqHz >= 1000 ? string.Format(CultureInfo.InvariantCulture, "{0:0.#}k", b.FreqHz / 1000.0) : ((int)b.FreqHz).ToString();
            string gStr = (b.Type == EqFilterType.HighPass) ? "HP" : (b.Type == EqFilterType.LowPass ? "LP" : string.Format(CultureInfo.InvariantCulture, "{0:+0.#;-0.#;0}dB", b.GainDb));
            bandButtons[i].Theme = theme;
            bandButtons[i].Text = string.Format("B{0} {1}\n{2}", i + 1, fStr, b.Enabled ? gStr : "OFF");
            bandButtons[i].TonalActive = (i == selectedBand);
            bandButtons[i].MutedStyle = (!b.Enabled && i != selectedBand);
            bandButtons[i].Enabled = true;
            bandButtons[i].Invalidate();
        }
    }

    void RefreshBandControls() {
        suppressEvents = true;
        EqBand b = profile.Bands[selectedBand];
        swBandEn.Checked = b.Enabled;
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
        swAutoPre.Checked = profile.AutoPreGain;
        double effPre = EqEngine.ComputeEffectivePreGainDb(profile);
        tbPreGain.Enabled = !profile.AutoPreGain;
        tbPreGain.Value = Math.Max(-120, Math.Min(60, (int)Math.Round(effPre * 10.0)));
        lblPreGainVal.Text = string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} dB", effPre);
        swSoftClip.Checked = profile.SoftLimiter;
        btnAb.Text = profile.Active ? "A/B 调音生效" : "A/B 原始直出";
        btnAb.FilledPrimary = profile.Active;
        btnAb.FilledDanger = !profile.Active;
        btnAb.Invalidate();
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
                ? string.Format("已实时应用并保存（重启自动生效） · 等响 {0} · 虚拟低音 {1} · 声场 {2} · 高音 -{3} dB",
                    profile.LoudnessEnabled ? (profile.LoudnessLevel + "/10") : "关",
                    profile.VbassEnabled ? (profile.VbassLevel + "/10") : "关",
                    profile.WideEnabled ? (profile.WideLevel + "/10") : "关",
                    profile.TweeterTrimDb)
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
        if (idx == 0) {
            profile = EqEngine.BuildPreset(6);
        } else if (idx <= 6) {
            profile = EqEngine.BuildPreset((uint)(idx - 1));
        } else {
            int cidx = idx - 7;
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
        cbPreset.SelectedIndex = 7 + (existing >= 0 ? existing : customPresets.Count - 1);
        cbPreset.Invalidate();
        suppressEvents = false;
        PushToDriver(true);
    }

    void OnDeletePreset(object sender, EventArgs e) {
        int idx = cbPreset.SelectedIndex;
        if (idx < 7) {
            MessageBox.Show(this, "内置预设不可删除，仅可删除自定义预设。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        int cidx = idx - 7;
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
