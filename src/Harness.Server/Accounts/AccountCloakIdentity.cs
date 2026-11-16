using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// An account's own Cloak user id (owner decision 2026-11-15, docs/accounts.md "Cloak user id"): the person enters it on the
/// Account page so Harness can tell them apart from other participants of a group channel. Stored on <c>users</c> as Cloak
/// compares ids, 32 lowercase hex digits without hyphens (<see cref="AudienceRoster.NormalizedId"/>), unique among the
/// instance's accounts. Account data, not private content: <c>users</c> carries no row-level security.
/// </summary>
internal static partial class AccountCloakIdentity
{
    // Schema 41.
    internal const string SchemaSql = """
        ALTER TABLE users ADD COLUMN IF NOT EXISTS cloak_user_id text;
        DO $cloak$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'users_cloak_user_id_check' AND conrelid = 'users'::regclass) THEN
                ALTER TABLE users ADD CONSTRAINT users_cloak_user_id_check CHECK (cloak_user_id ~ '^[0-9a-f]{32}$');
            END IF;
        END $cloak$;
        CREATE UNIQUE INDEX IF NOT EXISTS users_cloak_user_id_unique_idx ON users (cloak_user_id);
        """;

    // A Cloak user id is a UUID; the SDK hands it out undashed and lowercase, the web client shows it dashed.
    [GeneratedRegex("^(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$")]
    private static partial Regex CloakUserIdShape();

    /// <summary>
    /// The stored form of an entered id: trimmed, hyphens removed, lowercase. Null input or only whitespace clears it
    /// (<paramref name="normalized"/> null). False for anything that is not a Cloak user id.
    /// </summary>
    internal static bool TryNormalize(string? value, out string? normalized)
    {
        normalized = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return true;
        if (!CloakUserIdShape().IsMatch(trimmed)) return false;
        normalized = AudienceRoster.NormalizedId(trimmed);
        return true;
    }

    internal enum SetOutcome { Saved, Taken, NotFound }

    internal static async Task<string?> GetAsync(string connectionString, Guid userId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT cloak_user_id FROM users WHERE id = @user;", connection);
        command.Parameters.AddWithValue("user", userId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Sets or clears (<paramref name="normalized"/> null) the account's id; an id another account holds is refused.</summary>
    internal static async Task<SetOutcome> SetAsync(string connectionString, Guid userId, string? normalized, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        int updated;
        try
        {
            await using var command = new NpgsqlCommand("""
                UPDATE users SET cloak_user_id = @cloak, updated_at = clock_timestamp()
                WHERE id = @user AND cloak_user_id IS DISTINCT FROM @cloak;
                """, connection, transaction);
            command.Parameters.AddWithValue("user", userId);
            command.Parameters.Add("cloak", NpgsqlDbType.Text).Value = (object?)normalized ?? DBNull.Value;
            updated = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return SetOutcome.Taken;
        }
        if (updated == 0)
        {
            // Unchanged, or no such account.
            await using var exists = new NpgsqlCommand("SELECT 1 FROM users WHERE id = @user;", connection, transaction);
            exists.Parameters.AddWithValue("user", userId);
            return await exists.ExecuteScalarAsync(cancellationToken) is null ? SetOutcome.NotFound : SetOutcome.Saved;
        }
        // The audit says that it changed, never the id.
        await AccountStore.AuditAsync(connection, transaction, userId, "account.cloak_user_id", userId, "account", "applied",
            new { set = normalized is not null }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SetOutcome.Saved;
    }

    /// <summary>
    /// The configured Cloak user id of a channel binding's owner (normalized as <see cref="AudienceRoster.NormalizedId"/>),
    /// or null when the binding is absent or its owner has none. A sender is the owner when
    /// <c>AudienceRoster.NormalizedId(nativeUserId)</c> equals it. Only Cloak bindings are matched: another channel
    /// type's native ids are a different namespace.
    /// </summary>
    internal static async Task<string?> ResolveBindingOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid bindingId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT owner.cloak_user_id
            FROM channel_bindings binding
            JOIN channel_accounts account ON account.id = binding.account_id
            JOIN users owner ON owner.id = binding.owner_user_id
            WHERE binding.id = @binding AND account.type = 'cloak';
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", bindingId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
