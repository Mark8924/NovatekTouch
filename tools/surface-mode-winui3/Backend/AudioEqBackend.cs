using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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
        TweeterTrimDb = 3;
        AutoPreGain = true;
        ManualPreGainDb = -2.70;
        SoftLimiter = true;
        LoudnessEnabled = true;
        LoudnessLevel = 6;
        VbassEnabled = true;
        VbassLevel = 5;
        WideEnabled = true;
        WideLevel = 5;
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
        double gLow = 0.95 * comp * lvl;
        double gMid = -(0.03 + (1.0 - comp) * 0.11) * lvl;
        double gAir = 0.38 * comp * lvl;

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
                // Balanced Hi-Fi / ViPER Clarity default (clear highs, tight punchy bass, natural mids)
                p.TweeterTrimDb = 3;
                p.LoudnessEnabled = true; p.LoudnessLevel = 6;
                p.VbassEnabled = true; p.VbassLevel = 5;
                p.WideEnabled = true; p.WideLevel = 5;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    55,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   125,  2.8, 0.85),
                    new EqBand(EqFilterType.Peaking,   true,   520, -2.4, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  2400,  1.4, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  4800, -2.2, 1.60),
                    new EqBand(EqFilterType.HighShelf, true, 10500,  1.5, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 8000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 1:
                // Vocal clarity
                p.TweeterTrimDb = 3;
                p.LoudnessEnabled = true; p.LoudnessLevel = 5;
                p.VbassEnabled = true; p.VbassLevel = 3;
                p.WideEnabled = true; p.WideLevel = 4;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    65,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   150,  1.5, 0.90),
                    new EqBand(EqFilterType.Peaking,   true,   500, -3.0, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  1800,  2.5, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  3200,  1.8, 1.25),
                    new EqBand(EqFilterType.Peaking,   true,  5200, -2.5, 1.60),
                    new EqBand(EqFilterType.HighShelf, true, 11000,  1.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 8000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 2:
                // Gaming / crisp transients
                p.TweeterTrimDb = 2;
                p.LoudnessEnabled = true; p.LoudnessLevel = 4;
                p.VbassEnabled = false; p.VbassLevel = 3;
                p.WideEnabled = true; p.WideLevel = 5;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    65,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   130,  2.2, 0.95),
                    new EqBand(EqFilterType.Peaking,   true,   500, -2.5, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  2800,  2.5, 1.20),
                    new EqBand(EqFilterType.Peaking,   true,  5500, -1.5, 1.60),
                    new EqBand(EqFilterType.HighShelf, true, 10000,  2.0, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 8000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 3:
                // Cinema / deep immersive bass & wide stage
                p.TweeterTrimDb = 3;
                p.LoudnessEnabled = true; p.LoudnessLevel = 8;
                p.VbassEnabled = true; p.VbassLevel = 8;
                p.WideEnabled = true; p.WideLevel = 8;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    48,  0.0, 0.71),
                    new EqBand(EqFilterType.LowShelf,  true,   130,  4.2, 0.75),
                    new EqBand(EqFilterType.Peaking,   true,   500, -3.0, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  2000,  1.5, 1.05),
                    new EqBand(EqFilterType.Peaking,   true,  4800, -2.5, 1.50),
                    new EqBand(EqFilterType.HighShelf, true, 10000,  1.2, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 8000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 4:
                // Soft / late-night relaxed listening
                p.TweeterTrimDb = 5;
                p.LoudnessEnabled = true; p.LoudnessLevel = 6;
                p.VbassEnabled = true; p.VbassLevel = 4;
                p.WideEnabled = true; p.WideLevel = 3;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    65,  0.0, 0.71),
                    new EqBand(EqFilterType.Peaking,   true,   160,  2.0, 0.90),
                    new EqBand(EqFilterType.Peaking,   true,   520, -3.0, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  4200, -3.0, 1.40),
                    new EqBand(EqFilterType.HighShelf, true,  8000, -2.5, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 2200,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 9000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false,14000,  0.0, 1.00)
                };
                break;
            case 6:
                // Music / ViPER Hi-Fi (punchy natural bass + airy XHiFi clarity + wide soundstage)
                p.TweeterTrimDb = 2;
                p.LoudnessEnabled = true; p.LoudnessLevel = 7;
                p.VbassEnabled = true; p.VbassLevel = 7;
                p.WideEnabled = true; p.WideLevel = 7;
                p.Bands = new EqBand[] {
                    new EqBand(EqFilterType.HighPass,  true,    50,  0.0, 0.71),
                    new EqBand(EqFilterType.LowShelf,  true,   115,  3.5, 0.78),
                    new EqBand(EqFilterType.Peaking,   true,   500, -2.8, 1.15),
                    new EqBand(EqFilterType.Peaking,   true,  2200,  1.8, 1.10),
                    new EqBand(EqFilterType.Peaking,   true,  4800, -2.0, 1.60),
                    new EqBand(EqFilterType.HighShelf, true, 11000,  2.5, 0.75),
                    new EqBand(EqFilterType.Peaking,   false,  250,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 1000,  0.0, 1.00),
                    new EqBand(EqFilterType.Peaking,   false, 8000,  0.0, 1.00),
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

}
