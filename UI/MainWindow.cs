using System.Runtime.InteropServices;
using BatteryHub.Services;

namespace BatteryHub.UI;

/// <summary>
/// The big app window, laid out like Windows Settings: a sidebar on the left with
/// Apparaten / Geschiedenis / Meldingen / Instellingen, and the chosen page on the right.
/// </summary>
public sealed class MainWindow : Form
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    enum Page { Devices, Charging, History, Alerts, Settings }

    readonly AppSettings _settings;
    readonly HistoryStore _history;
    readonly Action _settingsChanged;

    readonly Sidebar _sidebar = new();
    readonly PageHeader _pageHeader = new();
    readonly Panel _content = new() { Dock = DockStyle.Fill };
    readonly FlowLayoutPanel _devicesPage = new();
    readonly FlowLayoutPanel _historyPage = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false };
    TimeSpan _historyRange = TimeSpan.FromHours(24);
    readonly SegmentedControl _range = new();
    readonly FlowLayoutPanel _formPage = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false };
    // The pages scroll inside these, with a thin see-through scrollbar instead of the white Windows one.
    readonly ScrollHost _devicesHost, _historyHost, _formHost, _chargeHost;
    readonly FlowLayoutPanel _chargePage = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false };
    readonly Label _empty = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill, Visible = false };

    IReadOnlyList<BatteryDevice> _devices = Array.Empty<BatteryDevice>();
    DateTime _updated;
    Page _page = Page.Devices;
    Theme _theme = Theme.Current();

    public event Action? RefreshRequested;
    public event Action? TestNotificationRequested;
    public event Action<BatteryDevice, Point>? DeviceMenuRequested;
    public event Action? CheckUpdatesRequested;
    public event Action<UpdateInfo>? InstallUpdateRequested;
    public event Action? NewWebPinRequested;
    /// <summary>The status page address while it runs (null when off).</summary>
    public Func<string?>? WebUrlProvider { get; set; }
    UpdateInfo? _update;

    public void SetUpdate(UpdateInfo? update)
    {
        _update = update;
        if (_page == Page.Settings) BuildFormPage();
    }

    public MainWindow(AppSettings settings, HistoryStore history, Action settingsChanged)
    {
        _settings = settings;
        _history = history;
        _settingsChanged = settingsChanged;

        Text = AppInfo.Name;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(S(1060), S(720));
        MinimumSize = new Size(S(720), S(500));
        Font = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        DoubleBuffered = true;
        Icon = AppInfo.Icon();

        _sidebar.Dock = DockStyle.Left;
        _sidebar.Width = S(250);
        _sidebar.Items = new[]
        {
            ("", "Apparaten"),
            ("\uEBB5", "Opladen"),
            ("", "Geschiedenis"),
            ("", "Meldingen"),
            ("", "Instellingen"),
        };
        _sidebar.SelectedChanged += i => ShowPage((Page)i);
        _sidebar.RefreshClicked += () => RefreshRequested?.Invoke();

        _pageHeader.Dock = DockStyle.Top;
        _pageHeader.Height = S(92);

        _devicesPage.Padding = new Padding(S(28), S(4), S(28), S(24));
        _formPage.Padding = new Padding(S(36), S(4), S(36), S(24));
        _empty.Text = "Geen verbonden apparaten met batterij-informatie gevonden.\nControleer of Bluetooth aan staat en je apparaten verbonden zijn.";

        _range.Options = new[] { "24 uur", "7 dagen" };
        _range.SelectedIndexChanged += (_, _) => { _historyRange = _range.SelectedIndex == 0 ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7); UpdateHistory(); };
        _historyPage.Padding = new Padding(S(36), S(4), S(36), S(8));
        _historyPage.Resize += (_, _) => SizeHistoryPanels();

        _devicesHost = new ScrollHost(_devicesPage) { Dock = DockStyle.Fill };
        _historyHost = new ScrollHost(_historyPage) { Dock = DockStyle.Fill, Visible = false };
        _formHost = new ScrollHost(_formPage) { Dock = DockStyle.Fill, Visible = false };
        _content.Controls.Add(_devicesHost);
        _content.Controls.Add(_historyHost);
        _content.Controls.Add(_formHost);
        _chargeHost = new ScrollHost(_chargePage) { Dock = DockStyle.Fill, Visible = false };
        _chargePage.Padding = new Padding(S(36), S(4), S(36), S(8));
        _chargePage.Resize += (_, _) => SizeChargeRows();
        _content.Controls.Add(_chargeHost);
        _content.Controls.Add(_empty);
        _content.Controls.Add(_pageHeader);
        Controls.Add(_content);
        Controls.Add(_sidebar);

        _formPage.Resize += (_, _) => SizeFormRows();

        ApplyTheme();
        ShowPage(Page.Devices);
    }

    int S(float v) => (int)Math.Round(v * DeviceDpi / 96f);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyFrame();
    }

    void ApplyFrame()
    {
        if (!IsHandleCreated) return;
        int dark = _theme.AppsLight ? 0 : 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
        int caption = ColorTranslator.ToWin32(_theme.WindowBack);
        DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
    }

    public void ApplyTheme()
    {
        _theme = Theme.Current();
        BackColor = _theme.WindowBack;
        ForeColor = _theme.Text;
        foreach (var host in new[] { _devicesHost, _historyHost, _formHost, _chargeHost }) host.Theme = _theme;
        foreach (Control c in new Control[] { _content, _devicesPage, _historyPage, _formPage, _empty })
            c.BackColor = _theme.WindowBack;
        _empty.ForeColor = _theme.SubText;
        foreach (var tc in new ThemedControl[] { _sidebar, _pageHeader, _range })
        {
            tc.Theme = _theme;
            tc.BackColor = _theme.WindowBack;
            tc.Invalidate();
        }
        foreach (Control c in _devicesPage.Controls.Cast<Control>().Concat(_historyPage.Controls.Cast<Control>()))
            if (c is ThemedControl tc) { tc.Theme = _theme; tc.Invalidate(); }
        if (_page is Page.Alerts or Page.Settings) BuildFormPage();
        ApplyFrame();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window keeps the app running in the taskbar.
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    public void ShowWindow()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    public void SetData(IReadOnlyList<BatteryDevice> devices, DateTime updated)
    {
        _devices = devices;
        _updated = updated;
        _sidebar.Footer = $"Bijgewerkt om {updated:HH:mm}";
        _sidebar.Invalidate();
        UpdateHistory();
        UpdateHeader();

        // Reuse cards when the same devices are shown, so scrolling and hover don't jump.
        var existing = _devicesPage.Controls.OfType<DeviceCard>().ToList();
        if (existing.Select(c => c.Device.Id).SequenceEqual(devices.Select(d => d.Id)))
        {
            for (int i = 0; i < devices.Count; i++) existing[i].SetDevice(devices[i], _settings);
        }
        else
        {
            _devicesPage.SuspendLayout();
            foreach (var c in existing) c.Dispose();
            _devicesPage.Controls.Clear();
            foreach (var d in devices)
            {
                var card = new DeviceCard(_history) { Theme = _theme, Margin = new Padding(S(6)) };
                card.Size = new Size(S(300), S(262));
                card.SetDevice(d, _settings);
                card.MenuRequested += (dev, p) => DeviceMenuRequested?.Invoke(dev, p);
                _devicesPage.Controls.Add(card);
            }
            _devicesPage.ResumeLayout();
        }
        UpdateVisibility();
        if (_page == Page.Settings) BuildFormPage(); // per-device toggles
        if (_page == Page.Charging) BuildChargePage();
    }

    // ---------- History page: one chart per device ----------

    void UpdateHistory()
    {
        var existing = _historyPage.Controls.OfType<DeviceHistoryPanel>().ToList();
        if (!existing.Select(p => p.Device.Id).SequenceEqual(_devices.Select(d => d.Id)))
        {
            _historyPage.SuspendLayout();
            foreach (var p in existing) p.Dispose();
            _historyPage.Controls.Clear();
            for (int i = 0; i < _devices.Count; i++)
            {
                var panel = new DeviceHistoryPanel(_history) { Theme = _theme, Height = S(210) };
                // FlowLayoutPanel's scroll range ignores Padding.Bottom, so the last one carries the space.
                panel.Margin = new Padding(0, 0, 0, i == _devices.Count - 1 ? S(28) : S(10));
                _historyPage.Controls.Add(panel);
            }
            _historyPage.ResumeLayout();
            existing = _historyPage.Controls.OfType<DeviceHistoryPanel>().ToList();
            SizeHistoryPanels();
        }
        for (int i = 0; i < _devices.Count; i++)
        {
            existing[i].Device = _devices[i];
            existing[i].Range = _historyRange;
            existing[i].LowThreshold = _settings.LowBatteryThreshold;
            existing[i].Invalidate();
        }
    }

    void SizeHistoryPanels()
    {
        int w = _historyPage.ClientSize.Width - _historyPage.Padding.Horizontal;
        foreach (Control c in _historyPage.Controls) c.Width = Math.Max(S(300), w);
    }

    // ---------- Charging overview ----------

    void BuildChargePage()
    {
        _chargePage.SuspendLayout();
        foreach (Control c in _chargePage.Controls.Cast<Control>().ToList()) c.Dispose();
        _chargePage.Controls.Clear();

        int threshold = _settings.LowBatteryThreshold > 0 ? _settings.LowBatteryThreshold : 20;
        var groups = new[]
        {
            (Title: "Vandaag opladen", Items: new List<(BatteryDevice D, string Why)>()),
            (Title: "Binnenkort", Items: new List<(BatteryDevice D, string Why)>()),
            (Title: "Geen haast", Items: new List<(BatteryDevice D, string Why)>()),
        };

        foreach (var d in _devices.Where(d => d.Percent is not null))
        {
            int p = d.Percent!.Value;
            string left = d.Remaining is TimeSpan r ? HistoryStore.FormatRemaining(r) : "nog geen voorspelling";
            if (d.Charging) { groups[2].Items.Add((d, "wordt nu opgeladen")); continue; }
            if (p <= threshold || d.Remaining is TimeSpan r1 && r1 < TimeSpan.FromDays(1))
                groups[0].Items.Add((d, p <= threshold ? $"onder je drempel van {threshold}%  ·  {left}" : left));
            else if (p <= 40 || d.Remaining is TimeSpan r3 && r3 < TimeSpan.FromDays(3))
                groups[1].Items.Add((d, left));
            else
                groups[2].Items.Add((d, left));
        }

        if (groups[0].Items.Count == 0)
            AddChargeCard(new InfoCard("Niets dringends", "Al je apparaten hebben genoeg stroom voor vandaag.") { Theme = _theme, Glyph = "" });

        foreach (var (title, items) in groups)
        {
            if (items.Count == 0) continue;
            _chargePage.Controls.Add(new Label
            {
                Text = title,
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel),
                ForeColor = _theme.Text,
                Margin = new Padding(S(2), _chargePage.Controls.Count == 0 ? 0 : S(18), 0, S(8)),
            });
            foreach (var (d, why) in items.OrderBy(i => i.D.Remaining ?? TimeSpan.MaxValue).ThenBy(i => i.D.Percent))
            {
                var row = new ChargeRow(d, why, threshold) { Theme = _theme, Height = S(64), Margin = new Padding(0, 0, 0, S(4)) };
                row.MenuRequested += (dev, pt) => DeviceMenuRequested?.Invoke(dev, pt);
                _chargePage.Controls.Add(row);
            }
        }
        if (_chargePage.Controls.Count > 0) _chargePage.Controls[^1].Margin = new Padding(0, 0, 0, S(28));

        _chargePage.ResumeLayout();
        SizeChargeRows();
    }

    void AddChargeCard(InfoCard card)
    {
        card.Margin = new Padding(0, 0, 0, S(4));
        _chargePage.Controls.Add(card);
    }

    void SizeChargeRows()
    {
        int w = _chargePage.ClientSize.Width - _chargePage.Padding.Horizontal;
        foreach (Control c in _chargePage.Controls)
            if (c is ChargeRow or InfoCard) c.Width = Math.Max(S(300), Math.Min(w, S(1000)));
    }

    // ---------- Pages ----------

    void ShowPage(Page page)
    {
        _page = page;
        foreach (var host in new[] { _devicesHost, _historyHost, _formHost, _chargeHost }) host.ScrollTo(0);
        _sidebar.Selected = (int)page;
        _sidebar.Invalidate();
        _pageHeader.Accessory = page == Page.History ? _range : null;
        if (page is Page.Alerts or Page.Settings) BuildFormPage();
        if (page == Page.Charging) BuildChargePage();
        UpdateHeader();
        UpdateVisibility();
    }

    void UpdateHeader()
    {
        int connected = _devices.Count(d => d.Connected);
        (_pageHeader.Title, _pageHeader.Subtitle) = _page switch
        {
            Page.Devices => ("Apparaten", $"{connected} {(connected == 1 ? "apparaat" : "apparaten")} verbonden. Rechtsklik op een kaart voor opties."),
            Page.Charging => ("Opladen", "Wat moet er vandaag aan de lader, en wat kan nog wachten."),
            Page.History => ("Geschiedenis", "Het batterijniveau van al je apparaten door de tijd heen."),
            Page.Alerts => ("Meldingen", "Krijg een seintje voordat een apparaat leeg is."),
            _ => ("Instellingen", "Taakbalk, apparaten en opstarten."),
        };
        _pageHeader.Invalidate();
    }

    void UpdateVisibility()
    {
        _devicesHost.Visible = _page == Page.Devices && _devices.Count > 0;
        _empty.Visible = _page == Page.Devices && _devices.Count == 0;
        _historyHost.Visible = _page == Page.History;
        _chargeHost.Visible = _page == Page.Charging;
        _formHost.Visible = _page is Page.Alerts or Page.Settings;
    }

    /// <summary>Rebuilds the settings page if it is showing (e.g. after the strip was dragged).</summary>
    public void RefreshSettingsPage()
    {
        if (_page == Page.Settings) BuildFormPage();
    }

    void BuildFormPage()
    {
        _formPage.SuspendLayout();
        foreach (Control c in _formPage.Controls.Cast<Control>().ToList()) c.Dispose();
        _formPage.Controls.Clear();

        if (_page == Page.Alerts) BuildAlerts(); else BuildSettings();

        _formPage.ResumeLayout();
        SizeFormRows();
    }

    void BuildAlerts()
    {
        int[] levels = { 0, 10, 15, 20, 25, 30 };
        Segmented("", "Waarschuwing bij lage batterij", "Melding als een apparaat onder dit niveau komt",
            levels.Select(l => l == 0 ? "Uit" : $"{l}%").ToArray(),
            Math.Max(0, Array.IndexOf(levels, _settings.LowBatteryThreshold)), i => _settings.LowBatteryThreshold = levels[i]);

        Toggle("", "Melding bij verbinden", "Bijvoorbeeld \"AirPods verbonden: L 80% · R 70% · case 60%\"",
            () => _settings.NotifyOnConnect, v => _settings.NotifyOnConnect = v);
        Toggle("", "Melding bij volledig opgeladen", "Een seintje als een apparaat aan de lader 100% bereikt",
            () => _settings.NotifyWhenFull, v => _settings.NotifyWhenFull = v);
        Toggle("", "Vergaderbewaker", "Seintje als er binnen 15 minuten een Outlook-afspraak begint en je oordopjes of koptelefoon bijna leeg zijn",
            () => _settings.MeetingGuard, v => _settings.MeetingGuard = v);
        int[] meetingLevels = { 20, 30, 40, 50 };
        Segmented("", "Vergaderbewaker: waarschuwen onder", "Batterijniveau van je oordopjes of koptelefoon",
            meetingLevels.Select(l => $"{l}%").ToArray(),
            Math.Max(0, Array.IndexOf(meetingLevels, _settings.MeetingGuardThreshold)), i => _settings.MeetingGuardThreshold = meetingLevels[i]);
        Toggle("", "Onderhoudsmeldingen", "Seintje als een apparaat al 3 weken geen verbinding heeft gehad",
            () => _settings.MaintenanceNotifications, v => _settings.MaintenanceNotifications = v);

        var test = new PillButton { Theme = _theme, Text = "Testmelding" };
        test.Size = new Size(S(120), S(32));
        test.Click += (_, _) => TestNotificationRequested?.Invoke();
        AddRow(new SettingRow("Melding uitproberen", "Zo ziet een waarschuwing eruit als een batterij bijna leeg is", test) { Glyph = "", Theme = _theme });

        AddCard(new InfoCard("Hoe werkt het?",
            "Je krijgt één melding per apparaat zodra het onder de drempel zakt. Laad je het apparaat op of komt het weer ruim boven de drempel, " +
            "dan kun je later opnieuw een melding krijgen. Voor de laptop zelf geeft Windows al meldingen, dus die slaat BatteryHub over.")
        { Theme = _theme, Glyph = "" });
    }

    void BuildSettings()
    {
        Section("App en opstarten");
        Toggle("", "Starten met Windows", "BatteryHub start automatisch op de achtergrond zodra je inlogt",
            () => Autostart.IsEnabled, v => { try { Autostart.Set(v); } catch { } });
        if (!Services.Installer.IsRunningInstalled && Services.Installer.CanInstallFromHere)
        {
            var install = new PillButton { Theme = _theme, Text = Services.Installer.IsInstalled ? "Bijwerken" : "Installeren" };
            install.Size = new Size(S(120), S(32));
            install.Click += (_, _) => Services.Installer.InstallFromRunningApp();
            AddRow(new SettingRow("Installeren als app",
                Services.Installer.IsInstalled
                    ? "Er is een geïnstalleerde versie; dit is een losse kopie. Bijwerken zet deze versie op de plek van de app"
                    : "Zet BatteryHub in het Startmenu en bij Instellingen › Apps, zodat je hem kunt starten en verwijderen",
                install) { Glyph = "", Theme = _theme });
        }

        Section("Taakbalk");
        Toggle("", "Batterijen in de taakbalk", "Toont de percentages in de taakbalk",
            () => _settings.ShowTaskbarWidget, v => _settings.ShowTaskbarWidget = v);
        var reset = new PillButton { Theme = _theme, Text = "Herstellen", Enabled = _settings.TaskbarWidgetPosition.HasValue };
        reset.Size = new Size(S(110), S(32));
        reset.Click += (_, _) =>
        {
            _settings.TaskbarWidgetPosition = null;
            _settingsChanged();
            BuildFormPage();
        };
        AddRow(new SettingRow("Positie in de taakbalk",
            _settings.TaskbarWidgetPosition.HasValue
                ? "Eigen plek. Sleep de balk om hem te verplaatsen, of zet hem terug naast de klok"
                : "Naast de klok. Sleep de balk in de taakbalk naar elke plek die je wilt",
            reset) { Glyph = "", Theme = _theme });
        Toggle("", "Losse pictogrammen in het systeemvak", "Extra: één pictogram per apparaat onder het ^-pijltje",
            () => _settings.TrayIconPerDevice, v => _settings.TrayIconPerDevice = v);

        Segmented("", "Stijl in de taakbalk", "Hoe elk apparaat eruitziet in de taakbalk",
            new[] { "Getallen", "Ringen", "Batterijen", "Kleur" }, (int)_settings.TaskbarStyle, i => _settings.TaskbarStyle = (TaskbarStyle)i);
        Toggle("", "Animatie tijdens opladen", "Een glans die over het balkje loopt zolang een apparaat laadt",
            () => _settings.ChargingAnimation, v => _settings.ChargingAnimation = v);
        Toggle("", "Voorspelling tonen", "Bij aanwijzen in de taakbalk ook hoelang de batterij nog meegaat, zoals \"nog ± 4 dagen\"",
            () => _settings.ShowPrediction, v => _settings.ShowPrediction = v);
        Toggle("", "Op alle schermen", "Ook in de taakbalk van je andere monitoren (standaard alleen het hoofdscherm)",
            () => _settings.AllMonitors, v => _settings.AllMonitors = v);

        Section("Bureaublad");
        Toggle("", "Batterij-widget op het bureaublad", "Een klein, doorzichtig blok onder je vensters. Sleep het waarheen je wilt",
            () => _settings.DesktopWidget, v => _settings.DesktopWidget = v);

        Section("Telefoon");
        string? url = WebUrlProvider?.Invoke();
        Toggle("", "Statuspagina voor je telefoon",
            _settings.WebStatus && url != null
                ? $"Open {url} op je telefoon (zelfde wifi) · pincode {_settings.WebPin}"
                : "Bekijk je batterijen op je telefoon via wifi, beveiligd met een pincode",
            () => _settings.WebStatus, v => { _settings.WebStatus = v; BeginInvoke(BuildFormPage); });
        if (_settings.WebStatus)
        {
            var newPin = new PillButton { Theme = _theme, Text = "Nieuwe pincode" };
            newPin.Size = new Size(S(140), S(32));
            newPin.Click += (_, _) => NewWebPinRequested?.Invoke();
            AddRow(new SettingRow("Pincode", "Geef een nieuwe pincode; telefoons met de oude moeten opnieuw inloggen", newPin)
            { Glyph = "", Theme = _theme });
        }

        Section("Apparaten");
        Toggle(Glyphs.For(DeviceKind.Laptop), "Laptopbatterij tonen", "Toon ook de batterij van deze computer",
            () => _settings.ShowLaptopBattery, v => _settings.ShowLaptopBattery = v);
        Toggle(Glyphs.Bluetooth, "Alle gekoppelde apparaten tonen",
            "Apparaten die al eens verbonden waren blijven altijd staan; dit toont ook de rest",
            () => _settings.ShowDisconnected, v => _settings.ShowDisconnected = v);
        foreach (var d in _devices)
        {
            var dev = d;
            Toggle(Glyphs.For(d.Kind), d.Name, "Tonen in de taakbalk",
                () => !_settings.HiddenInTray.Contains(dev.Id),
                v => { if (v) _settings.HiddenInTray.Remove(dev.Id); else if (!_settings.HiddenInTray.Contains(dev.Id)) _settings.HiddenInTray.Add(dev.Id); });
        }

        Section("Updates");
        Toggle("", "Automatisch op updates controleren", "Kijkt twee keer per dag of er een nieuwe versie op GitHub staat",
            () => _settings.AutoUpdate, v => _settings.AutoUpdate = v);
        var updateButton = new PillButton { Theme = _theme, Text = _update != null ? $"Bijwerken naar {_update.Version}" : "Nu controleren" };
        updateButton.Size = new Size(S(_update != null ? 180 : 140), S(32));
        updateButton.Click += (_, _) => { if (_update != null) InstallUpdateRequested?.Invoke(_update); else CheckUpdatesRequested?.Invoke(); };
        AddRow(new SettingRow($"Versie {AppInfo.Version}",
            _update != null ? $"Versie {_update.Version} staat klaar" : "Je gebruikt de nieuwste versie die BatteryHub kent",
            updateButton) { Glyph = "", Theme = _theme });

        Section("Over");
        AddCard(new InfoCard(
            $"{AppInfo.Name} {AppInfo.Version}",
            "Leest de batterij die Windows bijhoudt voor Bluetooth-apparaten, en de batterij van AirPods en Beats via hun Bluetooth-signaal. " +
            (Services.Installer.IsRunningInstalled
                ? $"Geïnstalleerd in {Services.Installer.InstallDir}; verwijderen kan via Instellingen › Apps. "
                : "Dit is een losse versie (niet geïnstalleerd). ") +
            "Instellingen en geschiedenis staan in %APPDATA%\\" + AppInfo.Name + ".")
        { Theme = _theme, Glyph = "" });
    }

    void Section(string title)
    {
        _formPage.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel),
            ForeColor = _theme.Text,
            Margin = new Padding(S(2), _formPage.Controls.Count == 0 ? 0 : S(18), 0, S(8)),
        });
    }

    void Toggle(string glyph, string title, string description, Func<bool> get, Action<bool> set)
    {
        var sw = new ToggleSwitch { Theme = _theme, Checked = get() };
        sw.Size = new Size(S(40), S(20));
        sw.CheckedChanged += (_, _) => { set(sw.Checked); _settingsChanged(); };
        AddRow(new SettingRow(title, description, sw) { Glyph = glyph, Theme = _theme });
    }

    void Segmented(string glyph, string title, string description, string[] options, int selected, Action<int> set)
    {
        var seg = new SegmentedControl { Theme = _theme };
        seg.Options = options;
        seg.SelectedIndex = selected;
        seg.SelectedIndexChanged += (_, _) => { set(seg.SelectedIndex); _settingsChanged(); };
        AddRow(new SettingRow(title, description, seg) { Glyph = glyph, Theme = _theme });
    }

    void AddRow(SettingRow row)
    {
        row.Margin = new Padding(0, 0, 0, S(4));
        row.Height = S(68);
        _formPage.Controls.Add(row);
    }

    void AddCard(InfoCard card)
    {
        // FlowLayoutPanel's scroll range ignores Padding.Bottom, so leave the space as a margin.
        card.Margin = new Padding(0, S(4), 0, S(28));
        _formPage.Controls.Add(card);
    }

    void SizeFormRows()
    {
        int w = _formPage.ClientSize.Width - _formPage.Padding.Horizontal;
        foreach (Control c in _formPage.Controls)
            if (c is SettingRow or InfoCard) c.Width = Math.Max(S(300), Math.Min(w, S(1000)));
    }
}

