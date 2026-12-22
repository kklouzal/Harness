using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed record CompanionDevice(
    Guid Id,
    Guid OwnerUserId,
    string State,
    string? Hostname,
    string? Platform,
    string? OsVersion,
    string? Architecture,
    string? Version,
    byte[]? PublicKeySpki,
    byte[]? SpkiSha256,
    string? KeyId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RegisteredAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? RevokedAt,
    string? CredentialSerial,
    DateTimeOffset? CredentialNotAfter,
    int? CredentialGeneration,
    int? TrustGenerationAck,
    int? SuccessorRootAck,
    int? SuccessorCredentialAck,
    string? TrustError,
    string? ServerCertSerial,
    DateTimeOffset? ServerCertNotAfter,
    string? CompanionUrlAck,
    string? CompanionUrlError,
    string? UpdateState,
    string? UpdateVersion,
    string? UpdateError,
    bool AgentStopped,
    string? CapabilitySummary);

internal sealed record CompanionEnrollment(
    Guid Id,
    Guid DeviceId,
    string Platform,
    string Architecture,
    string Delivery,
    string State,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt,
    string? SetupSha256,
    string? SetupFileName,
    DateTimeOffset? SetupDownloadedAt,
    Guid? OperationId);

internal sealed record CompanionIssuance(
    Guid OperationId,
    Guid OwnerUserId,
    Guid DeviceId,
    string Kind,
    string State,
    byte[] CsrDer,
    byte[] CsrSha256,
    byte[] PublicKeySpki,
    byte[] SpkiSha256,
    int IssuerGeneration,
    string RequestName,
    string? Serial,
    string? ChainPem,
    string? IssuerKeyId,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    string? Failure);

internal sealed record CompanionIssuedCertificate(
    string Serial, string ChainPem, string? IssuerKeyId, DateTimeOffset NotBefore, DateTimeOffset NotAfter);

internal sealed record CompanionChallenge(
    Guid Id, Guid OwnerUserId, Guid DeviceId, Guid OperationId, byte[] Nonce, byte[] CsrSha256, byte[] SpkiSha256,
    string Audience, DateTimeOffset ExpiresAt, DateTimeOffset? ConsumedAt);

internal enum SetupSecretResult { Replaced, NotFound, Bound, Expired, Revoked }

internal enum EnrollmentBindStatus { Bound, Existing, NotFound, BadSecret, Revoked, Expired, Conflict }

internal enum IssuanceCommitStatus { Committed, AlreadyCommitted, Revoked, NotFound }

internal enum ChallengeConsumeStatus { Consumed, Unknown, Replayed, Expired, Revoked, Conflict, RateLimited }

internal sealed record DeviceHelloUpdate(
    string Hostname, string Platform, string OsVersion, string Architecture, string Version,
    string CredentialSerial, int TrustGeneration, int? SuccessorRootAck, int? SuccessorCredentialAck, string? TrustError,
    string ServerCertSerial, DateTimeOffset? ServerCertNotAfter, string? CompanionUrlAck,
    string UpdateState, string? UpdateVersion, string? UpdateError, bool AgentStopped, string CapabilitySummary, long SessionGeneration, string Home);

internal sealed record DeviceStateUpdate(
    string? Hostname, bool? AgentStopped, string? UpdateState, string? UpdateVersion, string? UpdateError,
    int? TrustGeneration, int? SuccessorRootAck, int? SuccessorCredentialAck, string? TrustError,
    string? CompanionUrlAck, string? CompanionUrlError, string? ServerCertSerial, DateTimeOffset? ServerCertNotAfter, string? CapabilitySummary);

// Device registrations, enrollment transactions, issuance results and renewal challenges. Every
// state transition is one transaction that locks the device row first, so revocation serializes
// with binding and commit: a device revoked while cert-manager was signing cannot come back.
//
// Every record belongs to one account, and every statement runs in that owner's transaction. Owner routes
// name the signed-in account. A machine path has no account until its proof is checked: it asks
// harness_companion_device_owner for the owner of its globally unique device ID, then uses that owner for
// everything else. The maintenance projections are the only other reads with no owner set, and they
// return counts and account IDs (CompanionSchema).
internal sealed class CompanionDeviceStore(IConfiguration configuration)
{
    internal const int MaxOutstandingChallengesPerDevice = 16;
    internal const int MaxIssuancesPerDevicePerDay = 12;
    internal const int MaxMaintenanceOwnersPerTick = 64;
    private static readonly TimeSpan IssuanceRetention = TimeSpan.FromDays(400);
    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private const string DeviceColumns = """
        id, state, hostname, platform, os_version, architecture, version, public_key_spki, spki_sha256, key_id,
        created_at, registered_at, last_seen_at, revoked_at, credential_serial, credential_not_after,
        credential_generation, trust_generation_ack, successor_root_ack, successor_credential_ack, trust_error,
        server_cert_serial, server_cert_not_after, companion_url_ack, companion_url_error, update_state, update_version, update_error,
        agent_stopped, capability_summary::text, owner_user_id
        """;
    private const string EnrollmentColumns = """
        id, device_id, platform, architecture, delivery, state, expires_at, created_at,
        setup_sha256, setup_file_name, setup_downloaded_at, operation_id
        """;
    private const string IssuanceColumns = """
        operation_id, device_id, kind, state, csr_der, csr_sha256, public_key_spki, spki_sha256, issuer_generation,
        request_name, serial, chain_pem, issuer_key_id, not_before, not_after, failure, owner_user_id
        """;

