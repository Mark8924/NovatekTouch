using System;
using System.Collections.Generic;
using System.Threading.Tasks;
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

    static async Task<int> SelectPen() {
        var candidates = new SortedDictionary<ulong, BluetoothAddressType>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (sender, adv) => {
            if (string.Equals(adv.Advertisement.LocalName, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase)) {
                lock (candidates) candidates[adv.BluetoothAddress] = adv.BluetoothAddressType;
            }
        };
        Console.WriteLine("Scanning for 20 seconds. Briefly dock and undock your Xiaomi Focus Pen now.");
        watcher.Start();
        try { await Task.Delay(20000); }
        finally { watcher.Stop(); }
        List<KeyValuePair<ulong, BluetoothAddressType>> pens;
        lock (candidates) pens = new List<KeyValuePair<ulong, BluetoothAddressType>>(candidates);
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
            using (var pen = await Complete(BluetoothLEDevice.FromBluetoothAddressAsync(address, type))) {
                if (pen == null) { Console.WriteLine("BLE endpoint unavailable"); return 3; }
                Console.WriteLine("Endpoint={0} connection={1}", pen.Name, pen.ConnectionStatus);
                if (!string.Equals(pen.Name, "Xiaomi Focus Pen", StringComparison.OrdinalIgnoreCase)) return 4;
                var hid = await Complete(pen.GetGattServicesForUuidAsync(new Guid("00001812-0000-1000-8000-00805f9b34fb"), BluetoothCacheMode.Uncached));
                Console.WriteLine("HID query={0} count={1} link={2}", hid.Status, hid.Services.Count, pen.ConnectionStatus);
                try {
                    if (pen.ConnectionStatus != BluetoothConnectionStatus.Connected) return 5;
                    var pairing = pen.DeviceInformation.Pairing;
                    Console.WriteLine("Paired={0} canPair={1}", pairing.IsPaired, pairing.CanPair);
                    if (!pairing.IsPaired && pairing.CanPair) {
                        var custom = pairing.Custom;
                        custom.PairingRequested += (s, request) => {
                            Console.WriteLine("Pairing ceremony=" + request.PairingKind);
                            if (request.PairingKind == DevicePairingKinds.ConfirmOnly) request.Accept();
                        };
                        var result = await Complete(custom.PairAsync(DevicePairingKinds.ConfirmOnly));
                         Console.WriteLine("Pairing result=" + result.Status);
                        if (result.Status != DevicePairingResultStatus.Paired && result.Status != DevicePairingResultStatus.AlreadyPaired) return 6;
                    } else if (!pairing.IsPaired) return 6;
                } finally {
                    foreach (var service in hid.Services) service.Dispose();
                }
            }
            } finally { scan.Stop(); }
            return 0;
    }

    static async Task<int> Run(string[] args) {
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