/// <summary>Windows Settings style navigation: app name on top, pages in the middle, last update + refresh at the bottom.</summary>
public sealed class Sidebar : ThemedControl
{
    public (string Glyph, string Text)[] Items { get; set; } = Array.Empty<(string, string)>();
    public int Selected { get; set; }
    public string Footer { get; set; } = "Bezig met zoeken…";
    public event Action<int>? SelectedChanged;
    public event Action? RefreshClicked;

    readonly List<Rectangle> _itemRects = new();
    Rectangle _refreshRect;
    int _hover = -1;
    bool _hoverRefresh;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        g.Clear(t.WindowBack);

        using var appFont = new Font("Segoe UI Semibold", S(15), GraphicsUnit.Pixel);
        using var itemFont = new Font("Segoe UI", S(14), GraphicsUnit.Pixel);
        using var glyphFont = new Font(Glyphs.IconFont, S(16), GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(t.Text);
        using var sb = new SolidBrush(t.SubText);
        var vcenter = new StringFormat { LineAlignment = StringAlignment.Center };

        // App title
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(AppInfo.IconBitmap(S(24)), S(20), S(20), S(24), S(24));
        g.DrawString(AppInfo.Name, appFont, tb, new RectangleF(S(52), S(18), Width - S(60), S(28)), vcenter);

        // Navigation
        _itemRects.Clear();
        int y = S(70);
        for (int i = 0; i < Items.Length; i++, y += S(40))
        {
            var r = new Rectangle(S(10), y, Width - S(20), S(36));
            _itemRects.Add(r);
            bool sel = i == Selected;
            if (sel || i == _hover)
            {
                using var hb = new SolidBrush(sel ? t.Hover : Color.FromArgb(t.AppsLight ? 120 : 90, t.Hover));
                using var hp = Theme.Rounded(r, S(5));
                g.FillPath(hb, hp);
            }
            if (sel)
            {
                // Windows 11 selection pill
                using var pill = new SolidBrush(t.AccentText);
                using var pp = Theme.Rounded(new RectangleF(r.X, r.Y + S(10), S(3), r.Height - S(20)), S(1.5f));
                g.FillPath(pill, pp);
            }
            g.DrawString(Items[i].Glyph, glyphFont, tb, new RectangleF(r.X + S(14), r.Y, S(20), r.Height), vcenter);
            g.DrawString(Items[i].Text, itemFont, tb, new RectangleF(r.X + S(44), r.Y, r.Width - S(50), r.Height), vcenter);
        }

        // Footer: last update + refresh
        _refreshRect = new Rectangle(Width - S(10) - S(36), Height - S(50), S(36), S(36));
        if (_hoverRefresh)
            using (var hb = new SolidBrush(t.Hover))
            using (var hp = Theme.Rounded(_refreshRect, S(5)))
                g.FillPath(hb, hp);
        g.DrawString(Glyphs.Refresh, glyphFont, tb, _refreshRect,
            new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        g.DrawString(Footer, smallFont, sb, new RectangleF(S(24), _refreshRect.Y, Width - S(80), _refreshRect.Height), vcenter);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = _itemRects.FindIndex(r => r.Contains(e.Location));
        bool hr = _refreshRect.Contains(e.Location);
        if (h != _hover || hr != _hoverRefresh) { _hover = h; _hoverRefresh = hr; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = -1; _hoverRefresh = false; Invalidate(); }

    // Press and release on the same item = click (based on the message coordinates only).
    int _pressed = -2;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressed = _refreshRect.Contains(e.Location) ? -1 : _itemRects.FindIndex(r => r.Contains(e.Location));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        int released = _refreshRect.Contains(e.Location) ? -1 : _itemRects.FindIndex(r => r.Contains(e.Location));
        int pressed = _pressed;
        _pressed = -2;
        if (released != pressed) return;
        if (released == -1) { RefreshClicked?.Invoke(); return; }
        if (released >= 0 && released != Selected) { Selected = released; Invalidate(); SelectedChanged?.Invoke(released); }
    }
}

/// <summary>Big page title with a subtitle, and an optional control on the right (e.g. the 24 uur / 7 dagen switch).</summary>
public sealed class PageHeader : ThemedControl
{
    Control? _accessory;
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";

