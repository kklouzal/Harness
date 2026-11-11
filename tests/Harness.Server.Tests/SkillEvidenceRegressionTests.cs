using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class SkillEvidenceRegressionTests
{
    [PostgreSqlFact]
    public async Task AcknowledgedAppendPreservesEstablishedSkillButAnUnmarkedEditWithdrawsIt()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var session = f.Session("append");
        await session.SubmitAsync(await session.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await session.AcceptAsync(f.Token);

        foreach (var origin in new[] { "user_steering", "internal_wake" })
        {
            await using var transaction = await f.Connection.BeginTransactionAsync(f.Token);
            await ConversationInputMutation.MarkAppendAsync(f.Connection, transaction, origin, Guid.NewGuid().ToString(), f.Token);
            await using var append = f.Command("UPDATE messages SET content=content || @addition WHERE id=@message", transaction,
                ("addition", "\nAdditional context for ongoing work."));
            await append.ExecuteNonQueryAsync(f.Token);
            await transaction.CommitAsync(f.Token);
            Assert.Equal("active", await f.Scalar("SELECT status FROM skills WHERE id=@skill", ("skill", skill.Id)));
            Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
        }
        // Extending text alone does not prove acknowledged provenance. The normal
        // source-edit trigger removes old append markers before this invalidation.
        await f.Execute("UPDATE messages SET content=content || ' The procedure was incorrect.' WHERE id=@message");
        Assert.Equal("retired", await f.Scalar("SELECT status FROM skills WHERE id=@skill", ("skill", skill.Id)));
        Assert.Equal("source_corrected", await f.Scalar("SELECT retirement_reason FROM skills WHERE id=@skill", ("skill", skill.Id)));
    }

    // A source correction cancels the runs retaining the corrected skill inside the correcting writer's transaction, and
    // that writer cannot know which. At its commit (not before) each started run is stopped in process and its open
    // conversation refreshed, as an explicit cancellation does. Before, neither happened: the run went on calling its
    // provider until its next durable write, and open streams went on showing it running.
    [PostgreSqlFact]
    public async Task ASourceCorrectionStopsTheRetainingRunAndRefreshesItsConversationAtCommit()
    {
        await using var f = await Fixture.Create();
        await f.Publish(SkillContractTests.Example);
        var session = f.Session("correction-notice");
        await session.SubmitAsync(await session.PrepareAsync(f.Input, "zebra archive", f.Token), f.Token);
        await session.AcceptAsync(f.Token);
        using var coordinator = new RunCancellationCoordinator();
        using var broadcaster = new AssistantDeltaBroadcaster();
        var readiness = new DatabaseInitializationReadiness();
        readiness.MarkReady();
        using var listener = new RunCancellationListener(PostgresTestSupport.Configuration(f.ConnectionString, "unused", "unused"),
            readiness, coordinator, broadcaster, NullLogger<RunCancellationListener>.Instance);
        await listener.StartAsync(f.Token);
        try
        {
            await listener.Listening.WaitAsync(TimeSpan.FromSeconds(10), f.Token);
            using var registration = coordinator.Register(f.Claim.Id, f.Token);
            using var subscription = Assert.IsType<AssistantDeltaBroadcaster.Subscription>(
                broadcaster.Subscribe(f.Owner, f.Claim.ConversationId));
            // A production writer: an owner transaction of the serving role.
            await using (var writer = await OwnerDb.BeginAsync(f.ConnectionString, f.Owner, f.Token))
            {
                await using var edit = new NpgsqlCommand(
                    "UPDATE messages SET content=content || ' The procedure was incorrect.' WHERE id=@message AND owner_user_id=@owner",
                    writer.Connection, writer.Transaction);
                edit.Parameters.AddWithValue("message", f.Message);
                edit.Parameters.AddWithValue("owner", f.Owner);
                Assert.Equal(1, await edit.ExecuteNonQueryAsync(f.Token));
                await Task.Delay(500, f.Token);
                Assert.False(registration.Token.IsCancellationRequested);
                Assert.False(subscription.DurableStateChanges.TryRead(out _));
                await writer.CommitAsync(f.Token);
            }
            Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
            // The run's owner did nothing to stop it, so the run says what did.
            Assert.Equal("Stopped because the learned skill \"Validate a zebra archive\" this run was using was withdrawn: a conversation it was learned from was changed. Send a message to continue without it.",
                await f.Scalar("SELECT error FROM runs WHERE id=@run"));
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (registration.Token.Register(() => stopped.TrySetResult()))
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), f.Token);
            using var noticed = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
            noticed.CancelAfter(TimeSpan.FromSeconds(10));
            Assert.True(await subscription.DurableStateChanges.WaitToReadAsync(noticed.Token));
            Assert.True(subscription.DurableStateChanges.TryRead(out _));
        }
        finally { await listener.StopAsync(CancellationToken.None); }
    }

    [PostgreSqlFact]
    public async Task FailedSelectionDoesNotCacheTheQueryAndRecoversOnTheNextPreparation()
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        var constrained = new NpgsqlConnectionStringBuilder(f.ConnectionString)
        { MaxPoolSize = 1, Timeout = 30, ApplicationName = $"skill-recovery-{Guid.NewGuid():N}" }.ConnectionString;
        await using var occupied = new NpgsqlConnection(OwnerDb.Resolve(constrained));
        await occupied.OpenAsync(f.Token);
        try
        {
            var session = f.Session("retry", new SkillStore(constrained));
            var failure = await Assert.ThrowsAsync<SkillSelectionUnavailableException>(() =>
                session.PrepareAsync(f.Input, "zebra archive", f.Token));
            Assert.DoesNotContain(failure.Messages, message => message.Skill is not null);
            await occupied.CloseAsync();
            var recovered = await session.PrepareAsync(f.Input, "zebra archive", f.Token);
            Assert.Equal(skill.Id, Assert.Single(recovered, message => message.Skill is not null).Skill!.SkillId);
        }
        finally { NpgsqlConnection.ClearPool(occupied); }
    }

    [PostgreSqlFact]
    public async Task InactiveModeDoesNotSuppressLaterSelectionAndUnsentStaleNeedIsRemoved()
    {
        await using var f = await Fixture.Create();
        var first = await f.Publish(SkillContractTests.Example);
        var second = await f.Publish(SkillContractTests.Example with
        {
            Title = "Saffron manifest conversion",
            Summary = "Convert saffron manifests.",
            UseWhen = "Converting a saffron manifest.",
            Requires = [],
            Procedure = ["Inspect the manifest fields and preserve their recorded types."],
            Avoid = [],
            Verify = ["Compare the source and resulting record counts."],
            CapabilityRequirements = []
        });
        await f.Store.SetModeAsync(f.Owner, SkillMode.Disabled, f.Token);
        var session = f.Session("changes");
        Assert.DoesNotContain(await session.PrepareAsync(f.Input, "zebra archive", f.Token), message => message.Skill is not null);
        await f.Store.SetModeAsync(f.Owner, SkillMode.Active, f.Token);
        Assert.Equal(first.Id, Assert.Single(await session.PrepareAsync(f.Input, "zebra archive", f.Token), message => message.Skill is not null).Skill!.SkillId);
        var changed = await session.PrepareAsync(f.Input, "saffron manifest", f.Token);
        Assert.Equal(second.Id, Assert.Single(changed, message => message.Skill is not null).Skill!.SkillId);
    }

    [PostgreSqlFact]
    public async Task CurrentNeedReplacesPriorSelectionWithoutRemovingDeliveredHistoricalBody()
    {
        await using var f = await Fixture.Create();
        var first = await f.Publish(SkillContractTests.Example);
        await f.Execute("""
            INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
            VALUES(@scope,'need',@skill,1,@message,@run,'accepted');
            """, ("scope", f.Scope), ("skill", first.Id));
        var session = f.Session("need");
        await session.PrepareAsync(f.Input, "zebra archive", f.Token);
        var unrelated = await session.PrepareAsync(f.Input, "unrelated astronomy telescope", f.Token);
        Assert.Single(unrelated, message => message.Skill?.SkillId == first.Id);
        await session.SubmitAsync(unrelated, f.Token);
        await session.AcceptAsync(f.Token);
        Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", first.Id)));
    }

    [PostgreSqlFact]
    public async Task LookupWaitingForItsSourceDoesNotBlockThatSourcesEvidenceStamp()
    {
        await LookupDuringSourceCorrection(retained: false);
        await LookupDuringSourceCorrection(retained: true);
    }

    private static async Task LookupDuringSourceCorrection(bool retained)
    {
        await using var f = await Fixture.Create();
        var skill = await f.Publish(SkillContractTests.Example);
        if (retained)
            await f.Execute("""
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status)
                VALUES(@scope,'source-lock',@skill,1,@message,@run,'accepted');
                """, ("scope", f.Scope), ("skill", skill.Id));
        var tool = Guid.NewGuid();
        await f.Execute("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,started_at)
            VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'lookup-lock',gen_random_uuid(),
                'skill_lookup','{}','skill_lookup','running',clock_timestamp());
            """, ("tool", tool));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        Task<string>? lookup = null;
        try
        {
            await using var editor = new NpgsqlConnection(f.ConnectionString);
            await editor.OpenAsync(deadline.Token);
            await using (var transaction = await editor.BeginTransactionAsync(deadline.Token))
            {
                await using (var hold = new NpgsqlCommand("SELECT id FROM messages WHERE id=@message FOR UPDATE", editor, transaction))
                {
                    hold.Parameters.AddWithValue("message", f.Message);
                    await hold.ExecuteScalarAsync(deadline.Token);
                }
                lookup = SkillLookupDelivery.CompleteAsync(f.ConnectionString, f.Claim, f.Claim.AgentId,
                    tool, f.Store, [skill], deadline.Token);
                await using (var monitor = new NpgsqlConnection(f.ConnectionString))
                {
                    await monitor.OpenAsync(deadline.Token);
                    await using var blocked = new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE @editor=ANY(pg_blocking_pids(pid)));
                        """, monitor);
                    blocked.Parameters.AddWithValue("editor", editor.ProcessID);
                    while (await blocked.ExecuteScalarAsync(deadline.Token) is not true)
                        await Task.Delay(10, deadline.Token);
                }
                Assert.False(lookup.IsCompleted);
                // An exclusive conversation lock in lookup would prevent this
                // writer (already holding the source row) obtaining its evidence
                // KEY SHARE lock, forming a cycle. Fail quickly rather than hang.
                await using (var edit = new NpgsqlCommand("""
                    SET LOCAL lock_timeout='1s';
                    UPDATE messages SET content='Correction: this method was not established.' WHERE id=@message;
                    """, editor, transaction))
                {
                    edit.Parameters.AddWithValue("message", f.Message);
                    await edit.ExecuteNonQueryAsync(deadline.Token);
                }
                await transaction.CommitAsync(deadline.Token);
            }
            Assert.NotNull(lookup);
            if (retained)
            {
                // Only scopes already retaining corrected guidance are cancelled.
                // Lookup must preserve that cancellation instead of publishing over it.
                await Assert.ThrowsAsync<InvalidOperationException>(() => lookup);
                Assert.Equal("cancelled", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
                Assert.Equal("execution_failed", await f.Scalar("SELECT status FROM tool_executions WHERE id=@tool", ("tool", tool)));
            }
            else
            {
                using var result = System.Text.Json.JsonDocument.Parse(await lookup);
                Assert.Equal("unavailable", result.RootElement.GetProperty("status").GetString());
                Assert.Empty(result.RootElement.GetProperty("skills").EnumerateArray());
                Assert.Equal("running", await f.Scalar("SELECT status FROM runs WHERE id=@run"));
                Assert.Equal("succeeded", await f.Scalar("SELECT status FROM tool_executions WHERE id=@tool", ("tool", tool)));
            }
            Assert.Equal("retired", await f.Scalar("SELECT status FROM skills WHERE id=@skill", ("skill", skill.Id)));
            Assert.Equal(0L, await f.Scalar("SELECT count(*) FROM skill_use_receipts WHERE skill_id=@skill", ("skill", skill.Id)));
        }
        finally
        {
            await deadline.CancelAsync();
            if (lookup is not null)
            {
                try { await lookup; }
                catch (Exception) { /* Observe pending work without hiding the assertion/edit failure. */ }
            }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string ConnectionString { get; init; }
        internal required NpgsqlConnection Connection { get; init; }
        internal required SkillStore Store { get; init; }
        internal required RunWorker.RunClaim Claim { get; init; }
        internal required Guid Message { get; init; }
        internal Guid Scope { get; private set; }
        internal Guid Owner => Claim.OwnerUserId;
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        private const string Evidence = "List zebra archive members before extracting; source and output counts matched.";
        internal IReadOnlyList<HarnessMessage> Input => [HarnessMessage.User(Evidence).WithSource(Message)];

        internal static async Task<Fixture> Create()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs,
                $"skill-evidence-{Guid.NewGuid():N}", "Skill evidence regression"));
            var connection = new NpgsqlConnection(cs);
            try
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                var fixture = new Fixture
                {
                    ConnectionString = cs,
                    Connection = connection,
                    Store = new SkillStore(cs),
                    Message = Guid.NewGuid(),
                    Claim = new(Guid.NewGuid(), owner.Id, Guid.NewGuid(), Guid.NewGuid(), "test", ProviderTypes.Vllm,
                        new Uri("http://provider.test"), "test", null, TimeSpan.FromSeconds(30), AgentId: Guid.NewGuid())
                };
                await fixture.Execute("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'skills','');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'evidence');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    VALUES(@message,@owner,@conversation,@run,0,'user',@content);
                    """, ("content", Evidence));
                fixture.Scope = Assert.IsType<Guid>(await fixture.Scalar("SELECT execution_scope_id FROM runs WHERE id=@run"));
                await fixture.Store.SetModeAsync(owner.Id, SkillMode.Active, fixture.Token);
                return fixture;
            }
            catch
            {
                await connection.DisposeAsync();
                await PostgresTestSupport.DeleteUsers(cs, owner.Id);
                throw;
            }
        }

        internal SkillContextSession Session(string window, SkillStore? store = null) =>
            new(ConnectionString, store ?? Store, Claim, Claim.AgentId, Scope, window, "");

        internal async Task<StoredSkill> Publish(SkillDocument document)
        {
            await using var transaction = await Connection.BeginTransactionAsync(Token);
            var skill = await Store.PublishAsync(Connection, transaction, Owner, Claim.AgentId, document,
                [new("message", Message, SkillContract.HashContent(Evidence))], false, Token);
            Assert.NotNull(skill);
            await transaction.CommitAsync(Token);
            return skill;
        }

        internal NpgsqlCommand Command(string sql, NpgsqlTransaction? transaction = null, params (string Name, object Value)[] values)
        {
            var command = new NpgsqlCommand(sql, Connection, transaction);
            command.Parameters.AddWithValue("owner", Owner); command.Parameters.AddWithValue("agent", Claim.AgentId);
            command.Parameters.AddWithValue("conversation", Claim.ConversationId); command.Parameters.AddWithValue("run", Claim.Id);
            command.Parameters.AddWithValue("message", Message);
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal async Task Execute(string sql, params (string Name, object Value)[] values)
        {
            await using var command = Command(sql, null, values);
            await command.ExecuteNonQueryAsync(Token);
        }
        internal async Task<object?> Scalar(string sql, params (string Name, object Value)[] values)
        {
            await using var command = Command(sql, null, values);
            return await command.ExecuteScalarAsync(Token);
        }
        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owner);
        }
    }
}
