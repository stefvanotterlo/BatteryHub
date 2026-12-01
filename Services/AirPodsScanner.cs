using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace BatteryHub.Services;

public sealed record AirPodsAdvert(
    int Model,
    int? Left, int? Right, int? Case,
    bool LeftCharging, bool RightCharging, bool CaseCharging,
    short Rssi, DateTime Seen)
{
    public bool SameValues(AirPodsAdvert o) =>
        Model == o.Model && Left == o.Left && Right == o.Right && Case == o.Case &&
        LeftCharging == o.LeftCharging && RightCharging == o.RightCharging && CaseCharging == o.CaseCharging;
}

/// <summary>
/// AirPods (and Beats) broadcast their battery levels in Apple "proximity pairing" BLE advertisements.
/// Windows does not show these, so - like PodPilot - we listen for them ourselves.
/// </summary>
public sealed class AirPodsScanner : IDisposable
{
    const ushort AppleCompanyId = 0x004C;
    const byte ProximityPairingType = 0x07;

    readonly BluetoothLEAdvertisementWatcher _watcher = new() { ScanningMode = BluetoothLEScanningMode.Passive };
    readonly object _lock = new();
    readonly Dictionary<int, AirPodsAdvert> _latest = new();

    public short MinRssi { get; set; }

    /// <summary>Raised (on a background thread) when a battery value changes.</summary>
    public event Action? Updated;

    /// <summary>Raw Apple advertisements, for diagnostics.</summary>
    public event Action<byte[], short>? RawAppleAdvertisement;

    public bool IsRunning => _watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started;

    public AirPodsScanner(short minRssi = -70)
    {
        MinRssi = minRssi;
        _watcher.Received += OnReceived;
    }

    public void Start()
    {
        try { _watcher.Start(); }
        catch { /* Bluetooth off or unavailable; we retry on the next refresh. */ }
    }

    public void EnsureRunning()
    {
        if (_watcher.Status is BluetoothLEAdvertisementWatcherStatus.Stopped or BluetoothLEAdvertisementWatcherStatus.Aborted or BluetoothLEAdvertisementWatcherStatus.Created)
            Start();
    }

    /// <summary>Latest advertisement for the given product id (or any model when null), if not older than maxAge.</summary>
    public AirPodsAdvert? GetLatest(int? model, TimeSpan maxAge)
    {
        lock (_lock)
        {
            var candidates = _latest.Values.Where(a => DateTime.Now - a.Seen <= maxAge);
            // With a known model only accept that model: other people's AirPods nearby broadcast too.
            if (model is int m)
                return candidates.Where(a => a.Model == m).OrderByDescending(a => a.Seen).FirstOrDefault();
            return candidates.OrderByDescending(a => a.Rssi).FirstOrDefault();
        }
    }

    void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        foreach (var md in e.Advertisement.ManufacturerData)
        {
            if (md.CompanyId != AppleCompanyId) continue;

            var data = new byte[md.Data.Length];
            using (var reader = DataReader.FromBuffer(md.Data)) reader.ReadBytes(data);
            RawAppleAdvertisement?.Invoke(data, e.RawSignalStrengthInDBm);

            if (e.RawSignalStrengthInDBm < MinRssi) continue;

            var ad = Parse(data, e.RawSignalStrengthInDBm);
            if (ad is null) continue;

            bool changed;
            lock (_lock)
            {
                _latest.TryGetValue(ad.Model, out var prev);
                // Another pair of the same model nearby? Keep the clearly stronger one.
                if (prev != null && (ad.Seen - prev.Seen).TotalSeconds < 10 && prev.Rssi > ad.Rssi + 12 && !prev.SameValues(ad))
                    continue;
                changed = prev is null || !prev.SameValues(ad);
                _latest[ad.Model] = ad;
            }
            if (changed) Updated?.Invoke();
        }
    }

    /// <summary>Parses the manufacturer data (company id already stripped). Walks the Apple TLV list.</summary>
    public static AirPodsAdvert? Parse(byte[] data, short rssi)
    {
        int i = 0;
        while (i + 1 < data.Length)
        {
            byte type = data[i];
            int len = data[i + 1];
            int start = i + 2;
            if (start + len > data.Length) len = data.Length - start;

            // Real proximity pairing messages are 25 bytes long and start with prefix 0x01.
            if (type == ProximityPairingType && len == 0x19 && data[start] == 0x01)
            {
                // p[0]=prefix, p[1..2]=model (LE), p[3]=status, p[4]=pod batteries, p[5]=charging flags + case battery
                var p = new ReadOnlySpan<byte>(data, start, len);
                int model = p[1] | (p[2] << 8);
                bool flipped = (p[3] & 0x20) == 0;

                int hi = p[4] >> 4, lo = p[4] & 0x0F;
                int left = flipped ? hi : lo;
                int right = flipped ? lo : hi;
                int caseLevel = p[5] & 0x0F;
                int chg = p[5] >> 4;

                return new AirPodsAdvert(
                    model,
                    ToPercent(left), ToPercent(right), ToPercent(caseLevel),
                    (chg & (flipped ? 0x02 : 0x01)) != 0,
                    (chg & (flipped ? 0x01 : 0x02)) != 0,
                    (chg & 0x04) != 0,
                    rssi, DateTime.Now);
            }
            i = start + len;
        }
        return null;
    }

    static int? ToPercent(int nibble) => nibble <= 10 ? nibble * 10 : null; // 15 = not available

    public static string ModelName(int productId) => productId switch
    {
        0x2002 => "AirPods",
        0x200F => "AirPods (2e gen)",
        0x2013 => "AirPods (3e gen)",
        0x2019 => "AirPods 4",
        0x201B => "AirPods 4 (ANC)",
        0x200E => "AirPods Pro",
        0x2014 => "AirPods Pro 2",
        0x2024 => "AirPods Pro 2 (USB-C)",
        0x2027 => "AirPods Pro 3",
        0x200A => "AirPods Max",
        0x201F => "AirPods Max (USB-C)",
        _ => "AirPods / Beats",
    };

    public void Dispose()
    {
        try { _watcher.Stop(); } catch { }
    }
}
