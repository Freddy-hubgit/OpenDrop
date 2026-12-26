using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using QRCoder;

if (args is ["--update-target"])
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(UpdateTarget.Current));
    return;
}

if (args is ["--quick-visibility", var command])
{
    await QuickVisibility.SendAsync(command);
    return;
}

if (args is ["--diagnose-awdl"])
{
    object status = OperatingSystem.IsLinux()
        ? await LinuxAirDropDiagnosis.ReadAsync(CancellationToken.None)
        : await AirDropStatus.ReadAsync(CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(status, new System.Text.Json.JsonSerializerOptions
    {
        WriteIndented = true
    }));
    return;
}

const long maxUploadBytes = 100L * 1024 * 1024;
#if OPENDROP_DESKTOP
var sendFile = args is ["--send-file", var path] && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
if (args is ["--send-file", ..])
{
    if (sendFile is null) return;
    args = [];
}
var quickBackground = args.Length > 0 && args[0] == "--quick-background";
byte quickCommand = 1;
if (quickBackground)
{
    args = args[1..];
    if (args is ["lan" or "friends", ..])
    {
        quickCommand = args[0] == "lan" ? (byte)5 : (byte)6;
        args = args[1..];
    }
}
#endif
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
var settings = builder.Configuration.GetSection("OpenDrop");
var onlineTransfer = new OnlineTransfer(settings);
var port = settings.GetValue("Port", 5180);
if (port is < 1024 or > 65535)
    throw new InvalidOperationException("OpenDrop:Port muss zwischen 1024 und 65535 liegen.");
#if OPENDROP_DESKTOP
if (quickBackground && await QuickVisibility.TrySendAsync(port, quickCommand)) return;
if (sendFile is not null ? await QuickVisibility.TryQueueFileAsync(port, sendFile, 1100)
    : !quickBackground && await QuickVisibility.TryShowAsync(port, 200)) return;
#endif

var localUrl = $"http://127.0.0.1:{port}";
var transferUrl = localUrl;
IPAddress? lanAddress = null;
X509Certificate2? certificate = null;
X509Certificate2Collection? certificateChain = null;

if (settings["LanIp"] is { Length: > 0 } lanIp)
{
    if (!IPAddress.TryParse(lanIp, out lanAddress) ||
        lanAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        throw new InvalidOperationException("OpenDrop:LanIp muss eine private IPv4-Adresse sein.");

    var bytes = lanAddress.GetAddressBytes();
    if (!(bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
          (bytes[0] == 192 && bytes[1] == 168)))
        throw new InvalidOperationException("Als LAN-Adresse sind private IPv4-Adressen erlaubt.");

    var host = settings["LanHost"] ?? lanAddress.ToString();
    if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
        throw new InvalidOperationException("OpenDrop:LanHost muss ein DNS-Name oder eine IPv4-Adresse sein.");

    var pfxPath = settings["PfxPath"];
    if (string.IsNullOrWhiteSpace(pfxPath))
        throw new InvalidOperationException("LAN-Empfang erfordert OpenDrop:PfxPath und ein vertrauenswürdiges TLS-Zertifikat.");

    certificateChain = X509CertificateLoader.LoadPkcs12CollectionFromFile(
        Path.GetFullPath(pfxPath), settings["PfxPassword"]);
    certificate = certificateChain.OfType<X509Certificate2>().SingleOrDefault(item => item.HasPrivateKey)
        ?? throw new InvalidOperationException("Das PFX benötigt ein Serverzertifikat mit privatem Schlüssel.");
    certificateChain.Remove(certificate);
    transferUrl = new UriBuilder("https", host, port).Uri.GetLeftPart(UriPartial.Authority);
}

var friendDirectory = settings["FriendDirectory"] ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenDropWindows");
var desktopTls = false;
var browserTls = false;
string? browserTlsError = null;
var linuxBrowserCertificate = OperatingSystem.IsLinux() && settings["LanIp"] is null ? new LinuxBrowserCertificate(friendDirectory) : null;
#if OPENDROP_DESKTOP
var browserCertificate = settings["LanIp"] is null ? new BrowserCertificate(friendDirectory) : null;
if (lanAddress is null && PeerCertificate.FindWifiAddress() is { } wifiAddress)
{
    if (browserCertificate?.Enabled == true)
    {
        try
        {
            certificate = browserCertificate.CreateServerCertificate(wifiAddress);
            browserTls = true;
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            browserTlsError = "Das lokale HTTPS-Zertifikat konnte nicht geladen werden.";
        }
    }
    certificate ??= PeerCertificate.Create(wifiAddress);
    lanAddress = wifiAddress;
    transferUrl = new UriBuilder("https", wifiAddress.ToString(), port).Uri.GetLeftPart(UriPartial.Authority);
    desktopTls = true;
}
#endif
if (OperatingSystem.IsLinux() && linuxBrowserCertificate?.Enabled == true && lanAddress is null)
{
    if (PeerCertificate.FindWifiAddress() is { } address)
    {
        try
        {
            certificate = linuxBrowserCertificate.CreateServerCertificate(address);
            browserTls = desktopTls = true;
            lanAddress = address;
            transferUrl = new UriBuilder("https", address.ToString(), port).Uri.GetLeftPart(UriPartial.Authority);
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            browserTlsError = "Das lokale HTTPS-Zertifikat konnte nicht geladen werden.";
        }
    }
    else browserTlsError = "Kein WLAN mit privater IPv4-Adresse verbunden.";
}
var appOnlyTls = desktopTls && !browserTls;
using var tlsCertificate = certificate;
var allowedLanHost = new Uri(transferUrl).Host;
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = maxUploadBytes;
    server.Listen(IPAddress.Loopback, port, listener => listener.Protocols = HttpProtocols.Http1);
    if (lanAddress is not null)
        server.Listen(lanAddress, port, listener => listener.UseHttps(tlsCertificate!,
            https => https.ServerCertificateChain = certificateChain));
});

