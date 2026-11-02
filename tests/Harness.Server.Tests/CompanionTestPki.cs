using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Harness.Server.Tests;

// Real certificates for tests: a root, a device CA, and leaves signed from device CSRs the way
// cert-manager copies them.
internal sealed class CompanionTestPki : IDisposable
{
    internal readonly ECDsa RootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal readonly ECDsa DeviceCaKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal readonly X509Certificate2 Root;
    internal readonly X509Certificate2 DeviceCa;

    internal CompanionTestPki(string rootName = "CN=Test Harness Root", string deviceCaName = "CN=Test Device CA")
    {
        var now = DateTimeOffset.UtcNow;
        var root = new CertificateRequest(rootName, RootKey, HashAlgorithmName.SHA256);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(root.PublicKey, false));
        Root = root.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        var deviceCa = new CertificateRequest(deviceCaName, DeviceCaKey, HashAlgorithmName.SHA256);
        deviceCa.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        deviceCa.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(deviceCa.PublicKey, false));
        DeviceCa = deviceCa.Create(Root, now.AddDays(-1), now.AddYears(1), [1, 2, 3, 4]);
    }

    internal string RootPem => Root.ExportCertificatePem() + "\n";
    internal string DeviceCaPem => DeviceCa.ExportCertificatePem() + "\n";

    internal TrustBundleDocument Bundle(Guid instanceId) => new(
        TrustBundleDocument.CurrentSchema, instanceId, 1, "stable", null, null, null, null, null,
        [new TrustBundleGeneration(1, RootPem, DeviceCaPem, null, null)]);

    internal static byte[] DeviceCsr(ECDsa key, Guid deviceId) =>
        Csr(key, $"CN=harness-device-{deviceId:D}", request => request.CertificateExtensions.Add(UriSan($"urn:uuid:{deviceId:D}")));

    internal static byte[] Csr(ECDsa key, string subject, Action<CertificateRequest>? configure = null)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        configure?.Invoke(request);
        return request.CreateSigningRequest();
    }

    internal static X509Extension UriSan(params string[] uris)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
            foreach (var uri in uris)
                writer.WriteCharacterString(UniversalTagNumber.IA5String, uri, new Asn1Tag(TagClass.ContextSpecific, 6));
        return new X509Extension("2.5.29.17", writer.Encode(), false);
    }

    // Signs the way cert-manager does: subject, SANs and key from the CSR; usages from the request.
    internal string SignChain(byte[] csrDer, TimeSpan? lifetime = null, DateTimeOffset? notBefore = null, X509Certificate2? issuer = null, ECDsa? issuerKey = null)
    {
        var loaded = CertificateRequest.LoadSigningRequest(csrDer, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        var key = loaded.PublicKey;
        var request = new CertificateRequest(loaded.SubjectName, key, HashAlgorithmName.SHA256);
        foreach (var extension in loaded.CertificateExtensions) request.CertificateExtensions.Add(extension);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false));
        issuer ??= DeviceCa;
        issuerKey ??= DeviceCaKey;
        var start = notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        using var leaf = request.Create(
            issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(issuerKey), start, start + (lifetime ?? TimeSpan.FromDays(90)),
            RandomNumberGenerator.GetBytes(16));
        return leaf.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem() + "\n";
    }

    public void Dispose()
    {
        Root.Dispose();
        DeviceCa.Dispose();
        RootKey.Dispose();
        DeviceCaKey.Dispose();
    }
}
