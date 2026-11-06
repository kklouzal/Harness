using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class SkillLearningAuditPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task OversizedCombinedStateIsHeldWithoutChangingJobOrOpenProgress()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job);
        var oversized = job.State with
        {
            Routines = [new("Inspect", new string('x', 70000), [fixture.Message.ToString("D")], "")],
            Unresolved = [new("Preserve setup", [fixture.Message.ToString("D")], "Await verification")]
        };
        var held = await Assert.ThrowsAsync<SkillLearningCapacityException>(() => fixture.Store.SaveAsync(job, "distill", oversized, ct));
        Assert.Equal("durable_state_bytes", held.Reason);
        var unchanged = await fixture.Store.NextAsync(ct);
        Assert.NotNull(unchanged);
        Assert.Equal(job.Id, unchanged.Id);
        Assert.Equal("discovery", unchanged.Stage);
        Assert.Empty(unchanged.State.Routines);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using var read = new NpgsqlCommand("SELECT unresolved::text FROM skill_learning_scopes WHERE scope_id=@scope", connection);
        read.Parameters.AddWithValue("scope", job.Scope);
        Assert.Equal("[]", await read.ExecuteScalarAsync(ct));
    }

    [PostgreSqlFact]
    public async Task SourceDeletionClearsOpenDescriptorsAfterLearningAuditExpires()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job);
        await fixture.Store.SaveAsync(job, "done", job.State with
        { Unresolved = [new("Pending method", [fixture.Message.ToString("D")], "Private source-specific missing value")] }, ct);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using var remove = new NpgsqlCommand("""
            DELETE FROM skill_learning_jobs WHERE id=@job;
            DELETE FROM messages WHERE id=@message;
            """, connection);
        remove.Parameters.AddWithValue("job", job.Id);
        remove.Parameters.AddWithValue("message", fixture.Message);
        await remove.ExecuteNonQueryAsync(ct);
        await using var read = new NpgsqlCommand("SELECT unresolved::text,open_sources::text FROM skill_learning_scopes WHERE scope_id=@scope", connection);
        read.Parameters.AddWithValue("scope", job.Scope);
        await using var reader = await read.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal("[]", reader.GetString(0));
        Assert.Equal("[]", reader.GetString(1));
    }

    [PostgreSqlFact]
    public async Task FreezeCannotResurrectOpenDescriptorsClearedWhileWaitingForSourceFence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job);
        await fixture.Store.SaveAsync(job, "done", job.State with
        { Unresolved = [new("Old private method", [fixture.Message.ToString("D")], "Old private missing value")] }, ct);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        // New evidence makes the scope due (a scope with none after its cursor is not checked at all).
        await using (var ready = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(gen_random_uuid(),@owner,@conversation,'assistant','Later verified result');
            UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=@scope;
            """, connection))
        {
            ready.Parameters.AddWithValue("scope", job.Scope);
            ready.Parameters.AddWithValue("owner", fixture.Owner); ready.Parameters.AddWithValue("conversation", fixture.Conversation);
            await ready.ExecuteNonQueryAsync(ct);
        }
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var fence = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@conversation FOR UPDATE", connection, transaction))
        {
            fence.Parameters.AddWithValue("conversation", fixture.Conversation);
            await fence.ExecuteScalarAsync(ct);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var freezing = fixture.Store.NextAsync(deadline.Token);
        await using var watcher = new NpgsqlConnection(fixture.ConnectionString);
        try
        {
            await watcher.OpenAsync(deadline.Token);
            // Observe the actual lock wait, rather than assuming scheduling from a delay.
            while (true)
            {
                await using var waiting = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name=@name AND wait_event_type='Lock')", watcher);
                waiting.Parameters.AddWithValue("name", fixture.ApplicationName);
                if (await waiting.ExecuteScalarAsync(deadline.Token) is true) break;
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
            }
            await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Corrected source with no prior private method' WHERE id=@message", connection, transaction))
            {
                correction.Parameters.AddWithValue("message", fixture.Message);
                await correction.ExecuteNonQueryAsync(deadline.Token);
            }
            await transaction.CommitAsync(deadline.Token);
            var frozen = await freezing;
            Assert.NotNull(frozen);
            Assert.Empty(frozen.State.Unresolved);
        }
        finally
        {
            await deadline.CancelAsync();
            try { await freezing; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }

    [PostgreSqlFact]
    public async Task FirstHistoryRequestAfterLiveProgressDoesNotReplayExaminedLiveSources()
    {
        await using var fixture = await Fixture.CreateAsync(requestHistory: false);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await fixture.Store.NextAsync(ct)); // Enroll at opt-in; old source is not automatic work.
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var liveMessage = Guid.NewGuid();
        await using (var append = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@id,@owner,@conversation,'user','New live evidence after opt-in');
            UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation);
            """, connection))
        {
            append.Parameters.AddWithValue("id", liveMessage); append.Parameters.AddWithValue("owner", fixture.Owner); append.Parameters.AddWithValue("conversation", fixture.Conversation);
            await append.ExecuteNonQueryAsync(ct);
        }
        var live = await fixture.Store.NextAsync(ct);
        Assert.NotNull(live);
        Assert.Equal(liveMessage, Assert.Single(live.State.Sources).Id);
        await fixture.Store.SaveAsync(live, "done", live.State, ct);
        Assert.Equal(1, await fixture.Store.RequestHistoryAsync(fixture.Owner, fixture.Agent, ct));
        async Task ReadyAsync()
        {
            await using var ready = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=@scope", connection);
            ready.Parameters.AddWithValue("scope", live.Scope); await ready.ExecuteNonQueryAsync(ct);
        }
        await ReadyAsync();
        var history = await fixture.Store.NextAsync(ct);
        Assert.NotNull(history);
        Assert.Equal(fixture.Message, Assert.Single(history.State.Sources).Id);
        await fixture.Store.SaveAsync(history, "done", history.State, ct);
        await ReadyAsync();
        Assert.Null(await fixture.Store.NextAsync(ct)); // Finish historical cursor without rediscovering live evidence.
        Assert.Equal(0, await fixture.Store.RequestHistoryAsync(fixture.Owner, fixture.Agent, ct));
        await ReadyAsync();
        Assert.Null(await fixture.Store.NextAsync(ct));
    }

    [PostgreSqlFact]
    public async Task CanonicalExecStatusTailIsAvailableAsOriginalLearningEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var run = Guid.NewGuid(); var tool = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
                provider_result_content,started_at,completed_at)
            VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'job-status',gen_random_uuid(),'exec_status','{}','exec_status','succeeded',0,
                '{"status":"succeeded","stdout":"independent archive validation passed"}',clock_timestamp(),clock_timestamp());
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
            """, connection))
        {
            seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("tool", tool);
            seed.Parameters.AddWithValue("owner", fixture.Owner); seed.Parameters.AddWithValue("agent", fixture.Agent);
            seed.Parameters.AddWithValue("conversation", fixture.Conversation); await seed.ExecuteNonQueryAsync(ct);
        }
        var retired = Guid.NewGuid();
        await using (var rawExpiry = new NpgsqlCommand("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
              provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
              provider_result_content,requested_at,started_at,completed_at,raw_payload_retired_at,
              provider_pair_summary,provider_pair_summarized_at,provider_pair_compacted_at)
            SELECT @retired,owner_user_id,agent_id,conversation_id,run_id,2,2,'retired-status',gen_random_uuid(),
              provider_tool_name,NULL,command,status,exit_code,NULL,
              clock_timestamp()-interval '122 days',clock_timestamp()-interval '122 days',clock_timestamp()-interval '122 days',clock_timestamp(),
              'Archived job outcome.',transaction_timestamp()-interval '121 days',transaction_timestamp()-interval '121 days'
            FROM tool_executions WHERE id=@original;
            """, connection))
        { rawExpiry.Parameters.AddWithValue("retired", retired); rawExpiry.Parameters.AddWithValue("original", tool); await rawExpiry.ExecuteNonQueryAsync(ct); }
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job);
        Assert.DoesNotContain(job.State.Sources, source => source.Id == retired);
        var evidence = await fixture.Store.LoadEvidenceAsync(job, ct);
        Assert.NotNull(evidence);
        Assert.Contains("independent archive validation passed", Assert.Single(evidence, item => item.Ref == tool.ToString("D")).Content);
    }

    [PostgreSqlFact]
    public async Task EmptyScopeScanBudgetReportsProgressRatherThanGlobalIdleness()
    {
        await using var fixture = await Fixture.CreateAsync(requestHistory: false);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var readyConversation = Guid.NewGuid(); var readyMessage = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title)
              SELECT gen_random_uuid(),@owner,@agent,'Busy scope' FROM generate_series(1,40);
            -- Evidence that cannot be frozen yet (the conversation's run is still working): each check
            -- records only its time, and uses the scan budget.
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
              SELECT gen_random_uuid(),@owner,id,'user','Work in progress' FROM conversations WHERE owner_user_id=@owner AND title='Busy scope';
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
              SELECT gen_random_uuid(),@owner,id,'running',clock_timestamp() FROM conversations WHERE owner_user_id=@owner AND title='Busy scope';
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@ready,@owner,@agent,'Ready scope');
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@ready,'user','A useful new source');
            INSERT INTO skill_learning_scopes(scope_id,after_at,history_before)
              SELECT s.id,settings.learning_started_at,settings.learning_started_at FROM execution_scopes s
              JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id WHERE s.owner_user_id=@owner
              ON CONFLICT DO NOTHING;
            UPDATE skill_learning_scopes SET last_checked_at='1970-01-01' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@ready);
            """, connection))
        {
            seed.Parameters.AddWithValue("owner", fixture.Owner); seed.Parameters.AddWithValue("agent", fixture.Agent);
            seed.Parameters.AddWithValue("ready", readyConversation); seed.Parameters.AddWithValue("message", readyMessage);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var first = await fixture.Store.SelectAsync(ct);
        Assert.Null(first.Job);
        Assert.True(first.MadeProgress);
        var second = await fixture.Store.SelectAsync(ct);
        Assert.NotNull(second.Job);
        Assert.Equal(readyMessage, Assert.Single(second.Job.State.Sources).Id);
    }

    [PostgreSqlFact]
    public async Task InterruptedCorrectedPacketRediscoversSurvivingSourcesWithoutReusingCandidate()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var secondSource = Guid.NewGuid();
        await using (var append = new NpgsqlCommand("INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@id,@owner,@conversation,'user','Second original source')", connection))
        { append.Parameters.AddWithValue("id", secondSource); append.Parameters.AddWithValue("owner", fixture.Owner); append.Parameters.AddWithValue("conversation", fixture.Conversation); await append.ExecuteNonQueryAsync(ct); }
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job); Assert.Equal(2, job.State.Sources.Length);
        await fixture.Store.SaveAsync(job, "review", job.State with { Candidate = SkillContractTests.Example }, ct);
        await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Corrected second source' WHERE id=@id", connection))
        { correction.Parameters.AddWithValue("id", secondSource); await correction.ExecuteNonQueryAsync(ct); }
        var reconciled = await fixture.Store.NextAsync(ct);
        Assert.NotNull(reconciled); Assert.Equal(job.Id, reconciled.Id);
        Assert.Equal("discovery", reconciled.Stage); Assert.Null(reconciled.State.Candidate);
        Assert.Equal(job.Mode, reconciled.Mode); Assert.Equal(2, reconciled.State.Sources.Length);
        Assert.Contains(reconciled.State.Sources, source => source.Id == fixture.Message);
        Assert.Equal(SkillContract.HashContent("Corrected second source"), Assert.Single(reconciled.State.Sources, source => source.Id == secondSource).Hash);
        Assert.Equal(reconciled.Epoch, (await fixture.Store.NextAsync(ct))!.Epoch);
        await using (var deletion = new NpgsqlCommand("DELETE FROM messages WHERE id=@id", connection))
        { deletion.Parameters.AddWithValue("id", secondSource); await deletion.ExecuteNonQueryAsync(ct); }
        var surviving = await fixture.Store.NextAsync(ct);
        Assert.NotNull(surviving); Assert.Equal(job.Id, surviving.Id);
        Assert.Equal(fixture.Message, Assert.Single(surviving.State.Sources).Id);
        await fixture.Store.SaveAsync(surviving, "done", surviving.State, ct);
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using (var verify = new NpgsqlCommand("SELECT count(*) FROM skill_learning_jobs WHERE scope_id=@scope", connection))
        { verify.Parameters.AddWithValue("scope", job.Scope); Assert.Equal(1L, await verify.ExecuteScalarAsync(ct)); }
    }

    [PostgreSqlFact]
    public async Task ReconciliationSettlesAllDeletedSourcesAndDoesNotReviveCompletedPackets()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var job = await fixture.Store.NextAsync(ct);
        Assert.NotNull(job);
        await fixture.Store.SaveAsync(job, "done", job.State, ct);
        await using (var correction = new NpgsqlCommand("UPDATE messages SET content='Corrected after completed discovery' WHERE id=@id", connection))
        { correction.Parameters.AddWithValue("id", fixture.Message); await correction.ExecuteNonQueryAsync(ct); }
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using (var completed = new NpgsqlCommand("SELECT stage FROM skill_learning_jobs WHERE id=@id", connection))
        { completed.Parameters.AddWithValue("id", job.Id); Assert.Equal("done", await completed.ExecuteScalarAsync(ct)); }
        // New forward work is independent of the completed packet.
        await using (var ready = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=@scope", connection))
        { ready.Parameters.AddWithValue("scope", job.Scope); await ready.ExecuteNonQueryAsync(ct); }
        var fresh = await fixture.Store.NextAsync(ct);
        Assert.NotNull(fresh); Assert.NotEqual(job.Id, fresh.Id);
        await using (var deletion = new NpgsqlCommand("DELETE FROM messages WHERE id=@id", connection))
        { deletion.Parameters.AddWithValue("id", fixture.Message); await deletion.ExecuteNonQueryAsync(ct); }
        Assert.Null(await fixture.Store.NextAsync(ct));
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using var terminal = new NpgsqlCommand("SELECT stage,failure_category,jsonb_array_length(state->'Sources') FROM skill_learning_jobs WHERE id=@id", connection);
        terminal.Parameters.AddWithValue("id", fresh.Id);
        await using var reader = await terminal.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal("stale", reader.GetString(0)); Assert.Equal("sources_unavailable", reader.GetString(1)); Assert.Equal(0, reader.GetInt32(2));
    }

    [PostgreSqlFact]
    public async Task ActiveWorkWaitsForThirtyTwoSettledGroupsThenFreezesCompletedEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var run = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
            VALUES(@run,@owner,@conversation,'running',clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
              provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
              provider_result_content,started_at,completed_at)
            SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'settled-'||n,gen_random_uuid(),
              'exec','{}','verified operation','succeeded',0,'verified result',clock_timestamp(),clock_timestamp()
            FROM generate_series(1,31) n;
            """, connection))
        {
            seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("owner", fixture.Owner);
            seed.Parameters.AddWithValue("agent", fixture.Agent); seed.Parameters.AddWithValue("conversation", fixture.Conversation);
            await seed.ExecuteNonQueryAsync(ct);
        }
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using (var more = new NpgsqlCommand("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
              provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
              provider_result_content,started_at,completed_at)
            SELECT gen_random_uuid(),owner_user_id,agent_id,conversation_id,run_id,32,32,'settled-32',gen_random_uuid(),
              provider_tool_name,provider_arguments_json,command,status,exit_code,provider_result_content,clock_timestamp(),clock_timestamp()
            FROM tool_executions WHERE run_id=@run LIMIT 1;
            UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
            """, connection))
        { more.Parameters.AddWithValue("run", run); await more.ExecuteNonQueryAsync(ct); }
        await using (var sibling = new NpgsqlCommand("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
              provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status)
            SELECT gen_random_uuid(),owner_user_id,agent_id,conversation_id,run_id,33,33,'pending-sibling',provider_turn_id,
              provider_tool_name,provider_arguments_json,command,'pending'
            FROM tool_executions WHERE run_id=@run AND run_sequence=32;
            """, connection))
        { sibling.Parameters.AddWithValue("run", run); await sibling.ExecuteNonQueryAsync(ct); }
        Assert.Null(await fixture.Store.NextAsync(ct));
        await using (var settle = new NpgsqlCommand("""
            UPDATE tool_executions SET status='succeeded',exit_code=0,completed_at=clock_timestamp(),provider_result_content='verified sibling'
            WHERE run_id=@run AND run_sequence=33;
            UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run);
            """, connection))
        { settle.Parameters.AddWithValue("run", run); await settle.ExecuteNonQueryAsync(ct); }
        var packet = await fixture.Store.NextAsync(ct);
        Assert.NotNull(packet);
        Assert.Contains(packet.State.Sources, source => source.Kind == "tool");
        Assert.NotNull(await fixture.Store.LoadEvidenceAsync(packet, ct));
        Assert.Equal(packet.Id, (await fixture.Store.NextAsync(ct))!.Id);
    }

    [PostgreSqlFact]
    public async Task DetachedFinalSnapshotIsMinedWithoutAStatusToolAndDeletionInvalidatesIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        var run = Guid.NewGuid(); var launch = Guid.NewGuid(); var detached = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
            VALUES(@run,@owner,@conversation,'running',clock_timestamp());
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
              provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,exit_code,
              provider_result_content,started_at,completed_at)
            VALUES(@launch,@owner,@agent,@conversation,@run,1,1,'launch',gen_random_uuid(),'exec','{}',
              'validate archive','succeeded',0,'background job accepted',clock_timestamp(),clock_timestamp());
            INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,tool_execution_id,
              command,status,started_at,completed_at,exit_code,learning_evidence,learning_evidence_at)
            VALUES(@job,@owner,@agent,@conversation,@run,@launch,'validate archive','succeeded',clock_timestamp(),clock_timestamp(),0,
              jsonb_build_object('job_id',@job,'tool_execution_id',@launch,'command','validate archive','status','succeeded',
                'stdout_tail','independent archive verification passed'),clock_timestamp());
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run;
            """, connection))
        {
            seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("owner", fixture.Owner);
            seed.Parameters.AddWithValue("agent", fixture.Agent); seed.Parameters.AddWithValue("conversation", fixture.Conversation);
            seed.Parameters.AddWithValue("launch", launch); seed.Parameters.AddWithValue("job", detached);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var packet = await fixture.Store.NextAsync(ct);
        Assert.NotNull(packet);
        var proof = Assert.Single(packet.State.Sources, source => source.Kind == "job");
        Assert.Equal(detached, proof.Id);
        var evidence = await fixture.Store.LoadEvidenceAsync(packet, ct);
        var result = Assert.Single(evidence!, item => item.Kind == "job");
        Assert.Contains("independent archive verification passed", result.Content);
        Assert.Contains(launch.ToString("D"), result.Content);
        await using (var remove = new NpgsqlCommand("DELETE FROM exec_jobs WHERE id=@id", connection))
        { remove.Parameters.AddWithValue("id", detached); await remove.ExecuteNonQueryAsync(ct); }
        Assert.Null(await fixture.Store.LoadEvidenceAsync(packet, ct));
    }

    [PostgreSqlFact]
    public async Task LaterWindowCarriesOriginalPrecedingUserSetupWithoutRewindingProgress()
    {
        await using var fixture = await Fixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var first = (await fixture.Store.NextAsync(ct))!;
        await fixture.Store.SaveAsync(first, "done", first.State, ct);
        var outcome = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@id,@owner,@conversation,'assistant','New verified method result');
            UPDATE skill_learning_scopes SET last_checked_at='-infinity' WHERE scope_id=@scope;
            """, connection))
        {
            seed.Parameters.AddWithValue("id", outcome); seed.Parameters.AddWithValue("owner", fixture.Owner); seed.Parameters.AddWithValue("conversation", fixture.Conversation);
            seed.Parameters.AddWithValue("scope", first.Scope); await seed.ExecuteNonQueryAsync(ct);
        }
        var next = (await fixture.Store.NextAsync(ct))!;
        Assert.Equal(outcome, next.State.Sources[0].Id);
        Assert.Contains(next.State.Sources, source => source.Id == fixture.Message);
        Assert.Equal(2, next.State.Sources.Length);
        await fixture.Store.SaveAsync(next, "done", next.State, ct);
        Assert.Null(await fixture.Store.NextAsync(ct));
    }

    [PostgreSqlFact]
    public async Task DeletingOwnerWithAnActiveLearningPacketCascadesWithoutOrphans()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var packet = await fixture.Store.NextAsync(token);
        Assert.NotNull(packet);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        await using (var remove = new NpgsqlCommand("DELETE FROM users WHERE id=@owner", connection))
        {
            remove.Parameters.AddWithValue("owner", fixture.Owner);
            Assert.Equal(1, await remove.ExecuteNonQueryAsync(token));
        }
        await using var remaining = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM execution_scopes WHERE id=@scope)
                 + (SELECT count(*) FROM skill_learning_scopes WHERE scope_id=@scope)
                 + (SELECT count(*) FROM skill_learning_jobs WHERE id=@packet);
            """, connection);
        remaining.Parameters.AddWithValue("scope", packet.Scope);
        remaining.Parameters.AddWithValue("packet", packet.Id);
        Assert.Equal(0L, await remaining.ExecuteScalarAsync(token));
    }

    [PostgreSqlFact]
    public async Task DormantScopesAreNotRecheckedUntilTheyHaveNewEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(token);
        async Task<DateTime> CheckedAtAsync()
        {
            await using var read = new NpgsqlCommand("SELECT last_checked_at FROM skill_learning_scopes WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation)", connection);
            read.Parameters.AddWithValue("conversation", fixture.Conversation);
            return (DateTime)(await read.ExecuteScalarAsync(token))!;
        }
        async Task MakeDueAsync(string? sql = null)
        {
            await using var due = new NpgsqlCommand((sql ?? "") + """
                UPDATE skill_learning_scopes SET last_checked_at='2000-01-01' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation);
                """, connection);
            due.Parameters.AddWithValue("conversation", fixture.Conversation); due.Parameters.AddWithValue("owner", fixture.Owner);
            due.Parameters.AddWithValue("message", Guid.NewGuid());
            await due.ExecuteNonQueryAsync(token);
        }
        // The fixture's message is frozen into a job; the scope then has nothing after its cursor.
        var job = (await fixture.Store.NextAsync(token))!;
        await fixture.Store.SaveAsync(job, "done", job.State, token);
        await MakeDueAsync();
        var dormant = await fixture.Store.SelectAsync(token);
        Assert.Null(dormant.Job);
        Assert.False(dormant.MadeProgress);
        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), await CheckedAtAsync());
        // New evidence makes it due again, and it is frozen.
        await MakeDueAsync("""
            INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'assistant','A new verified result');
            """);
        var next = await fixture.Store.SelectAsync(token);
        Assert.NotNull(next.Job);
        Assert.Equal("A new verified result".Length, Assert.Single(next.Job.State.Sources, source => source.Id != fixture.Message).Length);
        // An open history pass is checked (and closed) even with nothing after the main cursor.
        await fixture.Store.SaveAsync(next.Job, "done", next.Job.State, token);
        await MakeDueAsync("UPDATE skill_learning_scopes SET history_after_at='-infinity' WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@conversation);");
        var history = await fixture.Store.SelectAsync(token);
        Assert.True(history.MadeProgress);
    }

    [PostgreSqlFact]
    public async Task ExpiredTerminalJobsArePurgedForDisabledAccountsToo()
    {
        await using var active = await Fixture.CreateAsync();
        await using var disabled = await Fixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var expired = new List<Guid>();
        Guid recent = default;
        foreach (var fixture in new[] { active, disabled })
        {
            var job = (await fixture.Store.NextAsync(token))!;
            await fixture.Store.SaveAsync(job, "done", job.State, token);
            expired.Add(job.Id);
        }
        await using var connection = new NpgsqlConnection(active.ConnectionString);
        await connection.OpenAsync(token);
        // A second, recent terminal job of the disabled account stays.
        await using (var seed = new NpgsqlCommand("""
            UPDATE skill_learning_jobs SET created_at=clock_timestamp()-interval '122 days',updated_at=clock_timestamp()-interval '121 days'
            WHERE id=ANY(@expired);
            INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state)
            SELECT gen_random_uuid(),scope_id,evidence_epoch,mode,'failed',state FROM skill_learning_jobs WHERE id=@disabled_job
            RETURNING id;
            """, connection))
        {
            seed.Parameters.AddWithValue("expired", expired.ToArray());
            seed.Parameters.AddWithValue("disabled_job", expired[1]);
            recent = (Guid)(await seed.ExecuteScalarAsync(token))!;
        }
        await using (var disable = new NpgsqlCommand("UPDATE users SET state='disabled' WHERE id=@owner", connection))
        {
            disable.Parameters.AddWithValue("owner", disabled.Owner);
            Assert.Equal(1, await disable.ExecuteNonQueryAsync(token));
        }
        // A fresh store, as after a restart: its first selection pass runs retention.
        var config = PostgresTestSupport.Configuration(active.ConnectionString, active.ApplicationName, "Skill audit test");
        await new SkillLearningStore(config, new SkillStore(config)).SelectAsync(token);
        await using var remaining = new NpgsqlCommand("SELECT array_agg(id) FROM skill_learning_jobs WHERE id=ANY(@ids)", connection);
        remaining.Parameters.AddWithValue("ids", expired.Append(recent).ToArray());
        Assert.Equal([recent], (Guid[])(await remaining.ExecuteScalarAsync(token))!);
    }

    private sealed record Fixture(string ConnectionString, string ApplicationName, Guid Owner, Guid Agent,
        Guid Conversation, Guid Message, SkillLearningStore Store) : IAsyncDisposable
    {
        internal static async Task<Fixture> CreateAsync(bool requestHistory = true)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var name = $"skill-audit-{Guid.NewGuid():N}";
            var builder = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = name };
            var config = PostgresTestSupport.Configuration(builder.ConnectionString, name, "Skill audit test");
            var owner = await TestDatabase.InitializeAsync(config);
            var ct = TestContext.Current.CancellationToken;
            var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var message = Guid.NewGuid();
            var catalog = new SkillStore(config);
            var fixture = new Fixture(cs, name, owner.Id, agent, conversation, message, new SkillLearningStore(config, catalog));
            try
            {
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(ct);
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Skill audit','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Skill audit source');
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content) VALUES(@message,@owner,@conversation,'user','Original verified source');
                    """, connection);
                seed.Parameters.AddWithValue("agent", agent); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("message", message);
                await seed.ExecuteNonQueryAsync(ct);
                await catalog.SetModeAsync(owner.Id, SkillMode.Shadow, ct);
                if (requestHistory) await fixture.Store.RequestHistoryAsync(owner.Id, agent, ct);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
    }
}