var folderPreference = settings["Inbox"] is null ? Path.Combine(friendDirectory, "receive-folder.txt") : null;
var inbox = Path.GetFullPath(settings["Inbox"] ??
    (folderPreference is null ? null : ReceiveFolderPreference.Read(folderPreference)) ?? WindowsDownloads.GetPath());
var store = new Inbox(inbox, friendDirectory);
Invitation CreateInvitation()
{
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var url = $"{(appOnlyTls ? localUrl : transferUrl)}/#pair={token}";
    var desktopUrl = desktopTls
        ? $"{transferUrl}/#pair={token}&pin={certificate!.GetCertHashString(HashAlgorithmName.SHA256)}"
        : url;
    return new(url, desktopUrl, Encoding.ASCII.GetBytes(token), DateTimeOffset.UtcNow.AddMinutes(15),
        Guid.NewGuid(), PngByteQRCodeHelper.GetQRCode(url, QRCodeGenerator.ECCLevel.Q, 6));
}
var activeInvitation = CreateInvitation();
using var uploadSlot = new SemaphoreSlim(1);
var certificatePin = desktopTls ? certificate!.GetCertHashString(HashAlgorithmName.SHA256) : null;
var friends = new FriendBook(friendDirectory);
var nearby = new NearbyDevices(lanAddress is null ? null : transferUrl, certificatePin, friends);
var connections = new ConnectionRequests(certificatePin, transferUrl, friends);
var quickVisibility = new QuickVisibility(nearby, connections, friendDirectory, port);
builder.Services.AddHostedService<NearbyDevices>(_ => nearby);
#if OPENDROP_DESKTOP
builder.Services.AddHostedService<QuickVisibility>(_ => quickVisibility);
#endif
#if OPENDROP_DESKTOP
var quickShareAvailable = true;
#else
var quickShareAvailable = OperatingSystem.IsLinux();
#endif
if (quickShareAvailable)
{
    builder.Services.AddSingleton(sp => new QuickShareReceiver(
        inbox, store, Path.Combine(friendDirectory, "quick-share.enabled"), sp.GetRequiredService<ILogger<QuickShareReceiver>>()));
    builder.Services.AddHostedService<QuickShareReceiver>(sp => sp.GetRequiredService<QuickShareReceiver>());
}
if (OperatingSystem.IsLinux())
{
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(90));
    builder.Services.AddSingleton(sp => new LinuxAirDrop(inbox, store,
        Path.Combine(friendDirectory, "airdrop-legacy.json"), sp.GetRequiredService<ILogger<LinuxAirDrop>>()));
    builder.Services.AddHostedService<LinuxAirDrop>(sp => sp.GetRequiredService<LinuxAirDrop>());
}
builder.Services.AddSingleton(sp => new OfflineHotspot(friendDirectory, sp.GetRequiredService<ILogger<OfflineHotspot>>()));
builder.Services.AddHostedService<OfflineHotspot>(sp => sp.GetRequiredService<OfflineHotspot>());
await using var app = builder.Build();
var offline = app.Services.GetRequiredService<OfflineHotspot>();
var linuxUpdater = OperatingSystem.IsLinux() ? new LinuxAppUpdater() : null;

