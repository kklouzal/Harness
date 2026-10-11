using Npgsql;

internal sealed class SubagentWorker(SubagentStore store, DatabaseInitializationReadiness database,
    RuntimeRecoveryReadiness runtime, ILogger<SubagentWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await database.WaitAsync(stoppingToken);
            await runtime.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await store.ReconcileAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException { IsTransient: true } or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Subagent reconciliation storage is unavailable; durable results remain pending");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

// Bind once per child run, so every admission/recount uses the same tools as
// execution without adding tool-policy arguments to the compaction pipeline.
internal sealed class SubagentPromptMetrics(IProviderPromptMetricsCapability inner) : IProviderPromptMetricsCapability
{
    public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken token) =>
        inner.GetModelSupportAsync(provider, token);
    public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
        inner.GetMetadataAsync(provider, token);
    public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
        inner.GetOrchestrationMetadataAsync(provider, token);
    public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice choice, CancellationToken token) =>
        inner.CountPromptTokensAsync(provider, messages, choice, HarnessToolCatalog.ChildTools, token);
    public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools,
        HarnessPromptMeasurementOptions options, CancellationToken token) =>
        inner.CountPromptTokensAsync(provider, messages, choice, HarnessToolCatalog.ChildTools, options, token);
    public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        CancellationToken token) => inner.CountPlainPromptTokensAsync(provider, messages, token);
    public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions options, CancellationToken token) => inner.CountPlainPromptTokensAsync(provider, messages, options, token);
}
