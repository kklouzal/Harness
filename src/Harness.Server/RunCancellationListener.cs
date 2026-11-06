using System.Text.Json;
using Npgsql;

/// <summary>
/// Run cancellations committed inside another writer's transaction. A source correction retires a learned skill from a
/// trigger (invalidate_corrected_skills), whichever writer changed its evidence: a channel edit, a tool row, an exec
/// job's learning evidence. The withdrawal trigger (withdraw_skill_contexts) then cancels the runs that retain the skill,
/// in the owner's other conversations too, and none of those writers knows which. The trigger announces each with
/// <c>pg_notify</c>, which PostgreSQL delivers only when that transaction commits; this listener then does what an
/// explicit cancellation does after its commit (FeatureEndpoints.CancelRunAsync): it stops a started run in process and
/// refreshes the conversation's open streams. A notice sent while the connection is being replaced is lost: that run
/// then stops at its next durable write, as every such run did before.
/// </summary>
internal sealed class RunCancellationListener(
    IConfiguration configuration, DatabaseInitializationReadiness readiness, RunCancellationCoordinator cancellations,
    AssistantDeltaBroadcaster broadcaster, ILogger<RunCancellationListener> logger) : BackgroundService
{
    internal const string Channel = "harness_run_cancelled";
    // An idle wait this long probes the connection, so one that broke silently is replaced.
    internal static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the first <c>LISTEN</c> is in effect.</summary>
    internal Task Listening => _listening.Task;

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
                        logger.LogWarning(exception, "Listening for trigger-committed run cancellations failed; reconnecting.");
                }
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        // Instance context: the notices carry identifiers only, and the connection reads no owner's rows.
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        connection.Notification += (_, notice) => Apply(notice.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {Channel}", connection))
            await listen.ExecuteNonQueryAsync(cancellationToken);
        _listening.TrySetResult();
        while (true)
        {
            if (await connection.WaitAsync(ProbeInterval, cancellationToken)) continue;
            await using var probe = new NpgsqlCommand("SELECT 1", connection);
            await probe.ExecuteScalarAsync(cancellationToken);
        }
    }

    private void Apply(string payload)
    {
        Cancellation? cancellation = null;
        try { cancellation = JsonSerializer.Deserialize<Cancellation>(payload, Json); }
        catch (JsonException) { }
        if (cancellation is not { Run: var run, Owner: var owner, Conversation: var conversation }
            || run == Guid.Empty || owner == Guid.Empty || conversation == Guid.Empty)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError("Ignored a malformed run cancellation notice of {Length} characters.", payload.Length);
            return;
        }
        if (cancellation.Started) cancellations.Cancel(run);
        broadcaster.NotifyDurableStateChanged(owner, conversation);
        broadcaster.Complete(owner, conversation, run);
    }

    private sealed record Cancellation(Guid Run, Guid Owner, Guid Conversation, bool Started);
}
