using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace BatteryHub.Services;

/// <summary>
/// A tiny web page with your batteries, to open on your phone over Wi-Fi. Protected by a 6-digit PIN
/// (5 wrong tries = that address is blocked for 5 minutes). Off by default; only runs while enabled.
/// </summary>
public sealed class StatusServer : IDisposable
{
    sealed record Item(string Name, string Kind, int? Percent, bool Charging, bool Connected, string Detail);

    readonly TcpListener _listener;
    readonly string _pin;
    readonly CancellationTokenSource _stop = new();
    readonly Dictionary<IPAddress, (int Fails, DateTime Until)> _blocked = new();
    volatile Item[] _items = Array.Empty<Item>();

    public int Port { get; }

    public StatusServer(int port, string pin)
    {
        Port = port;
        _pin = pin;
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    /// <summary>The address to type on the phone, e.g. http://192.168.1.23:8765</summary>
    public string Url => $"http://{LocalAddress() ?? "localhost"}:{Port}";

    public static string NewPin() => Random.Shared.Next(0, 1_000_000).ToString("D6");

    public void Publish(IReadOnlyList<BatteryDevice> devices)
    {
        _items = devices.Select(d => new Item(
            d.Name,
            d.Kind.ToString(),
            d.Percent,
            d.Charging,
            d.Connected,
            d.Parts.Count > 1
                ? string.Join(" · ", d.Parts.Where(p => p.Percent.HasValue).Select(p => $"{(p.Label == "Case" ? "case" : p.Label)} {p.Percent}%"))
                : !d.Connected ? $"niet verbonden · {HistoryStore.FormatMomentShort(d.LastUpdated)}"
                : d.Charging ? "wordt opgeladen" : d.Source)).ToArray();
    }

    async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 5000;
                var stream = client.GetStream();
                var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;

                // Read the request head (we only serve GET)
                var head = new StringBuilder();
                var buffer = new byte[2048];
                while (!head.ToString().Contains("\r\n\r\n") && head.Length < 8192)
                {
                    int n = await stream.ReadAsync(buffer);
                    if (n == 0) return;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }
                var lines = head.ToString().Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 2 || parts[0] != "GET") { await SendAsync(stream, 405, "text/plain", "Method not allowed"); return; }

