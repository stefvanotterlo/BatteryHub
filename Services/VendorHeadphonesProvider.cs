using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;

namespace BatteryHub.Services;

public enum NoiseMode { Off, NoiseCancelling, Ambient }

/// <summary>Battery read from a headphone's own protocol (more precise than Windows, with L/R/case).</summary>
public sealed record VendorReading(string Vendor, int? Percent, IReadOnlyList<BatteryPart> Parts, bool Charging, DateTime At);

/// <summary>
/// Sony (WH-/WF- series) and Bose headphones: their apps talk to the headphones over a Bluetooth serial
/// channel (RFCOMM). We open that channel briefly to read the battery and, on request, switch noise
/// cancelling. Sony: "MDR" protocol (as documented by Gadgetbridge); Bose: "BMAP" (as documented by
/// based-connect). Experimental: written from those public descriptions, not tested on every model.
/// </summary>
public sealed class VendorHeadphonesProvider
{
    static readonly Guid SonyService = new("96CC203E-5068-46AD-B32D-E316F5E069BA");
    static readonly Guid SerialPort = new("00001101-0000-1000-8000-00805F9B34FB");
    static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(2);
    static readonly TimeSpan RetryUnsupported = TimeSpan.FromMinutes(30);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    enum Vendor { Unknown, None, Sony, Bose }

    sealed class State
    {
        public Vendor Vendor = Vendor.Unknown;
        public VendorReading? Reading;
        public DateTime LastTry = DateTime.MinValue;
        public bool Busy;
    }

    readonly Dictionary<ulong, State> _states = new();

    public event Action? Updated;

    /// <summary>True when this device was recognised as Sony or Bose (so noise cancelling can be offered).</summary>
    public bool Supports(ulong address)
    {
        lock (_states) return _states.TryGetValue(address, out var s) && s.Vendor is Vendor.Sony or Vendor.Bose;
    }

    /// <summary>Last reading for a connected classic Bluetooth headphone; polls in the background when due.</summary>
    public VendorReading? Get(OtherBluetoothDevice device)
    {
        if (!device.Connected || device.LowEnergy || device.Kind is not (DeviceKind.Headphones or DeviceKind.Speaker or DeviceKind.Unknown))
            return null;
        State s;
        lock (_states)
        {
            if (!_states.TryGetValue(device.Address, out s!)) _states[device.Address] = s = new State();
            var wait = s.Vendor == Vendor.None ? RetryUnsupported : PollEvery;
            if (!s.Busy && DateTime.Now - s.LastTry > wait)
            {
                s.Busy = true;
                s.LastTry = DateTime.Now;
                _ = PollAsync(device, s);
            }
            return s.Reading;
        }
    }

    async Task PollAsync(OtherBluetoothDevice device, State s)
    {
        VendorReading? reading = null;
        var vendor = s.Vendor;
        try
        {
            var work = Task.Run(async () =>
            {
                if (vendor is Vendor.Unknown or Vendor.Sony)
                {
                    var sony = await SonyReadAsync(device.Address);
                    if (sony != null) { vendor = Vendor.Sony; return sony; }
                }
                if (vendor is Vendor.Unknown or Vendor.Bose && device.Name.Contains("Bose", StringComparison.OrdinalIgnoreCase))
                {
                    var bose = await BoseReadAsync(device.Address);
                    if (bose != null) { vendor = Vendor.Bose; return bose; }
                }
                return null;
            });
            if (await Task.WhenAny(work, Task.Delay(Timeout * 2)) == work) reading = work.Result;
        }
        catch { }

        lock (_states)
        {
            if (reading != null) s.Reading = reading;
            s.Vendor = reading != null ? vendor : s.Vendor == Vendor.Unknown ? Vendor.None : s.Vendor;
            s.Busy = false;
        }
        if (reading != null) Updated?.Invoke();
    }

