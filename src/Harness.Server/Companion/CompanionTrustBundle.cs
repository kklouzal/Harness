using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

// The public trust state in the harness-trust-bundle ConfigMap. Written by the server (generation 1
// and cutover) and the root rotator (later generations, schedule, retirement), mounted by the
// proxies, and the only source the server reads roots and device-CA certificates from once it
// exists. It holds public data only.
internal sealed record TrustBundleGeneration(
    [property: JsonPropertyName("generation")] int Generation,
    [property: JsonPropertyName("root_pem")] string RootPem,
    [property: JsonPropertyName("device_ca_pem")] string? DeviceCaPem,
    [property: JsonPropertyName("cross_pem")] string? CrossPem,
    [property: JsonPropertyName("retirement_pem")] string? RetirementPem);

// The public half of a root whose key the rotator is about to store, written before that Secret exists,
// because the rotator can never read it back. Not trust data: nothing here is served, and the transition
// that uses it is published as a generation only once that root has been seen signing.
internal sealed record TrustBundlePending(
    [property: JsonPropertyName("generation")] int Generation,
    [property: JsonPropertyName("root_pem")] string RootPem,
    [property: JsonPropertyName("cross_pem")] string CrossPem);

internal sealed record TrustBundleRotatorStatus(
    [property: JsonPropertyName("last_run_at")] DateTimeOffset LastRunAt,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("failure")] string? Failure);

internal sealed record TrustBundleDocument(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("instance_id")] Guid InstanceId,
    [property: JsonPropertyName("active_generation")] int ActiveGeneration,
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("transition_generation")] int? TransitionGeneration,
    [property: JsonPropertyName("started_at")] DateTimeOffset? StartedAt,
    [property: JsonPropertyName("cutover_at")] DateTimeOffset? CutoverAt,
    [property: JsonPropertyName("cleanup_at")] DateTimeOffset? CleanupAt,
    [property: JsonPropertyName("failure")] string? Failure,
    [property: JsonPropertyName("generations")] IReadOnlyList<TrustBundleGeneration> Generations,
    [property: JsonPropertyName("rotator")] TrustBundleRotatorStatus? Rotator = null,
    [property: JsonPropertyName("pending")] TrustBundlePending? Pending = null)
{
    internal const int CurrentSchema = 1;
    internal const string ConfigMapName = "harness-trust-bundle";
    internal const string DocumentKey = "trust.json";
    internal const string ClientRootsKey = "client-roots.pem";
    internal const string CrossCertificatesKey = "cross-certificates.pem";
    internal const int MinimumGeneration = 1;
    internal const int MaximumGeneration = 9;
    private const int MaximumDocumentChars = 512 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = false,
        WriteIndented = false
    };

    internal string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    // Bundles are public but not trusted blindly: a malformed one is refused, the last good state
    // stays in force, and the failure is reported.
    internal static TrustBundleDocument Parse(string json)
    {
        if (json.Length > MaximumDocumentChars) throw new InvalidDataException("The trust bundle is too large.");
        TrustBundleDocument? document;
        try { document = JsonSerializer.Deserialize<TrustBundleDocument>(json, JsonOptions); }
        catch (JsonException exception) { throw new InvalidDataException("The trust bundle is not valid JSON.", exception); }
        if (document is null || document.Schema != CurrentSchema || document.Generations is null || document.Generations.Count == 0
            || document.ActiveGeneration is < MinimumGeneration or > MaximumGeneration
            || document.Phase is not ("stable" or "staging" or "cutover" or "cleanup" or "blocked")
            || document.Generation(document.ActiveGeneration) is null
            || document.Generations.Any(item => item.Generation is < MinimumGeneration or > MaximumGeneration))
            throw new InvalidDataException("The trust bundle is not a supported document.");
        foreach (var generation in document.Generations)
            if (generation.RootPem.Contains("PRIVATE KEY", StringComparison.Ordinal)
                || generation.DeviceCaPem?.Contains("PRIVATE KEY", StringComparison.Ordinal) == true
                || generation.CrossPem?.Contains("PRIVATE KEY", StringComparison.Ordinal) == true
                || generation.RetirementPem?.Contains("PRIVATE KEY", StringComparison.Ordinal) == true)
                throw new InvalidDataException("The trust bundle must hold public data only.");
        if (document.Pending is { } pending
            && (pending.RootPem.Contains("PRIVATE KEY", StringComparison.Ordinal) || pending.CrossPem.Contains("PRIVATE KEY", StringComparison.Ordinal)))
            throw new InvalidDataException("The trust bundle must hold public data only.");
        return document;
    }

    internal TrustBundleGeneration? Generation(int generation) =>
        Generations.FirstOrDefault(item => item.Generation == generation);

    internal TrustBundleGeneration Active => Generation(ActiveGeneration)
        ?? throw new InvalidDataException("The trust bundle has no active generation.");

    // The staged generation accepted alongside the active one, while staging runs and only then.
    internal TrustBundleGeneration? Staged =>
        Phase is "staging" or "blocked" && TransitionGeneration is { } generation && generation != ActiveGeneration
            ? Generation(generation)
            : null;

    // Every generation whose device CA may authenticate a client right now. Old device-CA leaves
    // stop being accepted at cutover: Staged is null then, whatever older generations remain listed.
    internal IEnumerable<TrustBundleGeneration> AcceptedClientGenerations()
    {
        yield return Active;
        if (Staged is { } staged) yield return staged;
    }

    /// <summary>
    /// What a setup file installs. Not a root with a signed retirement: helpers are removing those, a machine that
    /// already did would be asked for elevation again to no purpose, and the served chain reaches the newer root anyway.
    /// </summary>
    internal string[] RootsForNewInstalls() =>
        [.. Generations.Where(item => item.RetirementPem is null).OrderBy(item => item.Generation).Select(item => item.RootPem)];

    internal string RenderClientRoots() =>
        string.Concat(AcceptedClientGenerations().Select(item => EnsureTrailingNewline(item.RootPem)));

    // Cross-certificates chain the served leaf back to older roots, newest first. Before cutover the
    // leaf is still under the old root, so nothing is added.
    internal string RenderCrossCertificates()
    {
        var builder = new StringBuilder();
        foreach (var generation in Generations.Where(item => item.Generation <= ActiveGeneration).OrderByDescending(item => item.Generation))
            if (generation.CrossPem is { } cross) builder.Append(EnsureTrailingNewline(cross));
        return builder.ToString();
    }

    // Every ConfigMap key rendered together, so the document and its files can never disagree.
    internal Dictionary<string, string> RenderData() => new(StringComparer.Ordinal)
    {
        [DocumentKey] = Serialize(),
        [ClientRootsKey] = RenderClientRoots(),
        [CrossCertificatesKey] = RenderCrossCertificates()
    };

    internal static string RootFingerprint(string rootPem)
    {
        using var certificate = X509Certificate2.CreateFromPem(rootPem);
        return Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    private static string EnsureTrailingNewline(string value) => value.EndsWith('\n') ? value : value + "\n";
}

