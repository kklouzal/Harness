using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PersistentGoalStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ExecutionConfigurationChangesFenceUnheldPendingWorkWithoutReobservingCleanScopes()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-config-fence-{Guid.NewGuid():N}", "Goal configuration owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var pending = await SeedRunningAsync(cs, owner.Id, token);
            var clean = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await Change("UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id=@owner");
            await Change("""
                UPDATE goal_ledgers SET observed_generation=dirty_generation,failed_generation=-1
                WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@clean);
                """);
            var before = await Generations();
            Assert.True(before.Pending > 0);
            await Change("UPDATE providers SET name=name||' renamed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            Assert.Equal(before, await Generations());
            await Change("UPDATE providers SET model=model||'-changed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            Assert.Equal((before.Pending + 1, before.Clean), await Generations());
            await Change("UPDATE providers SET enabled=NOT enabled WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id=@owner)");
            Assert.Equal((before.Pending + 2, before.Clean), await Generations());
            await Change("UPDATE provider_defaults SET default_goal_ledger_provider_id=NULL WHERE owner_user_id=@owner");
            Assert.Equal((before.Pending + 3, before.Clean), await Generations());

            async Task Change(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("clean", clean.Run);
                await command.ExecuteNonQueryAsync(token);
            }
            async Task<(long Pending, long Clean)> Generations()
            {
                await using var command = new NpgsqlCommand("""
                    SELECT (SELECT dirty_generation FROM goal_ledgers WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@pending)),
                        (SELECT dirty_generation FROM goal_ledgers WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@clean));
                    """, connection);
                command.Parameters.AddWithValue("pending", pending.Run);
                command.Parameters.AddWithValue("clean", clean.Run);
                await using var reader = await command.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                return (reader.GetInt64(0), reader.GetInt64(1));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task StartupImportsIdleLegacyGoalsOnceAndOnlyKeepsProvenCoverage()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-migration-{Guid.NewGuid():N}", "Goal migration owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var cases = new List<(Guid Conversation, Guid Scope, Guid User, GoalLedgerCursor Cursor)>();
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            for (var variant = 0; variant < 5; variant++)
            {
                var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
                Guid scope;
                GoalLedgerCursor cursor;
                await using (var read = new NpgsqlCommand("""
                    SELECT execution_scope_id,created_at,encode(sha256(convert_to(content,'UTF8')),'hex')
                    FROM messages WHERE id=@user;
                    """, connection))
                {
                    read.Parameters.AddWithValue("user", user);
                    await using var reader = await read.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    scope = reader.GetGuid(0);
                    cursor = new(reader.GetDateTime(1), 0, user, "Build package".Length,
                        "Build package".Length, reader.GetString(2));
                }
                // Reproduce a pre-upgrade database with successful v2 observations,
                // no canonical nodes and either no ledger or an uninitialized row.
                await using var seed = new NpgsqlCommand("""
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                    DELETE FROM goal_ledgers WHERE scope_id=@scope;
                    INSERT INTO goal_ledgers(scope_id,failed_generation) SELECT @scope,1 WHERE @variant=1;
                    INSERT INTO conversation_goal_ledger_updates(id,owner_user_id,conversation_id,
                        run_id,execution_scope_id,revision,status,isolated,source_message_id,
                        source_message_created_at,source_content_sha256,prompt_version,schema_version,
                        ledger,observation_cursor,evidence_version,started_at,completed_at)
                    SELECT gen_random_uuid(),@owner,@conversation,@run,@scope,1,'succeeded',FALSE,m.id,
                        m.created_at,CASE WHEN @variant=4 THEN NULL WHEN @variant=3 THEN sha256('stale'::bytea)
                            ELSE sha256(convert_to(m.content,'UTF8')) END,2,2,@ledger::jsonb,
                        CASE WHEN @variant=1 THEN NULL ELSE @cursor::jsonb END,
                        scope.evidence_epoch + CASE WHEN @variant=2 THEN 1 ELSE 0 END,
                        clock_timestamp(),clock_timestamp()
                    FROM messages m JOIN execution_scopes scope ON scope.id=m.execution_scope_id WHERE m.id=@user;
                    """, connection);
                seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("scope", scope);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("user", user);
                seed.Parameters.AddWithValue("variant", variant);
                seed.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(cursor));
                seed.Parameters.AddWithValue("ledger", GoalLedgerContract.Serialize(new("Build package",
                    [new("Build package", "active", [new("constraint", "Preserve units.")])])));
                await seed.ExecuteNonQueryAsync(token);
                cases.Add((conversation, scope, user, cursor));
            }
            await DatabaseInitializer.InitializeAsync(config);
            var identities = new List<Guid>();
            for (var variant = 0; variant < cases.Count; variant++)
            {
                var item = cases[variant];
                await using var transaction = await connection.BeginTransactionAsync(token);
                var loaded = await PersistentGoalStore.LoadAsync(connection, transaction, item.Scope, token);
                var goal = Assert.Single(loaded.State.Goals);
                Assert.Equal("Build package", goal.Outcome);
                Assert.Equal("imported", goal.Origin);
                Assert.True(goal.SupportPending);
                Assert.True(Assert.Single(goal.Details).SupportPending);
                Assert.Equal(variant == 0 ? item.Cursor : null, loaded.Cursor);
                Assert.Equal(0, loaded.Progress);
                Assert.True(loaded.Generation > loaded.ObservedGeneration);
                identities.Add(goal.Id);
                await transaction.CommitAsync(token);
            }
            // Imported state is visible before any model request or foreground turn.
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var page = await client.GetFromJsonAsync<JsonElement>(
                $"/api/conversations/{cases[0].Conversation}/goals", token);
            Assert.Equal("Build package", page.GetProperty("goals")[0].GetProperty("outcome").GetString());
            var pending = new HashSet<Guid>();
            var after = Guid.Empty;
            while (await GoalLedgerPendingWorker.ReadPendingAsync(cs, after, token) is { } work)
            {
                pending.Add(work.Scope);
                after = work.Scope;
            }
            Assert.All(cases, item => Assert.Contains(item.Scope, pending));
            await DatabaseInitializer.InitializeAsync(config);
            for (var variant = 0; variant < cases.Count; variant++)
            {
                var item = cases[variant];
                await using var transaction = await connection.BeginTransactionAsync(token);
                var loaded = await PersistentGoalStore.LoadAsync(connection, transaction, item.Scope, token);
                Assert.Equal(identities[variant], Assert.Single(loaded.State.Goals).Id);
                await transaction.CommitAsync(token);
                var source = await new GoalLedgerStore(config).BeginAsync(owner.Id, item.Conversation,
                    Guid.Empty, false, null, token, executionScopeId: item.Scope);
                Assert.Equal(variant == 0 ? 0 : 1, source.Events.Count);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task StartupBatchesKnownScopesAndPreservesInitializedHoldsWithoutAdmittingUnknownHistory()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-migration-batch-{Guid.NewGuid():N}", "Goal batch owner");
        var owner = await DatabaseInitializer.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        var conversation = Guid.NewGuid();
        var scopes = Enumerable.Range(0, 67).Select(_ => Guid.NewGuid()).ToArray();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var transaction = await connection.BeginTransactionAsync(token))
            {
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Goal migration batch','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Goal migration batch');
                    INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
                    SELECT id,@owner,@conversation,CASE WHEN ordinal=67 THEN 'legacy_unknown' ELSE 'isolated' END,id
                    FROM unnest(@scopes) WITH ORDINALITY AS item(id,ordinal);
                    INSERT INTO runs(id,owner_user_id,conversation_id,execution_scope_id,status)
                    SELECT id,@owner,@conversation,id,'succeeded' FROM unnest(@scopes) AS item(id);
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    SELECT gen_random_uuid(),@owner,@conversation,id,0,'user','Review this occurrence.' FROM unnest(@scopes) AS item(id);
                    DELETE FROM goal_ledgers WHERE scope_id=ANY(@scopes);
                    INSERT INTO goal_ledgers(scope_id,initialized,failed_generation) VALUES(@held,TRUE,1);
                    """, connection, transaction);
                seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("scopes", scopes);
                seed.Parameters.AddWithValue("held", scopes[0]);
                await seed.ExecuteNonQueryAsync(token);
                await transaction.CommitAsync(token);
            }
            // 65 eligible scopes cross the 64-row migration boundary. Restart
            // must neither admit unknown history nor clear an authoritative hold.
            for (var restart = 0; restart < 2; restart++)
            {
                await DatabaseInitializer.InitializeAsync(config);
                await using var verify = new NpgsqlCommand("""
                    SELECT count(*),count(*) FILTER(WHERE ledger.initialized),
                        count(*) FILTER(WHERE ledger.failed_generation=ledger.dirty_generation),
                        count(*) FILTER(WHERE ledger.dirty_generation>ledger.observed_generation
                            AND ledger.failed_generation<ledger.dirty_generation),
                        count(*) FILTER(WHERE ledger.observation_cursor IS NOT NULL AND ledger.observation_cursor<>'null'::jsonb),
                        sum(ledger.progress_revision),
                        count(*) FILTER(WHERE scope.kind<>'isolated'),
                        (SELECT count(*) FROM conversation_goal_ledger_updates WHERE conversation_id=@conversation)
                    FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                    WHERE scope.conversation_id=@conversation;
                    """, connection);
                verify.Parameters.AddWithValue("conversation", conversation);
                await using var reader = await verify.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                Assert.Equal(66L, reader.GetInt64(0));
                Assert.Equal(66L, reader.GetInt64(1));
                Assert.Equal(1L, reader.GetInt64(2));
                Assert.Equal(65L, reader.GetInt64(3));
                Assert.Equal(0L, reader.GetInt64(4));
                Assert.Equal(0m, reader.GetDecimal(5));
                Assert.Equal(0L, reader.GetInt64(6));
                Assert.Equal(0L, reader.GetInt64(7));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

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
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                VALUES(gen_random_uuid(),@owner,@conversation,'user','Earlier standalone request',clock_timestamp()-interval '1 day');
                """, connection))
            {
                old.Parameters.AddWithValue("run", run);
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
