using System.Text.Json;
using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 25 (ConversationDirectory.ActivitySchemaSql): a row trigger on runs announces each new run on the
/// harness_conversation_directory channel as <c>activity</c> with the run's start, so the owner's open pages move that
/// conversation to the top of their list. No table, column or row changes. RestoreSchemaTwentyFourSql is the
/// release's down-SQL: it drops the trigger and its function, and nothing is lost (pages then re-order on their next
/// list read, as before). Run the schema-24 image's migration job afterwards, as for every rollback.
/// </summary>
public sealed class SchemaVersionTwentyFivePostgreSqlTests
{
    internal const string RestoreSchemaTwentyFourSql = SchemaVersionTwentySixPostgreSqlTests.RestoreSchemaTwentyFiveSql + """
        UPDATE harness_schema_version SET version = 24;
        DROP TRIGGER IF EXISTS runs_directory_activity ON runs;
        DROP FUNCTION IF EXISTS harness_notify_conversation_activity();
        """;

    private const string CatalogSql = "SELECT (SELECT count(*) FROM pg_trigger WHERE tgrelid='runs'::regclass AND tgname='runs_directory_activity')"
        + " + (SELECT count(*) FROM pg_proc WHERE proname='harness_notify_conversation_activity' AND pronamespace=current_schema()::regnamespace)";

    [PostgreSqlFact]
    public async Task ANewRunIsAnnouncedAtItsCommitAndTheDownSqlRemovesOnlyTheAnnouncement()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema25-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema25-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        Assert.Equal(2L, await ScalarAsync<long>(cs, CatalogSql));

        var (agent, conversation, run, rolledBack) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Listed');
            """, ("owner", owner), ("agent", agent), ("conversation", conversation));

        // One listening session hears the committed run and nothing of the one rolled back.
        var heard = new List<string>();
        await using (var listening = new Npgsql.NpgsqlConnection(cs))
        {
            await listening.OpenAsync(token);
            // The channel is database-wide: tests running beside this one announce their own owners' runs on it.
            listening.Notification += (_, notice) =>
            {
                if (notice.Payload.Contains("\"activity\"", StringComparison.Ordinal)
                    && notice.Payload.Contains(owner.ToString(), StringComparison.Ordinal)) heard.Add(notice.Payload);
            };
            await using (var listen = new Npgsql.NpgsqlCommand($"LISTEN {ConversationDirectory.Channel}", listening))
                await listen.ExecuteNonQueryAsync(token);
            await using (var writer = new Npgsql.NpgsqlConnection(cs))
            {
                await writer.OpenAsync(token);
                await using var transaction = await writer.BeginTransactionAsync(token);
                await using var insert = new Npgsql.NpgsqlCommand("INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued')", writer, transaction);
                insert.Parameters.AddWithValue("run", rolledBack);
                insert.Parameters.AddWithValue("owner", owner);
                insert.Parameters.AddWithValue("conversation", conversation);
                await insert.ExecuteNonQueryAsync(token);
                await transaction.RollbackAsync(token);
            }
            await ExecuteAsync(cs, "INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'queued')",
                ("run", run), ("owner", owner), ("conversation", conversation));
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            while (heard.Count == 0) await listening.WaitAsync(wait.Token);
            // A status change is not a new turn.
            await ExecuteAsync(cs, "UPDATE runs SET status='running', started_at=clock_timestamp() WHERE id=@run", ("run", run));
            await listening.WaitAsync(TimeSpan.FromMilliseconds(300), token);
        }
        using (var notice = JsonDocument.Parse(Assert.Single(heard)))
        {
            Assert.Equal(owner, notice.RootElement.GetProperty("owner").GetGuid());
            Assert.Equal(conversation, notice.RootElement.GetProperty("conversation").GetGuid());
            var started = await ScalarAsync<DateTime>(cs, "SELECT created_at FROM runs WHERE id=@run", ("run", run));
            Assert.Equal(started, notice.RootElement.GetProperty("at").GetDateTimeOffset().UtcDateTime);
            // The owner, the conversation, the kind and the time: no title, no text.
            Assert.Equal(4, notice.RootElement.EnumerateObject().Count());
        }

        // Down: the trigger and its function are gone, runs are written as before, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentyFourSql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, CatalogSql));
        await ExecuteAsync(cs, """
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@other,@owner,@agent,'After the rollback');
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(gen_random_uuid(),@owner,@other,'queued');
            """, ("owner", owner), ("agent", agent), ("other", Guid.NewGuid()));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 24 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }

        // Up again, twice: the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, CatalogSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
    }
}
