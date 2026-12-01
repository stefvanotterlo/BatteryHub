using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BatteryHub.Services;

/// <summary>
/// Logitech devices over HID++ 2.0 — the protocol Logitech's own apps use:
/// devices behind a USB receiver (Bolt, Unifying, Lightspeed; index 1–6) and Bluetooth LE devices (index 0xFF),
/// which Windows only reports a percentage for. Each HID++ interface stays open with a read loop, so the device's
/// own notifications ("charger unplugged", "battery changed") are handled the moment they arrive. A poll every
/// minute (every 15 s while something charges) is the safety net.
/// </summary>
public sealed class LogitechHidppProvider : IDisposable
{
    const byte LongReport = 0x11;
    const byte SoftwareId = 0x0A; // our requests are tagged with this so we recognise our answers
    static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(60);
    static readonly TimeSpan PollWhileCharging = TimeSpan.FromSeconds(15);
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(600);

    /// <summary>Which battery feature a device uses, so its notifications can be read.</summary>
    sealed record BatteryInfo(string Id, byte FeatureIndex, ushort Feature);

    readonly object _lock = new();
    readonly Dictionary<string, Session> _sessions = new();                 // by interface path
    readonly Dictionary<(string Path, byte Index), BatteryInfo> _battery = new();
    Dictionary<string, BatteryDevice> _devices = new();                    // by device id
    DateTime _lastPoll = DateTime.MinValue;
    bool _busy;

    public event Action? Updated;

    /// <summary>Last known devices; starts a background poll when due.</summary>
    public List<BatteryDevice> GetDevices()
    {
        lock (_lock)
        {
            var due = _devices.Values.Any(d => d.Charging) ? PollWhileCharging : PollEvery;
            if (!_busy && DateTime.Now - _lastPoll > due) StartPoll();
            return _devices.Values.Select(Clone).ToList();
        }
    }

    void StartPoll()
    {
        _busy = true;
        _lastPoll = DateTime.Now;
        Task.Run(Poll);
    }

    static BatteryDevice Clone(BatteryDevice d) => new()
    {
        Id = d.Id, Name = d.Name, Kind = d.Kind, Percent = d.Percent, Charging = d.Charging,
        Connected = d.Connected, LastUpdated = d.LastUpdated, Source = d.Source,
    };

    void Poll()
    {
        var found = new Dictionary<string, BatteryDevice>();
        try
        {
            var paths = Hid.FindLogitechHidppInterfaces();
            lock (_lock)
                foreach (var gone in _sessions.Keys.Where(p => !paths.Contains(p) || _sessions[p].Broken).ToList())
                {
                    _sessions[gone].Dispose();
                    _sessions.Remove(gone);
                }

            foreach (var path in paths)
            {
                Session? session;
                lock (_lock) _sessions.TryGetValue(path, out session);
                if (session == null)
                {
                    session = Session.Open(path, OnNotification);
                    if (session == null) continue;
                    lock (_lock) _sessions[path] = session;
                }

                // Bluetooth LE: the device itself (0xFF), with its Bluetooth address in the path.
                // USB: 0xFF = a device on a cable; 1..6 = devices paired to a receiver.
                var ble = BleAddress.Match(path);
                byte[] indexes = ble.Success ? new byte[] { 0xFF } : new byte[] { 0xFF, 1, 2, 3, 4, 5, 6 };
                foreach (byte index in indexes)
                {
                    try
                    {
                        var device = ReadDevice(session, index, ble.Success ? ble.Groups[1].Value.ToUpperInvariant() : null);
                        if (device != null) found.TryAdd(device.Id, device);
                    }
                    catch { }
                }
            }
        }
        catch { }

        bool changed;
        lock (_lock)
        {
            changed = found.Count != _devices.Count || found.Values.Any(d =>
                !_devices.TryGetValue(d.Id, out var old) || old.Percent != d.Percent || old.Charging != d.Charging);
            _devices = found;
            _busy = false;
        }
        if (changed) Updated?.Invoke();
    }

    /// <summary>
    /// A message the device sent by itself. Battery events carry the same data as the status answer,
    /// so the new level / charging state is applied right away. Anything else: look again soon.
    /// </summary>
    void OnNotification(Session session, byte index, byte featureIndex, byte[] p)
    {
        bool changed = false;
        lock (_lock)
        {
            if (_battery.TryGetValue((session.Path, index), out var info) && info.FeatureIndex == featureIndex &&
                _devices.TryGetValue(info.Id, out var device))
            {
                var (percent, charging) = ParseBattery(info.Feature, p);
                if (percent != null && (percent != device.Percent || charging != device.Charging))
                {
                    device.Percent = Math.Clamp(percent.Value, 0, 100);
                    device.Charging = charging;
                    device.LastUpdated = DateTime.Now;
                    changed = true;
                }
            }
            else if (!_busy) StartPoll(); // e.g. a device switched on or off: look again right away
        }
        if (changed) Updated?.Invoke();
    }

    /// <summary>Level and charging from a battery status answer or event.</summary>
    static (int? Percent, bool Charging) ParseBattery(ushort feature, byte[] s) => feature switch
    {
        0x1004 => (s[0] > 0 ? s[0] : LevelToPercent(s[1]), s[2] is 1 or 2),            // UNIFIED_BATTERY
        0x1000 => (s[0], s[2] is 1 or 2 or 4),                                          // BATTERY_STATUS
        0x1001 => (VoltageToPercent((s[0] << 8) | s[1]), (s[2] & 0x80) != 0),           // BATTERY_VOLTAGE
        _ => (null, false),
    };