app.Use(async (context, next) =>
{
    var expectedHost = context.Request.IsHttps ? allowedLanHost : "127.0.0.1";
    if (!string.Equals(context.Request.Host.Host, expectedHost, StringComparison.OrdinalIgnoreCase) ||
        context.Request.Host.Port != port)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (context.Request.Path.StartsWithSegments("/peer") &&
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        limit.MaxRequestBodySize = 4096;

    if (desktopTls && context.Request.IsHttps && !nearby.IsDiscoverable)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    var onlinePage = context.Request.Path == "/online.html" || context.Request.Path == "/owner";
    if (onlinePage && !IsOwner(context))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var onlineImageSource = onlinePage ? " data:" : "";
    var onlineConnectSource = onlinePage && onlineTransfer.Origin is { } origin ? " " + origin : "";
    context.Response.Headers["Content-Security-Policy"] =
        $"default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'{onlineImageSource}; " +
        $"connect-src 'self'{onlineConnectSource}; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    await next(context);
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/owner", (HttpContext context) =>
    IsOwner(context) ? Results.File(Path.Combine(app.Environment.ContentRootPath, "owner.html"),
        "text/html; charset=utf-8") : Results.NotFound());
app.MapGet("/owner/offline/status", (HttpContext context) => IsOwner(context) ? Results.Ok(offline.Snapshot()) : Results.NotFound());
app.MapPost("/owner/offline/start", (Func<HttpContext, Task<IResult>>)(context => IsOwnerAction(context)
    ? offline.Begin(() => nearby.IsDiscoverable || uploadSlot.CurrentCount == 0 ||
        app.Services.GetService<LinuxAirDrop>()?.IsActive == true || Directory.Exists("/sys/class/net/awdl0") ||
        app.Services.GetService<QuickShareReceiver>() is { } qs && (qs.Status != "Ausgeschaltet" || qs.TransferInProgress))
    : Task.FromResult(Results.NotFound())));
app.MapPost("/owner/offline/stop", (Func<HttpContext, Task<IResult>>)(context => IsOwnerAction(context) ? offline.End() : Task.FromResult(Results.NotFound())));
app.MapGet("/owner/offline/config", (HttpContext context) => IsOwner(context) ? offline.Config() : Results.NotFound());
app.MapGet("/owner/offline/qr", (HttpContext context, bool wifi) => IsOwner(context) ? offline.Qr(wifi) : Results.NotFound());
app.MapPost("/owner/offline/offer", (HttpContext context, OfflineHotspot.Signal signal) =>
    IsOwnerAction(context) ? offline.Offer(signal) : Results.NotFound());
app.MapGet("/owner/offline/answer", (HttpContext context) => IsOwner(context) ? offline.Answer() : Results.NotFound());
app.MapPost("/owner/offline/save", async (HttpContext context, string name) =>
{
    if (!IsOwnerAction(context) || !offline.Active) return Results.NotFound();
    if (!Inbox.IsValidName(name) || context.Request.ContentType != "application/octet-stream" ||
        context.Request.ContentLength is > OfflineHotspot.FileLimit) return Results.BadRequest();
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } max)
        max.MaxRequestBodySize = OfflineHotspot.FileLimit;
    if (!await uploadSlot.WaitAsync(0, context.RequestAborted)) return Results.StatusCode(429);
    try
    {
        return Results.Ok(await store.SaveAsync(name, context.Request.Body, OfflineHotspot.FileLimit,
            context.RequestAborted, method: TransferMethod.Lan));
    }
    catch (UploadTooLargeException) { return Results.StatusCode(413); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    { return Results.Problem("Empfangsdatei konnte nicht gespeichert werden."); }
    finally { uploadSlot.Release(); }
});
app.MapGet("/owner/device-status", async (HttpContext context) =>
{
    if (!IsOwner(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(await DashboardDeviceStatus.ReadAsync(context.RequestAborted));
});
app.MapGet("/owner/settings/platform", (HttpContext context) =>
{
    if (!IsOwner(context)) return Results.NotFound();
    var target = UpdateTarget.Current;
    return Results.Ok(new
    {
        platform = target?.Platform ?? "Unbekannt",
        architecture = target?.Architecture,
        version = typeof(UpdateTarget).Assembly.GetName().Version!.ToString(3),
        assetName = target?.AssetName,
        receiveFolder = inbox,
        preferredFolder = folderPreference is null ? null : ReceiveFolderPreference.Read(folderPreference),
        canChooseFolder = OperatingSystem.IsLinux() && folderPreference is not null
    });
});
if (OperatingSystem.IsLinux())
{
    object BrowserHttpsState() => new
    {
        available = linuxBrowserCertificate is not null,
        enabled = linuxBrowserCertificate?.Enabled == true,
        active = browserTls,
        error = browserTlsError,
        certificateFolder = linuxBrowserCertificate?.Folder
    };
    var browserHttpsGate = new object();
    app.MapGet("/owner/settings/browser-https", (HttpContext context) =>
        IsOwner(context) ? Results.Ok(BrowserHttpsState()) : Results.NotFound());
    app.MapPost("/owner/settings/browser-https", (HttpContext context, LinuxBrowserHttpsPreference preference) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (linuxBrowserCertificate is null) return Results.Conflict("HTTPS wird beim Start vorgegeben.");
        lock (browserHttpsGate)
        {
            try
            {
                if (preference.Enabled) linuxBrowserCertificate.Enable();
                else { linuxBrowserCertificate.Disable(); nearby.SetVisibility(false); }
                return Results.Ok(BrowserHttpsState());
            }
            catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Results.Problem("Lokales HTTPS konnte nicht eingerichtet werden. Prüfe die Dateiberechtigungen.", statusCode: 500);
            }
        }
    });
    app.MapPost("/owner/settings/folder", (HttpContext context, LinuxFolderPreference preference) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (folderPreference is null) return Results.Conflict("Der Empfangsordner wird beim Start vorgegeben.");
        if (preference.Folder is not { Length: > 0 and <= 4096 } folder ||
            folder.Any(char.IsControl) || !Path.IsPathFullyQualified(folder))
            return Results.BadRequest("Bitte einen absoluten Ordnerpfad eingeben.");
        try
        {
            ReceiveFolderPreference.Save(folderPreference, folder);
            return Results.Ok(new { folder = Path.GetFullPath(folder) });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Results.BadRequest("Der Ordner konnte nicht gespeichert werden. Prüfe den Pfad und die Zugriffsrechte.");
        }
    });
    app.MapGet("/owner/settings/update", (HttpContext context) =>
        IsOwner(context) ? Results.Ok(linuxUpdater!.Snapshot()) : Results.NotFound());
    app.MapPost("/owner/settings/update", async (HttpContext context) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        await linuxUpdater!.CheckAsync(context.RequestAborted);
        return Results.Ok(linuxUpdater.Snapshot());
    });
    app.MapPost("/owner/settings/update/install", async (HttpContext context) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (offline.Active) return Results.Conflict(new { message = "Beende den Offline-Hotspot vor dem Update." });
        if (app.Services.GetService<LinuxAirDrop>()?.IsActive == true)
            return Results.Conflict(new { message = "Deaktiviere AirDrop vor der Update-Installation." });
        if (uploadSlot.CurrentCount == 0 || app.Services.GetService<QuickShareReceiver>()?.TransferInProgress == true)
            return Results.Conflict(new { message = "Eine Datei wird gerade übertragen. Versuche es danach erneut." });
        var job = await linuxUpdater!.PrepareAsync(context.RequestAborted);
        if (job is null) return Results.Conflict(linuxUpdater.Snapshot());
        if (!uploadSlot.Wait(0))
        {
            linuxUpdater.Abort(job);
            return Results.Conflict(new { message = "Eine Datei wird gerade übertragen. Versuche es danach erneut." });
        }
        var airDrop = app.Services.GetService<LinuxAirDrop>();
        if (airDrop?.TryPauseForUpdate() == false)
        {
            uploadSlot.Release();
            linuxUpdater.Abort(job);
            return Results.Conflict(new { message = "Deaktiviere AirDrop vor der Update-Installation." });
        }
        var quickShare = app.Services.GetService<QuickShareReceiver>();
        if (quickShare?.TryPauseForUpdate() == false)
        {
            airDrop?.ResumeAfterUpdateAbort();
            uploadSlot.Release();
            linuxUpdater.Abort(job);
            return Results.Conflict(new { message = "Eine Quick-Share-Datei wird gerade übertragen. Versuche es danach erneut." });
        }
        context.Response.OnCompleted(() =>
        {
            // Stop accepting new transfers and let the helper wait for all
            // server/receiver processes. Send the response before stopping Kestrel.
            if (linuxUpdater.Commit(job)) app.Lifetime.StopApplication();
            else
            {
                quickShare?.ResumeAfterUpdateAbort();
                airDrop?.ResumeAfterUpdateAbort();
                uploadSlot.Release();
            }
            return Task.CompletedTask;
        });
        return Results.Ok(linuxUpdater.Snapshot());
    });
}
app.MapGet("/owner/invitation", (HttpContext context) =>
{
    if (!IsOwner(context)) return Results.NotFound();
    var current = Volatile.Read(ref activeInvitation);
    context.Response.Headers.CacheControl = "no-store";
    return Results.Ok(new
    {
        invitation = current.Url,
        windowsInvitation = desktopTls && !nearby.IsVisible ? null : current.DesktopUrl,
        appOnlyTls, browserTls, visible = nearby.IsVisible, current.ExpiresAt, current.Generation, inbox, receipts = store.RecentReceipts(), store.HistorySaveFailed
    });
});
app.MapPost("/owner/invitation/renew", (HttpContext context) =>
{
    if (!IsOwnerAction(context)) return Results.NotFound();
    Volatile.Write(ref activeInvitation, CreateInvitation());
    return Results.NoContent();
});
app.MapGet("/owner/online/config", (HttpContext context) =>
    IsOwner(context) ? Results.Ok(onlineTransfer.Snapshot()) : Results.NotFound());
