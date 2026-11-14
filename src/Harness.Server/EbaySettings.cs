using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed record EbaySettingsView(Guid Revision, bool Enabled, string? ClientId, bool SecretConfigured, string Marketplace,
    string[] Marketplaces);
internal sealed record EbaySettingsUpdate(Guid ExpectedRevision, bool Enabled, string Marketplace, string CredentialAction = "keep",
    string? ClientId = null, string? ClientSecret = null)
{
    // Exception/log interpolation must not reveal a posted credential.
    public override string ToString() => "EbaySettingsUpdate [credential redacted]";
}

/// <summary>The saved configuration with the decrypted keyset, for one operation; never logged.</summary>
internal sealed record EbayConfiguration(Guid Revision, bool Enabled, string Marketplace, EbayCredentials? Credentials)
{
    internal EbaySettingsView Public() => new(Revision, Enabled, Credentials?.ClientId, Credentials is not null, Marketplace, EbayMarketplaces.All);
    public override string ToString() => "EbayConfiguration [credential redacted]";
}

// The instance's eBay keyset (docs/ebay.md): one row in ebay_settings, an unprotected instance table like
// account_mail_settings. The Client Secret is stored only as CredentialProtector ciphertext bound to its Client ID, so a
// database copy reveals no secret and a row edited to another Client ID cannot decrypt. Writes compare the revision the
// Administrator loaded (optimistic concurrency) under the row lock and are audited without values.
internal sealed class EbaySettingsStore(IConfiguration configuration, CredentialProtector protector)
{
    internal const int MaximumClientIdLength = 256;
    internal const int MaximumSecretLength = 1024;
    private const string SecretContext = "harness:ebay-client-secret:v1:";

