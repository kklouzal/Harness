using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

// The root rotator (specification section 10.3): the one automated process that can obtain a new
// root's key. It runs as its own CronJob and ServiceAccount, reads no server configuration, takes
// no input from the server beyond the public bundle, and every step is idempotent, so a failed run
// resumes on the next. It reads only a new root's key, for the cross-certificate request, and the
// current root signs through cert-manager. Its static Role cannot tell those apart after a cutover.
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
    internal const string BootstrapIssuer = HttpsAutomationSettings.BootstrapIssuerName;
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

        if (document.ActiveGeneration > 1 && document.Phase is "cutover" or "cleanup")
            return await RunCleanupAsync(read, now, cancellationToken);
        if (document.Phase is "staging" or "blocked" && document.TransitionGeneration is { } running
            && document.Generation(running) is { CrossPem: not null, DeviceCaPem: not null })
            return RootRotatorResult.StageInProgress;

        using var active = X509Certificate2.CreateFromPem(document.Active.RootPem);
        var expiry = new DateTimeOffset(active.NotAfter.ToUniversalTime());
        if (!options.RotateNow && now < expiry - options.StartBeforeExpiry) return RootRotatorResult.NothingDue;

        var generation = document.TransitionGeneration ?? document.ActiveGeneration + 1;
        if (generation > TrustBundleDocument.MaximumGeneration)
            throw new InvalidOperationException("No further root generation is provisioned for the rotator.");
        return await StageAsync(read, generation, active, expiry, now, cancellationToken);
    }

    // Steps 1 to 4 of "A transition". Everything created has a fixed name, so a rerun finds it.
    private async Task<RootRotatorResult> StageAsync(
        TrustBundleRead read, int generation, X509Certificate2 activeRoot, DateTimeOffset activeExpiry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var document = read.Document;
        var activeIssuer = CompanionTrustView.RootIssuerName(document.ActiveGeneration);

        // Step 1: the new self-signed root and its Issuer.
        await api.CreateAsync(CertificateCollection, NewRootCertificate(generation), cancellationToken);
        await api.CreateAsync(IssuerCollection, CaIssuer(RootName(generation), RootName(generation)), cancellationToken);
        var (rootPem, keyPem) = await WaitForRootSecretAsync(generation, cancellationToken);

        // Step 2: the new key in memory only, a CSR with it, signed by the current root.
        string crossPem;
        using (var newRoot = X509Certificate2.CreateFromPem(rootPem))
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(keyPem);
            var uri = CrossCertificateUri(document.InstanceId, generation);
            crossPem = await IssueCrossCertificateAsync(generation, newRoot, key, uri, activeIssuer, activeRoot, cancellationToken);
        }

        // Step 3: the new device CA and its Issuer.
        await api.CreateAsync(CertificateCollection, NewDeviceCa(generation), cancellationToken);
        await api.CreateAsync(IssuerCollection, CaIssuer(DeviceIssuerName(generation), DeviceCaName(generation)), cancellationToken);
        var deviceCaPem = await WaitForDeviceCaAsync(generation, rootPem, cancellationToken);

        // Step 4: publish. The server's reconciler runs staging and cutover from here.
        var cutoverAt = now + options.StageWindow;
        var cleanupAt = cutoverAt + options.CleanupAfterCutover;
        if (cleanupAt > activeExpiry) cleanupAt = activeExpiry;
        var staged = document with
        {
            Phase = "staging",
            TransitionGeneration = generation,
            StartedAt = document.StartedAt ?? now,
            CutoverAt = document.CutoverAt ?? cutoverAt,
            CleanupAt = document.CleanupAt ?? cleanupAt,
            Failure = null,
            Generations = document.Generations.Where(item => item.Generation != generation)
                .Append(new TrustBundleGeneration(generation, rootPem, deviceCaPem, crossPem, null))
                .OrderBy(item => item.Generation).ToArray(),
            Rotator = new TrustBundleRotatorStatus(now, "staged", null)
        };
        if (!await _bundles.UpdateAsync(staged, read.ResourceVersion, cancellationToken))
            throw new InvalidOperationException("The trust bundle changed during the transition; the next run resumes.");
        return RootRotatorResult.Staged;
    }

    private async Task<(string RootPem, string KeyPem)> WaitForRootSecretAsync(int generation, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var path = $"{Namespaced}/secrets/{RootName(generation)}";
        while (true)
        {
            using var secret = await api.GetAsync($"api/v1/{path}", cancellationToken);
            if (secret is not null && secret.RootElement.TryGetProperty("data", out var data)
                && data.TryGetProperty("tls.crt", out var certificate) && data.TryGetProperty("tls.key", out var key)
                && certificate.GetString() is { Length: > 0 } encodedCertificate && key.GetString() is { Length: > 0 } encodedKey)
                return (Encoding.ASCII.GetString(Convert.FromBase64String(encodedCertificate)),
                    Encoding.ASCII.GetString(Convert.FromBase64String(encodedKey)));
            await WaitStepAsync(started, $"the Secret of root generation {generation}", cancellationToken);
        }
    }

    private async Task<string> IssueCrossCertificateAsync(
        int generation, X509Certificate2 newRoot, ECDsa key, string uri, string activeIssuer, X509Certificate2 activeRoot, CancellationToken cancellationToken)
    {
        var name = CrossRequestName(generation);
        var request = new CertificateRequest(newRoot.SubjectName, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(UriSan(uri));
        var csr = request.CreateSigningRequest();
        await api.CreateAsync(CertificateRequestCollection, CertificateRequestResource(name, csr, activeIssuer, isCa: true,
            duration: options.RootDuration, usages: ["cert sign", "crl sign", "digital signature"]), cancellationToken);
        var pem = await WaitForRequestAsync(name, cancellationToken);
        using var cross = X509Certificate2.CreateFromPem(pem);
        if (!cross.SubjectName.RawData.AsSpan().SequenceEqual(newRoot.SubjectName.RawData)
            || !cross.PublicKey.EncodedKeyValue.RawData.AsSpan().SequenceEqual(newRoot.PublicKey.EncodedKeyValue.RawData)
            || !CompanionCertificates.IsCertificateAuthority(cross)
            || !CompanionCertificates.IsSignedBy(cross, activeRoot.GetECDsaPublicKey()!))
        {
            // A request left by an older run for another key cannot be used; the next run recreates it.
            await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
            throw new InvalidDataException("cert-manager returned a cross-certificate that does not match the new root.");
        }
        var certificate = cross.ExportCertificatePem() + "\n";
        await api.DeleteAsync($"{CertificateRequestCollection}/{name}", cancellationToken);
        return certificate;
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
    private async Task<RootRotatorResult> RunCleanupAsync(TrustBundleRead read, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var document = read.Document;
        if (document.CleanupAt is not { } cleanupAt || now < cleanupAt) return RootRotatorResult.NothingDue;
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

    // A throwaway key: a retirement is verified, never used to authenticate anything.
    private async Task<string> IssueRetirementAsync(int retiringGeneration, int activeGeneration, string uri, CancellationToken cancellationToken)
    {
        var name = RetirementRequestName(retiringGeneration);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName($"CN=harness-retire-g{retiringGeneration}"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(UriSan(uri));
        var csr = request.CreateSigningRequest();
        await api.CreateAsync(CertificateRequestCollection, CertificateRequestResource(
            name, csr, CompanionTrustView.RootIssuerName(activeGeneration), isCa: false, duration: "8760h", usages: ["digital signature"]), cancellationToken);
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
        string[] paths =
        [
            $"{IssuerCollection}/{CompanionTrustView.DeviceIssuerName(generation)}",
            $"{CertificateCollection}/{deviceCaName}",
            $"{IssuerCollection}/{rootName}",
            $"{CertificateCollection}/{rootName}",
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

    private object NewRootCertificate(int generation) => new
    {
        apiVersion = "cert-manager.io/v1",
        kind = "Certificate",
        metadata = new { name = RootName(generation), @namespace = options.Namespace, labels = Labels() },
        spec = new
        {
            isCA = true,
            commonName = $"Harness Local CA G{generation}",
            secretName = RootName(generation),
            duration = options.RootDuration,
            renewBefore = "2280h",
            revisionHistoryLimit = 1,
            privateKey = new { algorithm = "ECDSA", size = 256, rotationPolicy = "Never" },
            usages = new[] { "cert sign", "crl sign", "digital signature" },
            issuerRef = new { name = BootstrapIssuer, kind = "Issuer", group = "cert-manager.io" }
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
