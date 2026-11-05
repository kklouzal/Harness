using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

// A stable refusal: what src/Harness.Companion/docs/http-contract.md calls the error body.
internal sealed class CompanionRefusal(int status, string code, string message, bool retryable = false, int? retryAfterSeconds = null)
    : Exception(message)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal bool Retryable { get; } = retryable;
    internal int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

internal sealed record CompanionEnrollRequest(
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("enrollment_id")] Guid EnrollmentId,
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("enrollment_secret")] string EnrollmentSecret,
    [property: JsonPropertyName("csr_der")] string CsrDer,
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("arch")] string Arch,
    [property: JsonPropertyName("os_version")] string OsVersion,
    [property: JsonPropertyName("version")] string Version);

internal sealed record CompanionCertificateResponse(
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("certificate_chain_pem")] IReadOnlyList<string> CertificateChainPem,
    [property: JsonPropertyName("serial")] string Serial,
    [property: JsonPropertyName("not_before")] DateTimeOffset NotBefore,
    [property: JsonPropertyName("not_after")] DateTimeOffset NotAfter,
    [property: JsonPropertyName("trust_generation")] int TrustGeneration,
    [property: JsonPropertyName("device_ca_generation")] int DeviceCaGeneration,
    [property: JsonPropertyName("harness_url")] string? HarnessUrl,
    [property: JsonPropertyName("companion_url")] string CompanionUrl,
    [property: JsonPropertyName("control_url")] string ControlUrl);

internal sealed record CompanionChallengeRequest(
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("csr_sha256")] string CsrSha256);

internal sealed record CompanionChallengeResponse(
    [property: JsonPropertyName("challenge_id")] Guid ChallengeId,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("audience")] string Audience,
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("csr_sha256")] string CsrSha256,
    [property: JsonPropertyName("key_id")] string KeyId,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);

internal sealed record CompanionRenewalRequest(
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("csr_der")] string CsrDer,
    [property: JsonPropertyName("proof")] string Proof);

