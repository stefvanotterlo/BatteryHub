using System.Diagnostics;
using BatteryHub.Services;
using BatteryHub.UI;
using Microsoft.Win32;

namespace BatteryHub;

/// <summary>Owns the taskbar strip, tray icon, menu, flyout, main window and the refresh loop.</summary>
public sealed class TrayApp : ApplicationContext
{
    public const string ShowSignalName = @"Local\BatteryHub.ShowWindow";

    readonly AppSettings _settings = AppSettings.Load();
    readonly HistoryStore _history = new();
    readonly KnownDevicesStore _known = new();
    readonly BluetoothBatteryProvider _bluetooth = new();
    readonly AirPodsScanner _airPods;
    readonly ControllerProvider _controllers = new();
    readonly GattBatteryReader _gatt = new();
    readonly LogitechHidppProvider _logitech = new();
    readonly VendorHeadphonesProvider _vendor = new();
    readonly SynchronizationContext _ui;

    // Bluetooth audio devices that can be (dis)connected from the popup, and the ones busy doing so.
    HashSet<string> _audioToggleable = new();
    readonly HashSet<string> _audioBusy = new();
    DateTime _lastAudioScan = DateTime.MinValue;

    readonly TaskbarWidget _widget = new();
    readonly List<TaskbarWidget> _otherMonitorWidgets = new(); // only with "Op alle schermen"
    readonly DesktopWidget _desktop;
    readonly MeetingGuard _meetings = new();
    readonly UpdateService _updates = new();
    StatusServer? _web;
    readonly NotifyIcon _mainIcon;
    readonly Dictionary<string, NotifyIcon> _deviceIcons = new();
    readonly ContextMenuStrip _menu = new();
    readonly FlyoutForm _flyout = new();
    MainWindow? _window;

    readonly System.Windows.Forms.Timer _pollTimer = new();
    readonly System.Windows.Forms.Timer _debounce = new() { Interval = 800 };
    readonly EventWaitHandle _showSignal;
    readonly RegisteredWaitHandle _showWait;

    List<BatteryDevice> _devices = new();
    readonly HashSet<string> _lowNotified = new();
    DateTime _lastRefresh;
    bool _refreshing, _refreshPending, _showFlyoutOnStart;
    Theme _theme = Theme.Current();

    public TrayApp(bool openWindow, bool showFlyout)
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _showFlyoutOnStart = showFlyout;
        _airPods = new AirPodsScanner((short)_settings.AirPodsMinRssi);

