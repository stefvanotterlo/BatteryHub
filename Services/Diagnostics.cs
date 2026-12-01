using System.Text;
using Windows.Devices.Enumeration;

namespace BatteryHub.Services;

/// <summary>Writes everything BatteryHub can see to a text file, to troubleshoot devices that don't show up.</summary>
public static class Diagnostics
{
    public static async Task<int> RunAsync(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"BatteryHub diagnostics {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        sb.AppendLine("== Bluetooth device nodes ==");
        var all = await DeviceInformation.FindAllAsync(
            BluetoothBatteryProvider.BluetoothClassAqs, BluetoothBatteryProvider.Props, DeviceInformationKind.Device);
        foreach (var d in all)
        {
            sb.AppendLine($"{d.Name} | {d.Id}");
            foreach (var key in BluetoothBatteryProvider.Props)
                if (d.Properties.TryGetValue(key, out var v) && v != null)
                    sb.AppendLine($"    {key} = {(v is string[] arr ? string.Join(",", arr) : v)}");
        }

        sb.AppendLine();
        sb.AppendLine("== Snapshot ==");
        using var provider = new BluetoothBatteryProvider();
        var snap = await provider.GetSnapshotAsync();
        foreach (var d in snap.Devices)
            sb.AppendLine($"{d.Name} | {d.Kind} | {d.Percent}% | connected={d.Connected} | {d.Source}");
        foreach (var a in snap.AppleAudio)
            sb.AppendLine($"[Apple] {a.Name} | pid=0x{a.ProductId:X4} | connected={a.Connected}");
        foreach (var o in snap.Others)
            sb.AppendLine($"[Other] {o.Name} | {o.Kind} | connected={o.Connected} | LE={o.LowEnergy}");

        sb.AppendLine();
        sb.AppendLine("== GATT battery probe (phones / others) ==");
        foreach (var o in snap.Others.Where(o => o.Kind is DeviceKind.Phone or DeviceKind.Headphones or DeviceKind.Unknown))
        {
            try
            {
                var read = GattBatteryReader.ReadAsync(o.Address);
                var done = await Task.WhenAny(read, Task.Delay(10000));
                sb.AppendLine($"{o.Name}: {(done == read ? (read.Result?.ToString() ?? "geen batterijdienst") : "timeout")}");
            }
            catch (Exception ex) { sb.AppendLine($"{o.Name}: fout {ex.GetType().Name}: {ex.Message}"); }
        }

        sb.AppendLine();
        sb.AppendLine("== Bluetooth audio (connect/disconnect possible) ==");
        foreach (var a in BluetoothAudioControl.SupportedAddresses()) sb.AppendLine(a);

        sb.AppendLine();
        sb.AppendLine("== Logitech HID++ (USB receivers) ==");
        var logi = new LogitechHidppProvider();
        var logiDone = new TaskCompletionSource();
        logi.Updated += () => logiDone.TrySetResult();
        logi.GetDevices(); // starts the poll
        await Task.WhenAny(logiDone.Task, Task.Delay(8000));
        var logiDevices = logi.GetDevices();
        sb.AppendLine(logiDevices.Count == 0 ? "geen apparaten gevonden" : string.Join("\n", logiDevices.Select(d => $"{d.Name} | {d.Kind} | {d.Percent}% | laadt={d.Charging} | {d.Source} | {d.Id}")));

        sb.AppendLine();
        sb.AppendLine("== Game controllers ==");
        var pads = new ControllerProvider();
        pads.Start();
        await Task.Delay(1500);
        foreach (var p in pads.GetDevices()) sb.AppendLine($"{p.Name} | {p.Percent}% | {p.Source}");
        pads.Dispose();

        sb.AppendLine();
        sb.AppendLine("== Apple BLE advertisements (15 s) ==");
        using var scanner = new AirPodsScanner(-100);
        var seen = new HashSet<string>();
        scanner.RawAppleAdvertisement += (data, rssi) =>
        {
            var hex = Convert.ToHexString(data);
            var parsed = AirPodsScanner.Parse(data, rssi);
            lock (sb)
            {
                if (!seen.Add(hex)) return;
                sb.AppendLine($"rssi={rssi} {hex}");
                if (parsed != null)
                    sb.AppendLine($"    -> model=0x{parsed.Model:X4} ({AirPodsScanner.ModelName(parsed.Model)}) L={parsed.Left} R={parsed.Right} Case={parsed.Case} chg={parsed.LeftCharging}/{parsed.RightCharging}/{parsed.CaseCharging}");
            }
        };
        scanner.Start();
        sb.AppendLine($"scanner running: {scanner.IsRunning}");
        await Task.Delay(15000);

        lock (sb) File.WriteAllText(path, sb.ToString());
        return 0;
    }
}
