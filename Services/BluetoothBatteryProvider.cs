using System.Text.RegularExpressions;
using Windows.Devices.Enumeration;

namespace BatteryHub.Services;

/// <summary>A connected (or paired) Apple audio device; its battery comes from BLE advertisements, not from Windows.</summary>
public sealed record AppleAudioDevice(string Id, string Name, int? ProductId, bool Connected);

/// <summary>A paired Bluetooth device without a battery value from Windows (phones, Sony/Bose headphones, ...).</summary>
public sealed record OtherBluetoothDevice(string Id, string Name, ulong Address, DeviceKind Kind, bool Connected, bool LowEnergy);

public sealed class BluetoothSnapshot
{
    public List<BatteryDevice> Devices { get; } = new();
    public List<AppleAudioDevice> AppleAudio { get; } = new();
    public List<OtherBluetoothDevice> Others { get; } = new();
}

/// <summary>
/// Reads the battery level Windows itself keeps for Bluetooth devices
/// (BLE Battery Service and Hands-Free battery reports) - the same value the Settings app shows.
/// </summary>
public sealed class BluetoothBatteryProvider : IDisposable
{
    internal const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    internal const string IsConnectedKey = "{83DA6326-97A6-4088-9453-A1923F573B29} 15";
    internal const string CategoryKey = "{78C34FC8-104A-4ACA-9EA4-524D52996E57} 90";
    internal const string ContainerIdKey = "System.Devices.ContainerId";
    internal const string BluetoothClassAqs =
        "System.Devices.ClassGuid:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" AND System.Devices.Present:=System.StructuredQueryType.Boolean#True";
    internal static readonly string[] Props = { BatteryKey, IsConnectedKey, CategoryKey, ContainerIdKey };

    static readonly Regex DeviceNode = new(@"^(BTHLE|BTHENUM)\\DEV_([0-9A-F]{12})\\", RegexOptions.IgnoreCase);
    static readonly Regex AppleServiceNode = new(@"VID&0001004C_PID&([0-9A-F]{4})\\.*&([0-9A-F]{12})_C", RegexOptions.IgnoreCase);

    readonly Dictionary<Guid, DeviceKind> _containerKinds = new();
    DeviceWatcher? _watcher;
    bool _enumerated;

    /// <summary>Raised (on a background thread) when Windows reports a device or battery change.</summary>
    public event Action? Changed;

    public void StartWatching()
    {
        try
        {
            _watcher = DeviceInformation.CreateWatcher(BluetoothClassAqs, Props, DeviceInformationKind.Device);
            _watcher.Added += (_, _) => { if (_enumerated) Changed?.Invoke(); };
            _watcher.Updated += (_, _) => { if (_enumerated) Changed?.Invoke(); };
            _watcher.Removed += (_, _) => { if (_enumerated) Changed?.Invoke(); };
            _watcher.EnumerationCompleted += (_, _) => _enumerated = true;
            _watcher.Start();
        }
        catch
        {
            // Polling still works without the watcher.
        }
    }

    public async Task<BluetoothSnapshot> GetSnapshotAsync()
    {
        var snapshot = new BluetoothSnapshot();
        var all = await DeviceInformation.FindAllAsync(BluetoothClassAqs, Props, DeviceInformationKind.Device);

        // Apple product ids live on the service child nodes; map them to the device address.
        var applePids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in all)
        {
            var m = AppleServiceNode.Match(d.Id);
            if (m.Success) applePids[m.Groups[2].Value] = Convert.ToInt32(m.Groups[1].Value, 16);
        }