                var uri = new Uri("http://x" + parts[1]);
                string path = uri.AbsolutePath;
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                string? cookiePin = lines.FirstOrDefault(l => l.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))?
                    .Split(';').Select(c => c.Trim()).FirstOrDefault(c => c.Contains("bh_pin="))?.Split('=').Last();
                string? givenPin = query["pin"] ?? cookiePin;

                bool blocked;
                lock (_blocked) blocked = _blocked.TryGetValue(remote, out var b) && b.Fails >= 5 && b.Until > DateTime.Now;
                if (blocked)
                {
                    await SendAsync(stream, 429, "text/html; charset=utf-8", Page("Even wachten", "<p>Te vaak een verkeerde pincode. Probeer het over een paar minuten opnieuw.</p>"));
                    return;
                }

                bool ok = givenPin != null && CryptographicEquals(givenPin, _pin);
                if (!ok)
                {
                    if (givenPin != null)
                        lock (_blocked)
                        {
                            _blocked.TryGetValue(remote, out var b);
                            _blocked[remote] = (b.Fails + 1, DateTime.Now.AddMinutes(5));
                        }
                    await SendAsync(stream, path.StartsWith("/api") ? 401 : 200, "text/html; charset=utf-8", PinPage(givenPin != null));
                    return;
                }
                lock (_blocked) _blocked.Remove(remote);

                if (path == "/api/status")
                {
                    await SendAsync(stream, 200, "application/json", JsonSerializer.Serialize(new { updated = DateTime.Now.ToString("HH:mm"), devices = _items }));
                    return;
                }
                await SendAsync(stream, 200, "text/html; charset=utf-8", StatusPage(), $"bh_pin={_pin}; Path=/; Max-Age=2592000; SameSite=Strict; HttpOnly");
            }
            catch { }
        }
    }

    static bool CryptographicEquals(string a, string b) =>
        a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    static async Task SendAsync(Stream stream, int status, string type, string body, string? cookie = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        string reason = status switch { 200 => "OK", 401 => "Unauthorized", 405 => "Method Not Allowed", 429 => "Too Many Requests", _ => "OK" };
        var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n" +
                     "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\n" +
                     (cookie != null ? $"Set-Cookie: {cookie}\r\n" : "") + "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        await stream.WriteAsync(bytes);
    }

    const string Css = """
        :root{--bg:#f3f3f3;--card:#fff;--text:#1a1a1a;--sub:#666;--track:#e2e2e2;--border:#e5e5e5}
        @media (prefers-color-scheme:dark){:root{--bg:#1c1c1c;--card:#2b2b2b;--text:#f3f3f3;--sub:#aaa;--track:#444;--border:#3a3a3a}}
        *{box-sizing:border-box}body{margin:0;padding:20px 16px;background:var(--bg);color:var(--text);font-family:"Segoe UI",system-ui,sans-serif}
        h1{font-size:22px;font-weight:600;margin:0 0 4px}.sub{color:var(--sub);font-size:13px;margin:0 0 16px}
        .card{background:var(--card);border:1px solid var(--border);border-radius:12px;padding:14px 16px;margin-bottom:10px}
        .row{display:flex;justify-content:space-between;align-items:baseline}.name{font-weight:600;font-size:15px}
        .pct{font-weight:600;font-size:20px}.detail{color:var(--sub);font-size:12px;margin-top:6px}
        .bar{height:6px;background:var(--track);border-radius:3px;margin-top:8px;overflow:hidden}.fill{height:100%;border-radius:3px}
        .dim{opacity:.55}input{font-size:22px;padding:10px;width:100%;border-radius:8px;border:1px solid var(--border);background:var(--card);color:var(--text);letter-spacing:6px;text-align:center}
        button{margin-top:12px;width:100%;padding:12px;font-size:16px;border:0;border-radius:8px;background:#0F6E56;color:#fff}
        """;

    static string Page(string title, string body) =>
        $"<!doctype html><html lang=\"nl\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
        $"<title>{WebUtility.HtmlEncode(title)}</title><style>{Css}</style></head><body>{body}</body></html>";

    static string PinPage(bool wrong) => Page(AppInfo.Name,
        $"<h1>{AppInfo.Name}</h1><p class=\"sub\">Vul de pincode in die je in {AppInfo.Name} ziet bij Instellingen.</p>" +
        (wrong ? "<p style=\"color:#e24b4a\">Die pincode klopt niet.</p>" : "") +
        "<form method=\"get\" action=\"/\"><input name=\"pin\" inputmode=\"numeric\" pattern=\"[0-9]{6}\" maxlength=\"6\" autofocus>" +
        "<button type=\"submit\">Openen</button></form>");

    static string StatusPage() => Page(AppInfo.Name, $$"""
        <h1>{{AppInfo.Name}}</h1><p class="sub" id="updated">Laden…</p><div id="list"></div>
        <script>
        function color(p,c){if(c)return'#0096ff';if(p==null)return'#888';if(p<=20)return'#f03c3c';if(p<=40)return'#ffaa00';return'#28be5a'}
        async function load(){
          const r=await fetch('/api/status',{cache:'no-store'});if(!r.ok){location.reload();return}
          const s=await r.json();document.getElementById('updated').textContent='Bijgewerkt om '+s.updated;
          const list=document.getElementById('list');list.textContent='';
          for(const d of s.devices){
            const card=document.createElement('div');card.className='card'+(d.Connected?'':' dim');
            const row=document.createElement('div');row.className='row';
            const n=document.createElement('span');n.className='name';n.textContent=d.Name;
            const p=document.createElement('span');p.className='pct';p.textContent=d.Percent==null?'—':d.Percent+'%';
            row.append(n,p);const bar=document.createElement('div');bar.className='bar';
            const f=document.createElement('div');f.className='fill';f.style.width=(d.Percent||0)+'%';f.style.background=color(d.Percent,d.Charging);
            bar.append(f);const det=document.createElement('div');det.className='detail';det.textContent=d.Detail||'';
            card.append(row,bar,det);list.append(card);
          }
        }
        load();setInterval(load,15000);
        </script>
        """);

    /// <summary>The pc's address on the local network (Wi-Fi or Ethernet with a gateway).</summary>
    public static string? LocalAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .FirstOrDefault();
        }
        catch { return null; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch { }
    }
}
