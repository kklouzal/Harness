using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Npgsql;

/// <summary>
/// Identity's custom persistence over the deliberate non-content account path. Implements only the
/// interfaces shipped features use. <see cref="UpdateAsync"/> writes only what a manager changed since
/// the read: account fields under the concurrency stamp, credentials only while they are still the ones
/// read, so a manager method that lost a race fails instead of writing back a stale copy. Lockout
/// counters are written at once, in single statements, never from a copy.
/// </summary>
internal sealed class HarnessUserStore(IConfiguration configuration, IOptions<IdentityOptions> identityOptions) :
    IUserPasswordStore<HarnessAccount>,
    IUserSecurityStampStore<HarnessAccount>,
    IUserLockoutStore<HarnessAccount>,
    IUserEmailStore<HarnessAccount>,
    IUserRoleStore<HarnessAccount>,
    IProtectedUserStore<HarnessAccount>
{
    private const string SelectAccount = """
        SELECT u.id, u.username, u.normalized_username, u.display_name, u.role, u.state,
               u.authorization_revision, u.recovery_email, u.normalized_recovery_email,
               u.recovery_email_confirmed, u.concurrency_stamp,
               c.password_hash, c.security_stamp, c.access_failed_count, c.lockout_end
        FROM users u JOIN user_credentials c ON c.user_id = u.id
        """;

    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    public void Dispose() { }

    public Task<string> GetUserIdAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.Id.ToString("D"));
    public Task<string?> GetUserNameAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(user.Username);
    public Task SetUserNameAsync(HarnessAccount user, string? userName, CancellationToken cancellationToken)
    {
        user.Username = userName ?? throw new ArgumentNullException(nameof(userName));
        return Task.CompletedTask;
    }
    public Task<string?> GetNormalizedUserNameAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(user.NormalizedUsername);
    public Task SetNormalizedUserNameAsync(HarnessAccount user, string? normalizedName, CancellationToken cancellationToken)
    {
        user.NormalizedUsername = normalizedName ?? throw new ArgumentNullException(nameof(normalizedName));
        return Task.CompletedTask;
    }

    public Task<IdentityResult> CreateAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Accounts are created by AccountStore, in one transaction with their private default agent.");

    public async Task<IdentityResult> UpdateAsync(HarnessAccount user, CancellationToken cancellationToken)
    {
        var stored = user.Stored ?? throw new InvalidOperationException("Only an account this store read can be updated.");
        var current = user.Values();
        var credentialsChanged = current.PasswordHash != stored.PasswordHash || current.SecurityStamp != stored.SecurityStamp;
        var accountChanged = current with { PasswordHash = stored.PasswordHash, SecurityStamp = stored.SecurityStamp } != stored;
        if (!credentialsChanged && !accountChanged) return IdentityResult.Success;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var next = Guid.NewGuid().ToString("N");
        if (accountChanged)
        {
            await using var update = new NpgsqlCommand("""
                UPDATE users SET username=@username, normalized_username=@normalized, display_name=@display,
                    recovery_email=@email, normalized_recovery_email=@normalized_email,
                    recovery_email_confirmed=@confirmed, concurrency_stamp=@next, updated_at=clock_timestamp()
                WHERE id=@id AND concurrency_stamp=@expected
                """, connection, transaction);
            update.Parameters.AddWithValue("id", user.Id);
            update.Parameters.AddWithValue("username", user.Username);
            update.Parameters.AddWithValue("normalized", user.NormalizedUsername);
            update.Parameters.AddWithValue("display", user.DisplayName);
            update.Parameters.AddWithValue("email", (object?)user.RecoveryEmail ?? DBNull.Value);
            update.Parameters.AddWithValue("normalized_email", (object?)user.NormalizedRecoveryEmail ?? DBNull.Value);
            update.Parameters.AddWithValue("confirmed", user.RecoveryEmailConfirmed);
            update.Parameters.AddWithValue("next", next);
            update.Parameters.AddWithValue("expected", user.ConcurrencyStamp);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                return IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
        }
        if (credentialsChanged)
        {
            // Only over the credentials this copy read: a reset, recovery or address change since then wins.
            await using var credentials = new NpgsqlCommand("""
                UPDATE user_credentials SET password_hash=@hash, security_stamp=@stamp
                WHERE user_id=@id AND security_stamp=@read_stamp AND password_hash IS NOT DISTINCT FROM @read_hash
                """, connection, transaction);
            credentials.Parameters.AddWithValue("id", user.Id);
            credentials.Parameters.AddWithValue("hash", (object?)user.PasswordHash ?? DBNull.Value);
            credentials.Parameters.AddWithValue("stamp", user.SecurityStamp);
            credentials.Parameters.AddWithValue("read_stamp", stored.SecurityStamp);
            credentials.Parameters.Add(new NpgsqlParameter<string?>("read_hash", NpgsqlTypes.NpgsqlDbType.Text) { TypedValue = stored.PasswordHash });
            if (await credentials.ExecuteNonQueryAsync(cancellationToken) != 1)
                return IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
            // A new stamp ends every session in the same commit (spec 5.3): the rows say so, not only a stamp a later write moves.
            if (current.SecurityStamp != stored.SecurityStamp)
            {
                await using var revoke = new NpgsqlCommand(
                    "UPDATE user_sessions SET revoked_at=clock_timestamp() WHERE user_id=@id AND revoked_at IS NULL", connection, transaction);
                revoke.Parameters.AddWithValue("id", user.Id);
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        if (accountChanged) user.ConcurrencyStamp = next;
        user.Stored = current;
        return IdentityResult.Success;
    }

    public Task<IdentityResult> DeleteAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Account deletion is the settled lifecycle in AccountLifecycle and AccountPurge, never a store call.");

    public async Task<HarnessAccount?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
        Guid.TryParse(userId, out var id) ? await ReadOneAsync(SelectAccount + " WHERE u.id=@value", id, cancellationToken) : null;

    public Task<HarnessAccount?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
        ReadOneAsync(SelectAccount + " WHERE u.normalized_username=@value", normalizedUserName, cancellationToken);

    private async Task<HarnessAccount?> ReadOneAsync(string sql, object value, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader) : null;
    }

    private static HarnessAccount ReadAccount(NpgsqlDataReader reader)
    {
        var account = ReadColumns(reader);
        account.Stored = account.Values();
        return account;
    }

    private static HarnessAccount ReadColumns(NpgsqlDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        Username = reader.GetString(1),
        NormalizedUsername = reader.GetString(2),
        DisplayName = reader.GetString(3),
        Role = reader.GetString(4),
        State = reader.GetString(5),
        AuthorizationRevision = reader.GetInt64(6),
        RecoveryEmail = reader.IsDBNull(7) ? null : reader.GetString(7),
        NormalizedRecoveryEmail = reader.IsDBNull(8) ? null : reader.GetString(8),
        RecoveryEmailConfirmed = reader.GetBoolean(9),
        ConcurrencyStamp = reader.GetString(10),
        PasswordHash = reader.IsDBNull(11) ? null : reader.GetString(11),
        SecurityStamp = reader.GetString(12),
        AccessFailedCount = reader.GetInt32(13),
        LockoutEnd = reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14)
    };

    public Task SetPasswordHashAsync(HarnessAccount user, string? passwordHash, CancellationToken cancellationToken)
    {
        user.PasswordHash = passwordHash;
        return Task.CompletedTask;
    }
    public Task<string?> GetPasswordHashAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.PasswordHash);
    public Task<bool> HasPasswordAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.PasswordHash is not null);

    public Task SetSecurityStampAsync(HarnessAccount user, string stamp, CancellationToken cancellationToken)
    {
        user.SecurityStamp = stamp;
        return Task.CompletedTask;
    }
    public Task<string?> GetSecurityStampAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(user.SecurityStamp);

    public Task<DateTimeOffset?> GetLockoutEndDateAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.LockoutEnd);
    public async Task SetLockoutEndDateAsync(HarnessAccount user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("UPDATE user_credentials SET lockout_end=@end WHERE user_id=@id", connection);
        command.Parameters.AddWithValue("id", user.Id);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset?>("end", NpgsqlTypes.NpgsqlDbType.TimestampTz) { TypedValue = lockoutEnd });
        await command.ExecuteNonQueryAsync(cancellationToken);
        user.LockoutEnd = lockoutEnd;
    }

    // One statement, so concurrent failures all count; the one that reaches the limit starts the lockout and restarts the count
    // in it (spec 20.3). The count returned is what is stored, so it stays below the limit and the manager does not lock out
    // again from its copy; its lockout check reads the end set here.
    public async Task<int> IncrementAccessFailedCountAsync(HarnessAccount user, CancellationToken cancellationToken)
    {
        var lockout = identityOptions.Value.Lockout;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE user_credentials SET
                access_failed_count = CASE WHEN access_failed_count + 1 >= @limit THEN 0 ELSE access_failed_count + 1 END,
                lockout_end = CASE WHEN access_failed_count + 1 >= @limit THEN @end ELSE lockout_end END
            WHERE user_id=@id
            RETURNING access_failed_count, lockout_end
            """, connection);
        command.Parameters.AddWithValue("id", user.Id);
        command.Parameters.AddWithValue("limit", lockout.MaxFailedAccessAttempts);
        // The wall clock, as the manager's own lockout check reads it.
        command.Parameters.AddWithValue("end", DateTimeOffset.UtcNow + lockout.DefaultLockoutTimeSpan);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("The account has no credential row.");
        user.AccessFailedCount = reader.GetInt32(0);
        user.LockoutEnd = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
        return user.AccessFailedCount;
    }

    public async Task ResetAccessFailedCountAsync(HarnessAccount user, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("UPDATE user_credentials SET access_failed_count=0 WHERE user_id=@id", connection);
        command.Parameters.AddWithValue("id", user.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
        user.AccessFailedCount = 0;
    }
    public Task<int> GetAccessFailedCountAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.AccessFailedCount);
    public Task<bool> GetLockoutEnabledAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(true);
    public Task SetLockoutEnabledAsync(HarnessAccount user, bool enabled, CancellationToken cancellationToken) =>
        enabled ? Task.CompletedTask : throw new NotSupportedException("Login lockout cannot be disabled per account.");

    public Task SetEmailAsync(HarnessAccount user, string? email, CancellationToken cancellationToken)
    {
        user.RecoveryEmail = email;
        return Task.CompletedTask;
    }
    public Task<string?> GetEmailAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.RecoveryEmail);
    public Task<bool> GetEmailConfirmedAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.RecoveryEmailConfirmed);
    public Task SetEmailConfirmedAsync(HarnessAccount user, bool confirmed, CancellationToken cancellationToken)
    {
        user.RecoveryEmailConfirmed = confirmed;
        return Task.CompletedTask;
    }
    // Email is not a login or ownership lookup key and need not be unique.
    public Task<HarnessAccount?> FindByEmailAsync(string normalizedEmail, CancellationToken cancellationToken) =>
        Task.FromResult<HarnessAccount?>(null);
    public Task<string?> GetNormalizedEmailAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.NormalizedRecoveryEmail);
    public Task SetNormalizedEmailAsync(HarnessAccount user, string? normalizedEmail, CancellationToken cancellationToken)
    {
        user.NormalizedRecoveryEmail = normalizedEmail;
        return Task.CompletedTask;
    }

    // The scalar role projected for the framework. Roles change only through AccountStore.
    public Task AddToRoleAsync(HarnessAccount user, string roleName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Roles change through AccountStore.");
    public Task RemoveFromRoleAsync(HarnessAccount user, string roleName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Roles change through AccountStore.");
    public Task<IList<string>> GetRolesAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult<IList<string>>([user.Role]);
    public Task<bool> IsInRoleAsync(HarnessAccount user, string roleName, CancellationToken cancellationToken) =>
        Task.FromResult(string.Equals(user.Role, roleName, StringComparison.OrdinalIgnoreCase));
    public Task<IList<HarnessAccount>> GetUsersInRoleAsync(string roleName, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Listings use AccountStore projections.");
}

/// <summary>Usernames normalize by the single account grammar, not Identity's default upper-casing.</summary>
internal sealed class HarnessLookupNormalizer : ILookupNormalizer
{
    public string? NormalizeName(string? name) => name is null ? null : AccountNames.NormalizeUsername(name);
    public string? NormalizeEmail(string? email) => email is null ? null : AccountNames.NormalizeEmail(email);
}

/// <summary>Claims come from the session, not the Identity factory; this exists for framework completeness.</summary>
internal sealed class HarnessClaimsFactory : IUserClaimsPrincipalFactory<HarnessAccount>
{
    public Task<ClaimsPrincipal> CreateAsync(HarnessAccount user) =>
        Task.FromResult(AccountPrincipal.Create(user, Guid.NewGuid()));
}
