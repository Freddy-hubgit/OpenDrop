using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

internal static class AirDropCertificate
{
    internal sealed record Candidate(string Pin, bool MatchesLocalCertificate);
    private static readonly Regex Mac = new(@"\A[0-9a-f]{2}(?::[0-9a-f]{2}){5}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Fingerprint(string pem)
    {
        if (pem.Length > 65536) throw new InvalidOperationException("Zertifikat ist zu groß.");
        using var certificate = X509Certificate2.CreateFromPem(pem);
        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is null || rsa.KeySize != 1024)
            throw new InvalidOperationException("Kein älteres RSA-1024-Zertifikat erkannt. Normalen AirDrop-Versand versuchen.");
        return certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
    }

    private static string LocalPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "iphone5-cert.pem");

    internal static Candidate ReadLocal()
    {
        var path = LocalPath;
        if (!File.Exists(path)) throw new InvalidOperationException("Kein zuvor gespeichertes iPhone-Zertifikat gefunden.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 65536) throw new InvalidOperationException("Zertifikatsdatei ist zu groß.");
        using var reader = new StreamReader(input);
        return new(Fingerprint(reader.ReadToEnd()), true);
    }

    internal static async Task<Candidate> ProbeAsync(string mac, CancellationToken token)
    {
        if (!Mac.IsMatch(mac)) throw new InvalidOperationException("Ungültige AWDL-Adresse.");
        var b = Convert.FromHexString(mac.Replace(":", ""));
        b[0] ^= 2; // IPv6 modified EUI-64, as used by Owly.
        var address = $"[fe80::{b[0]:x2}{b[1]:x2}:{b[2]:x2}ff:fe{b[3]:x2}:{b[4]:x2}{b[5]:x2}%awdl0]:8770";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(18));
        using var process = OwlyProcess.Start("openssl", ["s_client", "-connect", address, "-tls1_2",
            "-servername", "airdrop.local", "-showcerts", "-no_ign_eof"]);
        process.StandardInput.Close();
        var output = new StringBuilder();
        var exit = await OwlyProcess.ObserveAsync(process, line =>
        {
            if (output.Length < 65536) output.AppendLine(line);
        }, _ => { }, limit.Token);
        token.ThrowIfCancellationRequested();
        if (limit.IsCancellationRequested)
            throw new TimeoutException("Das Gerät antwortet nicht. Entsperre es und öffne AirDrop erneut.");
        if (exit != 0) throw new InvalidOperationException("TLS-Verbindung fehlgeschlagen. Öffne AirDrop am Gerät erneut.");
        // The first PEM block is the presented leaf. Inspection is not authentication.
        var pin = Fingerprint(output.ToString());
        bool matches = false;
        try { matches = ReadLocal().Pin == pin; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or ArgumentException) { }
        return new(pin, matches);
    }
}