    public Control? Accessory
    {
        get => _accessory;
        set
        {
            if (_accessory == value) return;
            if (_accessory != null) Controls.Remove(_accessory);
            _accessory = value;
            if (value != null) { Controls.Add(value); PerformLayout(); }
        }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_accessory != null) _accessory.Location = new Point(Width - _accessory.Width - S(36), S(30));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        g.Clear(Theme.WindowBack);
        using var titleFont = new Font("Segoe UI Semibold", S(28), GraphicsUnit.Pixel);
        using var subFont = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        using var tb = new SolidBrush(Theme.Text);
        using var sb = new SolidBrush(Theme.SubText);
        g.DrawString(Title, titleFont, tb, S(32), S(16));
        g.DrawString(Subtitle, subFont, sb, S(35), S(58));
    }
}

/// <summary>History of one device: a header (icon, name, now, min/max) and a level chart with axes.</summary>
public sealed class DeviceHistoryPanel : ThemedControl
{
    readonly HistoryStore _history;
    public BatteryDevice Device { get; set; } = null!;
    public TimeSpan Range { get; set; } = TimeSpan.FromHours(24);
    public int LowThreshold { get; set; } = 20;

    public DeviceHistoryPanel(HistoryStore history) { _history = history; }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        var d = Device;
        g.Clear(t.WindowBack);
        if (d == null) return;