        foreach (var d in all)
        {
            var m = DeviceNode.Match(d.Id);
            if (!m.Success) continue;

            string address = m.Groups[2].Value.ToUpperInvariant();
            bool connected = GetBool(d, IsConnectedKey);
            int? battery = GetInt(d, BatteryKey);

            // AirPods / Beats: product id 0x20xx. Windows has no battery for them; the scanner fills it in.
            if (battery is null && applePids.TryGetValue(address, out int pid) && (pid & 0xFF00) == 0x2000)
            {
                snapshot.AppleAudio.Add(new AppleAudioDevice("bt:" + address, d.Name, pid, connected));
                continue;
            }

            if (battery is null)
            {
                // Other providers may still get a battery value (GATT for phones, Sony/Bose protocols).
                var kind = KindFromCategories(d.Properties.TryGetValue(CategoryKey, out var cat) ? cat as string[] : null);
                if (kind == DeviceKind.Unknown) kind = KindFromName(d.Name);
                snapshot.Others.Add(new OtherBluetoothDevice("bt:" + address, d.Name, Convert.ToUInt64(address, 16), kind, connected,
                    m.Groups[1].Value.Equals("BTHLE", StringComparison.OrdinalIgnoreCase)));
                continue;
            }

            snapshot.Devices.Add(new BatteryDevice
            {
                Id = "bt:" + address,
                Name = string.IsNullOrWhiteSpace(d.Name) ? address : d.Name,
                Kind = await ResolveKindAsync(d),
                Percent = Math.Clamp(battery.Value, 0, 100),
                Connected = connected,
                Source = m.Groups[1].Value.Equals("BTHLE", StringComparison.OrdinalIgnoreCase) ? "Bluetooth LE" : "Bluetooth",
            });
        }

        return snapshot;
    }

    async Task<DeviceKind> ResolveKindAsync(DeviceInformation d)
    {
        var kind = KindFromCategories(d.Properties.TryGetValue(CategoryKey, out var c) ? c as string[] : null);
        if (kind != DeviceKind.Unknown) return kind;

        if (d.Properties.TryGetValue(ContainerIdKey, out var cid) && cid is Guid container)
        {
            if (_containerKinds.TryGetValue(container, out kind)) return kind;
            try
            {
                var info = await DeviceInformation.CreateFromIdAsync(
                    container.ToString("B"), new[] { "System.Devices.Category", CategoryKey }, DeviceInformationKind.DeviceContainer);
                foreach (var key in new[] { CategoryKey, "System.Devices.Category" })
                {
                    if (info.Properties.TryGetValue(key, out var v))
                    {
                        kind = KindFromCategories(v as string[] ?? (v is string s ? new[] { s } : null));
                        if (kind != DeviceKind.Unknown) break;
                    }
                }
            }
            catch { }

            if (kind == DeviceKind.Unknown) kind = KindFromName(d.Name);
            _containerKinds[container] = kind;
            return kind;
        }

        return KindFromName(d.Name);
    }

    internal static DeviceKind KindFromCategories(string[]? categories)
    {
        if (categories is null) return DeviceKind.Unknown;
        foreach (var raw in categories)
        {
            var c = raw.ToLowerInvariant();
            if (c.Contains("mouse")) return DeviceKind.Mouse;
            if (c.Contains("keyboard")) return DeviceKind.Keyboard;
            if (c.Contains("headphone") || c.Contains("headset") || c.Contains("earbud")) return DeviceKind.Headphones;
            if (c.Contains("speaker")) return DeviceKind.Speaker;
            if (c.Contains("phone")) return DeviceKind.Phone;
            if (c.Contains("gam") || c.Contains("joystick")) return DeviceKind.Gamepad;
            if (c.Contains("pen")) return DeviceKind.Pen;
        }
        return DeviceKind.Unknown;
    }

    internal static DeviceKind KindFromName(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("mouse") || n.Contains("muis")) return DeviceKind.Mouse;
        if (n.Contains("keyboard") || n.Contains("keys") || n.Contains("toetsenbord")) return DeviceKind.Keyboard;
        if (n.Contains("pods") || n.Contains("buds") || n.Contains("headphone") || n.Contains("headset") || n.Contains("wh-") || n.Contains("wf-"))
            return DeviceKind.Headphones;
        if (n.Contains("controller") || n.Contains("gamepad")) return DeviceKind.Gamepad;
        if (n.Contains("pen")) return DeviceKind.Pen;
        return DeviceKind.Unknown;
    }

    static bool GetBool(DeviceInformation d, string key) =>
        d.Properties.TryGetValue(key, out var v) && v is bool b && b;

    static int? GetInt(DeviceInformation d, string key)
    {
        if (!d.Properties.TryGetValue(key, out var v) || v is null) return null;
        try { return Convert.ToInt32(v); } catch { return null; }
    }

    public void Dispose()
    {
        try { if (_watcher is { Status: DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted }) _watcher.Stop(); }
        catch { }
    }
}
