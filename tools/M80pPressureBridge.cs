using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

class ProbePressure {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, [Out] byte[] caps);
    [DllImport("hid.dll", SetLastError=true)] static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] report, int length);

    static void SendPressure(SafeFileHandle handle, int pressure) {
        byte[] report = {0x0B, (byte)pressure, (byte)(pressure >> 8)};
        if (!HidD_SetFeature(handle, report, report.Length)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    static int Main(string[] args) {
        if (args.Length != 1 && args.Length != 2) return 2;
        try {
            bool observe = args.Length == 2 && args[1] == "--observe";
            using (var destination = args.Length == 2 && !observe ? CreateFile(args[1], 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero) : null) {
                if (destination != null) SendPressure(destination, 0);
                try { return Probe(args[0], destination, observe).GetAwaiter().GetResult(); }
                finally { if (destination != null) SendPressure(destination, 0); }
            }
        }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }

    static async Task<int> Probe(string path, SafeFileHandle destination, bool observe) {
        using (var handle = CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero)) {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr data;
            if (!HidD_GetPreparsedData(handle, out data)) throw new IOException("HID descriptor unavailable");
            var caps = new byte[64];
            try { if (HidP_GetCaps(data, caps) != 0x110000) throw new IOException("Invalid HID capabilities"); }
            finally { HidD_FreePreparsedData(data); }
            int len = BitConverter.ToUInt16(caps, 4);
            Console.WriteLine("Opened HID usage page={0:X4} usage={1:X4} inputLength={2}", BitConverter.ToUInt16(caps, 2), BitConverter.ToUInt16(caps, 0), len);
            if (len < 3) return 3;
            using (var input = new FileStream(handle, FileAccess.Read, len, true)) {
                var buffer = new byte[len];
                var deadline = Task.Delay(destination == null ? 120000 : -1);
                int lastPressure = -1;
                bool taggedZero = true;
                var refresh = System.Diagnostics.Stopwatch.StartNew();
                int count = 0, maximum = 0;
                int contacts = 0;
                Task interval = observe ? Task.Delay(3000) : deadline;
                while (!deadline.IsCompleted) {
                    var read = input.ReadAsync(buffer, 0, buffer.Length);
                    if (observe) {
                        while (interval.IsCompleted || await Task.WhenAny(read, interval) == interval) {
                            Console.WriteLine("{0:HH:mm:ss} report5={1} nonzero={2} peak={3}", DateTime.Now, count, contacts, maximum);
                            count = contacts = maximum = 0;
                            if (deadline.IsCompleted) return 0;
                            interval = Task.Delay(3000);
                        }
                    } else if (destination == null && await Task.WhenAny(read, deadline) == deadline) break;
                    int bytes = await read;
                    if (bytes == 0) break;
                    if (bytes < 3 || buffer[0] != 5) continue;
                    int pressure = buffer[1] | buffer[2] << 8;
                    if (pressure > 8191) continue;
                    if (destination != null) {
                        if (pressure != lastPressure || (refresh.ElapsedMilliseconds >= 50 && (pressure != 0 || taggedZero))) {
                            if (pressure == 0 && taggedZero) {
                                // Feature 0x0B reserves 0 for shutdown. Mark an actual BLE hover sample.
                                try { SendPressure(destination, 0x2000); }
                                catch (Win32Exception) {
                                    // Drivers before 2.3.0.13 accept only 13-bit pressures.
                                    SendPressure(destination, 0);
                                    taggedZero = false;
                                }
                            } else { SendPressure(destination, pressure); }
                            lastPressure = pressure;
                            refresh.Restart();
                        }
                        continue;
                    }
                    ++count;
                    maximum = Math.Max(maximum, pressure);
                    if (observe) { if (pressure > 0) ++contacts; continue; }
                    if (pressure == 0 && maximum > 0) {
                        Console.WriteLine("Pressure and release observed: reports={0} max={1}", count, maximum);
                        return 0;
                    }
                }
                Console.WriteLine("Capture ended: report5={0} maximum={1}", count, maximum);
            }
        }
        return 4;
    }
}
