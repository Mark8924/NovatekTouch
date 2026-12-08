using System;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using System.Collections.Generic;
using Windows.Foundation;
using Windows.Storage.Streams;

class ReadPenBattery {
    static Task<T> Result<T>(IAsyncOperation<T> op) {
        var result = new TaskCompletionSource<T>();
        op.Completed = (sender, status) => {
            try { result.TrySetResult(sender.GetResults()); }
            catch (Exception e) { result.TrySetException(e); }
        };
        return result.Task;
    }
    static int Main(string[] args) {
        if (args.Length == 2 && args[1] == "--observe") {
            try { return Observe(Convert.ToUInt64(args[0].Replace(":", ""), 16)).GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
        if (args.Length == 2 && args[1] == "--services") {
            try { return Inspect(Convert.ToUInt64(args[0].Replace(":", ""), 16)).GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
        }
        if (args.Length != 1) return 2;
        try { return Read(Convert.ToUInt64(args[0].Replace(":", ""), 16)).GetAwaiter().GetResult(); }
        catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
    }
    static void Sample(GattCharacteristic c, IBuffer value, string source) {
        using (var r = DataReader.FromBuffer(value)) {
            var bytes = new byte[r.UnconsumedBufferLength];
            r.ReadBytes(bytes);
            Console.WriteLine("{0:HH:mm:ss.fff} {1} {2} {3}", DateTime.Now, c.Uuid.ToString().Substring(4,4), source, BitConverter.ToString(bytes));
        }
    }
    static async Task<int> Observe(ulong address) {
        using (var pen = await Result(BluetoothLEDevice.FromBluetoothAddressAsync(address, BluetoothAddressType.Public))) {
            if (pen == null) return 3;
            var services = await Result(pen.GetGattServicesAsync(BluetoothCacheMode.Uncached));
            var watched = new List<GattCharacteristic>();
            try {
                foreach (var s in services.Services) {
                    var id = s.Uuid.ToString().Substring(4,4);
                    if (id != "180f" && id != "fe10" && id != "fe20") continue;
                    var chars = await Result(s.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
                    foreach (var c in chars.Characteristics) {
                        if ((c.CharacteristicProperties & GattCharacteristicProperties.Notify) == 0) continue;
                        c.ValueChanged += (sender, e) => Sample(sender, e.CharacteristicValue, "notify");
                        var status = await Result(c.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
                        Console.WriteLine("{0} subscribe {1}", c.Uuid, status);
                        watched.Add(c);
                    }
                }
                var end = DateTime.UtcNow.AddMinutes(4);
                while (DateTime.UtcNow < end && watched.Count > 0) {
                    foreach (var c in watched) {
                        var read = await Result(c.ReadValueAsync(BluetoothCacheMode.Uncached));
                        if (read.Status == GattCommunicationStatus.Success) Sample(c, read.Value, "read");
                        else Console.WriteLine("{0:HH:mm:ss} {1} {2}", DateTime.Now,c.Uuid,read.Status);
                    }
                    await Task.Delay(2500);
                }
                return watched.Count > 0 ? 0 : 4;
            } finally { foreach (var s in services.Services) s.Dispose(); }
        }
    }
    static async Task<int> Inspect(ulong address) {
        using (var pen = await Result(BluetoothLEDevice.FromBluetoothAddressAsync(address, BluetoothAddressType.Public))) {
            if (pen == null) return 3;
            var services = await Result(pen.GetGattServicesAsync(BluetoothCacheMode.Uncached));
            Console.WriteLine("Services {0}", services.Status);
            foreach (var service in services.Services) using (service) {
                Console.WriteLine("Service {0}", service.Uuid);
                var chars = await Result(service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
                Console.WriteLine("  {0}", chars.Status);
                foreach (var c in chars.Characteristics) Console.WriteLine("  {0} {1}", c.Uuid, c.CharacteristicProperties);
            }
            return services.Services.Count > 0 ? 0 : 4;
        }
    }
    static async Task<int> Read(ulong address) {
        var serviceId = new Guid("0000180f-0000-1000-8000-00805f9b34fb");
        var levelId = new Guid("00002a19-0000-1000-8000-00805f9b34fb");
        using (var pen = await Result(BluetoothLEDevice.FromBluetoothAddressAsync(address, BluetoothAddressType.Public))) {
            if (pen == null) return 3;
            var services = await Result(pen.GetGattServicesForUuidAsync(serviceId, BluetoothCacheMode.Uncached));
            Console.WriteLine("Battery service: {0}, count={1}", services.Status, services.Services.Count);
            foreach (var service in services.Services) using (service) {
                var chars = await Result(service.GetCharacteristicsForUuidAsync(levelId, BluetoothCacheMode.Uncached));
                foreach (var level in chars.Characteristics) {
                    var read = await Result(level.ReadValueAsync(BluetoothCacheMode.Uncached));
                    Console.WriteLine("Battery read: " + read.Status);
                    if (read.Value == null || read.Value.Length != 1) continue;
                    using (var reader = DataReader.FromBuffer(read.Value)) {
                        Console.WriteLine("{0:HH:mm:ss} live level={1}%", DateTime.Now, reader.ReadByte());
                        return 0;
                    }
                }
            }
        }
        return 4;
    }
}