        using (var bg = new SolidBrush(t.Card))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), S(8)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        Color level = Theme.LevelColor(d.Percent, d.Charging, LowThreshold);
        using var glyphFont = new Font(Glyphs.IconFont, S(16), GraphicsUnit.Pixel);
        using var nameFont = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel);
        using var valueFont = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel);
        using var axisFont = new Font("Segoe UI", S(11), GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var text = new SolidBrush(t.Text);
        using var sub = new SolidBrush(t.SubText);
        var vcenter = new StringFormat { LineAlignment = StringAlignment.Center };

        // Header: glyph tile, name, then "nu / min / max" on the right
        var tile = new RectangleF(S(16), S(14), S(30), S(30));
        using (var tb = new SolidBrush(Color.FromArgb(t.AppsLight ? 30 : 45, level)))
        using (var tp = Theme.Rounded(tile, S(6)))
            g.FillPath(tb, tp);
        using (var gb = new SolidBrush(level))
            g.DrawString(Glyphs.For(d.Kind), glyphFont, gb, tile, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
        g.DrawString(d.Name, nameFont, text, new RectangleF(S(56), S(14), Width - S(330), S(30)),
            new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center });

        var points = _history.Get(d.Id, Range);
        var from = DateTime.Now - Range;
        var inRange = points.Where(p => p.Time >= from).Select(p => p.Percent).ToList();
        var stats = new List<(string, string)> { ("Nu", d.Percent is int p ? $"{p}%" : "—") };
        if (inRange.Count > 0) { stats.Add(("Min", $"{inRange.Min()}%")); stats.Add(("Max", $"{inRange.Max()}%")); }
        float sx = Width - S(16);
        for (int i = stats.Count - 1; i >= 0; i--)
        {
            var (label, value) = stats[i];
            float vw = g.MeasureString(value, valueFont).Width;
            g.DrawString(value, valueFont, text, new RectangleF(sx - vw, S(14), vw + S(2), S(30)), vcenter);
            float lw = g.MeasureString(label, smallFont).Width;
            g.DrawString(label, smallFont, sub, new RectangleF(sx - vw - lw - S(2), S(14), lw + S(2), S(30)), vcenter);
            sx -= vw + lw + S(22);
        }

        // Chart with y labels (0/50/100%) and x labels
        var plot = new RectangleF(S(52), S(60), Width - S(52) - S(20), Height - S(60) - S(34));
        if (plot.Height < 20) return;
        using (var grid = new Pen(Color.FromArgb(t.AppsLight ? 28 : 40, t.Text)) { DashPattern = new[] { 2f, 3f } })
            foreach (int pct in new[] { 0, 50, 100 })
            {
                float y = plot.Bottom - plot.Height * pct / 100f;
                g.DrawLine(grid, plot.Left, y, plot.Right, y);
                string lbl = $"{pct}%";
                var sz = g.MeasureString(lbl, axisFont);
                g.DrawString(lbl, axisFont, sub, plot.Left - sz.Width - S(6), y - sz.Height / 2);
            }

        int ticks = Range.TotalDays >= 2 ? 7 : 4;
        for (int i = 0; i <= ticks; i++)
        {
            var time = from + TimeSpan.FromTicks(Range.Ticks * i / ticks);
            string lbl = i == ticks ? "nu" : Range.TotalDays >= 2 ? time.ToString("ddd d", new System.Globalization.CultureInfo("nl-NL")).Replace(".", "") : time.ToString("HH:mm");
            var sz = g.MeasureString(lbl, axisFont);
            float x = plot.Left + plot.Width * i / ticks - sz.Width / 2;
            g.DrawString(lbl, axisFont, sub, Math.Clamp(x, plot.Left - S(8), plot.Right - sz.Width + S(8)), plot.Bottom + S(8));
        }

        if (LevelChart.HasEnoughData(points))
            LevelChart.Draw(g, plot, points, Range, level, S(2.5f), fill: true);
        else
            g.DrawString("Het verloop verschijnt na een paar uur.", smallFont, sub, plot,
                new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
    }
}

