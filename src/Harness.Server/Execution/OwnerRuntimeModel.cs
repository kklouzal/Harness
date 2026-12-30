using Npgsql;

/// <summary>Lifecycle of one owner's Pod. Only Stopped holds no capacity reservation.</summary>
internal static class OwnerRuntimeStates
{
    internal const string Stopped = "stopped";
    internal const string Starting = "starting";
    internal const string Ready = "ready";
    internal const string Draining = "draining";
    internal const string Unavailable = "unavailable";
    internal const string Quarantined = "quarantined";
}

/// <summary>Why a runtime is being acquired, recorded in diagnostics. Polling is not a purpose: it uses TryRunning.</summary>
internal enum OwnerRuntimePurpose { Run, Job, Terminal, Git, Language, Media, Native, NativeLogin, Command, Diagnostics, Ssh }

/// <summary>An explicit, model-visible failure. There is no fallback to another runtime or to the server.</summary>
internal sealed class OwnerRuntimeUnavailableException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
    internal const string NoRuntime = "execution_unsupported";
    // A deployment without Execution settings: in practice Docker Compose (deploy/kubernetes/base sets them for every site).
    internal const string NoRuntimeMessage = "This server has no execution environments, as with Docker Compose. The one-machine installer (k3s) and Kubernetes clusters provide them.";
    internal const string Capacity = "execution_capacity";
    internal const string StartFailed = "execution_start_failed";
    internal const string StorageUnavailable = "execution_storage_unavailable";
    internal const string Stopped = "execution_stopped";
    internal const string Quarantined = "execution_quarantined";
    internal const string AccountInactive = "account_inactive";
    internal const string NetworkPolicy = "execution_network_policy";

    internal static OwnerRuntimeUnavailableException NotRunning() => new(Stopped, "The execution environment is stopped.");
}

internal sealed record OwnerRuntimeStatus(
    string State, Guid? Generation, DateTimeOffset? LastActivityAt, string? ReasonCode, bool OperatorActionRequired);

/// <summary>What the coordinator holds about one row. `Pod*` are the exact identity it may act on.</summary>
internal sealed record OwnerRuntimeRow(
    Guid OwnerUserId, string State, Guid? Generation, string? PodName, string? PodUid,
    DateTimeOffset LastActivityAt, DateTimeOffset? TransitionDeadline, string? ReasonCode, long Revision);

internal static class OwnerRuntimeSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS user_execution_runtimes (
            owner_user_id uuid PRIMARY KEY,
            state text NOT NULL CHECK (state IN ('stopped','starting','ready','draining','unavailable','quarantined')),
            generation uuid,
            pod_name text,
            pod_uid text,
            last_activity_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            transition_deadline timestamp with time zone,
            reason_code text,
            revision bigint NOT NULL DEFAULT 0,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT user_execution_runtimes_identity CHECK (state = 'stopped' OR (generation IS NOT NULL AND pod_name IS NOT NULL))
        );
        """;
}

/// <summary>Durable lifecycle rows over the routing path: identity and state, no private content.</summary>
internal sealed class OwnerRuntimeStore(IConfiguration configuration)
{
    // Serializes capacity reservation, so two owners cannot both take the last slot.
    private const long CapacityLockKey = 0x48524E5352554E54; // "HRNSRUNT"

    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private const string Columns = "owner_user_id, state, generation, pod_name, pod_uid, last_activity_at, transition_deadline, reason_code, revision";

    private static OwnerRuntimeRow Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(8));

    internal async Task<IReadOnlyList<OwnerRuntimeRow>> ListLiveAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM user_execution_runtimes WHERE state <> 'stopped'", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OwnerRuntimeRow>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(Read(reader));
        return rows;
    }

    internal async Task<OwnerRuntimeRow?> GetAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM user_execution_runtimes WHERE owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>
    /// The one conditional transition that elects a start and reserves capacity, persisting the intended
    /// generation before any Kubernetes mutation. Null means the instance is at capacity.
    /// </summary>
    internal async Task<OwnerRuntimeRow?> ElectStartAsync(
        Guid owner, Guid generation, string podName, int maximumActivePods, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var guard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
        {
            guard.Parameters.AddWithValue("key", CapacityLockKey);
            await guard.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM user_execution_runtimes WHERE state <> 'stopped' AND owner_user_id <> @owner", connection, transaction))
        {
            count.Parameters.AddWithValue("owner", owner);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= maximumActivePods) return null;
        }
        await using var elect = new NpgsqlCommand($"""
            INSERT INTO user_execution_runtimes (owner_user_id, state, generation, pod_name, transition_deadline, last_activity_at, revision)
            VALUES (@owner, 'starting', @generation, @pod, @deadline, clock_timestamp(), 1)
            ON CONFLICT (owner_user_id) DO UPDATE
                SET state='starting', generation=EXCLUDED.generation, pod_name=EXCLUDED.pod_name, pod_uid=NULL,
                    transition_deadline=EXCLUDED.transition_deadline,
                    last_activity_at=EXCLUDED.last_activity_at, reason_code=NULL,
                    revision=user_execution_runtimes.revision+1, updated_at=clock_timestamp()
                WHERE user_execution_runtimes.state='stopped'
            RETURNING {Columns}
            """, connection, transaction);
        elect.Parameters.AddWithValue("owner", owner);
        elect.Parameters.AddWithValue("generation", generation);
        elect.Parameters.AddWithValue("pod", podName);
        elect.Parameters.AddWithValue("deadline", deadline);
        OwnerRuntimeRow? row = null;
        await using (var reader = await elect.ExecuteReaderAsync(cancellationToken))
            if (await reader.ReadAsync(cancellationToken)) row = Read(reader);
        await transaction.CommitAsync(cancellationToken);
        return row;
    }

    /// <summary>Moves a row only from the state and generation the caller observed. False means someone else moved it.</summary>
    internal async Task<bool> TransitionAsync(
        Guid owner, Guid generation, string fromState, string toState, string? podUid, string? reason,
        DateTimeOffset? deadline, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE user_execution_runtimes
            SET state=@to, pod_uid=COALESCE(@uid, pod_uid), reason_code=@reason, transition_deadline=@deadline,
                revision=revision+1, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND generation=@generation AND state=@from
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("from", fromState);
        command.Parameters.AddWithValue("to", toState);
        command.Parameters.Add("uid", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)podUid ?? DBNull.Value;
        command.Parameters.Add("reason", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)reason ?? DBNull.Value;
        command.Parameters.Add("deadline", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value = (object?)deadline ?? DBNull.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>Publishes Stopped only after termination was established. Clears the identity.</summary>
    internal async Task<bool> MarkStoppedAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE user_execution_runtimes
            SET state='stopped', generation=NULL, pod_name=NULL, pod_uid=NULL,
                transition_deadline=NULL, reason_code=NULL, revision=revision+1, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND generation=@generation AND state<>'stopped'
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("generation", generation);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // Server-assigned time only. A client timestamp never reaches this.
    internal async Task TouchAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE user_execution_runtimes SET last_activity_at=clock_timestamp() WHERE owner_user_id=@owner AND state='ready'", connection);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
