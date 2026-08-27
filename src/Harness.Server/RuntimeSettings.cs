using System.Globalization;
using Npgsql;

internal sealed record RuntimeSettings(
    int ReservedCompletionTokens,
    int ForegroundExecTimeoutSeconds,
    int BackgroundExecTimeoutSeconds,
    long Revision);

internal sealed record RuntimeSettingsDefaults(
    int ReservedCompletionTokens,
    int ForegroundExecTimeoutSeconds = 900,
    int BackgroundExecTimeoutSeconds = 3_600)
{
    internal const int MinimumReservedCompletionTokens = 1;
    internal const int MaximumReservedCompletionTokens = 131_072;
    internal const int DefaultReservedCompletionTokens = 4_096;
    internal const int MinimumExecTimeoutSeconds = 1;
    internal const int MaximumForegroundExecTimeoutSeconds = 86_400;
    internal const int MaximumBackgroundExecTimeoutSeconds = 604_800;
    internal const int DefaultForegroundExecTimeoutSeconds = 900;
    internal const int DefaultBackgroundExecTimeoutSeconds = 3_600;

    internal static RuntimeSettingsDefaults FromConfiguration(IConfiguration configuration)
    {
        // Retain the legacy key as the one-time durable-store seed during provider-registry migration.
        var value = configuration["LlamaCpp:ReservedCompletionTokens"]
            ?? DefaultReservedCompletionTokens.ToString(CultureInfo.InvariantCulture);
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

    internal static bool IsValidForegroundExecTimeoutSeconds(int value) =>
        value is >= MinimumExecTimeoutSeconds and <= MaximumForegroundExecTimeoutSeconds;

    internal static bool IsValidBackgroundExecTimeoutSeconds(int value) =>
        value is >= MinimumExecTimeoutSeconds and <= MaximumBackgroundExecTimeoutSeconds;
}

internal interface IRuntimeSettingsAccessor
{
    Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default);
}

internal interface IRuntimeSettingsStore : IRuntimeSettingsAccessor
{
    Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        int foregroundExecTimeoutSeconds,
        int backgroundExecTimeoutSeconds,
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
            INSERT INTO runtime_settings (
                singleton, reserved_completion_tokens,
                foreground_exec_timeout_seconds, background_exec_timeout_seconds)
            VALUES (
                TRUE, @default_reserved_completion_tokens,
                @default_foreground_exec_timeout_seconds, @default_background_exec_timeout_seconds)
            ON CONFLICT (singleton) DO NOTHING;

            SELECT reserved_completion_tokens, foreground_exec_timeout_seconds,
                   background_exec_timeout_seconds, revision
            FROM runtime_settings
            WHERE singleton = TRUE;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("default_reserved_completion_tokens", defaults.ReservedCompletionTokens);
        command.Parameters.AddWithValue("default_foreground_exec_timeout_seconds", defaults.ForegroundExecTimeoutSeconds);
        command.Parameters.AddWithValue("default_background_exec_timeout_seconds", defaults.BackgroundExecTimeoutSeconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Runtime settings initialization returned no record.");
        }
        return Read(reader);
    }

    public async Task<RuntimeSettings?> UpdateAsync(
        int reservedCompletionTokens,
        int foregroundExecTimeoutSeconds,
        int backgroundExecTimeoutSeconds,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ValidateReservedCompletionTokens(reservedCompletionTokens);
        ValidateForegroundExecTimeoutSeconds(foregroundExecTimeoutSeconds);
        ValidateBackgroundExecTimeoutSeconds(backgroundExecTimeoutSeconds);
        const string sql = """
            UPDATE runtime_settings
            SET reserved_completion_tokens = @reserved_completion_tokens,
                foreground_exec_timeout_seconds = @foreground_exec_timeout_seconds,
                background_exec_timeout_seconds = @background_exec_timeout_seconds,
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE singleton = TRUE AND revision = @expected_revision
            RETURNING reserved_completion_tokens, foreground_exec_timeout_seconds,
                      background_exec_timeout_seconds, revision;
            """;

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("reserved_completion_tokens", reservedCompletionTokens);
        command.Parameters.AddWithValue("foreground_exec_timeout_seconds", foregroundExecTimeoutSeconds);
        command.Parameters.AddWithValue("background_exec_timeout_seconds", backgroundExecTimeoutSeconds);
        command.Parameters.AddWithValue("expected_revision", expectedRevision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Read(reader)
            : null;
    }

    internal static void ValidateReservedCompletionTokens(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidReservedCompletionTokens(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    internal static void ValidateForegroundExecTimeoutSeconds(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidForegroundExecTimeoutSeconds(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    internal static void ValidateBackgroundExecTimeoutSeconds(int value)
    {
        if (!RuntimeSettingsDefaults.IsValidBackgroundExecTimeoutSeconds(value))
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static RuntimeSettings Read(NpgsqlDataReader reader) => new(
        reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3));
}
