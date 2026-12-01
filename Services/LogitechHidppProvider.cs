using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BatteryHub.Services;

/// <summary>
/// Logitech devices behind a USB receiver (Bolt, Unifying, Lightspeed) don't show their battery in Windows.
/// Logitech's own apps talk HID++ 2.0 to them; this does the same: it finds the receiver's HID++ interface
/// (vendor 046D, usage page FF00) and asks each paired device (index 1–6) for its name, type and battery.
/// Runs in the background; results are cached between polls.
/// </summary>
public sealed class LogitechHidppProvider
{
    const byte LongReport = 0x11;
    const byte SoftwareId = 0x0A; // our requests are tagged with this so we recognise our answers
    static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(60);
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(400);

    readonly object _lock = new();
    List<BatteryDevice> _devices = new();
    DateTime _lastPoll = DateTime.MinValue;
    bool _busy;

    public event Action? Updated;

    /// <summary>Last known devices; starts a background poll when due.</summary>
    public List<BatteryDevice> GetDevices()
    {
        lock (_lock)
        {
            if (!_busy && DateTime.Now - _lastPoll > PollEvery)
            {
                _busy = true;
                _lastPoll = DateTime.Now;
                Task.Run(Poll);
            }
            return _devices.Select(Clone).ToList();
        }
    }

    static BatteryDevice Clone(BatteryDevice d) => new()
    {
        Id = d.Id, Name = d.Name, Kind = d.Kind, Percent = d.Percent, Charging = d.Charging,
        Connected = d.Connected, LastUpdated = d.LastUpdated, Source = d.Source,
    };

    void Poll()
    {
        var found = new List<BatteryDevice>();
        try
        {
            foreach (var path in Hid.FindLogitechHidppInterfaces())
            {
                try { found.AddRange(ReadReceiver(path)); } catch { }
            }
            // Same device seen twice (e.g. two collections): keep one
            found = found.GroupBy(d => d.Id).Select(g => g.First()).ToList();
        }
        catch { }

        bool changed;
        lock (_lock)
        {
            changed = found.Count != _devices.Count ||
                      found.Zip(_devices).Any(p => p.First.Id != p.Second.Id || p.First.Percent != p.Second.Percent);
            _devices = found;
            _busy = false;
        }
        if (changed) Updated?.Invoke();
    }

    /// <summary>The devices behind one receiver (or one directly attached HID++ device).</summary>
    static IEnumerable<BatteryDevice> ReadReceiver(string path)
    {
        using var handle = Hid.Open(path);
        if (handle == null || handle.IsInvalid) yield break;
        using var stream = new FileStream(handle, FileAccess.ReadWrite, 64, isAsync: true);
        var io = new HidppChannel(stream);

        // Bluetooth LE: the device itself (index 0xFF), with its Bluetooth address in the path.
        // USB: 0xFF = a device on a cable; 1..6 = devices paired to a receiver.
        var ble = BleAddress.Match(path);
        byte[] indexes = ble.Success ? new byte[] { 0xFF } : new byte[] { 0xFF, 1, 2, 3, 4, 5, 6 };
        foreach (byte index in indexes)
        {
            BatteryDevice? device = null;
            try { device = ReadDevice(io, index, ble.Success ? ble.Groups[1].Value.ToUpperInvariant() : null); } catch { }
            if (device != null) yield return device;
        }
    }

