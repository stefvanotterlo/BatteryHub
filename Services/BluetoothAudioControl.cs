using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace BatteryHub.Services;

/// <summary>
/// Connects or disconnects paired Bluetooth audio devices (AirPods, headsets, speakers) — the same thing the
/// "Connect" button in Windows' Bluetooth settings does. Each Bluetooth audio device has kernel-streaming
/// filters (A2DP for music, Hands-Free for calls); sending them the one-shot reconnect/disconnect property
/// makes Windows (dis)connect the device.
/// </summary>
public static class BluetoothAudioControl
{
    static readonly Guid KsPropSetBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    const uint OneShotReconnect = 0, OneShotDisconnect = 1, KsPropertyTypeGet = 1;
    static readonly Regex AddressInId = new(@"&([0-9a-f]{12})_c0", RegexOptions.IgnoreCase);

    /// <summary>Bluetooth addresses (12 hex, upper case) that have audio filters we can (dis)connect.</summary>
    public static HashSet<string> SupportedAddresses()
    {
        try { return Discover().Keys.ToHashSet(); }
        catch { return new HashSet<string>(); }
    }

    public static bool Connect(string address) => Send(address, OneShotReconnect);
    public static bool Disconnect(string address) => Send(address, OneShotDisconnect);

    static bool Send(string address, uint property)
    {
        if (!Discover().TryGetValue(address.ToUpperInvariant(), out var filterIds)) return false;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        bool any = false;
        try
        {
            foreach (var id in filterIds)
            {
                object? ks = null;
                try
                {
                    if (enumerator.GetDevice(id, out var filter) != 0 || filter == null) continue;
                    var iid = typeof(IKsControl).GUID;
                    if (filter.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out ks) != 0) continue;
                    var prop = new KSPROPERTY { Set = KsPropSetBtAudio, Id = property, Flags = KsPropertyTypeGet };
                    int hr = ((IKsControl)ks).KsProperty(ref prop, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
                    any |= hr == 0;
                    Marshal.ReleaseComObject(filter);
                }
                catch { }
                finally { if (ks != null) Marshal.ReleaseComObject(ks); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return any;
    }

    /// <summary>Address → the device ids of its Bluetooth KS filters, found through the audio endpoints.</summary>
    static Dictionary<string, List<string>> Discover()
    {
        var result = new Dictionary<string, List<string>>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            // eAll = 2, every state (also "not present" = disconnected Bluetooth devices) = 0xF
            if (enumerator.EnumAudioEndpoints(2, 0xF, out var endpoints) != 0 || endpoints == null) return result;
            endpoints.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (endpoints.Item(i, out var endpoint) != 0 || endpoint == null) continue;
                object? topoObj = null;
                try
                {
                    var iid = typeof(IDeviceTopology).GUID;
                    if (endpoint.Activate(ref iid, 23, IntPtr.Zero, out topoObj) != 0) continue;
                    var topology = (IDeviceTopology)topoObj;
                    if (topology.GetConnector(0, out var connector) != 0 || connector == null) continue;
                    if (connector.GetDeviceIdConnectedTo(out var filterId) != 0 || string.IsNullOrEmpty(filterId)) continue;
                    if (!filterId.Contains("bth", StringComparison.OrdinalIgnoreCase)) continue; // only Bluetooth filters

                    var m = AddressInId.Match(filterId);
                    if (!m.Success) continue;
                    string address = m.Groups[1].Value.ToUpperInvariant();
                    if (!result.TryGetValue(address, out var list)) result[address] = list = new List<string>();
                    if (!list.Contains(filterId)) list.Add(filterId);
                    Marshal.ReleaseComObject(connector);
                }
                catch { }
                finally
                {
                    if (topoObj != null) Marshal.ReleaseComObject(topoObj);
                    Marshal.ReleaseComObject(endpoint);
                }
            }
            Marshal.ReleaseComObject(endpoints);
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return result;
    }

    #region COM interop (Core Audio + kernel streaming)
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
        [PreserveSig] int GetSubunitCount(out uint count);
        [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
        [PreserveSig] int GetPartById(uint id, out IntPtr part);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSignalPath(IntPtr from, IntPtr to, bool rejectMixedPaths, out IntPtr parts);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        [PreserveSig] int GetConnectorType(out int type); // "GetType" in the SDK; only the slot order matters
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IConnector other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected(out bool connected);
        [PreserveSig] int GetConnectedTo(out IConnector other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KSPROPERTY
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY property, uint propertyLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsEvent(IntPtr evt, uint eventLength, IntPtr data, uint dataLength, out uint bytesReturned);
    }
    #endregion
}
