internal sealed record EbayAvailability(string State, DateTimeOffset? CheckedAt, string? Detail, DateTimeOffset? RetryAt);
internal sealed record EbaySettingsResponse(EbaySettingsView Settings, EbayAvailability Availability);

// Runs ebay_search and the Settings operations (docs/ebay.md). One call makes at most one Browse request (plus a token mint,
// and one more request after eBay rejects a token), within a 20-second deadline and a bounded number of waiting calls.
// Results are not cached: prices, bids and stock change, and the daily allowance is generous for one household. After eBay
// reports its limit, calls fail locally until retry_at instead of spending more refusals.
internal sealed class EbayService(EbaySettingsStore store, EbayClient client, TimeProvider clock)
{
    internal const int MaximumWaiting = 16;
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(20);
    private readonly object sync = new();
    private int waiting;
    // The last observed outcome of an admitted request for one saved revision; reset by a save or a restart.
    private (Guid Revision, EbayAvailability Status)? observed;
    // eBay's reported window, kept on monotonic time (a wall-clock step neither extends nor shortens it); RetryAt is for display.
    // It belongs to the keyset that met it: a request still under way when the keyset is replaced says nothing about the new one.
    private (string ClientId, long Until, DateTimeOffset RetryAt)? blocked;

    internal async Task<EbaySettingsResponse> SettingsAsync(CancellationToken cancellationToken) =>
        Public((await store.ReadAsync(decrypt: false, cancellationToken)));

    internal async Task<EbaySettingsResponse> UpdateAsync(Guid actor, EbaySettingsUpdate update, CancellationToken cancellationToken)
    {
        var saved = await store.UpdateAsync(actor, update, () =>
        {
            // eBay's limit belongs to the keyset: a save that keeps it (the switch, the marketplace) keeps its window, so a
            // save cannot be used to spend more refusals; a replaced or removed keyset starts without one.
            lock (sync) { observed = null; if (update.CredentialAction != "keep") blocked = null; }
            client.Invalidate();
        }, cancellationToken);
        return new(saved, Unobserved(saved.SecretConfigured, saved.Enabled));
    }

    /// <summary>The Settings test: a new token and a one-result search with the saved keyset, enabled or not.</summary>
    internal async Task<EbaySettingsResponse> TestAsync(Guid revision, CancellationToken cancellationToken)
    {
        await RunAsync(revision, async (credentials, token) => { await client.TestAsync(credentials, token); return true; }, cancellationToken);
        return Public(await store.ReadAsync(decrypt: false, cancellationToken));
    }

    internal Task<string> ExecuteAsync(EbayTool.Arguments arguments, CancellationToken cancellationToken) =>
        RunAsync(null, async (credentials, token) => arguments.ItemId is { } itemId
            ? EbayResults.Serialize(await client.GetItemAsync(credentials, itemId, token))
            : EbayResults.Serialize(await client.SearchAsync(credentials, arguments, token)), cancellationToken);

    private async Task<T> RunAsync<T>(Guid? testRevision, Func<EbayCredentials, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref waiting) > MaximumWaiting)
        {
            Interlocked.Decrement(ref waiting);
            throw new EbayException("busy", "Too many eBay requests are waiting. Let the current ones finish before making another.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(OperationTimeout);
        EbayConfiguration? configuration = null;
        var admitted = false;
        try
        {
            configuration = await store.ReadAsync(decrypt: true, deadline.Token);
            if (testRevision is { } expected && expected != configuration.Revision)
                throw new EbayException("settings_changed", "eBay settings changed since they were loaded. Reload, then test again.");
            if (configuration.Credentials is null)
                throw new EbayException("not_configured", "ebay_search is not configured. An Administrator must save an eBay keyset in Settings → eBay; agents cannot provide one.");
            if (!configuration.Enabled && testRevision is null)
                throw new EbayException("disabled", "ebay_search is disabled. An Administrator can enable it in Settings → eBay; do not repeat this call while it is disabled.");
            lock (sync)
                if (blocked is { } window && window.ClientId == configuration.Credentials.ClientId && clock.GetTimestamp() < window.Until)
                    throw new EbayException("rate_limited", "eBay's call limit for this keyset is used up for now. Wait until retry_at; do not repeat the call.", window.RetryAt);
            admitted = true;
            var result = await operation(configuration.Credentials, deadline.Token);
            Observe(configuration.Revision, new("available", clock.GetUtcNow(),
                testRevision is null ? "A request succeeded with the saved keyset." : "The test obtained a token and searched successfully.", null));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw Record(configuration, admitted, new EbayException("timeout", "eBay did not answer within 20 seconds. No listings were obtained."));
        }
        catch (OperationCanceledException)
        {
            // A transport cancellation (such as the connect timeout) that cancelled neither token is a failed call, not a stop.
            throw Record(configuration, admitted, new EbayException("transport_unavailable", "eBay could not be reached. No listings were obtained."));
        }
        catch (EbayException failure)
        {
            if (failure.Code == "rate_limited" && admitted && failure.RetryAt is { } retryAt)
            {
                var wait = retryAt - clock.GetUtcNow();
                lock (sync) blocked = (configuration!.Credentials!.ClientId, clock.GetTimestamp() + (long)(Math.Max(0, wait.TotalSeconds) * clock.TimestampFrequency), retryAt);
            }
            throw Record(configuration, admitted, failure);
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException)
        {
            // Never the transport's message: it can carry the request URI.
            throw Record(configuration, admitted, new EbayException("transport_unavailable", "eBay could not be reached. No listings were obtained."));
        }
        finally { Interlocked.Decrement(ref waiting); }
    }

    // Only admitted requests change the observed status: a local refusal says nothing about eBay, and a refusal of one
    // request's content (an unknown item, a search too broad) says nothing about the keyset or the service.
    private static readonly string[] RequestOutcomes = ["not_found", "item_unavailable", "request_rejected", "result_too_large"];
    private EbayException Record(EbayConfiguration? configuration, bool admitted, EbayException failure)
    {
        if (admitted && configuration is not null && !RequestOutcomes.Contains(failure.Code))
            Observe(configuration.Revision, new(failure.Code, clock.GetUtcNow(), failure.Message, failure.RetryAt));
        return failure;
    }

    private void Observe(Guid revision, EbayAvailability status) { lock (sync) observed = (revision, status); }

    private EbaySettingsResponse Public(EbayConfiguration configuration)
    {
        lock (sync)
            return new(configuration.Public(), observed is { } seen && seen.Revision == configuration.Revision ? seen.Status
                : Unobserved(configuration.Credentials is not null, configuration.Enabled));
    }

    private static EbayAvailability Unobserved(bool configured, bool enabled) =>
        new(!configured ? "unconfigured" : enabled ? "configured" : "disabled", null, null, null);
}
