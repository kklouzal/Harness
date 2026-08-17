using Npgsql;

internal sealed record RuntimeSettings(int ReservedCompletionTokens, long Revision);

internal sealed record RuntimeSettingsDefaults(int ReservedCompletionTokens)
{
    internal const int MinimumReservedCompletionTokens = 1;
    internal const int MaximumReservedCompletionTokens = 131_072;
    internal const int DefaultReservedCompletionTokens = 4_096;

    internal static RuntimeSettingsDefaults FromConfiguration(IConfiguration configuration)
    {
        // Retain the legacy key as the one-time durable-store seed during provider-registry migration.
        var value = configuration["LlamaCpp:ReservedCompletionTokens"]
            ?? DefaultReservedCompletionTokens.ToString();
        if (!int.TryParse(value, out var reservedCompletionTokens)
            || !IsValidReservedCompletionTokens(reservedCompletionTokens))
        {
            throw new InvalidOperationException(
                "Configuration 'LlamaCpp:ReservedCompletionTokens' must be an integer from 1 to 131072.");
        }

        return new RuntimeSettingsDefaults(reservedCompletionTokens);
    }

    internal static bool IsValidReservedCompletionTokens(int value) =>
        value is >= MinimumReservedCompletionTokens and <= MaximumReservedCompletionTokens;
}

internal interface IRuntimeSettingsAccessor
{
    Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default);
}

internal interface IRuntimeSettingsStore : IRuntimeSettingsAccessor
{
    Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        long expectedRevision,
        CancellationToken cancellationToken = default);
}

internal sealed class RuntimeSettingsStore(IConfiguration configuration, RuntimeSettingsDefaults defaults) : IRuntimeSettingsStore
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        const string sql = """
            INSERT INTO runtime_settings (singleton, reserved_completion_tokens)
            VALUES (TRUE, @default_reserved_completion_tokens)
            ON CONFLICT (singleton) DO NOTHING;

            SELECT reserved_completion_tokens, revision
            FROM runtime_settings
            WHERE singleton = TRUE;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("default_reserved_completion_tokens", defaults.ReservedCompletionTokens);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Runtime settings initialization returned no record.");
        }
        return new RuntimeSettings(reader.GetInt32(0), reader.GetInt64(1));
    }

    public async Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ValidateReservedCompletionTokens(reservedCompletionTokens);
        const string sql = """
            UPDATE runtime_settings
            SET reserved_completion_tokens = @reserved_completion_tokens,
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE singleton = TRUE AND revision = @expected_revision
            RETURNING reserved_completion_tokens, revision;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("reserved_completion_tokens", reservedCompletionTokens);
        command.Parameters.AddWithValue("expected_revision", expectedRevision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RuntimeSettings(reader.GetInt32(0), reader.GetInt64(1))
            : null;
    }

    internal static void ValidateReservedCompletionTokens(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidReservedCompletionTokens(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
    }
}
