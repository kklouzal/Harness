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
