using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task HistoricalMiningFreezesSourcesResumesStagesAndRejectsCorrections()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-learning-{Guid.NewGuid():N}", "Skill learning tests");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill learner','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Learning history');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Original independently verified archive method');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs);
            var store = new SkillLearningStore(config, catalog);
            var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct));
            Assert.Equal(0, await store.RequestHistoryAsync(owner.Id, agent, ct));
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Equal(1, await store.RequestHistoryAsync(owner.Id, agent, ct));
            var job = await store.NextAsync(ct);
            Assert.NotNull(job);
            Assert.Equal(owner.Id, job.Owner);
            Assert.Equal(agent, job.Agent);
            Assert.Equal(message, Assert.Single(job.State.Sources).Id);
            Assert.Single((await store.LoadEvidenceAsync(job, ct))!);
            await catalog.SetModeAsync(owner.Id, SkillMode.Disabled, ct);
            Assert.Null(await store.BeginCallAsync(job, provider.Id, ct));
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            var call = await store.BeginCallAsync(job, provider.Id, ct);
            Assert.NotNull(call);
            await store.RecordCallAsync(job.Owner, call.Value, new(20, 10, 30), true, ct);
            var state = job.State with { Routines = [new("Inspect archive", "Unsafe paths", [message.ToString("D")], "")] };
            await store.SaveAsync(job, "distill", state, ct);
            var resumed = await new SkillLearningStore(config, catalog).NextAsync(ct);
            Assert.NotNull(resumed);
            Assert.Equal(job.Id, resumed.Id);
            Assert.Equal("distill", resumed.Stage);
            Assert.Equal(0, resumed.Attempts);
            await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Correction: this method was not verified.' WHERE id=@id", connection))
            {
                correction.Parameters.AddWithValue("id", message);
                await correction.ExecuteNonQueryAsync(ct);
            }
            Assert.Null(await store.LoadEvidenceAsync(resumed, ct));
            Assert.Null(await store.BeginCallAsync(resumed, provider.Id, ct));
            await store.SaveAsync(resumed, "review", state with { Candidate = SkillContractTests.Example }, ct);
            var status = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal(0, status.Pending);
            Assert.Equal(0, status.Failed);
            Assert.Equal(1, status.Stale);
            Assert.Null(status.LastFailure);
            Assert.Equal(1, status.Calls);
            Assert.Equal(20, status.PromptTokens);
            Assert.Equal(10, status.CompletionTokens);
            Assert.Equal(0, status.UnknownUsageCalls);
            Assert.Equal(0, await store.RetryAsync(owner.Id, agent, ct));
            // A newer invalidation must not displace an older actual failure or make stale work retryable.
            await using (var mixed = new NpgsqlCommand("""
                INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state,failure_category,updated_at)
                SELECT gen_random_uuid(),scope_id,evidence_epoch,mode,'failed',state,'controlled_failure',updated_at-interval '1 minute'
                FROM skill_learning_jobs WHERE id=@id;
                """, connection))
            {
                mixed.Parameters.AddWithValue("id", job.Id);
                await mixed.ExecuteNonQueryAsync(ct);
            }
            var mixedStatus = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal(1, mixedStatus.Failed);
            Assert.Equal(1, mixedStatus.Stale);
            Assert.Equal("controlled_failure", mixedStatus.LastFailure);
            Assert.Equal(0, (await store.GetStatusAsync(Guid.NewGuid(), agent, ct)).Calls);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // A window in progress when the owner changes the skill mode restarts from discovery under the new mode (its
    // cursor is already past it, so ending it as stale would lose it for good); Disabled keeps it waiting under its
    // old stamp. A context reset (an advanced evidence epoch) is real staleness and stays terminal.
    [PostgreSqlFact]
    public async Task AModeChangeRestartsTheWindowInProgressAndAnAdvancedEpochEndsIt()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-mode-change-{Guid.NewGuid():N}", "Skill mode change tests");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill learner','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Mode change');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Original independently verified archive method');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs);
            var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Equal(1, await store.RequestHistoryAsync(owner.Id, agent, ct));
            var job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal(("discovery", "shadow"), (job.Stage, job.Mode));
            var routines = job.State with { Routines = [new("Inspect archive", "Unsafe paths", [message.ToString("D")], "")] };
            await store.SaveAsync(job, "distill", routines, ct);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal("distill", job.Stage);

            // Disabled while the window is in progress: its next save restarts it, still stamped Shadow, and
            // nothing selects it until learning is on again.
            await catalog.SetModeAsync(owner.Id, SkillMode.Disabled, ct);
            await store.SaveAsync(job, "review", routines with { Candidate = SkillContractTests.Example }, ct);
            Assert.Null(await store.NextAsync(ct));
            Assert.Equal((1L, 0L), await CountsAsync());

            // Back on as Active: the worker's evidence read refuses the Shadow stamp, and the save that used to end
            // the job restarts it under Active with its frozen sources and nothing of the earlier stages.
            await catalog.SetModeAsync(owner.Id, SkillMode.Active, ct);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal(("discovery", "shadow"), (job.Stage, job.Mode));
            Assert.Empty(job.State.Routines);
            Assert.Null(await store.LoadEvidenceAsync(job, ct));
            await store.SaveAsync(job, "stale", job.State, ct);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal(("discovery", "active", 0), (job.Stage, job.Mode, job.Attempts));
            Assert.Equal(message, Assert.Single(job.State.Sources).Id);
            Assert.Single((await store.LoadEvidenceAsync(job, ct))!);
            Assert.Equal((1L, 0L), await CountsAsync());

            // A candidate ready to publish under Active when the owner returns to Shadow is not published at all.
            await store.SaveAsync(job, "distill", routines, ct);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            await store.SaveAsync(job, "publish", routines with { Candidate = SkillContractTests.Example, CandidateEvidence = [message.ToString("D")] }, ct);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal("publish", job.Stage);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.PublishAsync(job, ct);
            Assert.Empty(await catalog.SearchForLearningAsync(owner.Id, agent, "zebra archive", ct));
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal(("discovery", "shadow"), (job.Stage, job.Mode));
            Assert.Null(job.State.Candidate);

            await using (var reset = new NpgsqlCommand("UPDATE execution_scopes SET evidence_epoch=evidence_epoch+1 WHERE conversation_id=@conversation", connection))
            {
                reset.Parameters.AddWithValue("conversation", conversation);
                Assert.Equal(1, await reset.ExecuteNonQueryAsync(ct));
            }
            Assert.Null(await store.LoadEvidenceAsync(job, ct));
            await store.SaveAsync(job, "stale", job.State, ct);
            Assert.Equal((0L, 1L), await CountsAsync());

            async Task<(long Pending, long Stale)> CountsAsync()
            {
                var status = await store.GetStatusAsync(owner.Id, agent, ct);
                return (status.Pending, status.Stale);
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    // A scheduled job's result notice opens a turn with a message of its own (no wake row): Harness's words, not a request of
    // the user's. A skill_save request made while a window is in progress keeps what it carries for the next one.
    [PostgreSqlFact]
    public async Task ACronResultNoticeIsNotAUserRequestAndARequestKeepsWhatItCarriesWhileAWindowIsSaved()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-origin-{Guid.NewGuid():N}", "Skill origin tests");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var first = Guid.NewGuid(); var notice = Guid.NewGuid(); var run = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            async Task<string?> RunAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, connection);
                command.Parameters.AddWithValue("agent", agent); command.Parameters.AddWithValue("owner", owner.Id); command.Parameters.AddWithValue("run", run);
                command.Parameters.AddWithValue("conversation", conversation); command.Parameters.AddWithValue("first", first); command.Parameters.AddWithValue("notice", notice);
                return await command.ExecuteScalarAsync(ct) as string;
            }
            await RunAsync("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill learner','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Notice');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@first,@owner,@conversation,'user','List the archive members first.');
                """);
            var catalog = new SkillStore(cs);
            var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Equal(1, await store.RequestHistoryAsync(owner.Id, agent, ct));
            var job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal("user_request", Assert.Single((await store.LoadEvidenceAsync(job, ct))!).Origin);
            await store.SaveAsync(job, "done", job.State, ct);

            await RunAsync("""
                INSERT INTO runs(id,owner_user_id,conversation_id,status,request_id,started_at,completed_at)
                    VALUES(@run,@owner,@conversation,'succeeded','wake:cron-result:' || @run,clock_timestamp(),clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,role,content,run_sequence)
                    VALUES(@notice,@owner,@conversation,@run,'user','The scheduled archive check finished.',0);
                UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation);
                """);
            job = Assert.IsType<SkillLearningJob>(await store.NextAsync(ct));
            Assert.Equal("internal_continuation", (await store.LoadEvidenceAsync(job, ct))!.Single(item => item.Ref == notice.ToString("D")).Origin);

            Assert.True(await SkillLearningStore.RequestSkillAsync(cs, owner.Id, run, "Archive member check.", ct));
            await store.SaveAsync(job, "done", job.State, ct);
            Assert.Equal(first.ToString("D"), await RunAsync("""
                SELECT string_agg(item->>'Id',',') FROM skill_learning_scopes c JOIN execution_scopes s ON s.id=c.scope_id,jsonb_array_elements(c.open_sources) item
                WHERE s.conversation_id=@conversation
                """));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task NoCandidateCoverageSurvivesRestartAndHistoricalOptInDoesNotReplayUnchangedWork()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-no-candidate-{Guid.NewGuid():N}", "Skill no candidate tests");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill learner','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'History');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','Routine chatter without a useful procedure');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            Assert.Null(await store.NextAsync(ct)); // Existing sources predate opt-in.
            Assert.Equal(1, await store.RequestHistoryAsync(owner.Id, agent, ct));
            await using (var ready = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection))
            { ready.Parameters.AddWithValue("conversation", conversation); await ready.ExecuteNonQueryAsync(ct); }
            var job = await store.NextAsync(ct);
            Assert.NotNull(job);
            await store.FailAsync(job, "provider_unavailable", false, ct);
            Assert.Equal(0, await store.RetryAsync(Guid.NewGuid(), agent, ct));
            Assert.Equal(1, await store.RetryAsync(owner.Id, agent, ct));
            var retried = await store.NextAsync(ct);
            Assert.NotNull(retried);
            Assert.Equal(job.Id, retried.Id);
            Assert.Equal(0, retried.Attempts);
            await store.SaveAsync(retried, "done", retried.State, ct);
            Assert.Equal(0, await store.RequestHistoryAsync(owner.Id, agent, ct));
            Assert.Null(await new SkillLearningStore(config, catalog).NextAsync(ct));
            Assert.Equal(1, (await store.GetStatusAsync(owner.Id, agent, ct)).Completed);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
    [PostgreSqlFact]
    public async Task LargeTranscriptIsPartitionedByEncodedBytesWithoutDroppingSources()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-partition-{Guid.NewGuid():N}", "Skill partition test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid(); var conversation = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Partition test','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Large transcript');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                    SELECT gen_random_uuid(),@owner,@conversation,'assistant',i::text||repeat('x',7000) FROM generate_series(1,32) i;
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs); var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var seen = new HashSet<Guid>();
            var packets = 0;
            while (seen.Count < 32)
            {
                var job = await store.NextAsync(ct);
                Assert.NotNull(job);
                Assert.InRange(job.State.Sources.Length, 1, 31);
                foreach (var source in job.State.Sources.Where(source => !source.RelatedContext)) Assert.True(seen.Add(source.Id));
                Assert.All(job.State.Sources.Where(source => source.RelatedContext), source => Assert.Contains(source.Id, seen));
                var evidence = await store.LoadEvidenceAsync(job, ct);
                Assert.NotNull(evidence);
                Assert.True(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(evidence).Length <= SkillLearningContract.MaxInputBytes);
                await store.SaveAsync(job, "done", job.State, ct);
                packets++;
                await using var ready = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=@scope", connection);
                ready.Parameters.AddWithValue("scope", job.Scope); await ready.ExecuteNonQueryAsync(ct);
            }
            Assert.InRange(packets, 2, 4);
            Assert.Equal(32, seen.Count);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task LiveSchedulerHoldsExhaustedAttemptsWithoutRestartOrBusyLoop()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"skill-exhaustion-{Guid.NewGuid():N}", "Skill exhaustion test");
        var owner = await TestDatabase.InitializeAsync(config);
        var ct = TestContext.Current.CancellationToken;
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        try
        {
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync(ct);
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Exhaustion test','');
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Retry exhaustion');
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'user','Verify the archive extraction');
                """, connection))
            {
                seed.Parameters.AddWithValue("agent", agent);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation);
                await seed.ExecuteNonQueryAsync(ct);
            }
            var catalog = new SkillStore(cs);
            var store = new SkillLearningStore(config, catalog);
            await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
            await store.RequestHistoryAsync(owner.Id, agent, ct);
            var job = await store.NextAsync(ct);
            Assert.NotNull(job);
            await store.SaveAsync(job, "review", job.State with { Candidate = SkillContractTests.Example }, ct);
            job = await store.NextAsync(ct);
            Assert.NotNull(job);
            for (var attempt = 0; attempt < SkillLearningContract.MaxAttempts; attempt++)
            {
                var provider = Assert.IsType<ProviderConfig>(await new ProviderRegistryStore(config).GetDefaultChatAsync(owner.Id, ct));
                var call = await store.BeginCallAsync(job, provider.Id, ct);
                Assert.NotNull(call);
                if (attempt < SkillLearningContract.MaxAttempts - 1)
                    await store.RecordCallAsync(job.Owner, call.Value, new(100, 30, 130), true, ct);
                // The final started receipt represents a lost accounting/save acknowledgement.
            }
            Assert.Null(await store.NextAsync(ct));
            Assert.Null(await store.NextAsync(ct));
            var status = await store.GetStatusAsync(owner.Id, agent, ct);
            Assert.Equal(0, status.Pending);
            Assert.Equal(1, status.Failed);
            Assert.Equal("attempts_exhausted", status.LastFailure);
            Assert.Equal(3, status.Calls);
            Assert.Equal(1, status.UnknownUsageCalls);
            await using var verify = new NpgsqlCommand("""
                SELECT state->'Candidate',jsonb_array_length(state->'Sources'),
                  (SELECT count(*) FROM skill_learning_calls WHERE job_id=@job AND status='unknown')
                FROM skill_learning_jobs WHERE id=@job;
                """, connection);
            verify.Parameters.AddWithValue("job", job.Id);
            await using var reader = await verify.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("null", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt64(2));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

}
