internal sealed class RunCancellationCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;

    // Told about a cancellation for a run that no worker currently executes: a run paused for its provider
    // (RunProviderPauses), whose end has no worker to observe it.
    internal Action<Guid>? UnregisteredCancellation { get; set; }

    internal Registration Register(Guid runId, CancellationToken hostToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(runId, out var entry))
            {
                entry = new Entry();
                _entries.Add(runId, entry);
            }

            var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, entry.Source.Token);
            entry.RegistrationCount++;
            return new Registration(this, runId, entry, linked);
        }
    }

    internal void Cancel(Guid runId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (_disposed) return;
            _entries.TryGetValue(runId, out entry);
        }
        if (entry is null) UnregisteredCancellation?.Invoke(runId);
        else entry.Source.Cancel();
    }

    private void Complete(Guid runId, Entry entry)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(runId, out var current) || !ReferenceEquals(current, entry)) return;

            entry.RegistrationCount--;
            if (entry.RegistrationCount == 0)
            {
                _entries.Remove(runId);
                entry.Source.Dispose();
            }
        }
    }

    internal int EntryCount
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    public void Dispose()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            entries = [.. _entries.Values];
            _entries.Clear();
        }
        foreach (var entry in entries) entry.Source.Dispose();
    }

    internal sealed class Entry
    {
        internal OwnedCancellationSignal Source { get; } = new();
        internal int RegistrationCount { get; set; }
    }

    internal sealed class Registration : IDisposable
    {
        private readonly RunCancellationCoordinator _owner;
        private readonly Guid _runId;
        private readonly Entry _entry;
        private readonly CancellationTokenSource _linked;
        private int _disposed;

        internal Registration(RunCancellationCoordinator owner, Guid runId, Entry entry, CancellationTokenSource linked)
        {
            _owner = owner;
            _runId = runId;
            _entry = entry;
            _linked = linked;
        }

        internal CancellationToken Token => _linked.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _linked.Dispose();
            _owner.Complete(_runId, _entry);
        }
    }
}

internal sealed record RunCancellationMutation(
    Guid RunId,
    Guid OwnerUserId,
    Guid ConversationId,
    DateTime? StartedAt);

// The Web and channel control surfaces share this exact durable transition.
// Caller-specific authorization, response shaping, and notifications stay outside.
internal static class RunCancellationPersistence
{
    internal static async Task<RunCancellationMutation?> CancelInTransactionAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken,
        bool suppressAutonomousWakes = false,
        string? reason = null)
    {
        const string cancelRunSql = """
            WITH cancelled AS (
                UPDATE runs
                SET status = 'cancelled',
                    completed_at = GREATEST(
                        clock_timestamp(), COALESCE(started_at, created_at)),
                    error = @reason
                WHERE id = @id AND owner_user_id = @owner_user_id
                  AND status IN ('queued', 'running')
                RETURNING id, owner_user_id, conversation_id, started_at, execution_scope_id
            ), reset_continuation AS (
                UPDATE execution_scopes c
                SET provider_continuation_id = NULL,
                    provider_continuation_fingerprint = NULL,
                    autonomous_epoch = c.autonomous_epoch + CASE WHEN @suppress_wakes THEN 1 ELSE 0 END
                FROM cancelled
                WHERE c.id = cancelled.execution_scope_id
                  AND c.owner_user_id = cancelled.owner_user_id
            )
            SELECT id, owner_user_id, conversation_id, started_at FROM cancelled;
            """;
        const string cancelToolsSql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(
                    clock_timestamp(), COALESCE(started_at, requested_at)),
                error = CASE status
                    WHEN 'pending' THEN 'Run was cancelled before this tool began.'
                    ELSE 'Run was cancelled while this tool was executing.'
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE status
                        WHEN 'pending' THEN 'Run was cancelled before this tool began.'
                        ELSE 'Run was cancelled while this tool was executing.'
                    END)::text
                END
            WHERE run_id = @id AND owner_user_id = @owner_user_id
              AND status IN ('pending', 'running');
            """;

        RunCancellationMutation? mutation = null;
        await using (var cancelRun = new Npgsql.NpgsqlCommand(
            cancelRunSql, connection, transaction))
        {
            cancelRun.Parameters.AddWithValue("id", runId);
            cancelRun.Parameters.AddWithValue("suppress_wakes", suppressAutonomousWakes);
            // Why the run stopped, when nobody asked for that run to stop (a deleted skill); shown with the run.
            cancelRun.Parameters.AddWithValue("reason", NpgsqlTypes.NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
            cancelRun.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await cancelRun.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                mutation = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3));
        }
        if (mutation is null) return null;

        await using var cancelTools = new Npgsql.NpgsqlCommand(
            cancelToolsSql, connection, transaction);
        cancelTools.Parameters.AddWithValue("id", runId);
        cancelTools.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await cancelTools.ExecuteNonQueryAsync(cancellationToken);
        return mutation;
    }
}
