using System.Text.Json;

namespace BatteryHub.Services;

/// <summary>The last reading we saw from a device while it was connected.</summary>
public sealed record KnownDevice(
    string Id, string Name, DeviceKind Kind, int? Percent, List<BatteryPart> Parts, DateTime Seen, string Source);

/// <summary>
/// Remembers the last known battery state of every device, so a device that disconnects (AirPods back in the
/// case, a mouse switched off) keeps its place with its last values instead of disappearing. Saved to disk,
/// so it also survives a restart.
/// </summary>
public sealed class KnownDevicesStore
{
    static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(30); // not seen for a month: drop it

    readonly string _path = Path.Combine(AppSettings.Folder, "devices.json");
    readonly Dictionary<string, KnownDevice> _devices;
    DateTime _lastSave = DateTime.MinValue;
    bool _dirty;

    public KnownDevicesStore()
    {
        try
        {
            _devices = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, KnownDevice>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch { _devices = new(); }

        foreach (var id in _devices.Where(kv => DateTime.Now - kv.Value.Seen > ForgetAfter).Select(kv => kv.Key).ToList())
            _devices.Remove(id);
    }

    public IEnumerable<KnownDevice> All => _devices.Values;

    /// <summary>Store a live reading (only call this for connected devices with a real value).</summary>
    public void Remember(BatteryDevice d)
    {
        if (!d.Connected || d.Stale || d.Percent is null) return;
        var known = new KnownDevice(d.Id, d.Name, d.Kind, d.Percent, d.Parts.ToList(), d.LastUpdated, d.Source);
        if (_devices.TryGetValue(d.Id, out var old) && old.Percent == known.Percent && old.Name == known.Name &&
            old.Parts.SequenceEqual(known.Parts) && known.Seen - old.Seen < TimeSpan.FromMinutes(10))
            return; // nothing new worth writing
        _devices[d.Id] = known;
        _dirty = true;
    }

    public bool TryGet(string id, out KnownDevice known) => _devices.TryGetValue(id, out known!);

    public void Forget(string id)
    {
        if (_devices.Remove(id)) { _dirty = true; Save(); }
    }

    /// <summary>Writes to disk when something changed, at most every 30 seconds unless forced.</summary>
    public void SaveIfNeeded(bool force = false)
    {
        if (_dirty && (force || DateTime.Now - _lastSave > TimeSpan.FromSeconds(30))) Save();
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.WriteAllText(_path, JsonSerializer.Serialize(_devices));
            _lastSave = DateTime.Now;
            _dirty = false;
        }
        catch { }
    }
}
