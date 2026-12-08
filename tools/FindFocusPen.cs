using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Foundation;

class FindFocusPen {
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

    static async Task<int> DockChanged(ulong? preferred) {
        if (preferred.HasValue) {
            // The configured battery address is a public address for this pen.
            return await OpenPen(preferred.Value, BluetoothAddressType.Public, true);
        }
        var pens = await ScanNamed(5000);
        if (pens.Count == 0) return 2;
        if (pens.Count > 1) return 7;
        return await OpenPen(pens[0].Key, pens[0].Value, true);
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
            return await OpenPen(address, type, false);
            } finally { scan.Stop(); }
    }

    static async Task<int> OpenPen(ulong address, BluetoothAddressType type, bool fromDock) {
            using (var pen = await Complete(BluetoothLEDevice.FromBluetoothAddressAsync(address, type))) {
                if (pen == null) { Console.WriteLine("BLE endpoint unavailable"); return 3; }
                Console.WriteLine("Endpoint={0} connection={1}", pen.Name, pen.ConnectionStatus);
                if (!string.Equals(pen.Name, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase)) return 4;
                var pairing = pen.DeviceInformation.Pairing;
                if (fromDock && pairing.IsPaired && pen.ConnectionStatus == BluetoothConnectionStatus.Connected) return 0;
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
            return 0;
    }

    static async Task<int> Run(string[] args) {
        if (args.Length >= 1 && args[0] == "--dock-change") {
            if (args.Length == 1) return await DockChanged(null);
            ulong address;
            if (args.Length != 2 || args[1].Length != 12 || !ulong.TryParse(args[1], NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out address)) return 2;
            return await DockChanged(address);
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
