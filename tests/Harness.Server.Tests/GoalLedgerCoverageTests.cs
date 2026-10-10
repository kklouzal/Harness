using System.Text;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GoalLedgerCoverageTests
{
    private static readonly GoalLedger Ledger = new("Continue the work", [new("Finish the work", "active", [])]);

    [PostgreSqlFact]
    public async Task SkillLookupIsNotGoalEvidenceAndDoesNotScheduleObservation()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.CompleteAsync(await fixture.BeginAsync());
        await fixture.SqlAsync("""
            INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
                run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                provider_result_content,command,status,exit_code,requested_at,started_at,completed_at)
            VALUES (gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'skill',gen_random_uuid(),'skill_lookup','{}',
                '{"status":"found","skills":[{"body":"NOT_FACTUAL_EVIDENCE"}]}','skill_lookup','succeeded',0,
                clock_timestamp(),clock_timestamp(),clock_timestamp());
            """);
        var source = await fixture.BeginAsync();
        Assert.False(source.HasNewEvents);
        Assert.Empty(source.Events);
        await fixture.SqlAsync("""
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES(gen_random_uuid(),@owner,@conversation,@run,2,'assistant','Actual test passed');
            """);
        var next = await fixture.BeginAsync();
        Assert.Single(next.Events);
        Assert.Equal("Actual test passed", next.Events[0].Content);
    }

    [PostgreSqlFact]
    public async Task PartialToolEvidenceIsNotRetiredUntilItsRemainingContentIsObserved()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SqlAsync("""
            INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
              run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
              provider_result_content,provider_pair_summary,provider_pair_summarized_at,provider_pair_compacted_at,
              command,status,exit_code,requested_at,started_at,completed_at)
            VALUES (gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'partial',gen_random_uuid(),'exec','{}',
              repeat('e',160000),'summary',statement_timestamp()-interval '121 days',statement_timestamp()-interval '121 days',
              'test','succeeded',0,statement_timestamp()-interval '121 days',statement_timestamp()-interval '121 days',
              statement_timestamp()-interval '121 days');
            """);
        async Task<bool> RawIsPresent()
        {
            await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(
                PostgreSqlFactAttribute.ConnectionString!, fixture.Owner, fixture.Conversation, DateTime.UtcNow);
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT provider_result_content IS NOT NULL FROM tool_executions WHERE conversation_id=@conversation", connection);
            command.Parameters.AddWithValue("conversation", fixture.Conversation);
            return (bool)(await command.ExecuteScalarAsync())!;
        }
        var pending = await fixture.BeginAsync();
        Assert.True(pending.HasMoreEvents);
        Assert.True(await RawIsPresent());
        await fixture.CompleteAsync(pending);
        Assert.True(await RawIsPresent());
        for (var index = 0; index < 10; index++)
        {
            var source = await fixture.BeginAsync();
            if (!source.HasNewEvents) break;
            await fixture.CompleteAsync(source);
        }
        Assert.False((await fixture.BeginAsync()).HasNewEvents);
        Assert.False(await RawIsPresent());
    }

    [PostgreSqlFact]
    public async Task LongUnicodeEvidenceResumesExactlyAndFailedAttemptsDoNotAdvance()
    {
        await using var fixture = await Fixture.CreateAsync();
        var content = string.Concat(Enumerable.Repeat("A😀漢\"", 10_000));
        await fixture.SqlAsync("UPDATE messages SET content=@content WHERE run_id=@run", content);
        var first = await fixture.BeginAsync();
        Assert.True(first.HasMoreEvents);
        Assert.False(first.EarlierEventsOmitted);
        // A small window above the fixed instruction/ledger envelope forces fragmentation;
        // derive it rather than coupling the test to the observer prompt's exact size.
        var fixedBytes = GoalLedgerTokenBudget.MaximumInstructionBytes
            + Encoding.UTF8.GetByteCount(GoalLedgerObserver.SystemPrompt)
            + Encoding.UTF8.GetByteCount(GoalLedgerObserver.CreatePayload(first.PreviousLedger, [], false,
                first.PersistentState, first.ContextEvidence));
        first = await fixture.Store.ResizeAsync(first, fixture.Owner, fixture.Conversation,
            fixedBytes + 1_000, CancellationToken.None);
        await fixture.Store.FailAsync(first, fixture.Owner, fixture.Conversation,
            "Synthetic interruption", CancellationToken.None, holdGeneration: false);
        var replay = await fixture.BeginAsync();
        Assert.Equal(0, replay.Events[0].Offset);
        var assembled = new StringBuilder();
        for (var count = 0; count < 100; count++)
        {
            foreach (var item in replay.Events) assembled.Append(item.Content);
            await fixture.CompleteAsync(replay);
            replay = await fixture.BeginAsync();
            if (!replay.HasNewEvents) break;
        }
        Assert.False(replay.HasNewEvents);
        Assert.Equal(content, assembled.ToString());
        Assert.Equal(Ledger.Focus, replay.PreviousLedger?.Focus);
        Assert.Empty(replay.Events);
    }

    [PostgreSqlFact]
    public async Task OrderedBatchesIncludeEveryOlderMessageAndTerminalToolEvidence()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content,created_at)
            SELECT gen_random_uuid(),@owner,@conversation,@run,n,'assistant','Evidence ' || n,
              clock_timestamp()+n*interval '1 microsecond' FROM generate_series(1,140) n;
            INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
              run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
              provider_result_content,command,status,exit_code,requested_at,completed_at)
            VALUES (gen_random_uuid(),@owner,@agent,@conversation,@run,1,141,'coverage-call',gen_random_uuid(),'exec',
              '{"command":"test"}','Verified: 12 tests passed','test','succeeded',0,
              clock_timestamp(),clock_timestamp()+interval '1 second');
            """);
        var observed = new List<GoalLedgerObservedEvent>();
        var source = await fixture.BeginAsync();
        Assert.Equal("Start the work", source.Events[0].Content);
        Assert.True(source.HasMoreEvents);
        for (var count = 0; count < 10; count++)
        {
            observed.AddRange(source.Events);
            await fixture.CompleteAsync(source);
            source = await fixture.BeginAsync();
            if (!source.HasNewEvents) break;
        }
        Assert.False(source.HasNewEvents);
        Assert.Equal(142, observed.Count);
        Assert.Equal(142, observed.Select(item => item.Id).Distinct().Count());
        Assert.Contains(observed, item => item.Role == "tool"
            && item.Content.Contains("Verified: 12 tests passed", StringComparison.Ordinal));
        Assert.Equal(Enumerable.Range(1, 140).Select(n => "Evidence " + n),
            observed.Where(item => item.Role == "assistant").Select(item => item.Content));
    }

    [PostgreSqlFact]
    public async Task ParallelCompletionsAndEditsCannotInstallStaleDependentLedger()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.BeginAsync();
        var concurrent = await fixture.BeginAsync();
        await fixture.CompleteAsync(first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CompleteAsync(concurrent));
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,1,'assistant','Completed first step');
            """);
        var next = await fixture.BeginAsync();
        Assert.NotNull(next.PreviousLedger);
        await fixture.CompleteAsync(next);
        await fixture.SqlAsync("UPDATE messages SET content='Corrected intent' WHERE run_id=@run AND role='user'");
        var corrected = await fixture.BeginAsync();
        Assert.NotNull(corrected.PreviousLedger);
        Assert.All(corrected.PersistentState!.Goals, goal => Assert.True(goal.SupportPending));
        Assert.Contains(corrected.Events, item => item.Content == "Corrected intent");
        await fixture.CompleteAsync(corrected);
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,2,'assistant','New evidence');
            """);
        var pending = await fixture.BeginAsync();
        await fixture.SqlAsync("UPDATE messages SET content='Earlier evidence was corrected' WHERE run_id=@run AND run_sequence=1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CompleteAsync(pending));
        var replay = await fixture.BeginAsync();
        Assert.NotNull(replay.PreviousLedger);
        // The earlier assistant observation was a semantic no-op, so it never
        // became support for the goal. Its edit fences stale observation progress
        // without invalidating the still-grounded user intent.
        Assert.All(replay.PersistentState!.Goals, goal => Assert.False(goal.SupportPending));
        Assert.Contains(replay.Events, item => item.Content == "Earlier evidence was corrected");
    }

    [PostgreSqlFact]
    public async Task ChangedPartialToolRepresentationRestartsAtItsBeginning()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.CompleteAsync(await fixture.BeginAsync());
        await fixture.SqlAsync("""
            INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
              run_sequence,provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
              provider_result_content,command,status,exit_code,requested_at,completed_at)
            VALUES (gen_random_uuid(),@owner,@agent,@conversation,@run,1,1,'partial-call',gen_random_uuid(),
              'exec','{}',@content,'test','succeeded',0,statement_timestamp(),statement_timestamp());
            """, new string('x', 160_000));
        var partial = await fixture.BeginAsync();
        Assert.True(partial.HasMoreEvents);
        await fixture.CompleteAsync(partial);
        await fixture.SqlAsync("""
            UPDATE tool_executions SET provider_result_content='Corrected short result'
            WHERE run_id=@run;
            """);
        var changed = await fixture.BeginAsync();
        Assert.True(changed.HasNewEvents);
        Assert.Equal(0, changed.Events[0].Offset);
        Assert.Contains("Corrected short result", changed.Events[0].Content, StringComparison.Ordinal);
        await fixture.CompleteAsync(changed);
        Assert.False((await fixture.BeginAsync()).HasNewEvents);
    }

    [PostgreSqlFact]
    public async Task AppendedSteeringPreservesLedgerAndDoesNotReplayPastToolResults()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SqlAsync("""
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,1,'assistant','The original tests passed');
            INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,sequence,
              run_sequence,provider_call_id,command,status,exit_code,stdout,requested_at,completed_at)
            VALUES (gen_random_uuid(),@owner,@agent,@conversation,@run,1,2,'original-tests','test',
              'succeeded',0,'Original test results',statement_timestamp(),statement_timestamp());
            """);
        var original = await fixture.BeginAsync();
        Assert.Contains(original.Events, item => item.Role == "tool");
        await fixture.CompleteAsync(original);
        var previousEnd = original.Events[^1].CreatedAt;
        await fixture.SqlAsync("""
            UPDATE messages SET content=content || E'\n\n[User steering follow-up]\nPause implementation and review.'
            WHERE run_id=@run AND role='user';
            """);
        var appended = await fixture.BeginAsync();
        Assert.Equal(Ledger.Focus, appended.PreviousLedger?.Focus);
        var newEvidence = Assert.Single(appended.Events);
        Assert.Equal("user", newEvidence.Role);
        Assert.Contains("Pause implementation and review.", newEvidence.Content, StringComparison.Ordinal);
        Assert.True(newEvidence.CreatedAt >= previousEnd);
        await fixture.SqlAsync("""
            UPDATE messages SET content=content || E'\nRetain the existing test results.'
            WHERE run_id=@run AND role='user';
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CompleteAsync(appended));
        var retry = await fixture.BeginAsync();
        Assert.Equal(Ledger.Focus, retry.PreviousLedger?.Focus);
        Assert.Single(retry.Events);
        Assert.Contains("Retain the existing test results.", retry.Events[0].Content, StringComparison.Ordinal);
        await fixture.CompleteAsync(retry);
        Assert.False((await fixture.BeginAsync()).HasNewEvents);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required Guid Owner { get; init; }
        internal Guid Agent { get; } = Guid.NewGuid();
        internal Guid Conversation { get; } = Guid.NewGuid();
        internal Guid Run { get; } = Guid.NewGuid();
        internal required GoalLedgerStore Store { get; init; }
        private static string ConnectionString => PostgreSqlFactAttribute.ConnectionString!;

        internal static async Task<Fixture> CreateAsync()
        {
            var configuration = PostgresTestSupport.Configuration(ConnectionString,
                $"ledger-coverage-{Guid.NewGuid():N}", "Coverage owner");
            var owner = await DatabaseInitializer.InitializeAsync(configuration);
            var fixture = new Fixture { Owner = owner.Id, Store = new(configuration) };
            await fixture.SqlAsync("""
                INSERT INTO agents (id,owner_user_id,name,system_prompt)
                VALUES (@agent,@owner,'Coverage agent','Be precise');
                INSERT INTO conversations (id,owner_user_id,agent_id,title)
                VALUES (@conversation,@owner,@agent,'Coverage');
                INSERT INTO runs (id,owner_user_id,conversation_id,status,started_at)
                VALUES (@run,@owner,@conversation,'running',clock_timestamp());
                INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user','Start the work');
                """);
            return fixture;
        }

        internal Task<GoalLedgerObservationSource> BeginAsync() => Store.BeginAsync(
            Owner, Conversation, Run, false, null, CancellationToken.None);

        internal Task CompleteAsync(GoalLedgerObservationSource source) => Store.ApplyAsync(
            source, Owner, Conversation, GoalLedgerTestDelta.ForLedger(source, Ledger), null, CancellationToken.None);

        internal async Task SqlAsync(string sql, string? content = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("owner", Owner);
            command.Parameters.AddWithValue("agent", Agent);
            command.Parameters.AddWithValue("conversation", Conversation);
            command.Parameters.AddWithValue("run", Run);
            if (content is not null) command.Parameters.AddWithValue("content", content);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() => await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
    }
}
