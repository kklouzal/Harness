using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecutionScopesPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task RestartPreservesExistingScopeWithRunBackedCompaction()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var configuration = PostgresTestSupport.Configuration(cs, $"scope-restart-{Guid.NewGuid():N}", "Restart owner");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            var compaction = Guid.NewGuid();
            await using var setup = new NpgsqlCommand($"""
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@run,@owner,@conversation,'succeeded');
                INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,trigger_run_id,status,
                    cutoff_kind,cutoff_source_id,cutoff_created_at,source_unit_count,source_rendered_tokens,source_digest,
                    output_rendered_tokens,model,content,recent_content,completed_at,{PostgresTestSupport.CompactionProviderColumns})
                VALUES(@compaction,@owner,@conversation,@run,'succeeded','run',@run,clock_timestamp(),
                    1,100,repeat('b',64),50,'test-model','Summary','',clock_timestamp(),{PostgresTestSupport.CompactionProviderValues});
                UPDATE execution_scopes SET active_compaction_id=@compaction WHERE conversation_id=@conversation;
                UPDATE conversations SET active_compaction_id=@compaction WHERE id=@conversation;
                SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary';
                """, connection);
            setup.Parameters.AddWithValue("run", Guid.NewGuid());
            setup.Parameters.AddWithValue("owner", owner.Id);
            setup.Parameters.AddWithValue("conversation", conversation.Id);
            setup.Parameters.AddWithValue("compaction", compaction);
            var scope = (Guid)(await setup.ExecuteScalarAsync())!;
            await TestDatabase.InitializeAsync(configuration);
            await TestDatabase.InitializeAsync(configuration);
            await using var verify = new NpgsqlCommand("SELECT active_compaction_id FROM execution_scopes WHERE id=@scope", connection);
            verify.Parameters.AddWithValue("scope", scope);
            Assert.Equal(compaction, await verify.ExecuteScalarAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ScopeAndRunAuthorityAreImmutableAndNewTurnsCaptureCurrentEpoch()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString,
            $"scope-authority-{Guid.NewGuid():N}", "Scope Authority User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var runId = Guid.NewGuid();
            await using (var insert = new NpgsqlCommand("""
                UPDATE execution_scopes SET autonomous_epoch=3 WHERE conversation_id=@conversation;
                INSERT INTO runs(id,owner_user_id,conversation_id,status)
                    VALUES(@run,@owner,@conversation,'succeeded');
                SELECT autonomous_epoch FROM runs WHERE id=@run;
                """, connection))
            {
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation.Id);
                insert.Parameters.AddWithValue("run", runId);
                Assert.Equal(3L, await insert.ExecuteScalarAsync());
            }
            foreach (var sql in new[]
            {
                "UPDATE runs SET autonomous_epoch=4 WHERE id=@id",
                "UPDATE runs SET request_resume_run_id=gen_random_uuid() WHERE id=@id",
                "UPDATE runs SET request_answer_to_question_id=gen_random_uuid() WHERE id=@id",
                "UPDATE execution_scopes SET kind='isolated' WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@id)",
                "INSERT INTO execution_scopes(owner_user_id,conversation_id,kind) SELECT owner_user_id,conversation_id,'isolated' FROM runs WHERE id=@id"
            })
            {
                await using var mutation = new NpgsqlCommand(sql, connection);
                mutation.Parameters.AddWithValue("id", runId);
                var failure = await Assert.ThrowsAsync<PostgresException>(async () => await mutation.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            }
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var mismatched = new NpgsqlCommand("""
                    INSERT INTO execution_scopes(owner_user_id,conversation_id,kind,root_run_id)
                    SELECT owner_user_id,conversation_id,'isolated',id FROM runs WHERE id=@id;
                    """, connection, transaction);
                mismatched.Parameters.AddWithValue("id", runId);
                Assert.Equal(1, await mismatched.ExecuteNonQueryAsync());
                var failure = await Assert.ThrowsAsync<PostgresException>(async () => await transaction.CommitAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            }
            await using var verify = new NpgsqlCommand("SELECT autonomous_epoch FROM runs WHERE id=@id", connection);
            verify.Parameters.AddWithValue("id", runId);
            Assert.Equal(3L, await verify.ExecuteScalarAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }
    [PostgreSqlFact]
    public async Task ScopePickerPreservesOrdinaryContinuationAfterIsolatedHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString,
            $"scope-picker-{Guid.NewGuid():N}", "Scope Picker User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var ordinary = Guid.NewGuid();
            var isolated = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at)
                    VALUES(@ordinary,@owner,@conversation,'succeeded',clock_timestamp()-interval '2 minutes');
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                    VALUES(@isolated,@owner,@conversation,'isolated',@isolated);
                    INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,created_at)
                    VALUES(@isolated,@owner,@conversation,@isolated,'succeeded',clock_timestamp()-interval '1 minute');
                    """, connection, transaction);
                insert.Parameters.AddWithValue("ordinary", ordinary);
                insert.Parameters.AddWithValue("isolated", isolated);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation.Id);
                await insert.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            var pickerUrl = $"/api/conversations/{conversation.Id}/execution-scopes";
            using var before = JsonDocument.Parse(await client.GetStringAsync(pickerUrl));
            Assert.True(before.RootElement.GetProperty("selectionRequired").GetBoolean());
            Assert.Contains(before.RootElement.GetProperty("scopes").EnumerateArray(), item =>
                item.GetProperty("kind").GetString() == "ordinary"
                && item.GetProperty("resumeRunId").GetGuid() == ordinary);
            using var resumed = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "Continue the ordinary conversation", requestId = "ordinary-resume", resumeRunId = ordinary });
            Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
            using var busy = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "Another ordinary turn", requestId = "ordinary-busy", resumeRunId = ordinary });
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            using var busyBody = JsonDocument.Parse(await busy.Content.ReadAsStringAsync());
            Assert.Equal("conversation_busy", busyBody.RootElement.GetProperty("code").GetString());
            using var after = JsonDocument.Parse(await client.GetStringAsync(pickerUrl));
            Assert.False(after.RootElement.GetProperty("selectionRequired").GetBoolean());
            Assert.Contains(after.RootElement.GetProperty("scopes").EnumerateArray(), item =>
                item.GetProperty("kind").GetString() == "ordinary"
                && item.GetProperty("resumeRunId").GetGuid() == ordinary);
            Assert.Contains(after.RootElement.GetProperty("scopes").EnumerateArray(), item =>
                item.GetProperty("kind").GetString() == "isolated");
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // The composer's "Context to continue" choice applies to a turn command as it does to a message: without it the
    // command would be refused for ever once a scheduled occurrence is the latest run.
    [PostgreSqlFact]
    public async Task TurnCommandContinuesTheChosenContextAfterIsolatedHistory()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString,
            $"scope-command-{Guid.NewGuid():N}", "Scope Command User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var ordinary = Guid.NewGuid();
            var isolated = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at)
                VALUES(@ordinary,@owner,@conversation,'succeeded',clock_timestamp()-interval '2 minutes');
                INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                VALUES(@isolated,@owner,@conversation,'isolated',@isolated);
                INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status,created_at)
                VALUES(@isolated,@owner,@conversation,@isolated,'succeeded',clock_timestamp()-interval '1 minute');
                """, connection))
            {
                insert.Parameters.AddWithValue("ordinary", ordinary);
                insert.Parameters.AddWithValue("isolated", isolated);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation.Id);
                await insert.ExecuteNonQueryAsync();
            }
            var commands = $"/api/conversations/{conversation.Id}/commands";
            using var unscoped = await client.PostAsJsonAsync(commands, new { name = "init", requestId = "init-unscoped" });
            Assert.Equal(HttpStatusCode.Conflict, unscoped.StatusCode);
            Assert.Contains("scope_selection_required", await unscoped.Content.ReadAsStringAsync());

            using var scoped = await client.PostAsJsonAsync(commands, new { name = "init", requestId = "init-scoped", resumeRunId = ordinary });
            Assert.True(scoped.IsSuccessStatusCode, await scoped.Content.ReadAsStringAsync());
            using var body = JsonDocument.Parse(await scoped.Content.ReadAsStringAsync());
            Assert.Equal("turn", body.RootElement.GetProperty("outcome").GetString());
            var admitted = body.RootElement.GetProperty("turn").GetProperty("run").GetProperty("id").GetGuid();
            await using var scope = new NpgsqlCommand("""
                SELECT s.kind FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id WHERE r.id=@run
                """, connection);
            scope.Parameters.AddWithValue("run", admitted);
            Assert.Equal("ordinary", await scope.ExecuteScalarAsync());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

}
