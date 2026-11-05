using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Npgsql;

/// <summary>
/// Identity's custom persistence over the deliberate non-content account path. Implements only the
/// interfaces shipped features use. <see cref="UpdateAsync"/> enforces the concurrency stamp, so a
/// manager method that lost a race fails instead of overwriting.
/// </summary>
internal sealed class HarnessUserStore(IConfiguration configuration) :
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
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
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
        var next = Guid.NewGuid().ToString("N");
        update.Parameters.AddWithValue("next", next);
        update.Parameters.AddWithValue("expected", user.ConcurrencyStamp);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            return IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
        await using var credentials = new NpgsqlCommand("""
            UPDATE user_credentials SET password_hash=@hash, security_stamp=@stamp,
                access_failed_count=@failed, lockout_end=@lockout
            WHERE user_id=@id
            """, connection, transaction);
        credentials.Parameters.AddWithValue("id", user.Id);
        credentials.Parameters.AddWithValue("hash", (object?)user.PasswordHash ?? DBNull.Value);
        credentials.Parameters.AddWithValue("stamp", user.SecurityStamp);
        credentials.Parameters.AddWithValue("failed", user.AccessFailedCount);
        credentials.Parameters.AddWithValue("lockout", (object?)user.LockoutEnd ?? DBNull.Value);
        if (await credentials.ExecuteNonQueryAsync(cancellationToken) != 1)
            return IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
        await transaction.CommitAsync(cancellationToken);
        user.ConcurrencyStamp = next;
        return IdentityResult.Success;
    }

    public Task<IdentityResult> DeleteAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Account deletion is the settled lifecycle in AccountDeletion, never a store call.");

    public async Task<HarnessAccount?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
        Guid.TryParse(userId, out var id) ? await ReadOneAsync(SelectAccount + " WHERE u.id=@value", id, cancellationToken) : null;

    public Task<HarnessAccount?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
        ReadOneAsync(SelectAccount + " WHERE u.normalized_username=@value", normalizedUserName, cancellationToken);

    private async Task<HarnessAccount?> ReadOneAsync(string sql, object value, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("value", value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAccount(reader) : null;
    }

    internal static HarnessAccount ReadAccount(NpgsqlDataReader reader) => new()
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
    public Task SetLockoutEndDateAsync(HarnessAccount user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken)
    {
        user.LockoutEnd = lockoutEnd;
        return Task.CompletedTask;
    }
    public Task<int> IncrementAccessFailedCountAsync(HarnessAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(++user.AccessFailedCount);
    public Task ResetAccessFailedCountAsync(HarnessAccount user, CancellationToken cancellationToken)
    {
        user.AccessFailedCount = 0;
        return Task.CompletedTask;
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