// The server's current view of the bundle: keys it accepts device certificates under, the issuer
// a new credential comes from, and what setup packages and the trust route publish. Immutable
// snapshots swapped atomically.
internal sealed class CompanionTrustView
{
    private volatile Snapshot? _snapshot;

    internal sealed record AcceptedKey(int Generation, ECDsa Key, byte[] SpkiSha256);

    internal sealed record Snapshot(TrustBundleDocument Document, IReadOnlyList<AcceptedKey> AcceptedKeys);

    internal TrustBundleDocument? Document => _snapshot?.Document;

    internal IReadOnlyList<AcceptedKey> AcceptedKeys => _snapshot?.AcceptedKeys ?? [];

    internal void Publish(TrustBundleDocument document)
    {
        var keys = new List<AcceptedKey>();
        foreach (var generation in document.AcceptedClientGenerations())
        {
            if (generation.DeviceCaPem is not { } pem) continue;
            using var certificate = X509Certificate2.CreateFromPem(pem);
            var key = certificate.GetECDsaPublicKey()
                ?? throw new InvalidDataException("A device CA in the trust bundle has no P-256 key.");
            keys.Add(new AcceptedKey(generation.Generation, key, CompanionCertificates.SpkiSha256(certificate)));
        }
        _snapshot = new Snapshot(document, keys);
    }

    internal static string RootIssuerName(int generation) =>
        generation == 1 ? "harness-local-ca" : $"harness-local-ca-g{generation}";

    internal static string DeviceIssuerName(int generation) =>
        generation == 1 ? "harness-device-issuer" : $"harness-device-issuer-g{generation}";

    // Section 10.3: a device that has acknowledged the successor root gets its next leaf from the
    // staged generation; everything else, and everything after cutover, uses the active one.
    internal static int IssuerGenerationFor(TrustBundleDocument document, int? successorRootAck)
    {
        if (document.Staged is { DeviceCaPem: not null } staged && successorRootAck >= staged.Generation)
            return staged.Generation;
        return document.ActiveGeneration;
    }
}
