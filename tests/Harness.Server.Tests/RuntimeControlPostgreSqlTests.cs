using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeControlPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task LegacyRowMigrationPreservesValuesAndDeploymentFallbackAcrossRestart()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("""
            CREATE TABLE runtime_settings (
                singleton boolean PRIMARY KEY DEFAULT TRUE CHECK (singleton),
                reserved_completion_tokens integer NOT NULL,
                foreground_exec_timeout_seconds integer NOT NULL DEFAULT 900,
                background_exec_timeout_seconds integer NOT NULL DEFAULT 3600,
                interactive_session_limit integer NOT NULL DEFAULT 3,
                archive_summary_target_characters integer NOT NULL DEFAULT 4096,
                recent_summary_target_characters integer NOT NULL DEFAULT 8192,
                goal_ledger_max_tokens integer NOT NULL DEFAULT 16384,
                revision bigint NOT NULL DEFAULT 0,
                updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
            );
            INSERT INTO runtime_settings(singleton, reserved_completion_tokens, revision)
            VALUES(TRUE, 7777, 23);
            """);
        await DatabaseInitializer.InitializeAsync(fixture.Configuration);
        var migrated = await fixture.Store.GetAsync();
        Assert.Equal(7777, migrated.ReservedCompletionTokens);
        Assert.Equal(23, migrated.Revision);
        Assert.Null(migrated.GoalLedgerMode);
        Assert.False(migrated.GoalLedgerEnableThinking);
        Assert.False(migrated.CompactionEnableThinking);
        Assert.False(migrated.GoalLedgerPromptCaching);
        Assert.False(migrated.CompactionPromptCaching);
        Assert.False(migrated.MemoryPromptCaching);
        Assert.False(migrated.SkillLearningPromptCaching);
        var deployment = new GoalLedgerSettings(GoalLedgerRolloutMode.Shadow, new HashSet<Guid>(), new HashSet<Guid>());
        Assert.Equal("shadow", deployment.Resolve(migrated).WireMode);
        Assert.Equal("active", (deployment with { Mode = GoalLedgerRolloutMode.Active }).Resolve(migrated).WireMode);
        await DatabaseInitializer.InitializeAsync(fixture.Configuration);
        Assert.Equal(migrated, await fixture.Store.GetAsync());
    }

    [PostgreSqlFact]
    public async Task DurableOverridesSurviveRestartAndOmittedFieldsWithoutLostUpdates()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DatabaseInitializer.InitializeAsync(fixture.Configuration);
        var initial = await fixture.Store.GetAsync();
        var updated = await Save(fixture.Store, initial, "active", true, true);
        Assert.NotNull(updated);
        await DatabaseInitializer.InitializeAsync(fixture.Configuration);
        var restarted = await fixture.Store.GetAsync();
        Assert.Equal(updated, restarted);
        var configuredDisabled = new GoalLedgerSettings(GoalLedgerRolloutMode.Disabled, new HashSet<Guid>(), new HashSet<Guid>());
        Assert.Equal("active", configuredDisabled.Resolve(restarted).WireMode);
        var oldClient = await Save(fixture.Store, restarted);
        Assert.NotNull(oldClient);
        Assert.Equal("active", oldClient.GoalLedgerMode);
        Assert.True(oldClient.GoalLedgerEnableThinking);
        Assert.True(oldClient.CompactionEnableThinking);
        Assert.Null(await Save(fixture.Store, initial, "shadow", false, false));
        Assert.Equal(oldClient, await fixture.Store.GetAsync());
        var disabled = await Save(fixture.Store, oldClient, "disabled", false, false);
        Assert.NotNull(disabled);
        Assert.Equal("disabled", disabled.GoalLedgerMode);
        Assert.False(disabled.GoalLedgerEnableThinking);
        Assert.False(disabled.CompactionEnableThinking);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Save(fixture.Store, disabled, "invalid"));
        var error = await Assert.ThrowsAsync<PostgresException>(() => fixture.ExecuteAsync("UPDATE runtime_settings SET goal_ledger_mode='invalid'"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal(disabled, await fixture.Store.GetAsync());
    }

    [PostgreSqlFact]
    public async Task ContextSqlMatchesModeResolutionAndConfiguredCanariesWithinOneConnection()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DatabaseInitializer.InitializeAsync(fixture.Configuration);
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var deployment = new GoalLedgerSettings(GoalLedgerRolloutMode.ActiveCanary,
            new HashSet<Guid> { owner }, new HashSet<Guid> { conversation });
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        // This expression is embedded by all three context/compaction readers.
        // A one-connection pool also prevents a hidden nested runtime-store read.
        foreach (var mode in new string?[] { null, "disabled", "shadow", "activeCanary", "active" })
        {
            await using (var set = new NpgsqlCommand("UPDATE runtime_settings SET goal_ledger_mode=@mode", connection))
            {
                set.Parameters.Add("mode", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)mode ?? DBNull.Value;
                await set.ExecuteNonQueryAsync();
            }
            foreach (var configured in new[] { deployment, deployment with { Mode = GoalLedgerRolloutMode.Disabled }, deployment with { Mode = GoalLedgerRolloutMode.Active } })
                foreach (var identity in new[] { (owner, Guid.NewGuid()), (Guid.NewGuid(), conversation), (Guid.NewGuid(), Guid.NewGuid()) })
                {
                    var expected = configured.Resolve(new RuntimeSettings(4096, 900, 3600, 3, 4096, 8192, 0, GoalLedgerMode: mode))
                        .IsActive(identity.Item1, identity.Item2);
                    await using var query = new NpgsqlCommand($"SELECT {GoalLedgerSettings.ActiveSql}", connection);
                    GoalLedgerSettings.AddActiveParameters(query, configured, identity.Item1, identity.Item2);
                    Assert.Equal(expected, await query.ExecuteScalarAsync());
                }
            await using var unavailable = new NpgsqlCommand($"SELECT {GoalLedgerSettings.ActiveSql}", connection);
            GoalLedgerSettings.AddActiveParameters(unavailable, null, owner, conversation);
            Assert.Equal(false, await unavailable.ExecuteScalarAsync());
        }
        Assert.Single(deployment.CanaryOwnerIds);
        Assert.Single(deployment.CanaryConversationIds);
    }

    private static Task<RuntimeSettings?> Save(RuntimeSettingsStore store, RuntimeSettings current,
        string? mode = null, bool? goalThinking = null, bool? compactionThinking = null) =>
        store.UpdateAsync(current.ReservedCompletionTokens, current.ForegroundExecTimeoutSeconds,
            current.BackgroundExecTimeoutSeconds, current.InteractiveSessionLimit,
            current.ArchiveSummaryTargetCharacters, current.RecentSummaryTargetCharacters,
            current.GoalLedgerMaxTokens, current.Revision,
            goalLedgerMode: mode, goalLedgerEnableThinking: goalThinking, compactionEnableThinking: compactionThinking);

    private sealed class Fixture(string schema, string connectionString) : IAsyncDisposable
    {
        internal string ConnectionString => connectionString;
        internal IConfiguration Configuration => PostgresTestSupport.Configuration(connectionString, "runtime-controls", "Runtime controls");
        internal RuntimeSettingsStore Store => new(Configuration, new RuntimeSettingsDefaults(4096));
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
