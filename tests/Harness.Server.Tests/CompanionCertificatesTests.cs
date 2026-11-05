using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CompanionCertificatesTests
{
    private static readonly Guid Device = Guid.Parse("2f1cf9b8-1d15-4ef1-b5bb-4d1f6e1a3a1c");

    [Fact]
    public void TheExactProfileIsAccepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = CompanionTestPki.DeviceCsr(key, Device);
        var validated = CompanionCertificates.ValidateDeviceCsr(der, Device);
        Assert.Equal(SHA256.HashData(der), validated.CsrSha256);
        Assert.Equal(key.ExportSubjectPublicKeyInfo(), validated.PublicKeySpki);
        Assert.Equal(SHA256.HashData(key.ExportSubjectPublicKeyInfo()), validated.SpkiSha256);
        Assert.Equal(64, validated.KeyId.Length);
    }

    // Interoperability: a request exactly as the companion builds it, with rcgen 0.14 (crates/app/src/csr.rs).
    [Fact]
    public void ARequestBuiltByTheCompanionsLibraryIsAccepted()
    {
        const string Pem = """
            -----BEGIN CERTIFICATE REQUEST-----
            MIIBRTCB6wIBADA+MTwwOgYDVQQDDDNoYXJuZXNzLWRldmljZS0yZjFjZjliOC0x
            ZDE1LTRlZjEtYjViYi00ZDFmNmUxYTNhMWMwWTATBgcqhkjOPQIBBggqhkjOPQMB
            BwNCAARPJvTcHqXuHFYaazwGJ7ymaZHRLVVHBjwPsSziRTXn47e1jFJ55xu/Q7e0
            LV9+sykJVb+hHiOFZLZ0ZyUwwmdjoEswSQYJKoZIhvcNAQkOMTwwOjA4BgNVHREE
            MTAvhi11cm46dXVpZDoyZjFjZjliOC0xZDE1LTRlZjEtYjViYi00ZDFmNmUxYTNh
            MWMwCgYIKoZIzj0EAwIDSQAwRgIhAMxsaoa0Vw3a9I6d7utp/IDiy5SyF7C1Ghj7
            KGrEP7vTAiEAjHBZAsKNl8afpD7jqovzk1ZWKtQHNx06dH7zKwotnaQ=
            -----END CERTIFICATE REQUEST-----
            """;
        var fields = PemEncoding.Find(Pem);
        var der = Convert.FromBase64String(Pem[fields.Base64Data]);
        Assert.Equal(SHA256.HashData(der), CompanionCertificates.ValidateDeviceCsr(der, Device).CsrSha256);
        Assert.Equal(DeviceCsrRefusal.WrongSubject, Assert.Throws<DeviceCsrException>(() => CompanionCertificates.ValidateDeviceCsr(der, Guid.NewGuid())).Refusal);
    }

    // A18: everything else is refused before a CertificateRequest can exist.
    [Fact]
    public void AnExtraSanIsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var two = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request =>
            request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}", "urn:uuid:" + Guid.NewGuid())));
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(two));
        var dns = new SubjectAlternativeNameBuilder();
        dns.AddUri(new Uri($"urn:uuid:{Device:D}"));
        dns.AddDnsName("harness.example.test");
        var withDns = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request => request.CertificateExtensions.Add(dns.Build()));
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(withDns));
        var dnsOnly = new SubjectAlternativeNameBuilder();
        dnsOnly.AddDnsName("harness.example.test");
        var onlyDns = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request => request.CertificateExtensions.Add(dnsOnly.Build()));
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(onlyDns));
    }

    [Fact]
    public void AnotherDevicesUriOrNoUriIsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var other = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request =>
            request.CertificateExtensions.Add(CompanionTestPki.UriSan("urn:uuid:" + Guid.NewGuid())));
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(other));
        var none = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}");
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(none));
        var upper = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request =>
            request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device.ToString("D").ToUpperInvariant()}")));
        Assert.Equal(DeviceCsrRefusal.WrongSan, Refusal(upper));
    }

    [Fact]
    public void AnExtraExtensionIsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var extension in new X509Extension[]
        {
            new X509BasicConstraintsExtension(true, false, 0, true),
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true),
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)
        })
        {
            var der = CompanionTestPki.Csr(key, $"CN=harness-device-{Device:D}", request =>
            {
                request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}"));
                request.CertificateExtensions.Add(extension);
            });
            Assert.Equal(DeviceCsrRefusal.ExtraExtension, Refusal(der));
        }
    }

    [Theory]
    [InlineData("CN=harness-device-00000000-0000-4000-8000-000000000000")]
    [InlineData("CN=harness.example.test")]
    [InlineData("CN=harness-device-2f1cf9b8-1d15-4ef1-b5bb-4d1f6e1a3a1c, O=Attacker")]
    [InlineData("O=harness-device-2f1cf9b8-1d15-4ef1-b5bb-4d1f6e1a3a1c")]
    public void AWrongSubjectIsRefused(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = CompanionTestPki.Csr(key, subject, request => request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}")));
        Assert.Equal(DeviceCsrRefusal.WrongSubject, Refusal(der));
    }

    [Fact]
    public void WrongKeyTypesAreRefused()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var request = new CertificateRequest($"CN=harness-device-{Device:D}", p384, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}"));
        Assert.Equal(DeviceCsrRefusal.WrongKey, Refusal(request.CreateSigningRequest()));

        using var rsa = RSA.Create(2048);
        var rsaRequest = new CertificateRequest($"CN=harness-device-{Device:D}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rsaRequest.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}"));
        Assert.Equal(DeviceCsrRefusal.WrongAlgorithm, Refusal(rsaRequest.CreateSigningRequest()));

        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sha384 = new CertificateRequest($"CN=harness-device-{Device:D}", p256, HashAlgorithmName.SHA384);
        sha384.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}"));
        Assert.Equal(DeviceCsrRefusal.WrongAlgorithm, Refusal(sha384.CreateSigningRequest()));
    }

    [Fact]
    public void ABadSignatureTrailingDataAndGarbageAreRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = CompanionTestPki.DeviceCsr(key, Device);
        var tampered = (byte[])der.Clone();
        tampered[^1] ^= 0x01;
        Assert.Contains(Refusal(tampered), new[] { DeviceCsrRefusal.BadSignature, DeviceCsrRefusal.Malformed });
        Assert.Equal(DeviceCsrRefusal.Malformed, Refusal([.. der, 0x00]));
        Assert.Equal(DeviceCsrRefusal.Malformed, Refusal(new byte[100]));
        Assert.Equal(DeviceCsrRefusal.Malformed, Refusal(new byte[CompanionCertificates.MaxCsrBytes + 1]));
    }

    [Fact]
    public void AnExtraRequestAttributeIsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=harness-device-{Device:D}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}"));
        request.OtherRequestAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.7", new byte[] { 0x0C, 0x01, 0x78 }));
        Assert.Equal(DeviceCsrRefusal.ExtraAttribute, Refusal(request.CreateSigningRequest()));
    }

    private static DeviceCsrRefusal Refusal(byte[] der) =>
        Assert.Throws<DeviceCsrException>(() => CompanionCertificates.ValidateDeviceCsr(der, Device)).Refusal;

    [Fact]
    public void ForwardedLeafParsingAcceptsExactlyOneCertificate()
    {
        using var pki = new CompanionTestPki();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var chain = pki.SignChain(CompanionTestPki.DeviceCsr(key, Device));
        var leafPem = chain[..(chain.IndexOf("-----END CERTIFICATE-----", StringComparison.Ordinal) + 25)] + "\n";
        using var leaf = CompanionCertificates.ParseForwardedLeaf(Uri.EscapeDataString(leafPem));
        Assert.NotNull(leaf);
        Assert.Equal(Device, CompanionCertificates.DeviceIdFromLeaf(leaf));
        Assert.True(CompanionCertificates.HasClientAuth(leaf));
        Assert.False(CompanionCertificates.IsCertificateAuthority(leaf));
        Assert.True(CompanionCertificates.IsSignedBy(leaf, pki.DeviceCa.GetECDsaPublicKey()!));
        Assert.False(CompanionCertificates.IsSignedBy(leaf, pki.Root.GetECDsaPublicKey()!));

        Assert.Null(CompanionCertificates.ParseForwardedLeaf(null));
        Assert.Null(CompanionCertificates.ParseForwardedLeaf(""));
        Assert.Null(CompanionCertificates.ParseForwardedLeaf(Uri.EscapeDataString(chain)));
        Assert.Null(CompanionCertificates.ParseForwardedLeaf("not-a-certificate"));
        Assert.Null(CompanionCertificates.ParseForwardedLeaf(new string('a', CompanionCertificates.MaxForwardedCertificateChars + 1)));
    }

    [Fact]
    public void SerialsAreLowercaseHexWithoutLeadingZeroBytes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=serial", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.Create(new X500DistinguishedName("CN=serial"),
            X509SignatureGenerator.CreateForECDsa(key), now, now.AddDays(1), [0x00, 0xAB, 0x01]);
        Assert.Equal("ab01", CompanionCertificates.Serial(certificate));
    }

    [Fact]
    public void AnAmbiguousDeviceSanHasNoIdentity()
    {
        using var pki = new CompanionTestPki();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var twoUris = CompanionTestPki.Csr(key, "CN=x", request =>
            request.CertificateExtensions.Add(CompanionTestPki.UriSan($"urn:uuid:{Device:D}", $"urn:uuid:{Guid.NewGuid():D}")));
        using (var leaf = X509Certificate2.CreateFromPem(pki.SignChain(twoUris)))
            Assert.Null(CompanionCertificates.DeviceIdFromLeaf(leaf));
        var noPrefix = CompanionTestPki.Csr(key, "CN=x", request => request.CertificateExtensions.Add(CompanionTestPki.UriSan($"https://{Device:D}")));
        using (var leaf = X509Certificate2.CreateFromPem(pki.SignChain(noPrefix)))
            Assert.Null(CompanionCertificates.DeviceIdFromLeaf(leaf));
    }

    [Fact]
    public void TheSetupTrailerIsExactlyTheContractsLayout()
    {
        var json = "{\"schema\":1}"u8.ToArray();
        var trailer = CompanionDeviceManagement.BuildTrailer(json);
        Assert.Equal(json.Length + 8 + 32 + 16, trailer.Length);
        Assert.Equal(json, trailer[..json.Length]);
        Assert.Equal((ulong)json.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(trailer.AsSpan(json.Length, 8)));
        Assert.Equal(SHA256.HashData(json), trailer[(json.Length + 8)..(json.Length + 40)]);
        Assert.Equal("HARNESS-SETUP-v1"u8.ToArray(), trailer[^16..]);
    }

    [Fact]
    public void NodeLabelsOnlyDisambiguateActiveDuplicates()
    {
        CompanionDevice Device2(string? hostname, string state) => new(
            Guid.NewGuid(), Guid.NewGuid(), state, hostname, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, null, null, null,
            null, null, null, null, null, null, null, null, null, null, null, null, null, null, false, null);
        var a = Device2("dev-01", "active");
        var b = Device2("dev-01", "active");
        var c = Device2("laptop", "active");
        var revoked = Device2("laptop", "revoked");
        var labels = CompanionDeviceManagement.NodeLabels([a, b, c, revoked]);
        Assert.Equal($"dev-01-{a.Id.ToString("N")[..6]}", labels[a.Id]);
        Assert.Equal($"dev-01-{b.Id.ToString("N")[..6]}", labels[b.Id]);
        Assert.Equal("laptop", labels[c.Id]);
        Assert.Equal("laptop", labels[revoked.Id]);
    }
}
