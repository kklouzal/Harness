using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Whole conversations in which several things happen between two requests. Each request must start with everything its model
// has read in the conversation (docs/execution.md, "Requests start with what was sent"), measured on the rendered prompt.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>
    /// A conversation with a scripted provider. A script names replies and events in order: an event happens while the request
    /// before the next reply is answered, while the run is paused, or before the next run. Without a script a seed decides.
    /// </summary>
    private sealed class Conversation(Fixture fixture, string providerType, EarlierReasoning template, bool systemRole, int seed) : IDisposable
    {
        private static readonly (int Weight, string Kind)[] Replies = [(35, "tool"), (12, "tools"), (6, "textual"), (6, "cut"), (6, "malformed"),
            (6, "unknown-tool"), (3, "reasoning-only"), (4, "retry"), (4, "outage"), (4, "broken"), (3, "refused"), (4, "stop-reasoning"),
            (4, "stop-reply"), (3, "restart-reply")];
        private static readonly string[] Events = ["wake", "steer", "number", "report", "take-back", "level-on", "level-off", "level-default", "model"];
        private readonly Random _random = new(seed);
        private readonly PauseHarness _harness = new(fixture.ConnectionString);
        private readonly AssistantDeltaBroadcaster _broadcaster = new();
        private readonly UserNotificationBroadcaster _notifications = new();
        private readonly RunCancellationCoordinator _cancellation = new();
        private readonly ConversationWakeSignal _wakeSignal = new();
        private readonly WorkspaceSettings _workspace = Workspace(fixture);
        private readonly List<string> _happened = [];
        private readonly List<(string Body, string Model, string Before, string? TakenBack)> _sent = [];
        private Queue<string>? _script;
        private TemplateServer? _server;
        private RunSteeringService? _steering;
        private RunWorker.RunClaim? _stored;
        private Guid _last = fixture.RunId;
        private string _model = "test-model";
        private string? _effort, _takenBack;
        private TaskCompletionSource _reached = new();
        private int _calls, _texts, _down, _steps;
        private bool _restart;

        private static CancellationToken Token => TestContext.Current.CancellationToken;
        private Task<T?> ReadAsync<T>(string sql) => ScalarAsync<T>(fixture.ConnectionString, sql, fixture.ConversationId);
        private Task<bool> QueuedAsync() => ReadAsync<bool>("SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@id AND status='queued')");
        private string Think() => _server!.Bodies[^1].Contains("continue_final_message", StringComparison.Ordinal) ? "" // It goes on with its text.
            : Delta(providerType == ProviderTypes.Vllm ? "reasoning" : "reasoning_content", $"Thought {++_texts} " + new string((char)('a' + _texts % 26), 60));

        private async Task HappenAsync(string kind)
        {
            switch (kind)
            {
                case "steer":
                    if (_stored is null) return;
                    await _steering!.ApplyAsync(fixture.UserId, _stored.Id, $"steer-{++_texts}", $"Also look at {_texts}.", Token);
                    break;
                case "wake":
                    await ExecuteAsync(fixture.ConnectionString, """
                        INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                        SELECT gen_random_uuid(),owner_user_id,id,'runtime',gen_random_uuid(),@value,clock_timestamp()-interval '1 second'
                        FROM conversations WHERE id=@id;
                        """, fixture.ConversationId, $"Notice {++_texts} arrived.");
                    break;
                case "number":
                    await ExecuteAsync(fixture.ConnectionString, $"UPDATE conversations SET subagent_number={_random.Next(5)} WHERE id=@id", fixture.ConversationId);
                    break;
                case "level-on" or "level-off": _effort = kind[6..]; break;
                case "level-default": _effort = null; break;
                case "model": _model = _model == "test-model" ? "other-model" : "test-model"; break;
                case "report": // A heartbeat's result, which joins a conversation that is not busy as a finished turn.
                    if (_stored is not null || await QueuedAsync()) return;
                    await ExecuteAsync(fixture.ConnectionString, """
                        INSERT INTO runs(id,owner_user_id,conversation_id,status) SELECT @value,owner_user_id,id,'queued' FROM conversations WHERE id=@id;
                        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        SELECT gen_random_uuid(),owner_user_id,id,@value,0,'user','[Harness heartbeat report] All is well.' FROM conversations WHERE id=@id;
                        UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@value;
                        """, fixture.ConversationId, Guid.NewGuid());
                    break;
                case "take-back": // The latest message and all that followed it.
                    if (_stored is not null || _takenBack is not null || _last == fixture.RunId || await QueuedAsync()
                        || await ScalarAsync<bool>(fixture.ConnectionString, "SELECT transcript_hidden_by IS NOT NULL FROM runs WHERE id=@id", _last)) return;
                    _takenBack = await ScalarAsync<string>(fixture.ConnectionString,
                        "SELECT split_part(content,E'\\n',1) FROM messages WHERE run_id=@id AND run_sequence=0", _last);
                    await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                    {
                        await connection.OpenAsync(Token);
                        await using var transaction = await connection.BeginTransactionAsync(Token);
                        await TranscriptVisibility.ApplyAsync(connection, transaction, fixture.UserId, fixture.ConversationId,
                            new(Guid.NewGuid(), _last, null, HidesTarget: true), Token);
                        await transaction.CommitAsync(Token);
                    }
                    break;
                default: throw new InvalidOperationException($"Unknown event {kind}.");
            }
            _happened.Add(kind);
        }

        private async Task ArriveAsync()
        {
            if (_script is not null)
                while (_script.TryPeek(out var next) && Events.Contains(next)) await HappenAsync(_script.Dequeue());
            else
                for (var count = _random.Next(3); count > 0; count--) await HappenAsync(Events[_random.Next(_stored is null ? Events.Length : 3)]);
        }

        private string NextReply()
        {
            if (_script is not null) return _script.Dequeue();
            if (--_steps <= 0) return "end";
            var at = _random.Next(Replies.Sum(reply => reply.Weight));
            return Replies.First(reply => (at -= reply.Weight) < 0).Kind;
        }

        private object Call(int index = 0, string arguments = "{\"command\":\"printf one\"}", string name = ExecTool.Name) =>
            new { index, id = $"call-{++_calls}", type = "function", function = new { name, arguments } };

        private async Task<HttpResponseMessage> ReplyAsync()
        {
            _sent.Add((_server!.Bodies[^1], _model, string.Join(' ', _happened), _takenBack));
            _happened.Clear();
            _takenBack = null;
            if (_down > 0)
            {
                _down--;
                return new(HttpStatusCode.ServiceUnavailable);
            }
            await ArriveAsync();
            var kind = NextReply();
            _happened.Add(kind);
            _restart = kind == "restart-reply";
            if (kind is "retry") _down = 1;
            if (kind is "outage" or "broken") _down = 1 + ProviderTransientRetry.MaxRetries;
            return kind switch
            {
                "end" => Sse(HttpStatusCode.OK, Think() + TextStream($"Done {++_texts}.")),
                "tool" or "retry" or "outage" => Sse(HttpStatusCode.OK, Think() + ToolCallsStream([Call()])),
                "tools" => Sse(HttpStatusCode.OK, Think() + Delta("content", "I will look.") + ToolCallsStream([Call(), Call(1), Call(2)])),
                "textual" => Sse(HttpStatusCode.OK, TextStream(TextualToolCallTests.DsmlReply)),
                "cut" => Sse(HttpStatusCode.OK, Think() + LengthStream($"Cut {++_texts}")),
                "malformed" => Sse(HttpStatusCode.OK, Think() + ToolCallsStream([Call(arguments: "{\"command\": printf")])),
                "unknown-tool" => Sse(HttpStatusCode.OK, Think() + ToolCallsStream([Call(arguments: "{}", name: "no_such_tool")])),
                "reasoning-only" => Sse(HttpStatusCode.OK, Think() + TextStream("")),
                "broken" => Sse(HttpStatusCode.OK, new BreakingStream(Think() + Delta("content", "The first half"))),
                "refused" => new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"refused\"}}", Encoding.UTF8, "application/json") },
                "stop-reasoning" => Sse(HttpStatusCode.OK, new SilentAfter(Think(), _reached)),
                "stop-reply" or "restart-reply" => Sse(HttpStatusCode.OK, new SilentAfter(Think() + Delta("content", "The first half"), _reached)),
                _ => throw new InvalidOperationException($"Unknown reply {kind}.")
            };
        }

        /// <summary>Holds the conversation: the script's runs, or six of the seed's.</summary>
        internal async Task HoldAsync(string? script)
        {
            _script = script is null ? null : new(script.Split(' '));
            _server = new TemplateServer(providerType, template, (_, _) => ReplyAsync());
            using var client = new HttpClient(_server);
            var factory = new StubHttpClientFactory(_server);
            var adapter = Adapter(providerType, factory, new ThinkingControlDiscovery(factory));
            var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), _wakeSignal);
            _steering = SteeringService(fixture, client, _broadcaster, _notifications, _cancellation);
            var skills = new SkillStore(fixture.ConnectionString);
            await skills.SetModeAsync(fixture.UserId, SkillMode.Active, Token);
            await skills.CreateUserSkillAsync(fixture.UserId, SkillContractTests.Example, Token);
            var runtime = new RecordingExecRuntime(_workspace)
            {
                ExecutionOverride = async execution =>
                {
                    if (_script is null)
                    {
                        await ArriveAsync();
                        if (_random.Next(20) == 0)
                        {
                            _restart = _random.Next(2) == 0;
                            _happened.Add(_restart ? "restart-tool" : "stop-tool");
                            _reached.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, execution);
                        }
                    }
                    return await ExecTool.ExecuteAsync("printf x", _workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                        TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                }
            };
            for (var run = 0; _script is null ? run < 6 : _script.Count > 0; run++)
            {
                if (run > 0)
                {
                    await ArriveAsync();
                    if (!await QueuedAsync()) await InsertQueuedRunAsync(fixture, run % 3 == 1 ? $"Validate a zebra archive {run}." : $"Go on with {run}.");
                }
                await ExecuteAsync(fixture.ConnectionString, $"""
                    UPDATE runs SET provider_model='{_model}',provider_reasoning_effort={(_effort is null ? "NULL" : $"'{_effort}'")},
                        provider_configuration='{ThinkingTestConfiguration.Boolean}' WHERE conversation_id=@id AND status='queued'
                    """, fixture.ConversationId);
                _steps = _random.Next(1, 9);
                (_stored, var claim) = await ClaimStoredAsync(fixture.ConnectionString, providerType);
                _last = _stored.Id;
                while (claim is not null)
                {
                    _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    var work = RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, _workspace, claim, adapter.TurnExecutor, new AnyPromptMetrics(adapter),
                        ProviderCapabilities.DeferredToolExecution, _broadcaster, stop.Token, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096),
                        providerDisplayName: adapter.Descriptor.DisplayName, execRuntime: runtime, runtimeContextStatusService: new RuntimeContextStatusService(),
                        providerRuntimeSystemMessage: new RuntimeStatusCapability(systemRole), timeProvider: new RetryDelayTimeProvider(),
                        conversationWakeStore: wakes, skillStore: skills, pauses: _harness.Pauses);
                    claim = null;
                    if (await Task.WhenAny(_reached.Task, work).WaitAsync(TimeSpan.FromSeconds(60), Token) != work)
                    {
                        if (_restart) await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString, Token);
                        else await StopAsync(fixture, _stored.Id, stop);
                        await stop.CancelAsync();
                        await Assert.ThrowsAnyAsync<Exception>(() => work);
                        break;
                    }
                    try { await work; }
                    catch (RunPausedException)
                    {
                        await ArriveAsync();
                        claim = await ResumeAsync(fixture, _harness, _stored, providerType);
                    }
                    catch (Exception exception) when (exception is ProviderHttpStatusException or InvalidOperationException)
                    {
                        await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, _stored.Id, RunWorker.FailureText(exception), Token);
                    }
                }
                _stored = null;
            }
        }

        /// <summary>Each prompt starts with the one its model read before it; after a message was taken back, with all that came before that message.</summary>
        internal void AssertEachModelKeepsWhatItRead()
        {
            const string opening = "<|assistant|><think>";
            var read = new Dictionary<string, string>();
            var takenBack = new Dictionary<string, List<string>>();
            foreach (var (body, model, before, message) in _sent)
            {
                var prompt = _server!.Render(body);
                foreach (var name in new[] { "test-model", "other-model" })
                    if (message is not null) (takenBack.TryGetValue(name, out var known) ? known : takenBack[name] = []).Add(message);
                if (read.TryGetValue(model, out var earlier))
                {
                    var known = earlier[..^opening.Length];
                    if (takenBack.Remove(model, out var gone)
                        && gone.Select(text => known.IndexOf(text, StringComparison.Ordinal)).Where(at => at >= 0).DefaultIfEmpty(-1).Min() is >= 0 and var from)
                        known = known[..(Math.Max(known.LastIndexOf("</think>", from, StringComparison.Ordinal), known.LastIndexOf("<|tool|>", from, StringComparison.Ordinal)) + 8)];
                    var kept = SharedPrefix(known, prompt);
                    Assert.True(kept == known.Length, $"Seed {seed}, after \"{before}\": {known.Length - kept} of {known.Length} characters are read again."
                        + $"\nread: {Around(known, kept)}\nsent: {Around(prompt, kept)}");
                }
                read[model] = prompt;
            }

            static string Around(string value, int at) => JsonSerializer.Serialize(value[Math.Max(0, at - 60)..Math.Min(value.Length, at + 160)],
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        public void Dispose()
        {
            _broadcaster.Dispose();
            _notifications.Dispose();
            _cancellation.Dispose();
            _wakeSignal.Dispose();
        }
    }

    // Counts any prompt, whatever its tools and reasoning level; what the model supports is the server's own answer.
    private sealed class AnyPromptMetrics(IProviderPromptMetricsCapability server) : IProviderPromptMetricsCapability
    {
        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            server.GetModelSupportAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options, CancellationToken cancellationToken) => Task.FromResult(3);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(3);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new ProviderContextCapability(ProviderContextState.Available, 131_072),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCombinedEventCases
    {
        [PostgreSqlTheory]
        [InlineData("steer outage steer tool end end")] // A follow-up while the run waits for its provider, after another one.
        [InlineData("tool end level-on tool end level-default end level-off end")]
        [InlineData("tool end model tool end model tool end model end")] // Each model reads on where it was.
        [InlineData("tool end level-on end model end level-off end model tool end")]
        public async Task ANextRequestStartsWithWhatItsModelHasRead(string script)
        {
            await HoldAsync(ProviderTypes.TensorFold, EarlierReasoning.PreserveThinking, systemRole: true, 0, script);
            await HoldAsync(ProviderTypes.Vllm, EarlierReasoning.Kept, systemRole: false, 0, script);
        }

        [PostgreSqlTheory]
        [InlineData(22)]
        [InlineData(36)]
        [InlineData(71)]
        public Task SoItDoesInAnyMixOfEvents(int seed) => HoldAsync(
            (seed % 3) switch { 0 => ProviderTypes.TensorFold, 1 => ProviderTypes.LlamaCpp, _ => ProviderTypes.Vllm },
            (seed % 3) switch { 0 => EarlierReasoning.KeptWithTools, 1 => EarlierReasoning.PreserveThinking, _ => EarlierReasoning.Kept },
            systemRole: seed % 2 == 0, seed, script: null);

        private static async Task HoldAsync(string providerType, EarlierReasoning template, bool systemRole, int seed, string? script)
        {
            var fixture = await CreateFixture();
            try
            {
                using var conversation = new Conversation(fixture, providerType, template, systemRole, seed);
                await conversation.HoldAsync(script);
                conversation.AssertEachModelKeepsWhatItRead();
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
