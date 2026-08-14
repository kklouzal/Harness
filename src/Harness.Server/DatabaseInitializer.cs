using Npgsql;

internal sealed class DatabaseInitializer(
    IConfiguration configuration,
    CurrentIdentity currentIdentity,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    private const string BootstrapSql = """
        CREATE TABLE IF NOT EXISTS users (
            id uuid PRIMARY KEY,
            trusted_lan_identity_key text NOT NULL UNIQUE,
            display_name text NOT NULL
        );

        CREATE TABLE IF NOT EXISTS agents (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            name text NOT NULL CHECK (name = btrim(name) AND char_length(name) BETWEEN 1 AND 100),
            system_prompt text NOT NULL CHECK (char_length(system_prompt) <= 10000),
            UNIQUE (id, owner_user_id)
        );

        CREATE INDEX IF NOT EXISTS agents_owner_name_idx
            ON agents (owner_user_id, name, id);

        CREATE TABLE IF NOT EXISTS conversations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            title text NOT NULL CHECK (title = btrim(title) AND char_length(title) BETWEEN 1 AND 200),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id)
        );

        CREATE INDEX IF NOT EXISTS conversations_owner_agent_title_idx
            ON conversations (owner_user_id, agent_id, title, id);

        CREATE TABLE IF NOT EXISTS messages (
            id uuid PRIMARY KEY,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            role text NOT NULL CONSTRAINT messages_role_check CHECK (role IN ('user', 'assistant')),
            content text NOT NULL CHECK (btrim(content) <> '' AND char_length(content) <= 20000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        DO $migration$
        DECLARE
            role_attnum smallint;
            role_constraint record;
        BEGIN
            SELECT attnum::smallint
            INTO role_attnum
            FROM pg_attribute
            WHERE attrelid = 'messages'::regclass
              AND attname = 'role'
              AND NOT attisdropped;

            FOR role_constraint IN
                SELECT conname
                FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND contype = 'c'
                  AND conkey = ARRAY[role_attnum]::smallint[]
            LOOP
                EXECUTE format(
                    'ALTER TABLE messages DROP CONSTRAINT %I',
                    role_constraint.conname);
            END LOOP;
        END
        $migration$;

        ALTER TABLE messages ADD CONSTRAINT messages_role_check
            CHECK (role IN ('user', 'assistant'));

        CREATE INDEX IF NOT EXISTS messages_conversation_order_idx
            ON messages (conversation_id, created_at, id);

        CREATE TABLE IF NOT EXISTS runs (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            status text NOT NULL CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            error text CHECK (error IS NULL OR char_length(error) <= 1000),
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS runs_owner_conversation_order_idx
            ON runs (owner_user_id, conversation_id, created_at, id);

        CREATE UNIQUE INDEX IF NOT EXISTS runs_one_active_per_conversation_idx
            ON runs (conversation_id)
            WHERE status IN ('queued', 'running');

        INSERT INTO users (id, trusted_lan_identity_key, display_name)
        VALUES (@id, @identity_key, @display_name)
        ON CONFLICT (trusted_lan_identity_key) DO UPDATE
        SET display_name = EXCLUDED.display_name
        RETURNING id, display_name;
        """;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var user = await InitializeAsync(configuration, cancellationToken);
            currentIdentity.Set(user);
            logger.LogInformation("Trusted-LAN user {UserId} initialized", user.Id);
        }
        catch (Exception exception)
        {
            logger.LogCritical(exception, "Database and trusted-LAN identity initialization failed");
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static async Task<CurrentUser> InitializeAsync(
        IConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        var connectionString = Required(
            configuration.GetConnectionString("Postgres"),
            "ConnectionStrings:Postgres");
        var identityKey = Required(configuration["TrustedLan:IdentityKey"], "TrustedLan:IdentityKey");
        var displayName = Required(configuration["TrustedLan:DisplayName"], "TrustedLan:DisplayName");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(BootstrapSql, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("identity_key", identityKey);
        command.Parameters.AddWithValue("display_name", displayName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Trusted-LAN user initialization returned no user.");
        }

        var user = new CurrentUser(reader.GetGuid(0), reader.GetString(1));
        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return user;
    }

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required configuration '{name}' is missing or empty.");
        }

        return value.Trim();
    }
}
