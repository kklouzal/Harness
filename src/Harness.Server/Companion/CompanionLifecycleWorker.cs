using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Npgsql;

// The server's half of trust lifecycle: creates the generation-1 bundle, follows the bundle into
// memory and PostgreSQL, runs staging's cutover at its scheduled date (specification section 10.3),
// retires old companion hostnames, and keeps device-issuance state bounded. The root rotator owns
// everything that needs a root key; the server never can. This is instance infrastructure with no
// account of its own: it reads the instance record and the device store's cross-owner counts, and it
// works on each owner's records as that owner (multi-user specification 8.2 and 15.1).
internal sealed class CompanionLifecycleWorker(
    HttpsAutomationSettings settings,
    CompanionTrustBundleClient bundles,
    CompanionTrustView trust,
    CompanionInstanceStore instances,
    CompanionDeviceStore devices,
    ICompanionCertificateSigner signer,
    IHttpsAutomation automation,
    DatabaseInitializationReadiness readiness,
    TimeProvider time,
    ILogger<CompanionLifecycleWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan CutoverDeadline = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan CutoverRetryInterval = TimeSpan.FromHours(1);
    private bool _hostnameBackfilled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        // Without cert-manager there is no device to manage (specification section 1.3).
        if (!settings.Enabled) return;
        using var timer = new PeriodicTimer(TickInterval, time);
        do
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested && IsExpected(exception))
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Companion lifecycle tick failed; it will retry");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static bool IsExpected(Exception exception) =>
        exception is HttpRequestException or IOException or InvalidDataException or JsonException or NpgsqlException
            or CryptographicException or TimeoutException or OperationCanceledException or FormatException
            or HttpsAutomationUnavailableException or InvalidOperationException;

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (trust.Document is null && instance.TrustDocument is { } saved)
        {
            try { trust.Publish(TrustBundleDocument.Parse(saved)); }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
            {
                logger.LogWarning(exception, "The persisted trust document is unusable; waiting for the bundle");
            }
        }
        await BackfillHostnameAsync(cancellationToken);

        var read = await bundles.ReadAsync(cancellationToken);
        if (read is null)
        {
            instance = await instances.GetInstanceAsync(cancellationToken);
            await TryCreateBundleAsync(instance, cancellationToken);
        }
        else
        {
            instance = await AdoptBundleAsync(read.Document, instance, cancellationToken);
            await ReconcileTransitionAsync(read, instance, cancellationToken);
        }
        await ReconcileCompanionHostnameAsync(cancellationToken);
        await CleanUpAsync(cancellationToken);
    }

    // PostgreSQL holds the hostname the origin gate needs; startup repairs it from the Certificate.
    private async Task BackfillHostnameAsync(CancellationToken cancellationToken)
    {
        if (_hostnameBackfilled) return;
        var status = await automation.GetStatusAsync(cancellationToken);
        await instances.SetManagedHostnameAsync(status.Hostname, cancellationToken);
        _hostnameBackfilled = true;
    }

    // Generation 1: the two public certificates the kubelet projected into this Pod. Waits until the
    // device CA exists, which happens after the first hostname is saved in Settings.
    private async Task TryCreateBundleAsync(CompanionInstance instance, CancellationToken cancellationToken)
    {
        var rootPem = ReadProjectedCertificate(settings.PublicCaCertificatePath);
        var deviceCaPem = ReadProjectedCertificate(settings.PublicDeviceCaCertificatePath);
        if (rootPem is null || deviceCaPem is null) return;
        var document = new TrustBundleDocument(
            TrustBundleDocument.CurrentSchema, instance.InstanceId, 1, "stable", null, null, null, null, null,
            [new TrustBundleGeneration(1, rootPem, deviceCaPem, null, null)]);
        if (await bundles.CreateAsync(document, cancellationToken))
        {
            if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation("Created the trust bundle for generation 1");
        }
    }

    private static string? ReadProjectedCertificate(string path)
    {
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        KubernetesHttpsAutomation.ValidatePublicCaCertificate(bytes);
        return Encoding.ASCII.GetString(bytes);
    }

    private async Task<CompanionInstance> AdoptBundleAsync(TrustBundleDocument document, CompanionInstance instance, CancellationToken cancellationToken)
    {
        if (document.InstanceId != instance.InstanceId)
        {
            // The bundle outlives a replaced database. Cross-certificates name its instance, so with
            // no registrations to protect, the instance follows it; otherwise a person decides.
            if (await devices.CountRegisteredAcrossOwnersAsync(cancellationToken) != 0)
                throw new InvalidDataException(
                    $"The trust bundle belongs to instance {document.InstanceId}, not this database's {instance.InstanceId}. Follow the restore runbook.");
            await instances.SetInstanceIdAsync(document.InstanceId, cancellationToken);
            instance = await instances.GetInstanceAsync(cancellationToken);
        }
        var serialized = document.Serialize();
        if (trust.Document is null || trust.Document.Serialize() != serialized) trust.Publish(document);
        if (instance.TrustDocument != serialized)
        {
            await instances.SaveTrustDocumentAsync(serialized, document.ActiveGeneration, document.Phase,
                document.TransitionGeneration, document.StartedAt, document.CutoverAt, document.Failure, cancellationToken);
            instance = await instances.GetInstanceAsync(cancellationToken);
        }
        return instance;
    }

    private async Task ReconcileTransitionAsync(TrustBundleRead read, CompanionInstance instance, CancellationToken cancellationToken)
    {
        var document = read.Document;
        // A crash or database failure after the bundle recorded a cutover and before this was cleared. Left
        // open, it would freeze the recorded generation, and the next rotation would skip moving its
        // leaves and judge them by stale revisions.
        if (instance.CutoverAttemptStartedAt is not null && document.Phase is not ("staging" or "blocked"))
        {
            await instances.FinishCutoverAttemptAsync(document.ActiveGeneration, null, cancellationToken);
            return;
        }
        if (document.Phase is not ("staging" or "blocked") || document.TransitionGeneration is not { } next
            || document.CutoverAt is not { } cutoverAt || time.GetUtcNow() < cutoverAt) return;
        var staged = document.Generation(next);
        if (staged is not { DeviceCaPem: not null, CrossPem: not null } || next <= document.ActiveGeneration)
        {
            await BlockAsync(read, "The staged generation is incomplete; waiting for the rotator.", cancellationToken);
            return;
        }

        var now = time.GetUtcNow();
        if (instance.CutoverAttemptStartedAt is not { } started)
        {
            if (instance.CutoverRetryAt is { } retry && now < retry) return;
            var web = await ReadLeafAsync(HttpsAutomationSettings.CertificateName, cancellationToken);
            var companion = await ReadLeafAsync(HttpsAutomationSettings.CompanionCertificateName, cancellationToken);
            await instances.BeginCutoverAttemptAsync(next, now, web.Revision, companion.Revision, cancellationToken);
            await LeafIssuers.ApplyLeafIssuersAsync(next, cancellationToken);
            if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation("Cutover to trust generation {Generation} started", next);
            return;
        }

        var webLeaf = await ReadLeafAsync(HttpsAutomationSettings.CertificateName, cancellationToken);
        var companionLeaf = await ReadLeafAsync(HttpsAutomationSettings.CompanionCertificateName, cancellationToken);
        if (LeafMoved(webLeaf, instance.CutoverWebRevision) && LeafMoved(companionLeaf, instance.CutoverCompanionRevision))
        {
            var completed = document with { ActiveGeneration = next, Phase = "cutover", Failure = null };
            if (await bundles.UpdateAsync(completed, read.ResourceVersion, cancellationToken))
            {
                trust.Publish(completed);
                await instances.FinishCutoverAttemptAsync(next, null, cancellationToken);
                if (logger.IsEnabled(LogLevel.Information)) logger.LogInformation("Cutover to trust generation {Generation} finished", next);
            }
            return;
        }
        if (now - started >= CutoverDeadline)
            await RestoreAfterFailedCutoverAsync(read, cancellationToken);
    }

    // A leaf that does not exist has nothing to move; one that does must have a new revision.
    private static bool LeafMoved((long? Revision, bool Ready, bool Exists) leaf, long? revisionBefore) =>
        !leaf.Exists || (leaf.Ready && (revisionBefore is null || leaf.Revision > revisionBefore));

    private KubernetesHttpsAutomation LeafIssuers => automation as KubernetesHttpsAutomation
        ?? throw new InvalidOperationException("Root transitions require the Kubernetes HTTPS automation.");

    private Task<(long? Revision, bool Ready, bool Exists)> ReadLeafAsync(string name, CancellationToken cancellationToken) =>
        LeafIssuers.ReadLeafAsync(name, cancellationToken);

    // Never deletes old trust before a usable replacement is active: the issuerRef and active
    // generation return, the current chain keeps serving, and the attempt repeats later.
    private async Task RestoreAfterFailedCutoverAsync(TrustBundleRead read, CancellationToken cancellationToken)
    {
        var active = read.Document.ActiveGeneration;
        await LeafIssuers.ApplyLeafIssuersAsync(active, cancellationToken);
        await instances.FinishCutoverAttemptAsync(active, time.GetUtcNow() + CutoverRetryInterval, cancellationToken);
        // Again: a PUT /api/https between those two read the attempt's generation as still current.
        await LeafIssuers.ApplyLeafIssuersAsync(active, cancellationToken);
        await BlockAsync(read, "A new server certificate could not be issued from the new root. The current chain keeps serving; the cutover will be retried.", cancellationToken);
        logger.LogError("Cutover to trust generation {Generation} is blocked; restored generation {Active}", read.Document.TransitionGeneration, active);
    }

    private async Task BlockAsync(TrustBundleRead read, string failure, CancellationToken cancellationToken)
    {
        var blocked = read.Document with { Phase = "blocked", Failure = TextBounds.Truncate(failure, 2000) };
        if (blocked.Serialize() == read.Document.Serialize()) return;
        if (await bundles.UpdateAsync(blocked, read.ResourceVersion, cancellationToken)) trust.Publish(blocked);
    }

    private async Task ReconcileCompanionHostnameAsync(CancellationToken cancellationToken)
    {
        var instance = await instances.GetInstanceAsync(cancellationToken);
        if (instance.CompanionPreviousHostname is null || instance.CompanionUrl is not { } url) return;
        var overlapEnded = instance.CompanionHostnameChangedAt is { } changed
            && time.GetUtcNow() - changed >= HttpsAutomationSettings.CompanionHostnameOverlap;
        if (overlapEnded || await devices.CountActiveWithoutUrlAckAcrossOwnersAsync(url, cancellationToken) == 0)
            await LeafIssuers.RemovePreviousCompanionHostnameAsync(cancellationToken);
    }

    private async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var owner in await devices.ListOwnersDueForMaintenanceAsync(now, cancellationToken))
        {
            await devices.RunMaintenanceAsync(owner, now, cancellationToken);
            foreach (var (operationId, requestName) in await devices.ListUndeletedRequestsAsync(owner, cancellationToken))
            {
                await signer.DeleteAsync(requestName, cancellationToken);
                await devices.MarkRequestDeletedAsync(owner, operationId, now, cancellationToken);
            }
        }
    }
}
