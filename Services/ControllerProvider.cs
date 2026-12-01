using Windows.Devices.Power;
using Windows.Gaming.Input;

namespace BatteryHub.Services;

/// <summary>
/// Game controllers (Xbox, and others Windows knows) with their battery, through Windows.Gaming.Input.
/// The controller list fills through events, so we subscribe once at startup.
/// </summary>
public sealed class ControllerProvider : IDisposable
{
    readonly object _lock = new();
    readonly List<RawGameController> _controllers = new();

    /// <summary>Raised (on a background thread) when a controller is plugged in, paired or removed.</summary>
    public event Action? Changed;

    public void Start()
    {
        try
        {
            RawGameController.RawGameControllerAdded += OnAdded;
            RawGameController.RawGameControllerRemoved += OnRemoved;
            lock (_lock)
                foreach (var c in RawGameController.RawGameControllers)
                    if (!_controllers.Contains(c)) _controllers.Add(c);
        }
        catch { /* Gaming input not available on this system */ }
    }

    void OnAdded(object? sender, RawGameController c)
    {
        lock (_lock) if (!_controllers.Contains(c)) _controllers.Add(c);
        Changed?.Invoke();
    }

    void OnRemoved(object? sender, RawGameController c)
    {
        lock (_lock) _controllers.Remove(c);
        Changed?.Invoke();
    }

    public List<BatteryDevice> GetDevices()
    {
        var result = new List<BatteryDevice>();
        List<RawGameController> list;
        lock (_lock) list = _controllers.ToList();

        foreach (var c in list)
        {
            try
            {
                var report = c.TryGetBatteryReport(); // null for wired controllers without a battery
                if (report is null || report.Status == Windows.System.Power.BatteryStatus.NotPresent) continue;
                if (report.RemainingCapacityInMilliwattHours is not int remaining ||
                    report.FullChargeCapacityInMilliwattHours is not int full || full <= 0) continue;

                string name = string.IsNullOrWhiteSpace(c.DisplayName) ? "Gamecontroller" : c.DisplayName;
                result.Add(new BatteryDevice
                {
                    Id = "pad:" + (string.IsNullOrEmpty(c.NonRoamableId) ? $"{c.HardwareVendorId:X4}{c.HardwareProductId:X4}" : c.NonRoamableId),
                    Name = name,
                    Kind = DeviceKind.Gamepad,
                    Percent = Math.Clamp((int)Math.Round(remaining * 100.0 / full), 0, 100),
                    Charging = report.Status == Windows.System.Power.BatteryStatus.Charging,
                    Connected = true,
                    Source = c.IsWireless ? "Draadloze controller" : "Controller",
                });
            }
            catch { }
        }
        return result;
    }

    public void Dispose()
    {
        try
        {
            RawGameController.RawGameControllerAdded -= OnAdded;
            RawGameController.RawGameControllerRemoved -= OnRemoved;
        }
        catch { }
    }
}
