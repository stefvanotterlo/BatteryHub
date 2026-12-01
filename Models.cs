namespace BatteryHub;

public enum DeviceKind { Unknown, Mouse, Keyboard, Headphones, Speaker, Phone, Gamepad, Pen, Laptop }

/// <summary>One battery inside a device, e.g. the left earbud or the charging case.</summary>
public sealed record BatteryPart(string Label, int? Percent, bool Charging);

public sealed class BatteryDevice
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public DeviceKind Kind { get; set; }
    public int? Percent { get; set; }
    public bool Charging { get; set; }
    public bool Connected { get; set; }
    public DateTime LastUpdated { get; set; } = DateTime.Now;
    public IReadOnlyList<BatteryPart> Parts { get; set; } = Array.Empty<BatteryPart>();
    public string Source { get; set; } = "";
    /// <summary>The values are the last known ones from memory (device disconnected or silent), not a live reading.</summary>
    public bool Stale { get; set; }
    /// <summary>The source reports charging itself (AirPods, Logitech HID++, Sony, controllers, laptop).</summary>
    public bool ChargingKnown { get; set; }
    /// <summary>Estimated time until empty (from the history), if known.</summary>
    public TimeSpan? Remaining { get; set; }
}