/// <summary>One device: big percentage, level bar, earbud/case details, time left and a 24-hour chart.</summary>
public sealed class DeviceCard : ThemedControl
{
    readonly HistoryStore _history;
    AppSettings? _settings;
    bool _hover;
    public BatteryDevice Device { get; private set; } = null!;
    public event Action<BatteryDevice, Point>? MenuRequested;

    public DeviceCard(HistoryStore history) { _history = history; }

    public void SetDevice(BatteryDevice device, AppSettings settings)
    {
        Device = device;
        _settings = settings;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) MenuRequested?.Invoke(Device, PointToScreen(e.Location));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Prepare(g);
        var t = Theme;
        var d = Device;
        if (d == null) return;
        int low = _settings?.LowBatteryThreshold ?? 20;
        bool hidden = _settings?.HiddenInTray.Contains(d.Id) == true;

        g.Clear(t.WindowBack);
        using (var bg = new SolidBrush(_hover ? (t.AppsLight ? Color.FromArgb(251, 251, 251) : Color.FromArgb(50, 50, 50)) : t.Card))
        using (var border = new Pen(t.CardBorder))
        using (var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), S(8)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        bool dim = !d.Connected;
        Color main = dim ? t.SubText : t.Text;
        Color level = Theme.LevelColor(d.Percent, d.Charging, low);
        bool isLow = d.Percent is int lp && low > 0 && lp <= low && !d.Charging;