        _mainIcon = new NotifyIcon { Icon = AppInfo.Icon(SystemInformation.SmallIconSize.Width), Text = AppInfo.Name, ContextMenuStrip = _menu, Visible = true };
        _mainIcon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(null); };
        _mainIcon.MouseDoubleClick += (_, _) => ShowMainWindow();
        _menu.Opening += (_, _) => BuildMenu();
        BuildMenu();

        WireWidget(_widget);

        _desktop = new DesktopWidget(_settings.DesktopWidgetX, _settings.DesktopWidgetY);
        _desktop.OpenRequested += ShowMainWindow;
        _desktop.Moved += p => { _settings.DesktopWidgetX = p.X; _settings.DesktopWidgetY = p.Y; _settings.Save(); };
        _desktop.MenuRequested += p =>
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add($"{AppInfo.Name} openen", null, (_, _) => ShowMainWindow());
            menu.Items.Add("Widget verbergen", null, (_, _) =>
            {
                _settings.DesktopWidget = false;
                OnSettingsChanged();
                _window?.RefreshSettingsPage();
            });
            menu.Closed += (_, _) => _ui.Post(_ => menu.Dispose(), null);
            menu.Show(p);
        };

        // Outlook meetings + low headphones
        _meetings.Warning += text => _ui.Post(_ => Notify("Vergadering", text, ToolTipIcon.Warning), null);
        _meetings.DevicesProvider = () => _devices;
        _meetings.SettingsProvider = () => (_settings.MeetingGuard, _settings.MeetingGuardThreshold);
        _meetings.Start();

        ApplyWebStatus();
        _updates.UpdateAvailable += info => _ui.Post(_ => OnUpdateAvailable(info), null);
        if (_settings.AutoUpdate) _updates.Start();

        _flyout.RefreshClicked += () => _ = RefreshAsync();
        _flyout.OpenWindowClicked += ShowMainWindow;
        _flyout.MenuClicked += p => _menu.Show(p);
        _flyout.DeviceClicked += ShowDeviceMenu;
        _flyout.OrderChanged += OnOrderChanged;
        _flyout.ConnectToggleRequested += ToggleConnection;
        _flyout.CreateControl();

        _bluetooth.Changed += () => _ui.Post(_ => ScheduleRefresh(), null);
        _airPods.Updated += () => _ui.Post(_ => ScheduleRefresh(), null);
        _controllers.Changed += () => _ui.Post(_ => ScheduleRefresh(), null);
        _gatt.Updated += () => _ui.Post(_ => ScheduleRefresh(), null);
        _logitech.Updated += () => _ui.Post(_ => ScheduleRefresh(), null);
        _vendor.Updated += () => _ui.Post(_ => ScheduleRefresh(), null);
        _bluetooth.StartWatching();
        _airPods.Start();
        _controllers.Start();

        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = RefreshAsync(); };
        _pollTimer.Interval = Math.Max(10, _settings.RefreshSeconds) * 1000;
        _pollTimer.Tick += (_, _) => _ = RefreshAsync();
        _pollTimer.Start();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        // Starting the exe a second time opens the window of the running instance.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => _ui.Post(_ => ShowMainWindow(), null), null, -1, false);

        if (openWindow) ShowMainWindow();
        _ = RefreshAsync();
    }

    // ---------- Refresh ----------

    void ScheduleRefresh()
    {
        _debounce.Stop();
        _debounce.Start();
    }

    async Task RefreshAsync()
    {
        if (_refreshing) { _refreshPending = true; return; }
        _refreshing = true;
        try
        {
            _airPods.EnsureRunning();
            var snapshot = await _bluetooth.GetSnapshotAsync();
            var list = new List<BatteryDevice>(snapshot.Devices);

            foreach (var apple in snapshot.AppleAudio)
                list.Add(BuildAirPods(apple));

            // Sony/Bose: their own protocol is more precise (and has L/R/case) than what Windows reports.
            foreach (var d in list.Where(d => d.Kind == DeviceKind.Headphones && d.Source == "Bluetooth" && d.Id.StartsWith("bt:")))
                if (_vendor.Get(new OtherBluetoothDevice(d.Id, d.Name, Convert.ToUInt64(d.Id[3..], 16), d.Kind, d.Connected, false)) is { } v)
                    ApplyVendor(d, v);

            // Paired devices without a battery value from Windows: vendor protocol, or the standard GATT battery service.
            foreach (var o in snapshot.Others)
            {
                if (_vendor.Get(o) is { } v)
                {
                    var d = new BatteryDevice { Id = o.Id, Name = o.Name, Kind = o.Kind == DeviceKind.Unknown ? DeviceKind.Headphones : o.Kind, Connected = true };
                    ApplyVendor(d, v);
                    list.Add(d);
                }
                else if (o.Connected && (o.Kind == DeviceKind.Phone || o.LowEnergy) && _gatt.Get(o.Address) is int pct)
                {
                    list.Add(new BatteryDevice
                    {
                        Id = o.Id, Name = o.Name, Kind = o.Kind, Percent = pct, Connected = true,
                        Source = o.Kind == DeviceKind.Phone ? "Telefoon (Bluetooth)" : "Bluetooth LE (GATT)",
                    });
                }
            }

            list.AddRange(_controllers.GetDevices());
            // Logitech HID++: devices behind a receiver are new entries; Bluetooth ones enrich the existing entry
            // (Windows only gives their percentage; HID++ also says whether they are charging).
            foreach (var logi in _logitech.GetDevices())
            {
                var existing = list.FirstOrDefault(d => d.Id == logi.Id);
                if (existing == null) { list.Add(logi); continue; }
                if (!existing.Connected) continue;
                existing.Charging = logi.Charging;
                existing.Percent = logi.Percent ?? existing.Percent;
                existing.ChargingKnown = true;
            }
            RefreshAudioToggleable();

            if (_settings.ShowLaptopBattery && Laptop() is { } laptop)
                list.Add(laptop);

            MergeKnown(list);

            // Disconnected devices stay when we know their last state; others only with "Niet-verbonden apparaten tonen".
            if (!_settings.ShowDisconnected)
                list = list.Where(d => d.Connected || d.Stale).ToList();

            InferCharging(list);

            foreach (var d in list)
            {
                // Your own names and icons win over what the device reports
                if (_settings.CustomNames.TryGetValue(d.Id, out var name) && !string.IsNullOrWhiteSpace(name)) d.Name = name;
                if (_settings.CustomKinds.TryGetValue(d.Id, out var kind)) d.Kind = kind;
                // Prediction for the taskbar tooltip, the cards and the charging overview
                if (d.Connected && !d.Stale && !d.Charging && d.Percent is int p)
                    d.Remaining = _history.EstimateRemaining(d.Id, p);
            }

            _devices = Sort(list);
            _lastRefresh = DateTime.Now;
            _history.Record(_devices);
            _web?.Publish(_devices);

            PushToUi();
            CheckLowBattery();
            CheckConnectAndFull();
            CheckMaintenance();

            if (_showFlyoutOnStart) { _showFlyoutOnStart = false; ToggleFlyout(_widget.ScreenBounds); }
        }
        catch (Exception ex)
        {
            _mainIcon.Text = Truncate($"{AppInfo.Name} – fout: {ex.Message}");
        }
        finally
        {
            _refreshing = false;
            if (_refreshPending) { _refreshPending = false; _ = RefreshAsync(); }
        }
    }

    /// <summary>
    /// Live readings are remembered; devices without a live reading (disconnected, or AirPods silent in a
    /// closed case) get their last known values back, marked as Stale. Remembered devices that Windows no
    /// longer lists at all are added back too, so nothing jumps out of the list.
    /// </summary>
    void MergeKnown(List<BatteryDevice> list)
    {
        foreach (var d in list)
        {
            if (d.Kind == DeviceKind.Laptop) continue;
            if (d.Connected && d.Percent is not null)
            {
                _known.Remember(d);
            }
            else if (_known.TryGet(d.Id, out var k))
            {
                d.Percent = k.Percent;
                d.Parts = k.Parts;
                d.LastUpdated = k.Seen;
                d.Charging = false;
                d.Stale = true;
                if (string.IsNullOrWhiteSpace(d.Name)) d.Name = k.Name;
            }
            else if (!d.Connected && d.Percent is not null && _history.LastSeen(d.Id) is DateTime seen)
            {
                // Not remembered yet (e.g. first run of this version), but Windows still holds its last
                // battery value and our history knows when we last saw it: treat that as the last known state.
                d.LastUpdated = seen;
                d.Stale = true;
            }
        }

        foreach (var k in _known.All)
        {
            if (list.Any(d => d.Id == k.Id)) continue;
            list.Add(new BatteryDevice
            {
                Id = k.Id, Name = k.Name, Kind = k.Kind, Percent = k.Percent, Parts = k.Parts,
                LastUpdated = k.Seen, Source = k.Source, Connected = false, Stale = true,
            });
        }
        _known.SaveIfNeeded();
    }

    // Last live level per device and when it last went up (for devices that don't report charging)
    readonly Dictionary<string, (int Percent, DateTime LastRise)> _rises = new();

    /// <summary>
    /// Plain Bluetooth devices only report a percentage. When it goes up, the device is on the charger:
    /// show it as charging until it stops rising for a while, reaches 100% or goes down again.
    /// </summary>
    void InferCharging(List<BatteryDevice> list)
    {
        var now = DateTime.Now;
        foreach (var d in list)
        {
            if (!d.Connected || d.Stale || d.Percent is not int p) continue;
            bool knows = d.ChargingKnown || d.Parts.Count > 0 || d.Kind is DeviceKind.Laptop or DeviceKind.Gamepad || d.Source is "Sony" or "Bose";
            if (knows) { _rises.Remove(d.Id); continue; }

            if (_rises.TryGetValue(d.Id, out var prev))
            {
                var lastRise = p > prev.Percent ? now : p < prev.Percent ? DateTime.MinValue : prev.LastRise;
                _rises[d.Id] = (p, lastRise);
                if (p < 100 && now - lastRise < TimeSpan.FromMinutes(20)) d.Charging = true;
            }
            else _rises[d.Id] = (p, DateTime.MinValue);
        }
    }

    static void ApplyVendor(BatteryDevice d, VendorReading v)
    {
        d.Percent = v.Percent;
        d.Parts = v.Parts;
        d.Charging = v.Charging;
        d.LastUpdated = v.At;
        d.Source = v.Vendor;
    }

    // ---------- Connect / disconnect Bluetooth audio ----------

    void RefreshAudioToggleable()
    {
        if (DateTime.Now - _lastAudioScan < TimeSpan.FromSeconds(60)) return;
        _lastAudioScan = DateTime.Now;
        Task.Run(BluetoothAudioControl.SupportedAddresses).ContinueWith(t => _ui.Post(_ =>
        {
            if (t.IsCompletedSuccessfully) _audioToggleable = t.Result.Select(a => "bt:" + a).ToHashSet();
            _flyout.SetConnectState(_audioToggleable, _audioBusy);
        }, null));
    }

    void ToggleConnection(BatteryDevice device)
    {
        if (!_audioToggleable.Contains(device.Id) || !_audioBusy.Add(device.Id)) return;
        _flyout.SetConnectState(_audioToggleable, _audioBusy);
        string address = device.Id[3..];
        bool connect = !device.Connected;
        Task.Run(() => connect ? BluetoothAudioControl.Connect(address) : BluetoothAudioControl.Disconnect(address))
            .ContinueWith(async t =>
            {
                bool ok = t.IsCompletedSuccessfully && t.Result;
                await Task.Delay(ok ? 4000 : 0); // give Windows a moment to (dis)connect
                _ui.Post(_ =>
                {
                    _audioBusy.Remove(device.Id);
                    _flyout.SetConnectState(_audioToggleable, _audioBusy);
                    if (!ok) Notify(device.Name, connect ? "Verbinden is niet gelukt. Staat het apparaat aan en in de buurt?" : "Loskoppelen is niet gelukt.", ToolTipIcon.Warning);
                    _ = RefreshAsync();
                }, null);
            });
    }

    /// <summary>The user's own order first (from dragging in the popup), then everything else as before.</summary>
    List<BatteryDevice> Sort(IEnumerable<BatteryDevice> devices)
    {
        var order = _settings.DeviceOrder;
        return devices
            .OrderBy(d => order.IndexOf(d.Id) is int i and >= 0 ? i : int.MaxValue)
            .ThenBy(d => d.Kind == DeviceKind.Laptop)
            .ThenBy(d => !d.Connected)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    void OnOrderChanged(IReadOnlyList<string> ids)
    {
        // Keep devices that aren't shown right now (e.g. switched off) after the visible ones.
        _settings.DeviceOrder = ids.Concat(_settings.DeviceOrder.Where(id => !ids.Contains(id))).ToList();
        _settings.Save();
        _devices = Sort(_devices);
        PushToUi();
    }

    void PushToUi()
    {
        var hidden = _settings.HiddenInTray.ToHashSet();
        var inTaskbar = _devices.Where(d => (d.Connected || d.Stale) && !hidden.Contains(d.Id)).ToList();

        // One strip per taskbar: the main one, plus the other monitors when "Op alle schermen" is on.
        int wanted = _settings.AllMonitors ? TaskbarWidget.SecondaryTaskbarCount() : 0;
        while (_otherMonitorWidgets.Count < wanted)
        {
            var w = new TaskbarWidget(_otherMonitorWidgets.Count + 1);
            WireWidget(w);
            _otherMonitorWidgets.Add(w);
        }
        while (_otherMonitorWidgets.Count > wanted)
        {
            _otherMonitorWidgets[^1].Dispose();
            _otherMonitorWidgets.RemoveAt(_otherMonitorWidgets.Count - 1);
        }
        foreach (var w in _otherMonitorWidgets.Prepend(_widget))
            w.Update(inTaskbar, _theme, _settings.LowBatteryThreshold, _settings.ShowTaskbarWidget, _settings.TaskbarWidgetPosition,
                _settings.TaskbarStyle, _settings.ChargingAnimation, _settings.ShowPrediction);

        UpdateTrayIcons(inTaskbar);
        _flyout.SetData(_devices, hidden, _lastRefresh, _settings.LowBatteryThreshold);
        _window?.SetData(_devices, _lastRefresh);
        _desktop.Update(inTaskbar, _settings.DesktopWidget, _settings.LowBatteryThreshold);
    }

    void WireWidget(TaskbarWidget w)
    {
        w.Clicked += bounds => ToggleFlyout(bounds);
        w.RightClicked += p => _menu.Show(p);
        w.PositionChanged += position =>
        {
            // Dropped somewhere else: remember it for the next start (shared by all monitors).
            _settings.TaskbarWidgetPosition = Math.Round(position, 4);
            _settings.Save();
            _window?.RefreshSettingsPage();
            PushToUi();
        };
    }

    BatteryDevice BuildAirPods(AppleAudioDevice apple)
    {
        var device = new BatteryDevice
        {
            Id = apple.Id,
            Name = string.IsNullOrWhiteSpace(apple.Name) ? AirPodsScanner.ModelName(apple.ProductId ?? 0) : apple.Name,
            Kind = DeviceKind.Headphones,
            Connected = apple.Connected,
            Source = "Apple BLE",
        };

        // Only trust advertisements while our AirPods are actually connected (others nearby broadcast too).
        var ad = apple.Connected ? _airPods.GetLatest(apple.ProductId, TimeSpan.FromMinutes(30)) : null;
        if (ad != null)
        {
            bool single = apple.ProductId is 0x200A or 0x201F; // AirPods Max: one battery
            var parts = new List<BatteryPart>();
            if (single)
                parts.Add(new BatteryPart("Batterij", ad.Left ?? ad.Right, ad.LeftCharging || ad.RightCharging));
            else
            {
                parts.Add(new BatteryPart("L", ad.Left, ad.LeftCharging));
                parts.Add(new BatteryPart("R", ad.Right, ad.RightCharging));
                parts.Add(new BatteryPart("Case", ad.Case, ad.CaseCharging));
            }
            device.Parts = parts;

            var buds = new[] { ad.Left, ad.Right }.Where(v => v.HasValue).Select(v => v!.Value).ToList();
            device.Percent = buds.Count > 0 ? buds.Min() : ad.Case;
            device.Charging = buds.Count > 0 ? (ad.Left is null || ad.LeftCharging) && (ad.Right is null || ad.RightCharging) : ad.CaseCharging;
            device.LastUpdated = ad.Seen;
        }
        return device;
    }

    static BatteryDevice? Laptop()
    {
        var ps = SystemInformation.PowerStatus;
        if (ps.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery) || ps.BatteryLifePercent > 1f) return null;
        return new BatteryDevice
        {
            Id = "system:laptop",
            Name = "Deze laptop",
            Kind = DeviceKind.Laptop,
            Percent = (int)Math.Round(ps.BatteryLifePercent * 100),
            Charging = ps.PowerLineStatus == PowerLineStatus.Online && ps.BatteryLifePercent < 1f,
            Connected = true,
            Source = ps.PowerLineStatus == PowerLineStatus.Online ? "Op netstroom" : "Op batterij",
        };
    }

    // ---------- Tray icons (system tray / ^ area) ----------

    void UpdateTrayIcons(List<BatteryDevice> visible)
    {
        bool perDevice = _settings.TrayIconPerDevice && visible.Count > 0;

        foreach (var id in _deviceIcons.Keys.Where(id => !perDevice || visible.All(d => d.Id != id)).ToList())
        {
            _deviceIcons[id].Visible = false;
            _deviceIcons[id].Icon?.Dispose();
            _deviceIcons[id].Dispose();
            _deviceIcons.Remove(id);
        }

        if (perDevice)
        {
            foreach (var d in visible)
            {
                if (!_deviceIcons.TryGetValue(d.Id, out var icon))
                {
                    icon = new NotifyIcon { ContextMenuStrip = _menu };
                    icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleFlyout(null); };
                    icon.MouseDoubleClick += (_, _) => ShowMainWindow();
                    _deviceIcons[d.Id] = icon;
                }
                SetIcon(icon, IconRenderer.Percent(d.Percent, d.Charging, d.Connected, _theme, _settings.LowBatteryThreshold));
                icon.Text = Truncate(TooltipLine(d));
                icon.Visible = true;
            }
            _mainIcon.Visible = false;
        }
        else
        {
            var lowest = visible.Where(d => d.Percent.HasValue && d.Kind != DeviceKind.Laptop).OrderBy(d => d.Percent).FirstOrDefault();
            SetIcon(_mainIcon, lowest is null
                ? AppInfo.Icon(SystemInformation.SmallIconSize.Width)
                : IconRenderer.Percent(lowest.Percent, lowest.Charging, true, _theme, _settings.LowBatteryThreshold));
            _mainIcon.Text = Truncate(_devices.Count == 0
                ? $"{AppInfo.Name} – geen apparaten"
                : string.Join("\n", _devices.Select(TooltipLine)));
            _mainIcon.Visible = true;
        }
    }

    static void SetIcon(NotifyIcon target, Icon icon)
    {
        var old = target.Icon;
        target.Icon = icon;
        old?.Dispose();
    }

    static string TooltipLine(BatteryDevice d)
    {
        string value = d.Parts.Count > 1
            ? string.Join(" ", d.Parts.Where(p => p.Percent.HasValue).Select(p => $"{p.Label} {p.Percent}%"))
            : d.Percent is int p ? $"{p}%" : "onbekend";
        return $"{d.Name}: {value}{(d.Charging ? " (laadt)" : "")}";
    }

    static string Truncate(string s) => s.Length <= 127 ? s : s[..124] + "...";

    // ---------- Windows ----------

    void ToggleFlyout(Rectangle? anchor)
    {
        if (_flyout.Visible) { _flyout.Hide(); return; }
        // A click on the strip first deactivates (hides) the flyout; don't immediately reopen it.
        if (DateTime.Now - _flyout.LastHidden < TimeSpan.FromMilliseconds(300)) return;
        _flyout.ShowFlyout(anchor is Rectangle r && r != Rectangle.Empty ? r : null);
        if (DateTime.Now - _lastRefresh > TimeSpan.FromSeconds(10)) _ = RefreshAsync();
    }

    void ShowMainWindow()
    {
        if (_window == null || _window.IsDisposed)
        {
            _window = new MainWindow(_settings, _history, OnSettingsChanged);
            _window.RefreshRequested += () => _ = RefreshAsync();
            _window.DeviceMenuRequested += ShowDeviceMenu;
            _window.CheckUpdatesRequested += CheckForUpdatesNow;
            _window.InstallUpdateRequested += InstallUpdate;
            _window.NewWebPinRequested += () => { NewWebPin(); _window?.RefreshSettingsPage(); };
            _window.SetUpdate(_updates.Latest);
            _window.WebUrlProvider = () => _web?.Url;
            _window.TestNotificationRequested += () =>
            {
                var sample = _devices.FirstOrDefault(d => d.Kind != DeviceKind.Laptop);
                var icon = _deviceIcons.Values.FirstOrDefault() ?? _mainIcon;
                icon.ShowBalloonTip(5000, "Batterij bijna leeg",
                    $"{sample?.Name ?? "Je muis"} heeft nog {Math.Max(1, _settings.LowBatteryThreshold - 2)}%. (testmelding)", ToolTipIcon.Warning);
            };
            _window.SetData(_devices, _lastRefresh == default ? DateTime.Now : _lastRefresh);
        }
        _window.ShowWindow();
    }

    void ResetWidgetPosition()
    {
        _settings.TaskbarWidgetPosition = null;
        OnSettingsChanged();
        _window?.RefreshSettingsPage();
    }

    void OnSettingsChanged()
    {
        _settings.Save();
        _lowNotified.Clear();
        ApplyWebStatus();
        if (_settings.AutoUpdate) _updates.Start(); else _updates.Stop();
        _ = RefreshAsync();
    }

    // ---------- Notifications ----------

    void CheckLowBattery()
    {
        int threshold = _settings.LowBatteryThreshold;
        foreach (var d in _devices)
        {
            if (d.Kind == DeviceKind.Laptop || d.Percent is not int p || !d.Connected || d.Stale) continue;

            if (threshold > 0 && p <= threshold && !d.Charging)
            {
                if (_lowNotified.Add(d.Id))
                {
                    var icon = _deviceIcons.GetValueOrDefault(d.Id) ?? _deviceIcons.Values.FirstOrDefault() ?? _mainIcon;
                    icon.ShowBalloonTip(5000, "Batterij bijna leeg", $"{d.Name} heeft nog {p}%.", ToolTipIcon.Warning);
                }
            }
            else if (p > threshold + 5 || d.Charging)
            {
                _lowNotified.Remove(d.Id);
            }
        }
    }

    // ---------- Connect / fully charged notifications ----------

    Dictionary<string, bool>? _wasConnected;                   // null until the first refresh: no "connected" spam at startup
    readonly Dictionary<string, DateTime> _pendingConnect = new(); // connected, waiting for a first battery reading
    readonly Dictionary<string, int> _lastLevels = new();         // "id" and "id|Case" → last live percentage

    void CheckConnectAndFull()
    {
        var now = DateTime.Now;
        var current = _devices.ToDictionary(d => d.Id, d => d.Connected);

        // Newly connected devices (not on the very first refresh)
        if (_wasConnected != null)
            foreach (var d in _devices.Where(d => d.Connected && d.Kind != DeviceKind.Laptop))
                if (!_wasConnected.TryGetValue(d.Id, out bool was) || !was)
                    _pendingConnect[d.Id] = now;
        _wasConnected = current;

        // AirPods need a few seconds before their first battery broadcast: wait for a live value (max 20 s).
        foreach (var (id, since) in _pendingConnect.ToList())
        {
            var d = _devices.FirstOrDefault(x => x.Id == id);
            if (d == null || !d.Connected) { _pendingConnect.Remove(id); continue; }
            bool live = !d.Stale && d.Percent is not null;
            if (!live && now - since < TimeSpan.FromSeconds(20)) continue;
            _pendingConnect.Remove(id);
            if (_settings.NotifyOnConnect)
                Notify($"{d.Name} verbonden", live ? BatterySummary(d) : "Batterijniveau volgt zodra het apparaat het doorgeeft.", ToolTipIcon.Info);
        }
        if (_pendingConnect.Count > 0) ScheduleRefresh(); // check again soon for the first reading

        // Fully charged: a live value that went from below 100 to 100 (device itself, and the AirPods case)
        foreach (var d in _devices.Where(d => d.Connected && !d.Stale))
        {
            var levels = new List<(string Key, string What, int? Value)> { (d.Id, d.Name, d.Parts.Count > 1 ? null : d.Percent) };
            foreach (var part in d.Parts)
                levels.Add(($"{d.Id}|{part.Label}", part.Label switch
                {
                    "L" => $"{d.Name} (links)", "R" => $"{d.Name} (rechts)", "Case" => $"De case van {d.Name}", _ => d.Name,
                }, part.Percent));

            foreach (var (key, what, value) in levels)
            {
                if (value is not int v) continue;
                bool wasBelow = _lastLevels.TryGetValue(key, out int prev) && prev < 100;
                _lastLevels[key] = v;
                if (wasBelow && v >= 100 && _settings.NotifyWhenFull)
                    Notify("Volledig opgeladen", $"{what} is volledig opgeladen. Je kunt de lader loskoppelen.", ToolTipIcon.Info);
            }
        }
    }

    // ---------- Updates ----------

    void OnUpdateAvailable(UpdateInfo info)
    {
        _window?.SetUpdate(info);
        if (_settings.SkippedVersion == info.Version.ToString()) return;
        Notify("Update beschikbaar", $"{AppInfo.Name} {info.Version} is klaar om te installeren. Kies Bijwerken in het menu of bij Instellingen.", ToolTipIcon.Info);
    }

    async void InstallUpdate(UpdateInfo info)
    {
        Notify("Bijwerken", $"{AppInfo.Name} {info.Version} wordt gedownload…", ToolTipIcon.Info);
        if (await UpdateService.InstallAsync(info)) ExitThread(); // the new version takes over from here
        else Notify("Bijwerken", "Downloaden is niet gelukt. Probeer het later nog eens.", ToolTipIcon.Warning);
    }

    async void CheckForUpdatesNow()
    {
        var info = await _updates.CheckAsync();
        _window?.SetUpdate(info);
        if (info == null) Notify("Updates", $"Je hebt de nieuwste versie ({AppInfo.Version}).", ToolTipIcon.Info);
    }

    // ---------- Status page for the phone ----------

    /// <summary>Starts or stops the PIN-protected status page according to the settings.</summary>
    void ApplyWebStatus()
    {
        if (!_settings.WebStatus)
        {
            _web?.Dispose();
            _web = null;
            return;
        }
        if (string.IsNullOrEmpty(_settings.WebPin)) { _settings.WebPin = StatusServer.NewPin(); _settings.Save(); }
        if (_web != null && _web.Port == _settings.WebPort) return;
        _web?.Dispose();
        try
        {
            _web = new StatusServer(_settings.WebPort, _settings.WebPin);
            _web.Publish(_devices);
        }
        catch (Exception ex)
        {
            _web = null;
            Notify("Statuspagina", $"De statuspagina kon niet starten: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    public void NewWebPin()
    {
        _settings.WebPin = StatusServer.NewPin();
        _settings.Save();
        _web?.Dispose();
        _web = null;
        ApplyWebStatus();
    }

    DateTime _lastMaintenanceCheck = DateTime.MinValue;

    /// <summary>Once a day: devices that haven't connected for 3 weeks get one "still using this?" notice.</summary>
    void CheckMaintenance()
    {
        // Reconnected devices may be reported again later
        bool changed = _settings.MaintenanceNotified.RemoveAll(id => _devices.Any(d => d.Id == id && d.Connected)) > 0;

        if (_settings.MaintenanceNotifications && DateTime.Now - _lastMaintenanceCheck > TimeSpan.FromHours(24))
        {
            _lastMaintenanceCheck = DateTime.Now;
            foreach (var d in _devices.Where(d => !d.Connected && d.Stale && DateTime.Now - d.LastUpdated > TimeSpan.FromDays(21)))
            {
                if (_settings.MaintenanceNotified.Contains(d.Id)) continue;
                _settings.MaintenanceNotified.Add(d.Id);
                changed = true;
                int days = (int)(DateTime.Now - d.LastUpdated).TotalDays;
                Notify("Gebruik je dit nog?",
                    $"{d.Name} heeft al {days} dagen geen verbinding gehad. Klik er in {AppInfo.Name} op en kies Vergeten om het weg te halen.",
                    ToolTipIcon.Info);
                break; // one at a time
            }
        }
        if (changed) _settings.Save();
    }

    static string BatterySummary(BatteryDevice d)
    {
        var parts = d.Parts.Where(p => p.Percent.HasValue).ToList();
        if (parts.Count > 1)
            return string.Join("  ·  ", parts.Select(p => $"{(p.Label == "Case" ? "case" : p.Label)} {p.Percent}%"));
        return d.Percent is int p2 ? $"Batterij {p2}%{(d.Charging ? ", wordt opgeladen" : "")}" : "Batterijniveau onbekend";
    }

    void Notify(string title, string text, ToolTipIcon icon)
    {
        var target = _mainIcon.Visible ? _mainIcon : _deviceIcons.Values.FirstOrDefault(i => i.Visible) ?? _mainIcon;
        target.ShowBalloonTip(5000, title, text, icon);
    }

    // ---------- Menus ----------

    void BuildMenu()
    {
        _menu.Items.Clear();

        var open = new ToolStripMenuItem($"{AppInfo.Name} openen", null, (_, _) => ShowMainWindow());
        open.Font = new Font(open.Font, FontStyle.Bold);
        _menu.Items.Add(open);
        _menu.Items.Add("Nu vernieuwen", null, (_, _) => _ = RefreshAsync());
        if (_updates.Latest is { } update)
        {
            var item = new ToolStripMenuItem($"Bijwerken naar {update.Version}", null, (_, _) => InstallUpdate(update));
            item.Font = new Font(item.Font, FontStyle.Bold);
            _menu.Items.Add(item);
        }
        _menu.Items.Add(new ToolStripSeparator());

        _menu.Items.Add(Toggle("Batterijen in de taakbalk", () => _settings.ShowTaskbarWidget, v => _settings.ShowTaskbarWidget = v));
        var reset = new ToolStripMenuItem("Positie herstellen (naast de klok)", null, (_, _) => ResetWidgetPosition())
        {
            Enabled = _settings.TaskbarWidgetPosition.HasValue,
        };
        _menu.Items.Add(reset);
        _menu.Items.Add(Toggle("Losse pictogrammen in systeemvak", () => _settings.TrayIconPerDevice, v => _settings.TrayIconPerDevice = v));
        _menu.Items.Add(Toggle("Laptopbatterij tonen", () => _settings.ShowLaptopBattery, v => _settings.ShowLaptopBattery = v));

        var warn = new ToolStripMenuItem("Waarschuwing bij lage batterij");
        foreach (int level in new[] { 0, 10, 15, 20, 25, 30 })
        {
            var item = new ToolStripMenuItem(level == 0 ? "Uit" : $"Onder {level}%") { Checked = _settings.LowBatteryThreshold == level };
            item.Click += (_, _) => { _settings.LowBatteryThreshold = level; OnSettingsChanged(); };
            warn.DropDownItems.Add(item);
        }
        _menu.Items.Add(warn);

        var autostart = new ToolStripMenuItem("Starten met Windows") { Checked = Autostart.IsEnabled };
        autostart.Click += (_, _) =>
        {
            try { Autostart.Set(!Autostart.IsEnabled); } catch (Exception ex) { MessageBox.Show(ex.Message, AppInfo.Name); }
        };
        _menu.Items.Add(autostart);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Bluetooth-instellingen…", null, (_, _) => OpenUri("ms-settings:bluetooth"));
        _menu.Items.Add("Afsluiten", null, (_, _) => ExitThread());
    }

    ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new ToolStripMenuItem(text) { Checked = get() };
        item.Click += (_, _) => { set(!get()); OnSettingsChanged(); };
        return item;
    }

    void ShowDeviceMenu(BatteryDevice device, Point screenPoint)
    {
        var menu = new ContextMenuStrip();
        bool hidden = _settings.HiddenInTray.Contains(device.Id);

        if (_audioToggleable.Contains(device.Id))
        {
            var toggle = new ToolStripMenuItem(device.Connected ? "Loskoppelen" : "Verbinden", null, (_, _) => ToggleConnection(device))
            {
                Enabled = !_audioBusy.Contains(device.Id),
                Font = new Font(menu.Font, FontStyle.Bold),
            };
            menu.Items.Add(toggle);
        }

        if (device.Connected && device.Id.StartsWith("bt:") && _vendor.Supports(Convert.ToUInt64(device.Id[3..], 16)))
        {
            ulong address = Convert.ToUInt64(device.Id[3..], 16);
            var noise = new ToolStripMenuItem("Noise cancelling (proef)");
            foreach (var (label, mode) in new[] { ("Aan", NoiseMode.NoiseCancelling), ("Omgevingsgeluid", NoiseMode.Ambient), ("Uit", NoiseMode.Off) })
                noise.DropDownItems.Add(label, null, async (_, _) =>
                {
                    bool ok = await _vendor.SetNoiseModeAsync(address, mode);
                    if (!ok) Notify(device.Name, "Noise cancelling instellen is niet gelukt. Dit model wordt mogelijk (nog) niet ondersteund.", ToolTipIcon.Warning);
                });
            menu.Items.Add(noise);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());

        if (device.Kind != DeviceKind.Laptop)
            menu.Items.Add("Naam en icoon aanpassen…", null, (_, _) =>
            {
                using var dialog = new RenameDialog(device.Name, device.Kind);
                if (dialog.ShowDialog() != DialogResult.OK) return;
                if (dialog.Reset)
                {
                    _settings.CustomNames.Remove(device.Id);
                    _settings.CustomKinds.Remove(device.Id);
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(dialog.ChosenName)) _settings.CustomNames.Remove(device.Id);
                    else _settings.CustomNames[device.Id] = dialog.ChosenName;
                    _settings.CustomKinds[device.Id] = dialog.ChosenKind;
                }
                OnSettingsChanged();
            });
        menu.Items.Add(hidden ? "Tonen in taakbalk" : "Verbergen in taakbalk", null, (_, _) =>
        {
            if (hidden) _settings.HiddenInTray.Remove(device.Id); else _settings.HiddenInTray.Add(device.Id);
            OnSettingsChanged();
        });
        if (!device.Connected && device.Stale)
        {
            // A device you no longer use: drop its remembered values so it leaves the list.
            menu.Items.Add("Vergeten", null, (_, _) =>
            {
                _known.Forget(device.Id);
                _ = RefreshAsync();
            });
        }
        if (device.Kind != DeviceKind.Laptop)
            menu.Items.Add("Bluetooth-instellingen…", null, (_, _) => OpenUri("ms-settings:bluetooth"));
        else
            menu.Items.Add("Energie-instellingen…", null, (_, _) => OpenUri("ms-settings:batterysaver"));
        menu.Closed += (_, _) => _ui.Post(_ => menu.Dispose(), null);
        menu.Show(screenPoint);
    }

    static void OpenUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    // ---------- System events ----------

    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        var theme = Theme.Current();
        if (theme == _theme) return;
        _theme = theme;
        _ui.Post(_ => { PushToUi(); _window?.ApplyTheme(); }, null);
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // After sleep, Bluetooth needs a moment to reconnect; StatusChange covers the laptop battery.
        _ui.Post(_ => ScheduleRefresh(), null);
        if (e.Mode == PowerModes.Resume)
            _ = Task.Delay(8000).ContinueWith(_ => _ui.Post(__ => ScheduleRefresh(), null));
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _showWait.Unregister(null);
        _showSignal.Dispose();
        _pollTimer.Stop();
        _history.Save();
        _known.SaveIfNeeded(force: true);
        _airPods.Dispose();
        _controllers.Dispose();
        _logitech.Dispose();
        _bluetooth.Dispose();
        _widget.Dispose();
        foreach (var w in _otherMonitorWidgets) w.Dispose();
        _desktop.Dispose();
        _web?.Dispose();
        _meetings.Dispose();
        _mainIcon.Visible = false;
        _mainIcon.Dispose();
        foreach (var icon in _deviceIcons.Values) { icon.Visible = false; icon.Dispose(); }
        _flyout.Dispose();
        _window?.Dispose();
        base.ExitThreadCore();
    }
}