    internal async Task<(CompanionDevice Device, CompanionEnrollment Enrollment)> CreateEnrollmentAsync(
        Guid ownerUserId, string platform, string architecture, string delivery, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var deviceId = Guid.NewGuid();
        var enrollmentId = Guid.NewGuid();
        await using var work = await OwnerDb.BeginAsync(ConnectionString, ownerUserId, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        await using (var device = new NpgsqlCommand(
            """
            INSERT INTO companion_devices (id, owner_user_id, state, platform, architecture)
            VALUES (@id, @owner, 'pending', @platform, @architecture)
            """, connection, transaction))
        {
            device.Parameters.AddWithValue("id", deviceId);
            device.Parameters.AddWithValue("owner", ownerUserId);
            device.Parameters.AddWithValue("platform", platform);
            device.Parameters.AddWithValue("architecture", architecture);
            await device.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var enrollment = new NpgsqlCommand(
            """
            INSERT INTO companion_enrollments (id, owner_user_id, device_id, platform, architecture, delivery, state, expires_at)
            VALUES (@id, @owner, @device, @platform, @architecture, @delivery, 'pending', @expires)
            """, connection, transaction))
        {
            enrollment.Parameters.AddWithValue("id", enrollmentId);
            enrollment.Parameters.AddWithValue("owner", ownerUserId);
            enrollment.Parameters.AddWithValue("device", deviceId);
            enrollment.Parameters.AddWithValue("platform", platform);
            enrollment.Parameters.AddWithValue("architecture", architecture);
            enrollment.Parameters.AddWithValue("delivery", delivery);
            enrollment.Parameters.AddWithValue("expires", expiresAt);
            await enrollment.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        return ((await GetDeviceAsync(ownerUserId, deviceId, cancellationToken))!, (await GetEnrollmentAsync(ownerUserId, enrollmentId, cancellationToken))!);
    }

    internal async Task<CompanionDevice?> GetDeviceAsync(Guid ownerUserId, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {DeviceColumns} FROM companion_devices WHERE id = @id AND owner_user_id = @owner", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDevice(reader) : null;
    }

    private async Task<Guid?> DeviceOwnerAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT harness_companion_device_owner(@device)", connection);
        command.Parameters.AddWithValue("device", deviceId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>The account's state, or null when no such account remains.</summary>
    internal async Task<string?> AccountStateAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT state FROM users WHERE id = @owner", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// A machine path's one lookup with no owner yet. The caller must verify the route's certificate or key
    /// proof against this registration before believing anything, and then use its stored owner.
    /// </summary>
    internal async Task<DeviceProofTarget?> FindDeviceForProofAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await DeviceOwnerAsync(id, cancellationToken) is not { } owner) return null;
        return await GetDeviceAsync(owner, id, cancellationToken) is { } device
            ? new DeviceProofTarget(device, await AccountStateAsync(owner, cancellationToken))
            : null;
    }

    // The registrations an account's deletion must revoke, including setups not yet redeemed.
    internal async Task<IReadOnlyList<Guid>> ListUnrevokedDeviceIdsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id FROM companion_devices WHERE owner_user_id = @owner AND state <> 'revoked' ORDER BY id LIMIT 256",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    internal async Task<IReadOnlyList<CompanionDevice>> ListDevicesAsync(Guid ownerUserId, bool includeRevoked, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {DeviceColumns} FROM companion_devices
            WHERE owner_user_id = @owner AND (state = 'active' OR (@revoked AND state = 'revoked'))
            ORDER BY registered_at NULLS LAST, id
            LIMIT 1000
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("revoked", includeRevoked);
        var devices = new List<CompanionDevice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) devices.Add(ReadDevice(reader));
        return devices;
    }

    internal async Task<CompanionEnrollment?> GetEnrollmentAsync(Guid ownerUserId, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {EnrollmentColumns} FROM companion_enrollments WHERE id = @id AND owner_user_id = @owner", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEnrollment(reader) : null;
    }

    // Pending and recently expired setups for the Add device flow; registered devices are listed apart.
    internal async Task<IReadOnlyList<CompanionEnrollment>> ListOpenEnrollmentsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {EnrollmentColumns} FROM companion_enrollments
            WHERE owner_user_id = @owner AND state IN ('pending', 'redeeming', 'expired')
            ORDER BY created_at DESC, id
            LIMIT 200
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var enrollments = new List<CompanionEnrollment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) enrollments.Add(ReadEnrollment(reader));
        return enrollments;
    }

    // Harness stores only a hash, so every download gets a fresh secret that replaces the old one,
    // and refuses once an operation is bound: the enrollment's secret is then frozen for retries.
    internal async Task<SetupSecretResult> ReplaceSetupSecretAsync(
        Guid ownerUserId, Guid enrollmentId, byte[] secretHash, string? setupSha256, string? fileName, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var work = await OwnerDb.BeginAsync(ConnectionString, ownerUserId, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        string state;
        DateTimeOffset expiresAt;
        bool bound;
        string deviceState;
        await using (var select = new NpgsqlCommand(
            """
            SELECT e.state, e.expires_at, e.operation_id IS NOT NULL, d.state
            FROM companion_enrollments e JOIN companion_devices d ON d.id = e.device_id AND d.owner_user_id = e.owner_user_id
            WHERE e.id = @id AND e.owner_user_id = @owner
            FOR UPDATE OF d, e
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("id", enrollmentId);
            select.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return SetupSecretResult.NotFound;
            state = reader.GetString(0);
            expiresAt = reader.GetFieldValue<DateTimeOffset>(1);
            bound = reader.GetBoolean(2);
            deviceState = reader.GetString(3);
        }
        if (state == "revoked" || deviceState == "revoked") return SetupSecretResult.Revoked;
        if (bound || state is "redeeming" or "completed") return SetupSecretResult.Bound;
        if (state == "expired" || expiresAt <= now) return SetupSecretResult.Expired;
        await using (var update = new NpgsqlCommand(
            """
            UPDATE companion_enrollments SET secret_hash = @hash, setup_sha256 = @sha, setup_file_name = @file, setup_downloaded_at = @now
            WHERE id = @id AND owner_user_id = @owner
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", enrollmentId);
            update.Parameters.AddWithValue("owner", ownerUserId);
            update.Parameters.AddWithValue("hash", secretHash);
            update.Parameters.AddWithValue("sha", (object?)setupSha256 ?? DBNull.Value);
            update.Parameters.AddWithValue("file", (object?)fileName ?? DBNull.Value);
            update.Parameters.AddWithValue("now", now);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        return SetupSecretResult.Replaced;
    }

    // Steps 1 and 3 of section 7.2: checks the credential and state, then atomically binds the
    // enrollment to its operation, key and exact CSR. A bound operation may finish after the
    // secret's deadline; a different key, CSR or operation is a conflict; revocation always wins.
    // The enrollment names its owner, and nothing in the request can: the caller goes on as that owner.
    internal async Task<(EnrollmentBindStatus Status, Guid? OwnerUserId)> BindEnrollmentAsync(
        Guid enrollmentId, Guid deviceId, ReadOnlyMemory<byte> secretHash, Guid operationId,
        ValidatedDeviceCsr csr, string requestName, int issuerGeneration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await DeviceOwnerAsync(deviceId, cancellationToken) is not { } owner) return (EnrollmentBindStatus.NotFound, null);
        await using var work = await OwnerDb.BeginAsync(ConnectionString, owner, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        string state, deviceState, accountState;
        DateTimeOffset expiresAt;
        byte[]? storedHash, boundSpki, boundCsr;
        Guid? boundOperation;
        await using (var select = new NpgsqlCommand(
            """
            SELECT e.state, e.expires_at, e.secret_hash, e.operation_id, e.bound_spki_sha256, e.bound_csr_sha256, d.state, u.state
            FROM companion_enrollments e JOIN companion_devices d ON d.id = e.device_id AND d.owner_user_id = e.owner_user_id
            JOIN users u ON u.id = e.owner_user_id
            WHERE e.id = @id AND e.device_id = @device AND e.owner_user_id = @owner
            FOR UPDATE OF d, e
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("id", enrollmentId);
            select.Parameters.AddWithValue("device", deviceId);
            select.Parameters.AddWithValue("owner", owner);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return (EnrollmentBindStatus.NotFound, null);
            state = reader.GetString(0);
            expiresAt = reader.GetFieldValue<DateTimeOffset>(1);
            storedHash = reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2);
            boundOperation = reader.IsDBNull(3) ? null : reader.GetGuid(3);
            boundSpki = reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4);
            boundCsr = reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5);
            deviceState = reader.GetString(6);
            accountState = reader.GetString(7);
        }
        if (state == "revoked" || deviceState == "revoked" || accountState == AccountStates.Deleting) return (EnrollmentBindStatus.Revoked, null);
        if (storedHash is null || !CryptographicOperations.FixedTimeEquals(storedHash, secretHash.Span))
            return (EnrollmentBindStatus.BadSecret, null);
        if (boundOperation is { } existing)
            return existing == operationId
                && boundSpki!.AsSpan().SequenceEqual(csr.SpkiSha256)
                && boundCsr!.AsSpan().SequenceEqual(csr.CsrSha256)
                ? (EnrollmentBindStatus.Existing, owner)
                : (EnrollmentBindStatus.Conflict, null);
        // Only an active account gains a registration. A retry above finishes what it had already started.
        if (accountState != AccountStates.Active) return (EnrollmentBindStatus.Revoked, null);
        if (state == "expired" || expiresAt <= now) return (EnrollmentBindStatus.Expired, null);

        await using (var issuance = NewIssuanceInsert(connection, transaction, operationId, owner, deviceId, "enrollment", csr, requestName, issuerGeneration))
            if (await issuance.ExecuteNonQueryAsync(cancellationToken) == 0) return (EnrollmentBindStatus.Conflict, null);
        await using (var bind = new NpgsqlCommand(
            """
            UPDATE companion_enrollments
            SET state = 'redeeming', operation_id = @operation, bound_spki_sha256 = @spki, bound_csr_sha256 = @csr, bound_at = @now
            WHERE id = @id AND owner_user_id = @owner
            """, connection, transaction))
        {
            bind.Parameters.AddWithValue("id", enrollmentId);
            bind.Parameters.AddWithValue("owner", owner);
            bind.Parameters.AddWithValue("operation", operationId);
            bind.Parameters.AddWithValue("spki", csr.SpkiSha256);
            bind.Parameters.AddWithValue("csr", csr.CsrSha256);
            bind.Parameters.AddWithValue("now", now);
            await bind.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        return (EnrollmentBindStatus.Bound, owner);
    }

    private static NpgsqlCommand NewIssuanceInsert(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid operationId, Guid ownerUserId, Guid deviceId,
        string kind, ValidatedDeviceCsr csr, string requestName, int issuerGeneration)
    {
        var command = new NpgsqlCommand(
            """
            INSERT INTO companion_issuances (operation_id, owner_user_id, device_id, kind, state, csr_der, csr_sha256,
                public_key_spki, spki_sha256, issuer_generation, request_name)
            VALUES (@operation, @owner, @device, @kind, 'pending', @der, @csr_sha, @spki, @spki_sha, @generation, @name)
            ON CONFLICT (operation_id) DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue("operation", operationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("device", deviceId);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("der", csr.CsrDer);
        command.Parameters.AddWithValue("csr_sha", csr.CsrSha256);
        command.Parameters.AddWithValue("spki", csr.PublicKeySpki);
        command.Parameters.AddWithValue("spki_sha", csr.SpkiSha256);
        command.Parameters.AddWithValue("generation", issuerGeneration);
        command.Parameters.AddWithValue("name", requestName);
        return command;
    }

    internal async Task<CompanionIssuance?> GetIssuanceAsync(Guid ownerUserId, Guid operationId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {IssuanceColumns} FROM companion_issuances WHERE operation_id = @operation AND owner_user_id = @owner", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("operation", operationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadIssuance(reader) : null;
    }

    // Persists the one result of an operation and activates the registration in one transaction,
    // rechecking revocation under the device lock (A17).
    internal async Task<IssuanceCommitStatus> CommitIssuanceAsync(
        Guid ownerUserId, Guid operationId, CompanionIssuedCertificate certificate, HostReport? report, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var work = await OwnerDb.BeginAsync(ConnectionString, ownerUserId, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        Guid deviceId;
        string state, kind, deviceState;
        byte[] spki, spkiSha;
        int generation;
        await using (var select = new NpgsqlCommand(
            """
            SELECT i.device_id, i.state, i.kind, i.public_key_spki, i.spki_sha256, i.issuer_generation, d.state
            FROM companion_issuances i JOIN companion_devices d ON d.id = i.device_id AND d.owner_user_id = i.owner_user_id
            WHERE i.operation_id = @operation AND i.owner_user_id = @owner
            FOR UPDATE OF d, i
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("operation", operationId);
            select.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return IssuanceCommitStatus.NotFound;
            deviceId = reader.GetGuid(0);
            state = reader.GetString(1);
            kind = reader.GetString(2);
            spki = reader.GetFieldValue<byte[]>(3);
            spkiSha = reader.GetFieldValue<byte[]>(4);
            generation = reader.GetInt32(5);
            deviceState = reader.GetString(6);
        }
        if (state == "issued") return IssuanceCommitStatus.AlreadyCommitted;
        if (deviceState == "revoked" || (kind == "renewal" && deviceState != "active"))
        {
            await using var failed = new NpgsqlCommand(
                "UPDATE companion_issuances SET state = 'failed', failure = 'registration_removed', completed_at = @now WHERE operation_id = @operation AND owner_user_id = @owner",
                connection, transaction);
            failed.Parameters.AddWithValue("operation", operationId);
            failed.Parameters.AddWithValue("owner", ownerUserId);
            failed.Parameters.AddWithValue("now", now);
            await failed.ExecuteNonQueryAsync(cancellationToken);
            await work.CommitAsync(cancellationToken);
            return IssuanceCommitStatus.Revoked;
        }
        await using (var issued = new NpgsqlCommand(
            """
            UPDATE companion_issuances
            SET state = 'issued', serial = @serial, chain_pem = @chain, issuer_key_id = @issuer, not_before = @not_before,
                not_after = @not_after, failure = NULL, completed_at = @now
            WHERE operation_id = @operation AND owner_user_id = @owner
            """, connection, transaction))
        {
            issued.Parameters.AddWithValue("operation", operationId);
            issued.Parameters.AddWithValue("owner", ownerUserId);
            issued.Parameters.AddWithValue("serial", certificate.Serial);
            issued.Parameters.AddWithValue("chain", certificate.ChainPem);
            issued.Parameters.AddWithValue("issuer", (object?)certificate.IssuerKeyId ?? DBNull.Value);
            issued.Parameters.AddWithValue("not_before", certificate.NotBefore);
            issued.Parameters.AddWithValue("not_after", certificate.NotAfter);
            issued.Parameters.AddWithValue("now", now);
            await issued.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var device = new NpgsqlCommand(
            """
            UPDATE companion_devices SET
                state = 'active', public_key_spki = @spki, spki_sha256 = @spki_sha, key_id = @key_id,
                registered_at = COALESCE(registered_at, @now),
                credential_serial = @serial, credential_not_after = @not_after, credential_generation = @generation,
                hostname = COALESCE(@hostname, hostname), platform = COALESCE(@platform, platform),
                architecture = COALESCE(@architecture, architecture), version = COALESCE(@version, version)
            WHERE id = @id AND owner_user_id = @owner
            """, connection, transaction))
        {
            device.Parameters.AddWithValue("id", deviceId);
            device.Parameters.AddWithValue("owner", ownerUserId);
            device.Parameters.AddWithValue("spki", spki);
            device.Parameters.AddWithValue("spki_sha", spkiSha);
            device.Parameters.AddWithValue("key_id", CompanionCertificates.KeyId(spkiSha));
            device.Parameters.AddWithValue("now", now);
            device.Parameters.AddWithValue("serial", certificate.Serial);
            device.Parameters.AddWithValue("not_after", certificate.NotAfter);
            device.Parameters.AddWithValue("generation", generation);
            device.Parameters.Add(new NpgsqlParameter("hostname", NpgsqlDbType.Text) { Value = (object?)report?.Hostname ?? DBNull.Value });
            device.Parameters.Add(new NpgsqlParameter("platform", NpgsqlDbType.Text) { Value = (object?)report?.Platform ?? DBNull.Value });
            device.Parameters.Add(new NpgsqlParameter("architecture", NpgsqlDbType.Text) { Value = (object?)report?.Architecture ?? DBNull.Value });
            device.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Text) { Value = (object?)report?.Version ?? DBNull.Value });
            await device.ExecuteNonQueryAsync(cancellationToken);
        }
        if (kind == "enrollment")
        {
            await using var completed = new NpgsqlCommand(
                "UPDATE companion_enrollments SET state = 'completed' WHERE operation_id = @operation AND owner_user_id = @owner",
                connection, transaction);
            completed.Parameters.AddWithValue("operation", operationId);
            completed.Parameters.AddWithValue("owner", ownerUserId);
            await completed.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        return IssuanceCommitStatus.Committed;
    }

    internal async Task MarkRequestDeletedAsync(Guid ownerUserId, Guid operationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE companion_issuances SET request_deleted_at = @now WHERE operation_id = @operation AND owner_user_id = @owner",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("operation", operationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // CertificateRequests whose result is persisted but whose deletion has not been confirmed.
    internal async Task<IReadOnlyList<(Guid OperationId, string RequestName)>> ListUndeletedRequestsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT operation_id, request_name FROM companion_issuances
            WHERE owner_user_id = @owner AND state <> 'pending' AND request_deleted_at IS NULL
            ORDER BY completed_at LIMIT 64
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var requests = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) requests.Add((reader.GetGuid(0), reader.GetString(1)));
        return requests;
    }

    internal async Task<bool> IsIssuedSerialAsync(Guid ownerUserId, Guid deviceId, string serial, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM companion_issuances
                WHERE device_id = @device AND serial = @serial AND state = 'issued' AND owner_user_id = @owner)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("device", deviceId);
        command.Parameters.AddWithValue("serial", serial);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // A challenge is bound to the device, its registered key, the operation and the exact CSR.
    // Returns null when the device is not an active registration; conflicting CSRs are refused here
    // too, before anything is signed. The challenge takes the device's stored owner.
    internal async Task<(ChallengeConsumeStatus Status, CompanionChallenge? Challenge)> CreateChallengeAsync(
        Guid deviceId, Guid operationId, byte[] csrSha256, byte[] nonce, string audience, DateTimeOffset now, DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        if (await DeviceOwnerAsync(deviceId, cancellationToken) is not { } owner) return (ChallengeConsumeStatus.Unknown, null);
        await using var work = await OwnerDb.BeginAsync(ConnectionString, owner, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        string state, accountState;
        byte[]? spkiSha;
        await using (var device = new NpgsqlCommand(
            """
            SELECT d.state, d.spki_sha256, u.state FROM companion_devices d JOIN users u ON u.id = d.owner_user_id
            WHERE d.id = @id AND d.owner_user_id = @owner FOR UPDATE OF d
            """, connection, transaction))
        {
            device.Parameters.AddWithValue("id", deviceId);
            device.Parameters.AddWithValue("owner", owner);
            await using var reader = await device.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return (ChallengeConsumeStatus.Unknown, null);
            state = reader.GetString(0);
            spkiSha = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
            accountState = reader.GetString(2);
        }
        if (state == "revoked" || accountState == AccountStates.Deleting) return (ChallengeConsumeStatus.Revoked, null);
        if (state != "active" || spkiSha is null) return (ChallengeConsumeStatus.Unknown, null);

        // This owner's operations. Another owner's ID is unique too, and ConsumeChallengeAsync's insert finds it.
        await using (var existing = new NpgsqlCommand(
            "SELECT device_id, csr_sha256 FROM companion_issuances WHERE operation_id = @operation",
            connection, transaction))
        {
            existing.Parameters.AddWithValue("operation", operationId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)
                && (reader.GetGuid(0) != deviceId || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(csrSha256)))
                return (ChallengeConsumeStatus.Conflict, null);
        }
        await using (var cleanup = new NpgsqlCommand(
            "DELETE FROM companion_renewal_challenges WHERE device_id = @device AND owner_user_id = @owner AND (expires_at <= @now OR consumed_at IS NOT NULL)",
            connection, transaction))
        {
            cleanup.Parameters.AddWithValue("device", deviceId);
            cleanup.Parameters.AddWithValue("owner", owner);
            cleanup.Parameters.AddWithValue("now", now);
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM companion_renewal_challenges WHERE device_id = @device AND owner_user_id = @owner", connection, transaction))
        {
            count.Parameters.AddWithValue("device", deviceId);
            count.Parameters.AddWithValue("owner", owner);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaxOutstandingChallengesPerDevice)
                return (ChallengeConsumeStatus.RateLimited, null);
        }
        var challenge = new CompanionChallenge(Guid.NewGuid(), owner, deviceId, operationId, nonce, csrSha256, spkiSha, audience, expiresAt, null);
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO companion_renewal_challenges (id, owner_user_id, device_id, operation_id, nonce, csr_sha256, spki_sha256, audience, expires_at)
            VALUES (@id, @owner, @device, @operation, @nonce, @csr, @spki, @audience, @expires)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", challenge.Id);
            insert.Parameters.AddWithValue("owner", owner);
            insert.Parameters.AddWithValue("device", deviceId);
            insert.Parameters.AddWithValue("operation", operationId);
            insert.Parameters.AddWithValue("nonce", nonce);
            insert.Parameters.AddWithValue("csr", csrSha256);
            insert.Parameters.AddWithValue("spki", spkiSha);
            insert.Parameters.AddWithValue("audience", audience);
            insert.Parameters.AddWithValue("expires", expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        return (ChallengeConsumeStatus.Consumed, challenge);
    }

    internal async Task<CompanionChallenge?> GetChallengeAsync(Guid ownerUserId, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT id, device_id, operation_id, nonce, csr_sha256, spki_sha256, audience, expires_at, consumed_at
            FROM companion_renewal_challenges WHERE id = @id AND owner_user_id = @owner
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new CompanionChallenge(
            reader.GetGuid(0), ownerUserId, reader.GetGuid(1), reader.GetGuid(2),
            reader.GetFieldValue<byte[]>(3), reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<byte[]>(5),
            reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8));
    }

    // Step 7 of section 9.2: atomically consumes the valid challenge for its operation, rechecking
    // active registration and freshness under the device lock, and creates the one issuance row.
    internal async Task<ChallengeConsumeStatus> ConsumeChallengeAsync(
        CompanionChallenge challenge, ValidatedDeviceCsr csr, string requestName, int issuerGeneration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var work = await OwnerDb.BeginAsync(ConnectionString, challenge.OwnerUserId, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        await using (var device = new NpgsqlCommand(
            """
            SELECT d.state, d.spki_sha256, u.state FROM companion_devices d JOIN users u ON u.id = d.owner_user_id
            WHERE d.id = @id AND d.owner_user_id = @owner FOR UPDATE OF d
            """, connection, transaction))
        {
            device.Parameters.AddWithValue("id", challenge.DeviceId);
            device.Parameters.AddWithValue("owner", challenge.OwnerUserId);
            await using var reader = await device.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ChallengeConsumeStatus.Unknown;
            var state = reader.GetString(0);
            if (state == "revoked" || reader.GetString(2) == AccountStates.Deleting) return ChallengeConsumeStatus.Revoked;
            if (state != "active" || reader.IsDBNull(1)
                || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(challenge.SpkiSha256))
                return ChallengeConsumeStatus.Unknown;
        }
        await using (var consume = new NpgsqlCommand(
            """
            UPDATE companion_renewal_challenges SET consumed_at = @now
            WHERE id = @id AND owner_user_id = @owner AND consumed_at IS NULL AND expires_at > @now
            """, connection, transaction))
        {
            consume.Parameters.AddWithValue("id", challenge.Id);
            consume.Parameters.AddWithValue("owner", challenge.OwnerUserId);
            consume.Parameters.AddWithValue("now", now);
            if (await consume.ExecuteNonQueryAsync(cancellationToken) == 0)
                return challenge.ExpiresAt <= now ? ChallengeConsumeStatus.Expired : ChallengeConsumeStatus.Replayed;
        }
        await using (var existing = new NpgsqlCommand(
            "SELECT device_id, csr_sha256 FROM companion_issuances WHERE operation_id = @operation",
            connection, transaction))
        {
            existing.Parameters.AddWithValue("operation", challenge.OperationId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetGuid(0) != challenge.DeviceId
                    || !reader.GetFieldValue<byte[]>(1).AsSpan().SequenceEqual(csr.CsrSha256))
                    return ChallengeConsumeStatus.Conflict;
                await reader.DisposeAsync();
                await work.CommitAsync(cancellationToken);
                return ChallengeConsumeStatus.Consumed;
            }
        }
        await using (var recent = new NpgsqlCommand(
            "SELECT count(*) FROM companion_issuances WHERE device_id = @device AND owner_user_id = @owner AND created_at > @since",
            connection, transaction))
        {
            recent.Parameters.AddWithValue("device", challenge.DeviceId);
            recent.Parameters.AddWithValue("owner", challenge.OwnerUserId);
            recent.Parameters.AddWithValue("since", now - TimeSpan.FromDays(1));
            if ((long)(await recent.ExecuteScalarAsync(cancellationToken))! >= MaxIssuancesPerDevicePerDay)
                return ChallengeConsumeStatus.RateLimited;
        }
        // No row means the operation ID is taken under another owner, which this transaction cannot see.
        await using (var issuance = NewIssuanceInsert(connection, transaction, challenge.OperationId, challenge.OwnerUserId, challenge.DeviceId, "renewal", csr, requestName, issuerGeneration))
            if (await issuance.ExecuteNonQueryAsync(cancellationToken) == 0) return ChallengeConsumeStatus.Conflict;
        await work.CommitAsync(cancellationToken);
        return ChallengeConsumeStatus.Consumed;
    }

    // Section 18.2 steps 1, 2 and 6 in one commit; the caller then closes sessions and CertificateRequests.
    internal async Task<IReadOnlyList<string>?> RevokeDeviceAsync(
        Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken, Guid? pendingEnrollmentId = null)
    {
        await using var work = await OwnerDb.BeginAsync(ConnectionString, ownerUserId, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        // Issuance commits under the same device row lock. If registration wins, a stale
        // setup discard must fail here before any device or certificate cleanup can run.
        await using (var revoke = new NpgsqlCommand(
            """
            UPDATE companion_devices SET state = 'revoked', revoked_at = COALESCE(revoked_at, @now), session_generation = NULL
            WHERE id = @id AND owner_user_id = @owner
              AND (@setup IS NULL OR (state = 'pending' AND EXISTS (
                  SELECT 1 FROM companion_enrollments
                  WHERE id = @setup AND device_id = @id AND owner_user_id = @owner
                    AND state IN ('pending', 'redeeming', 'expired'))))
            """, connection, transaction))
        {
            revoke.Parameters.AddWithValue("setup", NpgsqlDbType.Uuid, (object?)pendingEnrollmentId ?? DBNull.Value);
            revoke.Parameters.AddWithValue("id", deviceId);
            revoke.Parameters.AddWithValue("owner", ownerUserId);
            revoke.Parameters.AddWithValue("now", now);
            if (await revoke.ExecuteNonQueryAsync(cancellationToken) == 0) return null;
        }
        await using (var setups = new NpgsqlCommand(
            "UPDATE companion_enrollments SET state = 'revoked', secret_hash = NULL WHERE device_id = @id AND owner_user_id = @owner AND state <> 'completed'",
            connection, transaction))
        {
            setups.Parameters.AddWithValue("id", deviceId);
            setups.Parameters.AddWithValue("owner", ownerUserId);
            await setups.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var challenges = new NpgsqlCommand(
            "DELETE FROM companion_renewal_challenges WHERE device_id = @id AND owner_user_id = @owner", connection, transaction))
        {
            challenges.Parameters.AddWithValue("id", deviceId);
            challenges.Parameters.AddWithValue("owner", ownerUserId);
            await challenges.ExecuteNonQueryAsync(cancellationToken);
        }
        var pending = new List<string>();
        await using (var issuances = new NpgsqlCommand(
            """
            UPDATE companion_issuances SET state = 'failed', failure = 'registration_removed', completed_at = @now
            WHERE device_id = @id AND owner_user_id = @owner AND state = 'pending'
            RETURNING request_name
            """, connection, transaction))
        {
            issuances.Parameters.AddWithValue("id", deviceId);
            issuances.Parameters.AddWithValue("owner", ownerUserId);
            issuances.Parameters.AddWithValue("now", now);
            await using var reader = await issuances.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) pending.Add(reader.GetString(0));
        }
        await work.CommitAsync(cancellationToken);
        return pending;
    }

    internal async Task<bool> ApplyHelloAsync(Guid ownerUserId, Guid deviceId, DeviceHelloUpdate update, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE companion_devices SET
                hostname = @hostname, platform = @platform, os_version = @os_version, architecture = @architecture,
                version = @version, last_seen_at = @now, credential_serial = @credential,
                trust_generation_ack = @trust, successor_root_ack = @root_ack, successor_credential_ack = @credential_ack,
                trust_error = @trust_error, server_cert_serial = @server_serial, server_cert_not_after = @server_not_after,
                companion_url_ack = COALESCE(@url_ack, companion_url_ack),
                update_state = @update_state, update_version = @update_version, update_error = @update_error,
                agent_stopped = @stopped, capability_summary = @capabilities::jsonb, session_generation = @generation
            WHERE id = @id AND owner_user_id = @owner AND state = 'active'
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", deviceId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("hostname", update.Hostname);
        command.Parameters.AddWithValue("platform", update.Platform);
        command.Parameters.AddWithValue("os_version", update.OsVersion);
        command.Parameters.AddWithValue("architecture", update.Architecture);
        command.Parameters.AddWithValue("version", update.Version);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("credential", update.CredentialSerial);
        command.Parameters.AddWithValue("trust", update.TrustGeneration);
        AddNullableInt(command, "root_ack", update.SuccessorRootAck);
        AddNullableInt(command, "credential_ack", update.SuccessorCredentialAck);
        AddNullableText(command, "trust_error", update.TrustError);
        command.Parameters.AddWithValue("server_serial", update.ServerCertSerial);
        command.Parameters.AddWithValue("server_not_after", (object?)update.ServerCertNotAfter ?? DBNull.Value);
        AddNullableText(command, "url_ack", update.CompanionUrlAck);
        command.Parameters.AddWithValue("update_state", update.UpdateState);
        AddNullableText(command, "update_version", update.UpdateVersion);
        AddNullableText(command, "update_error", update.UpdateError);
        command.Parameters.AddWithValue("stopped", update.AgentStopped);
        command.Parameters.AddWithValue("capabilities", update.CapabilitySummary);
        command.Parameters.AddWithValue("generation", update.SessionGeneration);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        // The first report of a home and OS writes the default approved folders (device protections).
        await DeviceApprovedFolders.SeedAsync(scope.Connection, scope.Transaction, ownerUserId, deviceId, update.Platform, update.Home, cancellationToken);
        return true;
    }

    // Applies only the fields a device_state frame carried.
    internal async Task ApplyDeviceStateAsync(Guid ownerUserId, Guid deviceId, DeviceStateUpdate update, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE companion_devices SET
                hostname = COALESCE(@hostname, hostname),
                agent_stopped = COALESCE(@stopped, agent_stopped),
                update_state = COALESCE(@update_state, update_state),
                update_version = CASE WHEN @update_state IS NULL THEN update_version ELSE @update_version END,
                update_error = CASE WHEN @update_state IS NULL THEN update_error ELSE @update_error END,
                trust_generation_ack = COALESCE(@trust, trust_generation_ack),
                successor_root_ack = COALESCE(@root_ack, successor_root_ack),
                successor_credential_ack = COALESCE(@credential_ack, successor_credential_ack),
                trust_error = CASE WHEN @trust IS NULL THEN trust_error ELSE @trust_error END,
                companion_url_ack = COALESCE(@url_ack, companion_url_ack),
                companion_url_error = CASE WHEN @url_ack IS NOT NULL THEN NULL ELSE COALESCE(@url_error, companion_url_error) END,
                server_cert_serial = COALESCE(@server_serial, server_cert_serial),
                server_cert_not_after = COALESCE(@server_not_after, server_cert_not_after),
                capability_summary = COALESCE(@capabilities::jsonb, capability_summary),
                last_seen_at = @now
            WHERE id = @id AND owner_user_id = @owner AND state = 'active'
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", deviceId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", now);
        AddNullableText(command, "hostname", update.Hostname);
        command.Parameters.Add(new NpgsqlParameter("stopped", NpgsqlDbType.Boolean) { Value = (object?)update.AgentStopped ?? DBNull.Value });
        AddNullableText(command, "update_state", update.UpdateState);
        AddNullableText(command, "update_version", update.UpdateVersion);
        AddNullableText(command, "update_error", update.UpdateError);
        AddNullableInt(command, "trust", update.TrustGeneration);
        AddNullableInt(command, "root_ack", update.SuccessorRootAck);
        AddNullableInt(command, "credential_ack", update.SuccessorCredentialAck);
        AddNullableText(command, "trust_error", update.TrustError);
        AddNullableText(command, "url_ack", update.CompanionUrlAck);
        AddNullableText(command, "url_error", update.CompanionUrlError);
        AddNullableText(command, "server_serial", update.ServerCertSerial);
        command.Parameters.Add(new NpgsqlParameter("server_not_after", NpgsqlDbType.TimestampTz) { Value = (object?)update.ServerCertNotAfter ?? DBNull.Value });
        AddNullableText(command, "capabilities", update.CapabilitySummary);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task TouchLastSeenAsync(Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE companion_devices SET last_seen_at = @now WHERE id = @id AND owner_user_id = @owner AND state = 'active'",
            scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", deviceId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Registrations on this instance, whoever owns them: a new instance identity would orphan any of them.
    internal async Task<int> CountRegisteredAcrossOwnersAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT harness_companion_registered_device_count()", connection);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // Active devices of every owner that have not yet acknowledged a companion URL (section 8.2 step 3), so
    // one owner's devices cannot end the hostname change for another's. A disabled account's devices count:
    // they keep their maintenance connection, and the overlap still bounds the wait.
    internal async Task<int> CountActiveWithoutUrlAckAcrossOwnersAsync(string companionUrl, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT harness_companion_unacknowledged_url_device_count(@url)", connection);
        command.Parameters.AddWithValue("url", companionUrl);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // The accounts with device issuance state due for maintenance, a bounded page per tick. An account
    // leaves this list when its maintenance finishes, so the next page reaches the others.
    internal async Task<IReadOnlyList<Guid>> ListOwnersDueForMaintenanceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT harness_companion_owners_due_for_maintenance(@now, @prune_before, @limit)", connection);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("prune_before", now - IssuanceRetention);
        command.Parameters.AddWithValue("limit", MaxMaintenanceOwnersPerTick);
        var owners = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }

    // Expires setups, removes spent challenges and prunes issuance detail no retry can reach.
    internal async Task RunMaintenanceAsync(Guid ownerUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(ConnectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE companion_enrollments SET state = 'expired', secret_hash = NULL
            WHERE owner_user_id = @owner AND state = 'pending' AND operation_id IS NULL AND expires_at <= @now;
            DELETE FROM companion_renewal_challenges WHERE owner_user_id = @owner AND expires_at <= @now;
            DELETE FROM companion_issuances
            WHERE owner_user_id = @owner AND state <> 'pending' AND request_deleted_at IS NOT NULL
              AND COALESCE(not_after, completed_at) < @prune_before;
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("prune_before", now - IssuanceRetention);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddNullableText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });

    private static void AddNullableInt(NpgsqlCommand command, string name, int? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Integer) { Value = (object?)value ?? DBNull.Value });

    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static DateTimeOffset? Time(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
    private static int? Int(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    private static byte[]? Bytes(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<byte[]>(ordinal);

    private static CompanionDevice ReadDevice(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(30), reader.GetString(1), Text(reader, 2), Text(reader, 3), Text(reader, 4), Text(reader, 5), Text(reader, 6),
        Bytes(reader, 7), Bytes(reader, 8), Text(reader, 9),
        reader.GetFieldValue<DateTimeOffset>(10), Time(reader, 11), Time(reader, 12), Time(reader, 13),
        Text(reader, 14), Time(reader, 15), Int(reader, 16), Int(reader, 17), Int(reader, 18), Int(reader, 19), Text(reader, 20),
        Text(reader, 21), Time(reader, 22), Text(reader, 23), Text(reader, 24), Text(reader, 25), Text(reader, 26), Text(reader, 27),
        reader.GetBoolean(28), Text(reader, 29));

    private static CompanionEnrollment ReadEnrollment(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
        reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7),
        Text(reader, 8), Text(reader, 9), Time(reader, 10), reader.IsDBNull(11) ? null : reader.GetGuid(11));

    private static CompanionIssuance ReadIssuance(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(16), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.GetFieldValue<byte[]>(4), reader.GetFieldValue<byte[]>(5), reader.GetFieldValue<byte[]>(6), reader.GetFieldValue<byte[]>(7),
        reader.GetInt32(8), reader.GetString(9), Text(reader, 10), Text(reader, 11), Text(reader, 12),
        Time(reader, 13), Time(reader, 14), Text(reader, 15));
}

/// <summary>A registration a machine proof named, with its account's state: null when the account is gone.</summary>
internal sealed record DeviceProofTarget(CompanionDevice Device, string? AccountState)
{
    /// <summary>The account was removed or is being removed, so the registration is too, whatever its row says yet.</summary>
    internal bool AccountGone => AccountState is null or AccountStates.Deleting;

    /// <summary>Anything but an active account keeps maintenance only (multi-user specification 15.4).</summary>
    internal bool WorkFenced => AccountState != AccountStates.Active;
}

internal sealed record HostReport(string? Hostname, string? Platform, string? Architecture, string? Version);