        using var glyphFont = new Font(Glyphs.IconFont, S(22), GraphicsUnit.Pixel);
        using var nameFont = new Font("Segoe UI Semibold", S(15), GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", S(12), GraphicsUnit.Pixel);
        using var tinyFont = new Font("Segoe UI", S(11), GraphicsUnit.Pixel);
        using var bigFont = new Font("Segoe UI Semibold", S(40), GraphicsUnit.Pixel);
        using var partFont = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
        using var mainBrush = new SolidBrush(main);
        using var subBrush = new SolidBrush(t.SubText);
        var noWrap = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };

        // Icon tile
        var tile = new RectangleF(S(16), S(16), S(40), S(40));
        using (var tileBrush = new SolidBrush(Color.FromArgb(t.AppsLight ? 30 : 45, level)))
        using (var tp = Theme.Rounded(tile, S(8)))
            g.FillPath(tileBrush, tp);
        using (var gb = new SolidBrush(dim ? t.SubText : level))
            g.DrawString(Glyphs.For(d.Kind), glyphFont, gb, tile, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });

        g.DrawString(d.Name, nameFont, mainBrush, new RectangleF(S(66), S(16), Width - S(82), S(22)), noWrap);
        string status = !d.Connected
                ? (d.Stale ? $"Niet verbonden  ·  laatst gezien {HistoryStore.FormatMoment(d.LastUpdated)}" : "Niet verbonden")
            : d.Stale ? $"Laatste meting {HistoryStore.FormatMoment(d.LastUpdated)}"
            : d.Charging ? "Wordt opgeladen"
            : d.Kind == DeviceKind.Laptop ? d.Source
            : $"Verbonden  ·  {d.Source}";
        if (hidden) status += "  ·  verborgen";
        g.DrawString(status, smallFont, subBrush, new RectangleF(S(66), S(39), Width - S(82), S(18)), noWrap);

        // Big percentage
        string pct = d.Percent is int p ? $"{p}%" : "—";
        using (var pb = new SolidBrush(isLow ? level : main))
            g.DrawString(pct, bigFont, pb, S(12), S(64));

        // Earbuds / case on the right
        var parts = d.Parts.Where(x => x.Percent.HasValue || x.Label != "Case").ToList();
        float py = S(72);
        foreach (var part in parts)
        {
            string label = part.Label switch { "L" => "Links", "R" => "Rechts", _ => part.Label };
            string val = (part.Percent is int v ? $"{v}%" : "—") + (part.Charging ? " ⚡" : "");
            var lsz = g.MeasureString(val, partFont);
            g.DrawString(val, partFont, mainBrush, Width - S(16) - lsz.Width, py);
            g.DrawString(label, partFont, subBrush, Width - S(16) - lsz.Width - S(56), py);
            py += S(19);
        }
        if (d.Percent is null && d.Connected && d.Kind == DeviceKind.Headphones)
            g.DrawString("Open de case of doe\nze in om te meten", smallFont, subBrush, Width - S(140), S(76));

        // Level bar
        var bar = new RectangleF(S(16), S(128), Width - S(32), S(6));
        using (var track = new SolidBrush(t.Track))
        using (var trp = Theme.Rounded(bar, S(3)))
            g.FillPath(track, trp);
        if (d.Percent is int bp && bp > 0)
            using (var fb = new SolidBrush(dim ? Color.FromArgb(140, level) : level))
            using (var fp = Theme.Rounded(new RectangleF(bar.X, bar.Y, Math.Max(S(6), bar.Width * bp / 100f), bar.Height), S(3)))
                g.FillPath(fb, fp);

        // Statistics: three numbers that actually say something
        var stats = _history.Stats(d);
        string drain = stats.DrainPerDay is double pd ? (pd < 1 ? "<1% per dag" : $"{Math.Round(pd)}% per dag") : "—";
        string charged = stats.LastCharged is DateTime lc ? HistoryStore.FormatMomentShort(lc) : "—";
        string empty = d.Charging ? "laadt op" : !d.Connected ? "—" : stats.EmptyAround is DateTime ea ? HistoryStore.FormatMomentShort(ea) : "—";
        using var valueFont = new Font("Segoe UI Semibold", S(14), GraphicsUnit.Pixel);
        float colW = (Width - S(32)) / 3f;
        var cols = new[] { ("Verbruik", drain), ("Laatst geladen", charged), ("Leeg rond", empty) };
        for (int i = 0; i < cols.Length; i++)
        {
            float cx = S(16) + i * colW;
            g.DrawString(cols[i].Item1, tinyFont, subBrush, new RectangleF(cx, S(148), colW - S(6), S(16)), noWrap);
            g.DrawString(cols[i].Item2, valueFont, mainBrush, new RectangleF(cx, S(164), colW - S(6), S(20)), noWrap);
        }

        // Sparkline: last 7 days, just the line. Until there is a week of data, it spans "since the first reading".
        var first = _history.FirstSeen(d.Id);
        var span = first is DateTime fs ? DateTime.Now - fs : TimeSpan.Zero;
        bool fullWeek = span >= TimeSpan.FromDays(7);
        var range = fullWeek ? TimeSpan.FromDays(7) : span < TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : span;
        g.DrawString(fullWeek || first is null ? "Laatste 7 dagen" : $"Sinds {HistoryStore.FormatMoment(first.Value)}", tinyFont, subBrush, S(16), S(196));
        var spark = new RectangleF(S(18), S(216), Width - S(36), Height - S(216) - S(16));
        var week = _history.Get(d.Id, range);
        if (LevelChart.HasEnoughData(week))
            LevelChart.Draw(g, spark, week, range, dim ? t.SubText : level, S(2), fill: false);
        else
            g.DrawString("Het verloop verschijnt na een paar uur.", tinyFont, subBrush, spark,
                new StringFormat { LineAlignment = StringAlignment.Center });
    }
}
