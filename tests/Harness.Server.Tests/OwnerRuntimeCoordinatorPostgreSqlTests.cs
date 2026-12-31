using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// One owner, one Pod: admission, capacity, idle stop, drain races and proof of termination (spec 13, AC34-AC42).
// Kubernetes and the two components are test doubles; the lifecycle rows are real.
// A schema of its own: every coordinator's pass visits every owner's row, so one in the shared schema would retire generations other
// classes' coordinators are running (and capacity counts them), and this class clears the table.
public sealed class OwnerRuntimeCoordinatorPostgreSqlTests(PrivatePostgresSchema schema) : IClassFixture<PrivatePostgresSchema>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string ConnectionString => schema.ConnectionString;

    internal sealed class FakePods : IOwnerPodApi
    {
        internal readonly Dictionary<string, OwnerPodObservation> Pods = new();
        internal int Creates;
        internal int SignInCreates;
        internal readonly List<string> Deletes = [];
        internal readonly List<(Guid Owner, IReadOnlyList<string> Ranges)> Policies = [];
        internal bool AllRunningOnCreate = true;
        internal bool ExitOneComponentOnCreate;
        internal TaskCompletionSource? CreateGate;
        /// <summary>Set once a generation Pod has been created.</summary>
        internal TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<Guid> PoliciesDeleted = [];
        internal bool FailPolicy;
        // The API is down for this Pod, or its delete fails, or the delete is accepted and the Pod takes its time.
        internal string? UnreachablePod;
        // The API accepts a request about this Pod and never answers, so the client's own request limit ends it.
        internal string? UnansweredPod;
        internal int FailDeletes;
        // A delete accepted while this is set leaves the Pod terminating, as the API does, until this is cleared: then it is gone, with no second delete.
        internal bool DeletesLinger;
        private readonly HashSet<string> _terminating = [];

        private void Settle()
        {
            if (DeletesLinger) return;
            foreach (var name in _terminating) Pods.Remove(name);
            _terminating.Clear();
        }

        public async Task<string> CreatePodAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Creates);
            if (CreateGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            var name = OwnerRuntimeSettings.PodName(owner, generation);
            var uid = Guid.NewGuid().ToString();
            lock (Pods) Pods[name] = new(name, uid, owner, generation, "Running", false, AllRunningOnCreate, null, AnyTerminated: ExitOneComponentOnCreate);
            Created.TrySetResult();
            return uid;
        }
        public Task<string> CreateSignInPodAsync(Guid owner, Guid signIn, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SignInCreates);
            var name = OwnerRuntimeSettings.SignInPodName(owner, signIn);
            var uid = Guid.NewGuid().ToString();
            lock (Pods) Pods[name] = new(name, uid, owner, signIn, "Running", false, AllRunningOnCreate, null, OwnerPodTemplate.RoleSignIn);
            return Task.FromResult(uid);
        }
        public Task<OwnerPodObservation?> GetPodAsync(string name, CancellationToken cancellationToken)
        {
            if (name == UnreachablePod) throw new HttpRequestException("API unavailable");
            if (name == UnansweredPod) throw new TaskCanceledException();
            lock (Pods)
            {
                Settle();
                return Task.FromResult(Pods.GetValueOrDefault(name));
            }
        }
        public Task<IReadOnlyList<OwnerPodObservation>> ListPodsAsync(CancellationToken cancellationToken)
        {
            lock (Pods)
            {
                Settle();
                return Task.FromResult<IReadOnlyList<OwnerPodObservation>>(Pods.Values.ToArray());
            }
        }
        public Task DeletePodAsync(string name, string uid, CancellationToken cancellationToken)
        {
            if (FailDeletes > 0 && Interlocked.Decrement(ref FailDeletes) >= 0) throw new HttpRequestException("API unavailable");
            lock (Pods)
            {
                Deletes.Add(name);
                if (Pods.TryGetValue(name, out var pod) && pod.Uid == uid)
                    if (DeletesLinger) _terminating.Add(name);
                    else Pods.Remove(name);
            }
            return Task.CompletedTask;
        }
        public Task ApplyNetworkAllowlistAsync(Guid owner, IReadOnlyList<string> ranges, CancellationToken cancellationToken)
        {
            if (FailPolicy) throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NetworkPolicy, "Cilium refused it.");
            lock (Policies) Policies.Add((owner, ranges));
            return Task.CompletedTask;
        }
        public Task DeleteNetworkAllowlistAsync(Guid owner, CancellationToken cancellationToken)
        {
            lock (PoliciesDeleted) PoliciesDeleted.Add(owner);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRuntime : NoopExecRuntimeBase
    {
        internal ExecLiveWork Work { get; set; } = new(0, 0, 0);
        public override Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken) => Task.FromResult(Work);
        internal ExecFileRuntimeState? Tracking { get; set; }
        internal bool FailTracking { get; set; }
        public override Task<ExecFileRuntimeState?> GetFileExecutionStateAsync(CancellationToken cancellationToken) =>
            FailTracking ? Task.FromException<ExecFileRuntimeState?>(new TimeoutException("No answer.")) : Task.FromResult(Tracking);
    }

    internal sealed class FakeNative : UnusedNativeWorker, IDisposable
    {
        internal int Disposals;
        public void Dispose() => Interlocked.Increment(ref Disposals);
        internal NativeWorkerState State { get; set; } = new(0, 0, 0, false);
        internal bool HostsRetired { get; set; }
        internal int Fences;
        internal List<long?> Releases { get; } = [];
        internal Exception? FenceFailure { get; set; }
        public override Task<NativeAuthScope> FenceExternalSignInAsync(NativeCall call, CancellationToken cancellationToken)
        {
            Fences++;
            return FenceFailure is null ? Task.FromResult(new NativeAuthScope(7, false)) : Task.FromException<NativeAuthScope>(FenceFailure);
        }
        public override Task<NativeAuthScope> ReleaseExternalSignInFenceAsync(NativeCall call, CancellationToken cancellationToken)
        {
            Releases.Add(call.AuthGeneration);
            return Task.FromResult(new NativeAuthScope(call.AuthGeneration, false));
        }
        public override Task<NativeWorkerState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(State);
        public override Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken)
        {
            HostsRetired = true;
            return Task.FromResult(new NativeSettlement(!State.HasLiveWork, State.HasLiveWork));
        }
        public override Task AbandonLoginsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeConnector : IOwnerRuntimeConnector
    {
        internal FakeRuntime Runtime { get; } = new();
        internal FakeNative Native { get; } = new();
        internal FakeNative SignInNative { get; } = new();
        internal bool FailSignInConnect { get; set; }
        public Task<INativeWorkerClient> ConnectSignInAsync(Guid owner, Guid signIn, string podUid, CancellationToken cancellationToken) =>
            FailSignInConnect
                ? throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "no")
                : Task.FromResult<INativeWorkerClient>(SignInNative);
        // What a real Pod gives once it is gone: both sockets refuse. A test keeps them answering to model a process outliving its API object.
        internal bool ComponentsGone { get; set; } = true;
        internal bool FailConnect { get; set; }
        // This owner's Pod accepts the connection and never answers, as a frozen process would.
        internal Guid? UnansweringOwner { get; set; }
        public async Task<OwnerRuntimeConnection> ConnectAsync(Guid owner, Guid generation, string podUid, CancellationToken cancellationToken)
        {
            if (owner == UnansweringOwner) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return FailConnect
                ? throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed, "no")
                : new OwnerRuntimeConnection(Runtime, Native);
        }
        public Task<bool> BothComponentsGoneAsync(Guid owner, Guid generation, CancellationToken cancellationToken) => Task.FromResult(ComponentsGone);
    }

    /// <summary>
    /// The real coordinator over real files and PostgreSQL, for a test of work arriving from a real worker. Only the Pod is a
    /// stand-in, running what it is given in this process; both sockets refuse once it is gone. Idle after a moment, so a pass decides at once.
    /// </summary>
    internal sealed class WorkRig : IAsyncDisposable
    {
        private sealed class Connector(IExecRuntime execution, FakeNative native) : IOwnerRuntimeConnector
        {
            public Task<OwnerRuntimeConnection> ConnectAsync(Guid owner, Guid generation, string podUid, CancellationToken cancellationToken) =>
                Task.FromResult(new OwnerRuntimeConnection(execution, native));
            public Task<bool> BothComponentsGoneAsync(Guid owner, Guid generation, CancellationToken cancellationToken) => Task.FromResult(true);
        }

        private readonly string _root = Directory.CreateTempSubdirectory("harness-owner-work").FullName;
        internal FakePods Pods { get; } = new();
        internal OwnerRuntimeCoordinator Coordinator { get; }
        internal OwnerRuntimeStore Store { get; }

        internal WorkRig(string connectionString, IExecRuntime execution)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
            foreach (var directory in new[] { "workspaces/users", "native", "control" }) Directory.CreateDirectory(Path.Combine(_root, directory));
            File.WriteAllText(Path.Combine(_root, "workspaces", OwnerRuntimeSettings.BackingMarkerName), "");
            File.WriteAllText(Path.Combine(_root, "native", OwnerRuntimeSettings.BackingMarkerName), "");
            var settings = new OwnerRuntimeSettings("harness-execution", "node", "exec:1", "native:1", "/h/w", "/h/n", "/run/hc", "/h/t",
                Path.Combine(_root, "workspaces"), Path.Combine(_root, "native"), Path.Combine(_root, "control"), 8,
                TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
            Store = new OwnerRuntimeStore(configuration);
            Coordinator = new OwnerRuntimeCoordinator(settings, Store, new OwnerRuntimeFiles(settings), Pods, new Connector(execution, new FakeNative()), [],
                configuration, TimeProvider.System, NullLogger<OwnerRuntimeCoordinator>.Instance);
        }

        /// <summary>Starts the coordinator; unless told otherwise, returns once startup reconciliation has finished.</summary>
        internal async Task StartAsync(bool reconciled = true)
        {
            await Coordinator.StartAsync(CancellationToken.None);
            if (reconciled) await Coordinator.StartupReconciled.WaitAsync(TimeSpan.FromSeconds(30));
        }

        /// <summary>One idle review, past the idle timeout.</summary>
        internal async Task ReviewAsync()
        {
            await Task.Delay(10);
            await Coordinator.ReconcileOnceAsync(CancellationToken.None);
        }

        internal async Task<string?> StateAsync(Guid owner) => (await Store.GetAsync(owner, CancellationToken.None))?.State;

        public async ValueTask DisposeAsync()
        {
            await Coordinator.StopAsync(CancellationToken.None);
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        internal void Advance(TimeSpan by) => _offset += by;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required string Root { get; init; }
        internal required OwnerRuntimeCoordinator Coordinator { get; init; }
        internal required OwnerRuntimeStore Store { get; init; }
        internal required FakePods Pods { get; init; }
        internal required FakeConnector Connector { get; init; }
        internal required Clock Time { get; init; }
        internal required OwnerRuntimeSettings Settings { get; init; }
        internal required string ConnectionString { get; init; }
        internal List<Guid> Owners { get; } = [];

        internal async Task<Guid> OwnerAsync()
        {
            var user = await TestDatabase.ProvisionAsync(ConnectionString, "rt-" + Guid.NewGuid(), "Owner");
            Owners.Add(user.Id);
            return user.Id;
        }

        public async ValueTask DisposeAsync()
        {
            // Its reconciliation loop must not outlive the test: with its own clock (often advanced) it would review the
            // next test's rows in this schema, and settle a start that test is watching as abandoned.
            await Coordinator.StopAsync(CancellationToken.None);
            Coordinator.Dispose();
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var clean = new NpgsqlCommand("DELETE FROM user_execution_runtimes WHERE owner_user_id=ANY(@ids)", connection);
            clean.Parameters.AddWithValue("ids", Owners.ToArray());
            await clean.ExecuteNonQueryAsync();
            await PostgresTestSupport.DeleteUsers(ConnectionString, Owners.ToArray());
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class RecordingRecovery : IOwnerRuntimeRecovery
    {
        internal List<(string Event, Guid Owner, Guid Generation)> Calls { get; } = [];
        internal Exception? FailReady { get; set; }
        public Task OnGenerationReadyAsync(Guid owner, Guid generation, IExecRuntime runtime, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add(("ready", owner, generation));
            return FailReady is null ? Task.CompletedTask : Task.FromException(FailReady);
        }
        internal Action? Stopping { get; set; }
        public Task OnGenerationStoppedAsync(Guid owner, Guid generation, CancellationToken cancellationToken)
        {
            Stopping?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            lock (Calls) Calls.Add(("stopped", owner, generation));
            return Task.CompletedTask;
        }
    }

    private async Task<Fixture> StartAsync(int maximumActivePods = 2, IOwnerRuntimeRecovery? recovery = null,
        RunExecutionSettlement? settlement = null)
    {
        var cs = ConnectionString;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = cs,
            ["LlamaCpp:BaseUrl"] = "http://provider.invalid/",
            ["LlamaCpp:Model"] = "test-model",
            ["Embeddings:BaseUrl"] = "http://provider.invalid/",
            ["Embeddings:Model"] = "test-embedding-model",
            ["Embeddings:Dimensions"] = "3"
        }).Build();
        await TestDatabase.EnsureMigratedAsync(configuration);
        // An earlier test's rows; capacity counts only this instance's real state.
        await using (var connection = new NpgsqlConnection(cs))
        {
            await connection.OpenAsync();
            await using var clear = new NpgsqlCommand("DELETE FROM user_execution_runtimes", connection);
            await clear.ExecuteNonQueryAsync();
        }
        var root = Directory.CreateTempSubdirectory("harness-owner-runtime").FullName;
        foreach (var directory in new[] { "workspaces/users", "native", "control" }) Directory.CreateDirectory(Path.Combine(root, directory));
        File.WriteAllText(Path.Combine(root, "workspaces", OwnerRuntimeSettings.BackingMarkerName), "");
        File.WriteAllText(Path.Combine(root, "native", OwnerRuntimeSettings.BackingMarkerName), "");
        var settings = new OwnerRuntimeSettings("harness-execution", "node", "exec:1", "native:1", "/h/w", "/h/n", "/run/hc", "/h/t",
            Path.Combine(root, "workspaces"), Path.Combine(root, "native"), Path.Combine(root, "control"), maximumActivePods,
            TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60));
        var store = new OwnerRuntimeStore(configuration);
        var pods = new FakePods();
        var connector = new FakeConnector();
        var time = new Clock();
        var coordinator = new OwnerRuntimeCoordinator(settings, store, new OwnerRuntimeFiles(settings), pods, connector, recovery is null ? [] : [recovery], configuration, time,
            NullLogger<OwnerRuntimeCoordinator>.Instance, settlement: settlement);
        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StartupReconciled.WaitAsync(TimeSpan.FromSeconds(30));
        return new Fixture { Root = root, Coordinator = coordinator, Store = store, Pods = pods, Connector = connector, Time = time, Settings = settings, ConnectionString = cs };
    }

    // AC41: a generation is recovered before anything is admitted to it, and a failure admits nothing.
    [PostgreSqlFact]
    public async Task AC96_ARestoredRowIsNotAdoptedEvenThoughItsPodIsStillRunning()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token)) { }
        var row = (await fixture.Store.GetAsync(owner, Token))!;
        // What scripts/restore-fence.sql leaves, with a Pod still alive from after the backup.
        await fixture.Store.TransitionAsync(owner, row.Generation!.Value, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Unavailable, null, "database_restored", null, Token);
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build(),
            fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        await restarted.ReconcileAtStartupAsync(Token);

        Assert.Null(restarted.TryRunning(owner));
        Assert.Contains(row.PodName, fixture.Pods.Deletes);
    }

    [PostgreSqlFact]
    public async Task APromptStopIsWhatLetsPurgeRetireANativeHomeAndSweepsOnlyEverRunStopped()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token)) { }
        var session = Path.Combine(fixture.Settings.ServerNativeHome(owner), "codex/sessions/2026/01/01/rollout.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(session)!);
        await File.WriteAllTextAsync(session, "x", Token);
        File.SetLastWriteTimeUtc(session, DateTime.UtcNow.AddDays(-40));

        // Live: nothing reclaims under a running worker, and retiring refuses.
        Assert.Equal(0, await fixture.Coordinator.SweepNativeSessionsAsync(owner, Token));
        Assert.True(File.Exists(session));
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.RetireNativeStateAsync(owner, Token));

        // No ten-minute idle wait: the revoked account's stop proves it, then both are allowed.
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.StopForAccountAsync(owner, Token)).State);
        Assert.Equal(1, await fixture.Coordinator.SweepNativeSessionsAsync(owner, Token));
        Assert.False(File.Exists(session));
        await fixture.Coordinator.RetireNativeStateAsync(owner, Token);
        Assert.False(Directory.Exists(fixture.Settings.ServerNativeHome(owner)));
        await fixture.Coordinator.RetireNativeStateAsync(owner, Token);
    }

    [PostgreSqlFact]
    public async Task StoppingForAnAccountDrainsLiveWorkNowAndNeverStartsAPod()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token);
        var podName = (await fixture.Store.GetAsync(owner, Token))!.PodName!;
        fixture.Connector.Runtime.Work = new(1, 1, 1);

        // Unlike an idle stop, live work and a held lease do not hold it back: the Pod's termination is what ends them.
        var status = await fixture.Coordinator.StopForAccountAsync(owner, Token);
        Assert.Contains(podName, fixture.Pods.Deletes);
        Assert.Null(fixture.Coordinator.TryRunning(owner));
        // The object left only after the kubelet ended the containers, so the same call proves it.
        Assert.Equal(OwnerRuntimeStates.Stopped, status.State);
        await lease.DisposeAsync();

        // Nothing is started to find out, and repeating is safe.
        var creates = fixture.Pods.Creates;
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.StopForAccountAsync(owner, Token)).State);
        var never = await fixture.OwnerAsync();
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.StopForAccountAsync(never, Token)).State);
        Assert.Equal(creates, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task APodWhoseExecutionRegistryIsFullIsReplacedDespiteItsLeases()
    {
        var recovery = new RecordingRecovery();
        await using var fixture = await StartAsync(recovery: recovery);
        var owner = await fixture.OwnerAsync();
        await using var held = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Job, Token);
        var row = (await fixture.Store.GetAsync(owner, Token))!;
        fixture.Connector.Runtime.Work = new(1, 0, 0);
        var tracking = new ExecFileRuntimeState(new(Guid.NewGuid(), 1), false, 1, 65_535, 65_536);
        fixture.Connector.Runtime.Tracking = tracking;
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        Assert.Empty(fixture.Pods.Deletes);

        fixture.Connector.Runtime.Tracking = tracking with { Retained = 65_536 };
        fixture.Connector.ComponentsGone = false;
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        var draining = (await fixture.Store.GetAsync(owner, Token))!;
        Assert.Equal((OwnerRuntimeStates.Draining, "tracking_exhausted"), (draining.State, draining.ReasonCode));
        Assert.Contains(row.PodName!, fixture.Pods.Deletes);
        Assert.Null(fixture.Coordinator.TryRunning(owner));

        // Its end is proved like any other, and the next work gets a fresh Pod.
        fixture.Connector.ComponentsGone = true;
        fixture.Connector.Runtime.Tracking = null;
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        Assert.Contains(("stopped", owner, held.Generation), recovery.Calls);
        await using var next = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token);
        Assert.NotEqual(held.Generation, next.Generation);
    }

    [PostgreSqlFact]
    public async Task APodThatDoesNotAnswerForItsExecutionRegistryStillStopsWhenIdle()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token)) { }
        var row = (await fixture.Store.GetAsync(owner, Token))!;
        fixture.Connector.Runtime.FailTracking = true;
        fixture.Time.Advance(TimeSpan.FromMinutes(11));

        await fixture.Coordinator.ReconcileOnceAsync(Token);

        Assert.Contains(row.PodName!, fixture.Pods.Deletes);
        Assert.Null(fixture.Coordinator.TryRunning(owner));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForegroundQuarantineAutomaticallyDrainsOnlyTheAffectedGenerationDespiteActiveWork(bool lostStopReply)
    {
        var settlement = new RunExecutionSettlement();
        var recovery = new RecordingRecovery();
        await using var fixture = await StartAsync(recovery: recovery, settlement: settlement);
        var owner = await fixture.OwnerAsync();
        var other = await fixture.OwnerAsync();
        await using var affected = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token);
        await using var unaffected = await fixture.Coordinator.AcquireAsync(other, OwnerRuntimePurpose.Run, Token);
        fixture.Connector.Runtime.Work = new(1, 1, 1);
        var row = (await fixture.Store.GetAsync(owner, Token))!;
        var otherRow = (await fixture.Store.GetAsync(other, Token))!;
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("""
                INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Fixture','');
                INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order)
                VALUES(@provider,NULL,@provider_name,'llama.cpp','http://provider.invalid/','test-model',30,true,1);
                INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                VALUES(@conversation,@owner,@agent,'Fixture',@provider,'test-model');
                INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(gen_random_uuid(),@owner,@conversation,'queued');
                """, connection);
            command.Parameters.AddWithValue("agent", Guid.NewGuid());
            command.Parameters.AddWithValue("provider", Guid.NewGuid());
            command.Parameters.AddWithValue("provider_name", $"Recovery fixture {Guid.NewGuid():N}");
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("conversation", Guid.NewGuid());
            await command.ExecuteNonQueryAsync(Token);
        }
        using var execution = Assert.IsType<RunExecutionSettlement.Execution>(
            await settlement.ClaimAsync(ConnectionString, () => { }, Token));
        execution.BeginCleanup();
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        Assert.Empty(fixture.Pods.Deletes);

        execution.RetainAfterCleanupFailure();
        settlement.QuarantineUntilGenerationEnds(execution, owner, affected.Generation);
        execution.Dispose();
        fixture.Pods.FailDeletes = 1;
        fixture.Connector.ComponentsGone = false;
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        Assert.Equal("foreground_cleanup", (await fixture.Store.GetAsync(owner, Token))!.ReasonCode);
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        Assert.Equal([row.PodName!], fixture.Pods.Deletes);
        Assert.Null(fixture.Coordinator.TryRunning(owner));
        Assert.NotNull(fixture.Coordinator.TryRunning(other));
        Assert.NotNull(await fixture.Pods.GetPodAsync(otherRow.PodName!, Token));
        Assert.DoesNotContain(("stopped", owner, affected.Generation), recovery.Calls);
        Assert.True(settlement.HoldsConversation(execution.Claim.ConversationId));

        fixture.Connector.ComponentsGone = true;
        if (lostStopReply)
            Assert.True(await fixture.Store.MarkStoppedAsync(owner, affected.Generation, Token));
        await fixture.Coordinator.ReconcileOnceAsync(Token);
        if (lostStopReply)
        {
            Assert.DoesNotContain(("stopped", owner, affected.Generation), recovery.Calls);
            Assert.False(settlement.IsGenerationQuarantined(owner, execution.Claim.ConversationId, execution.Claim.Id));
        }
        else
        {
            Assert.Contains(("stopped", owner, affected.Generation), recovery.Calls);
            Assert.Equal(1, await settlement.ReleaseAfterGenerationEndedAsync(owner, affected.Generation));
        }
        Assert.False(settlement.HoldsConversation(execution.Claim.ConversationId));
    }

    [PostgreSqlFact]
    public async Task StoppingForAnAccountReportsAGenerationWhoseEndCannotBeProved()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token)) { }
        var row = (await fixture.Store.GetAsync(owner, Token))!;
        // A partition: the API object is gone, but neither socket refuses.
        fixture.Connector.ComponentsGone = false;
        lock (fixture.Pods.Pods) fixture.Pods.Pods.Remove(row.PodName!);
        await fixture.Store.TransitionAsync(owner, row.Generation!.Value, OwnerRuntimeStates.Ready, OwnerRuntimeStates.Quarantined, null, "termination_unproved", null, Token);

        var status = await fixture.Coordinator.StopForAccountAsync(owner, Token);
        Assert.Equal(OwnerRuntimeStates.Quarantined, status.State);

        fixture.Connector.ComponentsGone = true;
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.StopForAccountAsync(owner, Token)).State);
    }

    [PostgreSqlFact]
    public async Task AnAcquisitionWaitingOnADisablementSeesTheAccountDeniedUnderTheGate()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.CreateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starting = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token);
        while (Volatile.Read(ref fixture.Pods.Creates) == 0) await Task.Delay(10, Token);

        // Committed while the first start holds the gate; its stop and any later acquisition both wait for that start.
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var disable = new NpgsqlCommand("UPDATE users SET state='disabled' WHERE id=@id", connection);
            disable.Parameters.AddWithValue("id", owner);
            await disable.ExecuteNonQueryAsync(Token);
        }
        var stopping = fixture.Coordinator.StopForAccountAsync(owner, Token);
        var late = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Job, Token);
        fixture.Pods.CreateGate.SetResult();
        await (await starting).DisposeAsync();
        Assert.Equal(OwnerRuntimeStates.Stopped, (await stopping).State);
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => late);
        Assert.Equal(OwnerRuntimeUnavailableException.AccountInactive, refused.Code);
        Assert.Equal(1, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task RecoveryRunsBeforeAdmissionAndItsFailureLeavesTheGenerationUnavailable()
    {
        var recovery = new RecordingRecovery { FailReady = new InvalidOperationException("no proof") };
        await using var fixture = await StartAsync(recovery: recovery);
        var owner = await fixture.OwnerAsync();
        var failed = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, failed.Code);
        Assert.Equal("ready", Assert.Single(recovery.Calls).Event);
        Assert.Null(fixture.Coordinator.TryRunning(owner));
        Assert.Empty(fixture.Coordinator.RunningOwners);
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Coordinator.GetStatusAsync(owner, CancellationToken.None)).State);
    }

    // AC35, AC47, AC42: idle stop keeps the owner's files, and settlement is told only once the end is proved.
    [PostgreSqlFact]
    public async Task IdleStopKeepsFilesAndTellsRecoveryOnlyAfterTerminationIsProved()
    {
        var recovery = new RecordingRecovery();
        await using var fixture = await StartAsync(recovery: recovery);
        var owner = await fixture.OwnerAsync();
        Guid generation;
        await using (var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None))
        {
            generation = lease.Generation;
            Assert.Equal(new[] { ("ready", owner, generation) }, recovery.Calls);
            Assert.Contains(owner, fixture.Coordinator.RunningOwners);
        }
        var file = Path.Combine(fixture.Settings.ServerOwnerRoot(owner), "kept.txt");
        await File.WriteAllTextAsync(file, "kept");
        var native = Path.Combine(fixture.Settings.ServerNativeHome(owner), "credential");
        await File.WriteAllTextAsync(native, "kept");

        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.GetStatusAsync(owner, CancellationToken.None)).State);
        Assert.Equal(("stopped", owner, generation), recovery.Calls[^1]);
        Assert.Equal("kept", await File.ReadAllTextAsync(file));
        Assert.Equal("kept", await File.ReadAllTextAsync(native));
        Assert.False(Directory.Exists(Path.Combine(fixture.Settings.ServerControlRoot, owner.ToString("D"), generation.ToString("D"))));
    }

    // Account purge's seam: nothing goes while the Pod may still be writing, everything goes once it is proved stopped, and repeating is safe.
    [PostgreSqlFact]
    public async Task NativeStateIsRetiredOnlyAfterThePodIsProvedStopped()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None))
        {
            var home = fixture.Settings.ServerNativeHome(owner);
            Directory.CreateDirectory(Path.Combine(home, "codex", ".harness"));
            await File.WriteAllTextAsync(Path.Combine(home, "codex", ".harness", "authentication-scope.json"), "{}");
            await File.WriteAllTextAsync(Path.Combine(home, "credential"), "secret");
            await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(home, "credential")));
        }
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.GetStatusAsync(owner, CancellationToken.None)).State);

        await fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None);
        Assert.False(Directory.Exists(fixture.Settings.ServerNativeHome(owner)));
        Assert.Contains(owner, fixture.Pods.PoliciesDeleted);
        await fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None);

        // Never one that was replaced by a link: that would delete, or claim to have deleted, somewhere else.
        var elsewhere = Directory.CreateDirectory(Path.Combine(fixture.Root, "elsewhere")).FullName;
        await File.WriteAllTextAsync(Path.Combine(elsewhere, "kept"), "kept");
        Directory.CreateSymbolicLink(fixture.Settings.ServerNativeHome(owner), elsewhere);
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(elsewhere, "kept")));
    }

    // ---- OD9: Claude sign-in's own Pod, beside the owner's and apart from everything that manages it.

    private static Task<Guid> StartSignInAsync(Fixture fixture, Guid owner, Func<INativeWorkerClient, Task>? start = null) =>
        fixture.Coordinator.StartClaudeSignInAsync(owner, (worker, _) => start?.Invoke(worker) ?? Task.CompletedTask, CancellationToken.None);

    private static async Task SignInGoneAsync(Fixture fixture, Guid owner)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (fixture.Coordinator.TryRunningClaudeSignIn(owner) is not null || fixture.Coordinator.IsClaudeSignInPending(owner)
            || Directory.EnumerateFileSystemEntries(fixture.Settings.ServerControlRoot).Any(entry => Directory.Exists(entry) && Path.GetFileName(entry) == owner.ToString("D")
                && Directory.EnumerateDirectories(entry).Any(leaf => !Directory.Exists(Path.Combine(leaf, OwnerRuntimeSettings.ComponentExecution)))))
        {
            Assert.True(DateTime.UtcNow < deadline, "The sign-in Pod's end was not established.");
            await Task.Delay(20);
        }
    }

    // A slot is sized for an owner Pod, 4 GiB. This is 1 GiB, and the owner may need it precisely to use the Pod they cannot yet have: it has its own small bound.
    [PostgreSqlFact]
    public async Task ASignInPodIsItsOwnShapeAndTakesNoExecutionSlot()
    {
        await using var fixture = await StartAsync(maximumActivePods: 1);
        var (busy, owner, third, fourth) = (await fixture.OwnerAsync(), await fixture.OwnerAsync(), await fixture.OwnerAsync(), await fixture.OwnerAsync());
        await using var lease = await fixture.Coordinator.AcquireAsync(busy, OwnerRuntimePurpose.Run, CancellationToken.None);
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.AcquireAsync(fourth, OwnerRuntimePurpose.Run, CancellationToken.None));

        INativeWorkerClient? handed = null;
        var signIn = await StartSignInAsync(fixture, owner, worker => { handed = worker; return Task.CompletedTask; });

        Assert.Same(fixture.Connector.SignInNative, handed);
        Assert.Same(fixture.Connector.SignInNative, fixture.Coordinator.TryRunningClaudeSignIn(owner));
        Assert.True(fixture.Coordinator.IsClaudeSignInPending(owner));
        var pod = fixture.Pods.Pods[OwnerRuntimeSettings.SignInPodName(owner, signIn)];
        Assert.Equal(OwnerPodTemplate.RoleSignIn, pod.Role);
        // No generation: no row, and the owner's Pod and tools stay what they were.
        Assert.Null(await fixture.Store.GetAsync(owner, CancellationToken.None));
        Assert.DoesNotContain(owner, fixture.Coordinator.RunningOwners);
        Assert.Null(fixture.Coordinator.TryRunningNative(owner));
        // Its own leaf and token, and nothing of a generation's.
        Assert.True(File.Exists(fixture.Settings.ControlTokenPath(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        Assert.False(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentExecution)));
        Assert.True(Directory.Exists(fixture.Settings.ServerNativeHome(owner)));
        Assert.False(Directory.Exists(fixture.Settings.ServerOwnerRoot(owner)));

        // One per owner, and few at once.
        var second = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => StartSignInAsync(fixture, owner));
        Assert.Equal(OwnerRuntimeUnavailableException.Capacity, second.Code);
        await StartSignInAsync(fixture, third);
        Assert.Equal(OwnerRuntimeUnavailableException.Capacity, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => StartSignInAsync(fixture, fourth))).Code);
        Assert.Equal(OwnerRuntimeSettings.DefaultMaximumSignInPods, fixture.Pods.SignInCreates);

        await fixture.Coordinator.EndClaudeSignInAsync(owner, signIn, CancellationToken.None);
        await SignInGoneAsync(fixture, owner);
        Assert.Contains(pod.Name, fixture.Pods.Deletes);
        Assert.False(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        await StartSignInAsync(fixture, fourth);
    }

    [PostgreSqlFact]
    public async Task ARunningWorkerIsFencedFirstAndATurnThatKeepsRunningRefusesTheSignIn()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        var ownerPods = fixture.Pods.Creates;

        fixture.Connector.Native.FenceFailure = new ProviderAuthenticationCapacityException(new InvalidOperationException("a turn is running"));
        var started = false;
        await Assert.ThrowsAsync<ProviderAuthenticationCapacityException>(() => StartSignInAsync(fixture, owner, _ => { started = true; return Task.CompletedTask; }));
        Assert.Equal(1, fixture.Connector.Native.Fences);
        Assert.False(started);
        Assert.Equal(0, fixture.Pods.SignInCreates);
        // Refused, not fenced: nothing was marked, so there is nothing to take off.
        Assert.Empty(fixture.Connector.Native.Releases);
        await SignInGoneAsync(fixture, owner);

        // A worker past its turns: fenced, then the Pod. The owner's Pod carries on beside it, and is not replaced.
        fixture.Connector.Native.FenceFailure = null;
        fixture.Connector.SignInNative.State = new(0, 1, 0, false);
        await StartSignInAsync(fixture, owner, _ => { Assert.Equal(2, fixture.Connector.Native.Fences); started = true; return Task.CompletedTask; });
        Assert.True(started);
        Assert.Equal(ownerPods, fixture.Pods.Creates);
        Assert.Same(fixture.Connector.Native, fixture.Coordinator.TryRunningNative(owner));
        // The wait released what pinned the owner's Pod for it.
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        Assert.True(fixture.Coordinator.IsClaudeSignInPending(owner));
    }

    // Nothing launched, so nothing changed. Once it may have launched, only a new sign-in clears it.
    [PostgreSqlFact]
    public async Task AFailedStartLiftsTheFenceOnlyIfTheLoginNeverLaunched()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)) { }

        fixture.Connector.FailSignInConnect = true;
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => StartSignInAsync(fixture, owner));
        Assert.Equal([7L], fixture.Connector.Native.Releases);
        await SignInGoneAsync(fixture, owner);
        Assert.Contains(fixture.Pods.Deletes, name => name.StartsWith("harness-signin-", StringComparison.Ordinal));

        fixture.Connector.FailSignInConnect = false;
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => StartSignInAsync(fixture, owner, _ => throw new ProviderUnavailableException("the login may have started")));
        Assert.Single(fixture.Connector.Native.Releases);
        await SignInGoneAsync(fixture, owner);
    }

    // Unknown is not settled. A worker that says a login or writer remains, or says nothing, keeps Claude work out until the Pod's end is proved.
    [PostgreSqlFact]
    public async Task TheFenceLiftsOnTheWorkersWordOrOnProofAndAStoppedPodBlocksTheNextUntilItIsGone()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var signIn = await StartSignInAsync(fixture, owner);
        fixture.Pods.DeletesLinger = true;
        fixture.Connector.SignInNative.State = new(0, 0, 1, false);

        await fixture.Coordinator.EndClaudeSignInAsync(owner, signIn, CancellationToken.None);
        Assert.True(fixture.Coordinator.IsClaudeSignInPending(owner));
        Assert.Null(fixture.Coordinator.TryRunningClaudeSignIn(owner));

        // A retry waits for the old one, however briefly, and never overlaps it.
        var retry = StartSignInAsync(fixture, owner);
        await Task.Delay(100);
        Assert.False(retry.IsCompleted);
        Assert.Equal(1, fixture.Pods.SignInCreates);

        fixture.Pods.DeletesLinger = false;
        var next = await retry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(signIn, next);
        Assert.Equal(2, fixture.Pods.SignInCreates);

        // A worker with nothing left lifts the fence at once, while its Pod takes its time.
        fixture.Pods.DeletesLinger = true;
        fixture.Connector.SignInNative.State = new(0, 0, 0, false);
        await fixture.Coordinator.EndClaudeSignInAsync(owner, next, CancellationToken.None);
        Assert.False(fixture.Coordinator.IsClaudeSignInPending(owner));
        Assert.Contains(OwnerRuntimeSettings.SignInPodName(owner, next), fixture.Pods.Pods.Keys);
    }

    // The API emptied by someone's force-delete is no proof: the worker's socket must refuse too.
    [PostgreSqlFact]
    public async Task AGoneSignInPodIsNotOverUntilItsWorkerIsToo()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var signIn = await StartSignInAsync(fixture, owner);
        fixture.Connector.ComponentsGone = false;
        fixture.Connector.SignInNative.State = new(0, 1, 0, false);
        lock (fixture.Pods.Pods) fixture.Pods.Pods.Clear();

        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.True(fixture.Coordinator.IsClaudeSignInPending(owner));
        Assert.True(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None));

        fixture.Connector.ComponentsGone = true;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await SignInGoneAsync(fixture, owner);
    }

    [PostgreSqlFact]
    public async Task APassEndsASignInThatExpiredOrSettledWithNobodyWatching()
    {
        await using var fixture = await StartAsync();
        var (expiring, unwatched) = (await fixture.OwnerAsync(), await fixture.OwnerAsync());

        // A login still pending is left alone until its deadline.
        fixture.Connector.SignInNative.State = new(0, 1, 0, false);
        var first = await StartSignInAsync(fixture, expiring);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.True(fixture.Coordinator.IsClaudeSignInPending(expiring));
        Assert.DoesNotContain(OwnerRuntimeSettings.SignInPodName(expiring, first), fixture.Pods.Deletes);
        fixture.Time.Advance(OwnerRuntimeSettings.SignInLifetime + fixture.Settings.StartupDeadline + fixture.Settings.TerminationGrace);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await SignInGoneAsync(fixture, expiring);
        Assert.Contains(OwnerRuntimeSettings.SignInPodName(expiring, first), fixture.Pods.Deletes);

        var second = await StartSignInAsync(fixture, unwatched);
        fixture.Connector.SignInNative.State = new(0, 0, 0, false);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await SignInGoneAsync(fixture, unwatched);
        Assert.Contains(OwnerRuntimeSettings.SignInPodName(unwatched, second), fixture.Pods.Deletes);
    }

    // Purge must not retire a home a sign-in Pod still has mounted, whatever state the owner's own Pod is in.
    [PostgreSqlFact]
    public async Task StoppingAnAccountWaitsForItsSignInPodAndPurgeWaitsForThat()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var signIn = await StartSignInAsync(fixture, owner);
        var credential = Path.Combine(fixture.Settings.ServerNativeHome(owner), "credential");
        await File.WriteAllTextAsync(credential, "secret");
        fixture.Pods.DeletesLinger = true;

        var stopping = await fixture.Coordinator.StopForAccountAsync(owner, CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, stopping.State);
        Assert.Equal("sign_in_stopping", stopping.ReasonCode);
        Assert.Contains(OwnerRuntimeSettings.SignInPodName(owner, signIn), fixture.Pods.Deletes);
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None));
        Assert.Equal(0, await fixture.Coordinator.SweepNativeSessionsAsync(owner, CancellationToken.None));
        Assert.True(File.Exists(credential));

        fixture.Pods.DeletesLinger = false;
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.StopForAccountAsync(owner, CancellationToken.None)).State);
        await fixture.Coordinator.RetireNativeStateAsync(owner, CancellationToken.None);
        Assert.False(Directory.Exists(fixture.Settings.ServerNativeHome(owner)));
    }

    [PostgreSqlFact]
    public async Task AnInactiveAccountCannotStartASignIn()
    {
        await using var fixture = await StartAsync();
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => StartSignInAsync(fixture, Guid.NewGuid()));
        Assert.Equal(0, fixture.Pods.SignInCreates);
    }

    // A restarted server remembers no sign-in, and no row claims one: it is deleted before anything is admitted, its token with it, and a generation beside it is untouched.
    [PostgreSqlFact]
    public async Task ARestartDeletesAnUnclaimedSignInPodAndKeepsTheOwnersGeneration()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        var row = (await fixture.Store.GetAsync(owner, CancellationToken.None))!;
        var signIn = await StartSignInAsync(fixture, owner);
        var signInPod = OwnerRuntimeSettings.SignInPodName(owner, signIn);
        var orphan = Guid.NewGuid();
        new OwnerRuntimeFiles(fixture.Settings).PrepareSignIn(owner, orphan);
        fixture.Pods.DeletesLinger = true;
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build(),
            fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        // Reconciliation finishes for everyone else; this owner admits nothing while the sign-in Pod may still be writing to their home.
        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(signInPod, fixture.Pods.Deletes);
        Assert.DoesNotContain(row.PodName, fixture.Pods.Deletes);
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            restarted.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None))).Code);
        Assert.True(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        Assert.False(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, orphan, OwnerRuntimeSettings.ComponentNative)));
        lock (fixture.Pods.Pods) fixture.Pods.Pods.Remove(signInPod);
        await restarted.ReconcileOnceAsync(CancellationToken.None);
        await using (await restarted.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)) { }

        var kept = (await fixture.Store.GetAsync(owner, CancellationToken.None))!;
        Assert.Equal(OwnerRuntimeStates.Ready, kept.State);
        Assert.Equal(row.Generation, kept.Generation);
        Assert.NotNull(restarted.TryRunning(owner));
        Assert.False(restarted.IsClaudeSignInPending(owner));
        Assert.False(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, orphan, OwnerRuntimeSettings.ComponentNative)));
        Assert.False(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        Assert.True(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, row.Generation!.Value, OwnerRuntimeSettings.ComponentExecution)));
        // The pass after it sees only rows, so a sign-in Pod is never taken for a generation.
        await restarted.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    // Every owner waits for the startup pass, so a Pod that never answers is given up on after the start deadline, as a
    // start would be, and the others are admitted; it becomes unavailable, which the passes then settle.
    [PostgreSqlFact]
    public async Task AnUnansweringPodAtRestartDoesNotHoldBackTheOtherOwners()
    {
        await using var fixture = await StartAsync();
        var frozen = await fixture.OwnerAsync();
        var other = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(frozen, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        await using (await fixture.Coordinator.AcquireAsync(other, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        fixture.Connector.UnansweringOwner = frozen;
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build(),
            fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(fixture.Settings.StartupDeadline + TimeSpan.FromSeconds(10));
        Assert.Null(restarted.TryRunning(frozen));
        var stuck = (await fixture.Store.GetAsync(frozen, CancellationToken.None))!;
        Assert.Equal(OwnerRuntimeStates.Unavailable, stuck.State);
        Assert.Equal("reconnect_failed", stuck.ReasonCode);
        Assert.NotNull(restarted.TryRunning(other));
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(other, CancellationToken.None))!.State);
    }

    // A run's tools wait for their owner's startup recovery (RunWorker.ExecuteAcceptedToolAsync): until this
    // server's pass has reconnected and recovered the owner's live generation, or that generation is proved stopped. An owner with
    // no generation never waits, and once settled the wait is free.
    [PostgreSqlFact]
    public async Task ARunWaitsForItsOwnersStartupRecoveryOrForItsGenerationToBeProvedStopped()
    {
        await using var fixture = await StartAsync();
        var live = await fixture.OwnerAsync();
        var frozen = await fixture.OwnerAsync();
        var none = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(live, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        await using (await fixture.Coordinator.AcquireAsync(frozen, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build();
        OwnerRuntimeCoordinator Restart() => new(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            configuration, fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        // Before the pass: the owners with a live generation wait for it, an owner without one does not.
        var restarted = Restart();
        await restarted.WaitStartupRecoveredAsync(none, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = restarted.WaitStartupRecoveredAsync(live, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);
        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None).IsCompletedSuccessfully); // Reconnected and recovered.

        // A generation the pass could not reconnect is not recovered: its owner's runs are refused, after the start deadline,
        // until its end is proved. Another owner is not held by it.
        fixture.Connector.UnansweringOwner = frozen;
        restarted = Restart();
        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(fixture.Settings.StartupDeadline + TimeSpan.FromSeconds(10));
        Assert.True(restarted.WaitStartupRecoveredAsync(live, CancellationToken.None).IsCompletedSuccessfully);
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None).WaitAsync(fixture.Settings.StartupDeadline + TimeSpan.FromSeconds(10)));
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, refused.Code);
        var proved = restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None);
        for (var pass = 0; pass < 5 && (await fixture.Store.GetAsync(frozen, CancellationToken.None))!.State != OwnerRuntimeStates.Stopped; pass++)
            await restarted.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(frozen, CancellationToken.None))!.State);
        await proved.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None).IsCompletedSuccessfully);
    }

    [PostgreSqlTheory]
    [InlineData(OwnerRuntimeStates.Draining, "foreground_cleanup")]
    [InlineData(OwnerRuntimeStates.Unavailable, "component_failed")]
    [InlineData(OwnerRuntimeStates.Quarantined, "termination_overdue")]
    public async Task APreviouslyRetiringGenerationStillHoldsStartupWorkUntilProvedStopped(string state, string reason)
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var unrelated = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, Token)) { }
        await fixture.Coordinator.StopAsync(Token);
        var old = (await fixture.Store.GetAsync(owner, Token))!;
        var generation = old.Generation!.Value;
        DateTimeOffset? deadline = state == OwnerRuntimeStates.Draining
            ? fixture.Time.GetUtcNow() + fixture.Settings.TerminationGrace : null;
        Assert.True(await fixture.Store.TransitionAsync(owner, generation, OwnerRuntimeStates.Ready, state,
            null, reason, deadline, Token));
        fixture.Connector.ComponentsGone = false;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:Postgres"] = ConnectionString }).Build();
        using var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings),
            fixture.Pods, fixture.Connector, [], configuration, fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        await restarted.ReconcileAtStartupAsync(Token);
        Assert.Null(await fixture.Pods.GetPodAsync(old.PodName!, Token));
        Assert.Equal(generation, (await fixture.Store.GetAsync(owner, Token))!.Generation);
        var waiting = restarted.WaitStartupRecoveredAsync(owner, Token);
        Assert.False(waiting.IsCompleted);
        Assert.True(restarted.WaitStartupRecoveredAsync(unrelated, Token).IsCompletedSuccessfully);

        fixture.Connector.ComponentsGone = true;
        await restarted.ReconcileOnceAsync(Token);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, Token))!.State);
        Assert.True(restarted.WaitStartupRecoveredAsync(owner, Token).IsCompletedSuccessfully);
    }

    // A held generation whose stop was recorded without SettleStoppedAsync observing its own write (the update committed, then
    // the call was cancelled or the connection dropped) is released by the next pass, which finds no live row naming it: the
    // owner's tools are not refused at every start deadline until the next restart.
    [PostgreSqlFact]
    public async Task AStartupHoldEndsOnceNoLiveRowNamesItsGeneration()
    {
        await using var fixture = await StartAsync();
        var frozen = await fixture.OwnerAsync();
        await using (await fixture.Coordinator.AcquireAsync(frozen, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build();
        fixture.Connector.UnansweringOwner = frozen;
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            configuration, fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);
        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(fixture.Settings.StartupDeadline + TimeSpan.FromSeconds(10));
        var row = (await fixture.Store.GetAsync(frozen, CancellationToken.None))!;
        Assert.Equal(OwnerRuntimeStates.Unavailable, row.State);
        var held = restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None);
        Assert.False(held.IsCompleted);

        Assert.True(await fixture.Store.MarkStoppedAsync(frozen, row.Generation!.Value, CancellationToken.None));
        await restarted.ReconcileOnceAsync(CancellationToken.None);
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(restarted.WaitStartupRecoveredAsync(frozen, CancellationToken.None).IsCompletedSuccessfully);
    }

    [PostgreSqlFact]
    public async Task ConcurrentRequestsJoinOneStart()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)));
        Assert.Equal(1, fixture.Pods.Creates);
        Assert.Single(leases.Select(lease => lease.Generation).Distinct());
        foreach (var lease in leases) await lease.DisposeAsync();
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    [PostgreSqlFact]
    public async Task AStartAheadIsTheOneItsWorkJoinsAndHoldsNothing()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.CreateGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = fixture.Coordinator.StartAheadAsync(owner);
        var work = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        fixture.Pods.CreateGate.TrySetResult();
        await ahead;
        await (await work).DisposeAsync();
        await fixture.Coordinator.StartAheadAsync(owner);
        Assert.Equal(1, fixture.Pods.Creates);

        // It pins nothing, so the idle stop still comes.
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Null(fixture.Coordinator.TryRunning(owner));
    }

    // A model that writes several calls asks for it with each, in every run of the owner.
    [PostgreSqlFact]
    public async Task StartsAheadBesideAStartTakeNoPlaceOfTheWorkThatWaits()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.CreateGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ahead = Enumerable.Range(0, OwnerRuntimeCoordinator.MaximumWaitersPerOwner)
            .Select(_ => fixture.Coordinator.StartAheadAsync(owner)).ToArray();
        var work = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        fixture.Pods.CreateGate.TrySetResult();
        await Task.WhenAll(ahead);
        await (await work).DisposeAsync();
        Assert.Equal(1, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task AFailedStartAheadTellsItsWorkWhyInsteadOfThatItsRemainsBlock()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.AllRunningOnCreate = false;
        fixture.Pods.ExitOneComponentOnCreate = true;
        fixture.Pods.DeletesLinger = true;
        await fixture.Coordinator.StartAheadAsync(owner);
        // A second one finds the first one's remains and has nobody to tell either.
        await fixture.Coordinator.StartAheadAsync(owner);
        Assert.Equal(1, fixture.Pods.Creates);

        // "Quarantined" tells a model not to retry (RunWorker.RuntimeUnavailableNextStep), which a failed start does not deserve.
        async Task<OwnerRuntimeUnavailableException> RefusedAsync() => await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        var refused = await RefusedAsync();
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, refused.Code);
        Assert.Contains("exited during startup", refused.Message, StringComparison.Ordinal);
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, (await RefusedAsync()).Code);

        fixture.Pods.AllRunningOnCreate = true;
        fixture.Pods.ExitOneComponentOnCreate = false;
        fixture.Pods.DeletesLinger = false;
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        Assert.Equal(2, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task AStartAheadLeavesTheLastSlotToWorkThatWaits()
    {
        await using var fixture = await StartAsync(maximumActivePods: 2);
        var first = await fixture.OwnerAsync();
        var second = await fixture.OwnerAsync();
        await fixture.Coordinator.StartAheadAsync(first);
        Assert.NotNull(fixture.Coordinator.TryRunning(first));
        await fixture.Coordinator.StartAheadAsync(second);
        Assert.Null(fixture.Coordinator.TryRunning(second));
        Assert.Equal(1, fixture.Pods.Creates);

        fixture.Pods.FailPolicy = true;
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(second, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.NotEqual(OwnerRuntimeUnavailableException.Capacity, refused.Code);
    }

    [PostgreSqlFact]
    public async Task ThePodComesUpForItsOwnerWithTheirAllowlist()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using (var set = new NpgsqlCommand("UPDATE users SET network_allowlist='{192.168.1.50/32}' WHERE id=@id", connection))
        {
            set.Parameters.AddWithValue("id", owner);
            await set.ExecuteNonQueryAsync();
        }
        await using var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        var policy = Assert.Single(fixture.Pods.Policies);
        Assert.Equal(owner, policy.Owner);
        Assert.Equal(["192.168.1.50/32"], policy.Ranges);
        Assert.True(Directory.Exists(fixture.Settings.ServerOwnerRoot(owner)));
        Assert.True(Directory.Exists(fixture.Settings.ServerNativeHome(owner)));
    }

    [PostgreSqlFact]
    public async Task CapacityRefusesInsteadOfOversubscribing()
    {
        await using var fixture = await StartAsync(maximumActivePods: 1);
        var first = await fixture.OwnerAsync();
        var second = await fixture.OwnerAsync();
        await using var held = await fixture.Coordinator.AcquireAsync(first, OwnerRuntimePurpose.Run, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(second, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.Capacity, refused.Code);
        Assert.Equal(1, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task AnInactiveAccountCannotStartWork()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await using (var connection = new NpgsqlConnection(ConnectionString))
        {
            await connection.OpenAsync();
            await using var disable = new NpgsqlCommand("UPDATE users SET state='disabled' WHERE id=@id", connection);
            disable.Parameters.AddWithValue("id", owner);
            await disable.ExecuteNonQueryAsync();
        }
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.AccountInactive, refused.Code);
        Assert.Equal(0, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task IdleDrainsAndStopsButLeasesAndLiveWorkKeepItRunning()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        await lease.DisposeAsync();

        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Connector.Runtime.Work = new(1, 0, 0);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);

        fixture.Connector.Runtime.Work = new(0, 0, 0);
        // A live native operation, a pending sign-in, a credential writer and a possibly live writer each pin the Pod (spec 13.3).
        foreach (var pinned in new NativeWorkerState[] { new(1, 0, 0, false), new(0, 1, 0, false), new(0, 0, 1, false), new(0, 0, 0, true) })
        {
            fixture.Connector.Native.State = pinned;
            await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
            Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
            Assert.False(fixture.Connector.Native.HostsRetired);
        }

        fixture.Connector.Native.State = new(0, 0, 0, false);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        // Idle native hosts close first, so their processes settle within the grace period instead of being killed by it.
        Assert.True(fixture.Connector.Native.HostsRetired);
        Assert.Single(fixture.Pods.Deletes);
        Assert.Null(fixture.Coordinator.TryRunning(owner));

        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    [PostgreSqlFact]
    public async Task ANonStartingLeaseHoldsARunningPodAndNeverStartsOne()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireIfRunningAsync(owner, OwnerRuntimePurpose.Language, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.Stopped, refused.Code);
        Assert.Equal(0, fixture.Pods.Creates);

        var started = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        await started.DisposeAsync();
        var held = await fixture.Coordinator.AcquireIfRunningAsync(owner, OwnerRuntimePurpose.Language, CancellationToken.None);
        Assert.Equal(started.Generation, held.Generation);
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);

        await held.DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireIfRunningAsync(owner, OwnerRuntimePurpose.Language, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.Stopped, refused.Code);
        Assert.Equal(1, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task RecentActivityPostponesIdleAndPassiveLookupsDoNotStartAnything()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        Assert.Null(fixture.Coordinator.TryRunning(owner));
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Coordinator.GetStatusAsync(owner, CancellationToken.None)).State);
        Assert.Equal(0, fixture.Pods.Creates);
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        await lease.DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(9));
        fixture.Coordinator.MarkActivity(owner);
        fixture.Time.Advance(TimeSpan.FromMinutes(9));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    [PostgreSqlFact]
    public async Task WorkDuringDrainWaitsForTheNextGenerationAndNeverOverlaps()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var first = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        var firstGeneration = first.Generation;
        await first.DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Pods.DeletesLinger = true;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        var next = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(next.IsCompleted);
        // Gone from the API, its processes still ending: not yet the end of that generation.
        fixture.Connector.ComponentsGone = false;
        fixture.Pods.DeletesLinger = false;
        await Task.Delay(700);
        Assert.False(next.IsCompleted);
        fixture.Connector.ComponentsGone = true;
        // The waiting start settles it itself; the next pass is up to 30 s away.
        await using var lease = await next.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(firstGeneration, lease.Generation);
        Assert.Equal(2, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task APodMissingFromTheApiIsNotProofItsProcessesStopped()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        lock (fixture.Pods.Pods) fixture.Pods.Pods.Clear(); // Force-deleted by someone else.

        fixture.Connector.ComponentsGone = false;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, refused.Code);
        Assert.Equal(1, fixture.Pods.Creates);

        // Both components refusing connections is direct evidence: each is its container's PID 1.
        fixture.Connector.ComponentsGone = true;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await using var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        Assert.Equal(2, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task AFailedStartKeepsItsReservationUntilThePodIsGone()
    {
        await using var fixture = await StartAsync(maximumActivePods: 1);
        var owner = await fixture.OwnerAsync();
        var other = await fixture.OwnerAsync();
        fixture.Connector.FailConnect = true;
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(other, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.Capacity, refused.Code);
    }

    [PostgreSqlFact]
    public async Task ACancelledWaiterStillSettlesTheGenerationItProvedStopped()
    {
        var recovery = new RecordingRecovery();
        await using var fixture = await StartAsync(recovery: recovery);
        var owner = await fixture.OwnerAsync();
        var first = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        await first.DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        using var run = new CancellationTokenSource();
        recovery.Stopping = run.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, run.Token));
        Assert.Contains(("stopped", owner, first.Generation), recovery.Calls);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    // A run ends on a cancellation it did not ask for, and a person would read their request as cancelled: a wait that ran out is a refusal.
    [PostgreSqlFact]
    public async Task AWaitThatRunsOutIsARefusalNotTheCallersCancellation()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Connector.FailConnect = true;
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        fixture.Pods.UnansweredPod = (await fixture.Store.GetAsync(owner, CancellationToken.None))!.PodName;
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None))).Code);
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.StartClaudeSignInAsync(owner, (_, _) => Task.CompletedTask, CancellationToken.None))).Code);
        // The caller's own cancellation stays one.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, new CancellationToken(canceled: true)));
    }

    [PostgreSqlFact]
    public async Task AMissingBackingStoreNeverCreatesEmptyOwnerRoots()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        File.Delete(Path.Combine(fixture.Settings.ServerWorkspaceRoot, OwnerRuntimeSettings.BackingMarkerName));
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, refused.Code);
        Assert.False(Directory.Exists(fixture.Settings.ServerOwnerRoot(owner)));
        Assert.Equal(0, fixture.Pods.Creates);
    }

    // AC40: a Pod whose last waiter gave up holds its reservation until it is gone, and nobody has to come back for that to happen.
    [PostgreSqlFact]
    public async Task AStartAbandonedByItsLastWaiterIsSettledWithoutThatOwnerReturning()
    {
        await using var fixture = await StartAsync(maximumActivePods: 1);
        var owner = await fixture.OwnerAsync();
        var other = await fixture.OwnerAsync();
        fixture.Pods.AllRunningOnCreate = false;
        // The last waiter gives up once its Pod exists and the start is waiting for it to run.
        using (var waiter = new CancellationTokenSource())
        {
            var acquiring = fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, waiter.Token);
            await fixture.Pods.Created.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await waiter.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        }
        var row = (await fixture.Store.GetAsync(owner, CancellationToken.None))!;
        Assert.Equal(OwnerRuntimeStates.Unavailable, row.State);
        Assert.Equal("start_cancelled", row.ReasonCode);
        Assert.Single(fixture.Pods.Pods);
        Assert.Equal(OwnerRuntimeUnavailableException.Capacity, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(other, OwnerRuntimePurpose.Run, CancellationToken.None))).Code);

        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Empty(fixture.Pods.Pods);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        fixture.Pods.AllRunningOnCreate = true;
        await using var lease = await fixture.Coordinator.AcquireAsync(other, OwnerRuntimePurpose.Run, CancellationToken.None);
    }

    // Spec 13.5: one owner's failure is that owner's. Without this, a Pod the API cannot answer for stops every other owner's idle stop.
    [PostgreSqlFact]
    public async Task OneOwnersFailureDoesNotStopTheOthersReconciliation()
    {
        await using var fixture = await StartAsync();
        var (first, second) = (await fixture.OwnerAsync(), await fixture.OwnerAsync());
        await (await fixture.Coordinator.AcquireAsync(first, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        await (await fixture.Coordinator.AcquireAsync(second, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        // Whichever the pass reaches first: only one of them is failing, and the other still gets its idle stop.
        fixture.Pods.UnreachablePod = (await fixture.Store.GetAsync(first, CancellationToken.None))!.PodName;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Ready, (await fixture.Store.GetAsync(first, CancellationToken.None))!.State);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(second, CancellationToken.None))!.State);
    }

    // AC42 during a drain: someone else's force-delete empties the API while the processes run.
    [PostgreSqlFact]
    public async Task AForceDeleteDuringADrainIsNotProofEither()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        Assert.Empty(fixture.Pods.Pods);

        fixture.Connector.ComponentsGone = false;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        fixture.Time.Advance(TimeSpan.FromMinutes(3));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Quarantined, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);

        fixture.Connector.ComponentsGone = true;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    // A delete the API failed when the drain began must not leave a live Pod and a stuck owner for an operator to find.
    [PostgreSqlFact]
    public async Task ADeleteThatFailedAsTheDrainBeganIsRepeatedEvenAfterQuarantine()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Pods.FailDeletes = 1;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Draining, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        Assert.Single(fixture.Pods.Pods);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Empty(fixture.Pods.Pods);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Stopped, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);

        // The same from quarantine: the kubelet was unreachable past the deadline, then came back.
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        fixture.Time.Advance(TimeSpan.FromMinutes(11));
        fixture.Pods.DeletesLinger = true;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        fixture.Time.Advance(TimeSpan.FromMinutes(3));
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Quarantined, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        fixture.Pods.DeletesLinger = false;
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Empty(fixture.Pods.Pods);
    }

    // AC102: spec 14.5's change while the Pod runs, widening and narrowing, with no restart and no API call when nothing changed.
    // Found in staging: a native worker that refused its home left the request waiting out the whole deadline, past the web proxy's timeout.
    [PostgreSqlFact]
    public async Task AComponentExitingDuringStartupFailsTheStartAtOnce()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.AllRunningOnCreate = false;
        fixture.Pods.ExitOneComponentOnCreate = true;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.StartFailed, refused.Code);
        Assert.True(started.Elapsed < fixture.Settings.StartupDeadline);
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
    }

    // Spec 14.5: an unverified policy blocks admission for that owner.
    [PostgreSqlFact]
    public async Task APolicyThatCannotBeVerifiedRefusesTheStartAndCreatesNoPod()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        fixture.Pods.FailPolicy = true;
        var refused = await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Equal(OwnerRuntimeUnavailableException.NetworkPolicy, refused.Code);
        Assert.Equal(0, fixture.Pods.Creates);
    }

    [PostgreSqlFact]
    public async Task AChangedAllowlistReachesARunningPodWithoutARestart()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        async Task SetAsync(string ranges)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var update = new NpgsqlCommand("UPDATE users SET network_allowlist=@ranges::cidr[] WHERE id=@owner", connection);
            update.Parameters.AddWithValue("ranges", ranges);
            update.Parameters.AddWithValue("owner", owner);
            await update.ExecuteNonQueryAsync();
        }
        IReadOnlyList<string> Latest() { lock (fixture.Pods.Policies) return fixture.Pods.Policies.Last(item => item.Owner == owner).Ranges; }
        int Applied() { lock (fixture.Pods.Policies) return fixture.Pods.Policies.Count(item => item.Owner == owner); }

        Assert.Empty(Latest());
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(1, Applied());
        await SetAsync("{192.168.7.0/24}");
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(["192.168.7.0/24"], Latest());
        await SetAsync("{}");
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Empty(Latest());
        Assert.Equal(3, Applied());
        Assert.Equal(1, fixture.Pods.Creates);
        await lease.DisposeAsync();
    }

    // AC96: a Pod no row claims could be the owner's about to start, and one owner never has two. Spec 13.5: only that owner waits for it.
    // Before, one Pod that would not go held every owner's admission closed, and startup reconciliation failed and retried every 30 s.
    [PostgreSqlFact]
    public async Task AnUnclaimedPodThatWillNotGoBlocksOnlyItsOwner()
    {
        await using var fixture = await StartAsync();
        var (stuck, other) = (await fixture.OwnerAsync(), await fixture.OwnerAsync());
        var generation = Guid.NewGuid();
        await fixture.Pods.CreatePodAsync(stuck, generation, CancellationToken.None);
        var podName = OwnerRuntimeSettings.PodName(stuck, generation);
        fixture.Pods.DeletesLinger = true;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = ConnectionString
        }).Build();
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            configuration, fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);
        await restarted.ReconcileAtStartupAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(podName, fixture.Pods.Deletes);

        await using (await restarted.AcquireAsync(other, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            restarted.AcquireAsync(stuck, OwnerRuntimePurpose.Run, CancellationToken.None))).Code);
        Assert.Equal(OwnerRuntimeUnavailableException.Quarantined, (await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() =>
            restarted.StartClaudeSignInAsync(stuck, (_, _) => Task.CompletedTask, CancellationToken.None))).Code);
        Assert.Equal(("draining", "unclaimed_pod"), await StatusAsync());
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => restarted.RetireNativeStateAsync(stuck, CancellationToken.None));
        // Past twice the grace it is reported as stuck; each pass repeats the graceful exact delete.
        fixture.Time.Advance(3 * fixture.Settings.TerminationGrace);
        Assert.Equal(("quarantined", "unclaimed_pod"), await StatusAsync());
        var deletes = fixture.Pods.Deletes.Count(name => name == podName);
        await restarted.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(deletes + 1, fixture.Pods.Deletes.Count(name => name == podName));

        // Gone from the API is not enough while its components still answer.
        lock (fixture.Pods.Pods) fixture.Pods.Pods.Remove(podName);
        fixture.Connector.ComponentsGone = false;
        await restarted.ReconcileOnceAsync(CancellationToken.None);
        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => restarted.AcquireAsync(stuck, OwnerRuntimePurpose.Run, CancellationToken.None));
        fixture.Connector.ComponentsGone = true;
        await using (await restarted.AcquireAsync(stuck, OwnerRuntimePurpose.Run, CancellationToken.None)) { }
        Assert.Equal(OwnerRuntimeStates.Ready, (await StatusAsync()).Item1);

        async Task<(string, string?)> StatusAsync()
        {
            var status = await restarted.GetStatusAsync(stuck, CancellationToken.None);
            return (status.State, status.ReasonCode);
        }
    }

    // A crashed or OOM-killed Pod keeps its API object: the request that finds it deletes it, so the next pass settles it, not the one after.
    [PostgreSqlFact]
    public async Task ATerminatedPodIsDeletedByTheRequestThatFindsIt()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        var row = (await fixture.Store.GetAsync(owner, CancellationToken.None))!;
        lock (fixture.Pods.Pods) fixture.Pods.Pods[row.PodName!] = fixture.Pods.Pods[row.PodName!] with { Phase = "Failed", Terminated = true, AllRunning = false };
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);

        await Assert.ThrowsAsync<OwnerRuntimeUnavailableException>(() => fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None));
        Assert.Contains(row.PodName, fixture.Pods.Deletes);
        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);
        await using var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        Assert.NotEqual(row.Generation, lease.Generation);
    }

    // A reconnect that fails after its connection opened must not leave that connection behind.
    [PostgreSqlFact]
    public async Task AFailedReconnectClosesItsConnection()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        await (await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None)).DisposeAsync();
        var disposals = fixture.Connector.Native.Disposals;
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector,
            [new RecordingRecovery { FailReady = new InvalidOperationException("recovery failed") }],
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = ConnectionString }).Build(),
            fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);

        await restarted.ReconcileAtStartupAsync(CancellationToken.None);

        Assert.Null(restarted.TryRunning(owner));
        Assert.Equal(OwnerRuntimeStates.Unavailable, (await fixture.Store.GetAsync(owner, CancellationToken.None))!.State);
        Assert.Equal(disposals + 1, fixture.Connector.Native.Disposals);
    }

    // Stopping a sign-in deletes its Pod once and then only watches for its end, instead of a delete and two reads every 500 ms.
    [PostgreSqlFact]
    public async Task AStoppingSignInPodIsDeletedOnceAndThenWatched()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var signIn = await StartSignInAsync(fixture, owner);
        var podName = OwnerRuntimeSettings.SignInPodName(owner, signIn);
        fixture.Pods.DeletesLinger = true;
        await fixture.Coordinator.EndClaudeSignInAsync(owner, signIn, CancellationToken.None);
        await Task.Delay(1500);
        Assert.Equal(1, fixture.Pods.Deletes.Count(name => name == podName));

        lock (fixture.Pods.Pods) fixture.Pods.Pods.Remove(podName);
        await SignInGoneAsync(fixture, owner);
        Assert.Equal(1, fixture.Pods.Deletes.Count(name => name == podName));
    }

    // A stopped generation whose control files could not go then, and a leaf no generation or sign-in backs, are swept; live ones stay.
    [PostgreSqlFact]
    public async Task APassRemovesControlLeavesNoLiveGenerationBacks()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        var files = new OwnerRuntimeFiles(fixture.Settings);
        var stale = Guid.NewGuid();
        files.PrepareGeneration(owner, stale);
        fixture.Connector.SignInNative.State = new(0, 1, 0, false); // Still pending, so the pass leaves the sign-in running.
        var signIn = await StartSignInAsync(fixture, owner);

        await fixture.Coordinator.ReconcileOnceAsync(CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(fixture.Settings.ServerControlRoot, owner.ToString("D"), stale.ToString("D"))));
        Assert.True(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, lease.Generation, OwnerRuntimeSettings.ComponentExecution)));
        Assert.True(Directory.Exists(fixture.Settings.ServerControlLeaf(owner, signIn, OwnerRuntimeSettings.ComponentNative)));
        await lease.DisposeAsync();
    }

    [PostgreSqlFact]
    public async Task ARestartedServerReconnectsLivePodsAndRemovesUnknownOnes()
    {
        await using var fixture = await StartAsync();
        var owner = await fixture.OwnerAsync();
        var lease = await fixture.Coordinator.AcquireAsync(owner, OwnerRuntimePurpose.Run, CancellationToken.None);
        await lease.DisposeAsync();
        var unknownOwner = Guid.NewGuid();
        var unknownGeneration = Guid.NewGuid();
        await fixture.Pods.CreatePodAsync(unknownOwner, unknownGeneration, CancellationToken.None);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = ConnectionString
        }).Build();
        var restarted = new OwnerRuntimeCoordinator(fixture.Settings, fixture.Store, new OwnerRuntimeFiles(fixture.Settings), fixture.Pods, fixture.Connector, [],
            configuration, fixture.Time, NullLogger<OwnerRuntimeCoordinator>.Instance);
        await restarted.ReconcileAtStartupAsync(CancellationToken.None);
        Assert.NotNull(restarted.TryRunning(owner));
        Assert.Contains(OwnerRuntimeSettings.PodName(unknownOwner, unknownGeneration), fixture.Pods.Deletes);
        Assert.Equal(2, fixture.Pods.Creates);
    }

    [Fact]
    public void ATooLongControlRootIsRejectedBeforeAnyPodExists()
    {
        var settings = new OwnerRuntimeSettings("n", "node", "e", "n", "/h", "/h", "/h", "/h", "/w", "/n",
            "/run/this/control/root/is/long/enough/to/overflow", 1, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60));
        Assert.Throws<InvalidOperationException>(settings.Validate);
        var fits = settings with { ServerControlRoot = "/run/hc" };
        fits.Validate();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(fits.ControlSocketPath(Guid.NewGuid(), Guid.NewGuid(), OwnerRuntimeSettings.ComponentNative)) <= OwnerRuntimeSettings.MaximumSocketPathBytes);
    }
}

internal abstract class NoopExecRuntimeBase : IExecRuntime
{
    public abstract Task<ExecLiveWork> GetLiveWorkAsync(CancellationToken cancellationToken);
    public virtual Task<ExecFileRuntimeState?> GetFileExecutionStateAsync(CancellationToken cancellationToken) => Task.FromResult<ExecFileRuntimeState?>(null);
    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<PlaywrightScopeCloseResult> ClosePlaywrightSessionsAsync(Guid agentId, Guid conversationId, ExecFileFence fence, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken) => throw new NotSupportedException();
}
