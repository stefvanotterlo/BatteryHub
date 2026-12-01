using System.Text.Json;

namespace BatteryHub.Services;

public sealed record HistoryPoint(DateTime Time, int Percent);

/// <summary>Per-device numbers for the cards; null = not enough history yet.</summary>
public sealed record DeviceStats(double? DrainPerDay, DateTime? LastCharged, DateTime? EmptyAround);

/// <summary>Keeps up to 7 days of battery readings per device, for the charts in the main window.</summary>
public sealed class HistoryStore
{
    static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(15);

    readonly string _path = Path.Combine(AppSettings.Folder, "history.json");
    readonly Dictionary<string, List<HistoryPoint>> _data;
    DateTime _lastSave = DateTime.MinValue;
    bool _dirty;

    public HistoryStore()
    {
        try
        {
            _data = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, List<HistoryPoint>>>(File.ReadAllText(_path)) ?? new()
                : new();
        }
        catch { _data = new(); }
    }

    public void Record(IEnumerable<BatteryDevice> devices)
    {
        var now = DateTime.Now;
        foreach (var d in devices)
        {
            if (!d.Connected || d.Stale || d.Percent is not int p) continue;
            if (!_data.TryGetValue(d.Id, out var list)) _data[d.Id] = list = new List<HistoryPoint>();
            var last = list.Count > 0 ? list[^1] : null;
            if (last == null || last.Percent != p || now - last.Time >= MinInterval)
            {
                list.Add(new HistoryPoint(now, p));
                _dirty = true;
            }
            list.RemoveAll(x => now - x.Time > Keep);
        }
        if (_dirty && now - _lastSave > TimeSpan.FromMinutes(2)) Save();
    }

    /// <summary>Points inside the window, plus the last point before it so the line starts at the left edge.</summary>
    public IReadOnlyList<HistoryPoint> Get(string id, TimeSpan window)
    {
        if (!_data.TryGetValue(id, out var list) || list.Count == 0) return Array.Empty<HistoryPoint>();
        var from = DateTime.Now - window;
        int first = list.FindIndex(x => x.Time >= from);
        if (first < 0) return new[] { list[^1] };
        return list.Skip(Math.Max(0, first - 1)).ToList();
    }

    /// <summary>
    /// Percent per hour of the current discharge (the readings since the last charge).
    /// Null when there isn't enough of a trend yet (under 6 hours or under 5% drop).
    /// </summary>
    double? DrainPerHour(List<HistoryPoint> list, int currentPercent)
    {
        if (list.Count < 2) return null;

        // Walk back while the level only goes up as we go back in time (= it was discharging).
        int start = list.Count - 1;
        while (start > 0 && list[start - 1].Percent >= list[start].Percent) start--;

        var first = list[start];
        double hours = (DateTime.Now - first.Time).TotalHours;
        int drop = first.Percent - currentPercent;
        if (hours < 6 || drop < 5) return null; // too short or too flat to say anything useful
        return drop / hours;
    }

    /// <summary>Rough time left on the battery, extrapolated from the current drain rate.</summary>
    public TimeSpan? EstimateRemaining(string id, int currentPercent)
    {
        if (!_data.TryGetValue(id, out var list) || currentPercent <= 0) return null;
        return DrainPerHour(list, currentPercent) is double perHour ? TimeSpan.FromHours(currentPercent / perHour) : null;
    }

    /// <summary>The numbers on a device card: drain per day, when it was last charged and roughly when it runs out.</summary>
    public DeviceStats Stats(BatteryDevice d)
    {
        if (!_data.TryGetValue(d.Id, out var list) || list.Count == 0) return new DeviceStats(null, null, null);

        double? perDay = null;
        DateTime? emptyAround = null;
        if (d.Percent is int cur && !d.Charging && DrainPerHour(list, cur) is double perHour)
        {
            perDay = perHour * 24;
            emptyAround = DateTime.Now.AddHours(cur / perHour);
        }

        // Last charge: the most recent reading that jumped up clearly compared to the one before it.
        // (AirPods report in steps of 10% and the left/right minimum wobbles, so small jumps don't count.)
        DateTime? lastCharged = d.Charging ? DateTime.Now : null;
        for (int i = list.Count - 1; i > 0 && lastCharged == null; i--)
            if (list[i].Percent >= list[i - 1].Percent + 15) lastCharged = list[i].Time;

        return new DeviceStats(perDay, lastCharged, emptyAround);
    }

    static readonly System.Globalization.CultureInfo Dutch = new("nl-NL");

    /// <summary>"vandaag 14:02", "gisteren 09:15", "ma 21 nov".</summary>
    public static string FormatMoment(DateTime t)
    {
        var day = t.Date;
        if (day == DateTime.Today) return $"vandaag {t:HH:mm}";
        if (day == DateTime.Today.AddDays(-1)) return $"gisteren {t:HH:mm}";
        if (day == DateTime.Today.AddDays(1)) return $"morgen {t:HH:mm}";
        return t.ToString("ddd d MMM", Dutch).Replace(".", "");
    }

    /// <summary>Short form for narrow spots: "14:02" (today), "gisteren", "morgen", "ma 21 nov".</summary>
    public static string FormatMomentShort(DateTime t)
    {
        var day = t.Date;
        if (day == DateTime.Today) return t.ToString("HH:mm");
        if (day == DateTime.Today.AddDays(-1)) return "gisteren";
        if (day == DateTime.Today.AddDays(1)) return "morgen";
        return t.ToString("ddd d MMM", Dutch).Replace(".", "");
    }

    /// <summary>When the most recent reading for this device was taken.</summary>
    public DateTime? LastSeen(string id) => _data.TryGetValue(id, out var list) && list.Count > 0 ? list[^1].Time : null;

    /// <summary>When the first reading for this device was taken (start of its history).</summary>
    public DateTime? FirstSeen(string id) => _data.TryGetValue(id, out var list) && list.Count > 0 ? list[0].Time : null;

    public static string FormatRemaining(TimeSpan t) =>
        t.TotalDays >= 2 ? $"± {Math.Round(t.TotalDays)} dagen over"
        : t.TotalHours >= 2 ? $"± {Math.Round(t.TotalHours)} uur over"
        : "minder dan 2 uur over";

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Folder);
            File.WriteAllText(_path, JsonSerializer.Serialize(_data));
            _lastSave = DateTime.Now;
            _dirty = false;
        }
        catch { }
    }
}
