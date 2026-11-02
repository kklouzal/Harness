using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

internal sealed record ValidatedDeviceCsr(byte[] CsrDer, byte[] CsrSha256, byte[] PublicKeySpki, byte[] SpkiSha256)
{
    internal string KeyId => CompanionCertificates.KeyId(SpkiSha256);
}

internal enum DeviceCsrRefusal { Malformed, BadSignature, WrongSubject, WrongSan, ExtraExtension, ExtraAttribute, WrongKey, WrongAlgorithm }

internal sealed class DeviceCsrException(DeviceCsrRefusal refusal, string message) : Exception(message)
{
    internal DeviceCsrRefusal Refusal { get; } = refusal;
}

// Parsing and validation of device certificate requests and forwarded leaves. cert-manager copies a
// CSR's subject, SANs and extensions into its template, so the CSR is the identity request: anything
// but the exact profile of section 5.2 is refused before a CertificateRequest exists.
internal static class CompanionCertificates
{
    internal const int MaxCsrBytes = 4096;
    internal const int MaxForwardedCertificateChars = 16 * 1024;
    private const string EcPublicKeyOid = "1.2.840.10045.2.1";
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const string EcdsaSha256Oid = "1.2.840.10045.4.3.2";
    private const string ExtensionRequestOid = "1.2.840.113549.1.9.14";
    private const string SubjectAltNameOid = "2.5.29.17";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private static readonly Asn1Tag UriNameTag = new(TagClass.ContextSpecific, 6);

