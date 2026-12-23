using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeControlPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task DurableOverridesSurviveRestartAndOmittedFieldsWithoutLostUpdates()
    {
        await using var fixture = await Fixture.CreateAsync();
        await TestDatabase.InitializeAsync(fixture.Configuration);
        var initial = await fixture.Store.GetAsync();
        var updated = await Save(fixture.Store, initial, thinking: true, caching: false);
        Assert.NotNull(updated);
        await TestDatabase.InitializeAsync(fixture.Configuration);
        var restarted = await fixture.Store.GetAsync();
        Assert.Equal(updated, restarted);
        var oldClient = await Save(fixture.Store, restarted);
        Assert.NotNull(oldClient);
        Assert.True(oldClient.CompactionEnableThinking);
        Assert.False(oldClient.CompactionPromptCaching);
        Assert.Null(await Save(fixture.Store, initial, thinking: false, caching: true));
        Assert.Equal(oldClient, await fixture.Store.GetAsync());
        var disabled = await Save(fixture.Store, oldClient, thinking: false, caching: true);
        Assert.NotNull(disabled);
        Assert.False(disabled.CompactionEnableThinking);
        Assert.True(disabled.CompactionPromptCaching);
        var error = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync("UPDATE runtime_settings SET reserved_completion_tokens=0"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(disabled, await fixture.Store.GetAsync());
    }

    private static Task<RuntimeSettings?> Save(RuntimeSettingsStore store, RuntimeSettings current,
        bool? thinking = null, bool? caching = null) =>
        store.UpdateAsync(current.ReservedCompletionTokens, current.ForegroundExecTimeoutSeconds,
            current.BackgroundExecTimeoutSeconds, current.InteractiveSessionLimit,
            current.ArchiveSummaryTargetCharacters, current.RecentSummaryTargetCharacters,
            current.Revision, compactionEnableThinking: thinking, compactionPromptCaching: caching);

    private sealed class Fixture(string schema, string connectionString) : IAsyncDisposable
    {
        internal string ConnectionString => connectionString;
        internal IConfiguration Configuration => PostgresTestSupport.Configuration(connectionString, "runtime-controls", "Runtime controls");
        internal RuntimeSettingsStore Store => new(Configuration);
        internal static async Task<Fixture> CreateAsync()
        {
            var schema = "runtime_controls_" + Guid.NewGuid().ToString("N");
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
            await command.ExecuteNonQueryAsync();
            return new(schema, new NpgsqlConnectionStringBuilder(PostgreSqlFactAttribute.ConnectionString!)
            { SearchPath = schema, MaxPoolSize = 1, Timeout = 3 }.ConnectionString);
        }
        internal async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
        public async ValueTask DisposeAsync()
        {
            await using var poolKey = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(poolKey);
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
