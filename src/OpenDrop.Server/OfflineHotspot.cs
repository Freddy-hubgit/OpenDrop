using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using QRCoder;

// Separate, temporary listener: only encrypted signaling is reachable from the phone.
internal sealed class OfflineHotspot : IHostedService
{
    internal const long FileLimit = 150_000_000;
    private const int SignalPort = 5181;
    private const string Origin = "https://freddy-hubgit.github.io";
    private const string PhonePage = Origin + "/OpenDrop/webrtc-offline/";
    private readonly SemaphoreSlim gate = new(1);
    private readonly ILogger<OfflineHotspot> logger;
    private readonly string journal;
    private Session? current;
    private volatile bool busy;
    private WebApplication? signalServer;
    private WindowsOfflineHotspot? windows;
    private Saved? saved;
    private FileStream? ownership;
    private string? recoveryError;
    internal bool Active => busy || saved is not null || windows is not null;

    internal OfflineHotspot(string directory, ILogger<OfflineHotspot> logger)
    {
        journal = Path.Combine(directory, "offline-hotspot.json");
        this.logger = logger;
    }

    private sealed record Saved(string Interface, string Id, string? Original);
    private sealed class Session(string ssid, string password, string ip)
    {
        internal readonly string Ssid = ssid, Password = password, Ip = ip;
        internal readonly string Id = RandomHex(16), Secret = RandomHex(32);
        internal readonly DateTimeOffset Expires = DateTimeOffset.UtcNow.AddMinutes(10);
        internal readonly object Gate = new();
        internal Signal? Offer, Answer;
        internal string Link => PhonePage + "#id=" + Id + "&ip=" + Ip + "&k=" + Secret;
    }
    internal sealed record Signal(string Iv, string Ct);
    private static string RandomHex(int n) => Convert.ToHexString(RandomNumberGenerator.GetBytes(n)).ToLowerInvariant();
    private static bool Valid(Signal? s) => s is not null &&
        s.Iv is { Length: 24 } && s.Ct is { Length: >= 32 and <= 65536 } &&
        s.Ct.Length % 2 == 0 && s.Iv.All(Uri.IsHexDigit) && s.Ct.All(Uri.IsHexDigit);

    internal object Snapshot() => new { supported = OperatingSystem.IsLinux() || OperatingSystem.IsWindows(),
        platform = OperatingSystem.IsWindows() ? "Windows" : "Linux", active = Active,
        recoveryError = recoveryError ?? (windows is { Running: false } && !busy ? "Der Windows-Hotspot wurde beendet. Bitte Sitzung beenden und neu starten." : null),
        ready = current is not null && windows is not { Running: false }, ssid = current?.Ssid, expires = current?.Expires };
    internal IResult Config() => current is { } s
        ? Results.Ok(new { session = s.Id, secret = s.Secret, url = s.Link, hasQr = true })
        : Results.Conflict();
    internal IResult Qr(bool wifi) => current is { } s
        ? Results.File(PngByteQRCodeHelper.GetQRCode(wifi ? $"WIFI:T:WPA;S:{s.Ssid};P:{s.Password};;" : s.Link,
            QRCodeGenerator.ECCLevel.M, 6), "image/png") : Results.NotFound();
    internal IResult Offer(Signal? value)
    {
        if (current is not { } s || s.Expires <= DateTimeOffset.UtcNow || !Valid(value)) return Results.BadRequest();
        lock (s.Gate) { if (s.Offer is not null) return Results.Conflict(); s.Offer = value; }
        return Results.Ok(new { ok = true });
    }
    internal IResult Answer()
    {
        if (current is not { } s) return Results.Conflict();
        lock (s.Gate) return Results.Ok(new { answer = s.Answer });
    }