    internal static string DeviceSubject(Guid deviceId) => $"harness-device-{deviceId:D}";
    internal static string DeviceUri(Guid deviceId) => $"urn:uuid:{deviceId:D}";
    // Lowercase hexadecimal SHA-256 of the SPKI DER (src/Harness.Companion/docs/http-contract.md).
    internal static string KeyId(ReadOnlySpan<byte> spkiSha256) => Convert.ToHexStringLower(spkiSha256);
    internal static string Base64Url(ReadOnlySpan<byte> value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static string Hex(ReadOnlySpan<byte> value) => Convert.ToHexStringLower(value);

    // Lowercase big-endian hexadecimal without leading zero bytes: the one spelling used on the wire.
    internal static string Serial(X509Certificate2 certificate)
    {
        var bytes = certificate.SerialNumberBytes.Span;
        var start = 0;
        while (start < bytes.Length - 1 && bytes[start] == 0) start++;
        return Convert.ToHexStringLower(bytes[start..]);
    }

    internal static ValidatedDeviceCsr ValidateDeviceCsr(ReadOnlyMemory<byte> der, Guid deviceId)
    {
        if (der.Length is < 64 or > MaxCsrBytes)
            throw new DeviceCsrException(DeviceCsrRefusal.Malformed, "The certificate request has an invalid size.");

        // CertificateRequestInfo fields the framework loader does not expose as raw data. Exactly
        // one SEQUENCE, no trailing bytes, signed with ECDSA and SHA-256.
        try
        {
            var outer = new AsnReader(der, AsnEncodingRules.DER);
            var request = outer.ReadSequence();
            outer.ThrowIfNotEmpty();
            request.ReadEncodedValue();
            var algorithm = request.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != EcdsaSha256Oid)
                throw new DeviceCsrException(DeviceCsrRefusal.WrongAlgorithm, "The certificate request must be signed with ECDSA and SHA-256.");
            algorithm.ThrowIfNotEmpty();
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            throw new DeviceCsrException(DeviceCsrRefusal.Malformed, "The certificate request is not valid DER.");
        }

        CertificateRequest parsed;
        try
        {
            parsed = CertificateRequest.LoadSigningRequest(
                der.Span,
                HashAlgorithmName.SHA256,
                out var consumed,
                CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            if (consumed != der.Length)
                throw new DeviceCsrException(DeviceCsrRefusal.Malformed, "The certificate request has trailing data.");
        }
        catch (CryptographicException)
        {
            // The loader verifies the signature; it reports a bad one and bad encoding alike.
            throw new DeviceCsrException(DeviceCsrRefusal.BadSignature, "The certificate request signature or encoding is invalid.");
        }

        var key = parsed.PublicKey;
        if (key.Oid.Value != EcPublicKeyOid || key.EncodedParameters?.RawData is not { } parameters
            || new AsnReader(parameters, AsnEncodingRules.DER).ReadObjectIdentifier() != P256Oid)
            throw new DeviceCsrException(DeviceCsrRefusal.WrongKey, "The device key must be ECDSA P-256.");

        var rdns = parsed.SubjectName.EnumerateRelativeDistinguishedNames().ToArray();
        if (rdns.Length != 1 || rdns[0].HasMultipleElements
            || rdns[0].GetSingleElementType().Value != "2.5.4.3"
            || rdns[0].GetSingleElementValue() != DeviceSubject(deviceId))
            throw new DeviceCsrException(DeviceCsrRefusal.WrongSubject, "The certificate request subject must be exactly the device's name.");

        // UnsafeLoadCertificateExtensions moves extensionRequest into CertificateExtensions; any
        // other attribute remains visible here.
        if (parsed.OtherRequestAttributes.Count != 0)
            throw new DeviceCsrException(DeviceCsrRefusal.ExtraAttribute, "The certificate request carries an unexpected attribute.");
        if (parsed.CertificateExtensions.Count != 1 || parsed.CertificateExtensions[0].Oid?.Value != SubjectAltNameOid)
            throw new DeviceCsrException(
                parsed.CertificateExtensions.Count == 0 ? DeviceCsrRefusal.WrongSan : DeviceCsrRefusal.ExtraExtension,
                "The certificate request must carry exactly one extension: the device's subject alternative name.");
        if (!TryReadSingleUriSan(parsed.CertificateExtensions[0].RawData, out var uri) || uri != DeviceUri(deviceId))
            throw new DeviceCsrException(DeviceCsrRefusal.WrongSan, "The certificate request must name exactly the device's URI and nothing else.");

        var spki = key.ExportSubjectPublicKeyInfo();
        return new ValidatedDeviceCsr(der.ToArray(), SHA256.HashData(der.Span), spki, SHA256.HashData(spki));
    }

    // Exactly one GeneralName, and it is a uniformResourceIdentifier. Everything else is refused,
    // so an additional DNS, IP or second URI name can never reach cert-manager or be trusted.
    internal static bool TryReadSingleUriSan(byte[] rawExtension, out string uri)
    {
        uri = string.Empty;
        try
        {
            var outer = new AsnReader(rawExtension, AsnEncodingRules.DER);
            var names = outer.ReadSequence();
            outer.ThrowIfNotEmpty();
            uri = names.ReadCharacterString(UniversalTagNumber.IA5String, UriNameTag);
            return !names.HasData;
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static string ToPem(string label, ReadOnlySpan<byte> der) => new(PemEncoding.Write(label, der));

    // Rejects anything but exactly one certificate, which is what NGINX forwards for a verified peer.
    internal static X509Certificate2? ParseForwardedLeaf(string? escapedPem)
    {
        if (string.IsNullOrEmpty(escapedPem) || escapedPem.Length > MaxForwardedCertificateChars) return null;
        try
        {
            var pem = Uri.UnescapeDataString(escapedPem);
            var first = pem.IndexOf("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal);
            if (first < 0 || pem.IndexOf("-----BEGIN ", first + 1, StringComparison.Ordinal) >= 0
                || pem.Contains("PRIVATE KEY", StringComparison.Ordinal)) return null;
            return X509Certificate2.CreateFromPem(pem);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException or UriFormatException)
        {
            return null;
        }
    }

    // Verifies the certificate's signature against a public key rather than a certificate's bytes,
    // because harness-device-ca keeps its key across renewals (section 5.1).
    internal static bool IsSignedBy(X509Certificate2 certificate, ECDsa issuerKey)
    {
        try
        {
            var outer = new AsnReader(certificate.RawDataMemory, AsnEncodingRules.DER);
            var sequence = outer.ReadSequence();
            outer.ThrowIfNotEmpty();
            var tbs = sequence.ReadEncodedValue();
            var algorithm = sequence.ReadSequence();
            if (algorithm.ReadObjectIdentifier() != EcdsaSha256Oid) return false;
            var signature = sequence.ReadBitString(out var unused);
            if (unused != 0) return false;
            sequence.ThrowIfNotEmpty();
            return issuerKey.VerifyData(tbs.Span, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception exception) when (exception is AsnContentException or CryptographicException)
        {
            return false;
        }
    }

    internal static bool HasClientAuth(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions)
            if (extension is X509EnhancedKeyUsageExtension usage)
                foreach (var oid in usage.EnhancedKeyUsages)
                    if (oid.Value == ClientAuthOid) return true;
        return false;
    }

    internal static bool IsCertificateAuthority(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions)
            if (extension is X509BasicConstraintsExtension { CertificateAuthority: true }) return true;
        return false;
    }

    // The single identity URI of a device leaf, or null when it has none, several, or other names.
    internal static Guid? DeviceIdFromLeaf(X509Certificate2 certificate)
    {
        X509Extension? san = null;
        foreach (var extension in certificate.Extensions)
            if (extension.Oid?.Value == SubjectAltNameOid)
            {
                if (san is not null) return null;
                san = extension;
            }
        if (san is null || !TryReadSingleUriSan(san.RawData, out var uri)) return null;
        const string prefix = "urn:uuid:";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal) || uri.Length != prefix.Length + 36
            || !Guid.TryParseExact(uri.AsSpan(prefix.Length), "D", out var id)
            || uri != DeviceUri(id)) return null;
        return id;
    }

    internal static byte[] SpkiSha256(X509Certificate2 certificate) =>
        SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());

    internal static string? AuthorityKeyId(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions)
            if (extension is X509AuthorityKeyIdentifierExtension { KeyIdentifier: { } identifier })
                return Convert.ToHexStringLower(identifier.Span);
        return null;
    }

    // Splits a PEM bundle into certificates, parsed and in order. Bounded by the caller's text size.
    internal static IReadOnlyList<X509Certificate2> ParseChain(string pem)
    {
        var collection = new X509Certificate2Collection();
        collection.ImportFromPem(pem);
        return collection.ToArray();
    }

}
