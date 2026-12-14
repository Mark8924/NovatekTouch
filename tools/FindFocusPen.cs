using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Foundation;

class FindFocusPen {
    const string StateSubKey = @"Software\Sheng\PenDock";
    const uint KEY_QUERY_VALUE = 0x0001;
    const uint REG_SZ = 1;
    const int ERROR_SUCCESS = 0;
    const int ERROR_FILE_NOT_FOUND = 2;
    static readonly IntPtr HKEY_CURRENT_USER = new IntPtr(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, out uint type, byte[] data, ref uint cbData);

    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(IntPtr hKey);

    // Status-returning Win32 registry query: distinguishes confirmed key/value absence (ERROR_FILE_NOT_FOUND)
    // from any other Win32 read/close error (which aborts background persistence cleanly).
    static bool TryLoadPersistedPen(out string value) {
        value = null;
        IntPtr hKey = IntPtr.Zero;
        bool ok = false;
        try {
            int rc = RegOpenKeyExW(HKEY_CURRENT_USER, StateSubKey, 0, KEY_QUERY_VALUE, out hKey);
            if (rc == ERROR_FILE_NOT_FOUND) { ok = true; return true; }
            if (rc != ERROR_SUCCESS || hKey == IntPtr.Zero) return false;

            uint type = 0;
            uint cb = 0;
            rc = RegQueryValueExW(hKey, "PenAddress", IntPtr.Zero, out type, null, ref cb);
            if (rc == ERROR_FILE_NOT_FOUND) {
                ok = true;
            } else if (rc == ERROR_SUCCESS && type == REG_SZ) {
                if (cb == 0) {
                    value = "";
                    ok = true;
                } else {
                    var buf = new byte[cb];
                    rc = RegQueryValueExW(hKey, "PenAddress", IntPtr.Zero, out type, buf, ref cb);
                    if (rc == ERROR_FILE_NOT_FOUND) {
                        ok = true;
                    } else if (rc == ERROR_SUCCESS && type == REG_SZ) {
                        int byteLen = (int)Math.Min((uint)buf.Length, cb);
                        value = Encoding.Unicode.GetString(buf, 0, byteLen).TrimEnd('\0');
                        ok = true;
                    }
                }
            }
        } catch {
            ok = false;
        } finally {
            if (hKey != IntPtr.Zero) {
                if (RegCloseKey(hKey) != ERROR_SUCCESS) {
                    value = null;
                    ok = false;
                }
            }
        }
        return ok;
    }

    static bool TryNormalizePenAddress(string raw, out string clean) {
        clean = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (!Regex.IsMatch(trimmed, @"^([0-9A-Fa-f]{12}|[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}|[0-9A-Fa-f]{2}(-[0-9A-Fa-f]{2}){5})$")) {
            return false;
        }
        clean = trimmed.Replace(":", "").Replace("-", "").ToUpperInvariant();
        return clean.Length == 12;
    }

    static string NormalizeForCompare(string raw) {
        string clean;
        if (TryNormalizePenAddress(raw, out clean)) return clean;
        return (raw ?? "").Trim().ToUpperInvariant();
    }

