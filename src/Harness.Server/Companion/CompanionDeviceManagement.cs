using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record CompanionRegistrationFile(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("device_id")] Guid DeviceId,
    [property: JsonPropertyName("enrollment_id")] Guid EnrollmentId,
    [property: JsonPropertyName("harness_url")] string HarnessUrl,
    [property: JsonPropertyName("companion_url")] string CompanionUrl,
    [property: JsonPropertyName("control_url")] string ControlUrl,
    [property: JsonPropertyName("trust_generation")] int TrustGeneration,
    [property: JsonPropertyName("root_certificates_pem")] IReadOnlyList<string> RootCertificatesPem,
    [property: JsonPropertyName("enrollment_secret")] string EnrollmentSecret,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);

// Owner-side device management: setup generation and removal, shared by the owner routes and the
// device's own best-effort unregister.
internal sealed class CompanionDeviceManagement(
    CompanionDeviceStore devices,
    CompanionInstanceStore instances,
    CompanionTrustView trust,
    ICompanionCertificateSigner signer,
    ICompanionDeviceRouter router,
    TimeProvider time,
    ILogger<CompanionDeviceManagement> logger)
{
    internal static readonly TimeSpan EnrollmentLifetime = TimeSpan.FromHours(24);
    private static readonly byte[] TrailerMagic = "HARNESS-SETUP-v1"u8.ToArray();
    private static readonly JsonSerializerOptions RegistrationJson = new() { WriteIndented = true };

    // Section 18.2: commit first, then stop everything that depended on the registration. False for a
    // device this owner does not have, whether it exists under another account or not at all.
    internal async Task<bool> RevokeAsync(Guid ownerUserId, Guid deviceId, CancellationToken cancellationToken)
    {
        var pendingRequests = await devices.RevokeDeviceAsync(ownerUserId, deviceId, time.GetUtcNow(), cancellationToken);
        if (pendingRequests is null) return false;
        router.CloseDevice(deviceId, CompanionProtocol.Errors.RegistrationRemoved, "This device's registration was removed.");
        foreach (var request in pendingRequests)
        {
            try
            {
                await signer.DeleteAsync(request, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && CompanionEnrollmentService.IsSignerUnavailable(exception))
            {
                // The commit already rejects this result; the lifecycle worker retries the deletion.
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation(exception, "Could not delete CertificateRequest {Name} yet", request);
            }
        }
        return true;
    }

    // Multi-user specification 15.4, once the account's state is committed. The fence takes effect at once; the
    // device job supervisor then cancels the account's running jobs from their rows. The device keeps its
    // heartbeat, renewal, updates and self-unregister, none of which is a call this router makes.
    internal Task AfterAccountDisabledAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        router.FenceOwner(ownerUserId, closeSessions: true);
        return Task.CompletedTask;
    }

    // New work only: nothing a fence refused or cancelled was kept to send again, and a device's own Stop Agent
    // state is the device's to change.
    internal void AfterAccountReactivated(Guid ownerUserId) => router.UnfenceOwner(ownerUserId);

    // Revokes every registration and unredeemed setup, which also tells each connected device why it is closed.
    // Local software stays installed and reports the removal. Safe to repeat until it finishes.
    internal async Task AfterAccountDeletingAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        router.FenceOwner(ownerUserId, closeSessions: false);
        while (await devices.ListUnrevokedDeviceIdsAsync(ownerUserId, cancellationToken) is { Count: > 0 } remaining)
            foreach (var deviceId in remaining)
                await RevokeAsync(ownerUserId, deviceId, cancellationToken);
    }

    // Harness stores only a hash, so each download carries a fresh secret. Returns the JSON, and
    // never logs it. The caller records the digest of what it streams through ReplaceSetupSecretAsync.
    internal async Task<(byte[] Json, byte[] SecretHash)?> BuildRegistrationAsync(CompanionEnrollment enrollment, CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        var document = trust.Document;
        if (document is null || instance.CompanionUrl is null || instance.HarnessUrl is null) return null;
        var secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            var roots = document.RootsForNewInstalls();
            var json = JsonSerializer.SerializeToUtf8Bytes(new CompanionRegistrationFile(
                1, instance.InstanceId, enrollment.DeviceId, enrollment.Id,
                instance.HarnessUrl, instance.CompanionUrl, instance.ControlUrl!,
                document.Generations.Max(item => item.Generation), roots,
                CompanionCertificates.Base64Url(secret), enrollment.ExpiresAt), RegistrationJson);
            return (json, SHA256.HashData(secret));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    // JSON, its big-endian u64 length, its SHA-256 and the magic (docs/http-contract.md). The digest
    // detects corruption only; an attacker can recompute it.
    internal static byte[] BuildTrailer(byte[] registrationJson)
    {
        var trailer = new byte[registrationJson.Length + 8 + 32 + TrailerMagic.Length];
        registrationJson.CopyTo(trailer, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(trailer.AsSpan(registrationJson.Length, 8), (ulong)registrationJson.Length);
        SHA256.HashData(registrationJson, trailer.AsSpan(registrationJson.Length + 8, 32));
        TrailerMagic.CopyTo(trailer, registrationJson.Length + 40);
        return trailer;
    }

    // The binary then the trailer, hashed without buffering the binary.
    internal static async Task<string> DigestSetupAsync(string payloadPath, byte[] trailer, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var payload = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81_920];
        int count;
        while ((count = await payload.ReadAsync(buffer, cancellationToken)) > 0) hash.AppendData(buffer, 0, count);
        hash.AppendData(trailer);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // The node label is the hostname, with a short ID suffix only while another active device shares it.
    /// <summary>
    /// A device reports its own name, and a label goes into every conversation's Harness-authored node
    /// block, whichever device it is using. So it is reduced to what a computer name needs: letters and
    /// digits of any script, and <c>-</c>, <c>_</c>, <c>.</c>. The stored hostname stays as reported. It
    /// must not read as a device ID either, because those are looked up first.
    /// </summary>
    internal static string? SafeLabel(string? hostname) => SafeWord(hostname, 64) is { } word
        ? Guid.TryParse(word, out _) ? $"host-{word}" : word
        : null;

    internal static string? SafeWord(string? text, int maximumLength)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, maximumLength));
        foreach (var rune in text.EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > maximumLength) break;
            builder.Append(System.Text.Rune.IsLetterOrDigit(rune) || rune.Value is '-' or '_' or '.' ? rune.ToString() : "-");
        }
        var word = builder.ToString().Trim('-', '.');
        return word.Length == 0 ? null : word;
    }

    internal static IReadOnlyDictionary<Guid, string> NodeLabels(IEnumerable<CompanionDevice> devices)
    {
        var active = devices.Where(device => device.State == "active").ToArray();
        var counts = active.GroupBy(device => SafeLabel(device.Hostname) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<Guid, string>();
        foreach (var device in devices)
        {
            var safe = SafeLabel(device.Hostname);
            var name = safe ?? device.Id.ToString("D")[..8];
            labels[device.Id] = device.State == "active" && counts.GetValueOrDefault(safe ?? string.Empty) > 1
                ? $"{name}-{device.Id.ToString("N")[..6]}"
                : name;
        }
        return labels;
    }
}
