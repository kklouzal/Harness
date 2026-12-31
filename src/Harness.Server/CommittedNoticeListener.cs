using Npgsql;

/// <summary>
/// One <c>LISTEN</c> connection for notices a database trigger sends with <c>pg_notify</c>. PostgreSQL delivers a
/// notice only when the sending transaction commits (nothing on rollback), so the listener acts exactly where an
/// explicit caller would act after its own commit, for writers that cannot know what the trigger did. A notice sent
/// while the connection is being replaced is lost; <see cref="Connected"/> runs each time a connection starts to
/// listen, for a listener whose subscribers must then catch up.
/// </summary>
internal abstract class CommittedNoticeListener(
    IConfiguration configuration, DatabaseInitializationReadiness readiness, ILogger logger, string channel, string subject)
    : BackgroundService
{
    // An idle wait this long probes the connection, so one that broke silently is replaced.
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected ILogger Logger => logger;

    /// <summary>Completes once the first <c>LISTEN</c> is in effect.</summary>
    internal Task Listening => _listening.Task;

    /// <summary>One committed notice. Runs on the connection's reader: it must not block or throw.</summary>
    protected abstract void Apply(string payload);

    /// <summary>A connection began to listen: notices sent before now were not received.</summary>
    protected virtual void Connected() { }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (true)
            {
                try { await ListenAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Listening for {Subject} failed; reconnecting.", subject);
                }
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        // Instance context: the notices carry identifiers only, and the connection reads no owner's rows. Not pooled: a
        // returned connection keeps its session (DatabaseConnections), and this one would go on listening for whoever takes it.
        await using var connection = await SystemDb.OpenAsync($"{_connectionString};Pooling=false", cancellationToken);
        connection.Notification += (_, notice) => Apply(notice.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {channel}", connection))
            await listen.ExecuteNonQueryAsync(cancellationToken);
        Connected();
        _listening.TrySetResult();
        while (true)
        {
            if (await connection.WaitAsync(ProbeInterval, cancellationToken)) continue;
            await using var probe = new NpgsqlCommand("SELECT 1", connection);
            await probe.ExecuteScalarAsync(cancellationToken);
        }
    }
}
