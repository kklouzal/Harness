using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillStorePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task PublicationIsAtomicScopedAndWithdrawsCorrectedSources()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"skill-store-{Guid.NewGuid():N}", "Skill store tests");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        const string evidence = "List zebra archive members before extraction; all extracted paths remained beneath the destination.";
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill source');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user',@content);
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message); seed.Parameters.AddWithValue("content", evidence);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs);
            Assert.Equal(SkillMode.Disabled, await store.GetModeAsync(owner.Id, ct));
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            var proof = new SkillSourceProof("message", message, SkillContract.HashContent(evidence));
            await using (var rollback = await connection.BeginTransactionAsync(ct))
            {
                Assert.NotNull(await store.PublishAsync(connection, rollback, owner.Id, agent, SkillContractTests.Example, [proof], false, ct));
                await rollback.RollbackAsync(ct);
            }
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zebra", ct));
            StoredSkill published;
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                published = (await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example, [proof], false, ct))!;
                Assert.NotNull(published);
                await transaction.CommitAsync(ct);
            }
            Assert.Equal(published.Id, Assert.Single(await store.LookupAsync(owner.Id, agent, "zebra archive", ct)).Id);
            Assert.Empty(await store.LookupAsync(owner.Id, Guid.NewGuid(), "zebra", ct));
            Assert.Empty(await store.LookupAsync(Guid.NewGuid(), agent, "zebra", ct));
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zeb", ct));
            Assert.Single(await store.LookupAsync(owner.Id, agent, "Please help me inspect the zebra archive before we extract all files into our output folder", ct));
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "Please check the file and create a report with results", ct));
            Assert.True(await store.RecordUseAsync(owner.Id, agent, published.Id, "accepted-test-receipt", ct));
            Assert.False(await store.RecordUseAsync(owner.Id, agent, published.Id, "accepted-test-receipt", ct));
            await using (var duplicate = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, duplicate, owner.Id, agent, SkillContractTests.Example, [proof], false, ct));
                await duplicate.RollbackAsync(ct);
            }
            await using (var refinement = await connection.BeginTransactionAsync(ct))
            {
                var revised = await store.PublishAsync(connection, refinement, owner.Id, agent,
                    SkillContractTests.Example with { Summary = "Inspect zebra archive paths before extraction." }, [proof], false, ct, published.Id, 1);
                Assert.NotNull(revised); Assert.Equal(published.Id, revised.Id); Assert.Equal(2, revised.Revision);
                await refinement.CommitAsync(ct);
            }
            Assert.Equal(2, Assert.Single(await store.LookupAsync(owner.Id, agent, "zebra", ct)).Revision);
            Assert.Equal(published.Body, (await store.GetRevisionAsync(owner.Id, agent, published.Id, 1, ct))!.Body);
            await using (var staleRevision = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, staleRevision, owner.Id, agent,
                    SkillContractTests.Example with { Summary = "Another archive refinement." }, [proof], false, ct, published.Id, 1));
                await staleRevision.RollbackAsync(ct);
            }
            await using (var retire = new NpgsqlCommand("UPDATE skills SET status='retired',active_revision=NULL,retirement_reason='operator' WHERE id=@id", connection))
            { retire.Parameters.AddWithValue("id", published.Id); await retire.ExecuteNonQueryAsync(ct); }
            var retired = Assert.Single(await store.SearchForLearningAsync(owner.Id, agent, "zebra", ct));
            Assert.Equal("retired", retired.Status);
            Assert.Equal("operator", retired.RetirementReason);
            Assert.Equal(SkillActivationOutcome.Conflict, await store.ActivateAsync(owner.Id, agent, published.Id, 2, ct));
            await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Correction: that archive validation omitted symbolic links.' WHERE id=@id", connection))
            {
                correction.Parameters.AddWithValue("id", message); await correction.ExecuteNonQueryAsync(ct);
            }
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zebra", ct));
            Assert.Null(await store.GetRevisionAsync(owner.Id, agent, published.Id, 1, ct));
            await using (var stale = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, stale, owner.Id, agent, SkillContractTests.Example, [proof], false, ct));
                await stale.RollbackAsync(ct);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task ShadowDisabledAndOrdinarySourceDeletionPreserveIsolation()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(cs, $"skill-modes-{Guid.NewGuid():N}", "Skill mode tests");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Source');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','zebra evidence');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id); seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs); await store.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example, [new("message", message, SkillContract.HashContent("zebra evidence"))], false, ct));
                Assert.NotNull(await store.PublishAsync(connection, transaction, owner.Id, agent, SkillContractTests.Example, [new("message", message, SkillContract.HashContent("zebra evidence"))], true, ct));
                await transaction.CommitAsync(ct);
            }
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zebra", ct));
            var shadow = Assert.Single(await store.SearchForLearningAsync(owner.Id, agent, "zebra", ct));
            Assert.Equal("shadow", shadow.Status);
            Assert.Equal(SkillActivationOutcome.Conflict, await store.ActivateAsync(owner.Id, agent, shadow.Id, 1, ct));
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zebra", ct));
            Assert.Equal(SkillActivationOutcome.NotFound, await store.ActivateAsync(owner.Id, Guid.NewGuid(), shadow.Id, 1, ct));
            Assert.Equal(SkillActivationOutcome.Conflict, await store.ActivateAsync(owner.Id, agent, shadow.Id, 2, ct));
            Assert.Equal(SkillActivationOutcome.Activated, await store.ActivateAsync(owner.Id, agent, shadow.Id, 1, ct));
            Assert.Equal(shadow.Id, Assert.Single(await store.LookupAsync(owner.Id, agent, "zebra", ct)).Id);
            Assert.Equal(SkillActivationOutcome.Conflict, await store.ActivateAsync(owner.Id, agent, shadow.Id, 1, ct));
            await using (var ordinaryDelete = new NpgsqlCommand("DELETE FROM messages WHERE id=@id", connection))
            { ordinaryDelete.Parameters.AddWithValue("id", message); await ordinaryDelete.ExecuteNonQueryAsync(ct); }
            Assert.Single(await store.SearchForLearningAsync(owner.Id, agent, "zebra", ct));
            await using (var restoreFixture = new NpgsqlCommand("INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@id,@owner,@conversation,'user','zebra evidence')", connection))
            { restoreFixture.Parameters.AddWithValue("id", message); restoreFixture.Parameters.AddWithValue("owner", owner.Id); restoreFixture.Parameters.AddWithValue("conversation", conversation); await restoreFixture.ExecuteNonQueryAsync(ct); }
            await using (var expire = new NpgsqlCommand("UPDATE skills SET activated_at=clock_timestamp()-interval '121 days' WHERE owner_user_id=@owner", connection))
            { expire.Parameters.AddWithValue("owner", owner.Id); await expire.ExecuteNonQueryAsync(ct); }
            Assert.Equal(1, await store.RetireInactiveAsync(ct));
            Assert.Empty(await store.SearchForLearningAsync(owner.Id, agent, "zebra", ct));
            await using (var remine = await connection.BeginTransactionAsync(ct))
            {
                Assert.Null(await store.PublishAsync(connection, remine, owner.Id, agent,
                    SkillContractTests.Example with { Title = "Another zebra archive method" },
                    [new("message", message, SkillContract.HashContent("zebra evidence"))], false, ct));
                await remine.RollbackAsync(ct);
            }
            await using (var deletion = new NpgsqlCommand("DELETE FROM messages WHERE id=@id", connection))
            { deletion.Parameters.AddWithValue("id", message); await deletion.ExecuteNonQueryAsync(ct); }
            Assert.Empty(await store.SearchForLearningAsync(owner.Id, agent, "zebra", ct));
            await store.SetModeAsync(owner.Id, SkillMode.Disabled, ct);
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "zebra", ct));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
    [PostgreSqlFact]
    public async Task ExactDuplicateBodiesAreSuppressedWhileFreshSupportCanReplaceRetiredMethodsAndShortToolsMatch()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
            $"skill-dedup-{Guid.NewGuid():N}", "Skill dedup"));
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'dedup','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Independent evidence');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@first,@owner,@conversation,'user','first demonstrated method'),(@second,@owner,@conversation,'user','later demonstrated method');
                """, connection))
            {
                seed.Parameters.AddWithValue("owner", owner.Id); seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("first", first); seed.Parameters.AddWithValue("second", second);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs);
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            var firstProof = new SkillSourceProof("message", first, SkillContract.HashContent("first demonstrated method"));
            var secondProof = new SkillSourceProof("message", second, SkillContract.HashContent("later demonstrated method"));
            async Task<StoredSkill?> Publish(SkillDocument document, SkillSourceProof proof)
            {
                await using var transaction = await connection.BeginTransactionAsync(ct);
                var result = await store.PublishAsync(connection, transaction, owner.Id, agent, document, [proof], false, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            var original = await Publish(SkillContractTests.Example, firstProof);
            Assert.NotNull(original);
            Assert.Null(await Publish(SkillContractTests.Example, secondProof));
            await using (var retire = new NpgsqlCommand("UPDATE skills SET status='retired',active_revision=NULL,retirement_reason='operator' WHERE id=@id", connection))
            { retire.Parameters.AddWithValue("id", original.Id); await retire.ExecuteNonQueryAsync(ct); }
            Assert.Null(await Publish(SkillContractTests.Example, firstProof));
            var replacement = await Publish(SkillContractTests.Example, secondProof);
            Assert.NotNull(replacement); Assert.NotEqual(original.Id, replacement.Id);
            foreach (var tool in new[] { "jq", "rg", "API" })
            {
                var procedure = new SkillDocument($"Inspect structured data with {tool}", "Inspect a supported structured input.",
                    $"When {tool} inspection is required.", [], [$"Inspect the input with {tool}."], [], ["Verify the selected records against the input."], []);
                var saved = await Publish(procedure, secondProof);
                Assert.NotNull(saved);
                Assert.Equal(saved.Id, Assert.Single(await store.LookupAsync(owner.Id, agent, tool, ct)).Id);
            }
            Assert.Empty(await store.LookupAsync(owner.Id, agent, "Do it for us and create a report", ct));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task RetentionPreservesExactBoundaryAndRedactsOnlyExpiredRevisions()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skill-retention-{Guid.NewGuid():N}", "Retention tests"));
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        try
        {
            await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'retention','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Retention');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','zebra evidence');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var store = new SkillStore(cs, new FixedSkillClock(now));
            await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            StoredSkill skill;
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                skill = Assert.IsType<StoredSkill>(await store.PublishAsync(connection, tx, owner.Id, agent,
                    SkillContractTests.Example, [new("message", message, SkillContract.HashContent("zebra evidence"))], false, ct));
                await tx.CommitAsync(ct);
            }
            await using (var age = new NpgsqlCommand("UPDATE skills SET activated_at=@boundary WHERE id=@id", connection))
            {
                age.Parameters.AddWithValue("boundary", now.UtcDateTime.AddDays(-120)); age.Parameters.AddWithValue("id", skill.Id);
                await age.ExecuteNonQueryAsync(ct);
            }
            await store.RetireInactiveAsync(ct);
            await using (var exists = new NpgsqlCommand("SELECT count(*) FROM skills WHERE id=@id", connection))
            { exists.Parameters.AddWithValue("id", skill.Id); Assert.Equal(1L, await exists.ExecuteScalarAsync(ct)); }
            await using (var age = new NpgsqlCommand("UPDATE skills SET activated_at=activated_at-interval '1 microsecond' WHERE id=@id", connection))
            { age.Parameters.AddWithValue("id", skill.Id); await age.ExecuteNonQueryAsync(ct); }
            await store.RetireInactiveAsync(ct);
            await using (var tombstone = new NpgsqlCommand("SELECT reason FROM skill_revision_tombstones WHERE skill_id=@id", connection))
            { tombstone.Parameters.AddWithValue("id", skill.Id); Assert.Equal("inactivity", await tombstone.ExecuteScalarAsync(ct)); }
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                skills = new[] {
                new { id=skill.Id, revision=1, body="obsolete" }, new { id=skill.Id, revision=2, body="current" } }
            });
            var expired = System.Text.Json.JsonSerializer.Serialize(new[] { new { id = skill.Id, revision = 1 } });
            await using var redact = new NpgsqlCommand("SELECT expire_skill_lookup_revisions(@payload,@expired::jsonb)", connection);
            redact.Parameters.AddWithValue("payload", payload); redact.Parameters.AddWithValue("expired", expired);
            using var result = System.Text.Json.JsonDocument.Parse((string)(await redact.ExecuteScalarAsync(ct))!);
            var entries = result.RootElement.GetProperty("skills");
            Assert.False(entries[0].TryGetProperty("body", out _));
            Assert.Equal("expired", entries[0].GetProperty("delivery").GetString());
            Assert.Equal("current", entries[1].GetProperty("body").GetString());
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public Task RetentionProtectsCurrentNeedPurgesObsoleteBodiesAndRejectsOldUseReplay() => RetentionLifecycleAsync(false);

    [PostgreSqlFact]
    public Task CorrectedOldOnlySourceStillWithdrawsNativeContextAfterRevisionPayloadExpiry() => RetentionLifecycleAsync(true);

    private static async Task RetentionLifecycleAsync(bool correctExpiredSource)
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skill-retention-flow-{Guid.NewGuid():N}", "Retention flow"));
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        var newerSource = Guid.NewGuid();
        var run = Guid.NewGuid(); var oldRun = Guid.NewGuid(); var tool = Guid.NewGuid();
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        try
        {
            await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(ct);
            async Task Execute(string sql, params (string Name, object Value)[] values)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
                await command.ExecuteNonQueryAsync(ct);
            }
            await Execute("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'retention','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Retention');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','zebra evidence'),(@newer,@owner,@conversation,'user','zebra revision evidence');
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,completed_at)
                    VALUES(@old,@owner,@conversation,'succeeded',clock_timestamp()-interval '122 days',clock_timestamp()-interval '121 days');
                UPDATE execution_scopes SET provider_continuation_id='retention-native' WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run);
                """, ("agent", agent), ("owner", owner.Id), ("conversation", conversation), ("message", message), ("newer", newerSource), ("run", run), ("old", oldRun));
            var store = new SkillStore(cs, new FixedSkillClock(now)); await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            var proof = new SkillSourceProof("message", message, SkillContract.HashContent("zebra evidence"));
            StoredSkill first; StoredSkill current;
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                first = Assert.IsType<StoredSkill>(await store.PublishAsync(connection, tx, owner.Id, agent, SkillContractTests.Example, [proof], false, ct));
                await tx.CommitAsync(ct);
            }
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                current = Assert.IsType<StoredSkill>(await store.PublishAsync(connection, tx, owner.Id, agent,
                    SkillContractTests.Example with { Summary = "An improved zebra extraction procedure." }, [new("message", newerSource, SkillContract.HashContent("zebra revision evidence"))], false, ct, first.Id, first.Revision));
                await tx.CommitAsync(ct);
            }
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                skills = new[] {
                new { id=first.Id,revision=first.Revision,body=first.Body }, new { id=current.Id,revision=current.Revision,body=current.Body } }
            });
            await Execute("""
                UPDATE skill_revisions SET superseded_at=@cutoff WHERE skill_id=@id AND revision=1;
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                    provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,started_at,completed_at,provider_result_content)
                    VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'retention-lookup',gen_random_uuid(),'skill_lookup','{}','skill_lookup','succeeded',0,clock_timestamp(),clock_timestamp(),@payload);
                INSERT INTO skill_use_receipts(skill_id,receipt,run_id,created_at) VALUES(@id,'old-use',@old,@cutoff);
                """, ("cutoff", now.UtcDateTime.AddDays(-121)), ("id", first.Id), ("tool", tool), ("owner", owner.Id), ("agent", agent),
                ("conversation", conversation), ("run", run), ("payload", payload), ("old", oldRun));
            if (correctExpiredSource)
                await Execute("""
                    INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
                    SELECT execution_scope_id,'old-native',@id,1,@message,id,'accepted' FROM runs WHERE id=@run;
                    """, ("id", first.Id), ("message", message), ("run", run));
            await store.RetireInactiveAsync(ct);
            Assert.Null(await store.GetRevisionAsync(owner.Id, agent, first.Id, first.Revision, ct));
            Assert.Equal(current.Body, (await store.GetRevisionAsync(owner.Id, agent, current.Id, current.Revision, ct))!.Body);
            await using (var verify = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM skill_revision_tombstones WHERE skill_id=@id AND revision=1),
                    (SELECT count(*) FROM skill_use_receipts WHERE skill_id=@id AND receipt='old-use'),provider_result_content
                FROM tool_executions WHERE id=@tool;
                """, connection))
            {
                verify.Parameters.AddWithValue("id", first.Id); verify.Parameters.AddWithValue("tool", tool);
                await using var reader = await verify.ExecuteReaderAsync(ct); Assert.True(await reader.ReadAsync(ct));
                Assert.Equal(1L, reader.GetInt64(0)); Assert.Equal(0L, reader.GetInt64(1));
                using var result = System.Text.Json.JsonDocument.Parse(reader.GetString(2)); var items = result.RootElement.GetProperty("skills");
                Assert.False(items[0].TryGetProperty("body", out _)); Assert.Equal(current.Body, items[1].GetProperty("body").GetString());
            }
            if (correctExpiredSource)
            {
                await Execute("DELETE FROM tool_executions WHERE id=@tool", ("tool", tool));
                await Execute("UPDATE messages SET content='Correction: old method is unsafe.' WHERE id=@message", ("message", message));
                await using var verifyWithdrawal = new NpgsqlCommand("""
                    SELECT r.status,s.provider_continuation_id,skill.retirement_reason,
                        (SELECT count(*) FROM skill_revision_sources WHERE skill_id=@id AND revision=1),
                        (SELECT count(*) FROM skill_context_deliveries WHERE skill_id=@id AND revision=1)
                    FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id CROSS JOIN skills skill
                    WHERE r.id=@run AND skill.id=@id;
                    """, connection);
                verifyWithdrawal.Parameters.AddWithValue("run", run); verifyWithdrawal.Parameters.AddWithValue("id", first.Id);
                await using var withdrawalReader = await verifyWithdrawal.ExecuteReaderAsync(ct);
                Assert.True(await withdrawalReader.ReadAsync(ct)); Assert.Equal("cancelled", withdrawalReader.GetString(0));
                Assert.True(withdrawalReader.IsDBNull(1)); Assert.Equal("source_corrected", withdrawalReader.GetString(2));
                Assert.Equal(1L, withdrawalReader.GetInt64(3)); Assert.Equal(1L, withdrawalReader.GetInt64(4));
                return;
            }
            Assert.False(await store.RecordUseAsync(owner.Id, agent, current.Id, "old-use", ct, oldRun));
            await Execute("""
                UPDATE skills SET activated_at=@cutoff,last_used_at=NULL WHERE id=@id;
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status,needed_run_id)
                    SELECT execution_scope_id,'retention',@id,2,@message,id,'submitted',id FROM runs WHERE id=@run;
                """, ("cutoff", now.UtcDateTime.AddDays(-121)), ("id", first.Id), ("message", message), ("run", run));
            await store.RetireInactiveAsync(ct);
            Assert.NotNull(await store.GetRevisionAsync(owner.Id, agent, current.Id, current.Revision, ct));
            await Execute("UPDATE skill_context_deliveries SET needed_run_id=NULL WHERE skill_id=@id", ("id", first.Id));
            await store.RetireInactiveAsync(ct);
            Assert.Null(await store.GetRevisionAsync(owner.Id, agent, current.Id, current.Revision, ct));
            await using var final = new NpgsqlCommand("SELECT r.status,s.provider_continuation_id FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id WHERE r.id=@run", connection);
            final.Parameters.AddWithValue("run", run);
            await using var finalReader = await final.ExecuteReaderAsync(ct); Assert.True(await finalReader.ReadAsync(ct));
            Assert.Equal("running", finalReader.GetString(0)); Assert.Equal("retention-native", finalReader.GetString(1));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // A privacy withdrawal cancels the active runs of every scope the skill reached in the order every multi-run cancellation
    // locks runs (created_at, id: route settlement, account cancellation; review/whole-audit-20261106/D13-ch28.md residual
    // R1), so two of them over common runs wait instead of deadlocking. The runs' ids are in the reverse of their creation
    // order, so an id-order withdrawal holds the newest run while it waits for the middle one.
    [PostgreSqlFact]
    public async Task PrivacyWithdrawalCancelsRunsInTheirCreationOrder()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"skill-privacy-order-{Guid.NewGuid():N}", "Privacy order"));
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var message = Guid.NewGuid();
        const string evidence = "zebra privacy evidence";
        // Ids descend as creation time ascends.
        Guid[] runs = [.. new[] { 3, 2, 1 }.Select(order => Guid.Parse($"{order}0000000-0000-4000-8000-{Guid.NewGuid():N}"[..36]))];
        try
        {
            await using var connection = new NpgsqlConnection(cs); await connection.OpenAsync(ct);
            async Task Execute(string sql, params (string Name, object Value)[] values)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
                await command.ExecuteNonQueryAsync(ct);
            }
            var source = Guid.NewGuid();
            await Execute("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'privacy','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@source,@owner,@agent,'Source');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@source,'user',@content);
                """, ("agent", agent), ("owner", owner.Id), ("source", source), ("message", message), ("content", evidence));
            var store = new SkillStore(cs); await store.SetModeAsync(owner.Id, SkillMode.Active, ct);
            StoredSkill skill;
            await using (var tx = await connection.BeginTransactionAsync(ct))
            {
                skill = Assert.IsType<StoredSkill>(await store.PublishAsync(connection, tx, owner.Id, agent, SkillContractTests.Example,
                    [new SkillSourceProof("message", message, SkillContract.HashContent(evidence))], false, ct));
                await tx.CommitAsync(ct);
            }
            // Each run in its own conversation (one active run each), its scope given the skill.
            for (var index = 0; index < runs.Length; index++)
                await Execute("""
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Delivered');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,created_at)
                        VALUES(@run,@owner,@conversation,'running',clock_timestamp(),clock_timestamp()-make_interval(mins=>3-@index));
                    INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
                        SELECT execution_scope_id,'privacy',@skill,@revision,@message,id,'accepted' FROM runs WHERE id=@run;
                    """, ("conversation", Guid.NewGuid()), ("owner", owner.Id), ("agent", agent), ("run", runs[index]), ("index", index),
                    ("skill", skill.Id), ("revision", skill.Revision), ("message", message));

            await LockOrderAssertions.WaitsInLockOrderAsync(cs, "runs", runs, "cancelled", async () =>
            {
                await using var withdrawal = new NpgsqlConnection(cs);
                await withdrawal.OpenAsync(ct);
                await using var command = new NpgsqlCommand(
                    "UPDATE skills SET active_revision=NULL,status='retired',retirement_reason='privacy' WHERE id=@id", withdrawal);
                command.Parameters.AddWithValue("id", skill.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            });
            // Every run it stopped says why.
            await using var reasons = new NpgsqlCommand("SELECT DISTINCT error FROM runs WHERE id=ANY(@runs)", connection);
            reasons.Parameters.AddWithValue("runs", runs);
            Assert.Equal("Stopped because the learned skill \"Validate a zebra archive\" this run was using was withdrawn. Send a message to continue without it.",
                await reasons.ExecuteScalarAsync(ct));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class FixedSkillClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }

}
