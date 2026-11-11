using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using NpgsqlTypes;

/// <summary>What an administrative change did. <see cref="Unchanged"/>: the account already was so, and nothing follows from it.</summary>
internal enum AccountChange { Applied, Unchanged, NotFound, LastAdministrator, NotEligible, Invalid }

internal sealed record InvitationIssued(Guid UserId, string Capability, DateTimeOffset ExpiresAt);

/// <summary><c>Username</c> is the redeemed account's, on success only.</summary>
internal sealed record RedeemResult(bool Succeeded, IReadOnlyList<IdentityError> Errors, string? Username = null, bool Disabled = false);

internal sealed record AccountSessionView(
    Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastInteractiveAt, DateTimeOffset AbsoluteExpiresAt,
    string? ClientLabel, bool Current);

internal sealed record AccountAuditView(
    long Id, DateTimeOffset At, Guid? ActorUserId, string Action, Guid? TargetUserId, string? ResourceClass, string Outcome);

/// <summary>
/// Account lifecycle over the deliberate non-content path. Role and state changes run under one
/// advisory lock, so concurrent requests cannot remove the last usable Administrator. Creating an
/// account and its private default agent commit together.
/// </summary>
internal sealed class AccountStore(
    IConfiguration configuration,
    IPasswordHasher<HarnessAccount> passwordHasher,
    TimeProvider timeProvider,
    AccountAuthorityRegistry authorityRegistry)
{
    internal static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(24);
    internal static readonly TimeSpan PasswordResetLifetime = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan OperatorCapabilityLifetime = TimeSpan.FromHours(1);
    private const long LifecycleLockKey = 0x48524E5341434354; // "HRNSACCT"
    internal const string DefaultAgentName = "Assistant";
    internal const string DefaultAgentPrompt = "You are a helpful assistant.";
    internal const int MaximumAllowlistEntries = 64;

    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>
    /// Every account, then every deletion still finishing after its account row went (spec 5.4, 16.3): the purge removes that
    /// row before the files, and a blocker there (a share still mounted, storage unavailable) retries for as long as it lasts.
    /// Such an entry is the redacted tombstone: its identifier, phase, blocker and times, and no name.
    /// </summary>
    internal async Task<IReadOnlyList<object>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            {SummarySelect} ORDER BY u.normalized_username;
            SELECT s.user_id, s.kind, s.phase, s.requested_at, s.settled_at, s.attempts, s.blocker, s.unresolved_retirements
            FROM account_lifecycle_settlements s
            WHERE s.phase <> 'completed' AND NOT EXISTS (SELECT 1 FROM users u WHERE u.id = s.user_id)
            ORDER BY s.requested_at, s.user_id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var accounts = new List<object>();
        while (await reader.ReadAsync(cancellationToken)) accounts.Add(ReadSummary(reader));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            accounts.Add(new RemovedAccountSummary(reader.GetGuid(0), new(reader.GetString(1), reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt32(7))));
        return accounts;
    }

    /// <summary>A deletion whose account row is already gone. <see cref="Removed"/> is what tells it from an account.</summary>
    internal sealed record RemovedAccountSummary(Guid Id, AccountSettlementView Settlement)
    {
        public bool Removed => true;
        public string State => AccountStates.Deleting;
    }

    private const string SummarySelect = """
        SELECT u.id, u.username, u.display_name, u.role, u.state, u.created_at, u.activated_at, u.recovery_email_confirmed,
               ARRAY(SELECT host(c) || '/' || masklen(c) FROM unnest(u.network_allowlist) AS c),
               s.kind, s.phase, s.requested_at, s.settled_at, s.attempts, s.blocker, s.unresolved_retirements,
               -- The newest sign-in the audit recorded. No session row serves: those go with their deadline.
               -- Read from account_audit_events_sign_in_idx, whose predicate is this action (AccountSchema.LastSignInIndexSql).
               (SELECT max(e.at) FROM account_audit_events e WHERE e.action='session.login' AND e.target_user_id=u.id)
        FROM users u LEFT JOIN account_lifecycle_settlements s ON s.user_id = u.id
        """;

    /// <summary>Whether any account exists, in any state: false only on an instance nobody has bootstrapped yet.</summary>
    internal async Task<bool> AnyAccountAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM users)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static AccountSummary ReadSummary(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        reader.GetBoolean(7), reader.GetFieldValue<string[]>(8),
        reader.IsDBNull(9) ? null : new AccountSettlementView(reader.GetString(9), reader.GetString(10),
            reader.GetFieldValue<DateTimeOffset>(11), reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
            reader.GetInt32(13), reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetInt32(15)),
        reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16));

    /// <summary>Returns null when the username is taken.</summary>
    internal async Task<InvitationIssued?> CreatePendingAsync(
        Guid actor, string username, string displayName, string role, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        await using var scope = await OwnerDb.BeginAsync(_connectionString, id, cancellationToken);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, created_at, updated_at)
            VALUES (@id, @username, @normalized, @display, @role, 'pending', @stamp, 'invited', @now, @now)
            ON CONFLICT (normalized_username) DO NOTHING
            """, scope.Connection, scope.Transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("username", username);
            insert.Parameters.AddWithValue("normalized", AccountNames.NormalizeUsername(username));
            insert.Parameters.AddWithValue("display", displayName);
            insert.Parameters.AddWithValue("role", role);
            insert.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("now", now);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        }
        await InsertCredentialRowAsync(scope, id, cancellationToken);
        await ProvisionPrivateStateAsync(scope, id, cancellationToken);
        var issued = await InsertInvitationAsync(scope.Connection, scope.Transaction, id, "invitation", actor, InvitationLifetime, now, cancellationToken);
        await AuditAsync(scope.Connection, scope.Transaction, actor, "account.create", id, "account", "applied", new { role }, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return issued;
    }

    // Everything a new account needs before it can be used, and nothing copied from another account.
    private static async Task ProvisionPrivateStateAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken)
    {
        await using var agent = new NpgsqlCommand(
            "INSERT INTO agents (id, owner_user_id, name, system_prompt) VALUES (@id, @owner, @name, @prompt)",
            scope.Connection, scope.Transaction);
        agent.Parameters.AddWithValue("id", Guid.NewGuid());
        agent.Parameters.AddWithValue("owner", id);
        agent.Parameters.AddWithValue("name", DefaultAgentName);
        agent.Parameters.AddWithValue("prompt", DefaultAgentPrompt);
        await agent.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertCredentialRowAsync(OwnerTransaction scope, Guid id, CancellationToken cancellationToken)
    {
        await using var credentials = new NpgsqlCommand(
            "INSERT INTO user_credentials (user_id, security_stamp) VALUES (@id, @stamp)", scope.Connection, scope.Transaction);
        credentials.Parameters.AddWithValue("id", id);
        credentials.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
        await credentials.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<InvitationIssued> InsertInvitationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, string purpose, Guid? actor,
        TimeSpan lifetime, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using (var revoke = new NpgsqlCommand(
            "UPDATE account_invitations SET revoked_at=@now WHERE user_id=@user AND consumed_at IS NULL AND revoked_at IS NULL",
            connection, transaction))
        {
            revoke.Parameters.AddWithValue("now", now);
            revoke.Parameters.AddWithValue("user", userId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);
        }
        var capability = AccountCapability.Create();
        var expires = now + lifetime;
        await using var insert = new NpgsqlCommand("""
            INSERT INTO account_invitations (id, user_id, secret_hash, purpose, issued_by, expires_at, created_at)
            VALUES (@id, @user, @hash, @purpose, @actor, @expires, @now)
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
        insert.Parameters.AddWithValue("purpose", purpose);
        insert.Parameters.Add("actor", NpgsqlDbType.Uuid).Value = (object?)actor ?? DBNull.Value;
        insert.Parameters.AddWithValue("expires", expires);
        insert.Parameters.AddWithValue("now", now);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return new InvitationIssued(userId, capability, expires);
    }

    /// <summary>Only a never-activated invited account can get a link; eligibility follows history, not current contents.</summary>
    internal async Task<(AccountChange Change, InvitationIssued? Issued)> ReissueInvitationAsync(
        Guid actor, Guid target, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return (AccountChange.NotFound, null);
        if (row.Value.State != AccountStates.Pending || row.Value.Origin != "invited" || row.Value.ActivatedAt is not null)
            return (AccountChange.NotEligible, null);
        var issued = await InsertInvitationAsync(connection, transaction, target, "invitation", actor, InvitationLifetime, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(connection, transaction, actor, "account.invitation.reissue", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (AccountChange.Applied, issued);
    }

    internal async Task<AccountChange> RevokeInvitationAsync(Guid actor, Guid target, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return AccountChange.NotFound;
        await RevokeOpenInvitationsAsync(connection, transaction, target, cancellationToken);
        await AuditAsync(connection, transaction, actor, "account.invitation.revoke", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountChange.Applied;
    }

    private async Task RevokeOpenInvitationsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid target, CancellationToken cancellationToken)
    {
        await using var revoke = new NpgsqlCommand(
            "UPDATE account_invitations SET revoked_at=@now WHERE user_id=@user AND consumed_at IS NULL AND revoked_at IS NULL",
            connection, transaction);
        revoke.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
        revoke.Parameters.AddWithValue("user", target);
        await revoke.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Consumes an activation capability and establishes credentials in one transaction. A disabled
    /// account stays disabled: only a pending account becomes active here. Locks the account row before
    /// the invitation, as every administrative writer does, so a concurrent reissue or revoke is waited
    /// for, then seen, instead of deadlocking (AC02).
    /// </summary>
    internal async Task<RedeemResult> RedeemAsync(
        string capability, string password, UserManager<HarnessAccount> users, CancellationToken cancellationToken)
    {
        if (!AccountCapability.IsWellFormed(capability)) return InvalidCapability();
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid userId;
        await using (var find = new NpgsqlCommand("SELECT user_id FROM account_invitations WHERE secret_hash=@hash", connection, transaction))
        {
            find.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            if (await find.ExecuteScalarAsync(cancellationToken) is not Guid found) return InvalidCapability();
            userId = found;
        }
        var row = await LockAccountAsync(connection, transaction, userId, cancellationToken);
        string purpose;
        await using (var claim = new NpgsqlCommand("""
            SELECT purpose FROM account_invitations
            WHERE secret_hash=@hash AND user_id=@user AND consumed_at IS NULL AND revoked_at IS NULL AND expires_at>@now
            FOR UPDATE
            """, connection, transaction))
        {
            claim.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            claim.Parameters.AddWithValue("user", userId);
            claim.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            if (await claim.ExecuteScalarAsync(cancellationToken) is not string current) return InvalidCapability();
            purpose = current;
        }
        if (row is null || row.Value.State == AccountStates.Deleting) return InvalidCapability();
        if (purpose != "operator_recovery" && row.Value.State != AccountStates.Pending) return InvalidCapability();
        var account = await users.FindByIdAsync(userId.ToString("D"));
        if (account is null) return InvalidCapability();
        var failures = new List<IdentityError>();
        foreach (var validator in users.PasswordValidators)
            failures.AddRange((await validator.ValidateAsync(users, account, password)).Errors);
        if (failures.Count > 0) return new RedeemResult(false, failures);
        await using (var credentials = new NpgsqlCommand("""
            UPDATE user_credentials SET password_hash=@hash, security_stamp=@stamp, access_failed_count=0, lockout_end=NULL
            WHERE user_id=@user
            """, connection, transaction))
        {
            credentials.Parameters.AddWithValue("hash", passwordHasher.HashPassword(account, password));
            credentials.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            credentials.Parameters.AddWithValue("user", userId);
            await credentials.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var activate = new NpgsqlCommand("""
            UPDATE users SET state=CASE WHEN state='pending' THEN 'active' ELSE state END,
                activated_at=COALESCE(activated_at, @now), authorization_revision=authorization_revision+1,
                concurrency_stamp=@next, updated_at=@now
            WHERE id=@user
            """, connection, transaction))
        {
            activate.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            activate.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            activate.Parameters.AddWithValue("user", userId);
            await activate.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var consume = new NpgsqlCommand(
            "UPDATE account_invitations SET consumed_at=@now WHERE secret_hash=@hash", connection, transaction))
        {
            consume.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            consume.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            await consume.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeSessionsCoreAsync(connection, transaction, userId, null, cancellationToken);
        await AuditAsync(connection, transaction, null, $"account.activate.{purpose}", userId, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        authorityRegistry.InvalidateUser(userId);
        // An operator's recovery link works for a disabled account too: its password is set and it still cannot sign in.
        return new RedeemResult(true, [], account.Username, row.Value.State == AccountStates.Disabled);
    }

    /// <summary>
    /// Whether <see cref="RedeemAsync"/> would accept the link now, whatever the password: unused, not revoked, not expired,
    /// and for an account that may still take it. It says no more than a redemption attempt does (which answers an invalid
    /// link the same whatever the password, and a valid one with the password's own problems), and changes nothing.
    /// </summary>
    internal async Task<bool> IsRedeemableAsync(string capability, CancellationToken cancellationToken)
    {
        if (!AccountCapability.IsWellFormed(capability)) return false;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM account_invitations i JOIN users u ON u.id=i.user_id
                WHERE i.secret_hash=@hash AND i.consumed_at IS NULL AND i.revoked_at IS NULL AND i.expires_at>@now
                  AND u.state<>@deleting AND (i.purpose='operator_recovery' OR u.state=@pending))
            """, connection);
        command.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
        command.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
        command.Parameters.AddWithValue("deleting", AccountStates.Deleting);
        command.Parameters.AddWithValue("pending", AccountStates.Pending);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static RedeemResult InvalidCapability() => new(false,
        [new IdentityError { Code = "capability_invalid", Description = "This link is invalid or has expired." }]);

    internal async Task<AccountChange> ChangeRoleAsync(Guid actor, Guid target, string role, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TakeLifecycleLockAsync(connection, transaction, cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return AccountChange.NotFound;
        if (row.Value.Role == role) return AccountChange.Unchanged;
        if (row.Value.State == AccountStates.Deleting) return AccountChange.NotEligible;
        if (row.Value.Role == AccountRoles.Administrator
            && !await AnotherUsableAdministratorAsync(connection, transaction, target, cancellationToken))
            return AccountChange.LastAdministrator;
        await using (var update = new NpgsqlCommand("""
            UPDATE users SET role=@role, authorization_revision=authorization_revision+1,
                concurrency_stamp=@next, updated_at=@now WHERE id=@id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("role", role);
            update.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("id", target);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        // A pending account's outstanding link carried the old role.
        await RevokeOpenInvitationsAsync(connection, transaction, target, cancellationToken);
        await RevokeSessionsCoreAsync(connection, transaction, target, null, cancellationToken);
        await AuditAsync(connection, transaction, actor, "account.role", target, "account", "applied", new { role }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        authorityRegistry.InvalidateUser(target);
        return AccountChange.Applied;
    }

    internal async Task<AccountChange> SetDisabledAsync(Guid actor, Guid target, bool disabled, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TakeLifecycleLockAsync(connection, transaction, cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return AccountChange.NotFound;
        if (row.Value.State == AccountStates.Deleting) return AccountChange.NotEligible;
        if (disabled)
        {
            if (row.Value.State == AccountStates.Disabled) return AccountChange.Applied;
            if (row.Value.Role == AccountRoles.Administrator
                && !await AnotherUsableAdministratorAsync(connection, transaction, target, cancellationToken))
                return AccountChange.LastAdministrator;
        }
        else
        {
            if (row.Value.State != AccountStates.Disabled) return AccountChange.NotEligible;
        }
        // An account that never activated has no credentials: back to pending, where its invitation can be reissued.
        var next = disabled ? AccountStates.Disabled : row.Value.ActivatedAt is null ? AccountStates.Pending : AccountStates.Active;
        await using (var update = new NpgsqlCommand("""
            UPDATE users SET state=@state, authorization_revision=authorization_revision+1,
                concurrency_stamp=@next, updated_at=@now WHERE id=@id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("state", next);
            update.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("id", target);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeOpenInvitationsAsync(connection, transaction, target, cancellationToken);
        await RevokeSessionsCoreAsync(connection, transaction, target, null, cancellationToken);
        if (disabled) await RecordSettlementAsync(connection, transaction, target, "disable", actor, cancellationToken);
        else await ClearSettlementAsync(connection, transaction, target, cancellationToken);
        await AuditAsync(connection, transaction, actor, disabled ? "account.disable" : "account.reactivate", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        authorityRegistry.InvalidateUser(target);
        return AccountChange.Applied;
    }

    /// <summary>
    /// The irreversible request (spec 5.4): the account is denied from this commit, and <see cref="AccountLifecycle"/> settles
    /// then purges it from the durable row. Repeating a request changes nothing. A deleting account never comes back.
    /// </summary>
    internal async Task<AccountChange> RequestDeletionAsync(Guid actor, Guid target, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await TakeLifecycleLockAsync(connection, transaction, cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return AccountChange.NotFound;
        if (row.Value.State == AccountStates.Deleting) return AccountChange.Applied;
        if (row.Value.Role == AccountRoles.Administrator
            && !await AnotherUsableAdministratorAsync(connection, transaction, target, cancellationToken))
            return AccountChange.LastAdministrator;
        await using (var update = new NpgsqlCommand("""
            UPDATE users SET state='deleting', authorization_revision=authorization_revision+1,
                concurrency_stamp=@next, updated_at=@now WHERE id=@id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("id", target);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeOpenInvitationsAsync(connection, transaction, target, cancellationToken);
        await RevokeSessionsCoreAsync(connection, transaction, target, null, cancellationToken);
        await RecordSettlementAsync(connection, transaction, target, "delete", actor, cancellationToken);
        await AuditAsync(connection, transaction, actor, "account.delete.request", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        authorityRegistry.InvalidateUser(target);
        return AccountChange.Applied;
    }

    private static async Task RecordSettlementAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid target, string kind, Guid? actor, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO account_lifecycle_settlements (user_id, kind, phase, requested_by) VALUES (@id, @kind, 'settling', @actor)
            ON CONFLICT (user_id) DO UPDATE SET kind=EXCLUDED.kind, phase='settling', requested_by=EXCLUDED.requested_by,
                requested_at=clock_timestamp(), updated_at=clock_timestamp(), settled_at=NULL, retry_at=NULL, attempts=0, blocker=NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("id", target);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.Add("actor", NpgsqlDbType.Uuid).Value = (object?)actor ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Reactivation owes nothing more: what was cancelled stays cancelled, and new work passes current admission.
    private static async Task ClearSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM account_lifecycle_settlements WHERE user_id=@id AND kind='disable'", connection, transaction);
        command.Parameters.AddWithValue("id", target);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Removes authentication records nothing can use any more (spec 20.3): each has already outlived its capability.</summary>
    internal async Task<int> SweepExpiredCredentialStateAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH sessions AS (DELETE FROM user_sessions WHERE absolute_expires_at < @now RETURNING 1),
            invitations AS (DELETE FROM account_invitations WHERE expires_at < @now RETURNING 1),
            resets AS (DELETE FROM password_reset_consumptions WHERE consumed_at < @reset_floor RETURNING 1),
            verifications AS (DELETE FROM account_email_verifications WHERE expires_at < @now RETURNING 1)
            SELECT (SELECT count(*) FROM sessions) + (SELECT count(*) FROM invitations)
                 + (SELECT count(*) FROM resets) + (SELECT count(*) FROM verifications)
            """, connection);
        var now = timeProvider.GetUtcNow();
        command.Parameters.AddWithValue("now", now);
        // A reset token is valid for its 30-minute lifespan, so its one-time record must outlive that.
        command.Parameters.AddWithValue("reset_floor", now - 2 * PasswordResetLifetime);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    /// <summary>Validates and stores a per-account network allowlist (spec 14.5).</summary>
    internal async Task<AccountChange> SetNetworkAllowlistAsync(
        Guid actor, Guid target, IReadOnlyList<string> entries, CancellationToken cancellationToken)
    {
        if (!AccountNetworkAllowlist.TryCanonicalize(entries, out var ranges)) return AccountChange.Invalid;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null) return AccountChange.NotFound;
        if (row.Value.State == AccountStates.Deleting) return AccountChange.NotEligible;
        await using (var update = new NpgsqlCommand(
            "UPDATE users SET network_allowlist=@ranges, updated_at=@now WHERE id=@id", connection, transaction))
        {
            update.Parameters.AddWithValue("ranges", ranges);
            update.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            update.Parameters.AddWithValue("id", target);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await AuditAsync(connection, transaction, actor, "account.network_allowlist", target, "account", "applied",
            new { count = ranges.Length }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AccountChange.Applied;
    }

    internal async Task<int> RevokeSessionsAsync(Guid actor, Guid target, Guid? keepSession, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var count = await RevokeSessionsCoreAsync(connection, transaction, target, keepSession, cancellationToken);
        await AuditAsync(connection, transaction, actor, "account.sessions.revoke", target, "session", "applied", new { count }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        authorityRegistry.InvalidateUser(target, keepSession);
        return count;
    }

    /// <summary>The account owner's own session list; another owner's session id is simply absent.</summary>
    internal async Task<bool> RevokeOwnSessionAsync(
        Guid owner, Guid sessionId, AccountAuthorityRegistry.Handle? keepHandle, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE user_sessions SET revoked_at=clock_timestamp() WHERE id=@id AND user_id=@owner AND revoked_at IS NULL", connection);
        command.Parameters.AddWithValue("id", sessionId);
        command.Parameters.AddWithValue("owner", owner);
        var revoked = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (revoked) authorityRegistry.InvalidateSession(sessionId, keepHandle);
        return revoked;
    }

    internal async Task<IReadOnlyList<AccountSessionView>> ListSessionsAsync(Guid owner, Guid? current, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT s.id, s.created_at, s.last_interactive_at, s.absolute_expires_at, s.client_label FROM user_sessions s
            JOIN users u ON u.id = s.user_id
            JOIN user_credentials c ON c.user_id = u.id
            WHERE s.user_id=@owner AND s.revoked_at IS NULL AND s.absolute_expires_at>@now AND s.last_interactive_at>@idle
              AND s.security_stamp = c.security_stamp AND s.authorization_revision = u.authorization_revision
            ORDER BY s.last_interactive_at DESC LIMIT 100
            """, connection);
        var now = timeProvider.GetUtcNow();
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("idle", now - AccountSessionLimits.IdleLifetime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var sessions = new List<AccountSessionView>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetGuid(0);
            sessions.Add(new AccountSessionView(id, reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetString(4), id == current));
        }
        return sessions;
    }

    internal async Task MarkInteractiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE user_sessions SET last_interactive_at=@now WHERE id=@id AND revoked_at IS NULL AND last_interactive_at<@now", connection);
        command.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
        command.Parameters.AddWithValue("id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task MarkAuthenticatedAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE user_sessions SET last_authenticated_at=@now, last_interactive_at=@now WHERE id=@id AND revoked_at IS NULL", connection);
        command.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
        command.Parameters.AddWithValue("id", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary><paramref name="area"/> is an action's first segment ("account", "session", "mail"); <paramref name="account"/> matches the actor or the target.</summary>
    internal async Task<IReadOnlyList<AccountAuditView>> ListAuditAsync(long? before, int limit, string? area, Guid? account, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, at, actor_user_id, action, target_user_id, resource_class, outcome FROM account_audit_events
            WHERE (@before IS NULL OR id<@before)
              AND (@area IS NULL OR action=@area OR left(action, length(@area)+1)=@area || '.')
              AND (@account IS NULL OR actor_user_id=@account OR target_user_id=@account)
            ORDER BY id DESC LIMIT @limit
            """, connection);
        command.Parameters.Add("before", NpgsqlDbType.Bigint).Value = (object?)before ?? DBNull.Value;
        command.Parameters.Add("area", NpgsqlDbType.Text).Value = (object?)area ?? DBNull.Value;
        command.Parameters.Add("account", NpgsqlDbType.Uuid).Value = (object?)account ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<AccountAuditView>();
        while (await reader.ReadAsync(cancellationToken))
            events.Add(new AccountAuditView(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6)));
        return events;
    }

    /// <summary>The operator's bootstrap of an established account: names it and issues one short-lived setup capability.</summary>
    internal async Task<InvitationIssued?> OperatorBootstrapAsync(Guid target, string username, string? displayName, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null || row.Value.State != AccountStates.Pending || row.Value.Origin != "bootstrap") return null;
        await using (var name = new NpgsqlCommand("""
            UPDATE users SET username=@username, normalized_username=@normalized, display_name=COALESCE(@display, display_name), role='Administrator',
                concurrency_stamp=@next, updated_at=@now
            WHERE id=@id
            """, connection, transaction))
        {
            name.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            name.Parameters.AddWithValue("username", username);
            name.Parameters.AddWithValue("normalized", AccountNames.NormalizeUsername(username));
            // An existing owner keeps the name it already has unless the operator names a new one.
            name.Parameters.Add(new NpgsqlParameter<string?>("display", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = displayName });
            name.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            name.Parameters.AddWithValue("id", target);
            await name.ExecuteNonQueryAsync(cancellationToken);
        }
        var issued = await InsertInvitationAsync(connection, transaction, target, "bootstrap", null, OperatorCapabilityLifetime, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(connection, transaction, null, "account.operator.bootstrap", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return issued;
    }

    /// <summary>
    /// A new installation's first account (spec 5.2 has no first-visitor election, so only the operator can do this). Refused
    /// once any account exists: an existing owner is bootstrapped by UUID, and later accounts are invited.
    /// </summary>
    internal async Task<InvitationIssued?> OperatorBootstrapNewInstanceAsync(string username, string displayName, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var now = timeProvider.GetUtcNow();
        await using var scope = await OwnerDb.BeginAsync(_connectionString, id, cancellationToken);
        await TakeLifecycleLockAsync(scope.Connection, scope.Transaction, cancellationToken);
        await using (var any = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM users)", scope.Connection, scope.Transaction))
            if (await any.ExecuteScalarAsync(cancellationToken) is true) return null;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO users (id, username, normalized_username, display_name, role, state, concurrency_stamp, origin, created_at, updated_at)
            VALUES (@id, @username, @normalized, @display, 'Administrator', 'pending', @stamp, 'bootstrap', @now, @now)
            """, scope.Connection, scope.Transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("username", username);
            insert.Parameters.AddWithValue("normalized", AccountNames.NormalizeUsername(username));
            insert.Parameters.AddWithValue("display", displayName);
            insert.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await InsertCredentialRowAsync(scope, id, cancellationToken);
        await ProvisionPrivateStateAsync(scope, id, cancellationToken);
        var issued = await InsertInvitationAsync(scope.Connection, scope.Transaction, id, "bootstrap", null, OperatorCapabilityLifetime, now, cancellationToken);
        await AuditAsync(scope.Connection, scope.Transaction, null, "account.operator.bootstrap", id, "account", "applied", null, cancellationToken);
        await scope.CommitAsync(cancellationToken);
        return issued;
    }

    /// <summary>Operator recovery after loss of every recovery method. Old credentials and sessions stop working now.</summary>
    internal async Task<InvitationIssued?> OperatorRecoverAsync(Guid target, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var row = await LockAccountAsync(connection, transaction, target, cancellationToken);
        if (row is null || row.Value.State == AccountStates.Deleting) return null;
        await using (var wipe = new NpgsqlCommand(
            "UPDATE user_credentials SET password_hash=NULL, security_stamp=@stamp, access_failed_count=0, lockout_end=NULL WHERE user_id=@id",
            connection, transaction))
        {
            wipe.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            wipe.Parameters.AddWithValue("id", target);
            await wipe.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeSessionsCoreAsync(connection, transaction, target, null, cancellationToken);
        var issued = await InsertInvitationAsync(connection, transaction, target, "operator_recovery", null, OperatorCapabilityLifetime, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(connection, transaction, null, "account.operator.recover", target, "account", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return issued;
    }

    internal async Task AuditAsync(Guid? actor, string action, Guid? target, string? resourceClass, string outcome, object? metadata, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await AuditAsync(connection, null, actor, action, target, resourceClass, outcome, metadata, cancellationToken);
    }

    internal static async Task AuditAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid? actor, string action, Guid? target,
        string? resourceClass, string outcome, object? metadata, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO account_audit_events (actor_user_id, action, target_user_id, resource_class, outcome, metadata)
            VALUES (@actor, @action, @target, @resource, @outcome, @metadata::jsonb)
            """, connection, transaction);
        command.Parameters.Add("actor", NpgsqlDbType.Uuid).Value = (object?)actor ?? DBNull.Value;
        command.Parameters.AddWithValue("action", action);
        command.Parameters.Add("target", NpgsqlDbType.Uuid).Value = (object?)target ?? DBNull.Value;
        command.Parameters.Add("resource", NpgsqlDbType.Text).Value = (object?)resourceClass ?? DBNull.Value;
        command.Parameters.AddWithValue("outcome", outcome);
        command.Parameters.AddWithValue("metadata", JsonSerializer.Serialize(metadata ?? new { }));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> RevokeSessionsCoreAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid target, Guid? keepSession, CancellationToken cancellationToken)
    {
        await using var revoke = new NpgsqlCommand("""
            UPDATE user_sessions SET revoked_at=clock_timestamp()
            WHERE user_id=@user AND revoked_at IS NULL AND (@keep IS NULL OR id<>@keep)
            """, connection, transaction);
        revoke.Parameters.AddWithValue("user", target);
        revoke.Parameters.Add("keep", NpgsqlDbType.Uuid).Value = (object?)keepSession ?? DBNull.Value;
        return await revoke.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task TakeLifecycleLockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction);
        command.Parameters.AddWithValue("key", LifecycleLockKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<(string Role, string State, string Origin, DateTimeOffset? ActivatedAt)?> LockAccountAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT role, state, origin, activated_at FROM users WHERE id=@id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
    }

    // "Usable" means it can actually sign in now. A pending replacement does not count.
    private static async Task<bool> AnotherUsableAdministratorAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid excluded, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM users u JOIN user_credentials c ON c.user_id=u.id
                WHERE u.id<>@id AND u.role='Administrator' AND u.state='active' AND c.password_hash IS NOT NULL)
            """, connection, transaction);
        command.Parameters.AddWithValue("id", excluded);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}

/// <summary>Validation of per-account CIDR ranges. Deny rules still outrank anything accepted here.</summary>
internal static class AccountNetworkAllowlist
{
    // Never allowable, in whole or in part. The deny rules name specific protected addresses and the default policy's
    // exceptions no longer apply to an allowed range, so 169.0.0.0/8 or 0.0.0.0/1 would reopen what these cover.
    private static readonly IPNetwork[] Refused =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("::/128"), IPNetwork.Parse("::1/128"), IPNetwork.Parse("::ffff:0:0/96"), IPNetwork.Parse("fe80::/10"), IPNetwork.Parse("ff00::/8")
    ];

    internal static bool TryCanonicalize(IReadOnlyList<string> entries, out IPNetwork[] ranges)
    {
        ranges = [];
        if (entries.Count > AccountStore.MaximumAllowlistEntries) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IPNetwork>(entries.Count);
        foreach (var entry in entries)
        {
            if (!IPNetwork.TryParse(entry, out var parsed)) return false;
            if (Refused.Any(refused => Overlap(refused, parsed))) return false;
            if (!seen.Add(parsed.ToString())) continue;
            result.Add(parsed);
        }
        ranges = result.ToArray();
        return true;
    }

    // Compared bit by bit: IPNetwork.Contains misanswers IPv4-mapped IPv6 addresses (2001:db8::/32 "contains" ::ffff:0:0).
    private static bool Overlap(IPNetwork first, IPNetwork second)
    {
        var (a, b) = (first.BaseAddress.GetAddressBytes(), second.BaseAddress.GetAddressBytes());
        if (a.Length != b.Length) return false;
        var bits = Math.Min(first.PrefixLength, second.PrefixLength);
        for (var index = 0; bits > 0; index++, bits -= 8)
            if (((a[index] ^ b[index]) & (bits >= 8 ? 0xFF : 0xFF << (8 - bits))) != 0) return false;
        return true;
    }
}
