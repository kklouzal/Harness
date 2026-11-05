using Npgsql;

internal sealed record CompanionInstance(
    Guid InstanceId,
    string? ManagedHostname,
    string? CompanionHostname,
    string? CompanionPreviousHostname,
    DateTimeOffset? CompanionHostnameChangedAt,
    int TrustGeneration,
    string TransitionPhase,
    int? TransitionGeneration,
    DateTimeOffset? TransitionStartedAt,
    DateTimeOffset? TransitionCutoverAt,
    string? TransitionFailure,
    DateTimeOffset? CutoverAttemptStartedAt,
    long? CutoverWebRevision,
    long? CutoverCompanionRevision,
    DateTimeOffset? CutoverRetryAt,
    string? TrustDocument)
{
    internal string? CompanionUrl => CompanionHostname is null ? null : "https://" + CompanionHostname;
    internal string? ControlUrl => CompanionHostname is null ? null : $"wss://{CompanionHostname}/api/companion/connect";
    internal string? HarnessUrl => ManagedHostname is null ? null : "https://" + ManagedHostname;
}

// What managed HTTPS needs from the persisted instance record: its generation-aware builders read
// the active generation here so a PUT after a cutover cannot move a leaf back to a superseded root.
internal interface IHttpsAutomationState
{
    Task<CompanionInstance> GetInstanceAsync(CancellationToken cancellationToken);
    Task SetManagedHostnameAsync(string? hostname, CancellationToken cancellationToken);
    Task SetCompanionHostnameAsync(string? hostname, string? previous, DateTimeOffset? changedAt, CancellationToken cancellationToken);
    Task<int> CountDevicesBehindCompanionCertificateAsync(DateTimeOffset certificateNotAfter, CancellationToken cancellationToken);
}

