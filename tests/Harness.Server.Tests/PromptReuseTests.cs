using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

// What a new message makes the provider read again. A provider keeps what it has read up to the first token that differs, so
// each request of a conversation is compared with the one before it and the reply to that, on the prompt the server's template
// renders (docs/context.md, "When does the model read the conversation again?"). Every case of the table drives the real run
// loop against a scripted server, once per provider family. To add one, write an entry in PromptReuseCases.Scenarios: what the
// user and the model do, and, where reading again is right, ReadsAgainFrom with the first text that is read again.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>How the scripted model ends an answer.</summary>
    private enum AnswerEnd { Normally, NeverEnds, AtTheOutputLimit, BreaksOff, Unavailable, Refused }

    /// <summary>One answer of the scripted model: its reasoning, its text and its tool calls.</summary>
    private sealed record Answer(string? Text = null, params (string Name, string Arguments)[] Calls)
    {
        internal string? Reasoning { get; init; } = "I think about it.";
        internal AnswerEnd End { get; init; }

        internal static Answer Exec(params string[] commands) =>
            new(null, [.. commands.Select(command => (ExecTool.Name, JsonSerializer.Serialize(new { command })))]);

        internal static Answer Call(string name, object arguments) => new(null, (name, JsonSerializer.Serialize(arguments)));
    }

    /// <summary>A conversation, the server it talks to, and what each request made that server read again.</summary>
    private sealed class PromptReuse : IAsyncDisposable
    {
        internal const int LargeWindow = 1_000_000; // Nothing is summarized in it.
        private const string Opening = "<|assistant|><think>"; // Ends a prompt, unless the model goes on with a message; the reply takes its place.
        private readonly CancellationToken token = TestContext.Current.CancellationToken;
        private readonly string family;
        private readonly bool keepsReasoning;
        private readonly Queue<Answer> answers = new();
        private readonly List<string> problems = [];
        private readonly ConcurrentQueue<string> warnings = [];
        private readonly AssistantDeltaBroadcaster broadcaster = new();
        private readonly UserNotificationBroadcaster notifications = new();
        private readonly RunCancellationCoordinator cancellation = new();
        private readonly ConversationWakeSignal wakeSignal = new();
        private readonly PauseHarness pauses;
        private readonly HttpClient client;
        private readonly ExecJobCancellationCoordinator jobCancellation = new();
        private readonly CompactionPolicySettings compaction = new();
        // The last request and its reply, by conversation and model: a subagent's own conversation is measured like its parent's.
        private readonly Dictionary<(Guid Conversation, string Model), (string Prompt, string Generated)> before = [];
        private (string Text, string Why)? readsAgainFrom;
        private (int Times, string Why)? readsAgainAtMost;
        private int readAgain;
        private string lastPrompt = "";
        private string step = "the first message";
        private int calls;
        private TaskCompletionSource? silent;
        private CancellationTokenSource? stop;
        private StubHttpClientFactory factory;
        private OpenAiCompatibleProviderAdapter adapter;
        private RunSteeringService steering;
        private ConversationTurnAdmissionService admission;
        private ConversationTurnQueueService queue;
        private RuntimeContextStatusService status;
        private PromptTokenBounds bounds;

        private PromptReuse(Fixture fixture, string family, EarlierReasoning template, int context)
        {
            (Fixture, this.family, keepsReasoning) = (fixture, family, template != EarlierReasoning.Dropped);
            Server = new TemplateServer(family, template, ReplyAsync) { Context = context, Tokens = prompt => prompt.Length / 4 };
            client = new HttpClient(Server);
            Configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            Wakes = new ConversationWakeStore(Configuration, wakeSignal);
            pauses = new PauseHarness(fixture.ConnectionString);
            Workspace = Workspace(fixture);
            Jobs = new ExecJobStore(Configuration, Workspace.AgentRoots(), new ExecJobWakeSignal(), broadcaster, jobCancellation, Wakes, wakeSignal);
            Team = new SubagentStore(Configuration, cancellation, wakeSignal, broadcaster, Jobs);
            Runtime = new RecordingExecRuntime(Workspace)
            {
                ExecutionOverride = async execution =>
                {
                    if (DuringTool is { } during) await during(execution);
                    return await ExecTool.ExecuteAsync(ToolCommand, Workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                        TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                }
            };
            StartHarness();
        }

        internal static async Task<PromptReuse> CreateAsync(string family, EarlierReasoning template, int context)
        {
            var fixture = await CreateFixture();
            await using (var connection = new Npgsql.NpgsqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new Npgsql.NpgsqlCommand("""
                    INSERT INTO providers(id,owner_user_id,name,type,base_url,model,request_timeout_seconds,enabled,display_order,configuration)
                    VALUES(@provider,NULL,'Cache test '||@provider,@type,'http://stub/prefix/','test-model',30,TRUE,60,@configuration::jsonb);
                    UPDATE conversations SET provider_id=@provider,selected_model='test-model' WHERE id=@conversation;
                    UPDATE runs SET provider_id=@provider,provider_name='Cache test '||@provider,provider_type=@type,provider_base_url='http://stub/prefix/',
                        provider_model='test-model',provider_configuration=@configuration::jsonb WHERE id=@run;
                    """, connection);
                command.Parameters.AddWithValue("provider", Guid.NewGuid());
                command.Parameters.AddWithValue("type", family);
                command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                command.Parameters.AddWithValue("run", fixture.RunId);
                command.Parameters.AddWithValue("configuration", family switch
                {
                    ProviderTypes.Vllm => ThinkingTestConfiguration.QualifiedVllm(),
                    _ => ThinkingTestConfiguration.Boolean
                });
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            return new(fixture, family, template, context);
        }

        internal Fixture Fixture { get; }
        internal TemplateServer Server { get; }
        internal Microsoft.Extensions.Configuration.IConfiguration Configuration { get; }
        internal WorkspaceSettings Workspace { get; }
        internal RecordingExecRuntime Runtime { get; }
        internal ConversationWakeStore Wakes { get; }
        internal ExecJobStore Jobs { get; }
        internal SubagentStore Team { get; }
        internal SkillStore? Skills { get; set; }
        internal ManualTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        internal RunWorker.RunClaim? Run { get; private set; }

        /// <summary>The project of a project conversation, with real git; its commands run there too.</summary>
        private CodingRig? project;

        /// <summary>The conversation is one of a project.</summary>
        internal async Task InAProjectAsync() => project = await CodingRigAsync(Fixture);

        /// <summary>What each command prints.</summary>
        internal string ToolCommand { get; set; } = "head -c 900 /dev/zero | tr '\\0' o";
        internal Func<CancellationToken, Task>? DuringTool { get; set; }
        /// <summary>Awaited while the model answers, before the answer is sent.</summary>
        internal Func<Task>? DuringAnswer { get; set; }

        /// <summary>How long a summary of the conversation is.</summary>
        internal int SummaryCharacters { get; set; } = 40;
        internal int Requests { get; private set; }

        /// <summary>The last request had this text: the case does what its name says.</summary>
        internal void LastRequestHas(string text) => Assert.Contains(text, lastPrompt, StringComparison.Ordinal);

        internal string LastRequest => lastPrompt;

        /// <summary>Harness starts (again): everything it holds in memory is new.</summary>
        [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(factory), nameof(adapter), nameof(steering), nameof(admission), nameof(queue), nameof(status), nameof(bounds))]
        internal void StartHarness()
        {
            factory = new StubHttpClientFactory(Server);
            adapter = Adapter(family, factory, new ThinkingControlDiscovery(factory));
            var plugins = new ProviderPluginDescriptorCatalog([adapter]);
            var coordinator = new RunSteeringCoordinator();
            steering = new RunSteeringService(Configuration, plugins, coordinator, cancellation, broadcaster);
            admission = new ConversationTurnAdmissionService(Configuration, plugins, new RunWorkerWakeSignal(), broadcaster);
            queue = new ConversationTurnQueueService(Configuration, admission, coordinator, broadcaster, notifications);
            status = new RuntimeContextStatusService(Clock);
            bounds = new PromptTokenBounds();
        }

        /// <summary>The model's next answers, in order. Without one it answers "Done."</summary>
        internal void Answers(params Answer[] next)
        {
            foreach (var answer in next) answers.Enqueue(answer);
        }

        /// <summary>
        /// The next request makes the server read again from the last message that has this text (or the status that goes with it),
        /// and that is right, for the reason given. A case fails when it reads more again, and also when it no longer reads
        /// anything again.
        /// </summary>
        internal void ReadsAgainFrom(string text, string why) => readsAgainFrom = (text, why);

        /// <summary>From here to the end the server reads earlier text again at least once and at most this often, for the reason given.</summary>
        internal void ReadsAgainAtMost(int times, string why) => (readsAgainAtMost, readAgain) = ((times, why), 0);

        /// <summary>The user sends a message, and its run ends.</summary>
        internal async Task SayAsync(string text)
        {
            step = $"the message \"{text}\"";
            await InsertQueuedRunAsync(Fixture, text);
            await RunAsync();
        }

        /// <summary>The conversation's waiting run goes from its claim to its end.</summary>
        internal async Task RunAsync()
        {
            Run = await RunWorker.ClaimAsync(Fixture.ConnectionString) ?? throw new InvalidOperationException("No run waits.");
            await ExecuteRunAsync();
        }

        private async Task ExecuteRunAsync()
        {
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var adapters = new ProviderAdapterCatalog([adapter]);
            var settings = new StaticRuntimeSettingsAccessor(50);
            var summaries = new ProviderCompactionService(compaction, new SummarizesItself(new(Configuration), Run!), adapters);
            await RunWorker.ExecuteClaimedRunAsync(Fixture.ConnectionString, project?.Workspaces ?? Workspace, Run!, adapter.TurnExecutor, adapter,
                adapter.Descriptor.Capabilities, broadcaster, stop.Token, runtimeSettingsAccessor: settings,
                providerDisplayName: adapter.Descriptor.DisplayName, execRuntime: (IExecRuntime?)project?.Runtime ?? Runtime,
                ownerRuntimes: new TestOwnerRuntimes((IExecRuntime?)project?.Runtime ?? Runtime), executionRoots: project?.Roots, coding: project?.Hooks,
                runtimeContextStatusService: status, providerRuntimeSystemMessage: adapter, timeProvider: new RetryDelayTimeProvider(),
                conversationWakeStore: Wakes, skillStore: Skills, execJobStore: Jobs, subagents: Team,
                contextStatusService: new(compaction), pauses: pauses.Pauses, promptBounds: bounds,
                toolPairCompactionMaintenance: new(Configuration, compaction, adapters, summaries, new Warnings<ToolPairCompactionMaintenance>(warnings),
                    broadcaster, bounds),
                conversationCompactionMaintenance: new(Configuration, compaction, settings, adapters, summaries, broadcaster,
                    new Warnings<ConversationCompactionMaintenance>(warnings), bounds));
            if (project is not null) await project.Hooks.CommitTurnAsync(Run!, token);
        }

        private sealed class Warnings<T>(ConcurrentQueue<string> warnings) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) warnings.Enqueue($"{formatter(state, exception)} {exception?.Message} {exception?.InnerException?.Message}");
            }
        }

        // The conversation's own provider writes its summaries. Instance-wide defaults would reach tests that run at the same time.
        private sealed class SummarizesItself(ProviderRegistryStore providers, RunWorker.RunClaim run) : IProviderRegistryReader
        {
            public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
                providers.GetAsync(ownerUserId, providerId, cancellationToken);
            public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
                providers.GetDefaultChatAsync(ownerUserId, cancellationToken);
            public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
                providers.GetAsync(ownerUserId, run.ProviderId, cancellationToken);
        }

        /// <summary>What waits for a conversation (an event, a report, a message to a subagent) starts a run, as the scheduler does.</summary>
        internal async Task WakeRunAsync(Guid? conversation = null)
        {
            step = conversation is null ? "a run that an event started" : "a subagent's run";
            Assert.NotNull(await Wakes.TryQueueDueRunAsync(Fixture.UserId, conversation ?? Fixture.ConversationId, family, null,
                DateTime.UtcNow.AddSeconds(1), token));
            await RunAsync();
        }

        /// <summary>The conversation of the only subagent.</summary>
        internal Task<Guid> SubagentAsync() => ScalarAsync<Guid>(Fixture.ConnectionString,
            "SELECT conversation_id FROM team_members WHERE parent_conversation_id=@id", Fixture.ConversationId);

        internal async Task<string> SubagentHandleAsync() => (await ScalarAsync<string>(Fixture.ConnectionString,
            "SELECT handle FROM team_members WHERE parent_conversation_id=@id", Fixture.ConversationId))!;

        /// <summary>The subagent works on what waits for it, and what it reports or asks reaches its parent.</summary>
        internal async Task SubagentRunAsync(params Answer[] next)
        {
            Answers(next);
            await WakeRunAsync(await SubagentAsync());
            await Team.SettleAsync(Fixture.UserId, Run!.Id, token);
            await Team.ReconcileAsync(token);
        }

        private Task<Guid> OldestQuestionAsync() => ScalarAsync<Guid>(Fixture.ConnectionString,
            "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id ORDER BY created_at, tool_execution_id LIMIT 1", Fixture.ConversationId);

        /// <summary>The user answers the oldest open question with its controls while the run works.</summary>
        internal async Task AnswerDuringTheRunAsync(string text)
        {
            var question = await OldestQuestionAsync();
            var outcome = await queue.AnswerAsync(Fixture.UserId, Fixture.ConversationId, text, $"answer-{question:N}", question, token);
            Assert.Equal(TurnQueueStatus.Answered, outcome.Status);
        }

        /// <summary>The user answers the oldest open question with its controls.</summary>
        internal async Task AnswerAsync(string text)
        {
            step = $"the answer \"{text}\"";
            var question = await OldestQuestionAsync();
            var outcome = await admission.AdmitAsync(Fixture.UserId, Fixture.ConversationId, text, $"answer-{question:N}", null, token, question);
            Assert.Equal(ConversationTurnAdmissionStatus.Admitted, outcome.Status);
            await RunAsync();
        }

        /// <summary>The user branches the conversation at its last reply and sends a message there. The server has read the original.</summary>
        internal async Task SayInABranchAsync(string text)
        {
            step = $"the branch's message \"{text}\"";
            var reply = await ScalarAsync<Guid>(Fixture.ConnectionString,
                "SELECT id FROM messages WHERE conversation_id=@id AND role='assistant' ORDER BY created_at DESC, id DESC LIMIT 1", Fixture.ConversationId);
            var branch = (await new ConversationBranchService(Configuration, project?.Service).BranchAsync(Fixture.UserId, Fixture.ConversationId, reply, null, token)).ConversationId!.Value;
            foreach (var ((conversation, model), read) in before.ToArray())
                if (conversation == Fixture.ConversationId) before[(branch, model)] = read;
            await BranchRig.QueueAsync(Fixture, branch, text);
            await RunAsync();
        }

        /// <summary>The user changes the message of an earlier run, which goes on from there.</summary>
        internal async Task EditAsync(Guid run, string text)
        {
            step = $"the changed message \"{text}\"";
            var outcome = await new ConversationTurnEditService(Configuration, admission, null!).EditAsync(Fixture.UserId, Fixture.ConversationId, run,
                text, $"edit-{run:N}", token);
            Assert.Equal(ConversationTurnEditStatus.Admitted, outcome.Status);
            await RunAsync();
        }

        /// <summary>The server's process ends while the run waits for the model or a command (Hang), and Harness starts again.</summary>
        internal async Task RestartAsync(Func<Task> run)
        {
            var running = await SilentAsync(run);
            await stop!.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(running);
            silent = null;
            // What the model was writing is lost with the process, so no later request has it.
            foreach (var (key, (prompt, _)) in before.ToArray()) before[key] = (prompt, "");
            StartHarness();
            await RunWorker.FailInterruptedRunsAsync(Fixture.ConnectionString, token);
        }

        // Starts the run and waits until the model or a command says no more. The result awaits the run's end.
        private async Task<Func<Task>> SilentAsync(Func<Task> run)
        {
            var running = run();
            while (silent is null || !silent.Task.IsCompleted)
            {
                if (running.IsCompleted) await running;
                await Task.Delay(5, token);
            }
            return () => running;
        }

        /// <summary>The run stops as the Stop button stops it, once the model or a command (Hang) says no more.</summary>
        internal async Task StopAsync(Func<Task> run)
        {
            var running = await SilentAsync(run);
            await RunWorkerPostgreSqlTests.StopAsync(Fixture, Run!.Id, stop!);
            // Mostly the cancellation; or a command that had just ended finds its run stopped.
            await Assert.ThrowsAnyAsync<Exception>(running);
            Assert.Equal("cancelled", await ScalarAsync<string>(Fixture.ConnectionString, "SELECT status FROM runs WHERE id=@id", Run.Id));
            silent = null;
        }

        /// <summary>A command that says nothing more until its run is stopped.</summary>
        internal async Task HangAsync(CancellationToken execution)
        {
            silent!.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, execution);
        }

        /// <summary>The run fails, as the worker records it.</summary>
        internal async Task FailAsync(Func<Task> run)
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(run);
            await RunWorker.MarkFailedAsync(Fixture.ConnectionString, Fixture.UserId, Run!.Id, RunWorker.FailureText(failure), token);
        }

        /// <summary>The run waits for its provider, which then answers again.</summary>
        internal async Task PauseAsync(Func<Task> run)
        {
            await Assert.ThrowsAsync<RunPausedException>(run);
            await pauses.RecoverAsync(Live(Run!));
            Run = (await RunWorker.ClaimAsync(Fixture.ConnectionString))!;
            Assert.NotNull(Run.Resume);
            pauses.Pauses.Claimed(Run.Id);
            await ExecuteRunAsync();
        }

        internal Task SteerAsync(string text) => steering.ApplyAsync(Fixture.UserId, Run!.Id, $"steer-{Guid.NewGuid():N}", text, token);

        /// <summary>An event for the conversation, which goes into the run that works or the next one.</summary>
        internal Task WakeAsync(string text) => ExecuteAsync(Fixture.ConnectionString, """
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
            SELECT gen_random_uuid(),owner_user_id,id,'runtime',gen_random_uuid(),@value,clock_timestamp()-interval '1 second'
            FROM conversations WHERE id=@id;
            """, Fixture.ConversationId, text);

        /// <summary>A timer that the last tool call set is due. It starts a run of its own.</summary>
        internal async Task TimerRunAsync(string text)
        {
            await ExecuteAsync(Fixture.ConnectionString, """
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                SELECT gen_random_uuid(),owner_user_id,conversation_id,'timer',id,@value,clock_timestamp()-interval '1 second'
                FROM tool_executions WHERE conversation_id=@id ORDER BY requested_at DESC LIMIT 1;
                """, Fixture.ConversationId, text);
            await WakeRunAsync();
        }

        internal Task AddVoiceDeviceAsync() => SqlAsync("""
            INSERT INTO esphome_voice_devices (id,owner_user_id,agent_id,conversation_id,name,host,port,
                enabled,disabled_tools,active_memory,active_memory_summarize,stop_phrases,encryption_key,revision)
            SELECT gen_random_uuid(),owner_user_id,agent_id,id,'Kitchen','192.0.2.10',6053,TRUE,'{}',FALSE,'off',ARRAY['stop'],'\x00',gen_random_uuid()
            FROM conversations WHERE id=@id;
            """);

        internal Task SqlAsync(string sql, object? value = null) =>
            ExecuteAsync(Fixture.ConnectionString, sql, Fixture.ConversationId, value);

        private async Task<HttpResponseMessage> ReplyAsync(int _, CancellationToken cancelled)
        {
            var body = Server.Bodies[^1];
            using var request = JsonDocument.Parse(body);
            // A request that is not the conversation's: a summary, for example.
            if (!request.RootElement.TryGetProperty("tools", out var _))
            {
                if (Server.Context == LargeWindow) problems.Add($"{step}: a request without the tools, but nothing is summarized in this case.");
                var (read, written) = (Server.Tokens(Server.Render(body)), SummaryCharacters / 4);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = "Summary. ".PadRight(SummaryCharacters, 's') } } },
                        usage = new { prompt_tokens = read, completion_tokens = written, total_tokens = read + written }
                    }), Encoding.UTF8, "application/json")
                };
            }
            var answer = answers.TryDequeue(out var scripted) ? scripted : new Answer("Done.");
            var prompt = lastPrompt = Server.Render(body);
            var key = (Run!.ConversationId, request.RootElement.GetProperty("model").GetString()!);
            Compare(before.TryGetValue(key, out var last) ? last : null, prompt);
            var field = family == ProviderTypes.Vllm ? "reasoning" : "reasoning_content";
            var sent = new StringBuilder();
            var generated = new StringBuilder();
            if (answer.Reasoning is { } reasoning)
            {
                sent.Append(Delta(field, reasoning));
                generated.Append(reasoning);
            }
            if ((answer.Text is not null || answer.Calls.Length > 0) && prompt.EndsWith(Opening, StringComparison.Ordinal)) generated.Append("</think>");
            if (answer.Text is { } text)
            {
                sent.Append(Delta("content", text));
                generated.Append(text);
            }
            foreach (var (name, arguments) in answer.Calls) generated.Append($"<call>{name} {arguments}");
            var complete = answer.End is AnswerEnd.Normally or AnswerEnd.AtTheOutputLimit;
            // Reasoning that led to nothing is no part of the conversation (docs/execution.md, "After a Stop").
            if (answer.End is AnswerEnd.Unavailable or AnswerEnd.Refused || answer.Text is null && (!complete || answer.Calls.Length == 0)) generated.Clear();
            before[key] = (prompt, generated.ToString());
            if (DuringAnswer is { } during)
            {
                DuringAnswer = null;
                await during();
            }
            if (answer.End == AnswerEnd.Unavailable) return new(HttpStatusCode.ServiceUnavailable);
            if (answer.End == AnswerEnd.Refused) return new(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":{\"message\":\"refused\"}}", Encoding.UTF8, "application/json")
            };
            if (answer.End == AnswerEnd.NeverEnds) return Sse(HttpStatusCode.OK, new SilentAfter(sent.ToString(), silent!));
            if (answer.End == AnswerEnd.BreaksOff) return Sse(HttpStatusCode.OK, new BreakingStream(sent.ToString()));
            var end = answer.End == AnswerEnd.AtTheOutputLimit ? LengthStream(null)
                : answer.Calls.Length > 0 ? ToolCallsStream(answer.Calls.Select((call, index) => (object)new
                {
                    index,
                    id = $"call-{++calls}",
                    type = "function",
                    function = new { name = call.Name, arguments = call.Arguments }
                }))
                : TextStream("");
            return Sse(HttpStatusCode.OK, sent + end);
        }

        // Runs in the server, where a failed assertion would only fail the run: what is wrong is kept for the case's end.
        private void Compare((string Prompt, string Generated)? last, string prompt)
        {
            Requests++;
            var allowed = readsAgainFrom;
            readsAgainFrom = null;
            if (last is not { } earlier) return;
            var read = earlier.Prompt.Length - (earlier.Prompt.EndsWith(Opening, StringComparison.Ordinal) ? Opening.Length : 0);
            // Without a reply that stays, the next message follows the prompt itself.
            var known = earlier.Generated.Length == 0 ? earlier.Prompt[..read] : earlier.Prompt + earlier.Generated;
            var kept = SharedPrefix(known, prompt);
            string At(string text)
            {
                var start = Math.Max(0, Math.Min(kept, text.Length) - 60);
                return text.Substring(start, Math.Min(200, text.Length - start)).ReplaceLineEndings("\\n");
            }
            void Problem(string what) => problems.Add($"{step}, request {Requests}: {what} The server had read {read} characters and "
                + $"kept {kept}.\n  before: {At(known)}\n  now:    {At(prompt)}");
            // A template that drops earlier reasoning and has no switch renders the last user message's turn differently.
            var from = keepsReasoning ? read : earlier.Prompt.LastIndexOf("<|user|>", StringComparison.Ordinal);
            if (readsAgainAtMost is not null)
            {
                if (kept < from) readAgain++;
            }
            else if (allowed is var (text, why))
            {
                var first = earlier.Prompt.LastIndexOf(text, StringComparison.Ordinal);
                if (first > 0 && earlier.Prompt.LastIndexOf("<|assistant|>", first, StringComparison.Ordinal) is >= 0 and var reply) first = reply;
                if (first < 0) Problem($"The prompt before has no \"{text}\".");
                else if (kept >= read) Problem($"Nothing is read again any more, but the case expects it ({why}).");
                else if (kept < first) Problem($"More is read again than from \"{text}\" ({why}).");
            }
            else if (kept < from) Problem("The prompt before it is read again.");
            // The same prompt again asks for another reply, which takes the place of the one that broke off.
            else if (keepsReasoning && kept < known.Length && prompt != earlier.Prompt) Problem("The reply before it is read again.");
        }

        internal void AssertNothingElseIsReadAgain()
        {
            Assert.True(warnings.IsEmpty, $"Harness could not summarize: {string.Join("\n", warnings)}");
            Assert.True(Requests > 1, "The case sent no second request.");
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            if (readsAgainAtMost is var (times, why))
                Assert.True(readAgain >= 1 && readAgain <= times, $"Earlier text was read again {readAgain} times, expected 1 to {times} ({why}). The last prompt had {lastPrompt.Length / 4} tokens.");
            Assert.Empty(answers);
        }

        public async ValueTask DisposeAsync()
        {
            stop?.Dispose();
            client.Dispose();
            Server.Dispose();
            wakeSignal.Dispose();
            await pauses.DisposeAsync();
            broadcaster.Dispose();
            notifications.Dispose();
            cancellation.Dispose();
            jobCancellation.Dispose();
            project?.Dispose();
            var provider = await ScalarAsync<Guid>(Fixture.ConnectionString, "SELECT provider_id FROM conversations WHERE id=@id", Fixture.ConversationId);
            await PostgresTestSupport.DeleteUsers(Fixture.ConnectionString, Fixture.UserId);
            await ExecuteAsync(Fixture.ConnectionString, "DELETE FROM providers WHERE id=@id", provider);
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class PromptReuseCases
    {
        /// <summary>What the user, the model and Harness do; with a context window of this many tokens where its size matters.</summary>
        private sealed record Scenario(Func<PromptReuse, Task> Play)
        {
            internal int? Context { get; init; }
        }

        private static readonly Dictionary<string, Scenario> Scenarios = new()
        {
            ["a plain next message"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"), new("It is done."));
                await chat.RunAsync();
                chat.Answers(Answer.Exec("three"));
                await chat.SayAsync("And now?");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop while the model thinks, then another message"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { End = AnswerEnd.NeverEnds });
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Do it another way.");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop before the model says anything, then \"go on\""] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { Reasoning = null, End = AnswerEnd.NeverEnds });
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop in the middle of the answer, then \"go on\""] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new("The first half of ") { End = AnswerEnd.NeverEnds });
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop while a command runs"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                var commands = 0;
                chat.DuringTool = execution => ++commands == 2 ? chat.HangAsync(execution) : Task.CompletedTask;
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop between the commands of one group"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one", "two", "three"));
                var commands = 0;
                chat.DuringTool = execution => ++commands == 2 ? chat.HangAsync(execution) : Task.CompletedTask;
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop twice in a row"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { End = AnswerEnd.NeverEnds });
                await chat.StopAsync(chat.RunAsync);
                chat.Answers(new Answer() { End = AnswerEnd.NeverEnds });
                await chat.StopAsync(() => chat.SayAsync("Another way."));
                await chat.SayAsync("Yet another way.");
            }),
            ["a follow-up while the model thinks"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                chat.DuringAnswer = () => chat.SteerAsync("Look at the second file.");
                await chat.RunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["two follow-ups while a command runs"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                chat.DuringTool = async _ =>
                {
                    await chat.SteerAsync("Look at the second file.");
                    await chat.SteerAsync("And at the third.");
                };
                await chat.RunAsync();
                chat.DuringTool = null;
                await chat.SayAsync("Thanks.");
            }),
            ["a follow-up while the model gives its last answer"] = new(async chat =>
            {
                chat.Answers(new Answer("The answer."));
                chat.DuringAnswer = () => chat.SteerAsync("One more thing.");
                await chat.RunAsync(); // It came too late for this run, so it waits as the next message.
                await chat.RunAsync();
                chat.LastRequestHas("One more thing.");
                await chat.SayAsync("Thanks.");
            }),
            ["an event while the run works"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                chat.DuringTool = _ => chat.WakeAsync("A background job finished.");
                await chat.RunAsync();
                chat.DuringTool = null;
                await chat.SayAsync("Thanks.");
            }),
            ["an event between two messages"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.WakeAsync("A background job finished.");
                await chat.SayAsync("Thanks.");
                await chat.SayAsync("Bye.");
            }),
            ["the provider refuses a request"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { End = AnswerEnd.Refused });
                await chat.FailAsync(chat.RunAsync);
                await chat.SayAsync("Try again.");
                await chat.SayAsync("Thanks.");
            }),
            ["the provider is unavailable once"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { End = AnswerEnd.Unavailable }, new("Done."));
                await chat.RunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["the provider breaks off once in the middle of its answer"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new("The first half ") { End = AnswerEnd.BreaksOff }, new("and the second.") { Reasoning = null });
                await chat.PauseAsync(chat.RunAsync);
                await chat.SayAsync("Thanks.");
            }),
            ["the provider is down for a while"] = new(async chat =>
            {
                chat.Answers([Answer.Exec("one"), .. Enumerable.Repeat(new Answer { End = AnswerEnd.Unavailable }, 1 + ProviderTransientRetry.MaxRetries),
                    new("Done.")]);
                await chat.PauseAsync(chat.RunAsync);
                await chat.SayAsync("Thanks.");
            }),
            ["an answer cut at the output limit"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new("The first half ") { End = AnswerEnd.AtTheOutputLimit }, new("and the second."));
                await chat.RunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["a tool call written as text"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new(TextualToolCallTests.DsmlReply), Answer.Exec("two"));
                await chat.RunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["an empty answer"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new() { Reasoning = null });
                await chat.FailAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["Harness starts again between two messages"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                await chat.RunAsync();
                chat.StartHarness();
                await chat.SayAsync("Thanks.");
            }),
            ["another reasoning level and back"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SqlAsync("UPDATE conversations SET reasoning_effort='on' WHERE id=@id");
                await chat.SayAsync("Think harder.");
                await chat.SqlAsync("UPDATE conversations SET reasoning_effort=NULL WHERE id=@id");
                await chat.SayAsync("Thanks.");
            }),
            ["the provider's settings are edited"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SqlAsync("UPDATE providers SET configuration=configuration||'{\"useFor\":[\"conversations\"]}' WHERE id=(SELECT provider_id FROM conversations WHERE id=@id)");
                await chat.SayAsync("And now?");
                await chat.SqlAsync("UPDATE providers SET configuration=configuration||'{\"note\":\"another setting\"}' WHERE id=(SELECT provider_id FROM conversations WHERE id=@id)");
                await chat.SayAsync("Thanks.");
            }),
            ["Stop while commands run side by side"] = new(async chat =>
            {
                static (string, string) Parallel(string command) => (ExecTool.Name, JsonSerializer.Serialize(new { command, parallel = true }));
                chat.Answers(new Answer(null, Parallel("one"), Parallel("two"), Parallel("three")));
                var commands = 0;
                chat.DuringTool = execution => Interlocked.Increment(ref commands) >= 2 ? chat.HangAsync(execution) : Task.CompletedTask;
                await chat.StopAsync(chat.RunAsync);
                chat.DuringTool = null;
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["an event starts a run of its own"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.TimerRunAsync("A timer is due.");
                chat.LastRequestHas("A timer is due.");
                await chat.SayAsync("Thanks.");
            }),
            ["a background command, and the message that it finished"] = new(async chat =>
            {
                chat.Answers(Answer.Call(ExecTool.Name, new { command = "sleep 5", background = true }), new("It runs."));
                await chat.RunAsync();
                await chat.SayAsync("Meanwhile, look at this.");
                await chat.TimerRunAsync("The background command finished.");
                await chat.SayAsync("Thanks.");
            }),
            ["a subagent works, reports and gets more work"] = new(async chat =>
            {
                chat.Answers(Answer.Call(SubagentTools.SubagentName, new { action = "create", title = "Review", prompt = "Review the code." }), new("It works on it."));
                await chat.RunAsync();
                await chat.SayAsync("Meanwhile, look at this.");
                await chat.SubagentRunAsync(Answer.Exec("one"), new("The review found nothing."));
                await chat.WakeRunAsync();
                chat.LastRequestHas("The review found nothing.");
                await chat.SayAsync("Good.");
                chat.Answers(Answer.Call(SubagentTools.SubagentName, new { action = "send", handles = await chat.SubagentHandleAsync(), message = "Review the tests too." }));
                await chat.SayAsync("And the tests?");
                await chat.SubagentRunAsync(Answer.Exec("two"), new("The tests are fine."));
                chat.LastRequestHas("Review the tests too.");
                await chat.WakeRunAsync();
                chat.LastRequestHas("The tests are fine.");
                await chat.SayAsync("Thanks.");
            }),
            ["a subagent asks and waits for the answer"] = new(async chat =>
            {
                chat.Answers(Answer.Call(SubagentTools.SubagentName, new { action = "create", title = "Review", prompt = "Review the code." }),
                    Answer.Call(SubagentTools.SubagentName, new { action = "wait" }));
                await chat.RunAsync();
                await chat.SubagentRunAsync(Answer.Exec("one"), Answer.Call(SubagentTools.TeamName, new { action = "send", to = "parent", message = "Part A or part B?" }),
                    Answer.Call(SubagentTools.TeamName, new { action = "wait" }));
                chat.Answers(Answer.Call(SubagentTools.SubagentName, new { action = "send", handles = await chat.SubagentHandleAsync(), message = "Part B." }));
                await chat.WakeRunAsync();
                await chat.SubagentRunAsync(new Answer("Part B is fine."));
                chat.LastRequestHas("Part B.");
                await chat.WakeRunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["Stop and a new message while a subagent works"] = new(async chat =>
            {
                chat.Answers(Answer.Call(SubagentTools.SubagentName, new { action = "create", title = "Review", prompt = "Review the code." }),
                    new() { End = AnswerEnd.NeverEnds });
                await chat.StopAsync(chat.RunAsync);
                await chat.SayAsync("Go on.");
                await chat.SayAsync("Thanks.");
            }),
            ["the task ledger is changed, and the chat goes on to its next item"] = new(async chat =>
            {
                static Answer Ledger(string json) => new(null, (TaskLedgerTool.Name, json));
                chat.Answers(Ledger("""{"parts":[{"id":"hotel","title":"Book the hotel in Porto"},{"id":"visa","title":"Ask for the visa"}]}"""), new("I do both later."));
                await chat.RunAsync();
                chat.LastRequestHas(TaskLedgerTexts.ChatPrompt);
                chat.Answers(Ledger("""{"parts":[{"id":"hotel","state":"done"},{"id":"no-nuts","title":"No nuts in any recipe","state":"rule"}]}"""), new("The hotel is booked."));
                await chat.SayAsync("Book it now.");
                await chat.WakeRunAsync();
                chat.LastRequestHas("You finished something on the ledger, and these items can go on: visa.");
                await chat.SayAsync("Thanks.");
                chat.LastRequestHas("Task ledger: open: visa; rules: no-nuts. If the next message asks");
                await chat.SayAsync("Bye.");
            }),
            ["a question and its answer"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Call(AskUserTool.Name, new { prompt = "Which one?", choices = new[] { new { label = "The first" }, new { label = "The second" } } }));
                await chat.RunAsync();
                await chat.AnswerAsync("The second");
                await chat.SayAsync("Thanks.");
            }),
            ["a question, and another message instead of an answer"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Call(AskUserTool.Name, new { prompt = "Which one?", choices = new[] { new { label = "The first" }, new { label = "The second" } } }));
                await chat.RunAsync();
                await chat.SayAsync("Neither, look at this.");
                chat.LastRequestHas("Your ask_user questions still open: \"Which one?\"");
                await chat.SayAsync("Thanks.");
                await chat.AnswerAsync("The second");
                await chat.SayAsync("Bye.");
            }),
            ["two calls with questions stay open, and one is answered while a command runs"] = new(async chat =>
            {
                chat.Answers(Answer.Call(AskUserTool.Name, new { questions = new[] { new { prompt = "Which one?" }, new { prompt = "Which color?" } } }));
                await chat.RunAsync();
                chat.Answers(Answer.Call(AskUserTool.Name, new { questions = new[] { new { prompt = "How many?" } } }));
                await chat.SayAsync("I need a moment.");
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                chat.DuringTool = _ =>
                {
                    chat.DuringTool = null;
                    return chat.AnswerDuringTheRunAsync("The second, in green.");
                };
                await chat.SayAsync("Look at this meanwhile.");
                chat.LastRequestHas("The second, in green.");
                await chat.AnswerAsync("Three.");
                await chat.SayAsync("Thanks.");
            }),
            ["a branch, and more messages in the original with its open question"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Call(AskUserTool.Name, new { questions = new[] { new { prompt = "Which one?" } } }));
                await chat.RunAsync();
                chat.Answers(Answer.Exec("two"), new("I looked at it."));
                await chat.SayAsync("Look at this first.");
                chat.Answers(Answer.Exec("three"), new("Here it goes another way."));
                await chat.SayInABranchAsync("Do it another way here.");
                await chat.AnswerAsync("The second");
                await chat.SayAsync("Thanks.");
            }),
            // Its prompt names no worktree and no git branch: those differ in the branch.
            ["a branch of a project conversation, and more messages in both"] = new(async chat =>
            {
                static Answer Create(string path) => Answer.Call(FileTools.CreateName, new { path, content = "one\n" });
                await chat.InAProjectAsync();
                chat.Answers(Create("parser.txt"), new("The parser is there."));
                await chat.RunAsync();
                chat.Answers(Create("lexer.txt"), new("And the lexer."));
                await chat.SayAsync("Go on.");
                chat.Answers(Create("tests.txt"), new("Here it goes another way."));
                await chat.SayInABranchAsync("Write the tests first here.");
                chat.LastRequestHas("This branched conversation has a git worktree of its own");
                chat.Answers(Create("printer.txt"));
                await chat.SayAsync("Now the printer.");
                await chat.SayAsync("Thanks.");
            }),
            ["a background command ends the turn, and its result starts the next"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Call(ExecTool.Name, new { command = "sleep 5", background = true, @yield = true }));
                await chat.RunAsync();
                await chat.TimerRunAsync("The background command finished.");
                chat.LastRequestHas(BackgroundStart.TurnEnds);
                await chat.SayAsync("Thanks.");
            }),
            ["a background command ends the turn, and a message comes before its result"] = new(async chat =>
            {
                chat.Answers(Answer.Call(ExecTool.Name, new { command = "sleep 5", background = true, @yield = true }), new("I look at it."));
                await chat.RunAsync();
                await chat.SayAsync("Meanwhile, look at this.");
                await chat.TimerRunAsync("The background command finished.");
                await chat.SayAsync("Thanks.");
            }),
            ["a background command that ends the turn, with a question beside it"] = new(async chat =>
            {
                chat.Answers(new Answer(null,
                    (ExecTool.Name, JsonSerializer.Serialize(new { command = "sleep 5", background = true, @yield = true })),
                    (AskUserTool.Name, JsonSerializer.Serialize(new { questions = new[] { new { prompt = "Which one?" } } }))));
                await chat.RunAsync();
                await chat.TimerRunAsync("The background command finished.");
                chat.LastRequestHas("Your ask_user questions still open: \"Which one?\"");
                await chat.AnswerAsync("The second");
                await chat.SayAsync("Thanks.");
            }),
            ["Harness starts again while the model answers"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), new("The first half ") { End = AnswerEnd.NeverEnds });
                await chat.RestartAsync(chat.RunAsync);
                await chat.WakeRunAsync();
                await chat.SayAsync("Thanks.");
            }),
            ["Harness starts again while a command runs"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"), Answer.Exec("two"));
                var commands = 0;
                chat.DuringTool = execution => ++commands == 2 ? chat.HangAsync(execution) : Task.CompletedTask;
                await chat.RestartAsync(chat.RunAsync);
                chat.DuringTool = null;
                await chat.WakeRunAsync();
                await chat.SayAsync("Thanks.");
            }),
            // Asking the template what it does with earlier reasoning takes longer than usual: the answer is waited for.
            ["Harness starts again and the server is slow to say what its template does"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                chat.StartHarness();
                var ready = Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
                chat.Server.BeforeMetadata = cancelled => ready.WaitAsync(cancelled);
                await chat.SayAsync("And now?");
                await chat.SayAsync("Thanks.");
            }),
            ["days between two messages"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                chat.Clock.Advance(TimeSpan.FromDays(5));
                await chat.SqlAsync("""
                    UPDATE runtime_status_frames SET created_at=created_at-interval '5 days';
                    UPDATE messages SET created_at=created_at-interval '5 days' WHERE conversation_id=@id;
                    """);
                await chat.SayAsync("Good morning.");
                await chat.SayAsync("Thanks.");
            }),
            ["a skill is chosen for a message"] = new(async chat =>
            {
                chat.Skills = new SkillStore(chat.Fixture.ConnectionString);
                await chat.Skills.SetModeAsync(chat.Fixture.UserId, SkillMode.Active);
                await chat.Skills.CreateUserSkillAsync(chat.Fixture.UserId, SkillContractTests.Example);
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SayAsync("Validate a zebra archive.");
                chat.LastRequestHas("Check zebra archive members safely.");
                await chat.SayAsync("Thanks.");
            }),
            ["the project's instructions are changed"] = new(async chat =>
            {
                var instructions = Path.Combine(chat.Workspace.EnsureAgentWorkspace(chat.Fixture.UserId, chat.Fixture.AgentId), "AGENTS.md");
                await File.WriteAllTextAsync(instructions, "Rule one.\n");
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                chat.LastRequestHas("Rule one.");
                await File.WriteAllTextAsync(instructions, "Rule two.\n");
                await chat.SayAsync("And now?");
                chat.LastRequestHas("Rule two.");
                await chat.SayAsync("Thanks.");
            }),
            ["spoken and typed messages in the conversation of a voice device"] = new(async chat =>
            {
                await chat.AddVoiceDeviceAsync();
                const string spoken = """
                    UPDATE runs SET esphome_voice_device_id=voice.id,esphome_voice_revision=voice.revision
                    FROM esphome_voice_devices voice WHERE voice.conversation_id=runs.conversation_id AND runs.conversation_id=@id AND runs.status='queued'
                    """;
                await chat.SqlAsync(spoken);
                await chat.RunAsync();
                chat.LastRequestHas(VoiceChannel.BlockOpen);
                await chat.SayAsync("This one is typed.");
                await InsertQueuedRunAsync(chat.Fixture, "This one is spoken.");
                await chat.SqlAsync(spoken);
                await chat.RunAsync();
            }),
            ["another model and back"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SqlAsync("UPDATE conversations SET selected_model='other-model' WHERE id=@id");
                await chat.SayAsync("What do you think?");
                await chat.SqlAsync("UPDATE conversations SET selected_model='test-model' WHERE id=@id");
                await chat.SayAsync("Thanks.");
            }),
            ["the user changes an earlier message"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SayAsync("Do it slowly.");
                var changed = chat.Run!.Id;
                await chat.SayAsync("Thanks.");
                chat.ReadsAgainFrom("Do it slowly.", "the conversation goes on from the changed message");
                await chat.EditAsync(changed, "Do it quickly.");
                await chat.SayAsync("Thanks.");
            }),
            ["the agent's instructions are changed"] = new(async chat =>
            {
                chat.Answers(Answer.Exec("one"));
                await chat.RunAsync();
                await chat.SqlAsync("UPDATE agents SET system_prompt='Another prompt' WHERE id=(SELECT agent_id FROM conversations WHERE id=@id)");
                chat.ReadsAgainFrom("Exact system prompt", "every prompt starts with the agent's instructions");
                await chat.SayAsync("And now?");
                await chat.SayAsync("Thanks.");
            }),
            // Results of tools fill the window. Before, every message summarized just enough of them, and each time the
            // conversation was read again from there.
            ["many messages near the limit of a large window"] = new(async chat =>
            {
                chat.ToolCommand = "head -c 6000 /dev/zero | tr '\\0' o";
                chat.Answers([.. Enumerable.Repeat(Answer.Exec([.. Enumerable.Repeat("one", 12)]), 4)]);
                await chat.RunAsync();
                chat.ReadsAgainAtMost(1, "the context was summarized");
                for (var message = 0; message < 16; message++) await chat.SayAsync("Next: " + new string('n', 3_200));
            })
            { Context = 131_072 },
            // Before, a compaction kept so much that nearly every message needed the next one.
            ["many messages in a small window"] = new(async chat =>
            {
                chat.SummaryCharacters = 6_000;
                await chat.RunAsync();
                // An agent that never notes anything gets the user's messages in up to three summaries.
                chat.ReadsAgainAtMost(6, "the context was summarized");
                for (var message = 0; message < 24; message++) await chat.SayAsync("Next: " + new string('n', 4_800));
            })
            { Context = 32_768 },
        };

        private static readonly (string Provider, EarlierReasoning Template)[] Families =
        [
            (ProviderTypes.LlamaCpp, EarlierReasoning.PreserveThinking),
            (ProviderTypes.LlamaCpp, EarlierReasoning.Dropped),
            (ProviderTypes.Vllm, EarlierReasoning.PreserveThinking),
            (ProviderTypes.TensorFold, EarlierReasoning.Kept)
        ];

        // One case alone: --filter-trait "Case=a plain next message".
        public static IEnumerable<TheoryDataRow<string, string, EarlierReasoning>> Cases() =>
            Scenarios.SelectMany(scenario =>
                // The long cases are about Harness's own maintenance, which is the same for every family.
                (scenario.Value.Context is null ? Families : Families[..1]).Select(family =>
                    new TheoryDataRow<string, string, EarlierReasoning>(scenario.Key, family.Provider, family.Template)
                        .WithTrait("Case", scenario.Key)));

        [PostgreSqlTheory]
        [MemberData(nameof(Cases))]
        public async Task ANewRequestStartsWithWhatTheProviderHasRead(string name, string provider, EarlierReasoning template)
        {
            var scenario = Scenarios[name];
            await using var chat = await PromptReuse.CreateAsync(provider, template, scenario.Context ?? PromptReuse.LargeWindow);
            await scenario.Play(chat);
            chat.AssertNothingElseIsReadAgain();
        }

        // Someone listens there. Elsewhere a run waits a minute for the answer, so that nothing is read again.
        [PostgreSqlFact]
        public async Task TheConversationOfAVoiceDeviceWaitsOnlySecondsForASlowServer()
        {
            await using var chat = await PromptReuse.CreateAsync(ProviderTypes.LlamaCpp, EarlierReasoning.PreserveThinking, PromptReuse.LargeWindow);
            await chat.AddVoiceDeviceAsync();
            await chat.SqlAsync("UPDATE runs SET provider_request_timeout_seconds=300 WHERE conversation_id=@id");
            var asked = 0;
            chat.Server.BeforeMetadata = cancelled => Interlocked.Increment(ref asked) == 1
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancelled) : Task.CompletedTask;
            await chat.RunAsync().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
    }
}
