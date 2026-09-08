using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task SemanticNoOpAdvancesOnlyObservationProgressAndIsIdempotent()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-noop-{Guid.NewGuid():N}", "Goal no-op owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation,
                GoalLedgerTestDelta.ForLedger(first, new("Build package", [new("Build package", "active", [])])), null, token);
            await AppendEvidenceAsync(cs, owner.Id, conversation, run, token);
            var next = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.Single(next.Events);
            await store.ApplyAsync(next, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            await store.ApplyAsync(next, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using var verify = new NpgsqlCommand("""
                SELECT semantic_revision,progress_revision,
                    (SELECT count(*) FROM goal_history WHERE scope_id=@scope),
                    (SELECT count(*) FROM conversation_goal_ledger_updates WHERE execution_scope_id=@scope AND status='succeeded')
                FROM goal_ledgers WHERE scope_id=@scope;
                """, connection);
            verify.Parameters.AddWithValue("scope", first.ScopeId);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(2L, reader.GetInt64(1));
            Assert.Equal(1L, reader.GetInt64(2));
            Assert.Equal(2L, reader.GetInt64(3));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task EditingOriginalIntentAfterCompletionPreservesIdentityAndRecordsPendingSupportHistory()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-intent-proof-{Guid.NewGuid():N}", "Goal intent owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation,
                GoalLedgerTestDelta.ForLedger(first, new("Build package", [new("Build package", "active", [])])), null, token);
            var resultEvidence = await AppendEvidenceAsync(cs, owner.Id, conversation, run, token);
            var completion = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var goalId = Assert.Single(completion.PersistentState!.Goals).Id;
            await store.ApplyAsync(completion, owner.Id, conversation,
                GoalLedgerTestDelta.ForLedger(completion, new("Finished", [new("Build package", "satisfied", [])])), null, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var edit = new NpgsqlCommand("UPDATE messages SET content='Build a different package' WHERE id=@user", connection))
            {
                edit.Parameters.AddWithValue("user", user);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync(token));
            }
            await using var verify = new NpgsqlCommand("""
                SELECT id,payload->>'state',(payload->>'supportPending')::boolean,
                    (payload->>'revision')::bigint,
                    payload->'intentEvidenceRefs' @> to_jsonb(ARRAY[@intent]),
                    payload->'evidenceRefs' @> to_jsonb(ARRAY[@proof]),
                    (SELECT count(*) FROM goal_history WHERE scope_id=@scope AND goal_id=@goal),
                    (SELECT (payload->>'supportPending')::boolean FROM goal_history
                     WHERE scope_id=@scope AND goal_id=@goal AND revision=2),
                    (SELECT semantic_revision FROM goal_ledgers WHERE scope_id=@scope)
                FROM goal_nodes WHERE scope_id=@scope AND id=@goal;
                """, connection);
            verify.Parameters.AddWithValue("scope", first.ScopeId);
            verify.Parameters.AddWithValue("goal", goalId);
            verify.Parameters.AddWithValue("intent", user.ToString());
            verify.Parameters.AddWithValue("proof", resultEvidence.ToString());
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(goalId, reader.GetGuid(0));
            Assert.Equal("satisfied", reader.GetString(1));
            Assert.True(reader.GetBoolean(2));
            Assert.Equal(3L, reader.GetInt64(3));
            Assert.True(reader.GetBoolean(4));
            Assert.True(reader.GetBoolean(5));
            Assert.Equal(3L, reader.GetInt64(6));
            Assert.False(reader.GetBoolean(7));
            Assert.Equal(3L, reader.GetInt64(8));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task CorrectedConstraintRequiresItsOwnRevalidationAfterGoalStateIsReaffirmed()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-detail-proof-{Guid.NewGuid():N}", "Goal detail owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation,
                GoalLedgerTestDelta.ForLedger(first, new("Build package", [new("Build package", "active",
                    [new("constraint", "Keep the exact units.")])])), null, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var edit = new NpgsqlCommand("UPDATE messages SET content='Build package with different units' WHERE id=@user", connection))
            {
                edit.Parameters.AddWithValue("user", user);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync(token));
            }
            var corrected = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var goal = Assert.Single(corrected.PersistentState!.Goals);
            var detail = Assert.Single(goal.Details);
            Assert.True(detail.SupportPending);
            Assert.Equal(2L, detail.Revision);
            var reassert = JsonSerializer.Serialize(new
            {
                decision = "apply",
                operations = new object[]
                {
                    new { op = "set_state", goalRef = "g" + goal.Alias, state = "active",
                        reason = "The outcome remains requested.", evidenceRefs = new[] { user.ToString() } },
                    new { op = "set_focus", goalRef = (string?)null, explanation = "Review the changed constraint first.",
                        reason = "Constraint evidence changed.", evidenceRefs = new[] { user.ToString() } }
                }
            });
            var projection = await store.ApplyAsync(corrected, owner.Id, conversation, reassert, null, token);
            Assert.True(Assert.Single(projection.Goals).SupportPending);
            var next = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.True(Assert.Single(Assert.Single(next.PersistentState!.Goals).Details).SupportPending);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task BackgroundObservationUsesLatestAnchorAndKeepsHistoricalAttachmentEvidence()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-anchor-{Guid.NewGuid():N}", "Goal anchor owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var old = new NpgsqlCommand("""
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                VALUES(gen_random_uuid(),@owner,@conversation,'user','Earlier standalone request',clock_timestamp()-interval '1 day');
                """, connection))
            {
                old.Parameters.AddWithValue("owner", owner.Id);
                old.Parameters.AddWithValue("conversation", conversation);
                await old.ExecuteNonQueryAsync(token);
            }
            await using (var attachment = new NpgsqlCommand("""
                INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,message_id,ordinal,
                    original_file_name,kind,media_type,byte_length,sha256,content,workspace_relative_path,attached_at)
                SELECT gen_random_uuid(),owner_user_id,agent_id,id,@user,0,
                    'requirements.txt','file','text/plain',0,sha256(''::bytea),''::bytea,'attachments/requirements.txt',clock_timestamp()
                FROM conversations WHERE id=@conversation;
                """, connection))
            {
                attachment.Parameters.AddWithValue("user", user);
                attachment.Parameters.AddWithValue("conversation", conversation);
                await attachment.ExecuteNonQueryAsync(token);
            }
            await using var scope = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
            scope.Parameters.AddWithValue("run", run);
            var scopeId = Assert.IsType<Guid>(await scope.ExecuteScalarAsync(token));
            var observation = await new GoalLedgerStore(config).BeginAsync(owner.Id, conversation, Guid.Empty,
                false, null, token, executionScopeId: scopeId);
            Assert.Equal(user, observation.SourceMessageId);
            Assert.Contains(observation.Events, item => item.Content == "Earlier standalone request");
            var original = Assert.Single(observation.Events, item => item.Id == user);
            Assert.Contains("requirements.txt; file; text/plain; bytes=0", original.Content);
            var store = new GoalLedgerStore(config);
            await store.ApplyAsync(observation, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            await AppendEvidenceAsync(cs, owner.Id, conversation, run, token);
            var current = await store.BeginAsync(owner.Id, conversation, Guid.Empty, false, null, token, executionScopeId: scopeId);
            var expanded = await store.ExpandAsync(current, owner.Id, conversation,
                new PersistentGoalContextRequestException([user.ToString()], null), token);
            var recalled = Assert.Single(expanded.ContextEvidence);
            Assert.Equal(original.Content, recalled.Content);
            Assert.Equal(original.ContentSha256, recalled.ContentSha256);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<(Guid Conversation, Guid Run, Guid User)> SeedRunningAsync(
        string cs, Guid owner, CancellationToken token)
    {
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var user = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Goal lifecycle test','Work carefully.');
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Goal lifecycle');
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(@user,@owner,@conversation,@run,0,'user','Build package');
            """, connection);
        command.Parameters.AddWithValue("agent", Guid.NewGuid());
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("user", user);
        await command.ExecuteNonQueryAsync(token);
        return (conversation, run, user);
    }

    private static async Task<Guid> AppendEvidenceAsync(string cs, Guid owner, Guid conversation, Guid run, CancellationToken token)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(@id,@owner,@conversation,@run,1,'assistant','Package build result observed.');
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("run", run);
        await command.ExecuteNonQueryAsync(token);
        return id;
    }

    [PostgreSqlFact]
    public async Task WorkingViewLoadsDependencyConstraintOwnersAndDetailLookupsWithoutAllHistory()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"goal-closure-{Guid.NewGuid():N}", "Goal closure owner"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using var scopeQuery = new NpgsqlCommand(
                "SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary'", connection);
            scopeQuery.Parameters.AddWithValue("conversation", conversation.Id);
            var scope = Assert.IsType<Guid>(await scopeQuery.ExecuteScalarAsync(token));
            var restriction = new PersistentGoalDetail(Guid.NewGuid(), 100, "constraint", "Keep the exact units.", null, false, 1);
            var lookup = new PersistentGoalDetail(Guid.NewGuid(), 101, "progress", "Verified old result.", null, false, 1);
            var goals = Enumerable.Range(1, 20).Select(i => new PersistentGoal(Guid.NewGuid(), i, null,
                "Historical " + i, "satisfied", 1, i == 1 ? [restriction] : i == 3 ? [lookup] : [], [])
           ).ToList();
            var active = new PersistentGoal(Guid.NewGuid(), 21, null, "Current work", "active", 1,
                [
                    new(Guid.NewGuid(), 102, "dependency", "Use the predecessor result.", goals[1].Id, false, 1),
                    new(Guid.NewGuid(), 103, "dependency", "Obsolete predecessor.", goals[2].Id, true, 1)
                ], [restriction.Id]);
            goals.Add(active);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await PersistentGoalStore.InitializeAsync(connection, transaction, scope, null, 0, token);
            await PersistentGoalStore.SaveNodesAsync(connection, transaction, scope, [], goals, null, token);
            var loaded = await PersistentGoalStore.LoadAsync(connection, transaction, scope, token);
            Assert.False(loaded.State.Complete);
            Assert.Equal(11, loaded.State.Goals.Count);
            Assert.Contains(loaded.State.Goals, g => g.Id == goals[0].Id);
            Assert.Contains(loaded.State.Goals, g => g.Id == goals[1].Id);
            Assert.DoesNotContain(loaded.State.Goals, g => g.Id == goals[2].Id);
            var expanded = await PersistentGoalStore.LoadAsync(connection, transaction, scope, token, ["d101"]);
            Assert.Contains(expanded.State.Goals, g => g.Id == goals[2].Id);
            Assert.Equal(expanded.State.Goals.OrderBy(g => g.Alias).Select(g => g.Id),
                expanded.State.Goals.Select(g => g.Id));
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() =>
                PersistentGoalStore.LoadAsync(connection, transaction, scope, token, ["d999"]));
            await transaction.RollbackAsync(token);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
