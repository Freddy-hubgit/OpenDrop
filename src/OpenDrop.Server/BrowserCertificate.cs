using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class BrowserCertificate(string dataDirectory)
{
    public string Folder { get; } = Path.Combine(dataDirectory, "Browser-HTTPS");
    private string RootPath => Path.Combine(Folder, "OpenDrop-Stammzertifikat.cer");
    private string KeyName => "OpenDrop Browser CA " + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Folder).ToUpperInvariant())));
    private string EnabledPath => Path.Combine(Folder, "enabled");
    public bool Enabled => File.Exists(EnabledPath);

    public void Enable()
    {
        Directory.CreateDirectory(Folder);
        using var key = CngKey.Exists(KeyName) ? CngKey.Open(KeyName) : CreateRootKey();
        using var rsa = new RSACng(key);
        if (!File.Exists(RootPath))
        {
            var request = Request("CN=OpenDrop Lokale Zertifizierungsstelle", rsa);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using var root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllBytes(RootPath, root.Export(X509ContentType.Cert));
        }

        using var publicRoot = X509CertificateLoader.LoadCertificateFromFile(RootPath);
        using var verifiedRoot = publicRoot.CopyWithPrivateKey(rsa);
        WriteAppleProfile(publicRoot);
        File.WriteAllText(EnabledPath, "");
    }

    public void Disable() => File.Delete(EnabledPath);

    public X509Certificate2 CreateServerCertificate(IPAddress address)
    {
        using var root = X509CertificateLoader.LoadCertificateFromFile(RootPath);
        using var key = CngKey.Open(KeyName);
        using var signer = new RSACng(key);
        using var issuer = root.CopyWithPrivateKey(signer);
        using var serverKey = RSA.Create(2048);
        var request = Request($"CN={address}", serverKey);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        var expires = new DateTimeOffset(root.NotAfter.ToUniversalTime());
        using var signed = request.Create(issuer, now.AddMinutes(-2),
            expires < now.AddDays(30) ? expires : now.AddDays(30), RandomNumberGenerator.GetBytes(16));
        using var certificate = signed.CopyWithPrivateKey(serverKey);
        // Schannel needs a usable Windows key handle for the server certificate.
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private CngKey CreateRootKey()
    {
        var parameters = new CngKeyCreationParameters
        {
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None));
        return CngKey.Create(CngAlgorithm.Rsa, KeyName, parameters);
    }

    private static CertificateRequest Request(string subject, RSA key) =>
        new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private void WriteAppleProfile(X509Certificate2 root)
    {
        var id = "org.opendrop.local." + root.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
        static XElement Entry(string key, string value) =>
            new("entry", new XElement("key", key), new XElement("string", value));
        static IEnumerable<XElement> Fields(params XElement[] entries) => entries.SelectMany(entry => entry.Elements());

        var payload = new XElement("dict", Fields(Entry("PayloadType", "com.apple.security.root"),
            Entry("PayloadIdentifier", id + ".root"), Entry("PayloadUUID", Guid.NewGuid().ToString()),
            Entry("PayloadDisplayName", "OpenDrop-Stammzertifikat")),
            new XElement("key", "PayloadVersion"), new XElement("integer", 1),
            new XElement("key", "PayloadContent"), new XElement("data", Convert.ToBase64String(root.RawData)));
        var profile = new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"),
                new XElement("dict", Fields(Entry("PayloadType", "Configuration"), Entry("PayloadIdentifier", id),
                    Entry("PayloadUUID", Guid.NewGuid().ToString()), Entry("PayloadDisplayName", "OpenDrop – Lokales HTTPS")),
                    new XElement("key", "PayloadVersion"), new XElement("integer", 1),
                    new XElement("key", "PayloadContent"), new XElement("array", payload))));
        profile.Save(Path.Combine(Folder, "OpenDrop-iPhone.mobileconfig"));
    }
}