    static readonly System.Text.RegularExpressions.Regex BleAddress =
        new(@"vid&02046d_pid&[0-9a-f]{4}_rev&[0-9a-f]{4}_([0-9a-f]{12})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <param name="bleAddress">Set for a Bluetooth LE device: its result is attached to the Bluetooth entry.</param>
    static BatteryDevice? ReadDevice(HidppChannel io, byte index, string? bleAddress)
    {
        // Ping (IRoot.getProtocolVersion): answers only if a HID++ 2.0 device is there and switched on.
        var ping = io.Request(index, 0x00, 1, new byte[] { 0, 0, 0x5A });
        if (ping == null) return null;

        int? percent = null;
        bool charging = false;

        if (io.FeatureIndex(index, 0x1004) is byte unified) // UNIFIED_BATTERY
        {
            var s = io.Request(index, unified, 1); // get_status
            if (s != null)
            {
                percent = s[0] > 0 ? s[0] : LevelToPercent(s[1]);
                charging = s[2] is 1 or 2;
            }
        }
        else if (io.FeatureIndex(index, 0x1000) is byte status) // BATTERY_STATUS
        {
            var s = io.Request(index, status, 0); // getBatteryLevelStatus
            if (s != null) { percent = s[0]; charging = s[2] is 1 or 2 or 4; }
        }
        else if (io.FeatureIndex(index, 0x1001) is byte voltage) // BATTERY_VOLTAGE
        {
            var s = io.Request(index, voltage, 0);
            if (s != null) { percent = VoltageToPercent((s[0] << 8) | s[1]); charging = (s[2] & 0x80) != 0; }
        }
        if (percent is null) return null;

        string name = "Logitech-apparaat";
        var kind = DeviceKind.Unknown;
        if (io.FeatureIndex(index, 0x0005) is byte nameFeature) // DEVICE_NAME
        {
            var count = io.Request(index, nameFeature, 0);
            if (count != null && count[0] > 0)
            {
                var chars = new List<byte>();
                while (chars.Count < count[0])
                {
                    var part = io.Request(index, nameFeature, 1, new[] { (byte)chars.Count });
                    if (part == null) break;
                    chars.AddRange(part.Take(Math.Min(16, count[0] - chars.Count)));
                }
                if (chars.Count > 0) name = System.Text.Encoding.UTF8.GetString(chars.ToArray()).TrimEnd('\0', ' ');
            }
            var type = io.Request(index, nameFeature, 2);
            if (type != null)
                kind = type[0] switch
                {
                    0 or 2 => DeviceKind.Keyboard,
                    3 or 4 or 5 => DeviceKind.Mouse,
                    8 => DeviceKind.Headphones,
                    _ => DeviceKind.Unknown,
                };
        }

        return new BatteryDevice
        {
            // Bluetooth LE: same id as the Windows Bluetooth entry, so it merges into it instead of a duplicate
            Id = bleAddress != null ? "bt:" + bleAddress : $"logi:{name}:{index}",
            Name = name,
            Kind = kind,
            Percent = Math.Clamp(percent.Value, 0, 100),
            Charging = charging,
            Connected = true,
            Source = bleAddress != null ? "Bluetooth LE" : index == 0xFF ? "Logitech (USB)" : "Logitech-ontvanger",
        };
    }

    static int? LevelToPercent(byte levelFlags) =>
        (levelFlags & 0x08) != 0 ? 100 : (levelFlags & 0x04) != 0 ? 60 : (levelFlags & 0x02) != 0 ? 20 : (levelFlags & 0x01) != 0 ? 5 : null;

    /// <summary>Rough Li-ion curve: 4.2 V full, 3.5 V empty.</summary>
    static int VoltageToPercent(int millivolts) => Math.Clamp((int)Math.Round((millivolts - 3500) / 7.0), 0, 100);

    /// <summary>One HID++ 2.0 conversation over a long-report (20 byte) interface.</summary>
    sealed class HidppChannel
    {
        readonly FileStream _stream;
        readonly Dictionary<(byte, ushort), byte?> _features = new();

        public HidppChannel(FileStream stream) { _stream = stream; }

        /// <summary>IRoot.getFeature: the index of a feature on this device, or null.</summary>
        public byte? FeatureIndex(byte device, ushort feature)
        {
            if (_features.TryGetValue((device, feature), out var cached)) return cached;
            var r = Request(device, 0x00, 0, new[] { (byte)(feature >> 8), (byte)feature });
            byte? index = r != null && r[0] != 0 ? r[0] : null;
            _features[(device, feature)] = index;
            return index;
        }

        /// <summary>Sends a request and returns the 16 parameter bytes of the matching answer (null on error/timeout).</summary>
        public byte[]? Request(byte device, byte featureIndex, byte function, byte[]? parameters = null)
        {
            var msg = new byte[20];
            msg[0] = LongReport;
            msg[1] = device;
            msg[2] = featureIndex;
            msg[3] = (byte)((function << 4) | SoftwareId);
            if (parameters != null) Array.Copy(parameters, 0, msg, 4, Math.Min(16, parameters.Length));
            _stream.Write(msg, 0, msg.Length);
            _stream.Flush();

            var deadline = DateTime.Now + RequestTimeout;
            var buffer = new byte[64];
            while (DateTime.Now < deadline)
            {
                using var cts = new CancellationTokenSource(deadline - DateTime.Now);
                int read;
                try { read = _stream.ReadAsync(buffer, 0, buffer.Length, cts.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { return null; }
                if (read < 7) continue;

                // HID++ 2.0 error: [11, dev, FF, featureIndex, fn|sw, code]
                if (buffer[0] == LongReport && buffer[1] == device && buffer[2] == 0xFF && buffer[3] == featureIndex && buffer[4] == msg[3])
                    return null;
                // HID++ 1.0 error (receiver says: nothing there): [10/11, dev, 8F, ...]
                if (buffer[1] == device && buffer[2] == 0x8F) return null;
                if (buffer[0] == LongReport && buffer[1] == device && buffer[2] == featureIndex && buffer[3] == msg[3])
                    return buffer.Skip(4).Take(16).ToArray();
                // Otherwise: a notification or someone else's answer (e.g. Logi Options+); keep reading.
            }
            return null;
        }
    }

    /// <summary>Minimal Win32 HID access.</summary>
    static class Hid
    {
        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, out HIDP_CAPS caps);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string? enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, int index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr info);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        public static SafeFileHandle? Open(string path)
        {
            var h = CreateFile(path, 0xC0000000 /* read|write */, 3 /* share read|write */, IntPtr.Zero, 3 /* open existing */, 0x40000000 /* overlapped */, IntPtr.Zero);
            return h.IsInvalid ? null : h;
        }

        /// <summary>Paths of Logitech HID interfaces with the HID++ long-report collection (usage page FF00, usage 2).</summary>
        public static List<string> FindLogitechHidppInterfaces()
        {
            var result = new List<string>();
            HidD_GetHidGuid(out var guid);
            IntPtr set = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, 0x12 /* present | interface */);
            if (set == new IntPtr(-1)) return result;
            try
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
                {
                    SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                    IntPtr detail = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6); // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(detail + 4) ?? "";
                        // USB ("vid_046d") and Bluetooth LE ("vid&02046d") Logitech devices
                        if (!path.Contains("vid_046d", StringComparison.OrdinalIgnoreCase) &&
                            !path.Contains("vid&02046d", StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsHidppLong(path)) result.Add(path);
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return result;
        }

        static bool IsHidppLong(string path)
        {
            // Open without access rights just to read the capabilities.
            using var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out var pre)) return false;
            try
            {
                // USB receivers: usage page FF00 / usage 0002. Bluetooth LE devices: FF43 / 0202.
                return HidP_GetCaps(pre, out var caps) == 0x00110000 /* HIDP_STATUS_SUCCESS */ &&
                       ((caps.UsagePage == 0xFF00 && caps.Usage == 0x0002) || (caps.UsagePage == 0xFF43 && caps.Usage == 0x0202)) &&
                       caps.OutputReportByteLength >= 20;
            }
            finally { HidD_FreePreparsedData(pre); }
        }
    }
}