    private static async Task<(int Code,string Out)> Nm(params string[] args)
    {
        using var p = new Process { StartInfo = new ProcessStartInfo("nmcli") {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        p.StartInfo.Environment["LC_ALL"] = "C";
        p.StartInfo.ArgumentList.Add("--wait"); p.StartInfo.ArgumentList.Add("25");
        foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
        p.Start();
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(32));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch { try { p.Kill(true); } catch { } throw; }
        await error; // Never log command output containing hotspot credentials.
        return (p.ExitCode, (await output).Trim());
    }
    private static async Task<string> Run(params string[] args)
    {
        var result = await Nm(args);
        if (result.Code != 0) throw new InvalidOperationException("NetworkManager konnte den WLAN-Schritt nicht durchführen.");
        return result.Out;
    }
    private static bool Uuid(string? s) => Guid.TryParseExact(s, "D", out _);
    private static bool InterfaceName(string? s) => s is not null && Regex.IsMatch(s, @"\A[a-zA-Z0-9_.-]{1,15}\z");
    private void Own()
    {
        if (ownership is not null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        ownership = new FileStream(journal + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private void Save(Saved value)
    {
        var tmp = journal + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value));
        File.Move(tmp, journal, true);
        saved = value;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(journal)) return;
        await gate.WaitAsync(cancellationToken);
        try
        {
            Own();
            saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(journal));
            if (saved is not { } s || !InterfaceName(s.Interface) || !Uuid(s.Id) ||
                s.Original is not null && !Uuid(s.Original)) throw new InvalidDataException();
            await Cleanup();
        }
        catch { recoveryError = "Alte Hotspot-Sitzung konnte nicht wiederhergestellt werden. Prüfe das WLAN."; }
        finally { gate.Release(); }
    }