    /// <summary>Switch noise cancelling / ambient sound / off. Returns false when it didn't work.</summary>
    public async Task<bool> SetNoiseModeAsync(ulong address, NoiseMode mode)
    {
        Vendor vendor;
        lock (_states) vendor = _states.TryGetValue(address, out var s) ? s.Vendor : Vendor.None;
        try
        {
            if (vendor == Vendor.Sony)
            {
                using var link = await RfcommLink.OpenAsync(address, SonyService);
                if (link == null) return false;
                var sony = new SonyMdr(link);
                await sony.InitAsync();
                // AMBIENT_SOUND_CONTROL_SET: [68, 02, on/off, 01, NC=02 / ambient=00, 01, focus-on-voice, ambient level]
                byte[] payload = mode switch
                {
                    NoiseMode.NoiseCancelling => new byte[] { 0x68, 0x02, 0x11, 0x01, 0x02, 0x01, 0x00, 0x14 },
                    NoiseMode.Ambient => new byte[] { 0x68, 0x02, 0x11, 0x01, 0x00, 0x01, 0x00, 0x14 },
                    _ => new byte[] { 0x68, 0x02, 0x00, 0x01, 0x00, 0x01, 0x00, 0x14 },
                };
                return await sony.SendAsync(payload);
            }
            if (vendor == Vendor.Bose)
            {
                using var link = await RfcommLink.OpenAsync(address, SerialPort);
                if (link == null) return false;
                // Noise cancelling level: 00 off, 01 high, 03 low (Bose has no separate ambient mode here)
                byte level = mode switch { NoiseMode.NoiseCancelling => 0x01, NoiseMode.Ambient => 0x03, _ => 0x00 };
                await link.WriteAsync(new byte[] { 0x01, 0x06, 0x02, 0x01, level });
                var answer = await link.ReadAsync(TimeSpan.FromSeconds(2));
                return answer != null && answer.Length >= 2 && answer[0] == 0x01 && answer[1] == 0x06;
            }
        }
        catch { }
        return false;
    }

    // ---------- Sony ----------

    static async Task<VendorReading?> SonyReadAsync(ulong address)
    {
        using var link = await RfcommLink.OpenAsync(address, SonyService);
        if (link == null) return null;
        var sony = new SonyMdr(link);
        await sony.InitAsync();

        // Earbuds report left/right (type 01) and the case (type 02); headphones a single battery (type 00).
        var dual = await sony.RequestAsync(new byte[] { 0x10, 0x01 }, 0x11);
        if (dual != null && dual.Length >= 6 && dual[1] == 0x01)
        {
            var parts = new List<BatteryPart> { new("L", dual[2], dual[3] == 1), new("R", dual[4], dual[5] == 1) };
            var box = await sony.RequestAsync(new byte[] { 0x10, 0x02 }, 0x11);
            if (box != null && box.Length >= 4 && box[1] == 0x02) parts.Add(new BatteryPart("Case", box[2], box[3] == 1));
            int min = Math.Min(dual[2], dual[4]);
            return new VendorReading("Sony", min, parts, dual[3] == 1 && dual[5] == 1, DateTime.Now);
        }

        var single = await sony.RequestAsync(new byte[] { 0x10, 0x00 }, 0x11);
        if (single != null && single.Length >= 4 && single[1] == 0x00)
            return new VendorReading("Sony", single[2], Array.Empty<BatteryPart>(), single[3] == 1, DateTime.Now);
        return null;
    }

    /// <summary>Sony "MDR" framing: 3E [type seq len(4) payload checksum] 3C, with 3C/3D/3E escaped as 3D,(b&EF).</summary>
    sealed class SonyMdr
    {
        const byte TypeAck = 0x01, TypeCommand = 0x0C;
        readonly RfcommLink _link;
        byte _seq;
        readonly List<byte> _buffer = new();

        public SonyMdr(RfcommLink link) { _link = link; }

        public async Task InitAsync() => await RequestAsync(new byte[] { 0x00, 0x00 }, 0x01); // CONNECT_GET_PROTOCOL_INFO

        public async Task<bool> SendAsync(byte[] payload)
        {
            await _link.WriteAsync(Frame(TypeCommand, _seq, payload));
            _seq ^= 1;
            // Wait for the ACK
            var deadline = DateTime.Now + TimeSpan.FromSeconds(2);
            while (DateTime.Now < deadline)
            {
                var msg = await NextMessageAsync(deadline - DateTime.Now);
                if (msg == null) return false;
                if (msg.Value.Type == TypeAck) return true;
            }
            return false;
        }

        /// <summary>Sends a command and returns the payload of the first reply starting with <paramref name="replyCode"/>.</summary>
        public async Task<byte[]?> RequestAsync(byte[] payload, byte replyCode)
        {
            await _link.WriteAsync(Frame(TypeCommand, _seq, payload));
            _seq ^= 1;
            var deadline = DateTime.Now + TimeSpan.FromSeconds(2);
            while (DateTime.Now < deadline)
            {
                var msg = await NextMessageAsync(deadline - DateTime.Now);
                if (msg == null) return null;
                var (type, seq, body) = msg.Value;
                if (type != TypeAck)
                {
                    await _link.WriteAsync(Frame(TypeAck, (byte)(1 - seq), Array.Empty<byte>())); // acknowledge everything
                    if (body.Length > 0 && body[0] == replyCode) return body;
                }
            }
            return null;
        }