    static void PersistSelectedPen(ulong address, bool overwriteExisting, string expectedPersisted = null) {
        try {
            bool acquired = false;
            using (var mutex = new Mutex(false, @"Local\Sheng.M80p.PenAddressPersist")) {
                try {
                    try {
                        acquired = mutex.WaitOne(3000);
                    } catch (AbandonedMutexException) {
                        acquired = true;
                    }
                    if (!acquired) return;
                    string current;
                    if (!TryLoadPersistedPen(out current)) {
                        // Distinguish registry read failure from confirmed absence: abort persistence so we never overwrite a newer selection.
                        return;
                    }
                    if (!overwriteExisting && !string.IsNullOrWhiteSpace(current)) return;
                    if (expectedPersisted != null &&
                        !string.Equals(NormalizeForCompare(current), NormalizeForCompare(expectedPersisted), StringComparison.OrdinalIgnoreCase)) {
                        // Another manual selection changed PenAddress while background discovery was running; preserve newer choice.
                        return;
                    }
                    using (var k = Registry.CurrentUser.CreateSubKey(StateSubKey)) {
                        if (k != null) {
                            k.SetValue("PenAddress", string.Format(CultureInfo.InvariantCulture, "{0:X12}", address), RegistryValueKind.String);
                        }
                    }
                } finally {
                    if (acquired) {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                }
            }
        } catch { }
    }

    static void TryDisableFocusPenBlePowerManagement() {
        try {
            using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\BTHLEDevice")) {
                if (root == null) return;
                foreach (string dev in root.GetSubKeyNames()) {
                    if (dev.IndexOf("{00001812-", StringComparison.OrdinalIgnoreCase) < 0 ||
                        dev.IndexOf("VID&010022_PID&4D80", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    using (var devKey = root.OpenSubKey(dev, true)) {
                        if (devKey == null) continue;
                        foreach (string inst in devKey.GetSubKeyNames()) {
                            try {
                                using (var dp = devKey.CreateSubKey(inst + @"\Device Parameters")) {
                                    if (dp != null) {
                                        dp.SetValue("EnhancedPowerManagementEnabled", 0, RegistryValueKind.DWord);
                                        dp.SetValue("AllowIdleIrpInD3", 0, RegistryValueKind.DWord);
                                    }
                                }
                            } catch { }
                        }
                    }
                }
            }
        } catch { }
    }

    static Task<T> Complete<T>(IAsyncOperation<T> operation) {
        var completion = new TaskCompletionSource<T>();
        operation.Completed = (sender, status) => {
            try { completion.TrySetResult(sender.GetResults()); }
            catch (Exception e) { completion.TrySetException(e); }
        };
        return completion.Task;
    }
    static int Main(string[] args) {
        try { return Run(args).GetAwaiter().GetResult(); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }

    static async Task<List<KeyValuePair<ulong, BluetoothAddressType>>> ScanNamed(int milliseconds) {
        var candidates = new SortedDictionary<ulong, BluetoothAddressType>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (sender, adv) => {
            if (string.Equals(adv.Advertisement.LocalName, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase)) {
                lock (candidates) candidates[adv.BluetoothAddress] = adv.BluetoothAddressType;
            }
        };
        watcher.Start();
        try { await Task.Delay(milliseconds); }
        finally { watcher.Stop(); }
        lock (candidates) return new List<KeyValuePair<ulong, BluetoothAddressType>>(candidates);
    }

    static async Task<int> SelectPen() {
        Console.WriteLine("Scanning for 20 seconds. Briefly dock and undock your Xiaomi Focus Pen now.");
        var pens = await ScanNamed(20000);
        if (pens.Count == 0) {
            Console.Error.WriteLine("No named Xiaomi Focus Pen found. Check Bluetooth and retry while undocking the pen.");
            return 2;
        }
        for (int i = 0; i < pens.Count; ++i) Console.WriteLine("{0}. Xiaomi Focus Pen  {1:X12}", i + 1, pens[i].Key);
        Console.Write("Enter your pen number (Enter alone cancels): ");
        int index;
        if (!int.TryParse(Console.ReadLine(), out index) || index < 1 || index > pens.Count) return 2;
        return await Connect(pens[index - 1].Key, pens[index - 1].Value);
    }

    static async Task<int> DockChanged(ulong? preferred, bool strictPreferred, string expectedPersisted) {
        // Use the caller's pre-spawn baseline (never a late HKCU read) so a manual selection
        // performed between watcher launch and helper execution is never overwritten by fallback discovery.
        string casExpected = expectedPersisted ?? (preferred.HasValue ? string.Format(CultureInfo.InvariantCulture, "{0:X12}", preferred.Value) : "");
        if (preferred.HasValue) {
            // Try configured public address first; only fall back to discovery scan when not strictly pinned.
            int rc = -1;
            try {
                rc = await OpenPen(preferred.Value, BluetoothAddressType.Public, true, false, null);
            } catch (Exception ex) {
                if (strictPreferred) throw;
                Console.Error.WriteLine("Preferred pen lookup failed (" + ex.Message + "); falling back to discovery scan.");
            }
            if (strictPreferred || rc == 0 || rc == 8) return rc;
        }
        var pens = await ScanNamed(5000);
        if (pens.Count == 0) return 2;
        if (pens.Count > 1) return 7;
        // Fallback discovery connected a different pen; persist via compare-and-swap against pre-spawn baseline.
        return await OpenPen(pens[0].Key, pens[0].Value, true, true, casExpected);
    }

    static async Task<int> Connect(ulong address, BluetoothAddressType type) {
            Console.WriteLine("Waiting for {0:X12}. Dock and undock it again to advertise.", address);
            var seen = new TaskCompletionSource<bool>();
            var scan = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            scan.Received += (sender, adv) => {
                if (adv.BluetoothAddress == address && adv.BluetoothAddressType == type && adv.IsConnectable) seen.TrySetResult(true);
            };
            scan.Start();
            try {
            if (await Task.WhenAny(seen.Task, Task.Delay(120000)) != seen.Task) {
                Console.WriteLine("No connectable advertisement from the target within 120s"); return 2;
            }
            return await OpenPen(address, type, false, true, null);
            } finally { scan.Stop(); }
    }

    static async Task<int> OpenPen(ulong address, BluetoothAddressType type, bool fromDock, bool overwritePersisted, string expectedPersisted) {
            using (var pen = await Complete(BluetoothLEDevice.FromBluetoothAddressAsync(address, type))) {
                if (pen == null) { Console.WriteLine("BLE endpoint unavailable"); return 3; }
                Console.WriteLine("Endpoint={0} connection={1}", pen.Name, pen.ConnectionStatus);
                if (!string.Equals(pen.Name, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase)) return 4;
                var pairing = pen.DeviceInformation.Pairing;
                if (fromDock && pairing.IsPaired && pen.ConnectionStatus == BluetoothConnectionStatus.Connected) {
                    PersistSelectedPen(address, overwritePersisted, expectedPersisted);
                    TryDisableFocusPenBlePowerManagement();
                    return 0;
                }
                var hid = await Complete(pen.GetGattServicesForUuidAsync(new Guid("00001812-0000-1000-8000-00805f9b34fb"), BluetoothCacheMode.Uncached));
                Console.WriteLine("HID query={0} count={1} link={2}", hid.Status, hid.Services.Count, pen.ConnectionStatus);
                try {
                    Console.WriteLine("Paired={0} canPair={1}", pairing.IsPaired, pairing.CanPair);
                    if (!pairing.IsPaired && pairing.CanPair) {
                        if (fromDock && MessageBox.Show(string.Format("要配对附近的 Xiaomi Focus Pen（{0:X12}）吗？", address),
                            "Xiaomi Focus Pen", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 8;
                        var custom = pairing.Custom;
                        custom.PairingRequested += (s, request) => {
                            Console.WriteLine("Pairing ceremony=" + request.PairingKind);
                            if (request.PairingKind == DevicePairingKinds.ConfirmOnly) request.Accept();
                        };
                        var result = await Complete(custom.PairAsync(DevicePairingKinds.ConfirmOnly));
                        Console.WriteLine("Pairing result=" + result.Status);
                        if (result.Status != DevicePairingResultStatus.Paired && result.Status != DevicePairingResultStatus.AlreadyPaired) return 6;
                    } else if (!pairing.IsPaired) return 6;
                    else if (pen.ConnectionStatus != BluetoothConnectionStatus.Connected) return 5;
                } finally {
                    foreach (var service in hid.Services) service.Dispose();
                }
            }
            PersistSelectedPen(address, overwritePersisted, expectedPersisted);
            TryDisableFocusPenBlePowerManagement();
            return 0;
    }

    static async Task<int> Run(string[] args) {
        if (args.Length >= 1 && (args[0] == "--dock-change" || args[0] == "--dock-change-strict")) {
            bool strictPreferred = (args[0] == "--dock-change-strict");
            ulong? preferred = null;
            string expectedPersisted = null;
            int idx = 1;
            if (idx < args.Length && !args[idx].StartsWith("--", StringComparison.Ordinal)) {
                ulong parsed;
                if (args[idx].Length != 12 || !ulong.TryParse(args[idx], NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out parsed)) return 2;
                preferred = parsed;
                idx++;
            }
            while (idx < args.Length) {
                if (args[idx] == "--expected-empty") {
                    expectedPersisted = "";
                    idx++;
                } else if (args[idx] == "--expected" && idx + 1 < args.Length) {
                    ulong expMac;
                    string expVal = args[idx + 1];
                    if (expVal.Length != 12 || !ulong.TryParse(expVal, NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out expMac)) return 2;
                    expectedPersisted = expVal.ToUpperInvariant();
                    idx += 2;
                } else {
                    return 2;
                }
            }
            if (strictPreferred && !preferred.HasValue) return 2;
            return await DockChanged(preferred, strictPreferred, expectedPersisted);
        }
        if (args.Length == 1 && args[0] == "--select") return await SelectPen();
        if (args.Length == 2 && args[0] == "--connect")
            return await Connect(Convert.ToUInt64(args[1].Replace(":", ""), 16), BluetoothAddressType.Public);
        var found = new TaskCompletionSource<BluetoothLEAdvertisementReceivedEventArgs>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (sender, adv) => {
            if (string.Equals(adv.Advertisement.LocalName, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase))
                found.TrySetResult(adv);
        };
        watcher.Start();
        try {
            if (await Task.WhenAny(found.Task, Task.Delay(45000)) != found.Task) {
                Console.WriteLine("No named Focus Pen advertisement within 45s. Watcher=" + watcher.Status);
                return 2;
            }
            var p = await found.Task;
            Console.WriteLine("Focus Pen address={0:X12} type={1} packet={2} RSSI={3}", p.BluetoothAddress, p.BluetoothAddressType, p.AdvertisementType, p.RawSignalStrengthInDBm);
            using (var pen = await Complete(BluetoothLEDevice.FromBluetoothAddressAsync(p.BluetoothAddress, p.BluetoothAddressType))) {
                if (pen == null) { Console.WriteLine("Windows could not resolve the BLE endpoint"); return 3; }
                var pairing = pen.DeviceInformation.Pairing;
                Console.WriteLine("Device={0} paired={1} canPair={2}", pen.Name, pairing.IsPaired, pairing.CanPair);
                if (!pairing.IsPaired && args.Length == 1 && args[0] == "--pair" && pairing.CanPair) {
                    var result = await Complete(pairing.PairAsync());
                    Console.WriteLine("Pairing result=" + result.Status);
                }
            }
        } finally { watcher.Stop(); }
        return 0;
    }
}
