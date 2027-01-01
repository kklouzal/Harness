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
    /// <param name="suppressAutonomousWakes">Revokes the conversation's pending autonomous work too.</param>
    /// <param name="teamGoesOn">
    /// The run's subagents go on. With <paramref name="suppressAutonomousWakes"/> a person's Stop, after which the agent stays
    /// quiet (<see cref="ConversationStop"/>); without it a message that interrupts the run and becomes the next turn.
    /// Only in the conversation's own context: a scheduled job's occurrence has no next turn that could read their reports.
    /// </param>
    internal static async Task<RunCancellationMutation?> CancelInTransactionAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid runId,
        CancellationToken cancellationToken,
        bool suppressAutonomousWakes = false,
        string? reason = null,
        bool teamGoesOn = false)
    {
        const string cancelRunSql = """
            WITH active AS (
                SELECT id, CASE WHEN channel_origin_event_id IS NULL AND esphome_voice_device_id IS NULL AND transcript_hidden_by IS NULL
                    THEN provider_wait_state::text END AS waiting
                FROM runs WHERE id = @id AND owner_user_id = @owner_user_id AND status IN ('queued', 'running')
                FOR NO KEY UPDATE
            ), cancelled AS (
                UPDATE runs
                SET status = 'cancelled',
                    completed_at = GREATEST(
                        clock_timestamp(), COALESCE(started_at, created_at)),
                    error = @reason,
                    team_goes_on = @team_goes_on AND EXISTS (SELECT 1 FROM execution_scopes own_scope
                        WHERE own_scope.id = runs.execution_scope_id AND own_scope.kind = 'ordinary')
                FROM active WHERE runs.id = active.id
                RETURNING runs.id, owner_user_id, conversation_id, started_at, execution_scope_id, waiting, team_goes_on,
                          provider_continuation_id IS NOT NULL AND provider_native_turn_id IS NULL AS native_turn_open
            ), reset_continuation AS (
                -- The native thread a turn is in may hold any part of it until the provider confirms the stop; then
                -- NativeThreads.KeepAsync puts it back. A run that was only waiting left the thread as it was.
                UPDATE execution_scopes c
                SET provider_continuation_id = CASE WHEN cancelled.native_turn_open THEN NULL ELSE c.provider_continuation_id END,
                    provider_continuation_fingerprint = CASE WHEN cancelled.native_turn_open THEN NULL ELSE c.provider_continuation_fingerprint END,
                    autonomous_epoch = c.autonomous_epoch + CASE WHEN @suppress_wakes THEN 1 ELSE 0 END,
                    team_epoch = CASE WHEN @suppress_wakes AND cancelled.team_goes_on THEN COALESCE(c.team_epoch, c.autonomous_epoch) ELSE c.team_epoch END,
                    stopped_at = CASE WHEN @suppress_wakes AND cancelled.team_goes_on THEN clock_timestamp() ELSE c.stopped_at END
                FROM cancelled
                WHERE c.id = cancelled.execution_scope_id
                  AND c.owner_user_id = cancelled.owner_user_id
            )
            SELECT id, owner_user_id, conversation_id, started_at, waiting FROM cancelled;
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
        string? waiting = null;
        await using (var cancelRun = new Npgsql.NpgsqlCommand(
            cancelRunSql, connection, transaction))
        {
            cancelRun.Parameters.AddWithValue("id", runId);
            cancelRun.Parameters.AddWithValue("suppress_wakes", suppressAutonomousWakes);
            cancelRun.Parameters.AddWithValue("team_goes_on", teamGoesOn);
            // Why the run stopped, when nobody asked for that run to stop (a deleted skill); shown with the run.
            cancelRun.Parameters.AddWithValue("reason", NpgsqlTypes.NpgsqlDbType.Text, (object?)reason ?? DBNull.Value);
            cancelRun.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await cancelRun.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                mutation = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetDateTime(3));
                waiting = reader.IsDBNull(4) ? null : reader.GetString(4);
            }
        }
        if (mutation is null) return null;
        if (waiting is not null) await SaveWaitingReplyAsync(connection, transaction, mutation, waiting, cancellationToken);

        await using var cancelTools = new Npgsql.NpgsqlCommand(
            cancelToolsSql, connection, transaction);
        cancelTools.Parameters.AddWithValue("id", runId);
        cancelTools.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await cancelTools.ExecuteNonQueryAsync(cancellationToken);
        return mutation;
    }

    // A run that waits for its provider shows the reply its last call was cut in, and has no worker that could save it.
    private static async Task SaveWaitingReplyAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        RunCancellationMutation run, string waiting, CancellationToken cancellationToken)
    {
        RunResumeState state;
        // A record that cannot be read was not shown either, and must not keep the run from being stopped.
        try { state = RunResumeState.Parse(waiting); }
        catch (InvalidOperationException) { return; }
        if (state.Partial is not { } partial) return;
        var reasoning = !string.IsNullOrEmpty(partial.Reasoning);
        await using var save = new Npgsql.NpgsqlCommand("""
            INSERT INTO reasoning_messages (id, owner_user_id, conversation_id, run_id, run_sequence, content)
            SELECT gen_random_uuid(), @owner, @conversation, @run, @sequence, @reasoning WHERE @reasoning IS NOT NULL;
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            SELECT gen_random_uuid(), @owner, @conversation, @run, @sequence + @after, 'assistant', @content WHERE @content IS NOT NULL;
            """, connection, transaction);
        save.Parameters.AddWithValue("run", run.RunId);
        save.Parameters.AddWithValue("owner", run.OwnerUserId);
        save.Parameters.AddWithValue("conversation", run.ConversationId);
        save.Parameters.AddWithValue("sequence", state.RunSequence);
        save.Parameters.AddWithValue("after", reasoning ? 1 : 0);
        save.Parameters.AddWithValue("reasoning", NpgsqlTypes.NpgsqlDbType.Text, reasoning ? partial.Reasoning! : (object)DBNull.Value);
        save.Parameters.AddWithValue("content", NpgsqlTypes.NpgsqlDbType.Text,
            string.IsNullOrWhiteSpace(partial.Content) ? (object)DBNull.Value : partial.Content);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }
}