        async Task<(byte Type, byte Seq, byte[] Payload)?> NextMessageAsync(TimeSpan timeout)
        {
            var deadline = DateTime.Now + timeout;
            while (true)
            {
                int start = _buffer.IndexOf(0x3E), end = start >= 0 ? _buffer.IndexOf(0x3C, start + 1) : -1;
                if (start >= 0 && end > start)
                {
                    var raw = _buffer.GetRange(start + 1, end - start - 1);
                    _buffer.RemoveRange(0, end + 1);
                    var data = new List<byte>();
                    for (int i = 0; i < raw.Count; i++)
                        data.Add(raw[i] == 0x3D && i + 1 < raw.Count ? (byte)(raw[++i] | 0x10) : raw[i]);
                    if (data.Count < 7) continue;
                    int len = (data[2] << 24) | (data[3] << 16) | (data[4] << 8) | data[5];
                    if (data.Count < 6 + len + 1) continue;
                    return (data[0], data[1], data.GetRange(6, len).ToArray());
                }
                var left = deadline - DateTime.Now;
                if (left <= TimeSpan.Zero) return null;
                var chunk = await _link.ReadAsync(left);
                if (chunk == null) return null;
                _buffer.AddRange(chunk);
            }
        }

        static byte[] Frame(byte type, byte seq, byte[] payload)
        {
            var body = new List<byte> { type, seq, (byte)(payload.Length >> 24), (byte)(payload.Length >> 16), (byte)(payload.Length >> 8), (byte)payload.Length };
            body.AddRange(payload);
            body.Add((byte)body.Sum(b => b));
            var frame = new List<byte> { 0x3E };
            foreach (var b in body)
            {
                if (b is 0x3C or 0x3D or 0x3E) { frame.Add(0x3D); frame.Add((byte)(b & 0xEF)); }
                else frame.Add(b);
            }
            frame.Add(0x3C);
            return frame.ToArray();
        }
    }

    // ---------- Bose ----------

    static async Task<VendorReading?> BoseReadAsync(ulong address)
    {
        using var link = await RfcommLink.OpenAsync(address, SerialPort);
        if (link == null) return null;
        // BMAP: [function block 02 = status, function 02 = battery, operator 01 = get, length 00]
        await link.WriteAsync(new byte[] { 0x02, 0x02, 0x01, 0x00 });
        var deadline = DateTime.Now + TimeSpan.FromSeconds(2);
        while (DateTime.Now < deadline)
        {
            var answer = await link.ReadAsync(deadline - DateTime.Now);
            if (answer == null) return null;
            // Answer: [02, 02, 03 = status, 01, level]
            for (int i = 0; i + 4 < answer.Length; i++)
                if (answer[i] == 0x02 && answer[i + 1] == 0x02 && answer[i + 2] == 0x03 && answer[i + 3] >= 1)
                    return new VendorReading("Bose", Math.Clamp((int)answer[i + 4], 0, 100), Array.Empty<BatteryPart>(), false, DateTime.Now);
        }
        return null;
    }

    // ---------- RFCOMM ----------

    sealed class RfcommLink : IDisposable
    {
        readonly StreamSocket _socket;
        readonly Stream _in, _out;

        RfcommLink(StreamSocket socket)
        {
            _socket = socket;
            _in = socket.InputStream.AsStreamForRead(0);
            _out = socket.OutputStream.AsStreamForWrite(0);
        }

        public static async Task<RfcommLink?> OpenAsync(ulong address, Guid serviceUuid)
        {
            using var device = await BluetoothDevice.FromBluetoothAddressAsync(address);
            if (device == null) return null;
            var services = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(serviceUuid), BluetoothCacheMode.Uncached);
            if (services.Error != BluetoothError.Success || services.Services.Count == 0) return null;
            var service = services.Services[0];
            var socket = new StreamSocket();
            try
            {
                var connect = socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask();
                if (await Task.WhenAny(connect, Task.Delay(Timeout)) != connect) { socket.Dispose(); return null; }
                await connect;
                return new RfcommLink(socket);
            }
            catch
            {
                socket.Dispose();
                return null;
            }
        }

        public async Task WriteAsync(byte[] data)
        {
            await _out.WriteAsync(data);
            await _out.FlushAsync();
        }

        public async Task<byte[]?> ReadAsync(TimeSpan timeout)
        {
            var buffer = new byte[512];
            var read = _in.ReadAsync(buffer, 0, buffer.Length);
            if (await Task.WhenAny(read, Task.Delay(timeout)) != read) return null;
            int n = await read;
            return n > 0 ? buffer.Take(n).ToArray() : null;
        }

        public void Dispose() => _socket.Dispose();
    }
}
