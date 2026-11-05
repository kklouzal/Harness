using System.Security.Cryptography.X509Certificates;

internal sealed record AuthenticatedDevice(
    CompanionDevice Device, string Serial, DateTimeOffset NotAfter, int IssuerGeneration, bool WorkFenced)
{
    /// <summary>The account the registration names. Everything this connection does happens under it.</summary>
    internal Guid Owner => Device.OwnerUserId;
}

// The application half of device authentication (section 8.4), on every connect and update
// request. NGINX has verified the chain against the accepted roots; this decides whether that
// leaf is still a registered identity. A valid CA signature is not permission: revocation and the
// issuance record are what enforce removal. Identity headers are read here and nowhere else, and
// only ever for the companion route family, whose proxy overwrites them on every request. No browser
// session is involved: the leaf names one device, and the registration names its owner.
internal sealed class CompanionClientAuthenticator(CompanionDeviceStore devices, CompanionTrustView trust, TimeProvider time)
{
    internal const string VerifyHeader = "X-Harness-Client-Verify";
    internal const string CertificateHeader = "X-Harness-Client-Cert";

    internal async Task<AuthenticatedDevice> AuthenticateAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!ApiProxyKeyGate.IsCompanionRoute(request.Path))
            throw new InvalidOperationException("Device identity headers are read only for the companion route family.");
        var verify = request.Headers[VerifyHeader];
        var forwarded = request.Headers[CertificateHeader];
        if (verify.Count != 1 || verify[0] != "SUCCESS" || forwarded.Count != 1)
            throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "A verified device certificate is required.");
        using var leaf = CompanionCertificates.ParseForwardedLeaf(forwarded[0])
            ?? throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "The forwarded device certificate could not be read.");

        int? generation = null;
        foreach (var accepted in trust.AcceptedKeys)
            if (CompanionCertificates.IsSignedBy(leaf, accepted.Key))
            {
                generation = accepted.Generation;
                break;
            }
        // Refuses a foreign CA and a leaf issued directly by a root: neither key is a device CA's.
        if (generation is null)
            throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "This certificate was not issued by an accepted device CA.");
        var now = time.GetUtcNow();
        if (now < new DateTimeOffset(leaf.NotBefore.ToUniversalTime()) || now >= new DateTimeOffset(leaf.NotAfter.ToUniversalTime()))
            throw Refuse(401, CompanionProtocol.Errors.CertificateExpired, "This device certificate is outside its validity period.");
        if (!CompanionCertificates.HasClientAuth(leaf) || CompanionCertificates.IsCertificateAuthority(leaf))
            throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "This certificate is not a device client certificate.");
        var deviceId = CompanionCertificates.DeviceIdFromLeaf(leaf)
            ?? throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "This certificate does not name exactly one device.");

        var target = await devices.FindDeviceForProofAsync(deviceId, cancellationToken)
            ?? throw Refuse(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");
        var device = target.Device;
        if (device.State == "revoked" || target.AccountGone)
            throw Refuse(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
        if (device.State != "active" || device.SpkiSha256 is null)
            throw Refuse(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");
        if (!CompanionCertificates.SpkiSha256(leaf).AsSpan().SequenceEqual(device.SpkiSha256))
            throw Refuse(400, CompanionProtocol.Errors.CertificateInvalid, "This certificate does not carry the registered device key.");
        // Catches a device newer than a restored database (section 4.3).
        var serial = CompanionCertificates.Serial(leaf);
        if (!await devices.IsIssuedSerialAsync(device.OwnerUserId, deviceId, serial, cancellationToken))
            throw Refuse(404, CompanionProtocol.Errors.RegistrationRequired, "This certificate is not in the issuance records. Re-enroll this device.");
        return new AuthenticatedDevice(device, serial, new DateTimeOffset(leaf.NotAfter.ToUniversalTime()), generation.Value, target.WorkFenced);
    }

    private static CompanionRefusal Refuse(int status, string code, string message) => new(status, code, message);
}
