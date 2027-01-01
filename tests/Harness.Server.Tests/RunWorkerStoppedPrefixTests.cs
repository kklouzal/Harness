using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// What a provider's prompt cache keeps for the request after a run: the prompt it rendered for the last request, and what it
// generated from there. Measured on the rendered prompt, not only on the request, because the chat template decides
// whether earlier reasoning stays (docs/execution.md, "Requests start with what was sent").
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>How a chat template treats the reasoning of turns before the latest user message.</summary>
    public enum EarlierReasoning
    {
        /// <summary>Dropped, without a switch to keep it.</summary>
        Dropped,
        /// <summary>Kept when preserve_thinking is true (Qwen3.6).</summary>
        PreserveThinking,
        /// <summary>Kept for the steps with tool calls alone when preserve_thinking is true (Gemma 4).</summary>
        PreserveStepThinking,
        /// <summary>Kept when clear_thinking is false (GLM).</summary>
        ClearThinking,
        /// <summary>Kept whenever the request has tools (DeepSeek V4).</summary>
        KeptWithTools,
        Kept
    }

    /// <summary>A server that renders its prompt with a chat template and answers from a script.</summary>
    private sealed class TemplateServer(string providerType, EarlierReasoning template,
        Func<int, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];

        /// <summary>The server's day, which its template writes first in every prompt; null: it writes none.</summary>
        internal DateOnly? Day { get; set; }

        /// <summary>The template's argument for another day.</summary>
        internal PromptDate? Date { get; init; }

        internal int Context { get; init; } = 1_000_000;

        /// <summary>How many tokens the server counts in a prompt.</summary>
        internal Func<string, int> Tokens { get; init; } = _ => 17;

        /// <summary>Awaited before every answer that is no completion: a server that is slow or down.</summary>
        internal Func<CancellationToken, Task>? BeforeMetadata { get; set; }

        internal string Render(string body)
        {
            using var request = JsonDocument.Parse(body);
            return Render(request.RootElement);
        }

        private string Render(JsonElement request)
        {
            var kwargs = request.TryGetProperty("chat_template_kwargs", out var given) ? given : default;
            bool? Switch(string name) => kwargs.ValueKind == JsonValueKind.Object && kwargs.TryGetProperty(name, out var value)
                ? value.GetBoolean() : null;
            // llama.cpp turns its own switch, on by default, into the templates' ones.
            var preserve = providerType == ProviderTypes.LlamaCpp ? Switch("preserve_reasoning") ?? true : (bool?)null;
            var tools = request.TryGetProperty("tools", out var declared) && declared.GetArrayLength() > 0;
            var keeps = template switch
            {
                EarlierReasoning.PreserveThinking or EarlierReasoning.PreserveStepThinking => preserve ?? Switch("preserve_thinking") ?? false,
                EarlierReasoning.ClearThinking => preserve ?? !(Switch("clear_thinking") ?? true),
                EarlierReasoning.KeptWithTools => tools,
                _ => template == EarlierReasoning.Kept
            };
            var messages = request.GetProperty("messages").EnumerateArray().ToArray();
            var lastUser = Array.FindLastIndex(messages, message => message.GetProperty("role").GetString() == "user");
            var prompt = new StringBuilder(Day is not { } today ? "" : "Current date: " + (kwargs.ValueKind == JsonValueKind.Object
                && kwargs.TryGetProperty(Date!.Argument, out var day) ? day.GetString() : Date!.Text(today)) + "\n");
            if (tools) prompt.Append(declared.GetRawText());
            for (var index = 0; index < messages.Length; index++)
            {
                var message = messages[index];
                var role = message.GetProperty("role").GetString()!;
                prompt.Append("<|").Append(role).Append("|>");
                if (role == "assistant" && (index > lastUser
                    || keeps && (template != EarlierReasoning.PreserveStepThinking || message.TryGetProperty("tool_calls", out _))))
                    prompt.Append("<think>").Append(message.TryGetProperty(providerType == ProviderTypes.Vllm ? "reasoning" : "reasoning_content",
                        out var reasoning) ? reasoning.GetString() : "").Append("</think>");
                if (message.TryGetProperty("content", out var content) && content.ValueKind != JsonValueKind.Null)
                    prompt.Append(content.ValueKind == JsonValueKind.String ? content.GetString() : content.GetRawText());
                if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    foreach (var call in calls.EnumerateArray())
                        prompt.Append("<call>").Append(call.GetProperty("function").GetProperty("name").GetString()).Append(' ')
                            .Append(call.GetProperty("function").GetProperty("arguments").GetString());
            }
            // vLLM goes on writing the last message instead of opening one.
            return (request.TryGetProperty("continue_final_message", out var goOn) && goOn.GetBoolean() ? prompt : prompt.Append("<|assistant|><think>")).ToString();
        }

        private Dictionary<string, object> Declared() => template switch
        {
            EarlierReasoning.Kept => new() { ["reasoning_replay_field"] = "reasoning_content", ["preserve_reasoning"] = true },
            // It renders requests with and without tools differently, so the server states neither.
            EarlierReasoning.KeptWithTools => new(),
            _ => new() { ["reasoning_replay_field"] = "reasoning_content", ["preserve_reasoning"] = false }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (path.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                Bodies.Add(body);
                return await reply(Bodies.Count, cancellationToken);
            }
            if (BeforeMetadata is { } wait) await wait(cancellationToken);
            int Count()
            {
                using var counted = JsonDocument.Parse(body);
                return Tokens(counted.RootElement.TryGetProperty("messages", out _) ? Render(counted.RootElement)
                    : counted.RootElement.GetProperty(providerType == ProviderTypes.LlamaCpp ? "content" : "prompt").GetString()!);
            }
            object answer = path.Split('/')[^1] switch
            {
                "props" => new
                {
                    default_generation_settings = new { n_ctx = Context },
                    chat_template = Date is null ? "" : "{{ " + Date.Argument + " }}",
                    chat_template_caps = new
                    {
                        supports_tools = true,
                        supports_tool_calls = true,
                        supports_system_role = true,
                        supports_parallel_tool_calls = true,
                        supports_preserve_reasoning = template != EarlierReasoning.Dropped
                    }
                },
                "apply-template" => new { prompt = Render(body) },
                "tokenizer_info" => new { chat_template = "template" },
                "models" => new
                {
                    data = new[] { new { id = "test-model", max_model_len = Context }, new { id = "other-model", max_model_len = Context } },
                    models = new[] { new { model = "test-model", capabilities = new[] { "completion" } }, new { model = "other-model", capabilities = new[] { "completion" } } }
                },
                "health" => new { ok = true, backend = "tensorfold", context_length = Context },
                "tokenize" when providerType == ProviderTypes.TensorFold => new
                {
                    count = Count(),
                    model = JsonDocument.Parse(body).RootElement.GetProperty("model").GetString(),
                    context_length = Context,
                    harness_tokenizer_version = 1,
                    tokens = new[] { 1 },
                    prompt = Render(body),
                    capabilities = Declared()
                },
                "tokenize" when providerType == ProviderTypes.LlamaCpp => new { tokens = Enumerable.Repeat(1, Count()) },
                "tokenize" => new { count = Count(), max_model_len = Context, tokens = new[] { 1 }, token_strs = new[] { Render(body) } },
                _ => throw new InvalidOperationException($"Unexpected request to {path}.")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Sends its text, reports that it was read, and then nothing more until the request is cancelled.</summary>
    private sealed class SilentAfter(string text, TaskCompletionSource read) : Stream
    {
        private readonly byte[] _text = Encoding.UTF8.GetBytes(text);
        private int _position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == _text.Length)
            {
                read.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            var count = Math.Min(buffer.Length, _text.Length - _position);
            _text.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string Delta(string field, string text) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new Dictionary<string, string> { [field] = text }, finish_reason = (string?)null } }
        }) + "\n\n";

    /// <summary>The Stop button: the stored change of POST /api/runs/{id}/cancel, then the running work's cancellation.</summary>
    private static async Task StopAsync(Fixture fixture, Guid runId, CancellationTokenSource stop)
    {
        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken);
            Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, fixture.UserId, runId,
                TestContext.Current.CancellationToken, suppressAutonomousWakes: true));
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await stop.CancelAsync();
    }

    private static int SharedPrefix(string first, string second)
    {
        var length = Math.Min(first.Length, second.Length);
        for (var index = 0; index < length; index++) if (first[index] != second[index]) return index;
        return length;
    }

    private static OpenAiCompatibleProviderAdapter Adapter(string providerType, StubHttpClientFactory factory, ThinkingControlDiscovery discovery)
    {
        var context = new OpenAiCompatibleContextService(factory, discovery);
        return providerType switch
        {
            ProviderTypes.Vllm => new VllmProviderAdapter(context, new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)),
            ProviderTypes.TensorFold => new TensorFoldProviderAdapter(new TensorFoldContextService(context, discovery),
                new ProviderStatusProbe(factory), new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)),
            _ => new LlamaCppProviderAdapter(context, new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
        };
    }

    public enum RunEnding { Finished, StoppedInReasoning, StoppedInReply, StoppedInTool, StoppedBeforeOutput, Failed, Steered, Woken, Notice }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerStoppedPrefixCases
    {
        private const int Steps = 6;
        private static string Reasoning(int step) => $"Reasoning of step {step}: " + new string((char)('a' + step), 400);

        public static TheoryData<string, EarlierReasoning, RunEnding> Cases()
        {
            var data = new TheoryData<string, EarlierReasoning, RunEnding>();
            foreach (var ending in Enum.GetValues<RunEnding>())
            {
                foreach (var template in Enum.GetValues<EarlierReasoning>()) data.Add(ProviderTypes.TensorFold, template, ending);
                data.Add(ProviderTypes.LlamaCpp, EarlierReasoning.Dropped, ending);
                data.Add(ProviderTypes.LlamaCpp, EarlierReasoning.PreserveThinking, ending);
                data.Add(ProviderTypes.Vllm, EarlierReasoning.Dropped, ending);
                data.Add(ProviderTypes.Vllm, EarlierReasoning.PreserveThinking, ending);
                data.Add(ProviderTypes.Vllm, EarlierReasoning.PreserveStepThinking, ending);
            }
            return data;
        }

        // A template that writes the server's day at the start of the prompt (Muse, Llama 3.2): the provider would read all of the
        // conversation again with the first request after midnight. Harness gives it the day the context began, and tells today's in
        // the run's status, as a system message or before the user's text. Without a status the template keeps today's date.
        [PostgreSqlTheory]
        [InlineData(ProviderTypes.LlamaCpp, "current_date", true)]
        [InlineData(ProviderTypes.LlamaCpp, "date_string", false)]
        [InlineData(ProviderTypes.Vllm, "date_string", true)]
        [InlineData(ProviderTypes.Vllm, "current_date", false)]
        [InlineData(ProviderTypes.TensorFold, "conversation_start_date", true)]
        [InlineData(ProviderTypes.TensorFold, "current_date", false)]
        [InlineData(ProviderTypes.LlamaCpp, "current_date", null)]
        public async Task TheFirstRequestAfterMidnightKeepsWhatTheProviderHasRead(string providerType, string argument, bool? systemRole)
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            try
            {
                var workspace = Workspace(fixture);
                var began = await ScalarAsync<DateTime>(fixture.ConnectionString,
                    "SELECT min(created_at) FROM messages WHERE conversation_id=@id", fixture.ConversationId);
                var firstDay = InstanceTimeZone.Day(began, InstanceTimeZone.Current);
                var date = PromptDate.Known.Single(candidate => candidate.Argument == argument);
                using var server = new TemplateServer(providerType, EarlierReasoning.Kept, (_, _) => Task.FromResult(Sse(HttpStatusCode.OK,
                    Delta(providerType == ProviderTypes.Vllm ? "reasoning" : "reasoning_content", Reasoning(1)) + TextStream("Done."))))
                { Date = date, Day = firstDay };
                using var client = new HttpClient(server);
                async Task RunAsync(DateTime now)
                {
                    // Harness has started again in between, so the template is asked again too.
                    var factory = new StubHttpClientFactory(server);
                    var adapter = Adapter(providerType, factory, new ThinkingControlDiscovery(factory, timeProvider: new FixedClock(now)));
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                        (await ClaimStoredAsync(fixture.ConnectionString, providerType)).Executed, providerTurnExecutor: adapter.TurnExecutor,
                        providerPromptMetrics: new StaticRunProviderAdapter(providerType,
                            new OpenAiChatStreamParser.ProviderTurn("unused", null, [], HarnessFinishReason.Completed, null)),
                        providerDisplayName: adapter.Descriptor.DisplayName, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                        runtimeContextStatusService: systemRole is null ? null : new RuntimeContextStatusService(new FixedClock(now)),
                        providerRuntimeSystemMessage: systemRole is { } late ? new RuntimeStatusCapability(late) : null, cancellationToken: token);
                }

                await RunAsync(began);
                await SetProviderTypeAsync(fixture, providerType);
                var known = server.Render(server.Bodies[^1]) + Reasoning(1) + "</think>Done.";
                Assert.StartsWith($"Current date: {date.Text(firstDay)}\n", known, StringComparison.Ordinal);
                Assert.DoesNotContain("Today is", known, StringComparison.Ordinal);

                server.Day = firstDay.AddDays(1);
                await QueueToolReplayContinuationAsync(fixture);
                await RunAsync(began.AddDays(1));

                var prompt = server.Render(server.Bodies[^1]);
                if (systemRole is null)
                {
                    Assert.StartsWith($"Current date: {date.Text(firstDay.AddDays(1))}\n", prompt, StringComparison.Ordinal);
                    return;
                }
                Assert.StartsWith(known, prompt, StringComparison.Ordinal);
                Assert.Contains($"\nToday is {firstDay.AddDays(1):yyyy-MM-dd}; the date at the start of the prompt is the day this context began.\n",
                    prompt[known.Length..], StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private sealed class FixedClock(DateTime now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
        }

        [PostgreSqlTheory]
        [MemberData(nameof(Cases))]
        public async Task TheNextRequestKeepsWhatTheProviderHasRead(string providerType, EarlierReasoning template, RunEnding ending)
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var cancellation = new RunCancellationCoordinator();
                using var wakeSignal = new ConversationWakeSignal();
                var wakes = new ConversationWakeStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"), wakeSignal);
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var workspace = Workspace(fixture);
                var generated = "";
                RunSteeringService? steering = null;
                RunWorker.RunClaim? stored = null;
                var tools = 0;
                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = async execution =>
                    {
                        if (++tools == Steps && ending == RunEnding.StoppedInTool)
                        {
                            reached.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, execution);
                        }
                        if (tools == Steps - 1 && ending == RunEnding.Steered)
                            await steering!.ApplyAsync(fixture.UserId, stored!.Id, "steer", "Look at the second file instead.", token);
                        if (tools == Steps - 1 && ending == RunEnding.Woken)
                            await ExecuteAsync(fixture.ConnectionString, """
                                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                                SELECT gen_random_uuid(),owner_user_id,conversation_id,'runtime',gen_random_uuid(),@value,clock_timestamp()-interval '1 second'
                                FROM runs WHERE id=@id;
                                """, stored!.Id, "A background job finished.");
                        return await ExecTool.ExecuteAsync("head -c 900 /dev/zero | tr '\\0' o",
                            workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                    }
                };
                TemplateServer? server = null;
                server = new TemplateServer(providerType, template, (request, _) =>
                {
                    if (request <= Steps)
                    {
                        var arguments = $"{{\"command\":\"step {request}\"}}";
                        generated = Reasoning(request) + $"</think><call>{ExecTool.Name} {arguments}";
                        return Task.FromResult(Sse(HttpStatusCode.OK, Delta(providerType == ProviderTypes.Vllm ? "reasoning" : "reasoning_content", Reasoning(request))
                            + ToolStream($"call-{request}", ExecTool.Name, arguments)));
                    }
                    if (request > Steps + 1)
                    {
                        generated = "";
                        return Task.FromResult(Sse(HttpStatusCode.OK, TextStream("Done.")));
                    }
                    const string text = "The first half of the reply that the user has already read";
                    var reasoning = Delta(providerType == ProviderTypes.Vllm ? "reasoning" : "reasoning_content", Reasoning(request));
                    (generated, var sent) = ending switch
                    {
                        RunEnding.StoppedInReasoning => (Reasoning(request), reasoning),
                        RunEnding.StoppedInReply => (Reasoning(request) + "</think>" + text, reasoning + Delta("content", text)),
                        RunEnding.StoppedBeforeOutput => ("", ""),
                        _ => (Reasoning(request) + "</think>" + text, reasoning + TextStream(text))
                    };
                    if (ending == RunEnding.Failed)
                    {
                        generated = "";
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                        { Content = new StringContent("{\"error\":{\"message\":\"refused\"}}", Encoding.UTF8, "application/json") });
                    }
                    return Task.FromResult(ending is RunEnding.StoppedInReasoning or RunEnding.StoppedInReply or RunEnding.StoppedBeforeOutput
                        ? Sse(HttpStatusCode.OK, new SilentAfter(sent, reached)) : Sse(HttpStatusCode.OK, sent));
                });
                using var client = new HttpClient(server);
                var factory = new StubHttpClientFactory(server);
                var discovery = new ThinkingControlDiscovery(factory);
                var adapter = Adapter(providerType, factory, discovery);
                steering = new RunSteeringService(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                    new ProviderPluginDescriptorCatalog([adapter]), new RunSteeringCoordinator(), cancellation, broadcaster);
                var metrics = new StaticRunProviderAdapter(providerType,
                    new OpenAiChatStreamParser.ProviderTurn("unused", null, [], HarnessFinishReason.Completed, null));
                Task ExecuteRunAsync(RunWorker.RunClaim claim, CancellationToken cancelled) => ExecuteClaimedRunAsync(fixture.ConnectionString, null,
                    workspace, client, claim, providerTurnExecutor: adapter.TurnExecutor, providerPromptMetrics: metrics,
                    providerDisplayName: adapter.Descriptor.DisplayName, execRuntime: runtime, conversationWakeStore: wakes, cancellationToken: cancelled);

                (stored, var first) = await ClaimStoredAsync(fixture.ConnectionString, providerType);
                await SetProviderTypeAsync(fixture, providerType);
                var stopped = ending is RunEnding.StoppedInReasoning or RunEnding.StoppedInReply or RunEnding.StoppedInTool or RunEnding.StoppedBeforeOutput;
                var run = ExecuteRunAsync(first, stop.Token);
                if (stopped)
                {
                    // A run that ends before it was stopped shows why.
                    if (await Task.WhenAny(reached.Task, run).WaitAsync(TimeSpan.FromSeconds(30), token) == run) await run;
                    await StopAsync(fixture, stored.Id, stop);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                }
                else if (ending == RunEnding.Failed)
                {
                    var failure = await Assert.ThrowsAnyAsync<Exception>(() => run);
                    await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, stored.Id, RunWorker.FailureText(failure), token);
                }
                else await run;

                var steps = server.Bodies.Select(server.Render).ToArray();
                const string opening = "<|assistant|><think>"; // Ends every prompt; the reply takes its place.
                // During the run too, also past the message that arrived in it.
                if (template != EarlierReasoning.Dropped)
                    foreach (var (before, after) in steps.Zip(steps.Skip(1)))
                        Assert.StartsWith(before[..^opening.Length], after, StringComparison.Ordinal);
                var known = steps[^1] + generated;
                if (ending == RunEnding.Notice)
                    await ExecuteAsync(fixture.ConnectionString, """
                        INSERT INTO runs(id,owner_user_id,conversation_id,status) SELECT @value,owner_user_id,conversation_id,'queued' FROM runs WHERE id=@id;
                        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        SELECT gen_random_uuid(),owner_user_id,conversation_id,@value,0,'user','[Harness heartbeat report] All is well.' FROM runs WHERE id=@id;
                        UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@value;
                        """, stored.Id, Guid.NewGuid());
                await QueueToolReplayContinuationAsync(fixture);
                var next = server.Bodies.Count;
                await ExecuteRunAsync((await ClaimStoredAsync(fixture.ConnectionString, providerType)).Executed, token);
                var prompt = server.Render(server.Bodies[next]);
                var kept = SharedPrefix(known, prompt);
                // A template that drops earlier reasoning and has no switch reads the last user message's turn again, no more.
                if (template == EarlierReasoning.Dropped) Assert.InRange(kept, steps[^1].LastIndexOf("<|user|>", StringComparison.Ordinal), known.Length);
                // Everything else goes on from the end of the last request, and from the end of a reply that was shown,
                // unless the template drops the reasoning of that reply.
                else if (template == EarlierReasoning.PreserveStepThinking || ending is RunEnding.StoppedInReasoning or RunEnding.StoppedInTool or RunEnding.StoppedBeforeOutput or RunEnding.Failed)
                    Assert.InRange(kept, steps[^1].Length - opening.Length, known.Length);
                else Assert.Equal(known.Length, kept);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
