using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace BatteryHub.Services;

/// <summary>
/// Reads the standard Bluetooth "Battery Service" (GATT 0x180F) directly. Used for phones and other
/// devices where Windows doesn't show a battery level itself. Results are cached for a few minutes,
/// because every read briefly opens a Bluetooth LE connection.
/// </summary>
public sealed class GattBatteryReader
{
    sealed record Cached(int? Percent, DateTime At);

    readonly Dictionary<ulong, Cached> _cache = new();
    readonly HashSet<ulong> _busy = new();
    static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>Raised (background thread) when a fresh value came in.</summary>
    public event Action? Updated;

    /// <summary>Last known value (null = none / unsupported). Starts a background read when it's stale.</summary>
    public int? Get(ulong address)
    {
        Cached? cached;
        lock (_cache)
        {
            _cache.TryGetValue(address, out cached);
            bool fresh = cached != null && DateTime.Now - cached.At < CacheFor;
            if (!fresh && _busy.Add(address)) _ = RefreshAsync(address);
        }
        return cached?.Percent;
    }

    async Task RefreshAsync(ulong address)
    {
        int? value = null;
        try
        {
            var read = ReadAsync(address);
            if (await Task.WhenAny(read, Task.Delay(Timeout)) == read) value = read.Result;
        }
        catch { }
        lock (_cache)
        {
            _cache.TryGetValue(address, out var old);
            _cache[address] = new Cached(value ?? old?.Percent, DateTime.Now); // keep the old value if a read failed
            _busy.Remove(address);
        }
        if (value != null) Updated?.Invoke();
    }

    public static async Task<int?> ReadAsync(ulong address)
    {
        using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
        if (device == null) return null;

        var services = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) return null;
        try
        {
            var service = services.Services[0];
            var chars = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached);
            if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0) return null;

            var result = await chars.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached);
            if (result.Status != GattCommunicationStatus.Success || result.Value.Length < 1) return null;
            using var reader = DataReader.FromBuffer(result.Value);
            return Math.Clamp((int)reader.ReadByte(), 0, 100);
        }
        finally
        {
            foreach (var s in services.Services) s.Dispose();
        }
    }
}
