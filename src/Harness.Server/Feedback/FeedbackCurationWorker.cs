internal sealed class FeedbackCurationWakeSignal : CoalescingWakeSignal;

/// <summary>Whether curation can run now, as the Administrators' pages report it.</summary>
internal sealed record FeedbackCurationReadiness(ProviderConfig? Provider, bool Configured, bool Paused, string? Reason);

/// <summary>
/// Runs feedback curation (docs/design/feedback.md section 7.5): discretionary background work on the instance's Feedback
/// curation provider. With no provider set, nothing runs and jobs stay queued. Each pass acts as the earliest active
/// Administrator, makes due work visible (a triage per new submission, lapsed leases back to pending), then runs due jobs
/// one at a time, Administrator replies first. A provider outage defers a job without counting an attempt; any other
/// failure is retried with backoff and then left failed for an Administrator's Retry. When nothing else is queued, topics
/// whose members changed are rewritten (the idle-time refresh).
/// </summary>
internal sealed class FeedbackCurationWorker(
    FeedbackCurationStore store,
    FeedbackCurator curator,
    IProviderRegistryReader registry,
    ProviderAdapterCatalog adapters,
    DatabaseInitializationReadiness readiness,
    FeedbackCurationWakeSignal wake,
    ILogger<FeedbackCurationWorker> logger,
    TimeProvider? timeProvider = null,
    ProviderOutageTracker? outages = null) : BackgroundService
{
    internal static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(30);
    internal const int MaximumJobsPerPass = 20;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Feedback curation pass failed; it will be retried");
            }
            await wake.WaitAsync(PassInterval, clock, stoppingToken);
        }
    }

    /// <summary>The configured provider, if it can curate: enabled, conversation-capable, with deferred tool execution.</summary>
    internal static async Task<FeedbackCurationReadiness> ReadinessAsync(IProviderRegistryReader registry, ProviderAdapterCatalog adapters,
        ProviderOutageTracker? outages, Guid administrator, CancellationToken cancellationToken)
    {
        var provider = await registry.GetDefaultFeedbackCurationAsync(administrator, cancellationToken);
        if (provider is null) return new(null, false, false, "Curation not configured: choose a Feedback curation provider in Settings → Providers.");
        if (!provider.Enabled) return new(provider, false, false, $"The Feedback curation provider \"{provider.Name}\" is disabled.");
        if (!adapters.TryResolveCapability<IProviderChatCapability>(provider.Type, out _)
            || !adapters.GetDescriptor(provider.Type).Supports(ProviderPurpose.FeedbackCuration, provider.UseFor))
            return new(provider, false, false, $"The provider \"{provider.Name}\" cannot curate feedback.");
        if (outages?.IsDown(provider.Id) == true)
            return new(provider, true, true, $"Paused: the provider \"{provider.Name}\" is unreachable; curation resumes when it answers.");
        return new(provider, true, false, null);
    }

    /// <summary>One pass; the number of jobs run.</summary>
    internal async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        if (await store.ActingAdministratorAsync(cancellationToken) is not { } administrator) return 0;
        if (await ReadyProviderAsync(administrator, cancellationToken) is not { } provider) return 0;
        await store.EnqueueDueAsync(administrator, cancellationToken);
        var ran = 0;
        while (ran < MaximumJobsPerPass && await store.ClaimAsync(administrator, cancellationToken) is { } job)
        {
            ran++;
            if (!await RunJobAsync(administrator, provider, job, cancellationToken)) return ran;
            // A job can take minutes: one cleared, changed or gone down meanwhile gets no further feedback.
            if (await ReadyProviderAsync(administrator, cancellationToken) is not { } current) return ran;
            provider = current;
        }
        if (ran == 0 && !await store.HasPendingAsync(administrator, cancellationToken)
            && await store.EnqueueStaleRefreshesAsync(administrator, cancellationToken) > 0)
            wake.Signal();
        return ran;
    }

    private async Task<ProviderConfig?> ReadyProviderAsync(Guid administrator, CancellationToken cancellationToken) =>
        await ReadinessAsync(registry, adapters, outages, administrator, cancellationToken) is { Configured: true, Paused: false } ready ? ready.Provider : null;

    /// <summary>Runs one claimed job; false when the pass should stop (the provider is down or busy).</summary>
    internal async Task<bool> RunJobAsync(Guid administrator, ProviderConfig provider, FeedbackCurationJob job, CancellationToken cancellationToken)
    {
        try
        {
            var written = await curator.RunAsync(administrator, provider, job, cancellationToken);
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Feedback curation {Kind} job {JobId} {Outcome}", job.Kind, job.Id, written ? "completed" : "was withdrawn");
            return true;
        }
        catch (ProviderLoadDeferredException)
        {
            await store.DeferAsync(administrator, job, BackgroundProviderLoadGate.RecheckDelay, cancellationToken);
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown: back to pending at once rather than after the lease, without counting the attempt.
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await store.DeferAsync(administrator, job, TimeSpan.Zero, bounded.Token); }
            catch (Exception exception) when (exception is Npgsql.NpgsqlException or OperationCanceledException or TimeoutException) { }
            throw;
        }
        catch (Exception exception)
        {
            var message = exception switch
            {
                FeedbackCuratorException or TimeoutException or FeedbackCurationRetryException => exception.Message,
                ProviderUnavailableException or ProviderProtocolException => "The provider failed: " + TextBounds.BoundDiagnostic(exception.Message, 400),
                FeedbackValidationException => exception.Message,
                _ => $"Curation failed ({exception.GetType().Name}).",
            };
            var final = await store.FailAsync(administrator, job, message, cancellationToken);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Feedback curation {Kind} job {JobId} failed ({ExceptionType}){Final}", job.Kind, job.Id, exception.GetType().Name,
                    final ? "; it stays failed until an Administrator retries it" : "; it will be retried");
            return true;
        }
    }
}

/// <summary>
/// Whether a provider's address is outside the local network, for Settings' warning that feedback text and screenshots
/// would leave it (docs/design/feedback.md section 7.2). Harness had no such notion; the rule reuses web_fetch's private
/// network ranges: local is an address literal that is loopback, RFC 1918, CGNAT, IPv6 unique-local or link-local, or a
/// host name that cannot be public: localhost, a single label (a cluster Service or LAN name), or a reserved local suffix
/// (.local, .lan, .internal, .home.arpa, .localhost, .svc, .cluster.local). Every other name counts as remote, since it may
/// resolve anywhere; a provider without an address is a hosted service.
/// </summary>
internal static class FeedbackCurationProvider
{
    private static readonly string[] LocalSuffixes = [".local", ".lan", ".internal", ".home.arpa", ".localhost", ".svc", ".cluster.local"];

    internal static bool LeavesNetwork(string? baseUrl)
    {
        if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var url) || url.IdnHost.Length == 0) return true;
        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address))
            return !(WebFetchAddressPolicy.IsPrivateNetwork(address) || address.IsIPv6LinkLocal
                || address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.GetAddressBytes() is [169, 254, ..]);
        return !(host == "localhost" || !host.Contains('.') || LocalSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)));
    }
}
