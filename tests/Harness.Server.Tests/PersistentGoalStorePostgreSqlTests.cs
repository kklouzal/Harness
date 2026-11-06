using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

[Collection(InstanceScope.Name)]
public sealed class PersistentGoalStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task PromptOrSchemaUpgradeReleasesOnlyTheHeldObsoleteGenerationOnce()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs,
            $"goal-contract-retry-{Guid.NewGuid():N}", "Goal contract retry owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var seed = new NpgsqlCommand("""
                UPDATE goal_ledgers SET initialized=TRUE,dirty_generation=1,
                    observed_generation=0,failed_generation=1
                WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                INSERT INTO conversation_goal_ledger_updates(id,owner_user_id,conversation_id,
                    run_id,execution_scope_id,revision,status,isolated,source_message_id,
                    source_message_created_at,prompt_version,schema_version,error,started_at,completed_at)
                SELECT gen_random_uuid(),@owner,@conversation,@run,m.execution_scope_id,1,'failed',FALSE,
                    m.id,m.created_at,@prompt,@schema,'Old model-facing contract rejected this evidence.',
                    clock_timestamp(),clock_timestamp()
                FROM messages m WHERE m.id=@user;
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("user", user);
                seed.Parameters.AddWithValue("prompt", GoalLedgerObserver.PromptVersion - 1);
                seed.Parameters.AddWithValue("schema", GoalLedgerObserver.SchemaVersion);
                await seed.ExecuteNonQueryAsync(token);
            }

            await TestDatabase.InitializeAsync(config, token);
            Assert.Equal((2L, 1L), await Generations());
            await TestDatabase.InitializeAsync(config, token);
            Assert.Equal((2L, 1L), await Generations());

            async Task<(long Dirty, long Failed)> Generations()
            {
                await using var query = new NpgsqlCommand("""
                    SELECT dirty_generation,failed_generation FROM goal_ledgers
                    WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                    """, connection);
                query.Parameters.AddWithValue("run", run);
                await using var reader = await query.ExecuteReaderAsync(token);
                Assert.True(await reader.ReadAsync(token));
                return (reader.GetInt64(0), reader.GetInt64(1));
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task GoalRuntimeChangesReleaseHeldWorkButUnrelatedSettingsDoNot()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs,
            $"goal-runtime-retry-{Guid.NewGuid():N}", "Goal runtime retry owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (_, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            // Settles the request the instance's provider import left.
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var hold = new NpgsqlCommand("""
                UPDATE goal_ledgers SET initialized=TRUE,dirty_generation=1,
                    observed_generation=0,failed_generation=1
                WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                """, connection))
            {
                hold.Parameters.AddWithValue("run", run);
                await hold.ExecuteNonQueryAsync(token);
            }
            // The Settings endpoint's store: the serving role in the instance context, where row-level security shows
            // no goal ledger. Each change reaches the owner's ledgers through the next provider maintenance pass.
            var store = new RuntimeSettingsStore(config);
            var original = await store.GetAsync(token);
            try
            {
                Assert.Equal(1L, await Dirty());
                await Change(current => current with { MemoryPromptCaching = !current.MemoryPromptCaching });
                Assert.Equal(1L, await Dirty());
                await Change(current => current with { GoalLedgerEnableThinking = !current.GoalLedgerEnableThinking });
                Assert.Equal(2L, await Dirty());
                await Change(current => current with { CompactionEnableThinking = !current.CompactionEnableThinking });
                Assert.Equal(3L, await Dirty());
                await Change(current => current with { CompactionPromptCaching = !current.CompactionPromptCaching });
                Assert.Equal(4L, await Dirty());
                await Change(current => current with { ReservedCompletionTokens = current.ReservedCompletionTokens + 1 });
                Assert.Equal(5L, await Dirty());
            }
            finally { await Save(store, original with { Revision = (await store.GetAsync(token)).Revision }, token); }

            async Task Change(Func<RuntimeSettings, RuntimeSettings> edit)
            {
                Assert.NotNull(await Save(store, edit(await store.GetAsync(token)), token));
                await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            }
            async Task<long> Dirty()
            {
                await using var query = new NpgsqlCommand("""
                    SELECT dirty_generation FROM goal_ledgers
                    WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                    """, connection);
                query.Parameters.AddWithValue("run", run);
                return (long)(await query.ExecuteScalarAsync(token))!;
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // Writes every field, as the Settings endpoint does; Revision is the expected current revision.
    internal static Task<RuntimeSettings?> Save(IRuntimeSettingsStore store, RuntimeSettings settings, CancellationToken token) =>
        store.UpdateAsync(settings.ReservedCompletionTokens, settings.ForegroundExecTimeoutSeconds,
            settings.BackgroundExecTimeoutSeconds, settings.InteractiveSessionLimit,
            settings.ArchiveSummaryTargetCharacters, settings.RecentSummaryTargetCharacters,
            settings.GoalLedgerMaxTokens, settings.Revision, token, settings.GoalLedgerMode,
            settings.GoalLedgerEnableThinking, settings.CompactionEnableThinking, settings.GoalLedgerPromptCaching,
            settings.CompactionPromptCaching, settings.MemoryPromptCaching, settings.SkillLearningPromptCaching,
            settings.DeviceCaptureRetentionDays);

    [PostgreSqlFact]
    public async Task ExecutionConfigurationChangesFenceUnheldPendingWorkWithoutReobservingCleanScopes()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-config-fence-{Guid.NewGuid():N}", "Goal configuration owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var pending = await SeedRunningAsync(cs, owner.Id, token);
            var clean = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await Change("UPDATE provider_defaults SET default_goal_ledger_provider_id=default_chat_provider_id WHERE owner_user_id IS NULL");
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            await Change("""
                UPDATE goal_ledgers SET observed_generation=dirty_generation,failed_generation=-1
                WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@clean);
                """);
            var before = await Generations();
            Assert.True(before.Pending > 0);
            await Change("UPDATE providers SET name=name||' renamed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)");
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            Assert.Equal(before, await Generations());
            await Change("UPDATE providers SET model=model||'-changed' WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)");
            // A shared service's change reaches each owner through the durable maintenance request, not its trigger.
            Assert.Equal(before, await Generations());
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            Assert.Equal((before.Pending + 1, before.Clean), await Generations());
            await Change("UPDATE providers SET enabled=NOT enabled WHERE id=(SELECT default_goal_ledger_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)");
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            Assert.Equal((before.Pending + 2, before.Clean), await Generations());
            await Change("UPDATE provider_defaults SET default_goal_ledger_provider_id=NULL WHERE owner_user_id IS NULL");
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            Assert.Equal((before.Pending + 3, before.Clean), await Generations());
            await Change("UPDATE provider_defaults SET default_compaction_provider_id=NULL WHERE owner_user_id IS NULL");
            await PostgresTestSupport.RunProviderMaintenanceAsync(config, token);
            Assert.Equal((before.Pending + 4, before.Clean), await Generations());
            await Change("""
                UPDATE conversations SET selected_model=COALESCE(selected_model,'test-model')||'-changed'
                    WHERE id=@pending_conversation;
                """);
            Assert.Equal((before.Pending + 5, before.Clean), await Generations());
            await Change("UPDATE conversations SET reasoning_effort='high' WHERE id=@pending_conversation");
            Assert.Equal((before.Pending + 6, before.Clean), await Generations());
            await Change("UPDATE conversations SET reasoning_effort='high' WHERE id=@pending_conversation");
            Assert.Equal((before.Pending + 6, before.Clean), await Generations());

            async Task Change(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("clean", clean.Run);
                command.Parameters.AddWithValue("pending_conversation", pending.Conversation);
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
    public async Task LegacyImportNeverReadsALedgerObservedInARewoundTurn()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-rewind-{Guid.NewGuid():N}", "Goal rewind owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            Guid scope;
            await using (var seed = new NpgsqlCommand("""
                UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
                INSERT INTO conversation_goal_ledger_updates(id,owner_user_id,conversation_id,
                    run_id,execution_scope_id,revision,status,isolated,source_message_id,
                    source_message_created_at,source_content_sha256,prompt_version,schema_version,
                    ledger,evidence_version,started_at,completed_at)
                SELECT gen_random_uuid(),@owner,@conversation,@run,m.execution_scope_id,1,'succeeded',FALSE,m.id,
                    m.created_at,sha256(convert_to(m.content,'UTF8')),2,2,@ledger::jsonb,scope.evidence_epoch,
                    clock_timestamp(),clock_timestamp()
                FROM messages m JOIN execution_scopes scope ON scope.id=m.execution_scope_id WHERE m.id=@user
                RETURNING execution_scope_id;
                """, connection))
            {
                seed.Parameters.AddWithValue("run", run);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                seed.Parameters.AddWithValue("user", user);
                seed.Parameters.AddWithValue("ledger", GoalLedgerContract.Serialize(new("Build package",
                    [new("Build package", "active", [new("constraint", "Preserve units.")])])));
                scope = (Guid)(await seed.ExecuteScalarAsync(token))!;
            }

            Assert.NotNull((await ReadAsync()).Ledger);
            // Hidden wholly, or after a visible-through point: the snapshot carries hidden evidence.
            foreach (var hide in new[]
                     {
                         "UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=@run",
                         "UPDATE runs SET transcript_hidden_by=NULL, visible_through_sequence=0 WHERE id=@run"
                     })
            {
                await using (var command = new NpgsqlCommand(hide, connection))
                {
                    command.Parameters.AddWithValue("run", run);
                    await command.ExecuteNonQueryAsync(token);
                }
                var hidden = await ReadAsync();
                Assert.Equal(0, hidden.Revision);
                Assert.Null(hidden.Ledger);
            }

            // A scope observation (pending catch-up) records no run, yet its window covered the
            // same hidden tail: its snapshot is never imported either.
            await using (var scopeObservation = new NpgsqlCommand("""
                UPDATE conversation_goal_ledger_updates SET run_id=NULL WHERE run_id=@run;
                """, connection))
            {
                scopeObservation.Parameters.AddWithValue("run", run);
                Assert.Equal(1, await scopeObservation.ExecuteNonQueryAsync(token));
            }
            var unattributed = await ReadAsync();
            Assert.Equal(0, unattributed.Revision);
            Assert.Null(unattributed.Ledger);
            // Once nothing in the scope is hidden, the same snapshot is importable again.
            await using (var restore = new NpgsqlCommand(
                "UPDATE runs SET visible_through_sequence=NULL WHERE id=@run", connection))
            {
                restore.Parameters.AddWithValue("run", run);
                await restore.ExecuteNonQueryAsync(token);
            }
            Assert.NotNull((await ReadAsync()).Ledger);

            async Task<(long Revision, GoalLedger? Ledger, GoalLedgerCursor? Cursor)> ReadAsync()
            {
                await using var transaction = await connection.BeginTransactionAsync(token);
                await using var epoch = new NpgsqlCommand("SELECT evidence_epoch FROM execution_scopes WHERE id=@scope", connection, transaction);
                epoch.Parameters.AddWithValue("scope", scope);
                var value = (long)(await epoch.ExecuteScalarAsync(token))!;
                var legacy = await PersistentGoalStore.ReadLegacyAsync(connection, transaction, owner.Id, conversation, scope,
                    value, token);
                await transaction.RollbackAsync(token);
                return legacy;
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task StartupImportsIdleLegacyGoalsOnceAndOnlyKeepsProvenCoverage()
    {
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"goal-migration-{Guid.NewGuid():N}", "Goal migration owner");
        var owner = await TestDatabase.InitializeAsync(config);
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
            await TestDatabase.InitializeAsync(config);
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
            while ((await GoalLedgerPendingWorker.ReadPendingAsync(cs, owner.Id, after, token)).Work is { } work)
            {
                pending.Add(work.Scope);
                after = work.Scope;
            }
            Assert.All(cases, item => Assert.Contains(item.Scope, pending));
            await TestDatabase.InitializeAsync(config);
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
        await using var schema = new PrivatePostgresSchema();
        await schema.InitializeAsync();
        var cs = schema.ConnectionString;
        var config = PostgresTestSupport.Configuration(cs, $"goal-migration-batch-{Guid.NewGuid():N}", "Goal batch owner");
        var owner = await TestDatabase.InitializeAsync(config);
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
                await TestDatabase.InitializeAsync(config);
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
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-noop-{Guid.NewGuid():N}", "Goal no-op owner");
        var owner = await TestDatabase.InitializeAsync(config);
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
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-intent-proof-{Guid.NewGuid():N}", "Goal intent owner");
        var owner = await TestDatabase.InitializeAsync(config);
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
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-detail-proof-{Guid.NewGuid():N}", "Goal detail owner");
        var owner = await TestDatabase.InitializeAsync(config);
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
    public async Task ProposedBudgetRejectionPreservesPendingStateAndSpilloverCanCommit()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-budget-commit-{Guid.NewGuid():N}", "Goal budget owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var source = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var operations = GoalLedgerTestDelta.ForLedger(source,
                new("Build package", [new("Build package", "active", [])]));
            var before = await BudgetCommitSnapshotAsync(cs, source, token);
            var over = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ApplyAsync(
                source, owner.Id, conversation, operations, null, token, BudgetMeter(owner.Id, new CommitMetrics(126))));
            Assert.True(over.ProposalRejected);
            Assert.Equal(before, await BudgetCommitSnapshotAsync(cs, source, token));
            var unavailable = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ApplyAsync(
                source, owner.Id, conversation, operations, null, token,
                new GoalLedgerTokenBudget(null, null, 100, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)));
            Assert.False(unavailable.ProposalRejected);
            Assert.Equal(before, await BudgetCommitSnapshotAsync(cs, source, token));

            var accepted = await store.ApplyAsync(source, owner.Id, conversation, operations, null, token,
                BudgetMeter(owner.Id, new CommitMetrics(125)));
            Assert.Equal("Build package", Assert.Single(accepted.Goals).Outcome);
            var replay = await store.ApplyAsync(source, owner.Id, conversation, operations, null, token,
                new GoalLedgerTokenBudget(null, null, 100, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
            Assert.Equal(GoalLedgerContract.Serialize(accepted), GoalLedgerContract.Serialize(replay));
            Assert.NotEqual(before, await BudgetCommitSnapshotAsync(cs, source, token));
            var after = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.Empty(after.Events);
            Assert.Equal(source.ProgressRevision + 1, after.ProgressRevision);
            Assert.Equal(source.InputCursor, after.InputCursor);
            Assert.Single(after.PersistentState!.Goals);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ProposalMeasurementHoldsNoConversationLockAndEpochChangePreventsCommit()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-budget-race-{Guid.NewGuid():N}", "Goal budget race owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var source = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var before = await BudgetCommitSnapshotAsync(cs, source, token);
            var metrics = new CommitMetrics(100, async countToken =>
            {
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(countToken);
                await using var transaction = await connection.BeginTransactionAsync(countToken);
                // NOWAIT makes a regression fail immediately instead of deadlocking
                // the provider measurement against the operation waiting for it.
                await using var command = new NpgsqlCommand("""
                    SELECT 1 FROM conversations WHERE id=@conversation FOR UPDATE NOWAIT;
                    UPDATE execution_scopes SET evidence_epoch=evidence_epoch+1 WHERE id=@scope;
                    """, connection, transaction);
                command.Parameters.AddWithValue("conversation", conversation);
                command.Parameters.AddWithValue("scope", source.ScopeId);
                await command.ExecuteNonQueryAsync(countToken);
                await transaction.CommitAsync(countToken);
            });
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApplyAsync(source,
                owner.Id, conversation, GoalLedgerTestDelta.ForLedger(source,
                    new("Build package", [new("Build package", "active", [])])), null, token, BudgetMeter(owner.Id, metrics)));
            Assert.Contains("changed before completion", failure.Message);
            Assert.Equal(2, metrics.Calls);
            Assert.Equal(before, await BudgetCommitSnapshotAsync(cs, source, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static GoalLedgerTokenBudget BudgetMeter(Guid owner, IProviderPromptMetricsCapability metrics) => new(
        new ProviderConfig(Guid.NewGuid(), owner, "Main", ProviderTypes.Vllm, new Uri("http://unused.invalid"),
            "main-model", TimeSpan.FromSeconds(30), true, 0), metrics, 100,
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    private static async Task<string> BudgetCommitSnapshotAsync(string cs, GoalLedgerObservationSource source, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'ledger',(SELECT to_jsonb(ledger) FROM goal_ledgers ledger WHERE scope_id=@scope),
                'nodes',(SELECT jsonb_agg(to_jsonb(node) ORDER BY alias) FROM goal_nodes node WHERE scope_id=@scope),
                'history',(SELECT count(*) FROM goal_history WHERE scope_id=@scope),
                'attempt',(SELECT to_jsonb(attempt) FROM conversation_goal_ledger_updates attempt WHERE id=@attempt))::text;
            """, connection);
        command.Parameters.AddWithValue("scope", source.ScopeId);
        command.Parameters.AddWithValue("attempt", source.AttemptId);
        return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
    }

    private sealed class CommitMetrics(int delta, Func<CancellationToken, Task>? duringProjection = null) : IProviderPromptMetricsCapability
    {
        internal int Calls;
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken token) => throw new InvalidOperationException("Ledger injection uses main-conversation counting.");
        public async Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        {
            Assert.Empty(tools);
            token.ThrowIfCancellationRequested();
            Calls++;
            if (Calls == 1)
            {
                Assert.Equal(HarnessMessageKind.User, Assert.Single(messages).Kind);
                return 10;
            }
            Assert.Collection(messages,
                guidance => Assert.Equal(HarnessMessageKind.GoalGuidance, guidance.Kind),
                user => Assert.Equal(HarnessMessageKind.User, user.Kind));
            Assert.Single(GoalGuidance.ForProvider(messages));
            if (duringProjection is not null) await duringProjection(token);
            return 10 + delta;
        }
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => throw new NotSupportedException();
    }

    [PostgreSqlFact]
    public async Task ExplicitRetiredProgressLookupIsVisibleBoundedToObservationAndRecallsEvidence()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-retired-lookup-{Guid.NewGuid():N}", "Goal retired lookup owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation, GoalLedgerTestDelta.ForLedger(first,
                new("Build package", [new("Build package", "active",
                    [new("progress", "Original investigation"), new("progress", "Original implementation")])])), null, token);
            var retractionEvidence = await AppendEvidenceAsync(cs, owner.Id, conversation, run, token);
            var retirement = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var details = Assert.Single(retirement.PersistentState!.Goals).Details;
            await store.ApplyAsync(retirement, owner.Id, conversation, JsonSerializer.Serialize(new
            {
                decision = "apply",
                operations = details.Select(detail => new
                {
                    op = "retract_detail",
                    detailRef = $"d{detail.Alias}",
                    reason = "Superseded progress retired.",
                    evidenceRefs = new[] { retractionEvidence.ToString() }
                })
            }), null, token);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,@run,2,'assistant','Review historical findings');
                    """, connection);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation);
                insert.Parameters.AddWithValue("run", run);
                await insert.ExecuteNonQueryAsync(token);
            }
            var current = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.Empty(VisibleDetails(current));
            var request = new PersistentGoalContextRequestException([$"d{details[0].Alias}"], null);
            Assert.Contains("requested_references_unavailable_at_frontier", GoalLedgerStore.NoAdditionalContextReason(current, request));
            var expanded = await store.ExpandAsync(current, owner.Id, conversation, request, token);
            var shown = Assert.Single(VisibleDetails(expanded));
            Assert.Equal(details[0].Text, shown.GetProperty("text").GetString());
            Assert.True(shown.GetProperty("retracted").GetBoolean());
            Assert.Equal(retractionEvidence, Assert.Single(expanded.ContextEvidence).Id);
            Assert.DoesNotContain("requestedHistoricalDetailAliases", JsonSerializer.Serialize(expanded.PersistentState,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            var repeated = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                expanded, owner.Id, conversation, request, token));
            Assert.Contains("requested_references_already_supplied", repeated.Message);
            Assert.True(repeated.ContextRequestRejected);
            // The second lookup reveals another detail even though its evidence is
            // already supplied, and retains the first request-local historical view.
            var second = await store.ExpandAsync(expanded, owner.Id, conversation,
                new PersistentGoalContextRequestException([$"d{details[1].Alias}"], null), token);
            Assert.Equal(2, VisibleDetails(second).Length);
            Assert.Single(second.ContextEvidence);
            await store.ApplyAsync(second, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            var fresh = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.Empty(fresh.PersistentState!.RequestedHistoricalDetailAliases);
            Assert.Empty(VisibleDetails(fresh));
            Assert.Equal(2, Assert.Single(fresh.PersistentState.Goals).Details.Count);

            static JsonElement[] VisibleDetails(GoalLedgerObservationSource source) =>
                JsonSerializer.SerializeToElement(PersistentGoalStore.PromptView(source.PersistentState!),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("goals")[0]
                    .GetProperty("details").EnumerateArray().ToArray();
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task OversizedRecallReturnsRecoverableFeedbackWithoutDiscardingEarlierContext()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-recall-bound-{Guid.NewGuid():N}", "Goal recall owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var evidence = new List<Guid> { user };
            for (var i = 0; i < 32; i++) evidence.Add(await AppendEvidenceAsync(cs, owner.Id, conversation, run, token, i + 1));
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation, "{\"decision\":\"apply\",\"operations\":[]}", null, token);
            await AppendEvidenceAsync(cs, owner.Id, conversation, run, token, 33);
            var current = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var expanded = await store.ExpandAsync(current, owner.Id, conversation,
                new PersistentGoalContextRequestException(evidence.Take(32).Select(id => id.ToString()).ToArray(), null), token);
            Assert.Equal(32, expanded.ContextEvidence.Count);
            var error = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(expanded,
                owner.Id, conversation, new PersistentGoalContextRequestException([evidence[32].ToString()], null), token));
            Assert.True(error.ContextRequestRejected);
            Assert.Contains("32 recalled evidence", error.Message);
            Assert.Equal(32, expanded.ContextEvidence.Count);
            Assert.Empty(current.ContextEvidence);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task AliasExpansionRecallsPrefixBesideCurrentContinuationWithoutAdvancingFrontier()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-prefix-evidence-{Guid.NewGuid():N}", "Goal prefix owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var content = "Build package; preserve these requirements. " + new string('x', 160_000);
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var edit = new NpgsqlCommand("UPDATE messages SET content=@content WHERE id=@user", connection);
                edit.Parameters.AddWithValue("content", content);
                edit.Parameters.AddWithValue("user", user);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync(token));
            }
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var prefix = Assert.Single(first.Events);
            Assert.Equal(0, prefix.Offset);
            Assert.True(first.HasMoreEvents);
            await store.ApplyAsync(first, owner.Id, conversation, GoalLedgerTestDelta.ForLedger(first,
                new("Build package", [new("Build package", "active", [new("constraint", "Preserve requirements")])])), null, token);
            var middle = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(middle, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
            var current = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var continuation = Assert.Single(current.Events);
            Assert.Equal(user, continuation.Id);
            Assert.Equal(prefix.Content.Length + Assert.Single(middle.Events).Content.Length, continuation.Offset);
            Assert.True(continuation.Offset > prefix.Content.Length); // A real gap remains explicit in the payload.
            var detail = Assert.Single(Assert.Single(current.PersistentState!.Goals).Details);
            var request = new PersistentGoalContextRequestException([$"d{detail.Alias}"], null);
            var expanded = await store.ExpandAsync(current, owner.Id, conversation, request, token);
            var recalled = Assert.Single(expanded.ContextEvidence);
            Assert.StartsWith(prefix.Content, recalled.Content, StringComparison.Ordinal);
            Assert.True(recalled.Content.Length < continuation.Offset);
            Assert.Equal(0, recalled.Offset);
            Assert.Equal(continuation.ContentSha256, recalled.ContentSha256);
            var resizedContinuation = Assert.Single(expanded.Events);
            Assert.Equal(continuation.Id, resizedContinuation.Id);
            Assert.Equal(continuation.Offset, resizedContinuation.Offset);
            Assert.Equal(continuation.ContentSha256, resizedContinuation.ContentSha256);
            Assert.StartsWith(resizedContinuation.Content, continuation.Content, StringComparison.Ordinal);
            Assert.True(expanded.InputCursor!.Offset <= current.InputCursor!.Offset);
            Assert.True(expanded.HasMoreEvents);
            using var payload = JsonDocument.Parse(GoalLedgerObserver.CreatePayload(expanded.PreviousLedger,
                expanded.Events, expanded.EarlierEventsOmitted, expanded.PersistentState, expanded.ContextEvidence));
            Assert.Equal(0, payload.RootElement.GetProperty("contextEvidence")[0].GetProperty("offset").GetInt32());
            Assert.Equal(continuation.Offset, payload.RootElement.GetProperty("events")[0]
                .GetProperty("part").GetProperty("offset").GetInt32());
            await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                expanded, owner.Id, conversation, request, token));
            var stale = current with { Events = [continuation with { ContentSha256 = new string('0', 64) }] };
            var changed = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                stale, owner.Id, conversation, request, token));
            Assert.Contains("changed during prefix expansion", changed.Message);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task AliasExpansionRecoversVisibleDetailAndGoalEvidenceWithoutDuplicatesOrScopeLeaks()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-alias-evidence-{Guid.NewGuid():N}", "Goal alias owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, user) = await SeedRunningAsync(cs, owner.Id, token);
            var other = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var first = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            await store.ApplyAsync(first, owner.Id, conversation,
                GoalLedgerTestDelta.ForLedger(first, new("Build package",
                    [new("Build package", "active", [new("progress", "Requirements recorded")])])), null, token);
            await AppendEvidenceAsync(cs, owner.Id, conversation, run, token);
            var current = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            var goal = Assert.Single(current.PersistentState!.Goals);
            var detail = Assert.Single(goal.Details);
            Assert.DoesNotContain(current.Events, item => item.Id == user);

            var detailExpansion = await store.ExpandAsync(current, owner.Id, conversation,
                new PersistentGoalContextRequestException([$"d{detail.Alias}"], null), token);
            Assert.Equal(user, Assert.Single(detailExpansion.ContextEvidence).Id);
            var goalExpansion = await store.ExpandAsync(current, owner.Id, conversation,
                new PersistentGoalContextRequestException([$"g{goal.Alias}", $"d{detail.Alias}", user.ToString()], null), token);
            Assert.Equal(user, Assert.Single(goalExpansion.ContextEvidence).Id);
            var repeated = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                goalExpansion, owner.Id, conversation,
                new PersistentGoalContextRequestException([$"d{detail.Alias}"], null), token));
            Assert.Contains("requested_references_already_supplied", repeated.Message);
            Assert.True(repeated.ContextRequestRejected);

            var crossScope = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                current, owner.Id, conversation,
                new PersistentGoalContextRequestException([other.User.ToString()], null), token));
            var missing = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                current, owner.Id, conversation,
                new PersistentGoalContextRequestException([Guid.NewGuid().ToString()], null), token));
            Assert.Equal(missing.Message, crossScope.Message);
            // A later insert does not change the evidence epoch, but must remain beyond
            // this pending observation's cursor until the next chronological batch.
            var future = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@id,@owner,@conversation,@run,2,'assistant','Later result');
                    """, connection);
                insert.Parameters.AddWithValue("id", future);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation);
                insert.Parameters.AddWithValue("run", run);
                await insert.ExecuteNonQueryAsync(token);
            }
            var beyondFrontier = await Assert.ThrowsAsync<GoalLedgerUnavailableException>(() => store.ExpandAsync(
                current, owner.Id, conversation,
                new PersistentGoalContextRequestException([future.ToString()], null), token));
            Assert.Equal(missing.Message, beyondFrontier.Message);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task BackgroundObservationUsesLatestAnchorAndKeepsHistoricalAttachmentEvidence()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-anchor-{Guid.NewGuid():N}", "Goal anchor owner");
        var owner = await TestDatabase.InitializeAsync(config);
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

    // Regression for a long conversation whose completed goals each retained a dozen
    // progress details: the working ledger (main guidance, budget and observer view)
    // must stay bounded while canonical goal rows keep every detail for history,
    // need_context recall and reopening.
    [PostgreSqlFact]
    public async Task CompletedGoalsLeaveTheWorkingLedgerButKeepCanonicalDetailsAndRecall()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-closed-retention-{Guid.NewGuid():N}", "Goal closed retention owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            var store = new GoalLedgerStore(config);
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var sequence = 1;
            var openSizes = new List<int>();
            var closedSizes = new List<int>();
            for (var cycle = 0; cycle < 12; cycle++)
            {
                if (cycle > 0) await AppendEvidenceAsync(cs, owner.Id, conversation, run, token, sequence++);
                var start = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
                var evidence = start.Events[^1].Id.ToString();
                await store.ApplyAsync(start, owner.Id, conversation, JsonSerializer.Serialize(new
                {
                    decision = "apply",
                    operations = new object[]
                    {
                        new { op = "add_goal", newRef = "new:work", parentRef = (string?)null, outcome = $"Fix playtest batch {cycle}",
                            state = "active", origin = "user_explicit", reason = "User asked.", evidenceRefs = new[] { evidence } },
                        new { op = "set_focus", goalRef = "new:work", explanation = "Fix the batch", reason = "Current work.", evidenceRefs = new[] { evidence } }
                    }.Concat(Enumerable.Range(0, 10).Select(i => (object)new
                    {
                        op = "add_detail",
                        newRef = $"new:p{i}",
                        goalRef = "new:work",
                        kind = "progress",
                        text = $"CLOSED_CANDIDATE batch {cycle} finding {i} " + new string('x', 860),
                        reason = "Observed.",
                        evidenceRefs = new[] { evidence }
                    })).ToArray()
                }), null, token);
                await AppendEvidenceAsync(cs, owner.Id, conversation, run, token, sequence++);
                var finish = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
                openSizes.Add(System.Text.Encoding.UTF8.GetByteCount(GoalGuidance.Snapshot(finish.PreviousLedger!)));
                var work = finish.PersistentState!.Goals.Single(goal => goal.State == "active");
                await store.ApplyAsync(finish, owner.Id, conversation, JsonSerializer.Serialize(new
                {
                    decision = "apply",
                    operations = new[] { new { op = "set_state", goalRef = $"g{work.Alias}", state = "satisfied",
                        reason = "Verified.", evidenceRefs = new[] { finish.Events[^1].Id.ToString() } } }
                }), null, token);
                await AppendEvidenceAsync(cs, owner.Id, conversation, run, token, sequence++);
                var idle = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
                var snapshot = GoalGuidance.Snapshot(idle.PreviousLedger!);
                closedSizes.Add(System.Text.Encoding.UTF8.GetByteCount(snapshot));
                Assert.DoesNotContain("CLOSED_CANDIDATE", snapshot);
                Assert.DoesNotContain("CLOSED_CANDIDATE", JsonSerializer.Serialize(PersistentGoalStore.PromptView(idle.PersistentState!), web));
                if (cycle < 11) await store.ApplyAsync(idle, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
                else
                {
                    // Explicit recall restores one closed goal's details for this observation only.
                    var expanded = await store.ExpandAsync(idle, owner.Id, conversation,
                        new PersistentGoalContextRequestException(["g1"], null), token);
                    var view = JsonSerializer.SerializeToElement(PersistentGoalStore.PromptView(expanded.PersistentState!), web);
                    Assert.Equal(10, view.GetProperty("goals").EnumerateArray()
                        .Single(goal => goal.GetProperty("goalRef").GetString() == "g1").GetProperty("details").GetArrayLength());
                    Assert.Contains("CLOSED_CANDIDATE batch 0", view.GetRawText());
                    await store.ApplyAsync(expanded, owner.Id, conversation, GoalLedgerTestDelta.Empty, null, token);
                }
            }
            // Open work keeps its evidence within the default 16,384 target even in UTF-8 bytes;
            // completed goals cost a bounded outcome line each (eight newest are in view).
            Assert.All(openSizes, size => Assert.InRange(size, 9_000, 16_384));
            Assert.All(closedSizes, size => Assert.InRange(size, 1, 2_048));
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using var verify = new NpgsqlCommand("""
                SELECT count(*),min(jsonb_array_length(payload->'details')),max(jsonb_array_length(payload->'details'))
                FROM goal_nodes WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run) AND state='satisfied';
                """, connection);
            verify.Parameters.AddWithValue("run", run);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal((12L, 10, 10), (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // An owner without a provider_defaults row has no goal provider. Its failure must
    // still hold the unchanged generation; otherwise idle catch-up re-dispatches the
    // same evidence on every rotation, writing a failed attempt and warning each time.
    [PostgreSqlFact]
    public async Task UnconfiguredOwnerWithoutProviderDefaultsHoldsUnchangedFailedEvidence()
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-no-defaults-{Guid.NewGuid():N}", "Goal no defaults owner");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        try
        {
            var (conversation, run, _) = await SeedRunningAsync(cs, owner.Id, token);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(token);
            await using (var delete = new NpgsqlCommand("DELETE FROM provider_defaults WHERE owner_user_id IS NULL", connection))
            {
                delete.Parameters.AddWithValue("owner", owner.Id);
                await delete.ExecuteNonQueryAsync(token);
            }
            var store = new GoalLedgerStore(config);
            var source = await store.BeginAsync(owner.Id, conversation, run, false, null, token);
            Assert.True(source.HasNewEvents);
            await store.FailAsync(source, owner.Id, conversation, "No explicit goal-ledger provider is configured.", token);
            await using var verify = new NpgsqlCommand("SELECT failed_generation FROM goal_ledgers WHERE scope_id=@scope", connection);
            verify.Parameters.AddWithValue("scope", source.ScopeId);
            Assert.Equal(source.DirtyGeneration, await verify.ExecuteScalarAsync(token));
            await Assert.ThrowsAsync<GoalLedgerAdmissionHeldException>(() =>
                store.BeginAsync(owner.Id, conversation, run, false, null, token));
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

    private static async Task<Guid> AppendEvidenceAsync(string cs, Guid owner, Guid conversation, Guid run, CancellationToken token, int sequence = 1)
    {
        var id = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(@id,@owner,@conversation,@run,@sequence,'assistant','Package build result observed.');
            """, connection);
        command.Parameters.AddWithValue("sequence", sequence);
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
        var cs = InstanceScope.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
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
