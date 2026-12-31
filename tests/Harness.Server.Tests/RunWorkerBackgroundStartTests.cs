using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Calls that the model itself starts in the background, and the files that calls make there (docs/execution.md "Starting a call in
// the background", "Files made in the background"). What a moved call does after its move is RunWorkerMovedCommandTests' subject.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>A picture provider whose pictures are ready when the test says so.</summary>
    private sealed class GatedImageProvider : IProviderPlugin, IProviderImageGenerationCapability
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;
        internal int Started => Volatile.Read(ref _started);
        internal string? Failure { get; init; }
        internal void Finish() => _ready.TrySetResult();
        public ProviderPluginDescriptor Descriptor { get; } = new("gated-images", "Gated images", ProviderCapabilities.ImageGeneration, []);
        public async Task<ProviderGeneratedImage> GenerateAsync(ProviderConfig provider, ProviderImageGenerationRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _started);
            await _ready.Task.WaitAsync(cancellationToken);
            return Failure is null ? new(GeneratedImageSanitizerTests.CreatePng(metadata: false), "image/png", 1024, 1024, 42) : throw new ArgumentException(Failure);
        }
        public Task<ProviderGeneratedImage> UpscaleAsync(ProviderConfig provider, ProviderImageUpscaleRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>A conversation whose turns a scripted HTTP model answers, on one server with its job worker and a picture provider.</summary>
    private sealed class BackgroundRig(MoveRig moves, GatedImageProvider pictures, VideoStandIn? videos = null) : IAsyncDisposable
    {
        private readonly ConversationWakeSignal _signal = new();
        private readonly AssistantDeltaBroadcaster _broadcaster = new();
        internal AssistantDeltaBroadcaster Broadcaster => _broadcaster;
        internal MoveRig Moves { get; } = moves;
        internal Fixture Fixture => Moves.Fixture;
        internal GatedImageProvider Pictures { get; } = pictures;
        internal List<JsonElement> Requests { get; } = [];
        internal ConversationWakeStore Wakes => field ??= new(PostgresTestSupport.Configuration(Fixture.ConnectionString, "unused", "unused"), _signal);
        private AssistantAttachmentService Attachments => field ??= CreateAttachments();

        internal static async Task<BackgroundRig> StartAsync(ExecJobSchedulingPolicy? policy = null, string? failure = null, VideoStandIn? videos = null) =>
            new(await MoveRig.StartAsync(policy: policy), new() { Failure = failure }, videos);

        private AssistantAttachmentService CreateAttachments()
        {
            var registry = new StaticImageGenerationRegistry(Fixture.UserId, new ProviderConfig(Guid.NewGuid(), Fixture.UserId, "Images",
                videos is null ? Pictures.Descriptor.Type : ProviderTypes.Automatic1111, videos?.BaseAddress ?? new Uri("http://images.invalid/"), "checkpoint",
                TimeSpan.FromSeconds(60), true, 0));
            var adapters = new ProviderAdapterCatalog(videos is null ? [Pictures] : [new Automatic1111ProviderAdapter(new(videos))]);
            return new(PostgresTestSupport.Configuration(Fixture.ConnectionString, "unused", "unused"), new ProviderSpeechService(registry, adapters),
                new ProviderImageGenerationService(registry, adapters), new MediaMemoryGate(), videos: new(registry, adapters));
        }

        /// <summary>The conversation's queued run, with one answer of the model for each of its requests.</summary>
        internal async Task<Guid> TurnAsync(params Func<Task<string>>[] answers)
        {
            var next = 0;
            using var client = new HttpClient(new StubHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Requests.Add(body.RootElement.Clone());
                Assert.True(next < answers.Length, "The turn asked the model once more: " + RequestMessages(body.RootElement).Last().GetRawText());
                return Sse(HttpStatusCode.OK, await answers[next++]());
            }));
            var (executor, _, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
            var claim = await ClaimForProviderAsync(Fixture, ProviderTypes.LlamaCpp);
            await ExecuteClaimedRunAsync(Fixture.ConnectionString, null, Moves.Workspace, client, claim, providerTurnExecutor: executor,
                providerPromptMetrics: new ToolCountingMetrics(), providerDisplayName: label, execRuntime: Moves.Runtime, foregroundCommands: Moves.Commands,
                assistantAttachments: Attachments, conversationWakeStore: Wakes, execJobStore: Jobs, deltaBroadcaster: _broadcaster);
            Assert.Equal(answers.Length, next);
            Assert.Equal("succeeded", (await ReadState(Fixture.ConnectionString, claim.Id, Fixture.ConversationId)).Status);
            return claim.Id;
        }

        internal ExecJobStore Jobs => field ??= new(PostgresTestSupport.Configuration(Fixture.ConnectionString, "unused", "unused"),
            Moves.Workspace.AgentRoots(), Moves.JobSignal, _broadcaster, Moves.Cancellations);

        internal async Task<bool> WakeAsync() => await Wakes.TryQueueDueRunAsync(Fixture.UserId, Fixture.ConversationId, ProviderTypes.LlamaCpp, null,
            DateTime.UtcNow.AddSeconds(5), CancellationToken.None) is not null;

        internal async Task<Guid[]> JobIdsAsync() => await RowsAsync("SELECT id FROM exec_jobs WHERE conversation_id=@id ORDER BY created_at, id", reader => reader.GetGuid(0));

        internal async Task FinishAsync()
        {
            Pictures.Finish();
            foreach (var id in await JobIdsAsync()) await Moves.SettledAsync(id);
            // A notice is due a second after its job ended, so that several that end together arrive together.
            await ExecuteAsync(Fixture.ConnectionString, "UPDATE conversation_wakes SET wake_at=LEAST(wake_at,clock_timestamp()) WHERE conversation_id=@id", Fixture.ConversationId);
        }

        /// <summary>The pictures of each reply, in the order of the replies; a picture without one is null's.</summary>
        internal async Task<(Guid? Run, int Pictures)[]> AttachedAsync() => await RowsAsync("""
            SELECT message.run_id, count(*)::integer FROM message_attachments file LEFT JOIN messages message ON message.id=file.message_id
            WHERE file.conversation_id=@id AND file.source_tool_execution_id IS NOT NULL
            GROUP BY message.run_id ORDER BY min(message.created_at) NULLS LAST
            """, reader => (reader.IsDBNull(0) ? (Guid?)null : reader.GetGuid(0), reader.GetInt32(1)));

        internal Task<string?> ReplyAsync(Guid run) => ScalarAsync<string>(Fixture.ConnectionString,
            "SELECT content FROM messages WHERE run_id=@id AND role='assistant' ORDER BY run_sequence DESC LIMIT 1", run);

        private async Task<T[]> RowsAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
        {
            await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", Fixture.ConversationId);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<T>();
            while (await reader.ReadAsync()) rows.Add(read(reader));
            return [.. rows];
        }

        public async ValueTask DisposeAsync()
        {
            Pictures.Finish();
            _signal.Dispose();
            _broadcaster.Dispose();
            await Moves.DisposeAsync();
        }
    }

    private static object PictureCall(int index, string id, bool background = false, bool yields = false) => FunctionCall(index, id, ImageGenerateTool.Name,
        new { prompt = "A mountain", negative_prompt = "blur", background, @yield = yields });

    private static void AssertSays(string expected, JsonElement message)
    {
        var text = message.GetProperty("content").GetString()!;
        Assert.True(text.Contains(expected, StringComparison.Ordinal), $"Without \"{expected}\": {text}");
    }

    private static Func<Task<string>> Say(string text) => () => Task.FromResult(TextStream(text));
    private static Func<Task<string>> Call(params object[] calls) => () => Task.FromResult(ToolCallsStream(calls));

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class BackgroundStartPostgreSqlCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACallStartedInTheBackgroundIsAJobBeforeItsWorkBegins(bool yields)
        {
            await using var rig = await MoveRig.StartAsync();
            var end = new TaskCompletionSource<string>();
            var began = new TaskCompletionSource<(string?, bool)>();
            var (id, outcome) = await rig.HoldAsync(async call =>
            {
                began.SetResult((await ScalarAsync<string>(rig.Fixture.ConnectionString,
                    "SELECT job.status || ' ' || tool.status FROM exec_jobs job JOIN tool_executions tool ON tool.id=job.id WHERE job.conversation_id=@id",
                    rig.Fixture.ConversationId), await call.AnsweredAsync()));
                return await end.Task;
            }, start: new(true, yields));

            var receipt = JsonNode.Parse((await outcome.WaitAsync(MoveDeadline)).Receipt!)!;
            Assert.Equal((id, "running", true), ((Guid)receipt["job_id"]!, (string?)receipt["status"], (bool)receipt["background"]!));
            Assert.StartsWith("Started in the background.", (string?)receipt["message"], StringComparison.Ordinal);
            Assert.Equal(yields, ((string)receipt["message"]!).Contains(BackgroundStart.TurnEnds, StringComparison.Ordinal));
            Assert.Equal(("running succeeded", false), await began.Task.WaitAsync(MoveDeadline));
            Assert.Equal(yields ? 1L : 0L, await rig.CountAsync("SELECT count(*) FROM exec_jobs WHERE id=@id AND moved AND yielded", id));

            end.SetResult("The whole result.");
            await rig.SettledAsync(id);
            Assert.Equal(("succeeded", 1L), (await rig.JobStatusAsync(id), await rig.NoticesAsync()));
            Assert.Contains("The whole result.", await NoticeAsync(rig, id), StringComparison.Ordinal);
        }

        [PostgreSqlFact]
        public async Task ACallThatCannotBecomeAJobIsNotStarted()
        {
            await using var rig = await MoveRig.StartAsync(policy: new(2, 2, 64, 1));
            var end = new TaskCompletionSource<string>();
            var (first, outcome) = await rig.HoldAsync(_ => end.Task, start: new(true, false));
            await outcome.WaitAsync(MoveDeadline);
            var began = false;
            var (second, refused) = await rig.HoldAsync(_ => { began = true; return Task.FromResult(""); }, start: new(true, true));

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => refused.WaitAsync(MoveDeadline));

            Assert.StartsWith("Nothing was started: you already have 1 background command", error.Message, StringComparison.Ordinal);
            Assert.False(began);
            Assert.Null(await rig.JobStatusAsync(second));
            end.SetResult("");
            await rig.SettledAsync(first);
            Assert.Equal(1L, await rig.NoticesAsync());
        }

        // The whole of it with an HTTP provider: the response's other calls run, the turn ends without another request, and the result
        // starts the turn that shows the picture.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATurnThatYieldsEndsAfterItsOtherCallsAndTheResultGoesOn(bool succeeds)
        {
            await using var rig = await BackgroundRig.StartAsync(failure: succeeds ? null : "The provider has no such picture.");
            var first = await rig.TurnAsync(Call(PictureCall(0, "picture", background: true, yields: true), ExecCall(1, "other", "touch second")));

            Assert.True(File.Exists(rig.Moves.PathOf("second")));
            Assert.Equal("Paused until a picture is ready. Harness will wake this conversation then.", await rig.ReplyAsync(first));
            Assert.Equal(["succeeded", "succeeded"], (await ReadToolExecutions(rig.Fixture.ConnectionString, first)).Select(tool => tool.Status));
            Assert.False(await rig.WakeAsync());
            Assert.Empty(await rig.AttachedAsync());

            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            var second = await rig.TurnAsync(Say("Here it is."));

            var added = AssertExtends(rig.Requests[0], rig.Requests[1]);
            Assert.Equal(["assistant", "tool", "tool", "assistant", "user"], added.Select(message => message.GetProperty("role").GetString()));
            AssertSays(succeeds ? "Status: succeeded" : "Status: execution_failed", added[^1]);
            AssertSays(succeeds ? "workspace_path" : "The provider has no such picture.", added[^1]);
            Assert.Equal(succeeds ? [(second, 1)] : [], await rig.AttachedAsync());
            Assert.False(await rig.WakeAsync());
        }

        // The result is there before the turn has ended, and still comes once, in the turn that it starts.
        [PostgreSqlFact]
        public async Task AResultThatIsThereBeforeTheTurnHasEndedStartsTheNextTurnOnce()
        {
            await using var rig = await BackgroundRig.StartAsync();
            rig.Pictures.Finish();
            var first = await rig.TurnAsync(Call(PictureCall(0, "picture", background: true, yields: true), ExecCall(1, "other", "sleep 1.5")));
            Assert.Equal(1L, await rig.Moves.NoticesAsync());
            Assert.DoesNotContain(await rig.AttachedAsync(), file => file.Run is not null);

            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            var second = await rig.TurnAsync(Say("Here it is."));
            Assert.Equal([(second, 1)], await rig.AttachedAsync());
            Assert.NotEqual(first, second);
            Assert.False(await rig.WakeAsync());
        }

        [PostgreSqlFact]
        public async Task ACommandCanEndTheTurnAndItsResultGoesOn()
        {
            await using var rig = await BackgroundRig.StartAsync();
            var first = await rig.TurnAsync(Call(FunctionCall(0, "build", ExecTool.Name, new { command = "printf built", background = true, @yield = true })));

            Assert.Equal("Paused until a command ends. Harness will wake this conversation then.", await rig.ReplyAsync(first));
            var job = Assert.Single(await rig.JobIdsAsync());
            Assert.Equal(1L, await rig.Moves.CountAsync("SELECT count(*) FROM exec_jobs WHERE id=@id AND moved AND yielded AND tool_execution_id=id", job));
            await rig.Moves.SettledAsync(job);
            Assert.True(await rig.WakeAsync());
            await rig.TurnAsync(Say("It is built."));
            // The notice is the result, as for a command that was moved.
            AssertSays("\nbuilt\n", AssertExtends(rig.Requests[0], rig.Requests[1])[^1]);
        }

        [PostgreSqlFact]
        public async Task PicturesThatEndTogetherAreEachShownOnceInTheRepliesThatHaveRoom()
        {
            await using var rig = await BackgroundRig.StartAsync();
            const int count = AttachmentLimits.MaxFilesPerTurn + 2;
            var first = await rig.TurnAsync(Call([.. Enumerable.Range(0, count).Select(index => PictureCall(index, $"picture-{index}", background: true))]),
                Say("They are being made."));
            Assert.Equal(count, (await rig.JobIdsAsync()).Length);
            Assert.Empty(await rig.AttachedAsync());

            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            var second = await rig.TurnAsync(Say("The first ones."));
            Assert.True(await rig.WakeAsync());
            var third = await rig.TurnAsync(Say("The rest."));

            Assert.Equal([(second, AttachmentLimits.MaxFilesPerTurn), (third, 2)], await rig.AttachedAsync());
            Assert.False(await rig.WakeAsync());
            Assert.NotEqual(first, second);
        }

        // Its own picture and the one from the background go out together, with the reply after the notice.
        [PostgreSqlFact]
        public async Task APictureThatEndsWhileTheTurnWorksGoesWithThatTurnsReply()
        {
            await using var rig = await BackgroundRig.StartAsync();
            var run = await rig.TurnAsync(
                Call(PictureCall(0, "picture", background: true)),
                async () => { await rig.FinishAsync(); return ToolCallsStream([PictureCall(0, "own")]); },
                Say("Both are here."));

            AssertSays("Status: succeeded", AssertExtends(rig.Requests[1], rig.Requests[2])[^1]);
            Assert.Equal([(run, 2)], await rig.AttachedAsync());
            Assert.False(await rig.WakeAsync());
        }

        // The user stopped the turn: nothing goes on by itself, and the picture is theirs all the same.
        [PostgreSqlTheory]
        [InlineData("stop")]
        [InlineData("cancel")]
        [InlineData("rewind")]
        public async Task APictureOfAStoppedTurnComesWithTheNextReplyUnlessItWasCancelledOrRewound(string how)
        {
            await using var rig = await BackgroundRig.StartAsync();
            var first = await rig.TurnAsync(Call(PictureCall(0, "picture", background: true)), Say("It is being made."));
            var job = Assert.Single(await rig.JobIdsAsync());
            await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1 WHERE conversation_id=@id", rig.Fixture.ConversationId);
            if (how == "cancel") rig.Moves.Cancellations.Cancel(job);
            await rig.FinishAsync();
            Assert.False(await rig.WakeAsync());

            var next = await QueueRunAsync(rig.Fixture, "What else is there?");
            if (how == "rewind")
                await ExecuteAsync(rig.Fixture.ConnectionString, "UPDATE runs SET transcript_hidden_by=@value WHERE id=@id", first, next);
            Assert.Equal(next, await rig.TurnAsync(Say("This picture.")));

            Assert.Equal(how == "stop" ? [(next, 1)] : how == "cancel" ? [] : [(null, 1)], await rig.AttachedAsync());
            Assert.Equal(how == "stop", RequestMessages(rig.Requests[^1]).Any(message => message.GetRawText().Contains("The user had stopped the turn", StringComparison.Ordinal)));
            Assert.False(await rig.WakeAsync());
        }

        [PostgreSqlFact]
        public async Task ARunningPictureCanBeMovedAndIsShownWithTheNextReply()
        {
            await using var rig = await BackgroundRig.StartAsync();
            var running = rig.TurnAsync(Call(PictureCall(0, "picture")), Say("It is still being made."));
            await TestWait.UntilAsync(() => rig.Pictures.Started == 1 || running.IsCompleted);
            var call = await MovableCallAsync(rig.Moves);

            Assert.Equal(ForegroundCommands.MoveState.Moved, (await rig.Moves.MoveAsync(call)).State);
            await running.WaitAsync(MoveDeadline);
            Assert.Equal([call], await rig.JobIdsAsync());
            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            var second = await rig.TurnAsync(Say("Here it is."));

            Assert.Equal([(second, 1)], await rig.AttachedAsync());
            _ = AssertExtends(rig.Requests[1], rig.Requests[2]);
        }

        // A bridge asks for its calls one by one. Those of the same step still run; a later step is not begun.
        [PostgreSqlTheory]
        [InlineData("1", true)]
        [InlineData("2", false)]
        [InlineData(null, false)]
        public async Task ANativeTurnThatYieldsRunsTheRestOfItsStepOnly(string? secondStep, bool runs)
        {
            await using var rig = await BackgroundRig.StartAsync();
            await ConfigureCodexProvider(rig.Fixture);
            var results = new List<HarnessToolResult>();
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                foreach (var (callId, arguments, step) in new[]
                {
                    ("build", """{"command":"while [ ! -e go ]; do sleep 0.02; done; printf built","background":true,"yield":true}""", secondStep is null ? null : "1"),
                    ("next", """{"command":"touch second"}""", secondStep)
                })
                {
                    await request.ToolCallStartedCallback!(new HarnessToolCallStart(callId, ExecTool.Name));
                    results.Add(await request.OrderedToolCallback!(new HarnessToolInvocation(new HarnessToolCall(callId, ExecTool.Name, arguments), [], step), token));
                }
                return new HarnessTurnResult("thread", "turn", "", null, [], new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
            });
            using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request")));
            await ExecuteClaimedRunAsync(rig.Fixture.ConnectionString, null, rig.Moves.Workspace, client, (await RunWorker.ClaimAsync(rig.Fixture.ConnectionString))!,
                providerTurnExecutor: executor, execRuntime: rig.Moves.Runtime, foregroundCommands: rig.Moves.Commands, execJobStore: rig.Jobs,
                providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution).WaitAsync(MoveDeadline);

            Assert.True(results[0].Success);
            Assert.Contains(BackgroundStart.TurnEnds, results[0].Content, StringComparison.Ordinal);
            Assert.Equal((runs, runs), (results[1].Success, File.Exists(rig.Moves.PathOf("second"))));
            Assert.Equal("succeeded", (await ReadState(rig.Fixture.ConnectionString, rig.Fixture.RunId, rig.Fixture.ConversationId)).Status);
            Assert.Equal("Paused until a command ends. Harness will wake this conversation then.", await rig.ReplyAsync(rig.Fixture.RunId));
            rig.Moves.Go();
            await rig.Moves.SettledAsync(Assert.Single(await rig.JobIdsAsync()));
            Assert.Contains("\nbuilt\n", await NoticeAsync(rig.Moves, (await rig.JobIdsAsync())[0]), StringComparison.Ordinal);
        }

        // A goal goes on after a turn's own last reply. A turn that waits has not given one.
        [PostgreSqlFact]
        public async Task AGoalWaitsWithTheTurnThatYielded()
        {
            await using var rig = await BackgroundRig.StartAsync();
            var fixture = rig.Fixture;
            await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await ConversationGoals.StartAsync(connection, transaction, fixture.UserId, fixture.ConversationId, fixture.RunId, new("Three pictures exist."), true, CancellationToken.None);
                await transaction.CommitAsync();
            }
            const string goalEvents = "SELECT count(*) FROM conversation_wakes WHERE conversation_id=@id AND kind='goal'";
            await rig.TurnAsync(Call(PictureCall(0, "picture", background: true, yields: true)));
            Assert.Equal(0L, await rig.Moves.CountAsync(goalEvents, fixture.ConversationId));

            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            await rig.TurnAsync(Say("One of three."));
            Assert.Equal(1L, await rig.Moves.CountAsync(goalEvents, fixture.ConversationId));
        }

        [PostgreSqlFact]
        public async Task ATurnThatYieldsDoesNotCompactItsContext()
        {
            await using var rig = await BackgroundRig.StartAsync();
            var run = await rig.TurnAsync(Call(PictureCall(0, "picture", background: true, yields: true), FunctionCall(1, "compact", ContextTools.CompactName, new { })));

            Assert.Equal("Paused until a picture is ready. Harness will wake this conversation then.", await rig.ReplyAsync(run));
            var calls = await ReadToolExecutions(rig.Fixture.ConnectionString, run);
            Assert.Equal((true, false), (calls[0].Status == "succeeded", calls[1].Status == "succeeded"));
        }
    }
}