    static readonly System.Text.RegularExpressions.Regex BleAddress =
        new(@"vid&02046d_pid&[0-9a-f]{4}_rev&[0-9a-f]{4}_([0-9a-f]{12})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <param name="bleAddress">Set for a Bluetooth LE device: its result is attached to the Bluetooth entry.</param>
    BatteryDevice? ReadDevice(Session io, byte index, string? bleAddress)
    {
        // Ping (IRoot.getProtocolVersion): answers only if a HID++ 2.0 device is there and switched on.
        var ping = io.Request(index, 0x00, 1, new byte[] { 0, 0, 0x5A });
        if (ping == null) return null;

        int? percent = null;
        bool charging = false;
        (byte Index, ushort Feature)? battery = null;
        foreach (ushort feature in new ushort[] { 0x1004, 0x1000, 0x1001 })
        {
            if (io.FeatureIndex(index, feature) is not byte fi) continue;
            var s = io.Request(index, fi, (byte)(feature == 0x1004 ? 1 : 0)); // get_status / getBatteryLevelStatus / getBatteryVoltage
            if (s == null) continue;
            (percent, charging) = ParseBattery(feature, s);
            battery = (fi, feature);
            break;
        }
        if (percent is null || battery is null) return null;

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

        // Bluetooth LE: same id as the Windows Bluetooth entry, so it merges into it instead of a duplicate
        string id = bleAddress != null ? "bt:" + bleAddress : $"logi:{name}:{index}";
        lock (_lock) _battery[(io.Path, index)] = new BatteryInfo(id, battery.Value.Index, battery.Value.Feature);

        return new BatteryDevice
        {
            Id = id,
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

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var s in _sessions.Values) s.Dispose();
            _sessions.Clear();
        }
    }

    /// <summary>
    /// One open HID++ 2.0 interface. A background loop reads every report: answers go to the request that
    /// waits for them, everything the device sends by itself goes to the notification handler.
    /// </summary>
    sealed class Session : IDisposable
    {
        readonly FileStream _stream;
        readonly CancellationTokenSource _stop = new();
        readonly Action<Session, byte, byte, byte[]> _notify;
        readonly Dictionary<(byte, ushort), byte?> _features = new();
        readonly object _requestLock = new();
        TaskCompletionSource<byte[]?>? _pending;
        byte _pendingDevice, _pendingFeature, _pendingFunction;

        public string Path { get; }
        public bool Broken { get; private set; }

        Session(string path, FileStream stream, Action<Session, byte, byte, byte[]> notify)
        {
            Path = path;
            _stream = stream;
            _notify = notify;
            _ = Task.Run(ReadLoopAsync);
        }

        public static Session? Open(string path, Action<Session, byte, byte, byte[]> notify)
        {
            var handle = Hid.Open(path);
            if (handle == null || handle.IsInvalid) return null;
            return new Session(path, new FileStream(handle, FileAccess.ReadWrite, 64, isAsync: true), notify);
        }

        async Task ReadLoopAsync()
        {
            var buffer = new byte[64];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    int read = await _stream.ReadAsync(buffer.AsMemory(), _stop.Token);
                    if (read < 7) continue;
                    var msg = buffer.Take(read).ToArray();

                    var pending = _pending;
                    if (pending != null && msg[1] == _pendingDevice)
                    {
                        // HID++ 2.0 error: [11, dev, FF, featureIndex, fn|sw, code]; HID++ 1.0 error: [.., dev, 8F, ..]
                        if ((msg[2] == 0xFF && msg[3] == _pendingFeature && msg[4] == _pendingFunction) || msg[2] == 0x8F)
                        { pending.TrySetResult(null); continue; }
                        if (msg[0] == LongReport && msg[2] == _pendingFeature && msg[3] == _pendingFunction)
                        { pending.TrySetResult(msg.Skip(4).Take(16).ToArray()); continue; }
                    }

                    // Software id 0 = sent by the device itself (an event), not an answer to anyone
                    if (msg[0] == LongReport && (msg[3] & 0x0F) == 0 && msg[2] != 0xFF)
                        try { _notify(this, msg[1], msg[2], msg.Skip(4).Take(16).ToArray()); } catch { }
                }
            }
            catch
            {
                Broken = true; // device gone (e.g. switched off): reopened on the next poll
                _pending?.TrySetResult(null);
            }
        }

        /// <summary>IRoot.getFeature: the index of a feature on this device, or null.</summary>
        public byte? FeatureIndex(byte device, ushort feature)
        {
            lock (_features)
                if (_features.TryGetValue((device, feature), out var cached)) return cached;
            var r = Request(device, 0x00, 0, new[] { (byte)(feature >> 8), (byte)feature });
            byte? index = r != null && r[0] != 0 ? r[0] : null;
            if (r != null) lock (_features) _features[(device, feature)] = index; // don't cache timeouts
            return index;
        }

        /// <summary>Sends a request and returns the 16 parameter bytes of the matching answer (null on error/timeout).</summary>
        public byte[]? Request(byte device, byte featureIndex, byte function, byte[]? parameters = null)
        {
            if (Broken) return null;
            lock (_requestLock) // one question at a time per interface
            {
                var msg = new byte[20];
                msg[0] = LongReport;
                msg[1] = device;
                msg[2] = featureIndex;
                msg[3] = (byte)((function << 4) | SoftwareId);
                if (parameters != null) Array.Copy(parameters, 0, msg, 4, Math.Min(16, parameters.Length));

                var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingDevice = device;
                _pendingFeature = featureIndex;
                _pendingFunction = msg[3];
                _pending = tcs;
                try
                {
                    _stream.Write(msg, 0, msg.Length);
                    _stream.Flush();
                    return tcs.Task.Wait(RequestTimeout) ? tcs.Task.Result : null;
                }
                catch { return null; }
                finally { _pending = null; }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _stream.Dispose(); } catch { }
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
