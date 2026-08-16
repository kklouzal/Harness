using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeSettingsTests
{
    [Fact]
    public void ValidationUsesBoundedWholeTokenDomain()
    {
        RuntimeSettingsStore.ValidateReservedCompletionTokens(1);
        RuntimeSettingsStore.ValidateReservedCompletionTokens(131_072);
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateReservedCompletionTokens(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeSettingsStore.ValidateReservedCompletionTokens(131_073));
    }

    [PostgreSqlFact]
    public async Task SettingsRoundTripPersistsAndRejectsStaleRevision()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        await EnsureSchema(connectionString);
        var configuration = PostgresTestSupport.Configuration(connectionString, "settings-test", "Settings Test");
        var store = new RuntimeSettingsStore(configuration, new LlamaCppSettings(
            new Uri("http://provider.invalid/"), "test-model", TimeSpan.FromSeconds(10)));
        var original = await store.GetAsync();
        var value = original.ReservedCompletionTokens == 2048 ? 2049 : 2048;
        var updated = await store.UpdateAsync(value, original.Revision);
        Assert.NotNull(updated);
        Assert.Equal(value, (await store.GetAsync()).ReservedCompletionTokens);
        Assert.Null(await store.UpdateAsync(value + 1, original.Revision));
        Assert.NotNull(await store.UpdateAsync(original.ReservedCompletionTokens, updated!.Revision));
    }

    private static async Task EnsureSchema(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS runtime_settings (
                singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
                reserved_completion_tokens integer NOT NULL CHECK (reserved_completion_tokens BETWEEN 1 AND 131072),
                revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0),
                updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
            );
            """, connection);
        await command.ExecuteNonQueryAsync();
    }
}