// The instance's one record: stable identity, configured origins and trust transition state. No account
// selects or owns it. The managed hostname is also held in memory for the origin gate, which runs on
// every request.
internal sealed class CompanionInstanceStore(IConfiguration configuration, ILogger<CompanionInstanceStore> logger)
    : IHttpsAutomationState, IManagedHostnameSource
{
    private readonly string? _connectionString = configuration.GetConnectionString("Postgres");
    private readonly SemaphoreSlim _hostnameLoad = new(1, 1);
    private volatile StrongBox<string?>? _managedHostname;

    private sealed class StrongBox<T>(T value)
    {
        internal T Value { get; } = value;
    }

    // Loads once; a mutation refreshes the cache. A database outage leaves the answer Unknown,
    // so the origin gate answers 503 instead of a false host_refused.
    public async ValueTask<ManagedHostname> GetAsync(CancellationToken cancellationToken)
    {
        if (_managedHostname is { } cached) return new(true, cached.Value);
        if (_connectionString is null) return new(true, null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await _hostnameLoad.WaitAsync(deadline.Token);
            try
            {
                if (_managedHostname is { } loaded) return new(true, loaded.Value);
                var instance = await GetInstanceAsync(deadline.Token);
                _managedHostname = new(instance.ManagedHostname);
                return new(true, instance.ManagedHostname);
            }
            finally
            {
                _hostnameLoad.Release();
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is NpgsqlException or InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Could not read the managed HTTPS hostname");
            return new(false, null);
        }
    }

    public async Task<CompanionInstance> GetInstanceAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(RequireConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO companion_instances (instance_id) VALUES (@instance)
            ON CONFLICT (singleton) DO NOTHING;
            SELECT instance_id, managed_hostname, companion_hostname, companion_previous_hostname,
                   companion_hostname_changed_at, trust_generation, transition_phase, transition_generation,
                   transition_started_at, transition_cutover_at, transition_failure, cutover_attempt_started_at,
                   cutover_web_revision, cutover_companion_revision, cutover_retry_at, trust_document
            FROM companion_instances;
            """, connection);
        command.Parameters.AddWithValue("instance", Guid.NewGuid());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The Harness instance record could not be created.");
        return new CompanionInstance(
            reader.GetGuid(0),
            NullableString(reader, 1), NullableString(reader, 2), NullableString(reader, 3),
            NullableTime(reader, 4),
            reader.GetInt32(5), reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            NullableTime(reader, 8), NullableTime(reader, 9),
            NullableString(reader, 10),
            NullableTime(reader, 11),
            reader.IsDBNull(12) ? null : reader.GetInt64(12),
            reader.IsDBNull(13) ? null : reader.GetInt64(13),
            NullableTime(reader, 14),
            NullableString(reader, 15));
    }

    public async Task SetManagedHostnameAsync(string? hostname, CancellationToken cancellationToken)
    {
        await UpdateAsync("managed_hostname = @hostname", command => command.Parameters.AddWithValue(
            "hostname", (object?)hostname ?? DBNull.Value), cancellationToken);
        _managedHostname = new(hostname);
    }

    public async Task SetCompanionHostnameAsync(string? hostname, string? previous, DateTimeOffset? changedAt, CancellationToken cancellationToken)
    {
        // An error about the name being left behind says nothing about a new one, and a device reports again if it still
        // applies. Dropping only the old name is the opposite: that is when a device still on it needs its warning kept.
        // First, so a failure here keeps the hostname; a failure after it costs one report until the device's next retry.
        await ClearDeviceUrlErrorsAsync(hostname, cancellationToken);
        await UpdateAsync(
            "companion_hostname = @hostname, companion_previous_hostname = @previous, companion_hostname_changed_at = @changed",
            command =>
            {
                command.Parameters.AddWithValue("hostname", (object?)hostname ?? DBNull.Value);
                command.Parameters.AddWithValue("previous", (object?)previous ?? DBNull.Value);
                command.Parameters.AddWithValue("changed", (object?)changedAt ?? DBNull.Value);
            },
            cancellationToken);
    }

    // Only this read crosses owners: it names the accounts, and each one's devices are then updated under that account.
    private async Task ClearDeviceUrlErrorsAsync(string? hostname, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(RequireConnectionString());
        await connection.OpenAsync(cancellationToken);
        var owners = new List<Guid>();
        await using (var read = new NpgsqlCommand(
            """
            SELECT DISTINCT owner_user_id FROM companion_devices
            WHERE companion_url_error IS NOT NULL
              AND EXISTS (SELECT 1 FROM companion_instances WHERE companion_hostname IS DISTINCT FROM CAST(@hostname AS text));
            """, connection))
        {
            read.Parameters.AddWithValue("hostname", (object?)hostname ?? DBNull.Value);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        }
        foreach (var owner in owners)
        {
            await using var clear = new NpgsqlCommand(
                "UPDATE companion_devices SET companion_url_error = NULL WHERE owner_user_id = @owner AND companion_url_error IS NOT NULL;",
                connection);
            clear.Parameters.AddWithValue("owner", owner);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // Section 10.2's only proxy evidence: online devices reporting an older certificate than the
    // Certificate's status mean the proxy has not loaded the renewal. One proxy serves every owner's
    // devices, so this counts them all and reveals nothing about any one.
    public async Task<int> CountDevicesBehindCompanionCertificateAsync(DateTimeOffset certificateNotAfter, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(RequireConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*)::integer FROM companion_devices
            WHERE state = 'active' AND session_generation IS NOT NULL
              AND last_seen_at > clock_timestamp() - interval '5 minutes'
              AND server_cert_not_after < @not_after - interval '1 second'
            """, connection);
        command.Parameters.AddWithValue("not_after", certificateNotAfter);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal Task SetInstanceIdAsync(Guid instanceId, CancellationToken cancellationToken) =>
        UpdateAsync("instance_id = @instance", command => command.Parameters.AddWithValue("instance", instanceId), cancellationToken);

    // Mirrors the bundle's transition facts into the instance record and keeps the last good
    // document, so a server restart during a Kubernetes API outage still has its trust state.
    internal Task SaveTrustDocumentAsync(string document, int activeGeneration, string phase, int? transitionGeneration,
        DateTimeOffset? startedAt, DateTimeOffset? cutoverAt, string? failure, CancellationToken cancellationToken) =>
        UpdateAsync(
            """
            trust_document = @document, transition_phase = @phase, transition_generation = @transition,
            transition_started_at = @started, transition_cutover_at = @cutover, transition_failure = @failure,
            trust_generation = CASE WHEN cutover_attempt_started_at IS NULL THEN @active ELSE trust_generation END
            """,
            command =>
            {
                command.Parameters.AddWithValue("document", document);
                command.Parameters.AddWithValue("active", activeGeneration);
                command.Parameters.AddWithValue("phase", phase);
                command.Parameters.AddWithValue("transition", (object?)transitionGeneration ?? DBNull.Value);
                command.Parameters.AddWithValue("started", (object?)startedAt ?? DBNull.Value);
                command.Parameters.AddWithValue("cutover", (object?)cutoverAt ?? DBNull.Value);
                command.Parameters.AddWithValue("failure", (object?)failure ?? DBNull.Value);
            },
            cancellationToken);

    // Records the new generation first, so a concurrent PUT /api/https also targets it.
    internal Task BeginCutoverAttemptAsync(int generation, DateTimeOffset startedAt, long? webRevision, long? companionRevision, CancellationToken cancellationToken) =>
        UpdateAsync(
            """
            trust_generation = @generation, cutover_attempt_started_at = @started,
            cutover_web_revision = @web, cutover_companion_revision = @companion, cutover_retry_at = NULL
            """,
            command =>
            {
                command.Parameters.AddWithValue("generation", generation);
                command.Parameters.AddWithValue("started", startedAt);
                command.Parameters.AddWithValue("web", (object?)webRevision ?? DBNull.Value);
                command.Parameters.AddWithValue("companion", (object?)companionRevision ?? DBNull.Value);
            },
            cancellationToken);

    internal Task FinishCutoverAttemptAsync(int activeGeneration, DateTimeOffset? retryAt, CancellationToken cancellationToken) =>
        UpdateAsync(
            """
            trust_generation = @active, cutover_attempt_started_at = NULL, cutover_web_revision = NULL,
            cutover_companion_revision = NULL, cutover_retry_at = @retry
            """,
            command =>
            {
                command.Parameters.AddWithValue("active", activeGeneration);
                command.Parameters.AddWithValue("retry", (object?)retryAt ?? DBNull.Value);
            },
            cancellationToken);

    private async Task UpdateAsync(string assignments, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(RequireConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO companion_instances (instance_id) VALUES (@new_instance)
            ON CONFLICT (singleton) DO NOTHING;
            UPDATE companion_instances SET {assignments}, updated_at = clock_timestamp();
            """, connection);
        command.Parameters.AddWithValue("new_instance", Guid.NewGuid());
        bind(command);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string RequireConnectionString() => _connectionString
        ?? throw new InvalidOperationException("The Harness instance record requires the PostgreSQL connection string.");

    private static string? NullableString(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? NullableTime(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
