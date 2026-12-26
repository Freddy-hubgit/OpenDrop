using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class LinuxBrowserCertificate(string dataDirectory)
{
    public string Folder { get; } = Path.Combine(dataDirectory, "Browser-HTTPS");
    private string RootPath => Path.Combine(Folder, "OpenDrop-Stammzertifikat.cer");
    private string PrivateFolder => Path.Combine(dataDirectory, "Browser-HTTPS-private");
    private string KeyPath => Path.Combine(PrivateFolder, "root-key.pem");
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private string EnabledPath => Path.Combine(Folder, "enabled");
    public bool Enabled => File.Exists(EnabledPath);

    public void Enable()
    {
        Directory.CreateDirectory(Folder, PrivateDirectoryMode);
        Directory.CreateDirectory(PrivateFolder, PrivateDirectoryMode);
        File.SetUnixFileMode(PrivateFolder, PrivateDirectoryMode);
        using var rsa = OpenSigner(create: true);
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
        using var signer = OpenSigner(create: false);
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
        // Return a certificate with an independent, ephemeral server key.
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private RSA OpenSigner(bool create)
    {
        var rsa = RSA.Create(3072);
        try
        {
            if (File.Exists(KeyPath))
            {
                if ((File.GetUnixFileMode(KeyPath) & ~PrivateFileMode) != 0)
                    throw new UnauthorizedAccessException("Der private Zertifikatsschlüssel hat unsichere Dateirechte.");
                rsa.ImportFromPem(File.ReadAllText(KeyPath));
            }
            else
            {
                if (!create || File.Exists(RootPath))
                    throw new CryptographicException("Der private Zertifikatsschlüssel fehlt.");
                using var file = new FileStream(KeyPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = PrivateFileMode
                });
                using var writer = new StreamWriter(file, new UTF8Encoding(false));
                writer.Write(rsa.ExportPkcs8PrivateKeyPem());
            }
            return rsa;
        }
        catch { rsa.Dispose(); throw; }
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
