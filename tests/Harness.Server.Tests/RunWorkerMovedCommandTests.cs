using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One server's part of moving a running command to the background: its job worker and its runs' commands.</summary>
    private sealed class MoveRig : IAsyncDisposable
    {
        private readonly ConversationWakeSignal _wakeSignal = new();
        private readonly ExecJobWakeSignal _jobSignal = new();
        private readonly AssistantDeltaBroadcaster _broadcaster = new();
        private RunWorker.RunClaim? _claim;

        private MoveRig(Fixture fixture, MovableExecRuntime? runtime, ExecJobSchedulingPolicy? policy, string? serverConnection)
        {
            Fixture = fixture;
            Workspace = Workspace(fixture);
            Directory = Workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
            Runtime = runtime ?? new(_ => Directory);
            Owners = new(Runtime);
            var ready = new DatabaseInitializationReadiness();
            ready.MarkReady();
            var configuration = PostgresTestSupport.Configuration(serverConnection ?? fixture.ConnectionString, "unused", "unused");
            Worker = new(configuration, Workspace.AgentRoots(), _jobSignal, Cancellations, ready, _broadcaster, Owners,
                NullLogger<ExecJobWorker>.Instance, new ConversationWakeStore(configuration, _wakeSignal), _wakeSignal, schedulingPolicy: policy);
            Commands = new(configuration, Owners, Worker, Cancellations, _broadcaster, new StaticRuntimeSettingsAccessor(4096),
                NullLogger<ForegroundCommands>.Instance, policy, steering: Steering);
        }

        internal Fixture Fixture { get; }
        internal WorkspaceSettings Workspace { get; }
        internal string Directory { get; }
        internal MovableExecRuntime Runtime { get; }
        internal TestOwnerRuntimes Owners { get; }
        internal ExecJobCancellationCoordinator Cancellations { get; } = new();
        internal ExecJobWorker Worker { get; }
        internal ForegroundCommands Commands { get; }
        internal RunSteeringCoordinator Steering { get; } = new();
        internal ExecJobWakeSignal JobSignal => _jobSignal;

        internal static async Task<MoveRig> StartAsync(Func<Func<ExecRootDescriptor, string>, MovableExecRuntime>? runtime = null,
            ExecJobSchedulingPolicy? policy = null, string? serverConnection = null)
        {
            var fixture = await CreateFixture();
            var workspace = Workspace(fixture);
            var rig = new MoveRig(fixture, runtime?.Invoke(root => workspace.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId)), policy, serverConnection);
            await rig.Worker.StartAsync(CancellationToken.None);
            await TestWait.UntilAsync(() => rig.Worker.TryAdopt(_ => Task.CompletedTask));
            return rig;
        }

        internal string PathOf(string name) => Path.Combine(Directory, name);
        internal void Go() => File.WriteAllText(PathOf("go"), "");
        internal Task StartedAsync() => TestWait.UntilAsync(() => File.Exists(PathOf("started")));
        internal bool ProcessLives() => System.IO.Directory.Exists("/proc/" + File.ReadAllLines(PathOf("pid"))[0]);

        /// <summary>A command of the fixture's run, whose accepted call is already running as in RunWorker.</summary>
        internal async Task<(Guid Id, Task<ForegroundCommands.Outcome> Outcome)> RunAsync(string command, TimeSpan? moveAfter = null, CancellationToken run = default)
        {
            var accepted = await AcceptAsync(command, moveAfter);
            return (accepted.ExecutionId, Commands.ExecuteAsync(accepted, Runtime, run));
        }

        /// <summary>A call of the fixture's run that this server follows itself; <paramref name="call"/> is its work.</summary>
        internal async Task<(Guid Id, Task<(string? Result, string? Receipt)> Outcome)> HoldAsync(Func<IHeldCall, Task<string>> call, TimeSpan? moveAfter = null,
            CancellationToken run = default, bool succeeds = true, bool runtime = true, BackgroundStart start = default)
        {
            var accepted = await AcceptAsync("a long call", moveAfter) with { Start = start };
            return (accepted.ExecutionId, Commands.HoldAsync(accepted, runtime ? Runtime : null, streams: false, call,
                result => new(succeeds ? "succeeded" : "execution_failed", result, "", succeeds ? 0 : null, succeeds ? null : "It failed."), run));
        }

        private async Task<ForegroundCommands.Command> AcceptAsync(string command, TimeSpan? moveAfter)
        {
            _claim ??= (await RunWorker.ClaimAsync(Fixture.ConnectionString))!;
            var id = Guid.NewGuid();
            await ExecuteAsync(Fixture.ConnectionString, """
                INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,started_at)
                SELECT @id,run.owner_user_id,conversation.agent_id,run.conversation_id,run.id,next.value,next.value,'call_' || next.value,'test command','running',clock_timestamp()
                FROM runs run JOIN conversations conversation ON conversation.id=run.conversation_id,
                    LATERAL (SELECT count(*)::integer+1 AS value FROM tool_executions WHERE run_id=run.id) next
                WHERE run.id=@value::uuid;
                """, id, Fixture.RunId);
            var roots = Workspace.AgentRoots();
            var root = roots.Prepare(await roots.ResolveAsync(Fixture.UserId, Fixture.AgentId, Fixture.ConversationId, CancellationToken.None));
            return new(_claim, Fixture.AgentId, root, id, command, TimeSpan.FromMinutes(1), ExecTool.MaxOutputBytes, moveAfter);
        }

        internal Task<ForegroundCommands.Move> MoveAsync(Guid id) =>
            Commands.MoveAsync(Fixture.UserId, Fixture.ConversationId, id, CancellationToken.None).WaitAsync(MoveDeadline);

        internal Task<long> CountAsync(string sql, Guid id) => ScalarAsync<long>(Fixture.ConnectionString, sql, id);
        internal Task<long> JobsAsync() => CountAsync("SELECT count(*) FROM exec_jobs WHERE conversation_id=@id", Fixture.ConversationId);
        internal Task<long> NoticesAsync() => CountAsync("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND kind='exec_job'", Fixture.ConversationId);
        internal Task<string?> JobStatusAsync(Guid id) => ScalarAsync<string>(Fixture.ConnectionString, "SELECT status FROM exec_jobs WHERE id=@id", id);
        internal Task SettledAsync(Guid id) => TestWait.UntilAsync(async () =>
            await CountAsync("SELECT count(*) FROM exec_jobs WHERE id=@id AND completed_at IS NOT NULL AND process_settled_at IS NOT NULL", id) == 1);

        /// <summary>Nothing of any command is left: no process, no hold on the owner's Pod.</summary>
        internal async Task AssertNothingLeftAsync()
        {
            await TestWait.UntilAsync(() => Runtime.Files.State().Occupied == 0 && Owners.LiveLeases == 0);
            Assert.False(ProcessLives());
        }

        public async ValueTask DisposeAsync()
        {
            await Worker.StopAsync(CancellationToken.None);
            Worker.Dispose();
            await Runtime.DisposeAsync();
            Cancellations.Dispose();
            _broadcaster.Dispose();
            _wakeSignal.Dispose();
            _jobSignal.Dispose();
            await PostgresTestSupport.DeleteUsers(Fixture.ConnectionString, Fixture.UserId);
            System.IO.Directory.Delete(Workspace.ManagedRootPath, true);
        }
    }

    private static readonly TimeSpan MoveDeadline = TimeSpan.FromSeconds(30);
    // Notes its process, says "before", and says "after" once the test writes "go".
    private const string MovedCommand = "echo $$ >> pid; printf before; touch started; while [ ! -e go ]; do sleep 0.02; done; printf after; echo $$ >> pid";

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class MovedCommandPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AMovedCommandGoesOnAsOneJobWithItsWholeOutputAndOneNotice()
        {
            await using var rig = await MoveRig.StartAsync();
            var (id, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            Assert.True(rig.Commands.IsRunning(rig.Fixture.UserId, rig.Fixture.ConversationId, id));
            // Neither another account nor another conversation reaches it.
            Assert.False(rig.Commands.IsRunning(Guid.NewGuid(), rig.Fixture.ConversationId, id));
            Assert.Equal(ForegroundCommands.MoveState.NotFound,
                (await rig.Commands.MoveAsync(Guid.NewGuid(), rig.Fixture.ConversationId, id, CancellationToken.None)).State);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            var receipt = (await outcome.WaitAsync(MoveDeadline)).Receipt!;

            using (var told = JsonDocument.Parse(receipt))
            {
                Assert.Equal(("running", true, id), (told.RootElement.GetProperty("status").GetString(),
                    told.RootElement.GetProperty("background").GetBoolean(), told.RootElement.GetProperty("job_id").GetGuid()));
                Assert.Contains("It was not restarted", told.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
                Assert.Equal(ExecJobStore.JobOutputPath(rig.Fixture.ConversationId, id, "stdout.log"), told.RootElement.GetProperty("stdout_path").GetString());
            }
            Assert.False(rig.Commands.IsRunning(rig.Fixture.UserId, rig.Fixture.ConversationId, id));
            Assert.Equal("running", await rig.JobStatusAsync(id));
            Assert.Equal(1L, await rig.CountAsync("""
                SELECT count(*) FROM exec_jobs job JOIN tool_executions tool ON tool.id=job.tool_execution_id
                WHERE job.id=@id AND tool.id=@id AND job.moved AND job.steer_on_complete AND tool.status='succeeded'
                """, id));
            // The run ends, and with it everything of its scope. The command is not of it any more.
            await ((IExecRuntime)rig.Runtime).CloseInteractiveSessionsAsync(rig.Fixture.AgentId, rig.Fixture.RunId, CancellationToken.None).WaitAsync(MoveDeadline);
            Assert.True(rig.ProcessLives());
            Assert.Equal(0L, await rig.NoticesAsync());

            rig.Go();
            await rig.SettledAsync(id);

            Assert.Equal("succeeded", await rig.JobStatusAsync(id));
            Assert.Equal("beforeafter", await File.ReadAllTextAsync(rig.PathOf(ExecJobStore.JobOutputPath(rig.Fixture.ConversationId, id, "stdout.log"))));
            Assert.Equal(11L, await rig.CountAsync("SELECT stdout_bytes FROM exec_jobs WHERE id=@id AND exit_code=0", id));
            var processes = await File.ReadAllLinesAsync(rig.PathOf("pid"));
            Assert.Equal(2, processes.Length);
            Assert.Equal(processes[0], processes[1]);
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            // The notice is the result: nothing has to be asked for.
            var notice = (await ScalarAsync<string>(rig.Fixture.ConnectionString, "SELECT content FROM conversation_wakes WHERE source_id=@id AND kind='exec_job'", id))!;
            Assert.Contains($"Job ID: {id:D}\nStatus: succeeded\n", notice, StringComparison.Ordinal);
            Assert.Contains("Exit code: 0\n", notice, StringComparison.Ordinal);
            Assert.Contains($"stdout, complete (11 bytes in {ExecJobStore.JobOutputPath(rig.Fixture.ConversationId, id, "stdout.log")}):\nbeforeafter\n", notice, StringComparison.Ordinal);
            Assert.DoesNotContain("Use exec_status", notice, StringComparison.Ordinal);
            // What the model was given stays as it was, and a late second click changes nothing.
            Assert.Equal(receipt, await ScalarAsync<string>(rig.Fixture.ConnectionString, "SELECT provider_result_content FROM tool_executions WHERE id=@id", id));
            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            Assert.Equal((1L, 1L, 1), (await rig.JobsAsync(), await rig.NoticesAsync(), rig.Runtime.Moves));
            await rig.AssertNothingLeftAsync();
        }

        [PostgreSqlFact]
        public async Task CommandsThatEndCloseTogetherWakeTheConversationForOneTurn()
        {
            await using var rig = await MoveRig.StartAsync();
            var ids = new List<Guid>();
            foreach (var word in new[] { "first", "second" })
            {
                var (id, outcome) = await rig.RunAsync($"echo $$ >> pid; touch started; while [ ! -e go ]; do sleep 0.02; done; printf {word}-output; exit 4");
                Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
                await outcome.WaitAsync(MoveDeadline);
                ids.Add(id);
            }
            await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@id", rig.Fixture.RunId);
            rig.Go();
            foreach (var id in ids) await rig.SettledAsync(id);

            using var signal = new ConversationWakeSignal();
            var store = new ConversationWakeStore(PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused"), signal);
            var later = DateTime.UtcNow.AddSeconds(5);
            var due = Assert.IsType<ConversationWakeCandidate>(await store.PeekDueAsync(rig.Fixture.UserId, later, CancellationToken.None));
            Assert.Equal(2, due.Wakes.Count);
            Task<ConversationWakeQueuedRun?> QueueAsync() =>
                store.TryQueueDueRunAsync(rig.Fixture.UserId, rig.Fixture.ConversationId, due.ProviderType, due.ChannelOriginEventId, later, CancellationToken.None);
            var turn = Assert.IsType<ConversationWakeQueuedRun>(await QueueAsync());
            Assert.Null(await QueueAsync());
            var input = (await ScalarAsync<string>(rig.Fixture.ConnectionString, "SELECT content FROM messages WHERE run_id=@id AND role='user'", turn.RunId))!;
            foreach (var (id, word) in ids.Zip(["first", "second"]))
            {
                Assert.Contains($"Job ID: {id:D}\nStatus: failed\n", input, StringComparison.Ordinal);
                Assert.Contains($":\n{word}-output\n", input, StringComparison.Ordinal);
            }
            Assert.Equal(2L, await rig.CountAsync("SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND kind='exec_job' AND delivered_at IS NOT NULL", rig.Fixture.ConversationId));
        }

        [PostgreSqlFact]
        public async Task TwoClicksAndTheAgentsSettingMoveTheCommandOnce()
        {
            await using var rig = await MoveRig.StartAsync();
            var hold = new TaskCompletionSource();
            rig.Runtime.AfterMove = _ => hold.Task;
            var (id, outcome) = await rig.RunAsync(MovedCommand, moveAfter: TimeSpan.FromMilliseconds(100));
            await rig.StartedAsync();
            var clicks = new[] { rig.MoveAsync(id), rig.MoveAsync(id) };
            await TestWait.UntilAsync(() => rig.Runtime.Moves > 0);
            await Task.Delay(200);
            hold.SetResult();

            Assert.All(await Task.WhenAll(clicks), move => Assert.Equal(ForegroundCommands.MoveState.Moved, move.State));
            Assert.NotNull((await outcome.WaitAsync(MoveDeadline)).Receipt);
            rig.Go();
            await rig.SettledAsync(id);
            Assert.Equal((1, 1L, 1L), (rig.Runtime.Moves, await rig.JobsAsync(), await rig.NoticesAsync()));
        }

        [PostgreSqlFact]
        public async Task TheAgentsSettingMovesTheCommandWithoutAClick()
        {
            await using var rig = await MoveRig.StartAsync();
            var (id, outcome) = await rig.RunAsync(MovedCommand, moveAfter: TimeSpan.FromMilliseconds(300));
            var receipt = (await outcome.WaitAsync(MoveDeadline)).Receipt!;
            Assert.Contains("as this agent is set up", receipt, StringComparison.Ordinal);
            rig.Go();
            await rig.SettledAsync(id);
            Assert.Equal("succeeded", await rig.JobStatusAsync(id));
        }

        // Steer: the message reaches the agent between its steps, so a command that would hold it back goes on in the background.
        [PostgreSqlFact]
        public async Task AMessageForTheWorkingAgentMovesACommandThatHasRunForAWhile()
        {
            await using var rig = await MoveRig.StartAsync();
            Task MessageAsync(string id) => ExecuteAsync(rig.Fixture.ConnectionString, """
                INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,id,@value,'Change of plan','boundary','pending' FROM runs WHERE id=@id;
                """, rig.Fixture.RunId, id);
            // Given while the command is young: it still has its first seconds to end by itself.
            var started = TimeProvider.System.GetTimestamp();
            var (young, first) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            await MessageAsync("early");
            rig.Steering.NotifyMessageAccepted(rig.Fixture.RunId);
            Assert.Contains("The user sent a message for this turn", (await first.WaitAsync(MoveDeadline)).Receipt, StringComparison.Ordinal);
            Assert.True(TimeProvider.System.GetElapsedTime(started) >= ForegroundCommands.MakeWayAfter);

            // Without a message a command keeps running in the foreground; one that is given later moves it at once.
            await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE run_steering_requests SET delivery_status='delivered', delivered_at=clock_timestamp() WHERE run_id=@id", rig.Fixture.RunId);
            var (old, second) = await rig.RunAsync(MovedCommand);
            await Task.Delay(ForegroundCommands.MakeWayAfter + TimeSpan.FromMilliseconds(500));
            rig.Steering.NotifyMessageAccepted(rig.Fixture.RunId);
            await Task.Delay(200);
            Assert.False(second.IsCompleted);
            await MessageAsync("late");
            rig.Steering.NotifyMessageAccepted(rig.Fixture.RunId);
            Assert.NotNull((await second.WaitAsync(TimeSpan.FromSeconds(3))).Receipt);
            rig.Go();
            await rig.SettledAsync(young);
            await rig.SettledAsync(old);
            Assert.Equal((2, 2L), (rig.Runtime.Moves, await rig.JobsAsync()));
        }

        // The command ends by itself while the user clicks. Its result reaches the model once: as the call's own, or as the job's.
        [PostgreSqlFact]
        public async Task AnEndAndAClickAtTheSameMomentGiveOneResult()
        {
            await using var rig = await MoveRig.StartAsync();
            const int Rounds = 24;
            var moved = 0;
            for (var round = 0; round < Rounds; round++)
            {
                var (id, outcome) = await rig.RunAsync($"echo $$ >> pid; sleep 0.0{round % 8}; printf done-{round}");
                var move = rig.MoveAsync(id);
                var (state, result) = ((await move).State, await outcome.WaitAsync(MoveDeadline));

                if (result.Receipt is not null)
                {
                    moved++;
                    Assert.Equal(ForegroundCommands.MoveState.Moved, state);
                    await rig.SettledAsync(id);
                    Assert.Equal("succeeded", await rig.JobStatusAsync(id));
                    Assert.Equal($"done-{round}", await File.ReadAllTextAsync(rig.PathOf(ExecJobStore.JobOutputPath(rig.Fixture.ConversationId, id, "stdout.log"))));
                }
                else
                {
                    Assert.NotEqual(ForegroundCommands.MoveState.Moved, state);
                    Assert.Equal(("succeeded", $"done-{round}"), (result.Result!.Status, result.Result.Stdout));
                    Assert.Equal(0L, await rig.CountAsync("SELECT count(*) FROM exec_jobs WHERE id=@id", id));
                }
                Assert.Equal((moved, moved), ((int)await rig.JobsAsync(), (int)await rig.NoticesAsync()));
            }
            Assert.Equal(Rounds, (await File.ReadAllLinesAsync(rig.PathOf("pid"))).Length);
            await rig.AssertNothingLeftAsync();
        }

        public enum StopAt { TheRequest, TheSavedRun, AfterTheMove }

        [PostgreSqlTheory]
        [InlineData(StopAt.TheRequest)]
        [InlineData(StopAt.TheSavedRun)]
        [InlineData(StopAt.AfterTheMove)]
        public async Task AStopBetweenTheStepsEndsTheCommandAndALaterOneLeavesIt(StopAt stopped)
        {
            await using var rig = await MoveRig.StartAsync();
            using var run = new CancellationTokenSource();
            var (id, outcome) = await rig.RunAsync(MovedCommand, run: run.Token);
            await rig.StartedAsync();
            if (stopped != StopAt.AfterTheMove)
                // The Pod has moved the command, and the server has not saved it yet.
                rig.Runtime.AfterMove = async _ =>
                {
                    if (stopped == StopAt.TheRequest) await run.CancelAsync();
                    else await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id", rig.Fixture.RunId);
                };

            var move = await rig.MoveAsync(id);

            if (stopped == StopAt.AfterTheMove)
            {
                Assert.NotNull((await outcome.WaitAsync(MoveDeadline)).Receipt);
                await run.CancelAsync();
                await Task.Delay(200);
                Assert.True(rig.ProcessLives());
                Assert.Equal("running", await rig.JobStatusAsync(id));
                // Its own Cancel ends it.
                rig.Cancellations.Cancel(id);
                await rig.SettledAsync(id);
                Assert.Equal("cancelled", await rig.JobStatusAsync(id));
                Assert.Equal(1L, await rig.NoticesAsync());
            }
            else
            {
                Assert.Equal(ForegroundCommands.MoveState.Ended, move.State);
                if (stopped == StopAt.TheRequest) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outcome.WaitAsync(MoveDeadline));
                else
                {
                    var result = (await outcome.WaitAsync(MoveDeadline)).Result!;
                    Assert.Equal(("execution_failed", "The command was stopped together with its run."), (result.Status, result.Error));
                }
                Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            }
            Assert.Single(await File.ReadAllLinesAsync(rig.PathOf("pid")));
            await rig.AssertNothingLeftAsync();
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStoppingServerEndsTheCommandInWhateverStepItsMoveIs(bool betweenTheSteps)
        {
            await using var rig = await MoveRig.StartAsync();
            var (id, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            if (betweenTheSteps)
            {
                var (answered, stopping) = (new TaskCompletionSource(), new TaskCompletionSource());
                rig.Runtime.AfterMove = _ => { answered.SetResult(); return stopping.Task; };
                var move = rig.MoveAsync(id);
                await answered.Task.WaitAsync(MoveDeadline);
                var stop = rig.Worker.StopAsync(CancellationToken.None);
                Assert.False(stop.IsCompleted);
                stopping.SetResult();
                await stop.WaitAsync(MoveDeadline);
                Assert.Equal(ForegroundCommands.MoveState.Ended, (await move).State);
                Assert.Equal("execution_failed", (await outcome.WaitAsync(MoveDeadline)).Result!.Status);
                Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            }
            else
            {
                Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
                await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(MoveDeadline);
                Assert.Equal("interrupted", await rig.JobStatusAsync(id));
                Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            }
            Assert.Single(await File.ReadAllLinesAsync(rig.PathOf("pid")));
            await rig.AssertNothingLeftAsync();
            // Once it stops, nothing more can move.
            File.Delete(rig.PathOf("started"));
            var (later, rest) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            Assert.Equal(ForegroundCommands.MoveState.Refused, (await rig.MoveAsync(later)).State);
            rig.Go();
            Assert.Equal("beforeafter", (await rest.WaitAsync(MoveDeadline)).Result!.Stdout);
        }

        [PostgreSqlFact]
        public async Task AnEnvironmentOfTheEarlierReleaseKeepsTheCommandInTheForegroundAndSaysSo()
        {
            await using var rig = await MoveRig.StartAsync(directory => new(directory) { EarlierRelease = true });
            var (id, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();

            var move = await rig.MoveAsync(id);

            Assert.Equal((ForegroundCommands.MoveState.Refused, ForegroundCommands.OldEnvironmentError), (move.State, move.Error));
            Assert.False(outcome.IsCompleted);
            Assert.True(rig.Commands.IsRunning(rig.Fixture.UserId, rig.Fixture.ConversationId, id));
            rig.Go();
            Assert.Equal("beforeafter", (await outcome.WaitAsync(MoveDeadline)).Result!.Stdout);
            Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            await rig.AssertNothingLeftAsync();
        }

        [PostgreSqlFact]
        public async Task AtTheOwnersMostBackgroundCommandsItStaysInTheForeground()
        {
            await using var rig = await MoveRig.StartAsync(policy: new(1, 1, 8, 1));
            var (first, _) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(first)).State);
            File.Delete(rig.PathOf("started"));
            var (second, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();

            var refused = await rig.MoveAsync(second);

            Assert.Equal(ForegroundCommands.MoveState.Refused, refused.State);
            Assert.Contains("1 is the most", refused.Error, StringComparison.Ordinal);
            rig.Go();
            Assert.Equal("beforeafter", (await outcome.WaitAsync(MoveDeadline)).Result!.Stdout);
            await rig.SettledAsync(first);
            Assert.Equal(1L, await rig.JobsAsync());
        }

        // The answer was lost, so the move may have happened. It is asked for again, not the command run again.
        [PostgreSqlFact]
        public async Task AMoveWhoseAnswerWasLostIsAskedForAgain()
        {
            await using var rig = await MoveRig.StartAsync();
            var (id, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            rig.Runtime.AfterMove = _ => rig.Runtime.Moves == 1 ? throw new HttpRequestException("The connection broke.") : Task.CompletedTask;

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);

            Assert.NotNull((await outcome.WaitAsync(MoveDeadline)).Receipt);
            Assert.Equal(2, rig.Runtime.Moves);
            rig.Go();
            await rig.SettledAsync(id);
            Assert.Equal((1L, 1L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            Assert.Equal(2, (await File.ReadAllLinesAsync(rig.PathOf("pid"))).Length);
        }

        // Both answers were lost: for the Pod the command is a background job, for the server it is still the run's. A Stop
        // ends it, and the run's own end, which looks only at the run's commands, comes after that.
        [PostgreSqlFact]
        public async Task AStopAfterAMoveWithoutAnAnswerWaitsForTheCommandsEnd()
        {
            await using var rig = await MoveRig.StartAsync();
            using var run = new CancellationTokenSource();
            var (id, outcome) = await rig.RunAsync("trap '' TERM; " + MovedCommand, run: run.Token);
            await rig.StartedAsync();
            rig.Runtime.AfterMove = _ => throw new HttpRequestException("The connection broke.");

            var move = await rig.MoveAsync(id);
            Assert.Equal((ForegroundCommands.MoveState.Refused, 2), (move.State, rig.Runtime.Moves));
            Assert.False(outcome.IsCompleted);
            await run.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outcome.WaitAsync(MoveDeadline));

            Assert.Equal(0, rig.Runtime.Files.State().Occupied);
            Assert.False(rig.ProcessLives());
            Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
        }

        [PostgreSqlFact]
        public async Task AMoveThatCannotBeSavedEndsTheCommandInsteadOfLosingIt()
        {
            await using var proxy = new DatabaseConnectionProxy(PostgreSqlFactAttribute.ConnectionString!);
            await using var rig = await MoveRig.StartAsync(serverConnection: proxy.ConnectionString);
            var (id, outcome) = await rig.RunAsync(MovedCommand);
            await rig.StartedAsync();
            rig.Runtime.AfterMove = _ => { proxy.Refusing = true; return Task.CompletedTask; };

            Assert.Equal(ForegroundCommands.MoveState.Ended, (await rig.MoveAsync(id)).State);

            var result = (await outcome.WaitAsync(MoveDeadline)).Result!;
            Assert.Equal("execution_failed", result.Status);
            Assert.Contains("could not be saved. It was not run again.", result.Error, StringComparison.Ordinal);
            proxy.Refusing = false;
            Assert.Equal((0L, 0L), (await rig.JobsAsync(), await rig.NoticesAsync()));
            await rig.AssertNothingLeftAsync();
        }

        // With an HTTP provider the calls of one response run in order. The later ones may count on the moved one's result.
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LaterCallsOfTheStepAreNotStartedAndTheNextRequestOnlyAdds(bool subagent)
        {
            await using var rig = await MoveRig.StartAsync();
            var requests = new List<JsonElement>();
            using var client = new HttpClient(new StubHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                requests.Add(body.RootElement.Clone());
                return Sse(HttpStatusCode.OK, requests.Count switch
                {
                    1 => ToolCallsStream([ExecCall(0, "long", MovedCommand), ExecCall(1, "after-1", "touch second"), ExecCall(2, "after-2", "touch third")]),
                    2 => ToolStream("next-step", ExecTool.Name, "{\"command\":\"touch fourth\",\"background\":false}"),
                    _ => TextStream("The build runs. I will report its result.")
                });
            }));
            var (executor, _, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
            var running = ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspace, client,
                await ClaimForProviderAsync(rig.Fixture, ProviderTypes.LlamaCpp) with { ParentConversationId = subagent ? Guid.NewGuid() : null },
                providerTurnExecutor: executor, providerPromptMetrics: new ToolCountingMetrics(),
                providerDisplayName: label, execRuntime: rig.Runtime, foregroundCommands: rig.Commands);
            if (await Task.WhenAny(running, rig.StartedAsync()) == running)
            {
                await running;
                Assert.Fail("The run ended without its command: " + string.Join("\n", requests.Select(request => request.GetProperty("messages").EnumerateArray().Last().GetRawText())));
            }
            await rig.StartedAsync();
            var id = await ScalarAsync<Guid>(rig.Fixture.ConnectionString, "SELECT id FROM tool_executions WHERE run_id=@id AND status='running'", rig.Fixture.RunId);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.MoveAsync(id)).State);
            await running.WaitAsync(MoveDeadline);

            Assert.Equal(3, requests.Count);
            var added = AssertExtends(requests[0], requests[1]);
            _ = AssertExtends(requests[1], requests[2]);
            Assert.Equal(["assistant", "tool", "tool", "tool"], added.Select(message => message.GetProperty("role").GetString()));
            string Told(int message) => JsonDocument.Parse(added[message].GetProperty("content").GetString()!).RootElement.GetProperty("status").GetString()!;
            Assert.Equal(["running", "not_started", "not_started"], new[] { Told(1), Told(2), Told(3) });
            Assert.False(File.Exists(rig.PathOf("second")));
            Assert.False(File.Exists(rig.PathOf("third")));
            Assert.True(File.Exists(rig.PathOf("fourth"))); // The next step runs as always.
            Assert.Equal(["succeeded", "execution_failed", "execution_failed", "succeeded"],
                (await ReadToolExecutions(rig.Fixture.ConnectionString, rig.Fixture.RunId)).Select(tool => tool.Status));
            Assert.Equal("succeeded", (await ReadState(rig.Fixture.ConnectionString, rig.Fixture.RunId, rig.Fixture.ConversationId)).Status);
            // The turn is over and the command is not.
            Assert.True(rig.ProcessLives());
            rig.Go();
            await rig.SettledAsync(id);
            Assert.Equal(("succeeded", 1L), (await rig.JobStatusAsync(id), await rig.NoticesAsync()));
        }

        // Codex and Claude Code ask for one call at a time. Harness tells the calls of one response by the step their bridge names;
        // an owner Pod of the earlier release names none, and then every call starts.
        [PostgreSqlTheory]
        [InlineData("1", "1", true)]
        [InlineData("1", "2", false)]
        [InlineData(null, null, false)]
        public async Task ANativeProvidersLaterCallsOfTheStepAreNotStarted(string? firstStep, string? secondStep, bool sameStep)
        {
            await using var rig = await MoveRig.StartAsync();
            await ConfigureCodexProvider(rig.Fixture);
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                foreach (var (callId, command, step) in new[] { ("long", MovedCommand, firstStep), ("next", "touch second", secondStep) })
                {
                    await request.ToolCallStartedCallback!(new HarnessToolCallStart(callId, ExecTool.Name));
                    // The second one never moves itself, however slow the machine is.
                    var arguments = callId == "long" ? JsonSerializer.Serialize(new { command }) : JsonSerializer.Serialize(new { command, background = false });
                    results.Add(await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall(callId, ExecTool.Name, arguments), [], step), token));
                }
                return new HarnessTurnResult("thread", "turn", "Finished", null, [], new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
            });
            using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request")));
            // The setting as the run's claim read it, with a wait no test could use in the product.
            await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE agents SET background_after_seconds=7 WHERE id=@id", rig.Fixture.AgentId);
            var claim = (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString))!;
            Assert.Equal(7, claim.BackgroundAfterSeconds);
            var running = ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Workspace, client, claim with { BackgroundAfterSeconds = 1 },
                providerTurnExecutor: executor, execRuntime: rig.Runtime, foregroundCommands: rig.Commands,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

            await running.WaitAsync(MoveDeadline);

            Assert.Equal(2, results.Count);
            Assert.True(results[0].Success);
            Assert.Contains("had run for 1 second, so Harness moved it", results[0].Content, StringComparison.Ordinal);
            Assert.Equal((!sameStep, !sameStep), (results[1].Success, File.Exists(rig.PathOf("second"))));
            Assert.Equal(sameStep, results[1].Content.Contains("\"status\":\"not_started\"", StringComparison.Ordinal));
            Assert.Equal(1L, await rig.JobsAsync());
        }
    }
}
