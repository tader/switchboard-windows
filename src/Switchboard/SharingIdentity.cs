using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Switchboard;

internal sealed class SharingIdentity : IDisposable {
    private readonly X509Certificate2 certificate;
    private SharingIdentity(X509Certificate2 certificate) => this.certificate = certificate;
    internal string Certificate => certificate.ExportCertificatePem();
    internal string Key { get { using var key = certificate.GetECDsaPrivateKey()!; return key.ExportPkcs8PrivateKeyPem(); } }
    internal string Fingerprint => Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

    internal static SharingIdentity Load(string directory, bool endpointExists) {
        var path = Path.Combine(directory, "origin-id");
        if (File.Exists(path)) {
            var id = File.ReadAllText(path);
            if (!Guid.TryParseExact(id, "N", out _) || Vault(id).Read() is not { } saved)
                throw new StableEndpointRecoveryException();
            try {
                var bytes = Convert.FromBase64String(saved);
                try { return new(X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            } catch (Exception error) when (error is CryptographicException or FormatException) {
                throw new StableEndpointRecoveryException();
            }
        }
        if (endpointExists) throw new StableEndpointRecoveryException();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + SharingProof.OriginServerName, key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(SharingProof.OriginServerName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var newId = Guid.NewGuid().ToString("N");
        var vault = Vault(newId);
        try {
            var bytes = cert.Export(X509ContentType.Pkcs12);
            try { vault.SaveCredential(Convert.ToBase64String(bytes)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            try { Settings.Atomic(path, newId); }
            catch { vault.Remove(); throw; }
            return new(cert);
        } catch { cert.Dispose(); throw; }
    }

    private static GithubTokenStore Vault(string id) => new("Switchboard/CloudflareOrigin/" + id);

    public void Dispose() => certificate.Dispose();
}
