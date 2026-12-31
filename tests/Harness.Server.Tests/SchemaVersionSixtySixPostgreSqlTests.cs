using Xunit;
using static Harness.Server.Tests.SchemaVersionFivePostgreSqlTests;

namespace Harness.Server.Tests;

/// <summary>Schema 66 keeps every unanswered ask_user call (PendingUserQuestionStore.SchemaSql) and lets the queue go on while one is open.</summary>
public sealed class SchemaVersionSixtySixPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AnOpenQuestionIsKeptItsQueueGoesOnAndASecondCanOpenBesideIt()
    {
        var token = TestContext.Current.CancellationToken;
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"schema66-{Guid.NewGuid():N}", "Open questions");
        var owner = (await TestDatabase.InitializeAsync(configuration, token)).Id;
        var freshCatalog = await CatalogAsync(cs);
        var (agent, conversation) = (Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(cs, """
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Nova','Nova');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Shirt');
            """, ("owner", owner), ("agent", agent), ("conversation", conversation));

        async Task<(Guid Run, Guid Question)> AskAsync(string at)
        {
            var (run, question) = (Guid.NewGuid(), Guid.NewGuid());
            await ExecuteAsync(cs, """
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'running');
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Make a shirt');
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,provider_turn_id,
                    provider_tool_name,provider_arguments_json,provider_result_content,command,status,exit_code,requested_at,completed_at)
                VALUES(@question,@owner,@agent,@conversation,@run,1,1,'ask',gen_random_uuid(),'ask_user','{"question":"Which color?"}',
                    '{"status":"awaiting_user"}','ask_user','succeeded',0,clock_timestamp(),clock_timestamp());
                INSERT INTO pending_user_questions(conversation_id,owner_user_id,run_id,tool_execution_id,created_at)
                VALUES(@conversation,@owner,@run,@question,@at::timestamptz);
                """, ("run", run), ("question", question), ("owner", owner), ("agent", agent), ("conversation", conversation), ("at", at));
            return (run, question);
        }
        async Task QueueAsync(Guid run, string content) => await ExecuteAsync(cs, """
            INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
            VALUES(gen_random_uuid(),@owner,@conversation,@run,@content,@content,'queued','pending');
            """, ("owner", owner), ("conversation", conversation), ("run", run), ("content", content));
        async Task EndAsync(Guid run) => await ExecuteAsync(cs, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", ("run", run));
        async Task<Guid[]> OpenAsync() => await ScalarAsync<Guid[]>(cs, "SELECT COALESCE(array_agg(tool_execution_id ORDER BY created_at), '{}') FROM pending_user_questions");
        const string activeSql = "SELECT count(*) FROM runs WHERE status IN ('queued','running')";

        // Schema 65, twice: a question holds the messages that wait behind it.
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        Assert.Equal(65, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
        var first = await AskAsync("2026-12-01");
        await QueueAsync(first.Run, "Held");
        await EndAsync(first.Run);
        Assert.Equal(0L, await ScalarAsync<long>(cs, activeSql));

        for (var pass = 0; pass < 2; pass++)
        {
            await DatabaseInitializer.MigrateAsync(configuration, token);
            Assert.Equal(DatabaseInitializer.SchemaVersion, await ScalarAsync<int>(cs, "SELECT version FROM harness_schema_version"));
            Assert.Equal(freshCatalog, await CatalogAsync(cs));
        }
        Assert.Equal([first.Question], await OpenAsync());
        // The message that was held is still there and goes with the next turn's end; the question stays, and another opens beside it.
        Assert.Equal(1L, await ScalarAsync<long>(cs, "SELECT count(*) FROM run_steering_requests WHERE delivery_status='pending'"));
        var second = await AskAsync("2026-12-02");
        await EndAsync(second.Run);
        Assert.Equal([first.Question, second.Question], await OpenAsync());
        Assert.Equal("Held", await ScalarAsync<string>(cs, """
            SELECT m.content FROM messages m JOIN runs r ON r.id=m.run_id WHERE r.status='queued' AND m.role='user'
            """));

        // Down again: one question per conversation, the newest.
        await ExecuteAsync(cs, SchemaSixtyFiveRestore.Sql);
        Assert.Equal([second.Question], await OpenAsync());
    }
}
