using System.Diagnostics;

namespace BatteryHub.Services;

/// <summary>
/// Looks at your Outlook calendar (classic Outlook, only when it's already running) every few minutes.
/// When a meeting starts within 15 minutes and your headphones are low, it warns once per meeting.
/// Nothing leaves this pc: it only reads the start time and subject of upcoming appointments.
/// </summary>
public sealed class MeetingGuard : IDisposable
{
    static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(5);
    static readonly TimeSpan LookAhead = TimeSpan.FromMinutes(15);

    readonly HashSet<string> _warned = new();
    System.Threading.Timer? _timer;
    int _running;

    public event Action<string>? Warning;
    public Func<IReadOnlyList<BatteryDevice>>? DevicesProvider { get; set; }
    public Func<(bool Enabled, int Threshold)>? SettingsProvider { get; set; }

    public void Start() => _timer = new System.Threading.Timer(_ => Check(), null, TimeSpan.FromMinutes(1), CheckEvery);

    void Check()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            var (enabled, threshold) = SettingsProvider?.Invoke() ?? (false, 30);
            if (!enabled) return;

            // Only headphones/headsets matter for calls; take the lowest one that is (or recently was) connected.
            var low = DevicesProvider?.Invoke()
                .Where(d => d.Kind == DeviceKind.Headphones && d.Percent is int p && p < threshold && !d.Charging)
                .OrderBy(d => d.Percent)
                .FirstOrDefault();
            if (low == null) return;
            if (!Process.GetProcessesByName("OUTLOOK").Any()) return; // never start Outlook ourselves

            foreach (var (subject, start) in UpcomingMeetings())
            {
                string key = $"{subject}|{start:yyyyMMddHHmm}";
                if (!_warned.Add(key)) continue;
                Warning?.Invoke($"\"{subject}\" begint om {start:HH:mm} en je {low.Name} staan op {low.Percent}%. Laad ze nog even op.");
                break; // one warning at a time is enough
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    /// <summary>Appointments starting in the next 15 minutes, read through Outlook's object model on an STA thread.</summary>
    static List<(string Subject, DateTime Start)> UpcomingMeetings()
    {
        var result = new List<(string, DateTime)>();
        var thread = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("Outlook.Application");
                if (type == null) return;
                dynamic outlook = Activator.CreateInstance(type)!; // attaches to the running Outlook
                dynamic calendar = outlook.GetNamespace("MAPI").GetDefaultFolder(9); // olFolderCalendar
                dynamic items = calendar.Items;
                items.IncludeRecurrences = true;
                items.Sort("[Start]");
                var now = DateTime.Now;
                string filter = $"[Start] >= '{now:g}' AND [Start] <= '{(now + LookAhead):g}'";
                dynamic upcoming = items.Restrict(filter);
                foreach (dynamic item in upcoming)
                {
                    try
                    {
                        if ((bool)item.AllDayEvent) continue;
                        if ((int)item.BusyStatus == 0) continue; // olFree: not a real meeting
                        DateTime start = item.Start;
                        if (start < now || start > now + LookAhead) continue;
                        result.Add(((string)item.Subject ?? "Je vergadering", start));
                    }
                    catch { }
                }
            }
            catch { }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));
        return result;
    }

    public void Dispose() => _timer?.Dispose();
}