app.MapPost("/owner/online/config", (HttpContext context, OnlineTransfer.LocalConfiguration config) =>
    IsOwnerAction(context) ? onlineTransfer.Save(config) : Results.NotFound());
app.MapPost("/owner/online/session", (Func<HttpContext, Task<IResult>>)(context => IsOwnerAction(context)
    ? onlineTransfer.CreateAsync(context.RequestAborted)
    : Task.FromResult(Results.NotFound())));

app.MapPost("/owner/online/save", async (HttpContext context) =>
{
    if (!IsOwnerAction(context)) return Results.NotFound();
    const long maxOnline = 49_998_946L;
    var request = context.Request;
    var names = request.Query["name"];
    var sessions = request.Query["sessionId"];
    if (names.Count != 1 || !Inbox.IsValidName(names[0]) ||
        sessions.Count != 1 || !Guid.TryParseExact(sessions[0], "N", out var session) ||
        request.ContentLength is > maxOnline ||
        request.ContentType != "application/octet-stream") return Results.BadRequest();
    if (!await uploadSlot.WaitAsync(0, context.RequestAborted)) return Results.StatusCode(429);
    try
    {
        var receipt = await store.SaveAsync(names[0]!, request.Body, maxOnline,
            context.RequestAborted, method: TransferMethod.Online, onlineSession: session);
        return Results.Ok(receipt);
    }
    catch (UploadTooLargeException) { return Results.StatusCode(413); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        return Results.Problem("Empfangsdatei konnte nicht gespeichert werden.");
    }
    finally { uploadSlot.Release(); }
});
app.MapPost("/owner/online/receipt", (HttpContext context, OnlineReceipt receipt) =>
    !IsOwnerAction(context) ? Results.NotFound() :
        store.RecordOnline(receipt.SessionId, receipt.Name, receipt.Bytes, receipt.IsOutgoing)
            ? Results.NoContent() : Results.BadRequest());

