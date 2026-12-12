using System;
using System.IO;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using ShengAudioEq;
using ShengFpsHud;
using ShengGraphicsCompat;

[assembly: SupportedOSPlatform("windows10.0.19041")]

static void Check(bool value, string message)
{
    if (!value) throw new InvalidDataException(message);
}

static void Size(Type owner, string name, int bytes)
{
    var type = owner.GetNestedType(name, BindingFlags.NonPublic);
    Check(type != null && Marshal.SizeOf(type) == bytes, name);
}

Size(typeof(HardwareBackend), "SP_DEVICE_INTERFACE_DATA", 32);
Size(typeof(HardwareBackend), "HIDD_ATTRIBUTES", 12);
Size(typeof(HardwareBackend), "HIDP_CAPS", 64);
Size(typeof(HardwareBackend), "LOGFONTW", 92);
Size(typeof(HardwareBackend), "ICONMETRICSW", 108);
Size(typeof(HardwareBackend), "DEVMODE", 220);
Size(typeof(TelemetryBackend), "FILETIME", 8);
Size(typeof(TelemetryBackend), "MEMORYSTATUSEX", 64);
Size(typeof(TelemetryBackend), "SYSTEM_BATTERY_STATE", 32);
Size(typeof(TelemetryBackend), "MODULEENTRY32W", 1080);

// SHA-256 of SerializeBlob(BuildPreset(id), true) from the legacy AudioEqForm.cs.
string[] expected = [
    "37277BB99CE573543C27F1D8CF956EF3BA4227E97C4FCDDA9D7E4BC21BA9B648",
    "F10F0801805EBB2CF3B85F2B7028E2C7ABDC9CA788505639CD55288A99D34003",
    "0B7B2B58084D07E44732AE7ED946CB7C87D6B731CFAD2D040D9DABE495B0FEA6",
    "6E9E86990AAD9AC9696D5F9A1EEDC6569039B7C3CDE701CAA55B70AF49B522B1",
    "10A33E133A03E22F5F5A8357E9998F75434F47DA1FA03A7BE0B17E6651767C07",
    "8A9397A4522E397DA4CD3A7539DB72A81F51DDE23D4411FA24C04B78D59819D6",
    "3C52E738B289331F5D0C95725A29B3690A8796419D26D68BCEFD7975C7D06D01",
];
for (uint i = 0; i < expected.Length; i++)
{
    var profile = EqEngine.BuildPreset(i);
    byte[] blob = EqEngine.SerializeBlob(profile, true);
    Check(blob.Length == 312 && Convert.ToHexString(SHA256.HashData(blob)) == expected[i], $"preset {i}");
    var decoded = EqEngine.DeserializeBlob(blob);
    Check(decoded.PresetId == i && decoded.Active == (i != 5) && decoded.Bands.Length == 10, "EQ readback");
    blob[8] &= 0xfe;
    Check(blob.AsSpan().SequenceEqual(EqEngine.SerializeBlob(profile, false)), "non-persistent preview");
}
Check(EqEngine.DeserializeBlob(new byte[312]) == null, "bad magic");
Check(EqEngine.DeserializeBlob(new byte[311]) == null, "short payload");
Check((int)CompatMode.DxvkDx9 == 0 && (int)CompatMode.DxvkDx8 == 1 &&
    (int)CompatMode.CncDdraw == 2 && (int)CompatMode.Auto == 3, "game TSV values");

// Feed a deterministic one-second frame window without launching an ETW session.
// Seed the PID cache so the test does not need to open any real process.
var metrics = new TelemetryBackend();
const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
FieldInfo Field(string name) => typeof(TelemetryBackend).GetField(name, instance);
var samples = (IList)Field("samples").GetValue(metrics);
var sampleType = samples.GetType().GetGenericArguments()[0];
long now = Environment.TickCount64;
Field("cachedApiPid").SetValue(metrics, 12345);
Field("cachedApiTick").SetValue(metrics, now);
Field("cachedApiName").SetValue(metrics, "DX12");
for (int i = 0; i < 100; i++)
{
    object sample = Activator.CreateInstance(sampleType);
    sampleType.GetField("Pid").SetValue(sample, 12345);
    sampleType.GetField("App").SetValue(sample, "fixture.exe");
    sampleType.GetField("TickMs").SetValue(sample, now - (99 - i) * 10);
    sampleType.GetField("MsBetween").SetValue(sample, i == 99 ? 40d : 10d);
    sampleType.GetField("MsGpu").SetValue(sample, 5d);
    sampleType.GetField("MsCpu").SetValue(sample, 2d);
    samples.Add(sample);
}
typeof(TelemetryBackend).GetMethod("ComputeMetrics", instance).Invoke(metrics, null);
double Metric(string name) => (double)Field(name).GetValue(metrics);
Check(Math.Abs(Metric("snapFps") - 1000 / 10.3) < 1e-6 && Metric("snapLow1") == 25, "frame percentiles");
Check(Metric("snapGpuMs") == 5 && Metric("snapCpuMs") == 2, "frame processing times");
Check(((Queue<double>)Field("graphHistory").GetValue(metrics)).Count == 48, "frame history size");

string dir = Directory.CreateTempSubdirectory("sheng-check").FullName;
try
{
    string file = Path.Combine(dir, "sample.exe");
    File.Copy(Assembly.GetExecutingAssembly().Location, file);
    Directory.CreateDirectory(Path.Combine(dir, "EasyAntiCheat"));
    var result = PeAnalyzer.Analyze(file);
    Check(result.Arch != PeArch.Unknown && result.HasAntiCheat && result.RecommendedMode() == CompatMode.Auto, "PE inspection");
    string target = Path.Combine(dir, "d3d9.dll");
    File.WriteAllText(target, "replacement");
    File.WriteAllText(target + CompatManager.OrigSuffix, "original");
    File.WriteAllText(Path.Combine(dir, CompatManager.TagFileName), "file=d3d9.dll\n");
    var entry = new GameCompatEntry { ExePath = file };
    CompatManager.SyncEntryDeployState(entry);
    Check(entry.Enabled && CompatManager.Restore(entry, out _) && !entry.Enabled &&
        File.ReadAllText(target) == "original", "game file restoration");
    File.WriteAllText(Path.Combine(dir, CompatManager.TagFileName), "file=sample.exe\n");
    Check(!CompatManager.Restore(entry, out _) && File.Exists(file), "reject unrelated files in deployment tags");
}
finally { Directory.Delete(dir, true); }

Console.WriteLine("Interop layouts, seven QcomAudio payloads, frame metrics, PE guard and restore checks passed.");
