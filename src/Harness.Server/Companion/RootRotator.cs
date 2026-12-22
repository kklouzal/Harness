using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

// The root rotator (specification section 10.3): the one automated process that ever holds a new
// root's key, and only in this process's memory until the Secret holding it is created. It reads no
// key at all, so its Role has no Secret get. It runs as its own CronJob and ServiceAccount, reads no
// server configuration, and takes no input from the server beyond the public bundle, whose pending
// record it checks against the active root's signature. A failed run resumes on the next.
internal static class RootRotatorHost
{
    internal const string InvocationArgument = "--harness-root-rotator";

    internal static async Task<int> RunAsync()
    {
        RootRotatorOptions options;
        try
        {
            options = RootRotatorOptions.FromEnvironment();
        }
        catch (Exception exception) when (RootRotator.IsExpectedFailure(exception) || exception is OverflowException or UriFormatException)
        {
            Console.Error.WriteLine($"root rotator: invalid environment: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
        using var client = new KubernetesApiClient(options.ApiBaseUrl, options.TokenPath, options.CaCertificatePath, "harness-root-rotator");
        var rotator = new RootRotator(client, options, TimeProvider.System, Console.Out);
        try
        {
            var result = await rotator.RunOnceAsync(CancellationToken.None);
            Console.Out.WriteLine($"root rotator: {result}");
            return 0;
        }
        catch (Exception exception) when (RootRotator.IsExpectedFailure(exception))
        {
            Console.Error.WriteLine($"root rotator failed: {exception.GetType().Name}: {exception.Message}");
            await rotator.TryReportFailureAsync(exception, CancellationToken.None);
            return 1;
        }
    }
}

internal sealed record RootRotatorOptions(
    Uri ApiBaseUrl,
    string TokenPath,
    string CaCertificatePath,
    string Namespace,
    bool RotateNow,
    TimeSpan StartBeforeExpiry,
    TimeSpan StageWindow,
    TimeSpan CleanupAfterCutover,
    string RootDuration,
    string DeviceCaDuration,
    string DeviceCaRenewBefore,
    TimeSpan StepTimeout,
    TimeSpan PollInterval)
{
    internal static readonly TimeSpan DefaultStartBeforeExpiry = TimeSpan.FromDays(730);
    internal static readonly TimeSpan DefaultStageWindow = TimeSpan.FromDays(365);
    internal static readonly TimeSpan DefaultCleanupAfterCutover = TimeSpan.FromDays(365);
    private const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    // Only rotator variables: the CronJob gives this process none of the server's configuration.
    internal static RootRotatorOptions FromEnvironment()
    {
        static string? Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        static TimeSpan Seconds(string name, TimeSpan fallback) =>
            Read(name) is { } text ? TimeSpan.FromSeconds(long.Parse(text, System.Globalization.CultureInfo.InvariantCulture)) : fallback;
        var directory = Read("HARNESS_ROTATOR_SERVICE_ACCOUNT_DIRECTORY") ?? ServiceAccountDirectory;
        var targetNamespace = Read("HARNESS_ROTATOR_NAMESPACE")
            ?? File.ReadAllText(Path.Combine(directory, "namespace")).Trim();
        return new RootRotatorOptions(
            new Uri(Read("HARNESS_ROTATOR_API_BASE_URL") ?? "https://kubernetes.default.svc/"),
            Path.Combine(directory, "token"),
            Path.Combine(directory, "ca.crt"),
            targetNamespace,
            string.Equals(Read("HARNESS_ROTATE_NOW"), "true", StringComparison.OrdinalIgnoreCase),
            Seconds("HARNESS_ROTATOR_START_BEFORE_EXPIRY_SECONDS", DefaultStartBeforeExpiry),
            Seconds("HARNESS_ROTATOR_STAGE_SECONDS", DefaultStageWindow),
            Seconds("HARNESS_ROTATOR_CLEANUP_AFTER_CUTOVER_SECONDS", DefaultCleanupAfterCutover),
            Read("HARNESS_ROTATOR_ROOT_DURATION") ?? "175200h",
            HttpsAutomationSettings.DeviceCaDuration,
            HttpsAutomationSettings.DeviceCaRenewBefore,
            Seconds("HARNESS_ROTATOR_STEP_TIMEOUT_SECONDS", TimeSpan.FromMinutes(5)),
            TimeSpan.FromSeconds(2));
    }
}

internal enum RootRotatorResult { NoBundle, NothingDue, Staged, StageInProgress, CleanedUp, Pending }

internal sealed class RootRotator(KubernetesApiClient api, RootRotatorOptions options, TimeProvider time, TextWriter output)
{
    private readonly CompanionTrustBundleClient _bundles = new(options.Namespace, api);

    internal static bool IsExpectedFailure(Exception exception) =>
        exception is HttpRequestException or IOException or InvalidDataException or JsonException or CryptographicException
            or FormatException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException;

    internal static string RootName(int generation) => $"harness-local-ca-g{generation}";
    internal static string DeviceCaName(int generation) => $"harness-device-ca-g{generation}";
    internal static string DeviceIssuerName(int generation) => $"harness-device-issuer-g{generation}";
    internal static string CrossRequestName(int generation) => $"harness-cross-g{generation}";
    internal static string RetirementRequestName(int retiringGeneration) => $"harness-retire-g{retiringGeneration}";
    internal static string CrossCertificateUri(Guid instance, int generation) => $"urn:harness:root:{instance:D}:{generation}";
    internal static string RetirementUri(Guid instance, string oldRootSha256) => $"urn:harness:retire:{instance:D}:{oldRootSha256}";

    internal async Task<RootRotatorResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        var read = await _bundles.ReadAsync(cancellationToken);
        if (read is null) return RootRotatorResult.NoBundle;
        var result = await RunStepAsync(read, cancellationToken);
        // A run with nothing to write would otherwise leave an old failure on the Settings page for good.
        if (result is RootRotatorResult.NothingDue or RootRotatorResult.StageInProgress && read.Document.Rotator?.Failure is not null)
            await _bundles.UpdateAsync(read.Document with { Rotator = new TrustBundleRotatorStatus(time.GetUtcNow(), "ok", null) },
                read.ResourceVersion, cancellationToken);
        return result;
    }

    private async Task<RootRotatorResult> RunStepAsync(TrustBundleRead read, CancellationToken cancellationToken)
    {
        var document = read.Document;
        var now = time.GetUtcNow();

        if (document.Phase is "staging" or "blocked" && document.TransitionGeneration is { } running
            && document.Generation(running) is { CrossPem: not null, DeviceCaPem: not null })
            return await BringCutoverForwardAsync(read, now, cancellationToken);

        using var active = X509Certificate2.CreateFromPem(document.Active.RootPem);
        var expiry = new DateTimeOffset(active.NotAfter.ToUniversalTime());
        var generation = document.ActiveGeneration + 1;
        // A valid pending record means a transition began and did not finish, even if only a person's
        // one-off Job asked for it. The server cannot forge one: it carries the active root's signature.
        var due = options.RotateNow || now >= expiry - options.StartBeforeExpiry || HoldsValidPending(document, generation, active);
        var cleanupOwed = document.ActiveGeneration > 1 && document.Phase is "cutover" or "cleanup";
        if (!due) return cleanupOwed ? await RunCleanupAsync(read, now, false, cancellationToken) : RootRotatorResult.NothingDue;
        if (generation > TrustBundleDocument.MaximumGeneration)
        {
            if (cleanupOwed) await RunCleanupAsync(read, now, false, cancellationToken);
            throw new InvalidOperationException(
                $"Generation {TrustBundleDocument.MaximumGeneration} is the last this release provisions, so no transition started and the active root stays in force. A release must extend the rotator's Role, policies and MaximumGeneration.");
        }
        // Only the active root and the new one take part in a transition. What is older has its step
        // published until it expires, whether or not its retirement came early, and a suspected problem
        // is a reason to want those keys gone: nothing can use them since the cutover.
        if (cleanupOwed)
        {
            await RunCleanupAsync(read, now, true, cancellationToken);
            read = await _bundles.ReadAsync(cancellationToken)
                ?? throw new InvalidOperationException("The trust bundle disappeared during cleanup; the next run resumes.");
        }
        return await StageAsync(read, generation, active, expiry, now, cancellationToken);
    }

    // HARNESS_ROTATE_NOW during a stage: a suspected problem need not wait out a year's window. Harmless
    // to any device: one not ready at cutover still validates through the cross-certificate.
    private async Task<RootRotatorResult> BringCutoverForwardAsync(TrustBundleRead read, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var document = read.Document;
        if (!options.RotateNow || document.CutoverAt is not { } scheduled || now + options.StageWindow >= scheduled) return RootRotatorResult.StageInProgress;
        using var active = X509Certificate2.CreateFromPem(document.Active.RootPem);
        var (cutoverAt, cleanupAt) = Schedule(now, new DateTimeOffset(active.NotAfter.ToUniversalTime()));
        if (!await _bundles.UpdateAsync(document with { CutoverAt = cutoverAt, CleanupAt = cleanupAt }, read.ResourceVersion, cancellationToken))
            throw new InvalidOperationException("The trust bundle changed while the cutover was being brought forward; the next run tries again.");
        return RootRotatorResult.StageInProgress;
    }

    private (DateTimeOffset CutoverAt, DateTimeOffset CleanupAt) Schedule(DateTimeOffset now, DateTimeOffset activeExpiry)
    {
        var cutoverAt = now + options.StageWindow;
        var cleanupAt = cutoverAt + options.CleanupAfterCutover;
        return (cutoverAt, cleanupAt > activeExpiry ? activeExpiry : cleanupAt);
    }

    // Steps 1 to 5 of "A transition". The key exists only in this method's memory until the Secret holds
    // it, the public half is durable first, and nothing is published until the new root has been seen
    // signing. Each crash point, and what the next run does, is in docs/companion.md#root-rotator.
    private async Task<RootRotatorResult> StageAsync(
        TrustBundleRead read, int generation, X509Certificate2 activeRoot, DateTimeOffset activeExpiry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var document = read.Document;
        TrustBundlePending pending;
        if (await RootSecretExistsAsync(generation, cancellationToken))
        {
            // Unreadable by design: the pending record is the only thing that says what it holds.
            pending = HoldsValidPending(document, generation, activeRoot)
                ? document.Pending!
                : throw new InvalidOperationException(
                    $"The Secret {RootName(generation)} exists and the trust bundle has no valid record of its root, so it cannot be used and nothing was published. An administrator must delete that Secret; the next run then starts this generation again.");
        }
        else
        {
            // Any pending record names a key that died with its run, and nothing depended on it.
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var (rootPem, crossPem) = await IssueRootAndCrossCertificateAsync(generation, key, document.InstanceId, activeRoot, now, cancellationToken);
            pending = new TrustBundlePending(generation, rootPem, crossPem);
            if (!await _bundles.UpdateAsync(document with { Pending = pending }, read.ResourceVersion, cancellationToken))
                throw new InvalidOperationException("The trust bundle changed during the transition; the next run starts again.");
            if (!await api.CreateAsync(SecretCollection, RootSecret(generation, rootPem, key.ExportECPrivateKeyPem()), cancellationToken))
                throw new InvalidOperationException($"Another run created {RootName(generation)} first; the next run resumes from what is recorded.");
        }

        await api.CreateAsync(IssuerCollection, CaIssuer(RootName(generation), RootName(generation)), cancellationToken);
        await api.CreateAsync(CertificateCollection, NewDeviceCa(generation), cancellationToken);
        await api.CreateAsync(IssuerCollection, CaIssuer(DeviceIssuerName(generation), DeviceCaName(generation)), cancellationToken);
        // Also the proof that the Secret holds this root's key: nothing else can sign under it.
        var deviceCaPem = await WaitForDeviceCaAsync(generation, pending.RootPem, cancellationToken);

        var latest = await _bundles.ReadAsync(cancellationToken)
            ?? throw new InvalidOperationException("The trust bundle disappeared during the transition; the next run resumes.");
        var (cutoverAt, cleanupAt) = Schedule(now, activeExpiry);
        var staged = latest.Document with
        {
            Phase = "staging",
            TransitionGeneration = generation,
            StartedAt = now,
            CutoverAt = cutoverAt,
            CleanupAt = cleanupAt,
            Failure = null,
            Pending = null,
            Generations = latest.Document.Generations.Where(item => item.Generation != generation)
                .Append(new TrustBundleGeneration(generation, pending.RootPem, deviceCaPem, pending.CrossPem, null))
                .OrderBy(item => item.Generation).ToArray(),
            Rotator = new TrustBundleRotatorStatus(now, "staged", null)
        };
        if (!await _bundles.UpdateAsync(staged, latest.ResourceVersion, cancellationToken))
            throw new InvalidOperationException("The trust bundle changed during the transition; the next run resumes.");
        return RootRotatorResult.Staged;
    }

    // A create that writes nothing: the only way to learn a Secret exists with no right to read one.
    private async Task<bool> RootSecretExistsAsync(int generation, CancellationToken cancellationToken) =>
        !await api.CreateAsync(SecretCollection, RootSecret(generation, "probe", "probe"), cancellationToken, dryRun: true);

    // The root takes its key identifier from the cross-certificate cert-manager issued for the same key. A leaf
    // names its issuer's identifier, and a client validating through the cross-certificate compares the two.
    private string CreateRoot(int generation, ECDsa key, X509Certificate2 cross, DateTimeOffset now)
    {
        var identifier = cross.Extensions.OfType<X509SubjectKeyIdentifierExtension>().SingleOrDefault()
            ?? throw new InvalidDataException("cert-manager returned a cross-certificate with no key identifier.");
        var request = new CertificateRequest(new X500DistinguishedName(RootSubject(generation)), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(identifier.SubjectKeyIdentifierBytes.Span, false));
        using var root = request.CreateSelfSigned(now - TimeSpan.FromMinutes(5), now + ParseHours(options.RootDuration));
        return root.ExportCertificatePem() + "\n";
    }

    // The only form this process ever passes to cert-manager, so the only form it needs to read.
    private static TimeSpan ParseHours(string duration) =>
        duration.EndsWith('h') && long.TryParse(duration.AsSpan(0, duration.Length - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var hours)
            ? TimeSpan.FromHours(hours)
            : throw new FormatException($"The root duration must be a whole number of hours such as 175200h, not '{duration}'.");

    private async Task<(string RootPem, string CrossPem)> IssueRootAndCrossCertificateAsync(
        int generation, ECDsa key, Guid instance, X509Certificate2 activeRoot, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var name = CrossRequestName(generation);
        var issuer = CompanionTrustView.RootIssuerName(generation - 1);
        var uri = CrossCertificateUri(instance, generation);
        var request = new CertificateRequest(new X500DistinguishedName(RootSubject(generation)), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(UriSan(uri));
        var csr = request.CreateSigningRequest();
        // An earlier run's request names a key that no longer exists, and is of no use to anyone.
        await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
        await api.CreateAsync(CertificateRequestCollection, CertificateRequestResource(name, csr, issuer, isCa: true,
            duration: options.RootDuration, usages: ["cert sign", "crl sign", "digital signature"]), cancellationToken);
        var pem = await WaitForRequestAsync(name, cancellationToken);
        using var cross = X509Certificate2.CreateFromPem(pem);
        var rootPem = CreateRoot(generation, key, cross, now);
        using var newRoot = X509Certificate2.CreateFromPem(rootPem);
        if (!CrossAuthorizes(cross, newRoot, activeRoot, uri))
            throw new InvalidDataException("cert-manager returned a cross-certificate that does not match the new root.");
        var certificate = cross.ExportCertificatePem() + "\n";
        await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
        return (rootPem, certificate);
    }

    private static string RootSubject(int generation) => $"CN=Harness Local CA G{generation}";

    private static bool CrossAuthorizes(X509Certificate2 cross, X509Certificate2 root, X509Certificate2 activeRoot, string uri) =>
        cross.SubjectName.RawData.AsSpan().SequenceEqual(root.SubjectName.RawData)
        && cross.PublicKey.EncodedKeyValue.RawData.AsSpan().SequenceEqual(root.PublicKey.EncodedKeyValue.RawData)
        && CompanionCertificates.IsCertificateAuthority(cross)
        && CompanionCertificates.IsSignedBy(cross, activeRoot.GetECDsaPublicKey()!)
        && cross.Extensions.OfType<X509SubjectKeyIdentifierExtension>().SingleOrDefault()?.SubjectKeyIdentifier is { } identifier
        && root.Extensions.OfType<X509SubjectKeyIdentifierExtension>().SingleOrDefault()?.SubjectKeyIdentifier == identifier
        && cross.Extensions.FirstOrDefault(extension => extension.Oid?.Value == "2.5.29.17") is { } san
        && CompanionCertificates.TryReadSingleUriSan(san.RawData, out var named) && named == uri;

    // Read from a bundle the server can write, so it counts only with the active root's signature on it.
    private static bool HoldsValidPending(TrustBundleDocument document, int generation, X509Certificate2 activeRoot)
    {
        if (document.Pending is not { } pending || pending.Generation != generation) return false;
        try
        {
            using var root = X509Certificate2.CreateFromPem(pending.RootPem);
            using var cross = X509Certificate2.CreateFromPem(pending.CrossPem);
            return root.Subject == RootSubject(generation)
                && CompanionCertificates.IsCertificateAuthority(root)
                && CompanionCertificates.IsSignedBy(root, root.GetECDsaPublicKey()!)
                && CrossAuthorizes(cross, root, activeRoot, CrossCertificateUri(document.InstanceId, generation));
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    // The CA Issuer's own first CertificateRequest holds the device CA certificate: the rotator has
    // no right to read that CA's Secret, and needs only the public half.
    private async Task<string> WaitForDeviceCaAsync(int generation, string rootPem, CancellationToken cancellationToken)
    {
        var name = $"{DeviceCaName(generation)}-1";
        var pem = await WaitForRequestAsync(name, cancellationToken);
        using var deviceCa = X509Certificate2.CreateFromPem(pem);
        using var root = X509Certificate2.CreateFromPem(rootPem);
        if (!CompanionCertificates.IsCertificateAuthority(deviceCa) || !CompanionCertificates.IsSignedBy(deviceCa, root.GetECDsaPublicKey()!))
            throw new InvalidDataException("The device CA of the new generation is not issued by its root.");
        return deviceCa.ExportCertificatePem() + "\n";
    }

    private async Task<string> WaitForRequestAsync(string name, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        while (true)
        {
            using var resource = await api.GetAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
            if (resource is not null && resource.RootElement.TryGetProperty("status", out var status)
                && status.TryGetProperty("certificate", out var certificate) && certificate.GetString() is { Length: > 0 } encoded)
                return Encoding.ASCII.GetString(Convert.FromBase64String(encoded));
            await WaitStepAsync(started, $"CertificateRequest {name}", cancellationToken);
        }
    }

    private async Task WaitStepAsync(long started, string what, CancellationToken cancellationToken)
    {
        if (time.GetElapsedTime(started) >= options.StepTimeout)
            throw new TimeoutException($"Timed out waiting for {what}; the next run resumes.");
        await Task.Delay(options.PollInterval, time, cancellationToken);
    }

    // After cutover: the signed retirement from the new root, then the old objects. A step's document
    // stops being published only when the old root has expired, so an offline device can still catch up.
    // A new transition brings this forward: it is safe from cutover on, which is what ended the old
    // generation's use, and the old root keeps working for anything that still chains to it.
    private async Task<RootRotatorResult> RunCleanupAsync(TrustBundleRead read, DateTimeOffset now, bool broughtForward, CancellationToken cancellationToken)
    {
        var document = read.Document;
        if (!broughtForward && (document.CleanupAt is not { } cleanupAt || now < cleanupAt)) return RootRotatorResult.NothingDue;
        var older = document.Generations.Where(item => item.Generation < document.ActiveGeneration).ToArray();

        // The retirements are published before anything is deleted: a key the cluster refuses to delete
        // must not hold back what helpers are waiting for.
        var missing = older.Where(item => item.RetirementPem is null).ToArray();
        if (missing.Length != 0)
        {
            var generations = document.Generations.ToList();
            foreach (var old in missing)
            {
                var sha256 = TrustBundleDocument.RootFingerprint(old.RootPem);
                var pem = await IssueRetirementAsync(old.Generation, document.ActiveGeneration, RetirementUri(document.InstanceId, sha256), cancellationToken);
                generations[generations.IndexOf(old)] = old with { RetirementPem = pem };
            }
            var published = document with { Phase = "cleanup", Generations = generations, Rotator = new TrustBundleRotatorStatus(now, "cleanup", null) };
            if (!await _bundles.UpdateAsync(published, read.ResourceVersion, cancellationToken))
                throw new InvalidOperationException("The trust bundle changed during cleanup; the next run resumes.");
            read = await _bundles.ReadAsync(cancellationToken)
                ?? throw new InvalidOperationException("The trust bundle disappeared during cleanup; the next run resumes.");
            document = read.Document;
        }

        foreach (var old in older) await DeleteGenerationObjectsAsync(old.Generation, document, cancellationToken);

        // A step stops being published only once its old root has expired.
        var remaining = document.Generations.Where(item =>
        {
            if (item.Generation >= document.ActiveGeneration) return true;
            using var root = X509Certificate2.CreateFromPem(item.RootPem);
            return new DateTimeOffset(root.NotAfter.ToUniversalTime()) > now;
        }).ToArray();
        var finished = remaining.Length == 1;
        var cleaned = document with
        {
            Phase = finished ? "stable" : "cleanup",
            TransitionGeneration = finished ? null : document.TransitionGeneration,
            StartedAt = finished ? null : document.StartedAt,
            CutoverAt = finished ? null : document.CutoverAt,
            CleanupAt = finished ? null : document.CleanupAt,
            Generations = remaining,
            Rotator = new TrustBundleRotatorStatus(now, finished ? "finished" : "cleanup", null)
        };
        // Also when only an earlier run's failure is left to clear: this run got past it.
        if ((remaining.Length != document.Generations.Count || cleaned.Phase != document.Phase || document.Rotator?.Failure is not null)
            && !await _bundles.UpdateAsync(cleaned, read.ResourceVersion, cancellationToken))
            throw new InvalidOperationException("The trust bundle changed during cleanup; the next run resumes.");
        return RootRotatorResult.CleanedUp;
    }

    // A throwaway key: a retirement is verified, never used to authenticate anything. It lives as long
    // as cert-manager allows under its issuer, since its step stays published until the old root expires.
    private async Task<string> IssueRetirementAsync(int retiringGeneration, int activeGeneration, string uri, CancellationToken cancellationToken)
    {
        var name = RetirementRequestName(retiringGeneration);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName($"CN=harness-retire-g{retiringGeneration}"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(UriSan(uri));
        var csr = request.CreateSigningRequest();
        // An earlier run's request that cert-manager failed would never be issued.
        await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
        await api.CreateAsync(CertificateRequestCollection, CertificateRequestResource(
            name, csr, CompanionTrustView.RootIssuerName(activeGeneration), isCa: false, duration: options.RootDuration, usages: ["digital signature"]), cancellationToken);
        var pem = await WaitForRequestAsync(name, cancellationToken);
        using var leaf = CompanionCertificates.ParseChain(pem)[0];
        var certificate = leaf.ExportCertificatePem() + "\n";
        await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
        return certificate;
    }

    // The keys go last: cert-manager would recreate a Secret whose Certificate still exists, and a run
    // killed part-way resumes here. The admission policy holds this same line against a bug or a stolen
    // token, by the issuer of the server's certificate, which only the server can change. A refusal fails
    // the run with a message the Settings page shows, and the next daily run tries again.
    private async Task DeleteGenerationObjectsAsync(int generation, TrustBundleDocument document, CancellationToken cancellationToken)
    {
        if (generation >= document.ActiveGeneration || generation == document.TransitionGeneration)
            throw new InvalidOperationException(
                $"Refusing to delete generation {generation}: generation {document.ActiveGeneration} is active and {document.TransitionGeneration?.ToString() ?? "none"} is staged.");
        var rootName = CompanionTrustView.RootIssuerName(generation);
        var deviceCaName = generation == 1 ? HttpsAutomationSettings.DeviceCaName : DeviceCaName(generation);
        // Only generation 1's root is a Certificate. A later one is its Secret and its Issuer.
        string[] paths =
        [
            $"{IssuerCollection}/{CompanionTrustView.DeviceIssuerName(generation)}",
            $"{CertificateCollection}/{deviceCaName}",
            $"{IssuerCollection}/{rootName}",
            .. generation == 1 ? [$"{CertificateCollection}/{rootName}"] : Array.Empty<string>(),
            $"api/v1/{Namespaced}/secrets/{deviceCaName}",
            $"api/v1/{Namespaced}/secrets/{rootName}"
        ];
        foreach (var path in paths)
        {
            try
            {
                await api.DeleteAsync(path, cancellationToken);
            }
            catch (HttpRequestException exception)
            {
                throw new InvalidOperationException(
                    $"Cleanup is blocked: {path[(path.LastIndexOf('/', path.LastIndexOf('/') - 1) + 1)..]} of retired generation {generation} could not be deleted, and the next daily run tries again. {exception.Message}", exception);
            }
        }
    }

    // A failed Job is reported through the bundle, which the Settings page shows.
    internal async Task TryReportFailureAsync(Exception failure, CancellationToken cancellationToken)
    {
        try
        {
            var read = await _bundles.ReadAsync(cancellationToken);
            if (read is null) return;
            var reported = read.Document with
            {
                Rotator = new TrustBundleRotatorStatus(time.GetUtcNow(), "failed",
                    TextBounds.Truncate($"{failure.GetType().Name}: {failure.Message}", 500))
            };
            await _bundles.UpdateAsync(reported, read.ResourceVersion, cancellationToken);
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            await output.WriteLineAsync($"root rotator: could not report the failure: {exception.GetType().Name}");
        }
    }

    private string Namespaced => $"namespaces/{Uri.EscapeDataString(options.Namespace)}";
    private string SecretCollection => $"api/v1/{Namespaced}/secrets";
    private string CertificateCollection => $"apis/cert-manager.io/v1/{Namespaced}/certificates";
    private string IssuerCollection => $"apis/cert-manager.io/v1/{Namespaced}/issuers";
    private string CertificateRequestCollection => $"apis/cert-manager.io/v1/{Namespaced}/certificaterequests";

    private static X509Extension UriSan(string uri)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
            writer.WriteCharacterString(UniversalTagNumber.IA5String, uri, new Asn1Tag(TagClass.ContextSpecific, 6));
        return new X509Extension("2.5.29.17", writer.Encode(), false);
    }

    private static Dictionary<string, string> Labels() => new(StringComparer.Ordinal)
    {
        ["app.kubernetes.io/name"] = "harness",
        ["app.kubernetes.io/component"] = "trust",
        ["app.kubernetes.io/part-of"] = "harness",
        ["app.kubernetes.io/managed-by"] = "harness-root-rotator"
    };

    // Not a Certificate: nothing could carry a renewed root to devices, and the rotator starts a
    // transition long before this one expires. cert-manager's CA Issuer reads exactly these two keys.
    private object RootSecret(int generation, string certificatePem, string keyPem) => new
    {
        apiVersion = "v1",
        kind = "Secret",
        metadata = new { name = RootName(generation), @namespace = options.Namespace, labels = Labels() },
        type = "kubernetes.io/tls",
        data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tls.crt"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(certificatePem)),
            ["tls.key"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(keyPem))
        }
    };

    private object NewDeviceCa(int generation) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = new { name = DeviceCaName(generation), @namespace = options.Namespace, labels = Labels() },
        spec = new
        {
            isCA = true,
            commonName = $"Harness Device CA G{generation}",
            secretName = DeviceCaName(generation),
            duration = options.DeviceCaDuration,
            renewBefore = options.DeviceCaRenewBefore,
            revisionHistoryLimit = 1,
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Never" },
            usages = new[] { "cert sign", "crl sign", "digital signature" },
            issuerRef = new { name = RootName(generation), kind = "Issuer", group = "cert-manager.io" }
        }
    };

    private object CaIssuer(string name, string secretName) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Issuer",
        metadata = new { name, @namespace = options.Namespace, labels = Labels() },
        spec = new { ca = new { secretName } }
    };

    private object CertificateRequestResource(string name, byte[] csr, string issuer, bool isCa, string duration, string[] usages) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "CertificateRequest",
        metadata = new { name, @namespace = options.Namespace, labels = Labels() },
        spec = new
        {
            request = Convert.ToBase64String(Encoding.ASCII.GetBytes(CompanionCertificates.ToPem("CERTIFICATE REQUEST", csr))),
            issuerRef = new { name = issuer, kind = "Issuer", group = "cert-manager.io" },
            isCA = isCa,
            duration,
            usages
        }
    };
}
