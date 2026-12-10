using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using QRCoder;

internal sealed partial class OnlineTransfer
{
    private const string PhonePage = "https://freddy-hubgit.github.io/OpenDrop/";
    private readonly string? adminKey;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 4096
    };

    public OnlineTransfer(IConfiguration settings)
    {
        var url = settings["RelayUrl"];
        var key = settings["RelayAdminKey"];
#if OPENDROP_DESKTOP
        if (url is null && key is null)
        {
            var config = ReadLocalConfiguration();
            url = config?.Url;
            key = config?.AdminKey;
        }
#endif
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.AbsolutePath is "/" or "/functions/v1/opendrop-relay" && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            uri.UserInfo.Length == 0 && key is not null && Token().IsMatch(key))
        {
            Origin = uri.GetLeftPart(UriPartial.Authority);
            BaseUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            adminKey = key;
        }
    }

    public string? Origin { get; }
    private string? BaseUrl { get; }

#if OPENDROP_DESKTOP
    private static LocalConfiguration? ReadLocalConfiguration()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenDropWindows", "online-relay.dpapi");
        try
        {
            var clear = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<LocalConfiguration>(clear, JsonSerializerOptions.Web); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    private sealed record LocalConfiguration(string Url, string AdminKey);
#endif

    public async Task<IResult> CreateAsync(CancellationToken cancellation)
    {
        if (BaseUrl is null)
            return Results.Problem("Der Online-Dienst wurde für diese OpenDrop-Installation noch nicht eingerichtet.", statusCode: 503);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/sessions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminKey);
            using var response = await Client.SendAsync(request, cancellation);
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
                expiresAt = session.ExpiresAt, qr = Convert.ToBase64String(qr) });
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
