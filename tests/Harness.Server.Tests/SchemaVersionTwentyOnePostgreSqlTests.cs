using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>
/// Schema 21 (the conversation list, ConversationDirectory): conversations.created_at, null for every existing row and
/// set by the column default on every insert, and the row triggers that announce a created, deleted or relisted
/// conversation on the harness_conversation_directory channel; and messages_content_search_idx, the text index that
/// message search reads (ConversationMessageSearch); and the server-side message queue (RunSteeringStore.QueueSchemaSql):
/// the 'queued' disposition of run_steering_requests, its attachment_ids column and partial index, and the promotion
/// function that sends queued messages. RestoreSchemaTwentySql is the release's down-SQL: it drops the
/// triggers, their function, the column and the index, so creation times are lost and the lists order conversations
/// without a turn as schema 20 did; and it deletes the messages still queued (schema 20 has nowhere to keep them) and
/// restores schema 20's check and promotion function. Run the schema-20 image's migration job afterwards, as for every
/// rollback.
/// </summary>
public sealed class SchemaVersionTwentyOnePostgreSqlTests
{
    internal const string RestoreSchemaTwentySql = SchemaVersionTwentyTwoPostgreSqlTests.RestoreSchemaTwentyOneSql + """
        UPDATE harness_schema_version SET version = 20;
        DROP TRIGGER conversations_directory_membership ON conversations;
        DROP TRIGGER conversations_directory_listing ON conversations;
        DROP FUNCTION harness_notify_conversation_directory();
        ALTER TABLE conversations DROP COLUMN created_at;
        """ + ConversationMessageSearch.DownSql + "\n" + RunSteeringStore.QueueDownSql + "\n";

