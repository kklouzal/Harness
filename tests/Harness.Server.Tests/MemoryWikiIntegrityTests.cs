using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiIntegrityTests
{
    [PostgreSqlFact]
    public async Task AnEarlierBackoffBlocksNewerOppositeEditsButNotAnotherAgent()
    {
        await using var f = await Fixture.Create();
        var first = await f.Edit(MemoryEditAction.Remember, "The chosen editor is Vim.");
        await f.Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp()+interval '1 hour' WHERE id=@id", ("id", first));
        var later = await f.Edit(MemoryEditAction.Forget, "Forget the chosen editor.");
        var other = await f.Edit(MemoryEditAction.Remember, "A different agent fact.", f.OtherAgent);
        var claimed = await f.Queue.ClaimBatchAsync(10, f.Token);
        Assert.Equal(other, Assert.Single(claimed).Id);
        Assert.True(await f.Queue.ApplyAndCompleteAsync(claimed, [], [], [], [], f.Token));
        Assert.Empty(await f.Queue.ClaimBatchAsync(10, f.Token));
        await f.Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp()-interval '1 second' WHERE id=@id", ("id", first));
        claimed = await f.Queue.ClaimBatchAsync(10, f.Token);
        Assert.Equal(new[] { first, later }, claimed.Select(item => item.Id));
    }

    [PostgreSqlFact]
    public async Task AnIneligibleGapStopsTheBatchRatherThanBeingSkipped()
    {
        await using var f = await Fixture.Create();
        var first = await f.Edit(MemoryEditAction.Remember, "Earlier fact.");
        var gap = await f.Edit(MemoryEditAction.Revise, "The correction must be applied before later edits.");
        var last = await f.Edit(MemoryEditAction.Forget, "Forget the corrected fact.");
        await f.Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp()+interval '1 hour' WHERE id=@id", ("id", gap));
        var claimed = await f.Queue.ClaimBatchAsync(10, f.Token);
        Assert.Equal(first, Assert.Single(claimed).Id);
        Assert.True(await f.Queue.ApplyAndCompleteAsync(claimed, [], [], [], [], f.Token));
        Assert.Empty(await f.Queue.ClaimBatchAsync(10, f.Token));
        await f.Sql("UPDATE memory_write_candidates SET available_at=clock_timestamp()-interval '1 second' WHERE id=@id", ("id", gap));
        Assert.Equal(new[] { gap, last }, (await f.Queue.ClaimBatchAsync(10, f.Token)).Select(item => item.Id));
    }

    [PostgreSqlFact]
    public async Task ParallelClaimsCannotOwnDifferentBatchesForOneAgent()
    {
        await using var f = await Fixture.Create();
        var first = await f.Edit(MemoryEditAction.Remember, "First fact.");
        var second = await f.Edit(MemoryEditAction.Revise, "Later explicit correction.");
        var claims = await Task.WhenAll(f.Queue.ClaimBatchAsync(1, f.Token), f.Queue.ClaimBatchAsync(1, f.Token));
        var active = Assert.Single(claims, batch => batch.Count != 0);
        Assert.Equal(first, Assert.Single(active).Id);
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", second)));
        Assert.Empty(await f.Queue.ClaimBatchAsync(1, f.Token));
        await f.Sql("UPDATE memory_write_candidates SET locked_at=clock_timestamp()-interval '31 minutes' WHERE id=@id", ("id", first));
        var reclaimed = await f.Queue.ClaimBatchAsync(1, f.Token);
        Assert.Equal(first, Assert.Single(reclaimed).Id);
        Assert.NotEqual(active[0].LeaseId, reclaimed[0].LeaseId);
        Assert.False(await f.Queue.ApplyAndCompleteAsync(active, [], [], [], [], f.Token));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(reclaimed, [], [], [], [], f.Token));
        Assert.Equal(second, Assert.Single(await f.Queue.ClaimBatchAsync(1, f.Token)).Id);
    }

    [PostgreSqlFact]
    public async Task ExpiredDreamOwnershipIsRevokedBeforeNewExplicitWorkCanOvertakeIt()
    {
        await using var f = await Fixture.Create();
        var evidence = await f.Message("Original durable context.");
        var old = await f.Edit(MemoryEditAction.Remember, "An earlier dreamed fact.");
        await f.Sql("UPDATE memory_write_candidates SET origin='dream',evidence_message_ids=ARRAY[@evidence] WHERE id=@id",
            ("evidence", evidence), ("id", old));
        var expired = await f.Queue.ClaimBatchAsync(1, f.Token);
        Assert.Equal(old, Assert.Single(expired).Id);
        await f.Sql("UPDATE memory_write_candidates SET locked_at=clock_timestamp()-interval '31 minutes' WHERE id=@id", ("id", old));
        var correction = await f.Edit(MemoryEditAction.Forget, "Forget the obsolete dreamed fact.");
        var newer = await f.Queue.ClaimBatchAsync(1, f.Token);
        Assert.Equal(correction, Assert.Single(newer).Id);
        Assert.False(await f.Queue.ApplyAndCompleteAsync(expired, [], [], [], [], f.Token));
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", old)));
        Assert.IsType<DBNull>(await f.Value("SELECT lease_id FROM memory_write_candidates WHERE id=@id", ("id", old)));
        Assert.Empty(await f.Queue.ClaimBatchAsync(1, f.Token));
    }

    [PostgreSqlFact]
    public async Task AClaimLockedAgentDoesNotBlockAnotherEligibleScope()
    {
        await using var f = await Fixture.Create();
        await f.Edit(MemoryEditAction.Remember, "First agent fact.");
        var other = await f.Edit(MemoryEditAction.Remember, "Second agent fact.", f.OtherAgent);
        await using var blocker = await f.Open();
        await using var transaction = await blocker.BeginTransactionAsync(f.Token);
        await using (var command = new NpgsqlCommand("SELECT id FROM agents WHERE id=@agent FOR NO KEY UPDATE", blocker, transaction))
        {
            command.Parameters.AddWithValue("agent", f.Agent);
            await command.ExecuteScalarAsync(f.Token);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var claimed = await f.Queue.ClaimBatchAsync(1, deadline.Token);
        Assert.Equal(other, Assert.Single(claimed).Id);
        await transaction.RollbackAsync(f.Token);
    }

    [PostgreSqlFact]
    public async Task UnchangedButSuppliedPageIsStillPartOfCurationProof()
    {
        await using var f = await Fixture.Create();
        var original = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/source", "Source", "The current city is Seattle.", f.Token);
        await f.Edit(MemoryEditAction.Remember, "Add a related current-city fact.");
        var batch = await f.Queue.ClaimBatchAsync(10, f.Token);
        var corrected = await f.Wiki.UpsertAsync(f.Owner, f.Agent, original.Path, "Source", "Correction: the current city is Phoenix.", f.Token);
        Assert.False(await f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Upsert, "facts/derived", "Derived", "A stale Seattle assertion.", null, null)],
            [new(original.Path, original.Id, original.UpdatedAt)], [], [], f.Token));
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/derived", f.Token));
        Assert.Equal("processing", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Upsert, "facts/derived", "Derived", "A current Phoenix assertion.", null, null)],
            [new(corrected.Path, corrected.Id, corrected.UpdatedAt)], [], [], f.Token));
        Assert.Equal("A current Phoenix assertion.", (await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/derived", f.Token))!.Markdown);
    }

    [PostgreSqlFact]
    public async Task ChangedConversationEvidenceCannotBeSuppressedOrCopiedFromStaleContext()
    {
        await using var f = await Fixture.Create();
        var source = await f.Message("Old factual statement.");
        await f.Edit(MemoryEditAction.Forget, "Forget the old factual statement.");
        var batch = await f.Queue.ClaimBatchAsync(10, f.Token);
        await f.Sql("UPDATE messages SET content='A corrected, different statement.' WHERE id=@id", ("id", source));
        Assert.False(await f.Queue.ApplyAndCompleteAsync(batch,
            [new(CuratorPageAction.Upsert, "facts/stale", "Stale", "Old factual statement.", null, null)],
            [], [source], [new(source, "Old factual statement.")], f.Token));
        Assert.Null(await f.Wiki.GetAsync(f.Owner, f.Agent, "facts/stale", f.Token));
        Assert.Equal(0L, await f.Value("SELECT count(*) FROM agent_memory_recall_suppressions WHERE owner_user_id=@owner"));
        // A no-op still must not acknowledge a decision computed from stale data.
        Assert.False(await f.Queue.ApplyAndCompleteAsync(batch, [], [], [], [new(source, "Old factual statement.")], f.Token));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [], [], [], [new(source, "A corrected, different statement.")], f.Token));
    }

    [PostgreSqlFact]
    public async Task RememberedContextIsScopedAndMustMatchBeforeItsSuppressionCommits()
    {
        await using var f = await Fixture.Create();
        var old = await f.Edit(MemoryEditAction.Remember, "Old city fact.");
        var oldBatch = await f.Queue.ClaimBatchAsync(10, f.Token);
        Assert.True(await f.Queue.ApplyAndCompleteAsync(oldBatch, [], [], [], [], f.Token));
        await f.Edit(MemoryEditAction.Forget, "Forget the old city fact.");
        var batch = await f.Queue.ClaimBatchAsync(10, f.Token);
        Assert.False(await f.Queue.ApplyAndCompleteAsync(batch, [], [], [old], [new(old, "Different text.")], f.Token));
        var foreign = await f.Message("Foreign source must not be accepted.", f.OtherConversation);
        Assert.False(await f.Queue.ApplyAndCompleteAsync(batch, [], [], [], [new(foreign, "Foreign source must not be accepted.")], f.Token));
        Assert.True(await f.Queue.ApplyAndCompleteAsync(batch, [], [], [old], [new(old, "Old city fact.")], f.Token));
        Assert.Equal(batch[0].Id, await f.Value("SELECT request_id FROM agent_memory_recall_suppressions WHERE memory_id=@id", ("id", old)));
    }

    [PostgreSqlFact]
    public async Task ExactDuplicateRecallBodiesDoNotConsumeAllResultSlotsOrMergeIdentities()
    {
        await using var f = await Fixture.Create();
        var distinct = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/other", "Other", "alpha beta second fact", f.Token);
        var first = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/one", "One", "alpha beta repeated fact", f.Token);
        var second = await f.Wiki.UpsertAsync(f.Owner, f.Agent, "facts/two", "Two", "alpha beta repeated fact", f.Token);
        var pending = await f.Edit(MemoryEditAction.Remember, "alpha beta repeated fact");
        await f.Wiki.UpsertAsync(f.Owner, f.OtherAgent, "private/other", "Foreign", "alpha beta foreign detail", f.Token);
        var results = await MemoryRecallTestSupport.RecallAsync(f.ConnectionString, f.Owner, f.Agent, "alpha beta", 2, f.Token);
        Assert.Equal(2, results.Count);
        Assert.Equal(2, results.Select(item => item.Content).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(results, item => item.Id == distinct.Id);
        Assert.Contains(results, item => item.Id == pending || item.Id == first.Id || item.Id == second.Id);
        Assert.DoesNotContain(results, item => item.Content.Contains("foreign", StringComparison.Ordinal));
        // Curator search still sees concrete page identities; no stored merge.
        Assert.Equal(3, (await f.Wiki.SearchPagesAsync(f.Owner, f.Agent, "alpha beta", 10, f.Token)).Count);
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, first.Id, f.Token));
        Assert.NotNull(await f.Wiki.GetByIdAsync(f.Owner, f.Agent, second.Id, f.Token));
    }

    [PostgreSqlFact]
    public async Task UnpersistableDiagnosticCannotStrandAnEditLease()
    {
        await using var f = await Fixture.Create();
        await f.Edit(MemoryEditAction.Remember, "A fact.");
        var batch = await f.Queue.ClaimBatchAsync(10, f.Token);
        var message = "failure\0" + new string((char)0xd800, 1) + new string('x', 1400);
        Assert.True(await f.Queue.RetryOrFailBatchAsync(batch, message, 1, f.Token));
        Assert.Equal("failed", await f.Value("SELECT status FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
        Assert.IsType<DBNull>(await f.Value("SELECT lease_id FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
        var diagnostic = Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_write_candidates WHERE id=@id", ("id", batch[0].Id)));
        Assert.True(TextBounds.IsPersistable(diagnostic));
        Assert.InRange(diagnostic.Length, 1, 1000);
    }

    [PostgreSqlFact]
    public async Task UnpersistableDiagnosticCannotStrandMaintenanceLease()
    {
        await using var f = await Fixture.Create();
        await f.Sql("""
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,conversation_id,kind,cutoff_at)
            VALUES(gen_random_uuid(),@owner,@agent,@conversation,'dream',clock_timestamp());
            """);
        var store = new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared);
        var run = await store.ClaimAsync(f.Token);
        Assert.NotNull(run);
        Assert.Equal(f.Agent, run.AgentId);
        Assert.True(await store.FailOrRetryAsync(run, "failure\0" + new string((char)0xd800, 1), f.Token));
        Assert.Equal("pending", await f.Value("SELECT status FROM memory_maintenance_runs WHERE id=@id", ("id", run.Id)));
        Assert.IsType<DBNull>(await f.Value("SELECT lease_id FROM memory_maintenance_runs WHERE id=@id", ("id", run.Id)));
        var diagnostic = Assert.IsType<string>(await f.Value("SELECT last_error FROM memory_maintenance_runs WHERE id=@id", ("id", run.Id)));
        Assert.True(TextBounds.IsPersistable(diagnostic));
    }

    // A released or load-deferred Dream run is claimed again before younger runs, so one conversation's stages run
    // back to back and its page stays a warm provider prefix instead of rotating through every conversation.
    [PostgreSqlFact]
    public async Task DreamRunsAreClaimedOldestFirstAcrossReleasesAndDeferrals()
    {
        await using var f = await Fixture.Create();
        var younger = Guid.NewGuid(); var older = Guid.NewGuid(); var other = Guid.NewGuid();
        await f.Sql("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@other,@owner,@agent,'other');
            INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,conversation_id,kind,cutoff_at,created_at,available_at)
            VALUES(@older,@owner,@agent,@conversation,'dream',clock_timestamp(),clock_timestamp()-interval '2 minutes',clock_timestamp()-interval '1 minute'),
                  (@younger,@owner,@agent,@other,'dream',clock_timestamp(),clock_timestamp()-interval '1 minute',clock_timestamp()-interval '2 minutes');
            """, ("older", older), ("younger", younger), ("other", other));
        var store = new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared);
        var run = await store.ClaimAsync(f.Token);
        Assert.Equal(older, run!.Id);
        Assert.True(await store.ReleaseAsync(run, f.Token));
        run = await store.ClaimAsync(f.Token);
        Assert.Equal(older, run!.Id);
        Assert.True(await store.DeferAsync(run, TimeSpan.Zero, f.Token));
        run = await store.ClaimAsync(f.Token);
        Assert.Equal(older, run!.Id);
        // A run that is not due yields to the next oldest.
        Assert.True(await store.DeferAsync(run, TimeSpan.FromMinutes(5), f.Token));
        Assert.Equal(younger, (await store.ClaimAsync(f.Token))!.Id);
    }

    [PostgreSqlFact]
    public async Task DreamReadsAndFrozenPagesKeepCoreOriginWithoutReclassifyingItAsHuman()
    {
        await using var f = await Fixture.Create();
        var store = new MemoryMaintenanceStore(f.ConnectionString, MaintenanceTestClock.Shared);
        foreach (var origin in new[] { "user_request", "scheduled_request", "internal_continuation", "delegated_instruction" })
        {
            var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
            var message = Guid.NewGuid(); var assistant = Guid.NewGuid();
            var maintenance = Guid.NewGuid(); var lease = Guid.NewGuid();
            await f.Sql("""
                INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@c,@owner,@agent,@title);
                INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@r,@owner,@c,'running',clock_timestamp());
                INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@m,@owner,@c,@r,0,'user','Original task data; not a new human assertion.'),
                      (@a,@owner,@c,@r,1,'assistant','Reported result, not direct human correction.');
                """, ("c", conversation), ("r", run), ("m", message), ("a", assistant), ("title", origin));
            if (origin == "scheduled_request")
                await f.Sql("""
                    INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,
                        max_run_duration_seconds,next_run_at)
                    VALUES(@job,@owner,@agent,@c,'Original task data',60,60,clock_timestamp()+interval '1 day');
                    INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                    VALUES(@job,@r,@owner,@agent,@c,clock_timestamp());
                    """, ("job", Guid.NewGuid()), ("c", conversation), ("r", run));
            if (origin == "internal_continuation")
                await f.Sql("""
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,
                        delivered_at,delivery_kind,delivered_run_id,created_at)
                    VALUES(gen_random_uuid(),@owner,@c,'runtime',@r,'Internal continuation',clock_timestamp(),
                        clock_timestamp(),'turn',@r,clock_timestamp()-interval '1 second');
                    """, ("c", conversation), ("r", run));
            if (origin == "delegated_instruction")
            {
                var parent = Guid.NewGuid(); var tool = Guid.NewGuid();
                await f.Sql("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                    VALUES(@parent,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status)
                    VALUES(@tool,@owner,@agent,@conversation,@parent,1,1,'delegate',gen_random_uuid(),'subagent_create','{}','subagent_create','pending');
                    INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,conversation_id,handle,title,creation_tool_id) VALUES(@r,@owner,@conversation,@conversation,@c,'task-1','Child task',@tool);
                    INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,
                        parent_execution_scope_id,child_conversation_id,member_id)
                    SELECT @r,@owner,@conversation,@parent,execution_scope_id,@c,@r FROM runs WHERE id=@parent;
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@parent;
                    """, ("parent", parent), ("tool", tool), ("c", conversation), ("r", run));
            }
            // The turn completed before the run's cutoff and the conversation has been idle since, so it is Dream evidence.
            await f.Sql("""
                UPDATE runs SET status='succeeded',started_at=started_at-interval '26 hours',
                    completed_at=clock_timestamp()-interval '25 hours' WHERE id=@r;
                UPDATE messages SET created_at=created_at-interval '26 hours' WHERE run_id=@r;
                INSERT INTO memory_maintenance_runs(id,owner_user_id,agent_id,conversation_id,kind,cutoff_at,
                    status,locked_at,lease_id)
                VALUES(@maintenance,@owner,@agent,@c,'dream',clock_timestamp(),'processing',clock_timestamp(),@lease);
                """, ("r", run), ("maintenance", maintenance), ("lease", lease), ("c", conversation));
            var cutoff = Assert.IsType<DateTime>(await f.Value("SELECT cutoff_at FROM memory_maintenance_runs WHERE id=@id", ("id", maintenance)));
            var work = new MemoryMaintenanceStore.MaintenanceRun(maintenance, f.Owner, f.Agent, conversation,
                MemoryMaintenanceStore.MaintenanceKind.Dream, cutoff, 0, 0, 0, 0, lease);
            var batch = await store.LoadDreamMessageBatchAsync(work, 10, cancellationToken: f.Token);
            var initial = Assert.Single(batch.Messages, item => item.Id == message);
            Assert.Equal(origin, initial.Origin);
            Assert.Equal(origin == "user_request", initial.IsHumanEvidence);
            Assert.Equal("Original task data; not a new human assertion.", initial.Content);
            var report = Assert.Single(batch.Messages, item => item.Id == assistant);
            Assert.Equal(origin == "delegated_instruction" ? "delegated_assistant_report" : "assistant_report", report.Origin);
            Assert.True(await store.CreateDreamPageAsync(work, batch.Messages, 1, null, f.Token));
            var page = await store.LoadDueDreamPageAsync(work, f.Token);
            Assert.NotNull(page);
            Assert.Equal(origin, Assert.Single(page.Messages, item => item.Id == message).Origin);
            if (origin != "user_request")
            {
                Assert.False(await store.RecordDreamProgressAsync(work, page, page.Messages,
                    [new(MemoryEditAction.Forget, "Forget a previous assertion.", [message])], page.Messages.Count, 0, true, f.Token));
                Assert.Equal(0L, await f.Value("SELECT count(*) FROM memory_write_candidates WHERE dream_page_id=@id", ("id", page.Id)));
            }
            Assert.True(await store.RecordDreamProgressAsync(work, page, page.Messages,
                [new(MemoryEditAction.Remember, "Source-supported durable context.", [message])], page.Messages.Count, 0, true, f.Token));
            Assert.Equal(1L, await f.Value("SELECT count(*) FROM memory_write_candidates WHERE dream_page_id=@id", ("id", page.Id)));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required Guid Owner { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid OtherAgent { get; } = Guid.NewGuid();
        internal Guid Conversation { get; } = Guid.NewGuid();
        internal Guid OtherConversation { get; } = Guid.NewGuid();
        internal string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;
        internal MemoryEditQueue Queue => new(ConnectionString);
        internal MemoryWikiStore Wiki => new(ConnectionString);
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        private int ordinal;
        internal static async Task<Fixture> Create()
        {
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                PostgreSqlFactAttribute.ConnectionString!, $"memory-integrity-{Guid.NewGuid():N}", "Memory integrity"));
            var fixture = new Fixture { Owner = owner.Id };
            try
            {
                await fixture.Sql("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Agent A',''),(@other_agent,@owner,'Agent B','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title)
                    VALUES(@conversation,@owner,@agent,'A'),(@other_conversation,@owner,@other_agent,'B');
                    """);
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }
        internal async Task<Guid> Edit(MemoryEditAction action, string text, Guid? agent = null)
        {
            var edit = await Queue.EnqueueAsync(Owner, agent ?? Agent, action, text, Token);
            await Sql("UPDATE memory_write_candidates SET created_at=@at,effective_at=@at WHERE id=@id",
                ("at", new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(++ordinal)), ("id", edit.Id));
            return edit.Id;
        }
        internal async Task<Guid> Message(string text, Guid? conversation = null)
        {
            var id = Guid.NewGuid();
            await Sql("""
                INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                VALUES(@id,@owner,@source_conversation,'user',@text);
                """, ("id", id), ("source_conversation", conversation ?? Conversation), ("text", text));
            return id;
        }
        internal async Task<NpgsqlConnection> Open()
        {
            var connection = new NpgsqlConnection(ConnectionString);
            try { await connection.OpenAsync(Token); return connection; }
            catch { await connection.DisposeAsync(); throw; }
        }
        private NpgsqlCommand Command(string sql, NpgsqlConnection connection, (string Key, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner); command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("other_agent", OtherAgent); command.Parameters.AddWithValue("conversation", Conversation);
            command.Parameters.AddWithValue("other_conversation", OtherConversation);
            foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
            return command;
        }
        internal async Task Sql(string sql, params (string Key, object Value)[] values)
        { await using var connection = await Open(); await using var command = Command(sql, connection, values); await command.ExecuteNonQueryAsync(Token); }
        internal async Task<object?> Value(string sql, params (string Key, object Value)[] values)
        { await using var connection = await Open(); await using var command = Command(sql, connection, values); return await command.ExecuteScalarAsync(Token); }
        public ValueTask DisposeAsync() => new(PostgresTestSupport.DeleteUsers(ConnectionString, Owner));
    }
}
