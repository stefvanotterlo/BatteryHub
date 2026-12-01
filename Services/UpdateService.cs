using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BatteryHub.Services;

public sealed record UpdateInfo(Version Version, string DownloadUrl, string Notes);

/// <summary>
/// Checks GitHub Releases (github.com/stefvanotterlo/BatteryHub) for a newer BatteryHub, and installs it:
/// download the new BatteryHub.exe and let it install itself over the current one.
/// </summary>
public sealed class UpdateService
{
    public const string Repository = "stefvanotterlo/BatteryHub";
    static readonly TimeSpan CheckEvery = TimeSpan.FromHours(12);
    static readonly HttpClient Http = CreateClient();

    System.Threading.Timer? _timer;

    public event Action<UpdateInfo>? UpdateAvailable;
    public UpdateInfo? Latest { get; private set; }
    public DateTime? LastCheck { get; private set; }

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppInfo.Name, AppInfo.Version));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    public static Version Current => Version.TryParse(AppInfo.Version, out var v) ? v : new Version(0, 0);

    public void Start()
    {
        _timer ??= new System.Threading.Timer(_ => _ = CheckAsync(), null, TimeSpan.FromSeconds(30), CheckEvery);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Asks GitHub for the latest release. Returns it when it is newer than this version.</summary>
    public async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            using var response = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest");
            LastCheck = DateTime.Now;
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version <= Current) return null;

            string? url = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
                if (string.Equals(asset.GetProperty("name").GetString(), "BatteryHub.exe", StringComparison.OrdinalIgnoreCase))
                    url = asset.GetProperty("browser_download_url").GetString();
            if (url == null || !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) return null;

            var info = new UpdateInfo(version, url, root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "");
            Latest = info;
            UpdateAvailable?.Invoke(info);
            return info;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Downloads the new exe and starts it with --install; the caller should exit right after.</summary>
    public static async Task<bool> InstallAsync(UpdateInfo update)
    {
        try
        {
            string folder = Path.Combine(Path.GetTempPath(), "BatteryHub-update");
            Directory.CreateDirectory(folder);
            string exe = Path.Combine(folder, $"BatteryHub-{update.Version}.exe");

            using (var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(exe);
                await response.Content.CopyToAsync(file);
            }

            Process.Start(new ProcessStartInfo(exe, "--install") { UseShellExecute = false });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