// Enrollment (section 7) and the one renewal protocol (section 9.2). The database decides identity,
// and its stored owner: no request names an account. cert-manager only signs what was validated; every
// retry converges on one issuance record.
internal sealed class CompanionEnrollmentService(
    CompanionDeviceStore devices,
    CompanionInstanceStore instances,
    CompanionTrustView trust,
    ICompanionCertificateSigner signer,
    TimeProvider time,
    ILogger<CompanionEnrollmentService> logger)
{
    internal const string RenewalPurpose = "renew-device-certificate";
    internal const string RenewalTokenType = "harness-device-renewal+jwt";
    internal const string RenewalPath = "/api/companion/certificate-renewals";
    internal static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(120);
    private const int MaxProofChars = 8 * 1024;
    private static readonly string[] ForbiddenHeaders = ["jwk", "jku", "x5c", "x5u", "x5t", "crit", "b64"];

    // How long one request waits for cert-manager before answering issuance_pending.
    internal TimeSpan IssuanceWait { get; init; } = TimeSpan.FromSeconds(8);
    internal TimeSpan IssuancePoll { get; init; } = TimeSpan.FromMilliseconds(250);

    internal static string RequestName(Guid operationId) => $"harness-device-{operationId:D}";

    internal async Task<CompanionCertificateResponse> EnrollAsync(CompanionEnrollRequest request, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (request.InstanceId != instance.InstanceId)
            throw new CompanionRefusal(400, CompanionProtocol.Errors.WrongInstance, "This setup belongs to a different Harness.");
        ValidateReport(request.Hostname, request.Platform, request.Arch, request.OsVersion, request.Version);
        var secret = DecodeBase64Url(request.EnrollmentSecret, 128) is { Length: 32 } decoded
            ? decoded
            : throw new CompanionRefusal(400, CompanionProtocol.Errors.SetupInvalid, "The enrollment secret is malformed.");
        var csrDer = DecodeBase64Url(request.CsrDer, CompanionCertificates.MaxCsrBytes * 2)
            ?? throw new CompanionRefusal(400, CompanionProtocol.Errors.SetupInvalid, "The certificate request is malformed.");
        ValidatedDeviceCsr csr;
        try { csr = CompanionCertificates.ValidateDeviceCsr(csrDer, request.DeviceId); }
        catch (DeviceCsrException exception)
        {
            throw new CompanionRefusal(400, CompanionProtocol.Errors.SetupInvalid, exception.Message);
        }
        var document = RequireTrust();
        var now = time.GetUtcNow();
        var (status, owner) = await devices.BindEnrollmentAsync(
            request.EnrollmentId, request.DeviceId, SHA256.HashData(secret), request.OperationId, csr,
            RequestName(request.OperationId), document.ActiveGeneration, now, cancellationToken);
        switch (status)
        {
            case EnrollmentBindStatus.NotFound:
                throw new CompanionRefusal(400, CompanionProtocol.Errors.SetupInvalid, "This setup does not name a known enrollment.");
            case EnrollmentBindStatus.BadSecret:
            case EnrollmentBindStatus.Conflict:
                throw new CompanionRefusal(409, CompanionProtocol.Errors.EnrollmentConflict, "This setup is bound to a different key or operation.");
            case EnrollmentBindStatus.Revoked:
                throw new CompanionRefusal(403, CompanionProtocol.Errors.EnrollmentRevoked, "This setup was revoked. Generate a new one in Harness.");
            case EnrollmentBindStatus.Expired:
                throw new CompanionRefusal(410, CompanionProtocol.Errors.SetupExpired, "This setup expired. Generate a new one in Harness.");
        }
        var issuance = await devices.GetIssuanceAsync(owner!.Value, request.OperationId, cancellationToken)
            ?? throw new InvalidOperationException("A bound enrollment has no issuance record.");
        return await CompleteAsync(
            issuance, new HostReport(request.Hostname, request.Platform, request.Arch, request.Version), instance, cancellationToken);
    }

    internal async Task<CompanionChallengeResponse> CreateChallengeAsync(CompanionChallengeRequest request, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (request.InstanceId != instance.InstanceId)
            throw new CompanionRefusal(400, CompanionProtocol.Errors.WrongInstance, "This device belongs to a different Harness.");
        if (!TryDecodeSha256(request.CsrSha256, out var csrSha256))
            throw new CompanionRefusal(400, CompanionProtocol.Errors.CertificateInvalid, "The certificate request digest is malformed.");
        var companionUrl = RequireCompanionUrl(instance);
        var now = time.GetUtcNow();
        var expiresAt = TruncateToSeconds(now + ChallengeLifetime);
        var nonce = RandomNumberGenerator.GetBytes(32);
        var (status, challenge) = await devices.CreateChallengeAsync(
            request.DeviceId, request.OperationId, csrSha256, nonce, companionUrl + RenewalPath, now, expiresAt, cancellationToken);
        switch (status)
        {
            case ChallengeConsumeStatus.Unknown:
                throw new CompanionRefusal(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");
            case ChallengeConsumeStatus.Revoked:
                throw new CompanionRefusal(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
            case ChallengeConsumeStatus.Conflict:
                throw new CompanionRefusal(409, CompanionProtocol.Errors.RenewalConflict, "This operation is already bound to a different certificate request.");
            case ChallengeConsumeStatus.RateLimited:
                throw new CompanionRefusal(429, CompanionProtocol.Errors.Overload, "Too many outstanding renewal challenges.", true, 60);
        }
        return new CompanionChallengeResponse(
            challenge!.Id, CompanionCertificates.Base64Url(nonce), challenge.Audience, RenewalPurpose,
            instance.InstanceId, request.DeviceId, request.OperationId, CompanionCertificates.Hex(csrSha256),
            CompanionCertificates.KeyId(challenge.SpkiSha256), challenge.ExpiresAt);
    }

    internal async Task<CompanionCertificateResponse> RenewAsync(CompanionRenewalRequest request, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        var target = await devices.FindDeviceForProofAsync(request.DeviceId, cancellationToken)
            ?? throw new CompanionRefusal(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");
        var device = target.Device;
        if (device.State == "revoked" || target.AccountGone)
            throw new CompanionRefusal(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
        if (device.State != "active" || device.PublicKeySpki is null || device.SpkiSha256 is null)
            throw new CompanionRefusal(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");

        var challenge = await VerifyProofAsync(request, instance, device, cancellationToken);

        var csrDer = DecodeBase64Url(request.CsrDer, CompanionCertificates.MaxCsrBytes * 2)
            ?? throw new CompanionRefusal(400, CompanionProtocol.Errors.CertificateInvalid, "The certificate request is malformed.");
        // The digest of the bytes actually submitted, against both the stored and the signed value.
        if (!SHA256.HashData(csrDer).AsSpan().SequenceEqual(challenge.CsrSha256))
            throw new CompanionRefusal(400, CompanionProtocol.Errors.CertificateInvalid, "The certificate request is not the one this proof covers.");
        ValidatedDeviceCsr csr;
        try { csr = CompanionCertificates.ValidateDeviceCsr(csrDer, device.Id); }
        catch (DeviceCsrException exception)
        {
            throw new CompanionRefusal(400, CompanionProtocol.Errors.CertificateInvalid, exception.Message);
        }
        if (!csr.SpkiSha256.AsSpan().SequenceEqual(device.SpkiSha256))
            throw new CompanionRefusal(400, CompanionProtocol.Errors.CertificateInvalid, "Renewal keeps the registered key; a new key requires a new enrollment.");

        var document = RequireTrust();
        var generation = CompanionTrustView.IssuerGenerationFor(document, device.SuccessorRootAck);
        var status = await devices.ConsumeChallengeAsync(
            challenge, csr, RequestName(challenge.OperationId), generation, time.GetUtcNow(), cancellationToken);
        switch (status)
        {
            case ChallengeConsumeStatus.Unknown:
                throw new CompanionRefusal(404, CompanionProtocol.Errors.RegistrationRequired, "This device is not registered.");
            case ChallengeConsumeStatus.Revoked:
                throw new CompanionRefusal(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
            case ChallengeConsumeStatus.Replayed:
                throw new CompanionRefusal(400, CompanionProtocol.Errors.ProofInvalid, "This proof was already used.");
            case ChallengeConsumeStatus.Expired:
                throw new CompanionRefusal(400, CompanionProtocol.Errors.ChallengeExpired, "This challenge expired. Request a fresh one.");
            case ChallengeConsumeStatus.Conflict:
                throw new CompanionRefusal(409, CompanionProtocol.Errors.RenewalConflict, "This operation is already bound to a different certificate request.");
            case ChallengeConsumeStatus.RateLimited:
                throw new CompanionRefusal(429, CompanionProtocol.Errors.Overload, "Too many certificate renewals for this device today.", true, 3600);
        }
        var issuance = await devices.GetIssuanceAsync(device.OwnerUserId, challenge.OperationId, cancellationToken)
            ?? throw new InvalidOperationException("A consumed challenge has no issuance record.");
        return await CompleteAsync(issuance, null, instance, cancellationToken);
    }

    // Section 9.2 steps 1 to 6: the key comes only from the registry, the header is exact, and the
    // signature is verified by the JOSE library before any claim is believed.
    private async Task<CompanionChallenge> VerifyProofAsync(
        CompanionRenewalRequest request, CompanionInstance instance, CompanionDevice device, CancellationToken cancellationToken)
    {
        static CompanionRefusal Invalid(string message) => new(400, CompanionProtocol.Errors.ProofInvalid, message);
        if (request.Proof.Length is 0 or > MaxProofChars) throw Invalid("The renewal proof has an invalid size.");
        JsonWebToken token;
        try { token = new JsonWebToken(request.Proof); }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or FormatException or JsonException)
        {
            throw Invalid("The renewal proof is not a compact JWS.");
        }
        if (token.Alg != SecurityAlgorithms.EcdsaSha256 || token.Typ != RenewalTokenType
            || token.Kid != device.KeyId)
            throw Invalid("The renewal proof has the wrong algorithm, type or key identifier.");
        foreach (var name in ForbiddenHeaders)
            if (token.TryGetHeaderValue<object>(name, out _)) throw Invalid("The renewal proof carries a forbidden header.");

        using var publicKey = ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(device.PublicKeySpki, out _);
        var validation = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(request.Proof, new TokenValidationParameters
        {
            // The library caches signature providers per key thumbprint; a cached one would hold
            // this request's ECDsa after it is disposed, and every later proof would then fail.
            IssuerSigningKey = new ECDsaSecurityKey(publicKey)
            {
                CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false }
            },
            TryAllIssuerSigningKeys = true,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = [RenewalTokenType],
            ValidateIssuer = false,
            ValidateAudience = false, // Compared below with the challenge's exact audience.
            ValidateLifetime = false, // Compared below against server time and the stored expiry.
            RequireExpirationTime = false,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = false
        });
        if (!validation.IsValid) throw Invalid("The renewal proof's signature is not valid for the registered key.");

        if (!token.TryGetPayloadValue<string>("challenge_id", out var challengeText)
            || !Guid.TryParse(challengeText, out var challengeId))
            throw Invalid("The renewal proof names no challenge.");
        var challenge = await devices.GetChallengeAsync(device.OwnerUserId, challengeId, cancellationToken)
            ?? throw Invalid("The renewal proof names an unknown challenge.");
        if (challenge.DeviceId != device.Id || challenge.OperationId != request.OperationId
            || !challenge.SpkiSha256.AsSpan().SequenceEqual(device.SpkiSha256!))
            throw Invalid("The renewal proof's challenge belongs to another device or operation.");
        if (!Claim(token, "nonce", CompanionCertificates.Base64Url(challenge.Nonce))
            || !Claim(token, "instance_id", instance.InstanceId.ToString("D"))
            || !Claim(token, "device_id", device.Id.ToString("D"))
            || !Claim(token, "operation_id", challenge.OperationId.ToString("D"))
            || !Claim(token, "aud", challenge.Audience)
            || !Claim(token, "purpose", RenewalPurpose)
            || !Claim(token, "csr_sha256", CompanionCertificates.Hex(challenge.CsrSha256))
            || !token.TryGetPayloadValue<long>("exp", out var expires)
            || expires != challenge.ExpiresAt.ToUnixTimeSeconds())
            throw Invalid("The renewal proof's claims do not match its challenge.");
        if (challenge.ExpiresAt <= time.GetUtcNow())
            throw new CompanionRefusal(400, CompanionProtocol.Errors.ChallengeExpired, "This challenge expired. Request a fresh one.");
        if (challenge.ConsumedAt is not null)
            throw Invalid("This proof was already used.");
        return challenge;
    }

    private static bool Claim(JsonWebToken token, string name, string expected) =>
        token.TryGetPayloadValue<string>(name, out var value) && string.Equals(value, expected, StringComparison.Ordinal);

    // Steps 4-6 of section 7.2 and step 8 of section 9.2: create or read the operation's
    // CertificateRequest, persist its one result, then delete the request.
    private async Task<CompanionCertificateResponse> CompleteAsync(
        CompanionIssuance issuance, HostReport? report, CompanionInstance instance, CancellationToken cancellationToken)
    {
        if (issuance.State == "failed")
            throw new CompanionRefusal(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
        if (issuance.State != "issued") issuance = await SignAndCommitAsync(issuance, report, cancellationToken);

        var chain = CompanionCertificates.ParseChain(issuance.ChainPem!);
        var document = RequireTrust();
        var companionUrl = RequireCompanionUrl(instance);
        var pems = chain.Select(certificate => certificate.ExportCertificatePem() + "\n").ToArray();
        foreach (var certificate in chain) certificate.Dispose();
        return new CompanionCertificateResponse(
            instance.InstanceId, issuance.DeviceId, pems, issuance.Serial!, issuance.NotBefore!.Value, issuance.NotAfter!.Value,
            document.Generations.Max(item => item.Generation), issuance.IssuerGeneration,
            instance.HarnessUrl, companionUrl, instance.ControlUrl!);
    }

    private async Task<CompanionIssuance> SignAndCommitAsync(CompanionIssuance issuance, HostReport? report, CancellationToken cancellationToken)
    {
        var issuerName = CompanionTrustView.DeviceIssuerName(issuance.IssuerGeneration);
        var deadline = time.GetTimestamp();
        CompanionSigningResult result;
        while (true)
        {
            try
            {
                result = await signer.SubmitAsync(issuance.RequestName, issuance.CsrDer, issuerName, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsSignerUnavailable(exception))
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "cert-manager was not reachable for operation {Operation}", issuance.OperationId);
                throw Pending();
            }
            if (result.State == CompanionSigningState.Failed)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("cert-manager refused operation {Operation}: {Failure}", issuance.OperationId, result.Failure);
                await TryDeleteRequestAsync(issuance, markDeleted: false, cancellationToken);
                throw Pending();
            }
            if (result.State == CompanionSigningState.Issued) break;
            if (time.GetElapsedTime(deadline) >= IssuanceWait) throw Pending();
            await Task.Delay(IssuancePoll, time, cancellationToken);
        }

        var issued = ValidateIssuedChain(issuance, result.CertificateChainPem!);
        var status = await devices.CommitIssuanceAsync(issuance.OwnerUserId, issuance.OperationId, issued, report, time.GetUtcNow(), cancellationToken);
        if (status == IssuanceCommitStatus.Revoked)
        {
            await TryDeleteRequestAsync(issuance, markDeleted: true, cancellationToken);
            throw new CompanionRefusal(403, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
        }
        await TryDeleteRequestAsync(issuance, markDeleted: true, cancellationToken);
        return await devices.GetIssuanceAsync(issuance.OwnerUserId, issuance.OperationId, cancellationToken)
            ?? throw new InvalidOperationException("A committed issuance record disappeared.");
    }

    // Harness does not assume what came back is what it asked for.
    private CompanionIssuedCertificate ValidateIssuedChain(CompanionIssuance issuance, string chainPem)
    {
        IReadOnlyList<X509Certificate2> chain;
        try { chain = CompanionCertificates.ParseChain(chainPem); }
        catch (CryptographicException exception)
        {
            logger.LogError(exception, "cert-manager returned an unreadable chain for operation {Operation}", issuance.OperationId);
            throw Pending();
        }
        try
        {
            if (chain.Count == 0 || chainPem.Length > 60_000) throw Pending();
            var leaf = chain[0];
            if (!CompanionCertificates.SpkiSha256(leaf).AsSpan().SequenceEqual(issuance.SpkiSha256)
                || CompanionCertificates.DeviceIdFromLeaf(leaf) != issuance.DeviceId
                || !CompanionCertificates.HasClientAuth(leaf)
                || CompanionCertificates.IsCertificateAuthority(leaf))
            {
                logger.LogError("cert-manager returned a leaf outside the device profile for operation {Operation}", issuance.OperationId);
                throw Pending();
            }
            return new CompanionIssuedCertificate(
                CompanionCertificates.Serial(leaf), chainPem, CompanionCertificates.AuthorityKeyId(leaf),
                new DateTimeOffset(leaf.NotBefore.ToUniversalTime()), new DateTimeOffset(leaf.NotAfter.ToUniversalTime()));
        }
        finally
        {
            foreach (var certificate in chain) certificate.Dispose();
        }
    }

    private async Task TryDeleteRequestAsync(CompanionIssuance issuance, bool markDeleted, CancellationToken cancellationToken)
    {
        try
        {
            await signer.DeleteAsync(issuance.RequestName, cancellationToken);
            if (markDeleted) await devices.MarkRequestDeletedAsync(issuance.OwnerUserId, issuance.OperationId, time.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && IsSignerUnavailable(exception))
        {
            // The lifecycle worker retries the deletion; the result is already safely persisted.
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(exception, "Could not delete CertificateRequest {Name} yet", issuance.RequestName);
        }
    }

    internal static bool IsSignerUnavailable(Exception exception) =>
        exception is HttpRequestException or IOException or InvalidDataException or JsonException or FormatException
            or OperationCanceledException or UnauthorizedAccessException;

    private static CompanionRefusal Pending() =>
        new(503, CompanionProtocol.Errors.IssuancePending, "The certificate is being issued. Retry the same request.", true, 5);

    private TrustBundleDocument RequireTrust() => trust.Document ?? throw Pending();

    private static string RequireCompanionUrl(CompanionInstance instance) => instance.CompanionUrl ?? throw Pending();

    internal static void ValidateReport(string hostname, string platform, string arch, string osVersion, string version)
    {
        if (!CompanionDeviceRouter.IsReportText(hostname, 255, allowEmpty: false)
            || !CompanionDeviceRouter.IsReportText(platform, 32, allowEmpty: false)
            || !CompanionDeviceRouter.IsReportText(arch, 32, allowEmpty: false)
            || !CompanionDeviceRouter.IsReportText(osVersion, 128, allowEmpty: true)
            || !CompanionDeviceRouter.IsReportText(version, 128, allowEmpty: false))
            throw new CompanionRefusal(400, CompanionProtocol.Errors.SetupInvalid, "The device report has an invalid or oversized field.");
    }

    internal static byte[]? DecodeBase64Url(string value, int maximumChars)
    {
        if (value.Length == 0 || value.Length > maximumChars) return null;
        foreach (var character in value)
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) return null;
        try { return Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '=')); }
        catch (FormatException) { return null; }
    }

    private static bool TryDecodeSha256(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length != 64) return false;
        foreach (var character in value)
            if (!(char.IsAsciiDigit(character) || character is >= 'a' and <= 'f')) return false;
        bytes = Convert.FromHexString(value);
        return true;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) => DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds());
}
