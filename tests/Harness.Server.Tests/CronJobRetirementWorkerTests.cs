using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CronJobRetirementWorkerTests
{
    [Fact]
    public async Task OneSignalWakesBothConsumersWithoutStealingEitherReceipt()
    {
        using var wake = new CronJobWakeSignal();
        var scheduler = wake.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var retirement = wake.WaitRetirementAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        wake.Signal();

        Assert.All(await Task.WhenAll(scheduler, retirement), value => Assert.True(value));
        Assert.False(await wake.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.False(await wake.WaitRetirementAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BurstsCoalesceOnePendingReceiptForEachIndependentConsumer()
    {
        using var wake = new CronJobWakeSignal();
        for (var index = 0; index < 100; index++) wake.Signal();

        Assert.True(await wake.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.True(await wake.WaitRetirementAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.False(await wake.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.False(await wake.WaitRetirementAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelledConsumerRetiresBeforeItsReplacementAndDoesNotConsumeTheOtherLane()
    {
        using var wake = new CronJobWakeSignal();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var removed = wake.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        await lifetime.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => removed);
        Assert.Equal(lifetime.Token, failure.CancellationToken);

        wake.Signal();

        Assert.True(await wake.WaitRetirementAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
        Assert.True(await wake.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DisposalRetiresBothLanesAfterAllActualWaitersHaveJoined()
    {
        using var wake = new CronJobWakeSignal();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var scheduler = wake.WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        var retirement = wake.WaitRetirementAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        await lifetime.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retirement);

        wake.Dispose();

        Assert.Throws<ObjectDisposedException>(() => wake.Signal());
        Assert.Throws<ObjectDisposedException>(() => { _ = wake.WaitAsync(TimeSpan.Zero, CancellationToken.None); });
        Assert.Throws<ObjectDisposedException>(() => { _ = wake.WaitRetirementAsync(TimeSpan.Zero, CancellationToken.None); });
    }

    [PostgreSqlFact]
    public Task HeldNativeRetirementDoesNotBlockAnotherJobsDeadlineOrDueAdmission() => WithFixtureAsync(async fixture =>
    {
        var retired = await fixture.SeedCompletedAsync(1);
        fixture.Runtime.SetOwner(fixture.Agent, retired.Conversation);
        fixture.Runtime.HoldClose = true;
        var running = await fixture.SeedScheduledAsync(running: true);
        var due = await fixture.SeedScheduledAsync(running: false);
        using var registration = fixture.Cancellations.Register(running.Run, CancellationToken.None);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = registration.Token.Register(() => cancelled.TrySetResult());
        await fixture.StartRetirementAsync();
        await fixture.Runtime.FirstClose.Task.WaitAsync(fixture.Deadline.Token);
        await fixture.StartSchedulerAsync();

        await cancelled.Task.WaitAsync(fixture.Deadline.Token);
        Assert.True(await fixture.RunWake.WaitAsync(TimeSpan.FromSeconds(10), fixture.Deadline.Token));
        Assert.False(fixture.Runtime.ReleaseClose.Task.IsCompleted);
        await using (var connection = await fixture.OpenAsync())
        await using (var proof = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM cron_job_runs WHERE run_id=@running
                    AND cancellation_requested_at IS NOT NULL AND timed_out_at IS NOT NULL),
                EXISTS(SELECT 1 FROM cron_job_runs cr JOIN runs r ON r.id=cr.run_id
                    WHERE cr.cron_job_id=@due AND r.status='queued');
            """, connection))
        {
            proof.Parameters.AddWithValue("running", running.Run);
            proof.Parameters.AddWithValue("due", due.Job);
            await using var reader = await proof.ExecuteReaderAsync(fixture.Deadline.Token);
            Assert.True(await reader.ReadAsync(fixture.Deadline.Token));
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
        }
        // The native wait must hold neither the global schedule gate nor the
        // captured job/conversation row locks from its initial database phase.
        await using (var connection = await fixture.OpenAsync())
        await using (var unlocked = new NpgsqlCommand("""
            UPDATE cron_jobs SET prompt=prompt WHERE id=@job;
            UPDATE conversations SET title=title WHERE id=@conversation;
            """, connection))
        {
            unlocked.Parameters.AddWithValue("job", retired.Job);
            unlocked.Parameters.AddWithValue("conversation", retired.Conversation);
            Assert.Equal(2, await unlocked.ExecuteNonQueryAsync(fixture.Deadline.Token));
        }
        fixture.Runtime.ReleaseClose.TrySetResult();
        await fixture.WaitForAsync(async () => !await fixture.JobExistsAsync(retired.Job));
        Assert.True(await fixture.JobExistsAsync(running.Job));
        Assert.True(await fixture.JobExistsAsync(due.Job));
    });

    // An old job whose run ended an hour ago keeps its result; one that finished days ago goes, although it comes later.
    [PostgreSqlFact]
    public Task AJobThatFinishedRecentlyIsKept() => WithFixtureAsync(async fixture =>
    {
        var recent = await fixture.SeedCompletedAsync(1);
        await fixture.ExecuteAsync("UPDATE cron_jobs SET created_at=now()-interval '30 days' WHERE id=@id", recent.Job);
        await fixture.ExecuteAsync("UPDATE runs SET completed_at=now()-interval '1 hour' WHERE id=@id", recent.Run);
        var old = await fixture.SeedCompletedAsync(1);
        await fixture.StartRetirementAsync();

        await fixture.WaitForAsync(async () => !await fixture.JobExistsAsync(old.Job));
        Assert.True(await fixture.JobExistsAsync(recent.Job));
    });

    [PostgreSqlFact]
    public Task FailedHeadDoesNotStarveMoreThanOneBatchAndWakeOrUtcChangesCannotEraseCooldown() => WithFixtureAsync(async fixture =>
    {
        // One job more than a sweep holds. Each retirement is a whole conversation deletion (about 0.1 s), so a small
        // batch crosses the same boundary that 257 deletions of the production batch did, without outlasting the
        // fixture deadline on a busy host.
        const int batch = 4;
        var first = await fixture.SeedCompletedAsync(batch + 1);
        fixture.Runtime.SetOwner(fixture.Agent, first.Conversation);
        await fixture.StartRetirementAsync(batch);
        await fixture.Clock.FirstDelay.Task.WaitAsync(fixture.Deadline.Token);

        Assert.Equal(1L, await fixture.JobCountAsync());
        Assert.True(await fixture.JobExistsAsync(first.Job));
        Assert.Equal(1, fixture.Runtime.CloseCalls);
        fixture.Clock.MoveUtc(TimeSpan.FromDays(1));
        for (var index = 0; index < 100; index++) fixture.CronWake.Signal();
        Assert.False(fixture.Clock.FirstDelay.Task.Result.Fired);
        Assert.Equal(1, fixture.Runtime.CloseCalls);

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        await fixture.Runtime.SecondClose.Task.WaitAsync(fixture.Deadline.Token);
        Assert.Equal(2, fixture.Runtime.CloseCalls);
        Assert.True(await fixture.JobExistsAsync(first.Job));
    });

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AutomaticRecoverySettlesOldOwnershipWhenNewInputOrMissingJobRemovesNormalEligibility(bool missingJob) => WithFixtureAsync(async fixture =>
    {
        var original = await fixture.SeedCompletedAsync(1);
        fixture.Runtime.SetOwner(fixture.Agent, original.Conversation);
        fixture.Runtime.AmbiguousClose = true;
        await fixture.StartRetirementAsync();
        await fixture.Clock.FirstDelay.Task.WaitAsync(fixture.Deadline.Token);
        var queued = Guid.NewGuid();
        await using (var connection = await fixture.OpenAsync())
        await using (var input = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status)
                SELECT @run,owner_user_id,conversation_id,'queued' FROM cron_jobs WHERE id=@job;
            INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                SELECT id,@run,owner_user_id,agent_id,conversation_id,clock_timestamp() FROM cron_jobs WHERE id=@job;
            """, connection))
        {
            input.Parameters.AddWithValue("run", queued);
            input.Parameters.AddWithValue("job", original.Job);
            Assert.Equal(2, await input.ExecuteNonQueryAsync(fixture.Deadline.Token));
        }
        if (missingJob)
        {
            await using var connection = await fixture.OpenAsync();
            await using var remove = new NpgsqlCommand("DELETE FROM cron_jobs WHERE id=@job", connection);
            remove.Parameters.AddWithValue("job", original.Job);
            Assert.Equal(1, await remove.ExecuteNonQueryAsync(fixture.Deadline.Token));
        }
        Assert.Null(await fixture.Store.RetireNextOneShotAsync(null,
            fixture.Clock.GetUtcNow().UtcDateTime, fixture.Deadline.Token));
        using (var blocked = await fixture.Settlement.ClaimAsync(fixture.ConnectionString,
                   fixture.RunWake.Signal, fixture.Deadline.Token))
            Assert.Null(blocked);

        fixture.Runtime.RemoveOwner(); // Later exact same-fence catalogue proof of old slot retirement.
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        RunExecutionSettlement.Execution? execution;
        while ((execution = await fixture.Settlement.ClaimAsync(fixture.ConnectionString,
                   fixture.RunWake.Signal, fixture.Deadline.Token)) is null)
            await Task.Yield();
        using (execution)
        {
            Assert.Equal(queued, execution.Claim.Id);
            Assert.Equal(original.Conversation, execution.Claim.ConversationId);
            Assert.Equal(!missingJob, await fixture.JobExistsAsync(original.Job));
            Assert.Equal(1, fixture.Runtime.CloseCalls); // Recovery did not close fresh targets or replay work.
            await using var connection = await fixture.OpenAsync();
            await using var history = new NpgsqlCommand("SELECT count(*) FROM runs WHERE conversation_id=@conversation", connection);
            history.Parameters.AddWithValue("conversation", original.Conversation);
            Assert.Equal(2L, await history.ExecuteScalarAsync(fixture.Deadline.Token));
        }
    });

    // A deadlock or a lost connection ended the scheduler, and with it the server and every active run. The commit of a deadline
    // may also have succeeded before the connection was lost: it is recorded once, so the retry must stop that run, whose
    // worker was never told.
    [PostgreSqlFact]
    public Task SchedulerRetriesATransientFailureAndStopsARunWhoseDeadlineWasRecorded() => WithFixtureAsync(async fixture =>
    {
        var running = await fixture.SeedScheduledAsync(running: true);
        var due = await fixture.SeedScheduledAsync(running: false);
        await fixture.ExecuteAsync("UPDATE cron_job_runs SET cancellation_requested_at=now(),timed_out_at=now() WHERE run_id=@id", running.Run);
        // Not due itself: a due job's active run is looked at anyway.
        await fixture.ExecuteAsync("UPDATE cron_jobs SET next_run_at=now()+interval '1 day' WHERE id=@id", running.Job);
        await fixture.FailFirstAsync("INSERT ON cron_job_runs");
        using var registration = fixture.Cancellations.Register(running.Run, CancellationToken.None);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = registration.Token.Register(() => stopped.TrySetResult());

        await fixture.FirstDelayAsync(await fixture.StartSchedulerAsync());
        Assert.False(stopped.Task.IsCompleted);
        Assert.Equal(0L, await fixture.CountAsync("SELECT count(*) FROM cron_job_runs WHERE cron_job_id=@id", due.Job));
        fixture.Clock.Advance(CronJobWorker.RetryInterval);

        await stopped.Task.WaitAsync(fixture.Deadline.Token);
        Assert.True(await fixture.RunWake.WaitAsync(TimeSpan.FromSeconds(10), fixture.Deadline.Token));
        Assert.Equal(1L, await fixture.CountAsync(
            "SELECT count(*) FROM cron_job_runs cr JOIN runs r ON r.id=cr.run_id WHERE cr.cron_job_id=@id AND r.status='queued'", due.Job));
    });

    // The failed job is passed over like any other failed attempt: the later one goes in the same pass, and it in the next.
    [PostgreSqlFact]
    public Task RetirementRetriesATransientFailureInItsNextPass() => WithFixtureAsync(async fixture =>
    {
        var first = await fixture.SeedCompletedAsync(2);
        await fixture.FailFirstAsync("DELETE ON conversations");

        await fixture.FirstDelayAsync(await fixture.StartRetirementAsync());
        Assert.Equal(1L, await fixture.JobCountAsync());
        Assert.True(await fixture.JobExistsAsync(first.Job));
        fixture.Clock.Advance(CronJobRetirementWorker.FallbackInterval);

        await fixture.WaitForAsync(async () => !await fixture.JobExistsAsync(first.Job));
    });

    [PostgreSqlTheory]
    [InlineData("scheduler")]
    [InlineData("retirement")]
    [InlineData("delivery")]
    public Task AWorkerThatCouldNotListItsOwnersListsThemAgain(string consumer) => WithFixtureAsync(async fixture =>
    {
        // Work for each of them, so that every listing has an owner to find.
        await fixture.SeedCompletedAsync(1);
        await fixture.ExecuteAsync("UPDATE cron_jobs SET deliver_to_origin=TRUE");
        await fixture.FailFirstOwnerListingAsync();
        var worker = consumer switch
        {
            "scheduler" => await fixture.StartSchedulerAsync(),
            "retirement" => await fixture.StartRetirementAsync(),
            _ => await fixture.StartDeliveryAsync()
        };
        await fixture.WaitForAsync(async () =>
        {
            if (worker.ExecuteTask!.IsCompleted) await worker.ExecuteTask;
            fixture.CronWake.Signal();
            fixture.Clock.Advance(CronJobRetirementWorker.FallbackInterval);
            return await fixture.CountAsync("SELECT last_value FROM first_failure WHERE @id=@id", Guid.Empty) >= 2;
        });
    });

    // Removing a job deletes its conversation's wakes and queued channel messages by cascade: the wakes as they were written, a
    // message with its run. It locks them in their tables' lock orders first, as every other deletion does.
    [PostgreSqlTheory]
    [InlineData("conversation_wakes", """
        INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
            SELECT @id,owner_user_id,id,'runtime',gen_random_uuid(),'Wake',now()+make_interval(hours => @rank) FROM conversations WHERE id=@conversation
        """)]
    [InlineData("channel_outbox", """
        WITH run AS (INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,completed_at)
            SELECT gen_random_uuid(),owner_user_id,id,'succeeded',now()-make_interval(hours => @rank),now() FROM conversations WHERE id=@conversation RETURNING id)
        INSERT INTO channel_outbox(id,owner_user_id,account_id,binding_id,source_cron_run_id,conversation_kind,native_scope_id,native_conversation_id,content)
            SELECT @id,b.owner_user_id,b.account_id,b.id,run.id,'group','server','ops','Result' FROM channel_bindings b, run
        """)]
    public Task RemovingAJobLocksWhatGoesWithItInLockOrder(string table, string insert) => WithFixtureAsync(async fixture =>
    {
        var job = await fixture.SeedScheduledAsync(running: false);
        await fixture.ExecuteAsync("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title) SELECT gen_random_uuid(),owner_user_id,agent_id,'Ops' FROM cron_jobs WHERE id=@id;
            INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,authentication_state,authentication_display_name,enabled)
                SELECT gen_random_uuid(),owner_user_id,'Cloak','cloak','{}'::jsonb,'authenticated','bot',TRUE FROM cron_jobs WHERE id=@id;
            INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,display_name,conversation_kind,native_scope_id,native_conversation_id,channel_mode)
                SELECT gen_random_uuid(),j.owner_user_id,a.id,j.agent_id,c.id,'Ops','group','server','ops','text'
                FROM cron_jobs j JOIN conversations c ON c.agent_id=j.agent_id AND c.title='Ops', channel_accounts a WHERE j.id=@id;
            """, job.Job);
        // Written last to first: the cascade alone would take them in the opposite order.
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray();
        await using (var connection = await fixture.OpenAsync())
            for (var index = ids.Length - 1; index >= 0; index--)
            {
                await using var row = new NpgsqlCommand(insert, connection);
                row.Parameters.AddWithValue("id", ids[index]);
                row.Parameters.AddWithValue("conversation", job.Conversation);
                row.Parameters.AddWithValue("rank", index);
                Assert.Equal(1, await row.ExecuteNonQueryAsync(fixture.Deadline.Token));
            }

        await LockOrderAssertions.WaitsInLockOrderAsync(fixture.ConnectionString, table, ids, settled: null, async () =>
            Assert.Equal(CronMutationStatus.Succeeded, await fixture.DeleteAsync(job.Job)), column: "id");
    });

    private static async Task WithFixtureAsync(Func<Fixture, Task> body)
    {
        var fixture = await Fixture.CreateAsync();
        Exception? primary = null;
        try { await body(fixture); }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            try { await fixture.DisposeAsync(); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Cron retirement test and owned fixture cleanup failed.", primary, cleanup); }
        }
    }

    private sealed record Seed(Guid Job, Guid Conversation, Guid Run);

    private sealed class ControlledRuntime : IExecRuntime
    {
        private readonly IExecRuntime noAdmission = new NoopExecRuntime();
        private readonly object gate = new();
        private PlaywrightOwnershipSlot? owner;
        private int closeCalls;
        internal bool HoldClose;
        internal bool AmbiguousClose;
        internal int CloseCalls => Volatile.Read(ref closeCalls);
        internal TaskCompletionSource FirstClose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondClose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseClose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExecFileFence? FileExecutionFence => noAdmission.FileExecutionFence;

        internal void SetOwner(Guid agent, Guid conversation)
        {
            lock (gate) owner = new(agent, conversation, "", 1, 1,
                true, true, false, false, false, false, false, false, false);
        }
        internal void RemoveOwner() { lock (gate) owner = null; }

        public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (gate) return Task.FromResult(new PlaywrightOwnershipCatalog(FileExecutionFence!,
                owner is null ? [] : [owner]));
        }

        public async Task<PlaywrightScopeCloseResult> ClosePlaywrightSessionsAsync(Guid agent, Guid? conversation,
            PlaywrightOwnershipCatalog expected, CancellationToken token)
        {
            PlaywrightOwnershipSlot? captured;
            lock (gate) captured = owner;
            Assert.NotNull(captured);
            Assert.Equal(agent, captured.AgentId);
            Assert.Equal(conversation, captured.ConversationId);
            Assert.Equal(FileExecutionFence!, expected.Fence);
            Assert.Equal(captured, Assert.Single(expected.Owners));
            var count = Interlocked.Increment(ref closeCalls);
            FirstClose.TrySetResult();
            if (count == 2) SecondClose.TrySetResult();
            if (AmbiguousClose)
                return new(false, false, 1, true, "Controlled admitted close whose physical outcome is not yet confirmed.");
            if (!HoldClose)
                return new(false, false, 1, false, "Controlled no-admission receipt; no native action occurred.");
            await ReleaseClose.Task.WaitAsync(token);
            lock (gate) owner = null;
            return new(true, true, 1, true);
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid run, string command, TimeSpan timeout,
            Guid execution, CancellationToken token, int maximumOutputBytes = ExecTool.MaxOutputBytes) => noAdmission.ExecuteAsync(root, run, command, timeout, execution, token);
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid run, ExecInteractiveTool.Arguments args,
            int? limit, CancellationToken token) => noAdmission.ExecuteInteractiveAsync(root, run, args, limit, token);
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agent, Guid run, Guid conversation,
            PlaywrightPageTool.Arguments args, CancellationToken token) => noAdmission.ExecutePlaywrightAsync(agent, run, conversation, args, token);
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agent, Guid run, Guid session, long offset,
            int seconds, CancellationToken token) => noAdmission.ReadInteractiveAsync(agent, run, session, offset, seconds, token);
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agent, Guid run,
            CancellationToken token) => noAdmission.ListInteractiveSessionsAsync(agent, run, token);
        public Task CloseInteractiveSessionsAsync(Guid agent, Guid run, CancellationToken token) =>
            noAdmission.CloseInteractiveSessionsAsync(agent, run, token);
        public Task CloseAllInteractiveSessionsAsync(CancellationToken token) => noAdmission.CloseAllInteractiveSessionsAsync(token);
    }

    private sealed class ControlledClock : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset utc = DateTimeOffset.UtcNow.AddHours(1);
        private long timestamp;
        private DelayTimer? timer;
        internal TaskCompletionSource<DelayTimer> FirstDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() { lock (gate) return utc; }
        public override long GetTimestamp() { lock (gate) return timestamp; }
        internal void MoveUtc(TimeSpan amount) { lock (gate) utc += amount; }
        internal void Advance(TimeSpan amount)
        {
            DelayTimer? current;
            long now;
            lock (gate)
            {
                utc += amount;
                timestamp = checked(timestamp + amount.Ticks);
                now = timestamp;
                current = timer;
            }
            current?.Tick(now);
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Contains(dueTime, new[] { CronJobRetirementWorker.FallbackInterval, CronJobWorker.RetryInterval });
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            DelayTimer created;
            lock (gate) timer = created = new(this, callback, state, checked(timestamp + dueTime.Ticks));
            FirstDelay.TrySetResult(created);
            return created;
        }

        internal sealed class DelayTimer(ControlledClock owner, TimerCallback callback, object? state, long dueAt) : ITimer
        {
            private long due = dueAt;
            private int disposed;
            private int fired;
            internal bool Fired => Volatile.Read(ref fired) != 0;
            internal void Tick(long now)
            {
                lock (owner.gate)
                {
                    if (Volatile.Read(ref disposed) != 0 || fired != 0 || now < due) return;
                    Volatile.Write(ref fired, 1);
                }
                callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (owner.gate)
                {
                    if (Volatile.Read(ref disposed) != 0) return false;
                    due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : checked(owner.timestamp + dueTime.Ticks);
                    fired = 0;
                    return true;
                }
            }
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Fixture(string administrativeConnection, string schema,
        string connectionString, IConfiguration configuration, CurrentUser owner) : IAsyncDisposable
    {
        private readonly List<BackgroundService> workers = [];
        internal Guid Agent { get; } = Guid.NewGuid();
        internal ControlledClock Clock { get; } = new();
        internal ControlledRuntime Runtime { get; } = new();
        internal CronJobWakeSignal CronWake { get; } = new();
        internal RunWorkerWakeSignal RunWake { get; } = new();
        internal RunCancellationCoordinator Cancellations { get; } = new();
        private readonly AssistantDeltaBroadcaster broadcaster = new();
        private readonly DatabaseInitializationReadiness readiness = new();
        internal RunExecutionSettlement Settlement { get; } = new();
        internal string ConnectionString => connectionString;
        internal CancellationTokenSource Deadline { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private CronJobStore store = null!;
        internal CronJobStore Store => store;

        internal static async Task<Fixture> CreateAsync()
        {
            var administrative = PostgreSqlFactAttribute.ConnectionString!;
            var schema = $"harness_cron_retirement_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(administrative))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection);
                await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            Fixture? fixture = null;
            try
            {
                // Pooled: a sweep retires 256 jobs, and an unpooled connection per statement made that alone outlast the
                // fixture deadline. Disposal clears the pool before dropping the schema.
                var cs = new NpgsqlConnectionStringBuilder(administrative)
                { SearchPath = $"{schema},public" }.ConnectionString;
                var configuration = PostgresTestSupport.Configuration(cs, $"cron-retirement-{Guid.NewGuid():N}", "Cron retirement");
                var owner = await TestDatabase.InitializeAsync(configuration, TestContext.Current.CancellationToken);
                fixture = new(administrative, schema, cs, configuration, owner);
                fixture.Deadline.CancelAfter(TimeSpan.FromSeconds(60));
                fixture.store = new(configuration, new ConversationDeletionSettlement(configuration,
                    fixture.Settlement, new TestOwnerRuntimes(fixture.Runtime), fixture.RunWake, NullLogger<ConversationDeletionSettlement>.Instance));
                await using var connection = await fixture.OpenAsync();
                await using var agent = new NpgsqlCommand("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Retirement','');
                    """, connection);
                agent.Parameters.AddWithValue("agent", fixture.Agent);
                agent.Parameters.AddWithValue("owner", owner.Id);
                await agent.ExecuteNonQueryAsync(fixture.Deadline.Token);
                fixture.readiness.MarkReady();
                return fixture;
            }
            catch (Exception primary)
            {
                try
                {
                    if (fixture is not null) await fixture.DisposeAsync();
                    else
                    {
                        await using var connection = new NpgsqlConnection(administrative);
                        await connection.OpenAsync();
                        await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
                        await drop.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException("Cron fixture initialization and cleanup failed.", primary, cleanup); }
                throw;
            }
        }

        internal async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(connectionString);
            try { await connection.OpenAsync(Deadline.Token); return connection; }
            catch { await connection.DisposeAsync(); throw; }
        }

        internal async Task<Seed> SeedCompletedAsync(int count)
        {
            await using var connection = await OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(Deadline.Token);
            await using (var seed = new NpgsqlCommand("""
                CREATE TEMP TABLE retirement_seed(ordinal integer,job uuid,conversation uuid,run uuid) ON COMMIT DROP;
                INSERT INTO retirement_seed SELECT ordinal,gen_random_uuid(),gen_random_uuid(),gen_random_uuid()
                    FROM generate_series(0,@count-1) ordinal;
                INSERT INTO conversations(id,owner_user_id,agent_id,title)
                    SELECT conversation,@owner,@agent,'Retirement' FROM retirement_seed;
                INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at,completed_at)
                    SELECT run,@owner,conversation,'succeeded',@created,@created,@created FROM retirement_seed;
                INSERT INTO cron_jobs(id,owner_user_id,agent_id,conversation_id,prompt,interval_seconds,
                    max_run_duration_seconds,isolated,one_shot,one_shot_run_id,
                    next_run_at,created_at,updated_at)
                    SELECT job,@owner,@agent,conversation,'Done',60,60,false,true,run,@created,
                        @created+CASE WHEN ordinal=0 THEN interval '0' ELSE interval '1 microsecond' END,
                        @created+CASE WHEN ordinal=0 THEN interval '0' ELSE interval '1 microsecond' END
                    FROM retirement_seed;
                INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for,created_at)
                    SELECT job,run,@owner,@agent,conversation,@created,@created FROM retirement_seed;
                """, connection, transaction))
            {
                seed.Parameters.AddWithValue("count", count);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("agent", Agent);
                seed.Parameters.AddWithValue("created", DateTime.UtcNow.AddDays(-CronJobStore.FinishedOneShotDays - 1));
                await seed.ExecuteNonQueryAsync(Deadline.Token);
            }
            Seed first;
            await using (var read = new NpgsqlCommand("SELECT job,conversation,run FROM retirement_seed WHERE ordinal=0", connection, transaction))
            await using (var reader = await read.ExecuteReaderAsync(Deadline.Token))
            {
                Assert.True(await reader.ReadAsync(Deadline.Token));
                first = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
            }
            await transaction.CommitAsync(Deadline.Token);
            return first;
        }

        internal async Task<Seed> SeedScheduledAsync(bool running)
        {
            var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(owner.Id, Deadline.Token);
            Assert.NotNull(provider);
            var created = await store.CreateAsync(owner.Id, Agent,
                new("Still authorized", 60, 60, false, false, provider, provider.Model, null),
                Clock.GetUtcNow().UtcDateTime.AddMinutes(-2), Deadline.Token);
            Assert.Equal(CronMutationStatus.Succeeded, created.Status);
            await using var connection = await OpenAsync();
            Guid conversation;
            await using (var lookup = new NpgsqlCommand("SELECT conversation_id FROM cron_jobs WHERE id=@id", connection))
            {
                lookup.Parameters.AddWithValue("id", created.Job!.Id);
                conversation = Assert.IsType<Guid>(await lookup.ExecuteScalarAsync(Deadline.Token));
            }
            var run = Guid.NewGuid();
            if (running)
            {
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at)
                        VALUES(@run,@owner,@conversation,'running',@started,@started);
                    INSERT INTO cron_job_runs(cron_job_id,run_id,owner_user_id,agent_id,conversation_id,scheduled_for)
                        VALUES(@job,@run,@owner,@agent,@conversation,@started);
                    """, connection);
                seed.Parameters.AddWithValue("run", run); seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation); seed.Parameters.AddWithValue("job", created.Job!.Id);
                seed.Parameters.AddWithValue("agent", Agent); seed.Parameters.AddWithValue("started", Clock.GetUtcNow().UtcDateTime.AddSeconds(-61));
                await seed.ExecuteNonQueryAsync(Deadline.Token);
            }
            return new(created.Job!.Id, conversation, run);
        }

        internal async Task<BackgroundService> StartRetirementAsync(int actionsPerSweep = CronJobRetirementWorker.MaximumActionsPerSweep)
        {
            var worker = new CronJobRetirementWorker(store, CronWake, readiness, Clock, NullLogger<CronJobRetirementWorker>.Instance)
            { ActionsPerSweep = actionsPerSweep };
            return await StartAsync(worker);
        }

        internal Task<BackgroundService> StartSchedulerAsync() => StartAsync(new CronJobWorker(store, Heartbeats(), CronWake, RunWake, Cancellations, broadcaster,
            readiness, Clock, NullLogger<CronJobWorker>.Instance));

        private HeartbeatAdmission Heartbeats()
        {
            var http = new TensorFoldServerStatsTests.Handler(_ => new(System.Net.HttpStatusCode.ServiceUnavailable));
            var stats = new TensorFoldServerStatsReader(http, NullLogger<TensorFoldServerStatsReader>.Instance);
            return new(configuration, new ProviderRegistryStore(configuration),
                new(configuration, stats, new(new OpenAiCompatibleContextService(http)), new(http), RunWake, NullLogger<RunProviderPlaces>.Instance),
                new(stats, NullLogger<BackgroundProviderLoadGate>.Instance), NullLogger<HeartbeatAdmission>.Instance);
        }

        internal Task<BackgroundService> StartDeliveryAsync() => StartAsync(new CronDeliveryWorker(new CronDelivery(configuration), CronWake,
            readiness, NullLogger<CronDeliveryWorker>.Instance));

        private async Task<BackgroundService> StartAsync(BackgroundService worker)
        {
            workers.Add(worker);
            await worker.StartAsync(CancellationToken.None);
            return worker;
        }

        // The worker waits on the clock; one that ended instead fails the test with its failure.
        internal async Task FirstDelayAsync(BackgroundService worker) =>
            await await Task.WhenAny(Clock.FirstDelay.Task, worker.ExecuteTask!).WaitAsync(Deadline.Token);

        internal Task<CronMutationStatus> DeleteAsync(Guid job) => store.DeleteAsync(owner.Id, job, Deadline.Token);

        // The first such row fails as a deadlock's victim; the sequence survives its rollback.
        internal Task FailFirstAsync(string change) => ExecuteAsync($"""
            {FirstFailureSql}
            CREATE FUNCTION fail_first() RETURNS trigger LANGUAGE plpgsql AS $body$ BEGIN
                PERFORM first_failure();
                IF TG_OP='DELETE' THEN RETURN OLD; END IF;
                RETURN NEW; END $body$;
            CREATE TRIGGER fail_first BEFORE {change} FOR EACH ROW EXECUTE FUNCTION fail_first();
            """);

        internal Task FailFirstOwnerListingAsync() => ExecuteAsync($"""
            {FirstFailureSql}
            ALTER TABLE users RENAME TO listed_users;
            CREATE VIEW users AS SELECT * FROM listed_users WHERE first_failure();
            GRANT SELECT,UPDATE ON users TO PUBLIC;
            """);

        private const string FirstFailureSql = """
            CREATE SEQUENCE first_failure;
            GRANT USAGE ON SEQUENCE first_failure TO PUBLIC;
            CREATE FUNCTION first_failure() RETURNS boolean LANGUAGE plpgsql AS $body$ BEGIN
                IF nextval('first_failure')=1 THEN RAISE EXCEPTION 'deadlock detected' USING ERRCODE='40P01'; END IF;
                RETURN true; END $body$;
            """;

        internal async Task ExecuteAsync(string sql, Guid id = default)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            if (id != default) command.Parameters.AddWithValue("id", id);
            await command.ExecuteNonQueryAsync(Deadline.Token);
        }

        internal async Task<long> CountAsync(string sql, Guid id)
        {
            await using var connection = await OpenAsync();
            await using var query = new NpgsqlCommand(sql, connection);
            query.Parameters.AddWithValue("id", id);
            return (long)(await query.ExecuteScalarAsync(Deadline.Token))!;
        }

        internal async Task<bool> JobExistsAsync(Guid job)
        {
            await using var connection = await OpenAsync();
            await using var query = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM cron_jobs WHERE id=@job)", connection);
            query.Parameters.AddWithValue("job", job);
            return (bool)(await query.ExecuteScalarAsync(Deadline.Token))!;
        }

        internal async Task<long> JobCountAsync()
        {
            await using var connection = await OpenAsync();
            await using var query = new NpgsqlCommand("SELECT count(*) FROM cron_jobs WHERE owner_user_id=@owner", connection);
            query.Parameters.AddWithValue("owner", owner.Id);
            return (long)(await query.ExecuteScalarAsync(Deadline.Token))!;
        }

        internal async Task WaitForAsync(Func<Task<bool>> predicate)
        {
            while (!await predicate()) { Deadline.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
        }

        public async ValueTask DisposeAsync()
        {
            Runtime.ReleaseClose.TrySetResult();
            var failures = new List<Exception>();
            foreach (var worker in workers.AsEnumerable().Reverse())
            {
                try { await worker.StopAsync(CancellationToken.None); }
                catch (Exception failure) { failures.Add(failure); }
                if (worker.ExecuteTask is { } execution)
                    try { await execution; }
                    catch (Exception failure)
                    { if (!failures.Any(existing => ReferenceEquals(existing, failure))) failures.Add(failure); }
                try { worker.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            foreach (var resource in new IDisposable[] { CronWake, RunWake, Cancellations, broadcaster, Deadline })
                try { resource.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
            try
            {
                await using (var pooled = new NpgsqlConnection(connectionString)) NpgsqlConnection.ClearPool(pooled);
                await using var connection = new NpgsqlConnection(administrativeConnection);
                await connection.OpenAsync();
                await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count != 0) throw new AggregateException("Cron retirement fixture resources failed to retire.", failures);
        }
    }
}
