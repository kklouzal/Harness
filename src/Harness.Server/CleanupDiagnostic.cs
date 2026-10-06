using Npgsql;

internal static class CleanupDiagnostic
{
    internal static async Task<bool> TryPersistAsync(Func<CancellationToken, Task> persist,
        Guid runId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await persist(cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is NpgsqlException { IsTransient: true }
            or TimeoutException || exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            // Quarantine remains authoritative even when the optional diagnostic
            // cannot be stored. Configuration/programming faults are not suppressed.
            if (logger.IsEnabled(LogLevel.Error)) logger.LogError(exception, "Could not persist foreground cleanup diagnostic for run {RunId}; conversation remains quarantined", runId);
            return false;
        }
    }
}