    internal async Task<IResult> Begin(Func<bool> radioBusy)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return Results.BadRequest("Automatischer Hotspot wird auf diesem System nicht unterstützt.");
        await gate.WaitAsync();
        try
        {
            if (Active || recoveryError is not null) return Results.Conflict("Beende zuerst die vorhandene Hotspot-Sitzung.");
            if (radioBusy()) return Results.Conflict("Deaktiviere zuerst AirDrop, Quick Share und OpenDrop-Sichtbarkeit.");
            busy = true;
            Own();
            var ssid = (OperatingSystem.IsWindows() ? "DIRECT-OD-" : "OpenDrop-") + RandomHex(3);
            var password = RandomHex(12);
            string ip;
            if (OperatingSystem.IsWindows())
            {
                windows = new WindowsOfflineHotspot();
                ip = (await windows.Start(ssid, password)).ToString();
            }
            else
            {
                var devices = (await Run("-t", "-f", "DEVICE,TYPE,STATE", "device", "status")).Split('\n');
                var wifi = devices.Select(x => x.Split(':')).Where(x => x.Length == 3 && x[1] == "wifi" &&
                    (x[2] is "connected" or "disconnected") && InterfaceName(x[0])).OrderByDescending(x => x[2] == "connected").FirstOrDefault();
                if (wifi is null) throw new InvalidOperationException("Kein verfügbares WLAN-Gerät gefunden.");
                var iface = wifi[0];
                var old = await Run("-g", "GENERAL.CON-UUID", "device", "show", iface);
                var original = Uuid(old) ? old : null;
                if (original is not null && (await Run("-g", "802-11-wireless.mode", "connection", "show", "uuid", original)) == "ap")
                    throw new InvalidOperationException("Ein anderer Hotspot ist bereits aktiv.");
                var id = Guid.NewGuid().ToString();
                Save(new(iface, id, original));
                await Run("connection", "add", "type", "wifi", "ifname", iface, "con-name", ssid, "ssid", ssid,
                    "connection.uuid", id, "connection.autoconnect", "no", "802-11-wireless.mode", "ap",
                    "802-11-wireless.band", "bg", "802-11-wireless-security.key-mgmt", "wpa-psk",
                    "802-11-wireless-security.psk", password, "ipv4.method", "shared", "ipv6.method", "disabled");
                await Run("connection", "up", "uuid", id, "ifname", iface);
                ip = (await Run("-g", "IP4.ADDRESS", "device", "show", iface)).Split('\n')[0].Split('/')[0];
            }
            if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                !(address.GetAddressBytes()[0] == 10 || address.GetAddressBytes()[0] == 192 && address.GetAddressBytes()[1] == 168 ||
                  address.GetAddressBytes()[0] == 172 && address.GetAddressBytes()[1] is >= 16 and <= 31)) throw new InvalidOperationException("Keine private Hotspot-Adresse.");
            var s = new Session(ssid, password, ip);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders(); // No logging of secret invitation URLs.
            builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 70000; k.Listen(address, SignalPort); });
            var server = builder.Build();
            signalServer = server;
            server.Run(async ctx =>
            {
                if (ctx.Request.Host.Host != s.Ip || ctx.Request.Host.Port != SignalPort ||
                    ctx.Request.Headers.Origin != Origin || ctx.Request.Path != "/signal/" + s.Id ||
                    s.Expires <= DateTimeOffset.UtcNow)
                { ctx.Response.StatusCode = 404; return; }
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Headers["Access-Control-Allow-Origin"] = Origin;
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                ctx.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
                ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
                ctx.Response.Headers["Vary"] = "Origin";
                if (HttpMethods.IsOptions(ctx.Request.Method)) { ctx.Response.StatusCode = 204; return; }
                if (HttpMethods.IsGet(ctx.Request.Method))
                {
                    Signal? offer; lock (s.Gate) offer = s.Offer;
                    if (offer is null) { ctx.Response.StatusCode = 409; return; }
                    await ctx.Response.WriteAsJsonAsync(offer); return;
                }
                if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.StatusCode = 405; return; }
                Signal? value;
                try { value = await ctx.Request.ReadFromJsonAsync<Signal>(); }
                catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException) { ctx.Response.StatusCode = 400; return; }
                if (!Valid(value)) { ctx.Response.StatusCode = 400; return; }
                lock (s.Gate)
                {
                    if (s.Offer is null || s.Answer is not null) { ctx.Response.StatusCode = 409; return; }
                    s.Answer = value;
                }
                await ctx.Response.WriteAsJsonAsync(new { ok = true });
            });
            await server.StartAsync();
            current = s;
            return Results.Ok(Snapshot());
        }
        catch (Exception e)
        {
            logger.LogWarning("Offline-Hotspot konnte nicht gestartet werden ({Type}).", e.GetType().Name);
            try { await Cleanup(); } catch { recoveryError = "WLAN konnte nicht automatisch wiederhergestellt werden."; }
            return Results.Problem(e is InvalidOperationException ? e.Message : OperatingSystem.IsWindows()
                ? "Hotspot konnte nicht eingerichtet werden. Prüfe Wi-Fi Direct und Port 5181."
                : "Hotspot konnte nicht eingerichtet werden. Prüfe NetworkManager und Port 5181.");
        }
        finally { busy = false; gate.Release(); }
    }

    private async Task Cleanup()
    {
        current = null;
        if (signalServer is { } server)
        {
            signalServer = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await server.StopAsync(timeout.Token); } finally { await server.DisposeAsync(); }
        }
        if (windows is { } hotspot)
        {
            await hotspot.DisposeAsync();
            windows = null;
        }
        if (saved is { } s)
        {
            // Validate ownership even when recovering after a crash.
            if (!Uuid(s.Id) || !InterfaceName(s.Interface) || s.Original is not null && !Uuid(s.Original))
                throw new InvalidDataException();
            // The profile list uses UUID, not the per-profile property connection.uuid.
            var profiles = (await Run("-g", "UUID", "connection", "show"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (profiles.Contains(s.Id, StringComparer.OrdinalIgnoreCase))
            {
                var name = await Run("-g", "connection.id", "connection", "show", "uuid", s.Id);
                if (!Regex.IsMatch(name, @"\AOpenDrop-[0-9a-f]{6}\z")) throw new InvalidDataException();
                await Nm("connection", "down", "uuid", s.Id);
                await Run("connection", "delete", "uuid", s.Id);
            }
            if (s.Original is not null && await Run("-g", "GENERAL.CON-UUID", "device", "show", s.Interface) != s.Original)
                await Run("connection", "up", "uuid", s.Original, "ifname", s.Interface);
            File.Delete(journal);
            saved = null;
        }
        recoveryError = null;
        ownership?.Dispose(); ownership = null;
    }
    internal async Task<IResult> End()
    {
        await gate.WaitAsync();
        try { if (Active || signalServer is not null || ownership is not null) await Cleanup(); return Results.Ok(Snapshot()); }
        catch { recoveryError = "WLAN konnte nicht automatisch wiederhergestellt werden. Erneut beenden oder WLAN manuell verbinden."; return Results.Problem(recoveryError); }
        finally { gate.Release(); }
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) await End();
    }
}