    [PostgreSqlFact]
    public async Task SchemaTwentyMigratesInPlaceKeepsExistingConversationsUndatedAndTheDownSqlDropsTheColumnAndTriggers()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fresh = new PrivatePostgresSchema();
        await fresh.InitializeAsync();
        await using var upgraded = new PrivatePostgresSchema();
        await upgraded.InitializeAsync();
        await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(fresh.ConnectionString, $"schema21-fresh-{Guid.NewGuid():N}", "Fresh"), token);
        var configuration = PostgresTestSupport.Configuration(upgraded.ConnectionString, $"schema21-upgrade-{Guid.NewGuid():N}", "Upgrade");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var cs = upgraded.ConnectionString;
        const string catalogSql = "SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid='conversations'::regclass AND attname='created_at' AND NOT attisdropped)"
            + " + (SELECT count(*) FROM pg_trigger WHERE tgrelid='conversations'::regclass AND tgname LIKE 'conversations_directory_%')"
            + " + (SELECT count(*) FROM pg_proc WHERE proname='harness_notify_conversation_directory' AND pronamespace=current_schema()::regnamespace)"
            + " + (SELECT count(*) FROM pg_class WHERE relname='messages_content_search_idx' AND relkind='i' AND relnamespace=current_schema()::regnamespace)"
            // The queue: its column, its index, the check that admits it and the function that promotes it.
            + " + (SELECT count(*) FROM pg_attribute WHERE attrelid='run_steering_requests'::regclass AND attname='attachment_ids' AND NOT attisdropped)"
            + " + (SELECT count(*) FROM pg_class WHERE relname='run_steering_requests_pending_queue_idx' AND relkind='i' AND relnamespace=current_schema()::regnamespace)"
            + " + (SELECT count(*) FROM pg_constraint WHERE conrelid='run_steering_requests'::regclass AND conname='run_steering_requests_disposition_check' AND pg_get_constraintdef(oid) LIKE '%queued%')"
            + " + (SELECT count(*) FROM pg_proc WHERE proname='promote_pending_run_steering' AND pronamespace=current_schema()::regnamespace AND prosrc LIKE '%attachment_ids%')"
            // And the trigger that sends a held queue on when its question is removed.
            + " + (SELECT count(*) FROM pg_trigger WHERE tgrelid='pending_user_questions'::regclass AND tgname='pending_user_questions_release_turn_queue')";

        // Schema 21: an insert that names no time is dated by the column default.
        var (agent, dated, legacy, later) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@dated,@owner,@agent,'Dated');
            """, ("owner", owner), ("agent", agent), ("dated", dated));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT created_at BETWEEN clock_timestamp() - interval '1 minute' AND clock_timestamp() FROM conversations WHERE id=@id", ("id", dated)));
        // The column, two triggers, their function and the message text index; and the queue's five.
        Assert.Equal(10L, await ScalarAsync<long>(cs, catalogSql));

        // A run with steering that waits for its next tool step and a queued message with a file, as schema 21 holds them.
        var (run, file) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@dated,'running');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content) VALUES(gen_random_uuid(),@owner,@dated,@run,0,'user','Work');
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            VALUES(gen_random_uuid(),@owner,@dated,@run,'steer','Steering kept','boundary','pending');
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status,attachment_ids)
            VALUES(gen_random_uuid(),@owner,@dated,@run,'queue','Queued, lost on the way down','queued','pending',ARRAY[@file]);
            """, ("owner", owner), ("dated", dated), ("run", run), ("file", file));

        // Down: the column, both triggers, their function and the index are gone, and this build refuses the database.
        await ExecuteAsync(cs, RestoreSchemaTwentySql);
        Assert.Equal(0L, await ScalarAsync<long>(cs, catalogSql));
        // The queued message is gone, the steering is kept, and schema 20's check refuses a queued row again.
        Assert.Equal("boundary", await ScalarAsync<string>(cs, "SELECT string_agg(disposition, ',') FROM run_steering_requests WHERE run_id=@run", ("run", run)));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            VALUES(gen_random_uuid(),@owner,@dated,@run,'queue-again','Refused','queued','pending');
            """, ("owner", owner), ("dated", dated), ("run", run)));
        // Schema 20's promotion function is back: the run's end makes the steering the next turn.
        await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        Assert.Equal("Steering kept", await ScalarAsync<string>(cs,
            "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.conversation_id=@dated AND r.status='queued'", ("dated", dated)));
        await using (var connection = new Npgsql.NpgsqlConnection(cs))
        {
            await connection.OpenAsync(token);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseInitializer.RequireSchemaVersionAsync(connection, token));
            Assert.Contains($"version is 20 but this build requires {DatabaseInitializer.SchemaVersion}", refused.Message, StringComparison.Ordinal);
        }
        // A conversation written by the schema-20 release.
        await ExecuteAsync(cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@legacy,@owner,@agent,'Legacy')",
            ("owner", owner), ("agent", agent), ("legacy", legacy));

        // Up again, twice: existing conversations stay undated, new ones are dated, and the catalog is a fresh schema's.
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        await TestDatabase.EnsureMigratedAsync(configuration, token);
        Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        Assert.Equal(2L, await ScalarAsync<long>(cs, "SELECT count(*) FROM conversations WHERE id IN (@dated,@legacy) AND created_at IS NULL", ("dated", dated), ("legacy", legacy)));
        await ExecuteAsync(cs, "INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@later,@owner,@agent,'Later')",
            ("owner", owner), ("agent", agent), ("later", later));
        Assert.True(await ScalarAsync<bool>(cs, "SELECT created_at IS NOT NULL FROM conversations WHERE id=@id", ("id", later)));
        Assert.Equal(10L, await ScalarAsync<long>(cs, catalogSql));
        Assert.Equal(await CatalogAsync(fresh.ConnectionString), await CatalogAsync(cs));
        // Schema 21 again: a message queued behind the turn that steering formed is sent when that turn ends.
        var steered = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@dated AND status='queued'", ("dated", dated));
        await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            VALUES(gen_random_uuid(),@owner,@dated,@run,'queue-up','Queued after the upgrade','queued','pending');
            UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
            """, ("owner", owner), ("dated", dated), ("run", steered));
        Assert.Equal("Queued after the upgrade", await ScalarAsync<string>(cs,
            "SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.conversation_id=@dated AND r.status='queued'", ("dated", dated)));
    }
}