app.MapGet("/owner/airdrop", async (HttpContext context) =>
{
    if (!IsOwner(context)) return Results.NotFound();
    if (OperatingSystem.IsLinux()) return Results.Ok(await LinuxAirDropDiagnosis.ReadAsync(context.RequestAborted));
    return Results.Ok(await AirDropStatus.ReadAsync(context.RequestAborted));
});
using var airDropUpload = new SemaphoreSlim(1);
if (OperatingSystem.IsLinux())
{
    app.MapGet("/owner/airdrop/live", (HttpContext context, LinuxAirDrop airDrop) =>
        IsOwner(context) ? Results.Ok(airDrop.Snapshot()) : Results.NotFound());
    app.MapPost("/owner/airdrop/enabled", (HttpContext context, LinuxAirDrop airDrop, LinuxAirDrop.EnabledInput value) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (value.Enabled && offline.Active) return Results.Conflict("Beende zuerst den Offline-Hotspot.");
        return airDrop.SetEnabled(value.Enabled, value.AutoChannel) ? Results.Ok(airDrop.Snapshot()) :
            Results.Conflict(airDrop.Snapshot());
    });
    app.MapPost("/owner/airdrop/refresh", (HttpContext context, LinuxAirDrop airDrop) =>
        !IsOwnerAction(context) ? Results.NotFound() : airDrop.Refresh() ? Results.Accepted() : Results.Conflict());
    app.MapPost("/owner/airdrop/request", (HttpContext context, LinuxAirDrop airDrop, LinuxAirDrop.Decision decision) =>
        !IsOwnerAction(context) ? Results.NotFound() : airDrop.Respond(decision) ? Results.NoContent() : Results.Conflict());
    app.MapGet("/owner/airdrop/legacy", (HttpContext context, LinuxAirDrop airDrop) =>
        IsOwner(context) ? Results.Ok(airDrop.Legacy()) : Results.NotFound());
    app.MapPost("/owner/airdrop/legacy", (HttpContext context, LinuxAirDrop airDrop, LinuxAirDrop.LegacyOptions options) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        try { return airDrop.SaveLegacy(options) ? Results.NoContent() : Results.BadRequest("Beende AirDrop oder prüfe den SHA-256-Fingerabdruck."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Results.Problem("Die AirDrop-Einstellung konnte nicht gespeichert werden."); }
    });
    app.MapPost("/owner/airdrop/certificate/local", (HttpContext context) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (Path.GetFileName(OwlyProcess.Find()) != "owly-ios10") return Results.Conflict();
        try { return Results.Ok(AirDropCertificate.ReadLocal()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException or ArgumentException)
        { return Results.BadRequest("Kein gültiges, zuvor gespeichertes RSA-1024-Zertifikat gefunden."); }
    });
    app.MapPost("/owner/airdrop/certificate/inspect", async (HttpContext context, LinuxAirDrop airDrop, string peer) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        var task = airDrop.InspectCertificate(peer);
        if (task is null) return Results.Conflict("AirDrop ist beschäftigt oder das Gerät ist nicht mehr verfügbar.");
        try { return Results.Ok(await task); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException)
        { return Results.BadRequest(error is System.ComponentModel.Win32Exception ? "OpenSSL ist nicht verfügbar." : "Kein älteres Zertifikat ermittelt. Entsperre das Gerät, öffne AirDrop und versuche es erneut."); }
    });
    app.MapPost("/owner/airdrop/send", async (HttpContext context, LinuxAirDrop airDrop, string peer, string name) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') ||
            name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 240 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Results.BadRequest("Ungültiger Dateiname.");
        if (!string.Equals(context.Request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            context.Request.ContentLength is not long length || length < 0 || length > maxUploadBytes)
            return Results.BadRequest("Datei muss eine bekannte Größe bis 100 MiB haben.");
        if (!airDrop.CanSend(peer) || !await airDropUpload.WaitAsync(0, context.RequestAborted))
            return Results.Conflict();

        string? staging = null;
        try
        {
            staging = Directory.CreateTempSubdirectory("opendrop-airdrop-").FullName;
            var path = Path.Combine(staging, name);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await context.Request.Body.CopyToAsync(output, context.RequestAborted);
                if (output.Length != length) return Results.BadRequest("Unvollständige Datei.");
            }
            if (!airDrop.SendStaged(peer, path, staging)) return Results.Conflict();
            staging = null;
            return Results.Accepted();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Results.Problem("Datei konnte nicht zum Senden vorbereitet werden."); }
        finally
        {
            if (staging is not null) QuickShareReceiver.DeleteStaging(staging);
            airDropUpload.Release();
        }
    });
}
if (quickShareAvailable)
{
    app.MapGet("/owner/quick-share", (HttpContext context) => IsOwner(context)
        ? Results.Ok(context.RequestServices.GetRequiredService<QuickShareReceiver>().Snapshot())
        : Results.NotFound());
    app.MapPost("/owner/quick-share/enabled", (HttpContext context, QuickShareReceiver receiver, QuickSharePreference preference) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (preference.Enabled && offline.Active) return Results.Conflict("Beende zuerst den Offline-Hotspot.");
        try { receiver.SetEnabled(preference.Enabled); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Die Quick-Share-Einstellung konnte nicht gespeichert werden.");
        }
        return Results.Ok(receiver.Snapshot());
    });
    app.MapPost("/owner/quick-share/refresh", (HttpContext context, QuickShareReceiver receiver) =>
        !IsOwnerAction(context) ? Results.NotFound() :
            receiver.Refresh() ? Results.Accepted() : Results.StatusCode(409));
    app.MapPost("/owner/quick-share/stop-search", (HttpContext context, QuickShareReceiver receiver) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        receiver.StopSearch();
        return Results.Ok();
    });
    app.MapGet("/owner/quick-share/request", (HttpContext context, QuickShareReceiver receiver) =>
        IsOwner(context) ? Results.Ok(new { request = receiver.GetRequest() }) : Results.NotFound());
    app.MapPost("/owner/quick-share/request", (HttpContext context, QuickShareReceiver receiver,
        QuickShareReceiver.Decision decision) => IsOwnerAction(context)
            ? Results.Ok(new { applied = receiver.Respond(decision) }) : Results.NotFound());
}
// Linux has no WinForms file picker. Receive only an explicitly selected
// browser file; never accept arbitrary local filesystem paths over HTTP.
using var quickShareUpload = new SemaphoreSlim(1);
if (OperatingSystem.IsLinux())
{
    app.MapPost("/owner/quick-share/send", async (HttpContext context,
        QuickShareReceiver receiver, string peer, string name) =>
    {
        if (!IsOwnerAction(context)) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(name) > 240 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Results.BadRequest("Ungültiger Dateiname.");
        if (!string.Equals(context.Request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            context.Request.ContentLength is not long length || length < 0 || length > maxUploadBytes)
            return Results.BadRequest("Datei muss eine bekannte Größe bis 100 MiB haben.");
        if (!receiver.CanSend(peer) || !await quickShareUpload.WaitAsync(0, context.RequestAborted))
            return Results.StatusCode(409);

        string? staging = null;
        try
        {
            staging = Directory.CreateTempSubdirectory("opendrop-quick-send-").FullName;
            var path = Path.Combine(staging, name);
            await using (var output = new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await context.Request.Body.CopyToAsync(output, context.RequestAborted);
                if (output.Length != length) return Results.BadRequest("Unvollständige Datei.");
            }
            if (!receiver.SendStaged(peer, path, staging)) return Results.StatusCode(409);
            staging = null; // ownership transferred to QuickShareReceiver
            return Results.Accepted();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Die Datei konnte nicht zum Senden vorbereitet werden.");
        }
        finally
        {
            if (staging is not null) QuickShareReceiver.DeleteStaging(staging);
            quickShareUpload.Release();
        }
    });
}
app.MapGet("/owner/nearby", (HttpContext context) => IsOwner(context)
    ? Results.Ok(nearby.Snapshot())
    : Results.NotFound());
app.MapGet("/owner/quick-visibility", (HttpContext context) => IsOwner(context)
    ? Results.Ok(new { mode = quickVisibility.Mode, tileEnabled = quickVisibility.TileEnabled })
    : Results.NotFound());
app.MapPost("/owner/quick-visibility/tile", (HttpContext context, QuickTile request) =>
{
    if (!IsOwnerAction(context)) return Results.BadRequest();
    try { quickVisibility.SetTileEnabled(request.Enabled); }
    catch (IOException) { return Results.StatusCode(500); }
    catch (UnauthorizedAccessException) { return Results.StatusCode(500); }
    return Results.Ok(new { tileEnabled = quickVisibility.TileEnabled });
});
app.MapPost("/owner/quick-visibility", (HttpContext context, QuickMode request) =>
    IsOwnerAction(context) && quickVisibility.SetMode(request.Mode)
        ? Results.Ok(new { mode = quickVisibility.Mode })
        : Results.BadRequest());
app.MapPost("/owner/nearby", (HttpContext context, NearbyVisibility visibility) =>
{
    if (!IsOwner(context) || context.Request.Headers["X-OpenDrop-UI"] != "nearby")
        return Results.NotFound();
    if (visibility.Enabled && offline.Active) return Results.Conflict("Beende zuerst den Offline-Hotspot.");
    nearby.SetVisibility(visibility.Enabled);
    if (!visibility.Enabled) connections.ClearPending();
    return Results.Ok(nearby.Snapshot());
});
app.MapPost("/owner/friends/visible", (HttpContext context, FriendVisibility visibility) =>
{
    if (!IsOwnerAction(context)) return Results.NotFound();
    if (visibility.Enabled && offline.Active) return Results.Conflict("Beende zuerst den Offline-Hotspot.");
    nearby.SetFriendsVisibility(visibility.Enabled);
    if (!visibility.Enabled) connections.ClearPending();
    return Results.Ok(nearby.Snapshot());
});
app.MapPost("/owner/friends/remove", (HttpContext context, RemoveFriend friend) =>
{
    if (!IsOwnerAction(context) || !ConnectionRequests.IsSecret(friend.Id)) return Results.NotFound();
    if (!friends.Remove(friend.Id)) return Results.Problem("Die Freundesliste konnte nicht gespeichert werden.");
    connections.ClearPending();
    return Results.Ok(nearby.Snapshot());
});
app.MapGet("/owner/requests", (HttpContext context) => IsOwner(context)
    ? Results.Ok(connections.Pending()) : Results.NotFound());
app.MapPost("/owner/requests/respond", (HttpContext context, ConnectionChoice choice) =>
    IsOwnerAction(context) && Guid.TryParseExact(choice.Id, "N", out _)
        ? Results.Ok(connections.Respond(choice)) : Results.NotFound());

app.MapPost("/owner/request", async (HttpContext context, SendOffer offer) =>
{
    if (!IsOwnerAction(context) || !ConnectionRequests.IsSecret(offer.Secret)) return Results.NotFound();
    var peer = nearby.GetEndpoint(offer.Address);
    if (peer is null) return Results.Ok(new OfferResult("unreachable"));
    var result = await ConnectionRequests.SendAsync(peer, "/peer/request",
        new IncomingOffer(Environment.MachineName, offer.Secret, offer.AddFriend && peer.FriendKey is null, peer.FriendKey), context.RequestAborted);
    if (result.State == "pending")
        result = result with { Code = ConnectionRequests.Code(peer.Pin, offer.Secret) };
    return Results.Ok(result);
});

app.MapPost("/owner/request/status", async (HttpContext context, SendOffer offer) =>
{
    if (!IsOwnerAction(context) || !ConnectionRequests.IsSecret(offer.Secret) ||
        !Guid.TryParseExact(offer.Id, "N", out _)) return Results.NotFound();
    var peer = nearby.GetEndpoint(offer.Address);
    if (peer is null) return Results.Ok(new OfferResult("unreachable"));
    var result = await ConnectionRequests.SendAsync(peer, "/peer/request/status",
        new OfferProof(offer.Id!, offer.Secret), context.RequestAborted);
    if (result.State == "accepted" && (!Uri.TryCreate(result.Invitation, UriKind.Absolute, out var link) ||
        link.GetLeftPart(UriPartial.Authority) != peer.Origin || link.AbsolutePath != "/" ||
        link.UserInfo.Length != 0 || link.Query.Length != 0 ||
        !System.Text.RegularExpressions.Regex.IsMatch(link.Fragment, @"\A#pair=[0-9A-F]{64}&pin=" + peer.Pin + @"\z")))
        return Results.Ok(new OfferResult("unreachable"));
    if (result.State == "accepted" && result.FriendAdded && offer.AddFriend && !friends.Add(peer.Name, offer.Secret))
        result = result with { FriendAdded = false };
    return Results.Ok(result);
});

app.MapPost("/peer/request", (HttpContext context, IncomingOffer offer) =>
    desktopTls && nearby.IsDiscoverable && context.Request.IsHttps && context.Connection.RemoteIpAddress is { } address
        && (nearby.IsVisible || (nearby.FriendsVisible && friends.Contains(offer.FriendKey)))
        ? Results.Ok(connections.Receive(address, offer)) : Results.NotFound());
app.MapPost("/peer/request/status", (HttpContext context, OfferProof offer) =>
    desktopTls && nearby.IsDiscoverable && context.Request.IsHttps && context.Connection.RemoteIpAddress is { } address &&
    Guid.TryParseExact(offer.Id, "N", out _)
        ? Results.Ok(connections.Status(address, offer.Id, offer.Secret)) : Results.NotFound());

app.MapGet("/owner/qr.png", (HttpContext context) =>
{
    if (!IsOwner(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(Volatile.Read(ref activeInvitation).Qr, "image/png");
});

app.MapPost("/api/upload", async (HttpContext context) =>
{
    var request = context.Request;
    var authorization = request.Headers.Authorization.ToString();
    var sender = request.IsHttps ? connections.GetUploadSender(context.Connection.RemoteIpAddress, authorization) : null;
    var approved = sender is not null;
    if (desktopTls && request.IsHttps && !nearby.IsVisible && !approved)
        return Results.Problem("In diesem Modus ist eine bestätigte Freundesanfrage nötig.", statusCode: 401);
    var current = Volatile.Read(ref activeInvitation);
    if (!approved &&
        (DateTimeOffset.UtcNow >= current.ExpiresAt ||
        authorization.Length != 7 + current.TokenBytes.Length ||
        !authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
        !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(authorization[7..]), current.TokenBytes)))
        return Results.Problem("Die Einladung fehlt oder ist abgelaufen.", statusCode: 401);

    if (!string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        return Results.Problem("Dateien müssen als Binärdaten übertragen werden.", statusCode: 415);

    if (request.ContentLength > maxUploadBytes)
        return Results.Problem("Maximal 100 MiB pro Datei.", statusCode: 413);

    var names = request.Query["name"];
    if (names.Count != 1 || !Inbox.IsValidName(names[0]))
        return Results.Problem("Ungültiger Dateiname.", statusCode: 400);

    if (!await uploadSlot.WaitAsync(0, context.RequestAborted))
        return Results.Problem("Es läuft bereits eine Übertragung. Bitte versuche es gleich erneut.", statusCode: 429);

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    deadline.CancelAfter(TimeSpan.FromMinutes(5));
    try
    {
        var receipt = await store.SaveAsync(names[0]!, request.Body, maxUploadBytes, deadline.Token, sender, approved ? TransferMethod.Lan : TransferMethod.Browser);
        app.Logger.LogInformation("Empfangen {Id}, {Bytes} Byte", receipt.Id, receipt.Bytes);
        return Results.Json(receipt, statusCode: 201);
    }
    catch (UploadTooLargeException)
    {
        return Results.Problem("Maximal 100 MiB pro Datei.", statusCode: 413);
    }
    catch (Microsoft.AspNetCore.Http.BadHttpRequestException error)
    {
        return Results.Problem("Der Upload konnte nicht vollständig gelesen werden.", statusCode: error.StatusCode);
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        return Results.Problem("Die Übertragung wurde abgebrochen oder hat zu lange gedauert.", statusCode: 408);
    }
    catch (IOException error)
    {
        app.Logger.LogError(error, "Dateiübertragung fehlgeschlagen");
        return Results.Problem("Die Datei konnte nicht gespeichert werden.", statusCode: 500);
    }
    catch (UnauthorizedAccessException error)
    {
        app.Logger.LogError(error, "Kein Schreibzugriff auf den Empfangsordner");
        return Results.Problem("Der Empfangsordner ist nicht beschreibbar.", statusCode: 500);
    }
    finally
    {
        uploadSlot.Release();
    }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"OpenDrop {UpdateTarget.Current?.Label ?? "Server"}: {localUrl}/owner");
    Console.WriteLine($"Empfangsordner: {inbox}");
});
try
{
#if OPENDROP_DESKTOP
    try
    {
        await app.StartAsync();
    }
    catch (Exception error)
    {
        if (quickBackground)
        {
            // A second launch may have won the race to start Kestrel.
            await QuickVisibility.TrySendAsync(port, quickCommand);
            return;
        }
        if (sendFile is not null ? await QuickVisibility.TryQueueFileAsync(port, sendFile, 1200)
            : await QuickVisibility.TryShowAsync(port, 1200)) return;
        await DesktopWindow.ShowAsync(localUrl + "/owner", "Der Empfangsserver konnte nicht starten: " + error.Message);
        return;
    }

    if (port == 5180) DesktopWindow.RememberQuickLaunch();
    if (quickBackground) quickVisibility.Apply(quickCommand);
    var restartExecutable = await DesktopWindow.ShowAsync(localUrl + "/owner",
        transferUrl: transferUrl, startHidden: quickBackground, inbox: store,
        browserCertificate: browserCertificate, browserTls: browserTls, browserTlsError: browserTlsError,
        receiveFolder: inbox, folderPreference: folderPreference,
        quickShare: app.Services.GetRequiredService<QuickShareReceiver>(), prepareTaskbarLauncher: port == 5180,
        initialSendFile: sendFile, registerFileSender: quickVisibility.RegisterFileSender,
        registerWindow: show =>
        {
            quickVisibility.RegisterWindow(show);
            app.Services.GetRequiredService<QuickShareReceiver>().RegisterWindow(show);
        });
    await app.StopAsync();
    if (restartExecutable is not null)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(restartExecutable)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(restartExecutable)!
            };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            System.Diagnostics.Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            await DesktopWindow.ShowAsync(localUrl, $"Die Installation ist fertig, der Start ist fehlgeschlagen: {error.Message} ({restartExecutable})");
        }
    }
#else
    await app.RunAsync();
#endif
}
finally
{
    if (certificateChain is not null)
        foreach (var intermediate in certificateChain)
            intermediate.Dispose();
}

static bool IsOwnerAction(HttpContext context) =>
    IsOwner(context) && context.Request.Headers["X-OpenDrop-UI"] == "nearby";

static bool IsOwner(HttpContext context) =>
    !context.Request.IsHttps &&
    context.Connection.RemoteIpAddress is { } remote &&
    IPAddress.IsLoopback(remote);

internal sealed record LinuxFolderPreference(string Folder);
internal sealed record LinuxBrowserHttpsPreference(bool Enabled);
internal sealed record QuickSharePreference(bool Enabled);
internal sealed record OnlineReceipt(string SessionId, string Name, long Bytes, bool IsOutgoing);
internal sealed record QuickTile(bool Enabled);
internal sealed record QuickMode(string Mode);
internal sealed record Invitation(string Url, string DesktopUrl, byte[] TokenBytes,
    DateTimeOffset ExpiresAt, Guid Generation, byte[] Qr);