    // Schema 33. Applied by every migration (idempotent); EbaySettingsStore.DownSql is the release's down step.
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS ebay_settings (
            singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
            revision uuid NOT NULL,
            enabled boolean NOT NULL,
            marketplace text NOT NULL CHECK (marketplace ~ '^EBAY_[A-Z]{2}$'),
            client_id text CHECK (char_length(client_id) BETWEEN 1 AND 256),
            protected_client_secret bytea CHECK (octet_length(protected_client_secret) BETWEEN 38 AND 1061),
            updated_by uuid,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT ebay_settings_keyset_check CHECK ((client_id IS NULL) = (protected_client_secret IS NULL)),
            CONSTRAINT ebay_settings_enabled_check CHECK (NOT enabled OR client_id IS NOT NULL)
        );
        """;
    internal const string DownSql = "DROP TABLE IF EXISTS ebay_settings;";

    private string ConnectionString => ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>
    /// True while an enabled keyset is saved: the condition for offering ebay_search. Read in the caller's transaction (an
    /// owner's, for the tool catalogue); the table is instance configuration every owner reads.
    /// </summary>
    internal static async Task<bool> ConfiguredAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM ebay_settings WHERE enabled AND protected_client_secret IS NOT NULL)", connection, transaction);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The saved configuration; with <paramref name="decrypt"/> the keyset too (a protection failure is reported).</summary>
    internal async Task<EbayConfiguration> ReadAsync(bool decrypt, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        return await ReadCoreAsync(connection, null, decrypt, forUpdate: false, cancellationToken);
    }

    internal async Task<EbaySettingsView> UpdateAsync(Guid actor, EbaySettingsUpdate update, Action committed, CancellationToken cancellationToken)
    {
        if (!EbayMarketplaces.Currencies.ContainsKey(update.Marketplace ?? "")
            || update.CredentialAction is not ("keep" or "replace" or "remove")
            || update.CredentialAction == "replace" && (!ValidCredential(update.ClientId, MaximumClientIdLength) || !ValidCredential(update.ClientSecret, MaximumSecretLength))
            || update.CredentialAction != "replace" && (update.ClientId is not null || update.ClientSecret is not null))
            throw new EbayException("invalid_settings", "Choose a supported marketplace and a credential action. A replacement needs both the Client ID "
                + "(up to 256) and the Client Secret (up to 1,024): printable ASCII without spaces. Use Remove keyset to clear them.");
        byte[]? ciphertext = null;
        if (update.CredentialAction == "replace")
        {
            var plaintext = Encoding.UTF8.GetBytes(update.ClientSecret!);
            try { ciphertext = protector.Protect(plaintext, SecretContext + update.ClientId); }
            catch (CredentialProtectionException failure)
            { throw new EbayException("credential_storage_unavailable", "The keyset cannot be stored: " + failure.Message); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        await using var connection = await SystemDb.OpenAsync(ConnectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var previous = await ReadCoreAsync(connection, transaction, decrypt: false, forUpdate: true, cancellationToken);
        if (previous.Revision != update.ExpectedRevision)
            throw new EbayException("settings_conflict", "eBay settings changed since they were loaded. Reload before saving; nothing was changed.");
        var keyset = update.CredentialAction switch { "replace" => true, "remove" => false, _ => previous.Credentials is not null };
        if (update.Enabled && !keyset)
            throw new EbayException("invalid_settings", "Save a Client ID and Client Secret before enabling ebay_search, or disable it while removing the keyset.");
        var revision = Guid.NewGuid();
        // A plain UPDATE of the locked row (or the first INSERT): an INSERT ... ON CONFLICT would check its proposed row,
        // keyset-less, against ebay_settings_enabled_check before finding the conflict.
        var credentials = update.CredentialAction == "keep" ? "" : ", client_id=@client, protected_client_secret=@secret";
        await using (var command = new NpgsqlCommand(previous.Revision == Guid.Empty
            ? """
              INSERT INTO ebay_settings (singleton, revision, enabled, marketplace, client_id, protected_client_secret, updated_by)
              VALUES (TRUE, @revision, @enabled, @marketplace, @client, @secret, @actor)
              """
            : $"""
              UPDATE ebay_settings SET revision=@revision, enabled=@enabled, marketplace=@marketplace{credentials},
                  updated_by=@actor, updated_at=clock_timestamp()
              """, connection, transaction))
        {
            command.Parameters.AddWithValue("revision", revision);
            command.Parameters.AddWithValue("enabled", update.Enabled);
            command.Parameters.AddWithValue("marketplace", update.Marketplace!);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.Add("client", NpgsqlDbType.Text).Value = (object?)(keyset ? update.ClientId : null) ?? DBNull.Value;
            command.Parameters.Add("secret", NpgsqlDbType.Bytea).Value = (object?)ciphertext ?? DBNull.Value;
            // Two first saves at once: the row lock had no row to hold, so the second INSERT meets the first's row.
            try { await command.ExecuteNonQueryAsync(cancellationToken); }
            catch (PostgresException failure) when (failure.SqlState == PostgresErrorCodes.UniqueViolation)
            { throw new EbayException("settings_conflict", "eBay settings changed since they were loaded. Reload before saving; nothing was changed."); }
        }
        // Names the change, never a value.
        await AccountStore.AuditAsync(connection, transaction, actor, "ebay.settings.save", null, "ebay", "applied",
            new { update.Enabled, update.Marketplace, keyset = update.CredentialAction }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        committed();
        var clientId = update.CredentialAction switch { "replace" => update.ClientId, "remove" => null, _ => previous.Credentials?.ClientId };
        return new(revision, update.Enabled, clientId, clientId is not null, update.Marketplace!, EbayMarketplaces.All);
    }

    private async Task<EbayConfiguration> ReadCoreAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, bool decrypt, bool forUpdate,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT revision, enabled, marketplace, client_id, protected_client_secret FROM ebay_settings" + (forUpdate ? " FOR UPDATE" : ""),
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return new(Guid.Empty, false, EbayMarketplaces.Default, null);
        var marketplace = reader.GetString(2);
        if (!EbayMarketplaces.Currencies.ContainsKey(marketplace)) marketplace = EbayMarketplaces.Default;
        var clientId = reader.IsDBNull(3) ? null : reader.GetString(3);
        EbayCredentials? credentials = null;
        if (clientId is not null)
        {
            var secret = "";
            if (decrypt)
            {
                byte[] plaintext;
                try { plaintext = protector.Unprotect(reader.GetFieldValue<byte[]>(4), SecretContext + clientId, MaximumSecretLength); }
                catch (CredentialProtectionException failure)
                {
                    throw new EbayException("credential_storage_unavailable", failure.Failure switch
                    {
                        CredentialProtectionFailure.Unavailable => "The saved eBay keyset cannot be read: " + failure.Message,
                        CredentialProtectionFailure.KeyChanged => "The saved eBay Client Secret was encrypted with a different credential key. An Administrator must enter it again in Settings → eBay.",
                        _ => "The saved eBay Client Secret cannot be decrypted. An Administrator must enter the keyset again in Settings → eBay."
                    });
                }
                try { secret = Encoding.UTF8.GetString(plaintext); }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            credentials = new(clientId, secret, marketplace);
        }
        return new(reader.GetGuid(0), reader.GetBoolean(1), marketplace, credentials);
    }

    internal static bool ValidCredential(string? value, int maximumLength) =>
        value is { Length: > 0 } && value.Length <= maximumLength && value.All(character => character is >= '!' and <= '~');
}
