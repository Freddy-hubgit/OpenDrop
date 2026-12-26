using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using QRCoder;

internal sealed partial class OnlineTransfer
{
    private const string DefaultRelay = "https://ngdvrtmkcxtapjpqpuoh.supabase.co/functions/v1/opendrop-relay";
    private const string PhonePage = "https://freddy-hubgit.github.io/OpenDrop/";
    private volatile LocalConfiguration? configuration;
    private readonly bool configurationLocked;
    private readonly string configurationPath;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 4096
    };

    public OnlineTransfer(IConfiguration settings)
    {
        var url = settings["RelayUrl"];
        var key = settings["RelayAdminKey"];
        configurationLocked = url is not null || key is not null;
#if OPENDROP_DESKTOP
        configurationPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenDropWindows", "online-relay.dpapi");
#else
        configurationPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "opendrop", "online-relay.json");
#endif
        var saved = configurationLocked ? new LocalConfiguration(url, key) : ReadLocalConfiguration();
        configuration = Validate(saved);
    }

    private static LocalConfiguration? Validate(LocalConfiguration? input)
    {
        if (input?.Url is not { Length: > 0 and <= 2048 } url ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.AbsolutePath is not ("/" or "/functions/v1/opendrop-relay") ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0 ||
            input.AdminKey is not { } key || !Token().IsMatch(key)) return null;
        return new(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'), key);
    }

    private LocalConfiguration? EffectiveConfiguration => configuration ??
        (configurationLocked ? null : new LocalConfiguration(DefaultRelay, null));

    public string? Origin => EffectiveConfiguration?.Url is { } url ? new Uri(url).GetLeftPart(UriPartial.Authority) : null;

    public object Snapshot()
    {
        var current = EffectiveConfiguration;
        return new { configured = current is not null, locked = configurationLocked,
            automatic = current is { AdminKey: null }, url = current?.Url };
    }

    private LocalConfiguration? ReadLocalConfiguration()
    {
        try
        {
#if OPENDROP_DESKTOP
            var clear = ProtectedData.Unprotect(File.ReadAllBytes(configurationPath), null, DataProtectionScope.CurrentUser);
#else
            if (!OperatingSystem.IsLinux() || !File.Exists(configurationPath)) return null;
            if ((File.GetUnixFileMode(configurationPath) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                return null;
            var clear = File.ReadAllBytes(configurationPath);
#endif
            try { return JsonSerializer.Deserialize<LocalConfiguration>(clear, JsonSerializerOptions.Web); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public IResult Save(LocalConfiguration input)
    {
        if (configurationLocked) return Results.Conflict(new { message = "Die Relay-Konfiguration ist beim Start vorgegeben." });
        var validated = Validate(input);
        if (validated is null) return Results.BadRequest(new { message = "HTTPS-Relay-Adresse und 64-stelligen Hex-Schlüssel prüfen." });
        var clear = JsonSerializer.SerializeToUtf8Bytes(validated, JsonSerializerOptions.Web);
        var temporary = configurationPath + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configurationPath)!);
#if OPENDROP_DESKTOP
            File.WriteAllBytes(temporary, ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
#else
            if (!OperatingSystem.IsLinux()) return Results.BadRequest(new { message = "Nicht unterstütztes System." });
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                stream.Write(clear);
                stream.Flush(flushToDisk: true);
            }
#endif
            File.Move(temporary, configurationPath, overwrite: true);
            configuration = validated;
            return Results.Ok(Snapshot());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return Results.Problem("Die Relay-Konfiguration konnte nicht gespeichert werden.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal sealed record LocalConfiguration(string? Url, string? AdminKey);

    public async Task<IResult> CreateAsync(CancellationToken cancellation)
    {
        var current = EffectiveConfiguration;
        if (current?.Url is not { } BaseUrl)
            return Results.Problem("Der Online-Dienst wurde für diese OpenDrop-Installation noch nicht eingerichtet.", statusCode: 503);

        try
        {
            var automatic = current.AdminKey is null;
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + (automatic ? "/sessions/public" : "/sessions"));
            if (!automatic) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.AdminKey);
            using var response = await Client.SendAsync(request, cancellation);
            if (automatic && response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                return Results.Problem("Das Kontingent für Online-Einladungen ist momentan ausgeschöpft. Bitte versuche es später erneut.", statusCode: 429);
            if (automatic && response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                return Results.Problem("Der automatische Online-Dienst ist momentan nicht verfügbar.", statusCode: 503);
            if (!response.IsSuccessStatusCode)
                return Results.Problem("Der Online-Dienst konnte keine Einladung erstellen.", statusCode: 502);

            var session = await response.Content.ReadFromJsonAsync<RelaySession>(cancellationToken: cancellation);
            if (session is null || !Id().IsMatch(session.Id ?? "") || !Token().IsMatch(session.Desktop ?? "") ||
                !Token().IsMatch(session.Phone ?? "") ||
                session.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
                session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(31).ToUnixTimeMilliseconds())
                return Results.Problem("Der Online-Dienst hat eine ungültige Einladung geliefert.", statusCode: 502);

            var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var url = $"{PhonePage}#relay={Uri.EscapeDataString(BaseUrl)}&id={session.Id}" +
                $"&token={session.Phone}&secret={secret}&expiresAt={session.ExpiresAt}";
            var qr = PngByteQRCodeHelper.GetQRCode(url, QRCodeGenerator.ECCLevel.M, 6);
            return Results.Ok(new { relay = BaseUrl, id = session.Id, token = session.Desktop, secret,
                expiresAt = session.ExpiresAt, invitation = url, qr = Convert.ToBase64String(qr) });
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return Results.Problem("Der Online-Dienst ist momentan nicht erreichbar.", statusCode: 502);
        }
    }

    private sealed record RelaySession(string? Id, string? Desktop, string? Phone, long ExpiresAt);

    [GeneratedRegex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Id();
}

