using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class LlamaCppSettingsTests
{
    [Fact]
    public void FromConfiguration_RequiresEveryConcreteSetting()
    {
        var missing = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(new ConfigurationBuilder().Build()));
        Assert.Contains("LlamaCpp:BaseUrl", missing.Message, StringComparison.Ordinal);

        var invalidUrl = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("not-a-url", "model", "30")));
        Assert.Contains("absolute HTTP", invalidUrl.Message, StringComparison.Ordinal);

        var invalidTimeout = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("http://localhost:8081", "model", "0")));
        Assert.Contains("1 to 86400", invalidTimeout.Message, StringComparison.Ordinal);
        var longTimeout = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("http://localhost:8081", "model", "86401")));
        Assert.Contains("1 to 86400", longTimeout.Message, StringComparison.Ordinal);

        var query = Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("http://localhost:8081/?key=value", "model", "30")));
        Assert.Contains("query or fragment", query.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration("https://user:secret@localhost/", "model", "30")));
        Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration(
                "https://localhost/" + new string('x', 2_000), "model", "30")));
        Assert.Throws<InvalidOperationException>(() =>
            LlamaCppSettings.FromConfiguration(Configuration(
                "https://localhost/", new string('m', ProviderConfig.MaxModelLength + 1), "30")));
    }

    [Fact]
    public void FromConfiguration_ParsesConcreteSettings()
    {
        var settings = LlamaCppSettings.FromConfiguration(
            Configuration("http://localhost:8081/base", "local-model", "45"));

        Assert.Equal(new Uri("http://localhost:8081/base/"), settings.BaseUrl);
        Assert.Equal("local-model", settings.Model);
        Assert.Equal(TimeSpan.FromSeconds(45), settings.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(900), LlamaCppSettings.FromConfiguration(
            Configuration("http://localhost:8081/base", "local-model", "900")).RequestTimeout);
    }

    [Fact]
    public void ReservedCompletionTokensFromConfiguration_DoesNotRequireProviderMetadata()
    {
        var empty = new ConfigurationBuilder().Build();
        var configured = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["LlamaCpp:ReservedCompletionTokens"] = "2048"
            }).Build();

        Assert.Equal(4096, RuntimeSettingsDefaults.FromConfiguration(empty).ReservedCompletionTokens);
        Assert.Equal(2048, RuntimeSettingsDefaults.FromConfiguration(configured).ReservedCompletionTokens);
        Assert.Equal(4096, RuntimeSettingsDefaults.FromConfiguration(empty).ArchiveSummaryTargetCharacters);
        Assert.Equal(8192, RuntimeSettingsDefaults.FromConfiguration(empty).RecentSummaryTargetCharacters);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("131073")]
    [InlineData("not-an-integer")]
    public void ReservedCompletionTokensFromConfiguration_RejectsInvalidValue(string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["LlamaCpp:ReservedCompletionTokens"] = value
            }).Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            RuntimeSettingsDefaults.FromConfiguration(configuration));

        Assert.Contains("1 to 131072", exception.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Configuration(string url, string model, string timeout) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LlamaCpp:BaseUrl"] = url,
            ["LlamaCpp:Model"] = model,
            ["LlamaCpp:RequestTimeoutSeconds"] = timeout
        }).Build();
}

public sealed class RunWorkerFailureTextTests
{
    [Theory]
    [InlineData(-1L, 0L, null)]
    [InlineData(1L, null, null)]
    [InlineData(null, null, 1L)]
    [InlineData(1L, 0L, 2L)]
    public void ProviderUsageMustBeCompleteNonnegativeAndInternallyConsistent(
        long? promptTokens,
        long? completionTokens,
        long? cachedPromptTokens)
    {
        var error = Assert.Throws<ProviderProtocolException>(() =>
            RunWorker.ValidateProviderUsage(
                new HarnessTurnUsage(promptTokens, completionTokens, cachedPromptTokens),
                "Custom"));

        Assert.Equal("Custom returned invalid token usage.", error.Message);
        RunWorker.ValidateProviderUsage(new HarnessTurnUsage(null, null, null));
        RunWorker.ValidateProviderUsage(new HarnessTurnUsage(5, 2, 3));
    }

    [Theory]
    [InlineData(null, null, 1L)]
    [InlineData(5L, 1L, -1L)]
    [InlineData(5L, 1L, 6L)]
    public void ProviderCacheWriteUsageMustBeNonnegativeAndBoundedByPromptUsage(
        long? promptTokens,
        long? completionTokens,
        long? cacheWritePromptTokens)
    {
        Assert.Throws<ProviderProtocolException>(() => RunWorker.ValidateProviderUsage(
            new HarnessTurnUsage(
                promptTokens, completionTokens, CachedPromptTokens: null,
                CacheWritePromptTokens: cacheWritePromptTokens)));
        RunWorker.ValidateProviderUsage(new HarnessTurnUsage(5, 1, null, 2));
    }

    [Theory]
    [InlineData(10L, null)]
    [InlineData(null, 100L)]
    [InlineData(-1L, 100L)]
    [InlineData(10L, 0L)]
    public void ProviderContextUsageMustBePairedAndWithinTelemetryBounds(
        long? contextTokens,
        long? contextMaximumTokens)
    {
        Assert.Throws<ProviderProtocolException>(() => RunWorker.ValidateProviderUsage(
            new HarnessTurnUsage(
                PromptTokens: null,
                CompletionTokens: null,
                CachedPromptTokens: null,
                CacheWritePromptTokens: null,
                ContextTokens: contextTokens,
                ContextMaximumTokens: contextMaximumTokens)));

        RunWorker.ValidateProviderUsage(new HarnessTurnUsage(
            PromptTokens: null,
            CompletionTokens: null,
            CachedPromptTokens: null,
            CacheWritePromptTokens: null,
            ContextTokens: 110,
            ContextMaximumTokens: 100));
    }

    [Fact]
    public void ProviderTurnEnvelopeMustMatchTheAdvertisedExecutionMode()
    {
        var completed = new HarnessTurnResult(
            null, null, "done", null, [],
            new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
        RunWorker.ValidateProviderTurnResult(
            completed, "Custom", true, false, false);

        var inconsistent = completed with
        {
            ToolCalls = [new HarnessToolCall("call", "exec", "{}")]
        };
        var error = Assert.Throws<ProviderProtocolException>(() =>
            RunWorker.ValidateProviderTurnResult(
                inconsistent, "Custom", true, false, false));
        Assert.Equal("Custom returned an inconsistent turn envelope.", error.Message);

        var nativeIdsFromNonNative = completed with { ContinuationId = "opaque" };
        Assert.Throws<ProviderProtocolException>(() =>
            RunWorker.ValidateProviderTurnResult(
                nativeIdsFromNonNative, "Custom", true, false, false));
    }

    [Theory]
    [InlineData(1, 1_049_088)]
    [InlineData(4_096, 3_145_728)]
    [InlineData(131_072, RunWorker.MaxProviderStreamBytes)]
    [InlineData(int.MaxValue, RunWorker.MaxProviderStreamBytes)]
    public void ProviderStreamByteLimitScalesWithCompletionBudgetAndClampsSafely(
        int maxCompletionTokens,
        int expectedBytes)
    {
        Assert.Equal(expectedBytes, RunWorker.CalculateProviderStreamByteLimit(maxCompletionTokens));
    }

    [Fact]
    public void ProviderStreamByteLimitRejectsNonPositiveCompletionBudget()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RunWorker.CalculateProviderStreamByteLimit(0));
    }

    [Fact]
    public void ProviderTimeoutWithoutPartialOutputNamesTheProviderCall()
    {
        var exception = ProviderTimeout(new OpenAiChatStreamParser.PartialProviderTurn(null, null));

        Assert.Equal("Provider call timed out.", RunWorker.FailureText(exception));
    }

    [Fact]
    public void ProviderTimeoutBeforeStreamNamesTheProviderCall()
    {
        var exception = new RunWorker.ProviderCallTimeoutException(new OperationCanceledException());

        Assert.Equal("Provider call timed out.", RunWorker.FailureText(exception));
    }

    [Fact]
    public void NativeCodexTimeoutRetainsProviderTimeoutSemantics()
    {
        Assert.Equal(
            "Provider call timed out.",
            RunWorker.FailureText(new TimeoutException("native detail")));
    }

    [Fact]
    public void ExplicitCancellationIsNotRelabeledAsProviderTimeout()
    {
        Assert.Equal("Run was cancelled.", RunWorker.FailureText(new OperationCanceledException()));
    }

    [Theory]
    [InlineData("partial answer", null)]
    [InlineData(null, "partial reasoning")]
    public void ProviderTimeoutWithPartialOutputSaysItWasSaved(string? content, string? reasoning)
    {
        var exception = ProviderTimeout(new OpenAiChatStreamParser.PartialProviderTurn(content, reasoning));

        Assert.Equal("Provider call timed out; partial output was saved.", RunWorker.FailureText(exception));
    }

    [Fact]
    public void CompletionLimitFailureIsDistinctFromMalformedProtocol()
    {
        var exception = new OpenAiChatStreamParser.ProviderCompletionLimitException(
            "llama.cpp", new OpenAiChatStreamParser.PartialProviderTurn("partial answer", "partial reasoning"),
            new OpenAiChatStreamParser.ProviderUsage(10, 4096, 4106));

        Assert.Equal(
            "llama.cpp exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
            RunWorker.FailureText(exception));
    }

    [Fact]
    public void CompletionLimitWithReasoningAndWhitespaceOnlyAnswerReportsSavedPartialOutput()
    {
        var exception = new OpenAiChatStreamParser.ProviderCompletionLimitException(
            "llama.cpp", new OpenAiChatStreamParser.PartialProviderTurn(" \t\r\n", "partial reasoning"),
            null);

        Assert.Equal(
            "llama.cpp exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
            RunWorker.FailureText(exception));
    }

    [Fact]
    public void CompletionLimitWithOnlyWhitespaceAnswerReportsNoPartialOutput()
    {
        var exception = new OpenAiChatStreamParser.ProviderCompletionLimitException(
            "llama.cpp", new OpenAiChatStreamParser.PartialProviderTurn(" \t\r\n", null),
            null);

        Assert.Equal(
            "llama.cpp exhausted its completion-token budget (finish_reason 'length'); no partial output was available.",
            RunWorker.FailureText(exception));
    }

    [Fact]
    public void VllmCompletionLimitRetainsItsProviderLabel()
    {
        var exception = new OpenAiChatStreamParser.ProviderCompletionLimitException(
            "vLLM",
            new OpenAiChatStreamParser.PartialProviderTurn("partial answer", null),
            new OpenAiChatStreamParser.ProviderUsage(10, 4096, 4106));

        Assert.Equal(
            "vLLM exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
            RunWorker.FailureText(exception));
    }

    [Theory]
    [InlineData("llama.cpp")]
    [InlineData("vLLM")]
    [InlineData("Codex")]
    public void NeutralProviderFailuresCarryOnlyAdapterNormalizedMessages(string providerLabel)
    {
        Assert.Equal(
            $"{providerLabel} returned invalid JSON.",
            RunWorker.FailureText(new ProviderProtocolException(
                $"{providerLabel} returned invalid JSON.")));
        Assert.Equal(
            $"{providerLabel} request is unavailable.",
            RunWorker.FailureText(new ProviderUnavailableException(
                $"{providerLabel} request is unavailable.")));
    }

    [Fact]
    public void RawTransportFailuresAreNotInterpretedByCore()
    {
        var failure = RunWorker.FailureText(new HttpRequestException("upstream unavailable"));

        Assert.Equal("Run failed unexpectedly.", failure);
    }

    private static OpenAiChatStreamParser.ProviderStreamCanceledException ProviderTimeout(
        OpenAiChatStreamParser.PartialProviderTurn partialTurn) =>
        new(partialTurn, new OperationCanceledException(), new CancellationToken(canceled: true));

    private static IReadOnlyList<HarnessMessage> Messages(string userContent) =>
        [HarnessMessage.User(userContent)];
}

public sealed class RunWorkerWakeSignalTests
{
    [Fact]
    public async Task SignalWakesIdleWaitWithoutWaitingForFallback()
    {
        var signal = new RunWorkerWakeSignal();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var wait = signal.WaitAsync(TimeSpan.FromHours(1), cancellation.Token);
        Assert.False(wait.IsCompleted);

        signal.Signal();

        Assert.True(await wait);
    }

    [Fact]
    public async Task SignalsCoalesceWithoutRequiringAWaitingConsumer()
    {
        var signal = new RunWorkerWakeSignal();

        signal.Signal();
        var repeatedSignals = Task.Run(() =>
            Parallel.For(0, 10_000, _ => signal.Signal()));
        await repeatedSignals.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.False(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task IdleWaitObservesShutdownCancellation()
    {
        var signal = new RunWorkerWakeSignal();
        using var cancellation = new CancellationTokenSource();
        var wait = signal.WaitAsync(TimeSpan.FromHours(1), cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    private static string TensorFoldWorkerTelemetryStream(
        string delta, string finish, string? usage, string timings) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":null}]}\n\n"
        + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"" + finish + "\"}]"
        + (usage is null ? "" : ",\"usage\":" + usage) + ",\"tensorfold\":" + timings + "}\n\n"
        + "data: [DONE]\n\n";

    private static async Task<HarnessProviderMetrics?> ReadWorkerProviderMetricsAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT provider_metrics::text FROM runs WHERE id=@run AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        return ProviderTelemetryContract.DeserializeMetrics((string?)await command.ExecuteScalarAsync());
    }

    private static async Task AssertToolFreeTextIsPersistedWithoutCorrection(string providerType)
    {
        string[] responses =
        [
            "Yes — doing it now.",
            "I'll inspect the relevant files next.",
            "I'll inspect it tomorrow after you approve.",
            "The requested quotation is: ‘Let me run a focused probe.’"
        ];
        foreach (var response in responses)
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    Assert.Equal(1, ++providerCalls);
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
                    Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
                    return Sse(HttpStatusCode.OK, TextStream(response));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = providerType
                };
                var factory = new FixedClientFactory(client);
                var discovery = ThinkingTestConfiguration.UnavailableMetadata();
                OpenAiCompatibleProviderAdapter adapter = providerType == ProviderTypes.Vllm
                    ? new VllmProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
                        new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
                    : new LlamaCppProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
                        new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
                var metrics = new StaticRunProviderAdapter(providerType,
                    new OpenAiChatStreamParser.ProviderTurn(response, null, [], HarnessFinishReason.Completed, null));

                var initialState = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerTurnExecutor: adapter.TurnExecutor,
                    providerPromptMetrics: metrics,
                    providerDisplayName: adapter.Descriptor.DisplayName);

                Assert.Equal(1, providerCalls);
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, state.AssistantCount);
                Assert.Equal(initialState.Messages.Append(response), state.Messages);
                Assert.Equal(fixture.RunId, state.PersistedAssistantRunId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }

    private static JsonElement ReplayGroup(JsonElement request, string callId) => Assert.Single(
        request.GetProperty("messages").EnumerateArray(), message =>
            message.GetProperty("role").GetString() == "assistant"
            && message.TryGetProperty("tool_calls", out var calls)
            && calls.EnumerateArray().Any(call => call.GetProperty("id").GetString() == callId));

    private static JsonElement ReplayCall(JsonElement request, string callId) => Assert.Single(
        ReplayGroup(request, callId).GetProperty("tool_calls").EnumerateArray(),
        call => call.GetProperty("id").GetString() == callId);

    private static string AssertInvalidToolReplay(JsonElement request, string callId, string receivedArguments,
        string toolName = ExecTool.Name)
    {
        var call = ReplayCall(request, callId);
        Assert.Equal(toolName, call.GetProperty("function").GetProperty("name").GetString());
        var arguments = call.GetProperty("function").GetProperty("arguments").GetString();
        Assert.Equal("{}", arguments);
        using var parsedArguments = JsonDocument.Parse(arguments!);
        Assert.Equal(JsonValueKind.Object, parsedArguments.RootElement.ValueKind);
        Assert.Empty(parsedArguments.RootElement.EnumerateObject());
        var messages = request.GetProperty("messages").EnumerateArray().ToArray();
        var result = Assert.Single(messages, message => message.GetProperty("role").GetString() == "tool"
            && message.GetProperty("tool_call_id").GetString() == callId);
        var group = ReplayGroup(request, callId);
        Assert.True(Array.FindIndex(messages, message => message.Equals(group))
            < Array.FindIndex(messages, message => message.Equals(result)));
        using var envelope = JsonDocument.Parse(result.GetProperty("content").GetString()!);
        Assert.Equal(new[] { "harnessReplay", "receivedResult" }, envelope.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        var provenance = envelope.RootElement.GetProperty("harnessReplay");
        Assert.True(provenance.GetProperty("argumentsReplacedForReplay").GetBoolean());
        Assert.Equal(receivedArguments, provenance.GetProperty("receivedArguments").GetString());
        Assert.Equal(2, provenance.EnumerateObject().Count());
        return Assert.IsType<string>(envelope.RootElement.GetProperty("receivedResult").GetString());
    }

    private static async Task<Guid> QueueToolReplayContinuationAsync(Fixture fixture)
    {
        var continuedId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs(id,owner_user_id,conversation_id,status) VALUES(@continued,@owner,@conversation,'queued');
            INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                VALUES(@message,@owner,@conversation,@continued,0,'user','Continue after failed tool correction.');
            """, connection);
        command.Parameters.AddWithValue("continued", continuedId); command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId); command.Parameters.AddWithValue("message", Guid.NewGuid());
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return continuedId;
    }

    private sealed record ToolReplayAudit(string CallId, Guid TurnId, string Arguments, string Status,
        string? Command, string Result, int Sequence);

    private static async Task<ToolReplayAudit[]> ReadToolReplayAuditAsync(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT provider_call_id,provider_turn_id,provider_arguments_json,status,command,provider_result_content,sequence
            FROM tool_executions WHERE run_id=@run ORDER BY sequence;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<ToolReplayAudit>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add(new(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetInt32(6)));
        return rows.ToArray();
    }

    private static async Task AssertEmptyTerminalResponseProviderLabel(
        string providerType,
        string providerLabel)
    {
        var fixture = await CreateFixture();
        try
        {
            using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException(
                "The injected provider adapter should own completion.")));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
            {
                ProviderType = providerType
            };
            var adapter = new StaticRunProviderAdapter(
                providerType,
                new OpenAiChatStreamParser.ProviderTurn(
                    null, null, [], HarnessFinishReason.Completed, new OpenAiChatStreamParser.ProviderUsage(3, 1, 4)));

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096),
                    providerTurnExecutor: adapter,
                    providerPromptMetrics: adapter,
                    providerDisplayName: providerLabel));

            Assert.Equal($"{providerLabel} returned an empty terminal assistant response.", exception.Message);
            Assert.Empty(await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
        }
    }

    private static int?[] ChatRequestSeeds(TensorFoldTestHttpClientFactory factory) =>
        factory.Requests
            .Where(request => request.Path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
            .Select(request => JsonSerializer.Deserialize<JsonElement>(request.Body!).TryGetProperty("seed", out var seed)
                ? seed.GetInt32() : (int?)null)
            .ToArray();

    private static async Task<(string Kind, int Sequence, string Content)[]> ReadRunOutput(
        string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT kind, run_sequence, content
            FROM (
                SELECT 'reasoning' AS kind, run_sequence, content FROM reasoning_messages WHERE run_id = @run_id
                UNION ALL
                SELECT 'message', run_sequence, content FROM messages WHERE run_id = @run_id AND role = 'assistant'
            ) output
            ORDER BY run_sequence;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var output = new List<(string Kind, int Sequence, string Content)>();
        while (await reader.ReadAsync())
            output.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        return output.ToArray();
    }

    private static async Task<Fixture> CreateFixture(bool isolated = false, string? schemaConnectionString = null)
    {
        var connectionString = schemaConnectionString ?? PostgreSqlFactAttribute.ConnectionString!;
        var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString,
            $"worker-{Guid.NewGuid():N}",
            "Worker User",
            "http://stub/prefix/",
            "test-model",
            "1"));
        var agentId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var sql = """
            INSERT INTO agents (id, owner_user_id, name, system_prompt)
            VALUES (@agent_id, @user_id, 'Worker', 'Exact system prompt');
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            VALUES (@conversation_id, @user_id, @agent_id, 'Conversation');
            INSERT INTO execution_scopes (id,owner_user_id,conversation_id,kind,root_run_id)
            SELECT @run_id,@user_id,@conversation_id,'isolated',@run_id WHERE @isolated;
            INSERT INTO runs (id, owner_user_id, conversation_id, status, execution_scope_id)
            VALUES (@run_id, @user_id, @conversation_id, 'queued',CASE WHEN @isolated THEN @run_id ELSE NULL END);
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, created_at) VALUES
              (@message_a, @user_id, @conversation_id, NULL, NULL, 'user', 'First user', '2026-01-01T00:00:01Z'),
              (@message_b, @user_id, @conversation_id, NULL, NULL, 'assistant', 'Earlier assistant', '2026-01-01T00:00:02Z'),
              (@message_c, @user_id, @conversation_id, @run_id, 0, 'user', 'Second user', '2026-01-01T00:00:03Z');
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("isolated", isolated);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("user_id", user.Id);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("message_a", Guid.NewGuid());
        command.Parameters.AddWithValue("message_b", Guid.NewGuid());
        command.Parameters.AddWithValue("message_c", Guid.NewGuid());
        command.Parameters.AddWithValue("run_id", runId);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return new Fixture(connectionString, user.Id, agentId, conversationId, runId);
    }

    // For a test that depends on what one instance holds once, such as its global rules or its embedding default,
    // which the shared schema cannot pin down while other classes run beside it. The schema goes with the test.
    private static async Task<Fixture> CreatePrivateInstanceFixture(PrivatePostgresSchema schema)
    {
        await schema.InitializeAsync();
        var fixture = await CreateFixture(schemaConnectionString: schema.ConnectionString);
        return fixture;
    }

    private static async Task<Fixture> CreateFixtureWithInstanceEmbeddings(PrivatePostgresSchema schema)
    {
        var fixture = await CreatePrivateInstanceFixture(schema);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var pending = new NpgsqlCommand("UPDATE provider_registry_imports SET embedding_imported=FALSE", connection, transaction))
            await pending.ExecuteNonQueryAsync();
        await ProviderRegistryStore.ImportConfiguredServicesAsync(connection, transaction, PostgresTestSupport.Configuration(
            fixture.ConnectionString, "unused", "unused", "http://stub/prefix/", "test-model", "1"), CancellationToken.None);
        await transaction.CommitAsync();
        return fixture;
    }

    private static async Task ConfigureCodexProvider(Fixture fixture)
    {
        var providerId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO providers (
                id, owner_user_id, name, type, base_url, model,
                request_timeout_seconds, enabled, display_order)
            VALUES (@provider, @owner, 'Codex test', 'codex', NULL,
                    'gpt-codex-test', 30, TRUE, 50);
            UPDATE conversations SET provider_id = @provider,
                selected_model = 'gpt-codex-test', reasoning_effort = NULL
            WHERE id = @conversation AND owner_user_id = @owner;
            UPDATE runs SET provider_id = @provider, provider_name = 'Codex test',
                provider_type = 'codex', provider_base_url = NULL,
                provider_model = 'gpt-codex-test', provider_request_timeout_seconds = 30,
                provider_configuration = '{}'::jsonb
            WHERE id = @run AND owner_user_id = @owner;
            """, connection);
        command.Parameters.AddWithValue("provider", providerId);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await command.ExecuteNonQueryAsync();
    }

    private static WorkspaceSettings Workspace(Fixture fixture)
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-tests", fixture.RunId.ToString("N"));
        Directory.CreateDirectory(root);
        return TestWorkspaces.Create(root);
    }

    private static OpenAiCompatibleContextService CreateProviderContextService(
        int contextMaximum = 8195,
        int promptTokenCount = 3) => new(
        new StubHttpClientFactory(new StubHandler(request => Task.FromResult(
            request.RequestUri!.AbsolutePath switch
            {
                "/prefix/props" => Json(HttpStatusCode.OK,
                    $$$"""
                    {"default_generation_settings":{"n_ctx":{{{contextMaximum}}}},"chat_template_caps":{
                      "supports_tools":true,"supports_tool_calls":true,"supports_system_role":true}}
                    """),
                "/prefix/v1/models" => Json(
                    HttpStatusCode.OK,
                    $$$"""{"data":[{"id":"test-model","n_ctx":{{{contextMaximum}}}}]}"""),
                "/prefix/apply-template" => Json(HttpStatusCode.OK, "{\"prompt\":\"rendered\"}"),
                "/prefix/tokenize" => Json(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new { tokens = Enumerable.Range(1, promptTokenCount) })),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            }))), ThinkingTestConfiguration.UnavailableMetadata());

    private static TensorFoldProviderAdapter CreateTensorFoldTransportAdapter(IHttpClientFactory factory, ProviderCallRecorder? recorder = null)
    {
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var context = new TensorFoldContextService(new OpenAiCompatibleContextService(factory, discovery), discovery);
        return new TensorFoldProviderAdapter(context, new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory), recorder);
    }

    private static async Task ExecuteClaimedRunAsync(
        string connectionString,
        LlamaCppSettings? _,
        WorkspaceSettings workspaceSettings,
        HttpClient? client,
        RunWorker.RunClaim claim,
        AssistantDeltaBroadcaster? deltaBroadcaster = null,
        OpenAiCompatibleContextService? providerContextService = null,
        CancellationToken cancellationToken = default,
        MemoryStore? memoryStore = null,
        MemoryWikiStore? memoryWikiStore = null,
        MemoryEditQueue? memoryEditQueue = null,
        ToolPairCompactionMaintenance? toolPairCompactionMaintenance = null,
        DateTime? maintenanceAsOf = null,
        ExecJobStore? execJobStore = null,
        Microsoft.Extensions.Logging.ILogger<RunWorker>? logger = null,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor = null,
        IProviderTurnExecutor? providerTurnExecutor = null,
        IProviderPromptMetricsCapability? providerPromptMetrics = null,
        ProviderCapabilities providerCapabilities = ProviderCapabilities.None,
        string? providerDisplayName = null,
        IExecRuntime? execRuntime = null,
        RuntimeContextStatusService? runtimeContextStatusService = null,
        IProviderRuntimeSystemMessageCapability? providerRuntimeSystemMessage = null,
        CronJobStore? cronJobStore = null,
        IProviderRegistryReader? providerRegistry = null,
        CronJobWakeSignal? cronJobWakeSignal = null,
        TimeProvider? timeProvider = null,
        ConversationWakeStore? conversationWakeStore = null,
        AssistantAttachmentService? assistantAttachments = null,
        ICloakToolService? cloakTools = null,
        ChannelVoiceOutboxWakeSignal? voiceOutboxWakeSignal = null,
        ToolCallPolicyChain? toolPolicy = null,
        ExecutionRootResolver? executionRoots = null,
        CodingRunHooks? coding = null,
        McpToolExecutor? mcpTools = null,
        NodeToolService? nodeTools = null,
        IProviderNativeContinuationCapability? providerNativeContinuation = null,
        SshService? ssh = null,
        RunProviderPauses? pauses = null,
        ActiveMemoryService? activeMemory = null,
        IOwnerRuntimes? ownerRuntimes = null,
        ConversationCompactionMaintenance? conversationCompactionMaintenance = null,
        PromptTokenBounds? promptBounds = null,
        ForegroundCommands? foregroundCommands = null,
        SkillStore? skillStore = null,
        ContextStatusService? contextStatusService = null)
    {
        if (claim.ProviderType is ProviderTypes.LlamaCpp or ProviderTypes.Vllm)
            claim = claim with { ProviderConfigurationJson = ThinkingTestConfiguration.WithBooleanControl(claim.ProviderConfigurationJson) };
        ProviderPluginDescriptor? descriptor = null;
        if (providerTurnExecutor is null)
        {
            if (client is null || providerContextService is null)
                throw new InvalidOperationException(
                    "The test provider transport and context service are required.");
            var factory = new FixedClientFactory(client);
            var discovery = ThinkingTestConfiguration.UnavailableMetadata();
            OpenAiCompatibleProviderAdapter adapter = claim.ProviderType == ProviderTypes.Vllm
                ? new VllmProviderAdapter(
                    providerContextService, new ProviderStatusProbe(factory),
                    new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
                : new LlamaCppProviderAdapter(
                    providerContextService, new ProviderStatusProbe(factory),
                    new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory));
            descriptor = adapter.Descriptor;
            providerTurnExecutor = adapter.TurnExecutor;
            providerPromptMetrics = adapter;
        }
        if (providerCapabilities == ProviderCapabilities.None)
            providerCapabilities = descriptor?.Capabilities
                ?? ProviderCapabilities.DeferredToolExecution;
        providerDisplayName ??= descriptor?.DisplayName ?? "Provider";
        runtimeSettingsAccessor ??= new StaticRuntimeSettingsAccessor(4096);
        IProviderNativeContinuationCapability? nativeContinuation =
            (providerCapabilities & ProviderCapabilities.NativeContinuation) != 0
                ? providerNativeContinuation ?? new StaticNativeContinuationCapability()
                : null;

        await RunWorker.ExecuteClaimedRunAsync(
            connectionString, workspaceSettings, claim, providerTurnExecutor,
            providerPromptMetrics, providerCapabilities, deltaBroadcaster,
            cancellationToken, memoryStore, memoryWikiStore, memoryEditQueue,
            toolPairCompactionMaintenance, maintenanceAsOf, execJobStore, logger,
            runtimeSettingsAccessor, providerDisplayName, nativeContinuation,
            execRuntime ?? new InProcessExecRuntime(root => root.Kind == ExecRootDescriptor.AgentKind ? workspaceSettings.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId) : throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.NoRuntime, "This test has no worktree runtime.")), conversationCompactionMaintenance, runtimeContextStatusService, providerRuntimeSystemMessage,
            cronJobStore, providerRegistry, cronJobWakeSignal, timeProvider,
            conversationWakeStore: conversationWakeStore,
            assistantAttachments: assistantAttachments, cloakTools: cloakTools,
            voiceOutboxWakeSignal: voiceOutboxWakeSignal, toolPolicy: toolPolicy, executionRoots: executionRoots,
            coding: coding, mcpTools: mcpTools, nodeTools: nodeTools, ssh: ssh, pauses: pauses, activeMemory: activeMemory,
            ownerRuntimes: ownerRuntimes, promptBounds: promptBounds, foregroundCommands: foregroundCommands, skillStore: skillStore,
            contextStatusService: contextStatusService);
    }

    private sealed class RecordingExecRuntime(WorkspaceSettings workspaces) : IExecRuntime
    {
        internal Func<CancellationToken, Task<ExecTool.ExecResult>>? ExecutionOverride { get; init; }
        internal Func<Guid, CancellationToken, Task>? CloseScopeOverride { get; init; }
        internal ExecutionPressure? Pressure { get; set; }
        public Task<ExecutionPressure?> GetExecutionPressureAsync(CancellationToken cancellationToken) => Task.FromResult(Pressure);
        internal List<Guid> CommandScopes { get; } = [];
        private readonly HashSet<Guid> _closedScopes = [];
        public int CallCount { get; private set; }
        public Guid AgentId { get; private set; }
        public Guid InteractiveSessionId { get; } = Guid.NewGuid();
        public List<(Guid AgentId, Guid RunId, ExecInteractiveTool.Arguments Arguments, int? ActiveSessionLimit)> InteractiveCalls { get; } = [];
        public List<(Guid AgentId, Guid ConversationId, PlaywrightPageTool.Arguments Arguments)> PlaywrightCalls { get; } = [];

        public Task<ExecTool.ExecResult> ExecuteAsync(
            ExecRootDescriptor root,
            Guid runId,
            string command,
            TimeSpan timeout,
            Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes)
        {
            if (_closedScopes.Contains(runId))
                throw new InvalidOperationException(ForegroundExecutionScope.ClosedCommandError);
            CallCount++;
            CommandScopes.Add(runId);
            AgentId = root.AgentId;
            if (ExecutionOverride is not null) return ExecutionOverride(cancellationToken);
            return ExecTool.ExecuteAsync(
                command,
                workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId),
                timeout,
                cancellationToken,
                executionId,
                maximumOutputBytes: maximumOutputBytes);
        }

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken)
        {
            InteractiveCalls.Add((root.AgentId, runId, arguments, activeSessionLimit));
            return Task.FromResult(arguments.Action == "start"
                ? new InteractiveResult(
                    InteractiveSessionId, "running", null, "prompt> ", 0, 8, 8, false,
                    24, 80, DateTime.UtcNow, null, null)
                : new InteractiveResult(
                    InteractiveSessionId, "succeeded", 0, "done\r\n", 8, 14, 14, false,
                    24, 80, DateTime.UtcNow, DateTime.UtcNow, null));
        }

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken)
        {
            PlaywrightCalls.Add((agentId, conversationId, arguments));
            return Task.FromResult(new PlaywrightPageResult(
                "succeeded", arguments.Action, PlaywrightPageTool.SessionLabel(arguments),
                JsonSerializer.SerializeToElement("browser-ok"), null));
        }

        public Task<InteractiveResult> ReadInteractiveAsync(
            Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

        public Task CloseInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            _closedScopes.Add(runId);
            return CloseScopeOverride?.Invoke(runId, cancellationToken) ?? Task.CompletedTask;
        }

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class ConcurrentRecordingExecRuntime : IExecRuntime
    {
        internal Guid[] SessionIds { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        internal List<(ExecInteractiveTool.Arguments Arguments, int? ActiveSessionLimit)> Calls { get; } = [];

        public Task<ExecTool.ExecResult> ExecuteAsync(
            ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken)
        {
            Calls.Add((arguments, activeSessionLimit));
            var startIndex = Calls.Count(call => call.Arguments.Action == "start") - 1;
            var sessionId = arguments.Action == "start"
                ? SessionIds[startIndex]
                : arguments.SessionId!.Value;
            return Task.FromResult(new InteractiveResult(
                sessionId, "running", null,
                arguments.Action == "start" ? $"terminal-{startIndex + 1}> " : "accepted\r\n",
                0, 0, 0, false, 24, 80, DateTime.UtcNow, null, null));
        }

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ReadInteractiveAsync(
            Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);

        public Task CloseInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StaticNativeContinuationCapability(Action? observed = null) :
        IProviderNativeContinuationCapability
    {
        public Task<string> GetContinuationScopeAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken)
        {
            observed?.Invoke();
            return Task.FromResult("test-scope");
        }
    }

    private static MemoryStore CreateMemoryStore(Fixture fixture, bool failEmbeddings = false, bool hangEmbeddings = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = fixture.ConnectionString
            }).Build();
        var factory = new StubHttpClientFactory(hangEmbeddings ? new HangingHandler() : new StubHandler(_ => Task.FromResult(
            failEmbeddings
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"index\":0,\"embedding\":[1,0,0]}]}",
                        Encoding.UTF8, "application/json")
                })));
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var context = new OpenAiCompatibleContextService(factory, discovery);
        var status = new ProviderStatusProbe(factory);
        var transport = new OpenAiChatTransport(factory, discovery);
        var embeddings = new OpenAiEmbeddingTransport(factory);
        return new MemoryStore(
            configuration,
            new ProviderRegistryStore(configuration),
            new ProviderAdapterCatalog([
                new LlamaCppProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory)),
                new VllmProviderAdapter(context, status, transport, embeddings, new LlamaCppRerankTransport(factory))]));
    }

    private static string ToolCallsStream(IEnumerable<object> calls) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { role = "assistant", tool_calls = calls },
                    finish_reason = (string?)null
                }
            }
        }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
          + "data: [DONE]\n\n";

    private static object ExecCall(
        int index, string id, string command, bool background = false, bool parallel = false,
        int? timeoutSeconds = null, bool? steerOnComplete = null) => new
        {
            index,
            id,
            type = "function",
            function = new
            {
                name = ExecTool.Name,
                arguments = steerOnComplete is not null
                ? JsonSerializer.Serialize(new
                {
                    command,
                    background,
                    parallel,
                    timeout_seconds = timeoutSeconds,
                    steer_on_complete = steerOnComplete.Value
                })
                : timeoutSeconds is null
                ? JsonSerializer.Serialize(new { command, background, parallel })
                : JsonSerializer.Serialize(new
                {
                    command,
                    background,
                    parallel,
                    timeout_seconds = timeoutSeconds.Value
                })
            }
        };

    private static async Task WaitForFileAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(path)) await Task.Delay(20, timeout.Token);
    }

    private static string?[] ToolResultIds(JsonDocument request) => request.RootElement
        .GetProperty("messages")
        .EnumerateArray()
        .Where(message => message.GetProperty("role").GetString() == "tool")
        .Select(message => message.GetProperty("tool_call_id").GetString())
        .ToArray();

    private static async Task<State> ReadState(string connectionString, Guid runId, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT status, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens,
                   cache_write_prompt_tokens
            FROM runs WHERE id = @run_id;
            SELECT role, content, run_id FROM messages WHERE conversation_id = @conversation_id ORDER BY created_at, id;
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var status = reader.GetString(0);
        long? promptTokens = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        long? completionTokens = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        long? totalTokens = reader.IsDBNull(3) ? null : reader.GetInt64(3);
        long? cachedPromptTokens = reader.IsDBNull(4) ? null : reader.GetInt64(4);
        long? cacheWritePromptTokens = reader.IsDBNull(5) ? null : reader.GetInt64(5);
        await reader.NextResultAsync();
        var messages = new List<string>();
        var assistants = 0;
        Guid? persistedAssistantRunId = null;
        while (await reader.ReadAsync())
        {
            if (reader.GetString(0) == "assistant")
            {
                assistants++;
                if (!reader.IsDBNull(2)) persistedAssistantRunId = reader.GetGuid(2);
            }
            messages.Add(reader.GetString(1));
        }
        return new State(status, messages.ToArray(), assistants, persistedAssistantRunId,
            promptTokens, completionTokens, totalTokens, cachedPromptTokens,
            cacheWritePromptTokens);
    }

    // Adds 20,000-byte messages until the transcript exceeds the given text bound.
    private static async Task AddOversizeContext(string connectionString, Guid conversationId, int boundBytes)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var ownerCommand = new NpgsqlCommand(
            "SELECT owner_user_id FROM conversations WHERE id = @id", connection);
        ownerCommand.Parameters.AddWithValue("id", conversationId);
        var ownerUserId = (Guid)(await ownerCommand.ExecuteScalarAsync())!;
        await using var importer = await connection.BeginBinaryImportAsync(
            "COPY messages (id, owner_user_id, conversation_id, role, content, created_at) FROM STDIN (FORMAT BINARY)");
        for (var index = 0; index <= boundBytes / 20_000; index++)
        {
            await importer.StartRowAsync();
            await importer.WriteAsync(Guid.NewGuid());
            await importer.WriteAsync(ownerUserId);
            await importer.WriteAsync(conversationId);
            await importer.WriteAsync("user");
            await importer.WriteAsync(new string('x', 20_000));
            await importer.WriteAsync(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index));
        }
        await importer.CompleteAsync();
    }

    private static async Task<string?> ReadRunError(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT error FROM runs WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", runId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private static async Task<ToolState[]> ReadToolExecutions(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT agent_id, provider_call_id, command, status, error, exit_code,
                   sequence, run_sequence, stdout, stderr, provider_result_content
            FROM tool_executions WHERE run_id = @run_id ORDER BY sequence
            """, connection);
        command.Parameters.AddWithValue("run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ToolState>();
        while (await reader.ReadAsync())
        {
            rows.Add(new ToolState(
                reader.GetGuid(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.GetInt32(6),
                reader.GetInt32(7), reader.GetString(8), reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return rows.ToArray();
    }

    private static async Task<Guid?> ReadPendingQuestionId(
        string connectionString, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@conversation",
            connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (Guid?)await command.ExecuteScalarAsync();
    }

    private static async Task<string?> ReadRunNotificationKind(
        string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT kind FROM user_notification_events WHERE run_id=@run_id",
            connection);
        command.Parameters.AddWithValue("run_id", runId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private sealed class StaticTextToSpeechRegistry(
        Guid ownerUserId,
        ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(
            Guid owner, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultChatAsync(
            Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(
            Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);

        public Task<ProviderConfig?> GetDefaultTextToSpeechAsync(
            Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult(owner == ownerUserId ? provider : null);
    }

    private sealed class StubTextToSpeechProvider(
        byte[] audio,
        string mediaType) : IProviderPlugin, IProviderTextToSpeechCapability
    {
        internal List<ProviderTextToSpeechRequest> Requests { get; } = [];

        public ProviderPluginDescriptor Descriptor { get; } = new(
            "test-text-to-speech",
            "Test text-to-speech",
            ProviderCapabilities.TextToSpeech,
            []);

        public async Task<ProviderSpeechAudio> SynthesizeAsync(
            ProviderConfig provider,
            ProviderTextToSpeechRequest request,
            Stream destination,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await destination.WriteAsync(audio, cancellationToken);
            return new(mediaType);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    // A server that accepts the request and never answers; only cancellation ends the wait.
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    private sealed class StaticRunProviderAdapter(
        string providerType,
        OpenAiChatStreamParser.ProviderTurn turn) :
        IProviderTurnExecutor,
        IProviderPromptMetricsCapability
    {
        public string ProviderType { get; } = providerType;

        public Task<HarnessTurnResult> ExecuteTurnAsync(
            ProviderConfig provider,
            HarnessTurnRequest request,
            CancellationToken cancellationToken) => Task.FromResult(new HarnessTurnResult(
                null,
                null,
                turn.Content,
                turn.ReasoningContent,
                turn.ToolCalls.Select(call =>
                    new HarnessToolCall(call.Id, call.Name, call.ArgumentsJson)).ToArray(),
                turn.Usage is null
                    ? new HarnessTurnUsage(null, null, null)
                    : new HarnessTurnUsage(
                        turn.Usage.PromptTokens,
                        turn.Usage.CompletionTokens,
                        turn.Usage.CachedPromptTokens),
                turn.FinishReason));

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(
                new ProviderMetadata(
                    new ProviderContextCapability(ProviderContextState.Available, 8195),
                    new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(3);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken) => Task.FromResult(3);
        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RuntimeStatusPromptMetrics : IProviderPromptMetricsCapability
    {
        public int CountCalls { get; private set; }
        public int ImageCountCalls { get; private set; }
        public int VideoCountCalls { get; private set; }
        public int AudioCountCalls { get; private set; }
        internal List<string?> MeasuredEfforts { get; } = [];

        public Task<int> CountPromptTokensAsync(ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken)
        {
            Assert.Same(HarnessToolCatalog.All, tools);
            Assert.True(options.ReasoningEffort is null or "high");
            MeasuredEfforts.Add(options.ReasoningEffort);
            return CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        }

        public Task<ProviderMetadata> GetMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => GetOrchestrationMetadataAsync(
                provider, cancellationToken);

        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken) => Task.FromResult(new ProviderMetadata(
                new ProviderContextCapability(ProviderContextState.Available, 1_000),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)));

        public Task<int> CountPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice,
            CancellationToken cancellationToken)
        {
            CountCalls++;
            if (messages.Any(message => message.Image is not null)) ImageCountCalls++;
            if (messages.Any(message => message.Video is not null)) VideoCountCalls++;
            if (messages.Any(message => message.Audio is not null)) AudioCountCalls++;
            return Task.FromResult(messages.Any(message =>
                message.Kind == HarnessMessageKind.RuntimeInstruction) ? 120 : 100);
        }

        public Task<int> CountPlainPromptTokensAsync(
            ProviderConfig provider,
            IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RuntimeStatusCapability(bool supported = true) : IProviderRuntimeSystemMessageCapability
    {
        public int CallCount { get; private set; }

        public Task<bool> ProbeRuntimeSystemMessageAsync(
            ProviderConfig provider,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(supported);
        }

        public Task<bool> ProbeRuntimeSystemMessageAsync(ProviderConfig provider, IReadOnlyList<HarnessToolDefinition> tools,
            CancellationToken cancellationToken) => ProbeRuntimeSystemMessageAsync(provider, cancellationToken);
    }

    private sealed class DelegateTurnExecutor(
        Func<ProviderConfig, HarnessTurnRequest, CancellationToken, Task<HarnessTurnResult>> execute,
        string providerType = ProviderTypes.Codex,
        bool supportsImageToolResults = false,
        bool supportsVideoToolResults = false,
        bool supportsSamplingSeed = false,
        bool supportsAudioToolResults = false,
        IReadOnlyList<string>? reasoningEfforts = null,
        Action? modelSupportRead = null,
        ProviderMediaLimits? mediaLimits = null)
        : IProviderTurnExecutor
    {
        public string ProviderType => providerType;
        public bool SupportsImageToolResults => supportsImageToolResults;
        public bool SupportsVideoToolResults => supportsVideoToolResults;
        public bool SupportsAudioToolResults => supportsAudioToolResults;
        public bool SupportsSamplingSeed => supportsSamplingSeed;

        public Task<HarnessProviderModelSupport> GetModelSupportAsync(ProviderConfig provider, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            modelSupportRead?.Invoke();
            return Task.FromResult(new HarnessProviderModelSupport(
                SupportsImageToolResults, SupportsVideoToolResults, Audio: SupportsAudioToolResults,
                MediaLimits: mediaLimits, ReasoningEfforts: reasoningEfforts));
        }

        public Task<HarnessTurnResult> ExecuteTurnAsync(
            ProviderConfig provider,
            HarnessTurnRequest request,
            CancellationToken cancellationToken) => execute(provider, request, cancellationToken);
    }

    public sealed class CodexRunAdmissionCases
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MissingCodexThreadRebuildsOnlyBeforeTurnActivity(bool streamed)
        {
            var fixture = await CreateFixture();
            const ProviderCapabilities capabilities = ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution;
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var first = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, first,
                    providerTurnExecutor: new DelegateTurnExecutor((_, _, _) => Task.FromResult(
                        new HarnessTurnResult("old-thread", "first-turn", "Saved answer.", null, [],
                            new(null, null, null), HarnessFinishReason.Completed))),
                    providerCapabilities: capabilities);
                var secondId = await QueueToolReplayContinuationAsync(fixture);
                var second = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                Assert.Equal(secondId, second.Id);
                var attempts = 0;
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    if (++attempts == 1)
                    {
                        Assert.Equal("old-thread", request.ContinuationId);
                        Assert.Single(request.Messages);
                        if (streamed) await request.ContentDeltaCallback!("Already streamed.");
                        throw new CodexContinuationMissingException();
                    }
                    Assert.Null(request.ContinuationId);
                    Assert.Contains(request.Messages, item => item.Content == "Saved answer.");
                    Assert.Equal("Continue after failed tool correction.", Said(request.Messages[^1].Content));
                    return new HarnessTurnResult("new-thread", "second-turn", "Recovered answer.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                });
                Task ExecuteSecondAsync() => ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, second,
                    providerTurnExecutor: executor, providerCapabilities: capabilities);
                if (streamed)
                    await Assert.ThrowsAsync<CodexContinuationMissingException>(ExecuteSecondAsync);
                else
                {
                    await ExecuteSecondAsync();
                    Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, second.Id, fixture.ConversationId)).Status);
                }
                Assert.Equal(streamed ? 1 : 2, attempts);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AStaleSavedCodexEffortStopsBeforeNativeDispatch()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                var observed = new List<string>();
                var executor = new DelegateTurnExecutor(
                    (_, _, _) => throw new InvalidOperationException("Native dispatch must not run."),
                    reasoningEfforts: ["low"], modelSupportRead: () => observed.Add("model"));
                var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), null, claim with { ProviderReasoningEffort = "high" },
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    providerNativeContinuation: new StaticNativeContinuationCapability(() => observed.Add("account"))));
                Assert.Contains("Provider default", error.Message, StringComparison.Ordinal);
                Assert.Equal(["account", "model"], observed);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class UnknownLengthStreamContent(Stream stream) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            stream.CopyToAsync(target);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => stream;
    }

    private sealed class BlockingReads
    {
        private int _entered;
        private int _aborted;
        internal int Entered => Volatile.Read(ref _entered);
        internal int Aborted => Volatile.Read(ref _aborted);
        internal void Enter() => Interlocked.Increment(ref _entered);
        internal void Abort() => Interlocked.Increment(ref _aborted);
    }

    // Never yields a byte; a read ends only when its token is cancelled, which reads (if given) counts.
    private sealed class BlockingStream(BlockingReads? reads = null) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reads?.Enter();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                reads?.Abort();
                throw;
            }
            return 0;
        }
    }

    private sealed class PrefixThenBlockingStream(byte[] prefix) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                prefix.CopyTo(buffer);
                return prefix.Length;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class DelayedSegmentedStream(byte[][] segments, TimeSpan delay) : Stream
    {
        private int _index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => segments.Sum(segment => segment.Length);
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index == segments.Length) return 0;
            await Task.Delay(delay, cancellationToken);
            var segment = segments[_index++];
            segment.CopyTo(buffer);
            Position += segment.Length;
            return segment.Length;
        }
    }

    private sealed class GatedSegmentedStream(byte[] first, byte[] second, Task releaseSecond) : Stream
    {
        private int _index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => first.Length + second.Length;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index == 2) return 0;
            var segment = _index++ == 0 ? first : second;
            if (_index == 2) await releaseSecond.WaitAsync(cancellationToken);
            segment.CopyTo(buffer);
            Position += segment.Length;
            return segment.Length;
        }
    }

    private static string TextStream(string content, long? promptTokens = null, long? completionTokens = null, long? cachedPromptTokens = null, string? reasoningContent = null, long? cacheWritePromptTokens = null) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { role = "assistant", reasoning_content = reasoningContent, content }, finish_reason = (string?)null } }
        }) + "\n\n"
        + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + UsageChunk(promptTokens, completionTokens, cachedPromptTokens, cacheWritePromptTokens)
        + "data: [DONE]\n\n";

    private static string ToolStream(string id, string name, string arguments, long? promptTokens = null, long? completionTokens = null, long? cachedPromptTokens = null, string? assistantContent = null, string? reasoningContent = null, long? cacheWritePromptTokens = null) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { role = "assistant", reasoning_content = reasoningContent, content = assistantContent, tool_calls = new[] { new { index = 0, id, type = "function", function = new { name, arguments } } } }, finish_reason = (string?)null } }
        }) + "\n\n"
        + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + UsageChunk(promptTokens, completionTokens, cachedPromptTokens, cacheWritePromptTokens)
        + "data: [DONE]\n\n";

    private static string UsageChunk(long? promptTokens, long? completionTokens, long? cachedPromptTokens = null, long? cacheWritePromptTokens = null) =>
        promptTokens is null || completionTokens is null ? "" :
        "data: " + JsonSerializer.Serialize(new
        {
            choices = Array.Empty<object>(),
            usage = new
            {
                prompt_tokens = promptTokens,
                completion_tokens = completionTokens,
                total_tokens = promptTokens + completionTokens,
                prompt_tokens_details = cachedPromptTokens is null
                    ? null
                    : cacheWritePromptTokens is null
                        ? (object)new { cached_tokens = cachedPromptTokens }
                        : new
                        {
                            cached_tokens = cachedPromptTokens,
                            cache_write_tokens = cacheWritePromptTokens
                        }
            }
        }) + "\n\n";

    private static HttpResponseMessage Sse(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage Sse(HttpStatusCode statusCode, Stream body) => new(statusCode)
    {
        Content = new StreamContent(body)
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed record Fixture(string ConnectionString, Guid UserId, Guid AgentId, Guid ConversationId, Guid RunId);

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
    private sealed record State(string Status, string[] Messages, int AssistantCount,
        Guid? PersistedAssistantRunId, long? PromptTokens, long? CompletionTokens,
        long? TotalTokens, long? CachedPromptTokens, long? CacheWritePromptTokens);
    private sealed record ToolState(
        Guid AgentId,
        string ProviderCallId,
        string? Command,
        string Status,
        string? Error,
        int? ExitCode,
        int Sequence,
        int RunSequence,
        string Stdout,
        string Stderr,
        string? ProviderResultContent);

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCases1
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TerminalAnswerCommitWakesVoiceWithDurableOutput(bool inline)
        {
            var fixture = await CreateFixture();
            using var textWake = new ChannelTransportWakeSignal();
            using var voiceWake = new ChannelVoiceOutboxWakeSignal(textWake);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Exception? primary = null;
            try
            {
                if (inline) await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, _, token) =>
                {
                    Assert.False(await voiceWake.WaitAsync(TimeSpan.Zero, token));
                    return new HarnessTurnResult(inline ? "voice-thread" : null,
                        inline ? "voice-turn" : null, "Durable voice answer", null, [],
                        new HarnessTurnUsage(100, 3, null), HarnessFinishReason.Completed);
                });
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    cancellationToken: deadline.Token, providerTurnExecutor: executor,
                    providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(10),
                    providerCapabilities: inline
                        ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution,
                    voiceOutboxWakeSignal: voiceWake);
                Assert.True(await voiceWake.WaitAsync(TimeSpan.Zero, deadline.Token));
                Assert.True(await textWake.WaitAsync(TimeSpan.Zero, deadline.Token));
                // A fresh connection must already see both halves of the same commit.
                var durable = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", durable.Status);
                Assert.Contains("Durable voice answer", durable.Messages);
                Assert.False(await voiceWake.WaitAsync(TimeSpan.Zero, deadline.Token));
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                try { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Terminal wake test and fixture cleanup failed.", primary, cleanup); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailureAndStartupRecoveryWakeVoiceOnlyAfterTerminalCommit(bool recovery)
        {
            var fixture = await CreateFixture();
            using var textWake = new ChannelTransportWakeSignal();
            using var voiceWake = new ChannelVoiceOutboxWakeSignal(textWake);
            Exception? primary = null;
            try
            {
                await RunWorker.ClaimAsync(fixture.ConnectionString);
                if (recovery)
                    await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString, voiceOutboxWakeSignal: voiceWake);
                else
                    await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId, "failed",
                        voiceOutboxWakeSignal: voiceWake);
                Assert.True(await voiceWake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                Assert.True(await textWake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                Assert.Equal("failed", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.False(await voiceWake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                try { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Failure wake test and fixture cleanup failed.", primary, cleanup); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TextWrittenBeforeATurnsToolsWakesTheTextOutboxBeforeTheTurnGoesOn(bool native)
        {
            var fixture = await CreateFixture();
            if (native) await ConfigureCodexProvider(fixture);
            using var textWake = new ChannelTransportWakeSignal();
            using var voiceWake = new ChannelVoiceOutboxWakeSignal(textWake);
            try
            {
                var steps = 0;
                var read = new HarnessToolCall("read", "file_read", """{"path":"missing.txt"}""");
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    if (native)
                    {
                        // A native CLI hands its text over by itself, or with the call that follows it.
                        await request.OutputCompletedCallback!([new(false, "I will look.")], token);
                        Assert.True(await textWake.WaitAsync(TimeSpan.Zero, token));
                        await request.OrderedToolCallback!(new(read, [new(false, "Here first.")]), token);
                    }
                    else if (++steps == 1)
                        return new HarnessTurnResult(null, null, "I will look.", null, [read],
                            new HarnessTurnUsage(100, 3, null), HarnessFinishReason.ToolCalls);
                    Assert.True(await textWake.WaitAsync(TimeSpan.Zero, token));
                    return new HarnessTurnResult(native ? "wake-thread" : null, native ? "wake-turn" : null, "done", null, [], new HarnessTurnUsage(100, 3, null), HarnessFinishReason.Completed);
                });
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    cancellationToken: TestContext.Current.CancellationToken, providerTurnExecutor: executor,
                    providerPromptMetrics: new RuntimeStatusPromptMetrics(), runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(10),
                    providerCapabilities: native
                        ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution,
                    voiceOutboxWakeSignal: voiceWake);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task TheEnvironmentStartsAheadAfterATurnThatUsedItAndAsACallThatNeedsItBegins()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = Assert.IsType<RunWorker.RunClaim>(await RunWorker.ClaimAsync(fixture.ConnectionString));
                Assert.False(await RunWorker.LastTurnUsedRuntimeAsync(fixture.ConnectionString, claim, CancellationToken.None));
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    foreach (var (tool, age) in new[] { (ExecTool.Name, 2), ("file_read", 1) })
                    {
                        await using var earlier = new NpgsqlCommand("""
                            WITH r AS (INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, completed_at)
                                VALUES (gen_random_uuid(), @owner, @conversation, 'succeeded', clock_timestamp() - make_interval(hours => @age), clock_timestamp()) RETURNING id)
                            INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence, provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, command, status, exit_code, requested_at, started_at, completed_at)
                            SELECT gen_random_uuid(), @owner, @agent, @conversation, r.id, 1, 1, 'call', gen_random_uuid(), @tool, '{}', 'x', 'succeeded', 0, now(), now(), now() FROM r;
                            """, connection);
                        earlier.Parameters.AddWithValue("owner", fixture.UserId);
                        earlier.Parameters.AddWithValue("conversation", fixture.ConversationId);
                        earlier.Parameters.AddWithValue("agent", claim.AgentId);
                        earlier.Parameters.AddWithValue("age", age);
                        earlier.Parameters.AddWithValue("tool", tool);
                        await earlier.ExecuteNonQueryAsync();
                        // Only the last turn counts: the file read a turn later needs no environment.
                        Assert.Equal(tool == ExecTool.Name, await RunWorker.LastTurnUsedRuntimeAsync(fixture.ConnectionString, claim, CancellationToken.None));
                    }
                }

                var owners = new TestOwnerRuntimes();
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    await request.ToolCallStartedCallback!(new("read", "file_read"));
                    Assert.Equal(0, owners.StartsAhead);
                    await request.ToolCallStartedCallback!(new("command", ExecTool.Name));
                    Assert.Equal(1, owners.StartsAhead);
                    // Its connection goes out from the environment.
                    await request.ToolCallStartedCallback!(new("remote", SshTool.Name));
                    Assert.Equal(2, owners.StartsAhead);
                    return new HarnessTurnResult(null, null, "done", null, [], new HarnessTurnUsage(100, 3, null), HarnessFinishReason.Completed);
                });
                await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor,
                    new RuntimeStatusPromptMetrics(), ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(10), ownerRuntimes: owners);
                Assert.Equal(2, owners.StartsAhead);
                Assert.Equal(0, owners.AcquireAttempts);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task RolledBackTerminalCommitDoesNotWakeVoice()
        {
            var fixture = await CreateFixture();
            using var voiceWake = new ChannelVoiceOutboxWakeSignal();
            var triggerName = $"voice_commit_{Guid.NewGuid():N}";
            NpgsqlConnection? setup = null;
            Exception? primary = null;
            try
            {
                setup = new NpgsqlConnection(fixture.ConnectionString);
                await setup.OpenAsync();
                await RunWorker.ClaimAsync(fixture.ConnectionString);
                await using (var install = new NpgsqlCommand($"""
                    CREATE FUNCTION pg_temp.{triggerName}() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN RAISE EXCEPTION 'injected terminal commit failure'; END $$;
                    CREATE CONSTRAINT TRIGGER {triggerName} AFTER UPDATE ON runs
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW.id = '{fixture.RunId:D}'::uuid AND NEW.status = 'failed')
                    EXECUTE FUNCTION pg_temp.{triggerName}();
                    """, setup))
                    await install.ExecuteNonQueryAsync();
                var failure = await Assert.ThrowsAsync<PostgresException>(() => RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, fixture.UserId, fixture.RunId, "failed", voiceOutboxWakeSignal: voiceWake));
                Assert.Equal("injected terminal commit failure", failure.MessageText);
                Assert.False(await voiceWake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
                Assert.Equal("running", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                try
                {
                    if (setup?.State == System.Data.ConnectionState.Open)
                    {
                        await using var remove = new NpgsqlCommand($"DROP TRIGGER IF EXISTS {triggerName} ON runs", setup);
                        await remove.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception failure) { failures.Add(failure); }
                var setupRetired = setup is null;
                if (setup is not null)
                {
                    try { await setup.DisposeAsync(); setupRetired = true; }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (setupRetired)
                {
                    try { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                    catch (Exception failure) { failures.Add(failure); }
                }
                if (failures.Count > 0)
                    throw new AggregateException("Terminal rollback test or fixture retirement failed; unretired connection rows remain held.",
                        primary is null ? failures : [primary, .. failures]);
            }
        }

        [PostgreSqlFact]
        public async Task InitializationCreatesQueueClaimOrderIndex()
        {
            var fixture = await CreateFixture();
            try
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT pg_get_indexdef(indexrelid), pg_get_expr(indpred, indrelid)
                    FROM pg_index
                    WHERE indexrelid = 'runs_queued_claim_order_idx'::regclass;
                    """, connection);
                await using var reader = await command.ExecuteReaderAsync();

                Assert.True(await reader.ReadAsync());
                Assert.Contains("(created_at, id)", reader.GetString(0), StringComparison.Ordinal);
                Assert.Equal("(status = 'queued'::text)", reader.GetString(1));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineTextRunsPersistNativeIdsUsageAndResumeConversationThread()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var requests = new List<HarnessTurnRequest>();
                var turns = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    requests.Add(request);
                    turns++;
                    return Task.FromResult(new HarnessTurnResult(
                        request.ContinuationId ?? "thread-native-1",
                        $"turn-native-{turns}",
                        $"Codex answer {turns}",
                        turns == 1 ? "Codex reasoning" : null,
                        [],
                        turns == 1
                            ? new HarnessTurnUsage(5, 2, 1, 2)
                            : new HarnessTurnUsage(7, 3, null),
                        HarnessFinishReason.Completed));
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));

                var firstClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture), client, firstClaim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

                var secondRunId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs (id, owner_user_id, conversation_id, status)
                        VALUES (@run_id, @owner, @conversation, 'queued');
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                        VALUES (gen_random_uuid(), @owner, @conversation, @run_id, 0, 'user', 'Follow up');
                        """, connection);
                    command.Parameters.AddWithValue("run_id", secondRunId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }

                var secondClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture), client, secondClaim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

                Assert.Equal(2, requests.Count);
                Assert.Null(requests[0].ContinuationId);
                Assert.Equal("thread-native-1", requests[1].ContinuationId);
                Assert.All(requests, request => Assert.Equal("test-scope", request.ContinuationScope));
                Assert.Equal(HarnessMessageKind.Instruction, requests[0].Messages[0].Kind);
                Assert.Contains(
                    HarnessTranscript.CompactionAwarenessInstruction,
                    requests[0].Messages[0].Content,
                    StringComparison.Ordinal);
                Assert.Equal(HarnessMessageKind.User, requests[0].Messages[^1].Kind);
                Assert.Single(requests[1].Messages);
                Assert.Equal("Follow up", Said(requests[1].Messages[^1].Content));

                await using var verify = new NpgsqlConnection(fixture.ConnectionString);
                await verify.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id = @conversation AND kind='ordinary';
                    SELECT status, provider_continuation_id, provider_native_turn_id,
                           prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens,
                           cache_write_prompt_tokens
                    FROM runs WHERE id IN (@first_run, @second_run) ORDER BY id = @second_run;
                    SELECT content FROM reasoning_messages WHERE run_id = @first_run;
                    """, verify);
                query.Parameters.AddWithValue("conversation", fixture.ConversationId);
                query.Parameters.AddWithValue("first_run", fixture.RunId);
                query.Parameters.AddWithValue("second_run", secondRunId);
                await using var reader = await query.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("thread-native-1", reader.GetString(0));
                Assert.True(await reader.NextResultAsync());
                var observedTurns = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync())
                {
                    Assert.Equal("succeeded", reader.GetString(0));
                    Assert.Equal("thread-native-1", reader.GetString(1));
                    var nativeTurn = reader.GetString(2);
                    observedTurns.Add(nativeTurn);
                    if (nativeTurn == "turn-native-1")
                    {
                        Assert.Equal(5, reader.GetInt64(3));
                        Assert.Equal(2, reader.GetInt64(4));
                        Assert.Equal(7, reader.GetInt64(5));
                        Assert.Equal(1, reader.GetInt64(6));
                        Assert.Equal(2, reader.GetInt64(7));
                    }
                    else
                    {
                        Assert.Equal(7, reader.GetInt64(3));
                        Assert.Equal(3, reader.GetInt64(4));
                        Assert.Equal(10, reader.GetInt64(5));
                        Assert.True(reader.IsDBNull(6));
                        Assert.True(reader.IsDBNull(7));
                    }
                }
                Assert.Equal(["turn-native-1", "turn-native-2"], observedTurns.Order());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal("Codex reasoning", reader.GetString(0));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task IsolatedCronRunUsesOnlyItsOwnTranscriptAndStartsANewNativeContext()
        {
            var fixture = await CreateFixture(isolated: true);
            try
            {
                await ConfigureCodexProvider(fixture);
                var cronJobId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE execution_scopes
                        SET provider_continuation_id='prior-native-thread',
                            provider_continuation_fingerprint=repeat('0', 64)
                        WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND kind='ordinary';
                        INSERT INTO cron_jobs (
                            id, owner_user_id, agent_id, conversation_id, prompt,
                            interval_seconds, max_run_duration_seconds, isolated,
                            next_run_at)
                        VALUES (
                            @job_id, @owner_user_id, @agent_id, @conversation_id,
                            'Second user', 3600, 600, true, clock_timestamp());
                        INSERT INTO cron_job_runs (
                            cron_job_id, run_id, owner_user_id, agent_id,
                            conversation_id, scheduled_for)
                        VALUES (
                            @job_id, @run_id, @owner_user_id, @agent_id,
                            @conversation_id, clock_timestamp());
                        """, connection);
                    command.Parameters.AddWithValue("job_id", cronJobId);
                    command.Parameters.AddWithValue("run_id", fixture.RunId);
                    command.Parameters.AddWithValue("owner_user_id", fixture.UserId);
                    command.Parameters.AddWithValue("agent_id", fixture.AgentId);
                    command.Parameters.AddWithValue("conversation_id", fixture.ConversationId);
                    await command.ExecuteNonQueryAsync();
                }

                HarnessTurnRequest? captured = null;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    captured = request;
                    return Task.FromResult(new HarnessTurnResult(
                        "fresh-native-thread",
                        "fresh-native-turn",
                        "Isolated answer",
                        null,
                        [],
                        new HarnessTurnUsage(null, null, null),
                        HarnessFinishReason.Completed));
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException(
                        "Codex run used the legacy HTTP transport.")));

                var claim = Assert.IsType<RunWorker.RunClaim>(
                    await RunWorker.ClaimAsync(fixture.ConnectionString));
                Assert.True(claim.Isolated);
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation
                        | ProviderCapabilities.InlineToolExecution);

                Assert.NotNull(captured);
                Assert.Null(captured.ContinuationId);
                Assert.Equal(2, captured.Messages.Count);
                Assert.Equal(HarnessMessageKind.Instruction, captured.Messages[0].Kind);
                Assert.Equal(HarnessMessageKind.User, captured.Messages[1].Kind);
                Assert.Equal("Second user", captured.Messages[1].Content);
                Assert.DoesNotContain(captured.Messages, message =>
                    message.Content is "First user" or "Earlier assistant");

                await using var verify = new NpgsqlConnection(fixture.ConnectionString);
                await verify.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT count(*) FROM messages
                    WHERE conversation_id=@conversation_id
                      AND content IN ('First user', 'Earlier assistant');
                    """, verify);
                query.Parameters.AddWithValue("conversation_id", fixture.ConversationId);
                Assert.Equal(2L, await query.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineProviderCannotIgnoreCancelledCallbackOrAdmitToolsAfterReturning()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                Func<HarnessToolInvocation, CancellationToken, Task<HarnessToolResult>>? callback = null;
                var invocation = new HarnessToolInvocation(
                    new HarnessToolCall("cancelled-call", ExecTool.Name, "{\"command\":\"true\"}"), []);
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    callback = request.OrderedToolCallback!;
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callback(invocation, new CancellationToken(true)));
                    return new HarnessTurnResult("thread", "turn", "Ignored cancellation", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, []);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Unexpected HTTP request.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => callback!(invocation, CancellationToken.None));
                Assert.Contains("no longer accepts", error.Message);
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineProviderCancellationWaitsForOwnedToolCleanup()
        {
            var fixture = await CreateFixture();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var providerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<HarnessToolResult>? callback = null;
            Task? execution = null;
            using var cancellation = new CancellationTokenSource();
            try
            {
                await ConfigureCodexProvider(fixture);
                var execRuntime = new RecordingExecRuntime(Workspace(fixture))
                {
                    ExecutionOverride = async token =>
                    {
                        started.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                        finally
                        {
                            cleanupEntered.TrySetResult();
                            await releaseCleanup.Task;
                        }
                        throw new InvalidOperationException("Tool unexpectedly completed.");
                    }
                };
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    callback = request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("cleanup-call", ExecTool.Name, "{\"command\":\"true\"}"), []), token);
                    try
                    {
                        await callback.WaitAsync(token);
                        throw new InvalidOperationException("Callback unexpectedly completed.");
                    }
                    finally { providerReturned.TrySetResult(); }
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Unexpected HTTP request.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                execution = ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim, cancellationToken: cancellation.Token,
                    providerTurnExecutor: executor, execRuntime: execRuntime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await cancellation.CancelAsync();
                await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await providerReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(callback!.IsCompleted);
                Assert.False(execution.IsCompleted);
                releaseCleanup.TrySetResult();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.True(callback.IsCompleted);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callback);
            }
            finally
            {
                releaseCleanup.TrySetResult();
                await cancellation.CancelAsync();
                if (execution is not null)
                {
                    try { await execution; }
                    catch (OperationCanceledException) { }
                }
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineAcceptanceFailurePreservesPrecedingOutputWithoutExecutingTool()
        {
            var fixture = await CreateFixture();
            var triggerName = $"inline_recovery_{Guid.NewGuid():N}";
            await using var setup = new NpgsqlConnection(fixture.ConnectionString);
            await setup.OpenAsync();
            try
            {
                await ConfigureCodexProvider(fixture);
                // Unique test-only trigger, restricted to this fixture's run. The
                // acceptance transaction rolls back; recovery inserts no tool row.
                await using (var install = new NpgsqlCommand($"""
                    CREATE FUNCTION pg_temp.{triggerName}() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN RAISE EXCEPTION 'injected acceptance failure'; END $$;
                    CREATE TRIGGER {triggerName} BEFORE INSERT ON tool_executions
                    FOR EACH ROW WHEN (NEW.run_id = '{fixture.RunId:D}'::uuid)
                    EXECUTE FUNCTION pg_temp.{triggerName}();
                    """, setup))
                    await install.ExecuteNonQueryAsync();
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    await request.ContentDeltaCallback!("Commentary before acceptance.");
                    await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("recovery-call", ExecTool.Name, "{\"command\":\"true\"}"),
                        [new HarnessOutputItem(false, "Commentary before acceptance.")]), cancellationToken);
                    throw new InvalidOperationException("Acceptance unexpectedly succeeded.");
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Unexpected HTTP request.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await Assert.ThrowsAsync<PostgresException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Single(state.Messages, message => message == "Commentary before acceptance.");
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await using var remove = new NpgsqlCommand($"DROP TRIGGER IF EXISTS {triggerName} ON tool_executions", setup);
                await remove.ExecuteNonQueryAsync();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineToolCallStartsFreshTransientAssistantSegmentAfterDurablePrecedingOutput()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var toolCompleted = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseTerminalOutput = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    await request.ContentDeltaCallback!("\n\nBefore the tool.\n\n");
                    await request.ToolCallStartedCallback!(
                        new HarnessToolCallStart("inline-boundary", ExecTool.Name));
                    var result = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall(
                            "inline-boundary", ExecTool.Name,
                            JsonSerializer.Serialize(new { command = "true" })),
                        [new HarnessOutputItem(false, "Before the tool.")]),
                        cancellationToken);
                    Assert.True(result.Success);
                    toolCompleted.SetResult();
                    await releaseTerminalOutput.Task.WaitAsync(cancellationToken);
                    await request.ContentDeltaCallback!("\n\nAfter the tool.\n\n");
                    return new HarnessTurnResult(
                        "thread-inline-boundary",
                        "turn-inline-boundary",
                        "Before the tool.\nAfter the tool.",
                        null,
                        [],
                        new HarnessTurnUsage(20, 10, null),
                        HarnessFinishReason.Completed,
                        [new HarnessOutputItem(false, "After the tool.")]);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException(
                        "Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(
                    claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(
                    claim.OwnerUserId, claim.ConversationId)!;
                Assert.True((await subscription.Reader.ReadAsync()).Reset);

                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture), client, claim, broadcaster,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation
                        | ProviderCapabilities.InlineToolExecution);

                var before = await subscription.Reader.ReadAsync();
                Assert.Equal((1L, "\n\nBefore the tool.\n\n", false),
                    (before.Sequence, before.Text, before.Reset));
                await toolCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var boundary = await subscription.Reader.ReadAsync();
                Assert.Equal((0L, (string?)null, true),
                    (boundary.Sequence, boundary.Text, boundary.Reset));

                releaseTerminalOutput.SetResult();
                var after = await subscription.Reader.ReadAsync();
                Assert.Equal((1L, "\n\nAfter the tool.\n\n", false),
                    (after.Sequence, after.Text, after.Reset));
                await execution;

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT content, completion_tokens, cumulative_completion_tokens FROM messages
                    WHERE run_id = @run_id AND role = 'assistant'
                    ORDER BY run_sequence;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var durable = new List<string>();
                while (await reader.ReadAsync())
                {
                    durable.Add(reader.GetString(0));
                    Assert.True(reader.IsDBNull(1));
                    if (durable.Count == 1) Assert.True(reader.IsDBNull(2));
                    else Assert.Equal(10, reader.GetInt64(2));
                }
                Assert.Equal(["Before the tool.", "After the tool."], durable);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CodexNativeToolsReuseCoreExecutionAndPersistSequentialTurnGroups()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var execRuntime = new RecordingExecRuntime(workspaceSettings);
                await File.WriteAllTextAsync(Path.Combine(workspace, "native.txt"), "native file\n");
                await File.WriteAllBytesAsync(Path.Combine(workspace, "native.bin"), [1, 2, 3]);
                var attachmentService = new AssistantAttachmentService(
                    PostgresTestSupport.Configuration(
                        fixture.ConnectionString, "unused", "unused"),
                    new ProviderSpeechService(null!, null!));
                var callbackResults = new List<(string Id, HarnessToolResult Result)>();
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    Assert.Equal(
                        new[]
                        {
                            "exec", "playwright_page", "playwright_act", "playwright_inspect", "web_search", "web_fetch", "exec_interactive",
                    "exec_status", "exec_history", "exec_cancel",
                            "context_status", "context_compact",
                            "file_list", "file_search", "file_read", "file_edit", "file_create",
                            "attach_file", "tts", "image_generate", "image_edit", "image_upscale", "video_generate", "media_view", "skill_lookup", "skill_save",
                            "memory_search", "memory_get", "memory_list", "memory_edit",
                            "cron_list", "cron_edit", "yield_until", "ask_user", "subagent", "ledger"
                        },
                        request.Tools!.Select(tool => tool.Name));
                    Assert.NotNull(request.OrderedToolCallback);

                    async Task Invoke(string id, string name, object arguments)
                    {
                        var result = await request.OrderedToolCallback!(new(
                            new HarnessToolCall(
                                id, name, JsonSerializer.Serialize(arguments)), []),
                            cancellationToken);
                        callbackResults.Add((id, result));
                    }

                    await Invoke("native-exec", ExecTool.Name, new { command = "printf native-ok" });
                    await Invoke("native-list", FileTools.ListName, new { path = ".", glob = "*.txt" });
                    await Invoke("native-search", FileTools.SearchName, new { path = "native.txt", query = "native file" });
                    await Invoke("native-read", FileTools.ReadName, new { path = "native.txt" });
                    await Invoke("native-browser", PlaywrightPageTool.Name,
                        new { action = "find", text = "native" });
                    await Invoke("native-attach", AttachFileTool.Name,
                        new { path = "native.bin" });
                    await Invoke("native-invalid", ExecTool.Name, new { background = false });
                    await Invoke("native-unknown", "not_a_harness_tool", new { });
                    await Invoke("native-failed", ExecTool.Name, new { command = "seq 1 5000; exit 7", max_output_bytes = 1024 });

                    return new HarnessTurnResult(
                        "thread-native-tools",
                        "turn-native-tools",
                        "Native tools completed.",
                        null,
                        [],
                        new HarnessTurnUsage(null, null, null),
                        HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));

                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    workspaceSettings,
                    client,
                    claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    execRuntime: execRuntime,
                    assistantAttachments: attachmentService);

                Assert.Equal(9, callbackResults.Count);
                Assert.True(callbackResults[0].Result.Success);
                Assert.Contains("native-ok", callbackResults[0].Result.Content, StringComparison.Ordinal);
                Assert.True(callbackResults[1].Result.Success);
                Assert.Contains("native.txt", callbackResults[1].Result.Content, StringComparison.Ordinal);
                Assert.True(callbackResults[2].Result.Success);
                Assert.Contains("native file", callbackResults[2].Result.Content, StringComparison.Ordinal);
                Assert.True(callbackResults[3].Result.Success);
                Assert.Contains("native file", callbackResults[3].Result.Content, StringComparison.Ordinal);
                Assert.True(callbackResults[4].Result.Success);
                Assert.Contains("browser-ok", callbackResults[4].Result.Content, StringComparison.Ordinal);
                Assert.True(callbackResults[5].Result.Success);
                Assert.Contains("next_assistant_message", callbackResults[5].Result.Content,
                    StringComparison.Ordinal);
                Assert.False(callbackResults[6].Result.Success);
                Assert.Contains("command", callbackResults[6].Result.Content, StringComparison.OrdinalIgnoreCase);
                Assert.False(callbackResults[7].Result.Success);
                Assert.Contains("unknown tool", callbackResults[7].Result.Content, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("advertised in this request", callbackResults[7].Result.Content, StringComparison.Ordinal);
                Assert.Contains("HARNESS_SPILL", callbackResults[8].Result.Content, StringComparison.Ordinal);
                Assert.InRange(callbackResults[8].Result.Content.Length, 512, 2048);
                Assert.Contains("do not infer names", callbackResults[7].Result.Content, StringComparison.Ordinal);
                Assert.False(callbackResults[8].Result.Success);
                var browserCall = Assert.Single(execRuntime.PlaywrightCalls);
                Assert.Equal(fixture.AgentId, browserCall.AgentId);
                Assert.Equal(fixture.ConversationId, browserCall.ConversationId);
                Assert.Equal("find", browserCall.Arguments.Action);

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT provider_call_id, provider_turn_id, provider_tool_name,
                           provider_arguments_json, provider_result_content, command,
                           status, stdout, stderr, error, exit_code, run_sequence,
                           started_at IS NOT NULL, completed_at IS NOT NULL
                    FROM tool_executions
                    WHERE run_id = @run_id
                    ORDER BY sequence;
                    SELECT status, provider_continuation_id, provider_native_turn_id
                    FROM runs WHERE id = @run_id;
                    SELECT run_sequence, content
                    FROM messages WHERE run_id = @run_id AND role = 'assistant';
                    SELECT attachment.content, message.run_sequence
                    FROM message_attachments attachment
                    INNER JOIN messages message ON message.id=attachment.message_id
                    INNER JOIN tool_executions tool
                      ON tool.id=attachment.source_tool_execution_id
                    WHERE tool.run_id=@run_id;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var rows = new List<(string Id, Guid Group, string Name, string Arguments,
                    string Result, string? Command, string Status, string Stdout,
                    string Stderr, string? Error, int? ExitCode, int RunSequence,
                    bool Started, bool Completed)>();
                while (await reader.ReadAsync())
                {
                    rows.Add((
                        reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                        reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetString(6), reader.GetString(7), reader.GetString(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.GetInt32(11),
                        reader.GetBoolean(12), reader.GetBoolean(13)));
                }

                Assert.Equal(9, rows.Count);
                Assert.Equal(rows.Count, rows.Select(row => row.Group).Distinct().Count());
                Assert.Equal(
                    new[]
                    {
                        "native-exec", "native-list", "native-search", "native-read",
                        "native-browser", "native-attach", "native-invalid",
                        "native-unknown", "native-failed"
                    },
                    rows.Select(row => row.Id));
                Assert.Equal(Enumerable.Range(1, 9), rows.Select(row => row.RunSequence));
                Assert.Equal("succeeded", rows[0].Status);
                Assert.Equal("printf native-ok", rows[0].Command);
                Assert.Equal("native-ok", rows[0].Stdout);
                Assert.Equal(0, rows[0].ExitCode);
                Assert.Equal("succeeded", rows[1].Status);
                Assert.Equal(FileTools.ListName, rows[1].Command);
                Assert.Equal("succeeded", rows[2].Status);
                Assert.Equal(FileTools.SearchName, rows[2].Command);
                Assert.Equal("succeeded", rows[3].Status);
                Assert.Equal(FileTools.ReadName, rows[3].Command);
                Assert.Equal("succeeded", rows[4].Status);
                Assert.Equal("playwright find", rows[4].Command);
                Assert.Equal("succeeded", rows[5].Status);
                Assert.Equal(AttachFileTool.Name, rows[5].Command);
                Assert.Equal("malformed_arguments", rows[6].Status);
                Assert.Null(rows[6].Command);
                Assert.NotNull(rows[6].Error);
                Assert.Equal("malformed_arguments", rows[7].Status);
                Assert.Null(rows[7].Command);
                Assert.NotNull(rows[7].Error);
                Assert.Equal("failed", rows[8].Status);
                Assert.Equal(7, rows[8].ExitCode);
                Assert.All(rows, row => Assert.True(row.Completed));
                Assert.All(rows.Where(row => row.Status != "malformed_arguments"),
                    row => Assert.True(row.Started));
                Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Arguments)));
                Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Result)));

                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal("succeeded", reader.GetString(0));
                Assert.Equal("thread-native-tools", reader.GetString(1));
                Assert.Equal("turn-native-tools", reader.GetString(2));
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal(10, reader.GetInt32(0));
                Assert.Equal("Native tools completed.", reader.GetString(1));
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal(new byte[] { 1, 2, 3 }, reader.GetFieldValue<byte[]>(0));
                Assert.Equal(10, reader.GetInt32(1));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A cancelled tool whose run is no longer active cannot record its receipt. The cancellation
        // still propagates unchanged; the discarded persistence failure is logged at Debug.
        [PostgreSqlFact]
        public async Task CancelledToolWhoseReceiptCannotBeRecordedLogsTheDiscardedFailure()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    using var cancellation = new CancellationTokenSource();
                    var callback = request.OrderedToolCallback!(new(
                        new HarnessToolCall(
                            "native-cancelled",
                            ExecTool.Name,
                            JsonSerializer.Serialize(new { command = "sleep 30" })), []),
                        cancellation.Token);
                    await TestWait.UntilAsync(async () =>
                    {
                        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                        await connection.OpenAsync();
                        await using var started = new NpgsqlCommand(
                            "SELECT EXISTS(SELECT 1 FROM tool_executions WHERE run_id=@run AND started_at IS NOT NULL)", connection);
                        started.Parameters.AddWithValue("run", fixture.RunId);
                        return await started.ExecuteScalarAsync() is true || callback.IsCompleted;
                    });
                    // The run ends elsewhere first, so the tool's receipt has no active run to join.
                    await RunWorker.MarkFailedAsync(
                        fixture.ConnectionString, fixture.UserId, fixture.RunId, "Ended elsewhere.");
                    await cancellation.CancelAsync();
                    await callback;
                    throw new InvalidOperationException("Cancelled callback unexpectedly returned.");
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var logger = new TensorFoldServerStatsTests.RecordingLogger<RunWorker>();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(
                            new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                        Workspace(fixture),
                        client,
                        claim,
                        logger: logger,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

                var toolId = await ScalarAsync<Guid>(fixture.ConnectionString,
                    "SELECT id FROM tool_executions WHERE run_id=@id", fixture.RunId);
                Assert.NotEqual("Tool execution was cancelled.", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT COALESCE(error, '') FROM tool_executions WHERE run_id=@id", fixture.RunId));
                var entry = Assert.Single(logger.Entries, entry => entry.Message.Contains("cancellation receipt was not recorded", StringComparison.Ordinal));
                Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, entry.Level);
                Assert.Contains(toolId.ToString(), entry.Message, StringComparison.Ordinal);
                Assert.Contains(fixture.RunId.ToString(), entry.Message, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CodexNativeToolCallbackCancellationPersistsDurableFailureBeforePropagating()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    // Cancelled once the tool has started, so what is tested is a started tool's cancellation.
                    using var cancellation = new CancellationTokenSource();
                    var callback = request.OrderedToolCallback!(new(
                        new HarnessToolCall(
                            "native-cancelled",
                            ExecTool.Name,
                            JsonSerializer.Serialize(new { command = "sleep 30" })), []),
                        cancellation.Token);
                    await TestWait.UntilAsync(async () =>
                    {
                        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                        await connection.OpenAsync();
                        await using var started = new NpgsqlCommand(
                            "SELECT EXISTS(SELECT 1 FROM tool_executions WHERE run_id=@run AND started_at IS NOT NULL)", connection);
                        started.Parameters.AddWithValue("run", fixture.RunId);
                        return await started.ExecuteScalarAsync() is true || callback.IsCompleted;
                    });
                    await cancellation.CancelAsync();
                    await callback;
                    throw new InvalidOperationException("Cancelled callback unexpectedly returned.");
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(
                            new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                        Workspace(fixture),
                        client,
                        claim,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT provider_call_id, provider_turn_id IS NOT NULL, provider_tool_name,
                           status, error, provider_result_content, started_at IS NOT NULL,
                           completed_at IS NOT NULL
                    FROM tool_executions WHERE run_id = @run_id;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("native-cancelled", reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
                Assert.Equal(ExecTool.Name, reader.GetString(2));
                Assert.Equal("execution_failed", reader.GetString(3));
                Assert.Equal("Tool execution was cancelled.", reader.GetString(4));
                Assert.Contains("cancelled", reader.GetString(5), StringComparison.OrdinalIgnoreCase);
                Assert.True(reader.GetBoolean(6));
                Assert.True(reader.GetBoolean(7));

                await reader.DisposeAsync();
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, fixture.UserId, fixture.RunId, "Provider call timed out.");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeContinuationCannotBeSavedAfterAgentPromptChangesMidTurn()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var executor = new DelegateTurnExecutor(async (_, _, cancellationToken) =>
                {
                    started.SetResult();
                    await release.Task.WaitAsync(cancellationToken);
                    return new HarnessTurnResult(
                        "thread-stale-prompt", "turn-stale-prompt", "answer", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Native run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                    Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE agents SET system_prompt = 'Changed while running'
                        WHERE id = @agent AND owner_user_id = @owner;
                        """, connection);
                    command.Parameters.AddWithValue("agent", fixture.AgentId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    await command.ExecuteNonQueryAsync();
                }
                release.SetResult();

                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => execution);
                Assert.Contains("system prompt changed", error.Message, StringComparison.OrdinalIgnoreCase);
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, fixture.UserId, fixture.RunId, error.Message);

                await using var verify = new NpgsqlConnection(fixture.ConnectionString);
                await verify.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT provider_continuation_id FROM execution_scopes WHERE conversation_id = @conversation AND kind='ordinary';
                    """, verify);
                query.Parameters.AddWithValue("conversation", fixture.ConversationId);
                Assert.Equal(DBNull.Value, await query.ExecuteScalarAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The conversation transport bound is 8 MiB (sized for a 1,048,576-token
        // window); native continuation keeps its 1 MiB history-injection bound.
        [Theory]
        [InlineData(HarnessProviderLimits.MaxConversationContextContentBytes, "8 MiB")]
        [InlineData(HarnessProviderLimits.MaxNativeContextContentBytes, "1 MiB")]
        public void AggregateContextLimit_AcceptsExactBytes_AndRejectsOneMoreMultibyteByte(int limit, string label)
        {
            var aggregateBytes = 0;
            HarnessTranscript.AddContextContentBytes(
                ref aggregateBytes,
                new string('a', limit - 2), limit);
            HarnessTranscript.AddContextContentBytes(ref aggregateBytes, "¢", limit);
            Assert.Equal(limit, aggregateBytes);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                HarnessTranscript.AddContextContentBytes(ref aggregateBytes, "b", limit));
            Assert.Equal(
                $"Provider context exceeded the {label} aggregate UTF-8 content limit.",
                exception.Message);
            Assert.Equal(limit, aggregateBytes);
        }

        [PostgreSqlFact]
        public async Task RequestTimeoutCancelsBlockedResponseBodyWithInfiniteHttpClientTimeout()
        {
            var fixture = await CreateFixture();
            try
            {
                var reads = new BlockingReads();
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingStream(reads))
                    {
                        Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                    }
                })))
                { Timeout = Timeout.InfiniteTimeSpan };
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                // No stream byte arrives, so the timeout is retried once (without a real
                // backoff wait here) before the run fails as a timeout. The bound only turns a
                // hang into a failure: the claim's provider timeout is 1 s per attempt.
                var retryDelays = new RetryDelayTimeProvider();
                var timeout = await Assert.ThrowsAsync<RunWorker.ProviderCallTimeoutException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromMilliseconds(100)),
                        Workspace(fixture),
                        client,
                        claim,
                        providerContextService: CreateProviderContextService(),
                        timeProvider: retryDelays).WaitAsync(TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken));

                // ProviderCallTimeoutException is raised only when the provider timeout, not the caller's
                // token, cancelled the call; both attempts' body reads were blocked and that cancellation aborted
                // them (the client's own timeout is infinite), and the retry's backoff went through the injected
                // clock, not a real wait.
                Assert.Equal(2, timeout.Attempts);
                Assert.Equal(2, reads.Entered);
                Assert.Equal(2, reads.Aborted);
                Assert.Single(retryDelays.Delays);
                Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task RequestTimeoutIsResetByResponseHeadersAndStreamByteActivity()
        {
            var fixture = await CreateFixture();
            try
            {
                var chunks = TextStream("Assistant answer")
                    .Chunk(32)
                    .Select(chunk => Encoding.UTF8.GetBytes(chunk))
                    .ToArray();
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300));
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new DelayedSegmentedStream(chunks, TimeSpan.FromMilliseconds(300)))
                        {
                            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                        }
                    };
                }))
                { Timeout = Timeout.InfiniteTimeSpan };
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromMilliseconds(500)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Contains("Assistant answer", state.Messages);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task RequestTimeoutPersistsAccumulatedReasoningAndContentAtNextRunSequences()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"true\",\"background\":false}"))
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new PrefixThenBlockingStream(Encoding.UTF8.GetBytes(
                            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"unfinished thought\",\"content\":\"unfinished answer\"},\"finish_reason\":null}]}\n\n")))
                        {
                            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                        }
                    })))
                { Timeout = Timeout.InfiniteTimeSpan };
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamCanceledException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromMilliseconds(100)),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                Assert.Equal("unfinished thought", exception.PartialTurn.ReasoningContent);
                Assert.Equal("unfinished answer", exception.PartialTurn.Content);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT kind, run_sequence, content
                    FROM (
                        SELECT 'reasoning' AS kind, run_sequence, content FROM reasoning_messages WHERE run_id = @run_id
                        UNION ALL
                        SELECT 'message', run_sequence, content FROM messages WHERE run_id = @run_id AND role = 'assistant'
                        UNION ALL
                        SELECT 'tool', run_sequence, command FROM tool_executions WHERE run_id = @run_id
                    ) transcript
                    ORDER BY run_sequence;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var transcript = new List<(string Kind, int Sequence, string Content)>();
                while (await reader.ReadAsync())
                    transcript.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

                Assert.Equal(
                    [("tool", 1, "true"), ("reasoning", 2, "unfinished thought"), ("message", 3, "unfinished answer")],
                    transcript);
                Assert.Equal("failed", (await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Equal(
                    "Provider call timed out; partial output was saved.",
                    await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task DerivedStreamLimitIsAppliedToRequestAndPersistsPartialOutputOnOverflow()
        {
            var fixture = await CreateFixture();
            try
            {
                const int maxCompletionTokens = 1;
                var maxStreamBytes = RunWorker.CalculateProviderStreamByteLimit(maxCompletionTokens);
                var prefix = Encoding.UTF8.GetBytes(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"partial thought\",\"content\":\"partial answer\"},\"finish_reason\":null}]}\n\n");
                var bytes = new byte[maxStreamBytes + 1];
                prefix.CopyTo(bytes, 0);
                Array.Fill(bytes, (byte)'\n', prefix.Length, bytes.Length - prefix.Length);
                string? requestBody = null;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requestBody = await request.Content!.ReadAsStringAsync();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new UnknownLengthStreamContent(new MemoryStream(bytes))
                        {
                            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
                        }
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                // The fixture's provider snapshot times out after 1 s without stream bytes; this case asserts the
                // overflow, so a scheduling stall between reads of its 1 MiB body must not become a timeout first.
                claim = claim with { ProviderRequestTimeout = TimeSpan.FromSeconds(10) };

                var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(
                            new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10), maxCompletionTokens),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService(
                            contextMaximum: 5,
                            promptTokenCount: 3),
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(1)));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                using var request = JsonDocument.Parse(requestBody!);
                Assert.Equal(maxCompletionTokens, request.RootElement.GetProperty("max_tokens").GetInt32());
                Assert.Contains($"{maxStreamBytes}-byte stream limit", exception.Message, StringComparison.Ordinal);
                Assert.Equal("partial thought", exception.PartialTurn.ReasoningContent);
                Assert.Equal("partial answer", exception.PartialTurn.Content);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Contains("partial answer", state.Messages);
                Assert.Equal(exception.Message, await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompletionLimitFailsRunAndPersistsOnlyPartialReasoningAndAnswer()
        {
            var fixture = await CreateFixture();
            try
            {
                const string stream =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"unfinished thought\",\"content\":\"unfinished answer\"},\"finish_reason\":null}]}\n\n"
                    + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4096,\"total_tokens\":4108},\"timings\":{\"cache_n\":3,\"prompt_n\":9,\"prompt_ms\":20,\"predicted_n\":4096,\"predicted_ms\":1000}}\n\n"
                    + "data: [DONE]\n\n";
                string? requestBody = null;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requestBody = await request.Content!.ReadAsStringAsync();
                    return Sse(HttpStatusCode.OK, stream);
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                // Every reply stops at the output limit: the text is continued at most
                // twice (OutputLimitContinuation), then the third cut fails the run.
                const int calls = 1 + OutputLimitContinuation.MaxRecoveriesPerRun;
                var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                using (var request = JsonDocument.Parse(requestBody!))
                    Assert.Equal(4096, request.RootElement.GetProperty("max_tokens").GetInt32());
                Assert.Equal("unfinished thought", exception.PartialTurn.ReasoningContent);
                Assert.Equal("unfinished answer", exception.PartialTurn.Content);

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT kind, run_sequence, content
                    FROM (
                        SELECT 'reasoning' AS kind, run_sequence, content
                        FROM reasoning_messages WHERE run_id = @run_id
                        UNION ALL
                        SELECT 'message', run_sequence, content
                        FROM messages WHERE run_id = @run_id AND role = 'assistant'
                    ) transcript
                    ORDER BY run_sequence;
                    SELECT completion_tokens, cumulative_completion_tokens FROM messages
                    WHERE run_id=@run_id AND role='assistant';
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var transcript = new List<(string Kind, int Sequence, string Content)>();
                while (await reader.ReadAsync())
                    transcript.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

                // Each stopped reply is saved exactly once, in order; nothing else is invented.
                Assert.Equal(
                    Enumerable.Range(0, calls).SelectMany(call => new[]
                        { ("reasoning", 1 + 2 * call, "unfinished thought"), ("message", 2 + 2 * call, "unfinished answer") }),
                    transcript);
                Assert.True(await reader.NextResultAsync());
                var completionTokens = new List<(long?, long?)>();
                while (await reader.ReadAsync())
                    completionTokens.Add((reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1)));
                // Continued replies carry their call's usage; the final failed part has none of its own.
                Assert.Equal(calls, completionTokens.Count);
                Assert.Equal(1, completionTokens.Count(tokens => tokens == (null, null)));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal(
                    new[] { "First user", "Earlier assistant",
                        "Second user\n\n" + OutputLimitContinuation.Notice + "\n\n" + OutputLimitContinuation.Notice }
                        .Concat(Enumerable.Repeat("unfinished answer", calls)),
                    state.Messages);
                Assert.Equal(1 + calls, state.AssistantCount);
                Assert.Equal(fixture.RunId, state.PersistedAssistantRunId);
                Assert.Equal((12L * calls, 4096L * calls, 4108L * calls),
                    (state.PromptTokens, state.CompletionTokens, state.TotalTokens));
                Assert.Equal(3L * calls, state.CachedPromptTokens);
                Assert.Equal(
                    "llama.cpp exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
                    await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompletionLimitAfterMissingEarlierUsageLeavesAggregateUsageUnknown()
        {
            var fixture = await CreateFixture();
            try
            {
                const string lengthStream =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"unfinished\"},\"finish_reason\":null}]}\n\n"
                    + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":4096,\"total_tokens\":4116,\"prompt_tokens_details\":{\"cached_tokens\":4}}}\n\n"
                    + "data: [DONE]\n\n";
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"true\",\"background\":false}"))
                    : Sse(HttpStatusCode.OK, lengthStream))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Null(state.PromptTokens);
                Assert.Null(state.CompletionTokens);
                Assert.Null(state.TotalTokens);
                Assert.Null(state.CachedPromptTokens);
                Assert.Contains("unfinished", state.Messages);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompletionLimitPersistsReasoningButNotWhitespaceOnlyAssistantAndKeepsUsage()
        {
            var fixture = await CreateFixture();
            try
            {
                const string stream =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"valid partial reasoning\",\"content\":\" \\t\\r\\n\"},\"finish_reason\":null}]}\n\n"
                    + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4096,\"total_tokens\":4108,\"prompt_tokens_details\":{\"cached_tokens\":3}}}\n\n"
                    + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(_ =>
                    Task.FromResult(Sse(HttpStatusCode.OK, stream))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT content FROM reasoning_messages WHERE run_id = @run_id ORDER BY run_sequence;
                    SELECT count(*) FROM messages WHERE run_id = @run_id AND role = 'assistant';
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("valid partial reasoning", reader.GetString(0));
                Assert.False(await reader.ReadAsync());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0L, reader.GetInt64(0));

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal((12L, 4096L, 4108L, 3L),
                    (state.PromptTokens, state.CompletionTokens, state.TotalTokens, state.CachedPromptTokens));
                Assert.Equal(
                    "llama.cpp exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
                    await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MissingProviderContextAdmissionFailsBeforeProviderCall()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var executor = new DelegateTurnExecutor((_, _, _) =>
                {
                    providerCalls++;
                    return Task.FromResult(new HarnessTurnResult(
                        null, null, "unexpected", null, [],
                        new HarnessTurnUsage(null, null, null),
                        HarnessFinishReason.Completed));
                }, claim.ProviderType);
                var exception = await Assert.ThrowsAsync<UnsupportedProviderCapabilityException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture),
                        null,
                        claim,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution));

                Assert.Contains(nameof(IProviderPromptMetricsCapability), exception.Message,
                    StringComparison.Ordinal);
                Assert.Equal(0, providerCalls);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task EveryPartOfARequestTheTranscriptDoesNotShowIsRecordedOnceAtItsPlace()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    observed.Add(request);
                    return Task.FromResult(observed.Count == 1
                        ? new HarnessTurnResult(null, null, null, null, [new HarnessToolCall("status-tool", ExecTool.Name, "{}")],
                            new HarnessTurnUsage(120, 2, null), HarnessFinishReason.ToolCalls)
                        : new HarnessTurnResult(null, null, "Status-aware answer", null, [], new HarnessTurnUsage(130, 2, null),
                            HarnessFinishReason.Completed));
                }, ProviderTypes.LlamaCpp);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    runtimeContextStatusService: new RuntimeContextStatusService(),
                    providerRuntimeSystemMessage: new RuntimeStatusCapability(supported: false));

                Assert.Equal(2, observed.Count);
                // Capture runs beside the turn, so the record can arrive just after it.
                ContextInjectionStore.Page? page = null;
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    page = await ContextInjectionStore.ReadAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, 0, CancellationToken.None);
                    if (page!.Injections.Any(row => row.ProviderRequest == 2) || page.Injections.Any(row => row.Label == "Harness context status") && attempt > 20) break;
                    await Task.Delay(50);
                }
                var rows = page!.Injections;

                // Context-wide parts are recorded once, though both requests carried them.
                var prompt = Assert.Single(rows, row => row.Carrier == ContextInjectionExtractor.SystemPromptCarrier);
                Assert.Equal(observed[0].Messages[0].Content, prompt.Content);
                var tools = Assert.Single(rows, row => row.Carrier == ContextInjectionExtractor.ToolDefinitionsCarrier);
                Assert.Equal(1, tools.ProviderRequest);
                Assert.Contains(ExecTool.Name, tools.Content);

                // The first request's user message is the stored text plus what the rows recorded.
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var read = new NpgsqlCommand("SELECT id, content FROM messages WHERE run_id=@run AND run_sequence=0;", connection);
                read.Parameters.AddWithValue("run", claim.Id);
                Guid input; string visible;
                await using (var reader = await read.ExecuteReaderAsync())
                {
                    Assert.True(await reader.ReadAsync());
                    input = reader.GetGuid(0); visible = reader.GetString(1);
                }
                var sent = observed[0].Messages.Single(message => message.Kind == HarnessMessageKind.User && message.SourceMessageId == input).Content!;
                Assert.NotEqual(visible, sent);
                var frame = Assert.Single(rows, row => row.Label == "Harness context status");
                Assert.Equal(("user_prefix", input, "before"), (frame.Carrier, frame.AnchorId!.Value, frame.Position));
                var added = rows.Where(row => row.Carrier == "user_prefix" && row.AnchorId == input).Select(row => row.Content);
                Assert.Equal(sent, string.Join("\n\n", added) + "\n\n" + visible);

                // Nobody else can read it.
                Assert.Null(await ContextInjectionStore.ReadAsync(fixture.ConnectionString, Guid.NewGuid(), fixture.ConversationId, 0, CancellationToken.None));
                var cursor = rows[^1].Sequence;
                Assert.Empty((await ContextInjectionStore.ReadAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, cursor, CancellationToken.None))!.Injections);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task TheRecorderSeesARepeatedNoticeAtANewPlaceAndAPromptChangingBackWithinARun()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var recorder = new ContextInjectionRecorder(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, claim.Id, null);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                async Task<Guid> Tool(string call)
                {
                    await using var read = new NpgsqlCommand("SELECT id FROM messages WHERE run_id=@run AND run_sequence=0;", connection);
                    read.Parameters.AddWithValue("run", claim.Id);
                    return (Guid)(await read.ExecuteScalarAsync())!;
                }
                var input = await Tool("input");
                var sourced = HarnessMessage.User("x").WithSource(input);
                const string notice = "[Harness step limit]\nLast call.";
                recorder.CaptureRequest([HarnessMessage.Instruction("A"), HarnessMessage.User(notice)], null);
                recorder.CaptureRequest([HarnessMessage.Instruction("B"), HarnessMessage.User(notice)], null);
                recorder.CaptureRequest([HarnessMessage.Instruction("A"), sourced, HarnessMessage.User(notice)], null);
                await recorder.DrainAsync();
                var rows = (await ContextInjectionStore.ReadAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, 0, CancellationToken.None))!.Injections;
                Assert.Equal(["A", "B", "A"], rows.Where(row => row.Carrier == ContextInjectionExtractor.SystemPromptCarrier).Select(row => row.Content));
                var notices = rows.Where(row => row.Label == "Harness step limit").ToArray();
                Assert.Equal(2, notices.Length);
                Assert.Null(notices[0].AnchorId);
                Assert.Equal(input, notices[1].AnchorId);

                // Mid-turn native text follows the turn's latest tool.
                var tool = Guid.NewGuid();
                recorder.CaptureNativeToolResult(tool, "call", "result");
                recorder.CaptureWireText(new("guidance", "Guidance", "native_steer", "text", "after"));
                await recorder.DrainAsync();
                var guidance = Assert.Single((await ContextInjectionStore.ReadAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, 0, CancellationToken.None))!.Injections, row => row.Label == "Guidance");
                Assert.Equal(("tool", tool), (guidance.AnchorKind, guidance.AnchorId!.Value));

                // A cut inside a surrogate pair must not fail the batch.
                var boundary = new string('x', ContextInjectionStore.MaxContentUtf16 - 1) + "\U0001F600" + "tail";
                await ContextInjectionStore.RecordAsync(connection, fixture.UserId, fixture.ConversationId, claim.Id, 9,
                    [new("notice", "Boundary", "user_message", ContextInjectionAnchor.None, null, "after", boundary)], CancellationToken.None);
                Assert.Single((await ContextInjectionStore.ReadAsync(fixture.ConnectionString, fixture.UserId, fixture.ConversationId, 0, CancellationToken.None))!.Injections, row => row.Label == "Boundary");
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ContextInjectionsAreBoundedPerConversationAndTrackPromptChanges()
        {
            var fixture = await CreateFixture();
            try
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                ContextInjection Prompt(string text) => new("system_prompt", "System prompt", ContextInjectionExtractor.SystemPromptCarrier,
                    ContextInjectionAnchor.None, null, "before", text);
                async Task<int> Rows(string carrier)
                {
                    await using var count = new NpgsqlCommand("SELECT count(*)::int FROM context_injections WHERE conversation_id=@c AND carrier=@carrier;", connection);
                    count.Parameters.AddWithValue("c", fixture.ConversationId);
                    count.Parameters.AddWithValue("carrier", carrier);
                    return (int)(await count.ExecuteScalarAsync())!;
                }
                // Unchanged across runs records nothing; each change records a row, also a change back.
                foreach (var (text, run, expected) in new (string, Guid?, int)[] { ("A", claim.Id, 1), ("A", null, 1), ("B", claim.Id, 2), ("A", null, 3) })
                {
                    await ContextInjectionStore.RecordAsync(connection, fixture.UserId, fixture.ConversationId, run, 1, [Prompt(text)], CancellationToken.None);
                    Assert.Equal(expected, await Rows(ContextInjectionExtractor.SystemPromptCarrier));
                }
                var many = Enumerable.Range(0, ContextInjectionStore.MaxRowsPerConversation + 25)
                    .Select(index => new ContextInjection("notice", "Notice", "user_message", ContextInjectionAnchor.None, null, "after", $"text {index}")).ToArray();
                await ContextInjectionStore.RecordAsync(connection, fixture.UserId, fixture.ConversationId, claim.Id, 1, many, CancellationToken.None);
                await using var total = new NpgsqlCommand("SELECT count(*)::int FROM context_injections WHERE conversation_id=@c;", connection);
                total.Parameters.AddWithValue("c", fixture.ConversationId);
                Assert.Equal(ContextInjectionStore.MaxRowsPerConversation, (int)(await total.ExecuteScalarAsync())!);
                var large = new string('x', ContextInjectionStore.MaxContentUtf16 + 10);
                await ContextInjectionStore.RecordAsync(connection, fixture.UserId, fixture.ConversationId, claim.Id, 2,
                    [new("notice", "Large", "user_message", ContextInjectionAnchor.None, null, "after", large)], CancellationToken.None);
                await using var stored = new NpgsqlCommand("SELECT char_length(content), content_chars, right(content, 30) FROM context_injections WHERE label='Large';", connection);
                await using var reader = await stored.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(large.Length, reader.GetInt32(1));
                Assert.Contains("not stored", reader.GetString(2));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCases2
    {
        [PostgreSqlFact]
        public async Task ProviderRequestContainsExactOrderedContext_AndSuccessIsAtomic()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<string>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    Assert.Equal(new Uri("http://stub/prefix/v1/chat/completions"), request.RequestUri);
                    requests.Add(await request.Content!.ReadAsStringAsync());
                    return Sse(HttpStatusCode.OK, TextStream("Assistant answer"));
                }));
                var claim = await RunWorker.ClaimAsync(fixture.ConnectionString);
                Assert.NotNull(claim);

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/prefix/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim!,
                    providerContextService: CreateProviderContextService());

                Assert.Single(requests);
                using var body = JsonDocument.Parse(requests[0]);
                Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
                Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
                Assert.Equal(4096, body.RootElement.GetProperty("max_tokens").GetInt32());
                var streamOptions = body.RootElement.GetProperty("stream_options");
                Assert.Equal(new[] { "include_usage" }, streamOptions.EnumerateObject().Select(property => property.Name));
                Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
                Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
                var tools = body.RootElement.GetProperty("tools").EnumerateArray().ToArray();
                Assert.Equal(new[]
                {
                    "exec", "playwright_page", "playwright_act", "playwright_inspect", "web_search", "web_fetch", "exec_interactive",
                    "exec_status", "exec_history", "exec_cancel",
                    "context_status", "context_compact",
                    "file_list", "file_search", "file_read", "file_edit", "file_create",
                    "attach_file", "tts", "image_generate", "image_edit", "image_upscale", "video_generate", "media_view", "skill_lookup", "skill_save",
                    "memory_search", "memory_get", "memory_list", "memory_edit", "cron_list", "cron_edit",
                    "yield_until", "ask_user", "subagent", "ledger"
                }, tools
                    .Select(tool => tool.GetProperty("function").GetProperty("name").GetString())
                    .ToArray());
                foreach (var tool in tools)
                {
                    Assert.Equal("function", tool.GetProperty("type").GetString());
                    Assert.True(tool.GetProperty("function").GetProperty("strict").GetBoolean());
                    Assert.False(tool.GetProperty("function").GetProperty("parameters")
                        .GetProperty("additionalProperties").GetBoolean());
                }
                var execSchema = tools[0].GetProperty("function").GetProperty("parameters");
                Assert.Equal(new[] { "command" }, execSchema.GetProperty("required")
                    .EnumerateArray().Select(x => x.GetString()).ToArray());
                Assert.False(execSchema.GetProperty("properties").GetProperty("background")
                    .GetProperty("default").GetBoolean());
                Assert.False(execSchema.GetProperty("properties").GetProperty("parallel")
                    .GetProperty("default").GetBoolean());
                var timeoutAlternatives = execSchema.GetProperty("properties")
                    .GetProperty("timeout_seconds").GetProperty("anyOf").EnumerateArray().ToArray();
                Assert.Equal(-1, timeoutAlternatives[0].GetProperty("const").GetInt32());
                Assert.Equal(1, timeoutAlternatives[1].GetProperty("minimum").GetInt32());
                Assert.Equal(604800, timeoutAlternatives[1].GetProperty("maximum").GetInt32());
                Assert.Equal(
                    new[]
                    {
                        ("system", HarnessTranscript.WithCompactionAwareness("Exact system prompt\n\n" + TaskLedgerTexts.ChatPrompt)),
                        ("user", "First user"),
                        ("assistant", "Earlier assistant"),
                        ("user", "Second user")
                    },
                    body.RootElement.GetProperty("messages").EnumerateArray()
                        .Select(item => (item.GetProperty("role").GetString()!, item.GetProperty("content").GetString()!))
                        .ToArray());

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(new[] { "First user", "Earlier assistant", "Second user", "Assistant answer" }, state.Messages);
                Assert.Equal(2, state.AssistantCount);
                Assert.Equal(fixture.RunId, state.PersistedAssistantRunId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task RuntimeContextStatusIsInjectedOnceForTheRunAndNeverStoredAsMessageContent()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    observed.Add(request);
                    return Task.FromResult(observed.Count == 1
                        ? new HarnessTurnResult(
                            null, null, null, null,
                            [new HarnessToolCall("status-tool", ExecTool.Name, "{}")],
                            new HarnessTurnUsage(120, 2, null),
                            HarnessFinishReason.ToolCalls)
                        : new HarnessTurnResult(
                            null, null, "Status-aware answer", null, [],
                            new HarnessTurnUsage(130, 2, null),
                            HarnessFinishReason.Completed));
                }, ProviderTypes.LlamaCpp);
                var metrics = new RuntimeStatusPromptMetrics();
                var capability = new RuntimeStatusCapability();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderReasoningEffort = "high"
                };

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    null,
                    Workspace(fixture),
                    null,
                    claim,
                    providerTurnExecutor: executor,
                    providerPromptMetrics: metrics,
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    runtimeContextStatusService: new RuntimeContextStatusService(),
                    providerRuntimeSystemMessage: capability);

                Assert.NotEmpty(metrics.MeasuredEfforts);
                Assert.All(metrics.MeasuredEfforts, effort => Assert.Equal("high", effort));
                Assert.Equal(2, observed.Count);
                var runtimeMessages = observed.Select(request => Assert.Single(
                    request.Messages,
                    message => message.Kind == HarnessMessageKind.RuntimeInstruction)).ToArray();
                Assert.Contains("100 / 1,000 tokens (10.0%)", runtimeMessages[0].Content,
                    StringComparison.Ordinal);
                Assert.DoesNotContain("provider=", runtimeMessages[0].Content, StringComparison.Ordinal);
                Assert.Contains("Snapshot: date=", runtimeMessages[0].Content,
                    StringComparison.Ordinal);
                Assert.Equal(runtimeMessages[0].Content, runtimeMessages[1].Content);
                foreach (var request in observed)
                {
                    var runtimeIndex = request.Messages.ToList().FindIndex(message =>
                        message.Kind == HarnessMessageKind.RuntimeInstruction);
                    Assert.Equal(HarnessMessageKind.User, request.Messages[runtimeIndex + 1].Kind);
                    Assert.Equal("Second user", request.Messages[runtimeIndex + 1].Content);
                    Assert.Contains(
                        HarnessTranscript.CompactionAwarenessInstruction,
                        request.Messages[0].Content,
                        StringComparison.Ordinal);
                }
                Assert.Equal(3, metrics.CountCalls);
                Assert.Equal(1, capability.CallCount);

                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.DoesNotContain(state.Messages, message =>
                    message.Contains("[Harness context status]", StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ProviderReportedMetricsArePersistedWithoutHarnessInference()
        {
            var fixture = await CreateFixture();
            try
            {
                var stream =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\n"
                    + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15},\"timings\":{\"cache_n\":4,\"prompt_n\":8,\"prompt_ms\":80.5,\"prompt_per_second\":99.4,\"predicted_n\":3,\"predicted_ms\":30.25,\"predicted_per_second\":99.2}}\n\n"
                    + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(_ =>
                    Task.FromResult(Sse(HttpStatusCode.OK, stream))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT provider_metrics::text FROM runs WHERE id = @run_id", connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                var persisted = ProviderTelemetryContract.DeserializeMetrics(
                    (string?)await command.ExecuteScalarAsync());

                Assert.Equal(new HarnessProviderMetrics(
                    InputTokens: 12,
                    CachedInputTokens: 4,
                    OutputTokens: 3,
                    InputProcessingMilliseconds: 80.5,
                    GenerationMilliseconds: 30.25,
                    InputTokensPerSecond: 99.4,
                    OutputTokensPerSecond: 99.2), persisted);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task TensorFoldLatestCallMetricsDoNotUseAccumulatedRunTokenTotals()
        {
            var fixture = await CreateFixture();
            try
            {
                var streams = new[]
                {
                    TensorFoldWorkerTelemetryStream(
                        """{"tool_calls":[{"index":0,"id":"context_1","type":"function","function":{"name":"context_status","arguments":"{}"}}]}""",
                        "tool_calls", """{"prompt_tokens":100,"completion_tokens":10,"total_tokens":110,"prompt_tokens_details":{"cached_tokens":40}}""",
                        """{"prefill_s":0.05,"decode_s":0.02}"""),
                    TensorFoldWorkerTelemetryStream("""{"content":"completed"}""", "stop",
                        """{"prompt_tokens":200,"completion_tokens":20,"total_tokens":220,"prompt_tokens_details":{"cached_tokens":120}}""",
                        """{"prefill_s":0.1,"decode_s":2,"decode_tps":999}""")
                };
                var calls = 0;
                var factory = new TensorFoldTestHttpClientFactory((request, _) =>
                {
                    Assert.EndsWith("/v1/chat/completions", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                    return Task.FromResult(TensorFoldTestHttpClientFactory.Sse(streams[calls++]));
                });
                var adapter = CreateTensorFoldTransportAdapter(factory);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = ProviderTypes.TensorFold,
                    ProviderConfigurationJson = ThinkingTestConfiguration.Boolean
                };
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: adapter.TurnExecutor,
                    providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    providerCapabilities: adapter.Descriptor.Capabilities,
                    providerDisplayName: "TensorFold",
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(64));

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, calls);
                Assert.Equal((300L, 30L, 330L, 160L),
                    (state.PromptTokens, state.CompletionTokens, state.TotalTokens, state.CachedPromptTokens));
                var metrics = (await ReadWorkerProviderMetricsAsync(fixture))!;
                Assert.Equal(200, metrics.InputTokens);
                Assert.Equal(120, metrics.CachedInputTokens);
                Assert.Equal(20, metrics.OutputTokens);
                Assert.Equal(100, metrics.InputProcessingMilliseconds);
                Assert.Equal(2000, metrics.GenerationMilliseconds);
                Assert.Equal(999, metrics.OutputTokensPerSecond);
                Assert.Equal(800, metrics.DerivedInputTokensPerSecond);
                Assert.Equal(10, metrics.DerivedOutputTokensPerSecond);
                Assert.NotNull(metrics.ClientTimeToFirstTokenMilliseconds);
                Assert.True(metrics.ClientTimeToFirstTokenMilliseconds >= 0);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TensorFoldCompletionLimitRetainsFinalMetricsWithoutInventingUsage(bool reportedUsage)
        {
            var fixture = await CreateFixture();
            try
            {
                var stream = TensorFoldWorkerTelemetryStream("""{"content":"partial"}""", "length",
                    reportedUsage
                        ? """{"prompt_tokens":100,"completion_tokens":10,"total_tokens":110,"prompt_tokens_details":{"cached_tokens":40}}"""
                        : null,
                    """{"prefill_s":0.05,"decode_s":0.02}""");
                var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
                    TensorFoldTestHttpClientFactory.Sse(stream)));
                var adapter = CreateTensorFoldTransportAdapter(factory);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = ProviderTypes.TensorFold,
                    ProviderConfigurationJson = ThinkingTestConfiguration.Boolean
                };
                var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                        providerTurnExecutor: adapter.TurnExecutor,
                        providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        providerCapabilities: adapter.Descriptor.Capabilities,
                        providerDisplayName: "TensorFold",
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(64)));
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(failure));

                // The cut text is continued twice before the third cut fails the run; usage is
                // the sum of the reported calls, never invented when a call reported none.
                const int calls = 1 + OutputLimitContinuation.MaxRecoveriesPerRun;
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Contains("partial", state.Messages);
                Assert.Equal(reportedUsage ? 100L * calls : null, state.PromptTokens);
                Assert.Equal(reportedUsage ? 10L * calls : null, state.CompletionTokens);
                Assert.Equal(reportedUsage ? 40L * calls : null, state.CachedPromptTokens);
                var metrics = (await ReadWorkerProviderMetricsAsync(fixture))!;
                Assert.Equal(failure.ProviderMetrics, metrics);
                Assert.Equal(50, metrics.InputProcessingMilliseconds);
                Assert.Equal(20, metrics.GenerationMilliseconds);
                Assert.Equal(reportedUsage ? 100L : null, metrics.InputTokens);
                Assert.Equal(reportedUsage ? 10L : null, metrics.OutputTokens);
                Assert.Equal(reportedUsage ? 1200d : null, metrics.DerivedInputTokensPerSecond);
                Assert.Equal(reportedUsage ? 500d : null, metrics.DerivedOutputTokensPerSecond);
                Assert.NotNull(metrics.ClientTimeToFirstTokenMilliseconds);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task LlamaCppToolFreeTextIsPersistedWithoutCorrection() =>
            await AssertToolFreeTextIsPersistedWithoutCorrection(ProviderTypes.LlamaCpp);

        [PostgreSqlFact]
        public async Task VllmToolFreeTextIsPersistedWithoutCorrection() =>
            await AssertToolFreeTextIsPersistedWithoutCorrection(ProviderTypes.Vllm);

        [PostgreSqlFact]
        public async Task NativeToolFreePromiseIsPersistedWithoutCorrection()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                const string response = "I'll inspect the relevant files next.";
                var providerCalls = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    Assert.Equal(1, ++providerCalls);
                    return Task.FromResult(new HarnessTurnResult(
                        "thread-promise", "turn-promise", response, null, [],
                        new HarnessTurnUsage(5, 2, null), HarnessFinishReason.Completed));
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var initialState = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);

                Assert.Equal(1, providerCalls);
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, state.AssistantCount);
                Assert.Equal(initialState.Messages.Append(response), state.Messages);
                Assert.Equal(fixture.RunId, state.PersistedAssistantRunId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // AC40, spec 18: no execution environment is an ordinary tool failure the model reads, and nothing runs anywhere.
        [PostgreSqlFact]
        public async Task AnUnavailableExecutionEnvironmentIsAToolErrorAndRunsNothing()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"printf ran > must-not-exist\",\"background\":false}", 7, 3, 3))
                        : Sse(HttpStatusCode.OK, TextStream("It is unavailable", 7, 3, 3));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var workspaceSettings = Workspace(fixture);
                await using var runtime = new RetainedExecRuntime(new UnsupportedOwnerRuntimes(), claim.OwnerUserId, OwnerRuntimePurpose.Run);

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    execRuntime: runtime,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(4096, interactiveSessionLimit: 5));

                Assert.Equal(2, requests.Count);
                var toolResult = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray()[^1];
                using var payload = JsonDocument.Parse(toolResult.GetProperty("content").GetString()!);
                Assert.Equal("execution_failed", payload.RootElement.GetProperty("status").GetString());
                Assert.Equal(OwnerRuntimeUnavailableException.NoRuntime, payload.RootElement.GetProperty("code").GetString());
                Assert.False(payload.RootElement.GetProperty("executed").GetBoolean());
                Assert.False(File.Exists(Path.Combine(workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "must-not-exist")));
                var execution = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("execution_failed", execution.Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ExecToolLoopUsesExactFollowupShapeWorkspacePersistenceAndDurableRecord()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"printf persistent > state.txt; pwd\",\"background\":false}", 10, 2, 4, cacheWritePromptTokens: 2))
                        : Sse(HttpStatusCode.OK, TextStream("Workspace ready", 7, 3, 3, cacheWritePromptTokens: 1));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var workspaceSettings = Workspace(fixture);
                var execRuntime = new RecordingExecRuntime(workspaceSettings);

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    execRuntime: execRuntime,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, interactiveSessionLimit: 5));

                Assert.Equal(2, requests.Count);
                var followup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                var assistantToolCall = followup[^2];
                Assert.Equal("assistant", assistantToolCall.GetProperty("role").GetString());
                Assert.Equal(JsonValueKind.Null, assistantToolCall.GetProperty("content").ValueKind);
                var call = Assert.Single(assistantToolCall.GetProperty("tool_calls").EnumerateArray());
                Assert.Equal("call_1", call.GetProperty("id").GetString());
                Assert.Equal("exec", call.GetProperty("function").GetProperty("name").GetString());
                Assert.Equal("{\"command\":\"printf persistent > state.txt; pwd\",\"background\":false}", call.GetProperty("function").GetProperty("arguments").GetString());

                var toolResult = followup[^1];
                Assert.Equal("tool", toolResult.GetProperty("role").GetString());
                Assert.Equal("call_1", toolResult.GetProperty("tool_call_id").GetString());
                using var payload = JsonDocument.Parse(toolResult.GetProperty("content").GetString()!);
                Assert.Equal("succeeded", payload.RootElement.GetProperty("status").GetString());
                Assert.Equal(0, payload.RootElement.GetProperty("exit_code").GetInt32());
                Assert.Equal(
                    workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                    payload.RootElement.GetProperty("stdout").GetString()!.Trim());
                Assert.Equal("persistent", await File.ReadAllTextAsync(
                    Path.Combine(workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "state.txt")));
                Assert.Equal(1, execRuntime.CallCount);
                Assert.Equal(fixture.AgentId, execRuntime.AgentId);

                var execution = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(fixture.AgentId, execution.AgentId);
                Assert.Equal("call_1", execution.ProviderCallId);
                Assert.Equal("succeeded", execution.Status);
                Assert.Equal(0, execution.ExitCode);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Contains("Workspace ready", state.Messages);
                Assert.Equal((17L, 5L, 22L), (state.PromptTokens, state.CompletionTokens, state.TotalTokens));
                Assert.Equal(7, state.CachedPromptTokens);
                Assert.Equal(3, state.CacheWritePromptTokens);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InteractiveExecKeepsCursorInternalAcrossProviderTurns()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var execRuntime = new RecordingExecRuntime(workspaceSettings);
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_start", "exec_interactive",
                            "{\"action\":\"start\",\"command\":\"python3\"}")),
                        2 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_input", "exec_interactive",
                            JsonSerializer.Serialize(new
                            {
                                action = "interact",
                                session_id = execRuntime.InteractiveSessionId,
                                input = "print('done')\n",
                                wait_seconds = 2
                            }))),
                        _ => Sse(HttpStatusCode.OK, TextStream("Interactive session completed"))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    execRuntime: execRuntime,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, interactiveSessionLimit: 5));

                Assert.Equal(3, requests.Count);
                Assert.Equal(2, execRuntime.InteractiveCalls.Count);
                Assert.All(execRuntime.InteractiveCalls, call => Assert.Equal(fixture.AgentId, call.AgentId));
                Assert.All(execRuntime.InteractiveCalls, call => Assert.Equal(fixture.RunId, call.RunId));
                Assert.Equal(["start", "interact"],
                    execRuntime.InteractiveCalls.Select(call => call.Arguments.Action));
                Assert.Equal(
                    [5, null],
                    execRuntime.InteractiveCalls.Select(call => call.ActiveSessionLimit));

                var firstFollowup = requests[1].RootElement.GetProperty("messages").EnumerateArray().Last();
                using (var payload = JsonDocument.Parse(firstFollowup.GetProperty("content").GetString()!))
                {
                    Assert.Equal(execRuntime.InteractiveSessionId,
                        payload.RootElement.GetProperty("session_id").GetGuid());
                    Assert.Equal("running", payload.RootElement.GetProperty("status").GetString());
                    Assert.Equal("prompt> ", payload.RootElement.GetProperty("output").GetString());
                    Assert.False(payload.RootElement.TryGetProperty("next_offset", out _));
                    Assert.False(payload.RootElement.TryGetProperty("start_offset", out _));
                }

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(["python3", "exec_interactive"], executions.Select(item => item.Command));
                Assert.Equal(["prompt> ", "done\r\n"], executions.Select(item => item.Stdout));
                Assert.All(executions, item => Assert.Equal("succeeded", item.Status));
                Assert.Equal([null, 0], executions.Select(item => item.ExitCode));

                // Successful interactive lifecycle operations may report a terminated
                // process's nonzero code; ordinary command-success invariants remain.
                await using var receiptConnection = new NpgsqlConnection(fixture.ConnectionString);
                await receiptConnection.OpenAsync(TestContext.Current.CancellationToken);
                await using var receipt = new NpgsqlCommand("""
                    UPDATE tool_executions SET provider_tool_name='exec'
                    WHERE run_id=@run AND provider_call_id='interactive_start';
                    """, receiptConnection);
                receipt.Parameters.AddWithValue("run", fixture.RunId);
                Assert.Equal("tool_executions_exit_code_terminal_status_check",
                    (await Assert.ThrowsAsync<PostgresException>(() => receipt.ExecuteNonQueryAsync(
                        TestContext.Current.CancellationToken))).ConstraintName);
                receipt.CommandText = """
                    UPDATE tool_executions SET exit_code=143
                    WHERE run_id=@run AND provider_call_id='interactive_start';
                    """;
                Assert.Equal(1, await receipt.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                receipt.CommandText = """
                    UPDATE tool_executions SET provider_tool_name='exec'
                    WHERE run_id=@run AND provider_call_id='interactive_start';
                    """;
                Assert.Equal("tool_executions_succeeded_exit_zero_check", (await Assert.ThrowsAsync<PostgresException>(
                    () => receipt.ExecuteNonQueryAsync(TestContext.Current.CancellationToken))).ConstraintName);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InteractiveExecRoutesMultipleSessionsByIdAndAppliesLimitOnlyToStarts()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var execRuntime = new ConcurrentRecordingExecRuntime();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_start_1", "exec_interactive",
                            "{\"action\":\"start\",\"command\":\"python3 -i\"}")),
                        2 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_start_2", "exec_interactive",
                            "{\"action\":\"start\",\"command\":\"bash\"}")),
                        3 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_input_1", "exec_interactive",
                            JsonSerializer.Serialize(new
                            {
                                action = "interact",
                                session_id = execRuntime.SessionIds[0],
                                input = "first\n",
                                wait_seconds = 0
                            }))),
                        4 => Sse(HttpStatusCode.OK, ToolStream(
                            "interactive_input_2", "exec_interactive",
                            JsonSerializer.Serialize(new
                            {
                                action = "interact",
                                session_id = execRuntime.SessionIds[1],
                                input = "second\n",
                                wait_seconds = 0
                            }))),
                        _ => Sse(HttpStatusCode.OK, TextStream("Both terminals remain independently addressable"))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    execRuntime: execRuntime,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, interactiveSessionLimit: 3));

                Assert.Equal(5, requests.Count);
                Assert.Equal(["start", "start", "interact", "interact"],
                    execRuntime.Calls.Select(call => call.Arguments.Action));
                Assert.Equal([3, 3, null, null],
                    execRuntime.Calls.Select(call => call.ActiveSessionLimit));
                Assert.Equal(
                    [null, null, execRuntime.SessionIds[0], execRuntime.SessionIds[1]],
                    execRuntime.Calls.Select(call => call.Arguments.SessionId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ExecToolLoopUsesPerCallForegroundTimeoutOverride()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "timeout_override_1", "exec",
                            "{\"command\":\"sleep 30\",\"background\":false,\"timeout_seconds\":1}"))
                        : Sse(HttpStatusCode.OK, TextStream("Override timeout observed"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 30));

                var execution = Assert.Single(await ReadToolExecutions(
                    fixture.ConnectionString, fixture.RunId));
                Assert.Equal("timed_out", execution.Status);
                Assert.Equal(
                    ExecTool.ForegroundTimeoutMessage(TimeSpan.FromSeconds(1)),
                    execution.Error);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task UnknownBackgroundJobIsAFailedLookupThatNamesExecHistory()
        {
            var fixture = await CreateFixture();
            try
            {
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var cancellations = new ExecJobCancellationCoordinator();
                var store = new ExecJobStore(
                    PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                    Workspace(fixture).AgentRoots(), new ExecJobWakeSignal(), broadcaster, cancellations);
                var unknown = JsonSerializer.Serialize(new { job_id = Guid.NewGuid() });
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("status_unknown", ExecStatusTool.Name, unknown)),
                    2 => Sse(HttpStatusCode.OK, ToolStream("cancel_unknown", ExecCancelTool.Name, unknown)),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim, broadcaster,
                    providerContextService: CreateProviderContextService(),
                    execJobStore: store);

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(2, executions.Length);
                Assert.All(executions, execution =>
                {
                    Assert.Equal("execution_failed", execution.Status);
                    Assert.Equal(ExecJobStore.JobNotFoundError, execution.Error);
                    Assert.Contains("exec_history", execution.ProviderResultContent!, StringComparison.Ordinal);
                });
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task BackgroundTimeoutPoliciesAndModelCancellationAreDurable()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var calls = new object[]
                {
                    ExecCall(0, "background_unlimited", "sleep 30", background: true,
                        timeoutSeconds: -1, steerOnComplete: true),
                    ExecCall(1, "background_override", "sleep 30", background: true,
                        timeoutSeconds: 7)
                };
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var cancellations = new ExecJobCancellationCoordinator();
                var wake = new ExecJobWakeSignal();
                var store = new ExecJobStore(
                    PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                    Workspace(fixture).AgentRoots(), wake, broadcaster, cancellations);
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    if (requests.Count == 1)
                        return Sse(HttpStatusCode.OK, ToolCallsStream(calls));
                    if (requests.Count == 2)
                    {
                        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                        await connection.OpenAsync();
                        await using var command = new NpgsqlCommand(
                            "SELECT id FROM exec_jobs WHERE timeout_policy='unlimited'", connection);
                        var jobId = (Guid)(await command.ExecuteScalarAsync())!;
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cancel_unlimited", ExecCancelTool.Name,
                            JsonSerializer.Serialize(new { job_id = jobId })));
                    }
                    return Sse(HttpStatusCode.OK, TextStream("Background policy observed"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim, broadcaster,
                    providerContextService: CreateProviderContextService(),
                    execJobStore: store,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, backgroundExecTimeoutSeconds: 99));

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT timeout_policy, timeout_seconds, status, steer_on_complete
                        FROM exec_jobs ORDER BY timeout_seconds;
                        """, connection);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("unlimited", reader.GetString(0));
                    Assert.Equal(-1, reader.GetInt32(1));
                    Assert.Equal("cancelled", reader.GetString(2));
                    Assert.True(reader.GetBoolean(3));
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("override", reader.GetString(0));
                    Assert.Equal(7, reader.GetInt32(1));
                    Assert.Equal("queued", reader.GetString(2));
                    Assert.False(reader.GetBoolean(3));
                    Assert.False(await reader.ReadAsync());
                }

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "succeeded", "succeeded", "succeeded" },
                    executions.Select(execution => execution.Status));
                using (var steerableReceipt = JsonDocument.Parse(
                           executions[0].ProviderResultContent!))
                    Assert.True(steerableReceipt.RootElement
                        .GetProperty("steer_on_complete").GetBoolean());
                using (var deferredReceipt = JsonDocument.Parse(
                           executions[1].ProviderResultContent!))
                    Assert.False(deferredReceipt.RootElement
                        .GetProperty("steer_on_complete").GetBoolean());
                using var cancellationPayload = JsonDocument.Parse(executions[2].ProviderResultContent!);
                Assert.Equal("cancelled", cancellationPayload.RootElement.GetProperty("status").GetString());
                Assert.False(cancellationPayload.RootElement.TryGetProperty("error", out _));
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ExecToolLoopUsesConfiguredForegroundTimeout()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "timeout_1", "exec", "{\"command\":\"sleep 30\",\"background\":false}"))
                        : Sse(HttpStatusCode.OK, TextStream("Timeout observed"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 1));

                Assert.Equal(2, requests.Count);
                var execution = Assert.Single(await ReadToolExecutions(
                    fixture.ConnectionString, fixture.RunId));
                Assert.Equal("timed_out", execution.Status);
                Assert.Equal(
                    ExecTool.ForegroundTimeoutMessage(TimeSpan.FromSeconds(1)),
                    execution.Error);
                using var result = JsonDocument.Parse(execution.ProviderResultContent!);
                Assert.Equal("timed_out", result.RootElement.GetProperty("status").GetString());
                Assert.Equal(execution.Error, result.RootElement.GetProperty("error").GetString());
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ExecSpillMetadataIsSentToProviderAndPersistedDurably()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "spill_1", "exec",
                            "{\"command\":\"head -c 65537 /dev/zero | tr '\\\\0' x\",\"background\":false}"))
                        : Sse(HttpStatusCode.OK, TextStream("spill recorded"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var workspaceSettings = Workspace(fixture);

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var followup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                var providerContent = followup[^1].GetProperty("content").GetString()!;
                using var payload = JsonDocument.Parse(providerContent);
                Assert.Equal(65_537, payload.RootElement.GetProperty("stdout_bytes").GetInt64());
                Assert.True(payload.RootElement.GetProperty("stdout_truncated").GetBoolean());
                Assert.True(payload.RootElement.GetProperty("stdout_spilled").GetBoolean());
                // Only the cut stream reports counts; a command that ran repeats no environment description.
                Assert.False(payload.RootElement.TryGetProperty("stderr_bytes", out _));
                Assert.False(payload.RootElement.TryGetProperty("stderr_spill_path", out _));
                var path = payload.RootElement.GetProperty("stdout_spill_path").GetString()!;
                Assert.StartsWith(".harness/exec-output/", path, StringComparison.Ordinal);
                Assert.EndsWith("/stdout.log", path, StringComparison.Ordinal);
                Assert.False(Path.IsPathFullyQualified(path));
                Assert.False(payload.RootElement.TryGetProperty("environment", out _));
                Assert.False(payload.RootElement.TryGetProperty("execution", out _));
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                Assert.DoesNotContain("$WORKSPACE", payload.RootElement.GetRawText(),
                    StringComparison.Ordinal);
                Assert.Equal(65_537, new FileInfo(Path.Combine(workspace, path)).Length);

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT stdout, provider_result_content
                    FROM tool_executions
                    WHERE run_id = @run_id AND provider_call_id = 'spill_1';
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                var persistedStdout = reader.GetString(0);
                Assert.True(Encoding.UTF8.GetByteCount(persistedStdout) <= ExecTool.MaxOutputBytes);
                Assert.Contains("[HARNESS_SPILL path=.harness/exec-output/", persistedStdout,
                    StringComparison.Ordinal);
                Assert.Equal(providerContent, reader.GetString(1));
                using var persistedPayload = JsonDocument.Parse(reader.GetString(1));
                Assert.True(persistedPayload.RootElement.GetProperty("stdout_truncated").GetBoolean());
                Assert.True(persistedPayload.RootElement.GetProperty("stdout_spilled").GetBoolean());
                Assert.False(persistedPayload.RootElement.TryGetProperty("stderr_truncated", out _));
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MultibyteExecSpillMarkersRemainWithinDurableByteLimits()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "multibyte_spill", "exec",
                            "{\"command\":\"printf '¢%.0s' {1..32769}; printf '€%.0s' {1..21846} >&2\",\"background\":false}"))
                        : Sse(HttpStatusCode.OK, TextStream("multibyte spill recorded"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(2, requests.Count);
                var followup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                var providerContent = followup[^1].GetProperty("content").GetString()!;
                using (var payload = JsonDocument.Parse(providerContent))
                {
                    Assert.Equal(65_538, payload.RootElement.GetProperty("stdout_bytes").GetInt64());
                    Assert.Equal(65_538, payload.RootElement.GetProperty("stderr_bytes").GetInt64());
                    Assert.True(payload.RootElement.GetProperty("stdout_truncated").GetBoolean());
                    Assert.True(payload.RootElement.GetProperty("stderr_truncated").GetBoolean());
                    Assert.True(payload.RootElement.GetProperty("stdout_spilled").GetBoolean());
                    Assert.True(payload.RootElement.GetProperty("stderr_spilled").GetBoolean());
                }

                var execution = Assert.Single(await ReadToolExecutions(
                    fixture.ConnectionString, fixture.RunId));
                Assert.Equal("succeeded", execution.Status);
                Assert.True(Encoding.UTF8.GetByteCount(execution.Stdout) <= ExecTool.MaxOutputBytes);
                Assert.True(Encoding.UTF8.GetByteCount(execution.Stderr) <= ExecTool.MaxOutputBytes);
                Assert.Contains('¢', execution.Stdout);
                Assert.Contains('€', execution.Stderr);
                Assert.DoesNotContain('\uFFFD', execution.Stdout);
                Assert.DoesNotContain('\uFFFD', execution.Stderr);
                Assert.Contains("[HARNESS_SPILL path=.harness/exec-output/", execution.Stdout,
                    StringComparison.Ordinal);
                Assert.Contains("[HARNESS_SPILL path=.harness/exec-output/", execution.Stderr,
                    StringComparison.Ordinal);
                Assert.Equal(providerContent, execution.ProviderResultContent);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeFileToolsUseDurableOrderedLoopAndExactFollowupResults()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var original = Encoding.UTF8.GetBytes("alpha\r\nbeta\r\n");
                await File.WriteAllBytesAsync(Path.Combine(workspace, "state.txt"), original);
                var expectedHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(original)).ToLowerInvariant();
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    providerCalls++;
                    if (providerCalls == 2)
                    {
                        await File.WriteAllTextAsync(
                            Path.Combine(workspace, "state.txt"), "inserted\r\nalpha\r\nbeta\r\n",
                            new UTF8Encoding(false));
                    }
                    return providerCalls switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream(
                            "read_1", FileTools.ReadName, "{\"path\":\"state.txt\",\"start_line\":2}")),
                        2 => Sse(HttpStatusCode.OK, ToolStream(
                            "edit_1", FileTools.EditName, JsonSerializer.Serialize(new
                            {
                                path = "state.txt",
                                old_text = "beta",
                                new_text = "gamma",
                                expected_sha256 = expectedHash
                            }))),
                        _ => Sse(HttpStatusCode.OK, TextStream("File tools complete"))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(3, requests.Count);
                var secondMessages = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                using (var readResult = JsonDocument.Parse(secondMessages[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("read_1", secondMessages[^1].GetProperty("tool_call_id").GetString());
                    Assert.Equal("success", readResult.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("beta\r\n", readResult.RootElement.GetProperty("content").GetString());
                    Assert.Equal(expectedHash,
                        readResult.RootElement.GetProperty("metadata").GetProperty("sha256").GetString());
                }
                var thirdMessages = requests[2].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.Equal(new[] { "read_1", "edit_1" }, ToolResultIds(requests[2]));
                using (var editResult = JsonDocument.Parse(thirdMessages[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("success", editResult.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("unique_relocation", editResult.RootElement.GetProperty("strategy").GetString());
                    Assert.True(editResult.RootElement.GetProperty("changed").GetBoolean());
                }
                Assert.Equal("inserted\r\nalpha\r\ngamma\r\n",
                    await File.ReadAllTextAsync(Path.Combine(workspace, "state.txt")));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { FileTools.ReadName, FileTools.EditName },
                    executions.Select(execution => execution.Command));
                Assert.Equal(new[] { "succeeded", "succeeded" },
                    executions.Select(execution => execution.Status));
                Assert.Equal(new[] { 1, 2 }, executions.Select(execution => execution.Sequence));
                Assert.All(executions, execution =>
                {
                    Assert.Equal(0, execution.ExitCode);
                    Assert.Equal("", execution.Stdout);
                    Assert.Equal("", execution.Stderr);
                    Assert.False(string.IsNullOrWhiteSpace(execution.ProviderResultContent));
                });
                using (var persistedRead = JsonDocument.Parse(executions[0].ProviderResultContent!))
                {
                    Assert.Equal("success", persistedRead.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("beta\r\n", persistedRead.RootElement.GetProperty("content").GetString());
                }
                using (var persistedEdit = JsonDocument.Parse(executions[1].ProviderResultContent!))
                {
                    Assert.Equal("success", persistedEdit.RootElement.GetProperty("outcome").GetString());
                    Assert.True(persistedEdit.RootElement.GetProperty("changed").GetBoolean());
                }
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeCreateFileUsesDurableLoopAndExactConflictPayloads()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    providerCalls++;
                    return providerCalls switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream(
                            "write_create", FileTools.CreateName, JsonSerializer.Serialize(new
                            {
                                path = "nested/state.txt",
                                content = "created\n"
                            }))),
                        2 => Sse(HttpStatusCode.OK, ToolStream(
                            "create_existing", FileTools.CreateName, JsonSerializer.Serialize(new
                            {
                                path = "nested/state.txt",
                                content = "must not replace\n"
                            }))),
                        3 => Sse(HttpStatusCode.OK, ToolStream(
                            "replace_exact", FileTools.CreateName, JsonSerializer.Serialize(new
                            {
                                path = "nested/state.txt",
                                content = "replaced\n",
                                expected_sha256 = Convert.ToHexString(
                                    System.Security.Cryptography.SHA256.HashData(
                                        Encoding.UTF8.GetBytes("created\n"))).ToLowerInvariant()
                            }))),
                        _ => Sse(HttpStatusCode.OK, TextStream("Write tool complete"))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(4, requests.Count);
                var createdBytes = Encoding.UTF8.GetBytes("created\n");
                var createdHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(createdBytes)).ToLowerInvariant();
                var createFollowup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                using (var result = JsonDocument.Parse(createFollowup[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("write_create", createFollowup[^1].GetProperty("tool_call_id").GetString());
                    Assert.Equal("success", result.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("created", result.RootElement.GetProperty("operation").GetString());
                    Assert.Equal(createdBytes.Length, result.RootElement.GetProperty("bytes_written").GetInt64());
                    Assert.Equal(createdHash, result.RootElement.GetProperty("sha256").GetString());
                }
                var conflictFollowup = requests[2].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.Equal(new[] { "write_create", "create_existing" }, ToolResultIds(requests[2]));
                using (var result = JsonDocument.Parse(conflictFollowup[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("conflict", result.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("already_exists", result.RootElement.GetProperty("code").GetString());
                    Assert.Equal(createdHash, result.RootElement.GetProperty("current_sha256").GetString());
                    Assert.False(result.RootElement.TryGetProperty("operation", out _));
                }
                var replacementFollowup = requests[3].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.Equal(new[] { "write_create", "create_existing", "replace_exact" }, ToolResultIds(requests[3]));
                using (var result = JsonDocument.Parse(replacementFollowup[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("success", result.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("replaced", result.RootElement.GetProperty("operation").GetString());
                    Assert.Equal(createdHash, result.RootElement.GetProperty("current_sha256").GetString());
                }
                Assert.Equal("replaced\n",
                    await File.ReadAllTextAsync(Path.Combine(workspace, "nested/state.txt")));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { FileTools.CreateName, FileTools.CreateName, FileTools.CreateName },
                    executions.Select(execution => execution.Command));
                Assert.Equal(new[] { "succeeded", "execution_failed", "succeeded" },
                    executions.Select(execution => execution.Status));
                Assert.Equal(new[] { 1, 2, 3 }, executions.Select(execution => execution.Sequence));
                Assert.All(executions, execution =>
                {
                    Assert.Equal("", execution.Stdout);
                    Assert.Equal("", execution.Stderr);
                    Assert.False(string.IsNullOrWhiteSpace(execution.ProviderResultContent));
                });
                Assert.Equal(0, executions[0].ExitCode);
                Assert.Null(executions[0].Error);
                Assert.Null(executions[1].ExitCode);
                Assert.Contains("without expected_sha256 only creates new files", executions[1].Error,
                    StringComparison.Ordinal);
                Assert.Equal(0, executions[2].ExitCode);
                Assert.Null(executions[2].Error);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeReadFilePersistsLargeExactProviderJsonWithoutStdoutFallback()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                const string path = "large.txt";
                var content = new string('x', 70_001) + "¢\n";
                var fileBytes = Encoding.UTF8.GetBytes(content);
                Assert.Equal(70_003, content.Length);
                Assert.Equal(70_004, fileBytes.Length);
                Assert.True(fileBytes.Length <= FileTools.MaxReadContentBytes);
                await File.WriteAllBytesAsync(Path.Combine(workspace, path), fileBytes);

                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "large_read", FileTools.ReadName, "{\"path\":\"large.txt\"}"))
                        : Sse(HttpStatusCode.OK, TextStream("Large read complete"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(2, requests.Count);
                var followup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                var toolResult = followup[^1];
                Assert.Equal("tool", toolResult.GetProperty("role").GetString());
                Assert.Equal("large_read", toolResult.GetProperty("tool_call_id").GetString());
                var expectedProviderContent = FileTools.ProviderContent(new FileTools.ReadFileResult(
                    "success",
                    "ok",
                    path,
                    content,
                    1,
                    null,
                    1,
                    1,
                    false,
                    null,
                    new FileTools.FileMetadata(
                        fileBytes.Length,
                        File.GetLastWriteTimeUtc(Path.Combine(workspace, path)),
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fileBytes))
                            .ToLowerInvariant(),
                        1,
                        true,
                        false),
                    null,
                    ReturnedStartByte: 0,
                    ReturnedEndByte: fileBytes.Length));
                var providerContent = toolResult.GetProperty("content").GetString()!;
                Assert.True(providerContent.Length > 70_000);
                Assert.True(Encoding.UTF8.GetByteCount(providerContent) > 65_536);
                Assert.Equal(expectedProviderContent, providerContent);
                using (var providerPayload = JsonDocument.Parse(providerContent))
                {
                    Assert.Equal("success", providerPayload.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal(content, providerPayload.RootElement.GetProperty("content").GetString());
                    // A whole line read reports its lines; byte offsets are for byte reads and continuing pages.
                    Assert.Equal(1, providerPayload.RootElement.GetProperty("returned_start_line").GetInt32());
                    Assert.False(providerPayload.RootElement.GetProperty("has_more").GetBoolean());
                    Assert.False(providerPayload.RootElement.TryGetProperty("returned_end_byte", out _));
                }

                var execution = Assert.Single(await ReadToolExecutions(
                    fixture.ConnectionString, fixture.RunId));
                Assert.Equal("succeeded", execution.Status);
                Assert.Equal(0, execution.ExitCode);
                Assert.Equal("", execution.Stdout);
                Assert.Equal("", execution.Stderr);
                Assert.Equal(expectedProviderContent, execution.ProviderResultContent);
                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task NativeExactMissingAndStaleDuplicateConflictsReportTheirEvaluatedStrategies()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllTextAsync(
                    Path.Combine(workspace, "missing.txt"), "current", new UTF8Encoding(false));
                await File.WriteAllTextAsync(
                    Path.Combine(workspace, "duplicate.txt"), "target target", new UTF8Encoding(false));
                var missingBefore = await File.ReadAllBytesAsync(Path.Combine(workspace, "missing.txt"));
                var duplicateBefore = await File.ReadAllBytesAsync(Path.Combine(workspace, "duplicate.txt"));
                var exactMissingHash = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(missingBefore)).ToLowerInvariant();
                var staleHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes("target"))).ToLowerInvariant();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count switch
                    {
                        1 => Sse(HttpStatusCode.OK, ToolStream(
                            "edit_missing", FileTools.EditName, JsonSerializer.Serialize(new
                            {
                                path = "missing.txt",
                                old_text = "target",
                                new_text = "changed",
                                expected_sha256 = exactMissingHash
                            }))),
                        2 => Sse(HttpStatusCode.OK, ToolStream(
                            "edit_duplicate", FileTools.EditName, JsonSerializer.Serialize(new
                            {
                                path = "duplicate.txt",
                                old_text = "target",
                                new_text = "changed",
                                expected_sha256 = staleHash
                            }))),
                        _ => Sse(HttpStatusCode.OK, TextStream("Conflicts handled"))
                    };
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var missingFollowup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                using (var result = JsonDocument.Parse(missingFollowup[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("conflict", result.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("missing_match", result.RootElement.GetProperty("code").GetString());
                    Assert.Equal("exact_revision", result.RootElement.GetProperty("strategy").GetString());
                    Assert.Equal(exactMissingHash,
                        result.RootElement.GetProperty("before_sha256").GetString());
                    Assert.False(result.RootElement.TryGetProperty("after_sha256", out _));
                    Assert.Contains("copy old_text exactly", result.RootElement.GetProperty("error").GetString(),
                        StringComparison.Ordinal);
                    Assert.False(string.IsNullOrWhiteSpace(result.RootElement.GetProperty("hint").GetString()));
                }
                var duplicateFollowup = requests[2].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                using (var result = JsonDocument.Parse(duplicateFollowup[^1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("conflict", result.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("duplicate_match", result.RootElement.GetProperty("code").GetString());
                    Assert.Equal("unique_relocation", result.RootElement.GetProperty("strategy").GetString());
                    Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(duplicateBefore))
                        .ToLowerInvariant(), result.RootElement.GetProperty("before_sha256").GetString());
                    Assert.False(result.RootElement.TryGetProperty("after_sha256", out _));
                    Assert.Contains("matches exactly once", result.RootElement.GetProperty("error").GetString(),
                        StringComparison.Ordinal);
                }
                Assert.Equal(missingBefore, await File.ReadAllBytesAsync(Path.Combine(workspace, "missing.txt")));
                Assert.Equal(duplicateBefore, await File.ReadAllBytesAsync(Path.Combine(workspace, "duplicate.txt")));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(2, executions.Length);
                Assert.All(executions, execution =>
                {
                    Assert.Equal(FileTools.EditName, execution.Command);
                    Assert.Equal("execution_failed", execution.Status);
                    Assert.Null(execution.ExitCode);
                });
                Assert.Contains("copy old_text exactly", executions[0].Error, StringComparison.Ordinal);
                Assert.Contains("matches exactly once", executions[1].Error, StringComparison.Ordinal);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ToolLoopResetsEphemeralAssistantStreamAtDurableProviderTurnBoundary()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                var releaseFirstProviderTurn = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var firstProviderTurn = ToolStream(
                    "call_1", "exec", "{\"command\":\"sleep 1\",\"background\":false}", assistantContent: "I will inspect it.");
                var firstEventEnd = firstProviderTurn.IndexOf("\n\n", StringComparison.Ordinal) + 2;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, new GatedSegmentedStream(
                        Encoding.UTF8.GetBytes(firstProviderTurn[..firstEventEnd]),
                        Encoding.UTF8.GetBytes(firstProviderTurn[firstEventEnd..]),
                        releaseFirstProviderTurn.Task))
                    : Sse(HttpStatusCode.OK, TextStream("Final answer")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                var initialReset = await subscription.Reader.ReadAsync();
                Assert.True(initialReset.Reset);

                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    broadcaster,
                    providerContextService: CreateProviderContextService());

                var firstDelta = await subscription.Reader.ReadAsync();
                Assert.Equal((1L, "I will inspect it.", false, false),
                    (firstDelta.Sequence, firstDelta.Text, firstDelta.Reset, firstDelta.Complete));

                releaseFirstProviderTurn.SetResult();
                var providerBoundary = await subscription.Reader.ReadAsync();
                Assert.Equal((0L, (string?)null, true, false),
                    (providerBoundary.Sequence, providerBoundary.Text, providerBoundary.Reset, providerBoundary.Complete));
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand(
                        "SELECT status FROM tool_executions WHERE run_id = @run_id", connection);
                    command.Parameters.AddWithValue("run_id", fixture.RunId);
                    Assert.Contains((string)(await command.ExecuteScalarAsync())!,
                        new[] { "pending", "running" });
                }

                await execution;
                var finalDelta = await subscription.Reader.ReadAsync();
                Assert.Equal((1L, "Final answer", false, false),
                    (finalDelta.Sequence, finalDelta.Text, finalDelta.Reset, finalDelta.Complete));
                Assert.False(subscription.Reader.TryRead(out _));

                using var replay = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                var replayReset = await replay.Reader.ReadAsync();
                Assert.Equal((1L, "Final answer", true, false),
                    (replayReset.Sequence, replayReset.Text, replayReset.Reset, replayReset.Complete));
                Assert.False(replay.Reader.TryRead(out _));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ToolLoopPublishesOnlySemanticDurableStateMilestones()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, ToolStream(
                        "call_1", "exec", "{\"command\":\"sleep 0.15\",\"background\":false}", 10, 2, 4,
                        assistantContent: "I will inspect it.", reasoningContent: "planning"))
                    : Sse(HttpStatusCode.OK, TextStream(
                        "Inspection complete.", 7, 3, 3, reasoningContent: "done")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                using var collectorCancellation = new CancellationTokenSource();
                var durableNotifications = 0;
                var collector = Task.Run(async () =>
                {
                    try
                    {
                        while (await subscription.DurableStateChanges.WaitToReadAsync(
                                   collectorCancellation.Token))
                        {
                            while (subscription.DurableStateChanges.TryRead(out _))
                                Interlocked.Increment(ref durableNotifications);
                        }
                    }
                    catch (OperationCanceledException) when (collectorCancellation.IsCancellationRequested)
                    {
                    }
                });

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    broadcaster,
                    providerContextService: CreateProviderContextService());
                var started = await subscription.ToolCalls.ReadAsync();
                Assert.Equal((claim.Id, "call_1", "exec"),
                    (started.RunId, started.ProviderCallId, started.Name));
                // ExecuteAsync publishes the terminal convergence notification after the
                // successful transaction, so mirror that orchestration boundary here.
                broadcaster.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);

                // Wait for the collector to drain the four expected notifications (a fixed 100 ms wait raced it under a
                // loaded suite), then keep the same 100 ms window open so an extra notification is still counted.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (Volatile.Read(ref durableNotifications) < 4 && DateTime.UtcNow < deadline)
                    await Task.Delay(10);
                await Task.Delay(100);
                collectorCancellation.Cancel();
                await collector;

                // Accepted provider turn (pending bubble), running, completed, and run terminal.
                Assert.Equal(4, durableNotifications);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ReasoningPersistsInRunSequenceButIsExcludedFromProviderFollowupContext()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "call_1", "exec", "{\"command\":\"true\",\"background\":false}",
                            reasoningContent: "private analysis", assistantContent: "I will inspect it."))
                        : Sse(HttpStatusCode.OK, TextStream(
                            "Inspection complete.", reasoningContent: "private conclusion"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var followup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.DoesNotContain(followup, message =>
                    message.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String
                    && content.GetString()!.Contains("private analysis", StringComparison.Ordinal));

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT kind, run_sequence, content
                    FROM (
                        SELECT 'reasoning' AS kind, run_sequence, content FROM reasoning_messages WHERE run_id = @run_id
                        UNION ALL
                        SELECT 'message', run_sequence, content FROM messages
                        WHERE run_id = @run_id AND role = 'assistant'
                        UNION ALL
                        SELECT 'tool', run_sequence, command FROM tool_executions WHERE run_id = @run_id
                    ) transcript
                    ORDER BY run_sequence;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var transcript = new List<(string Kind, int Sequence, string Content)>();
                while (await reader.ReadAsync())
                    transcript.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

                Assert.Equal(
                    [
                        ("reasoning", 1, "private analysis"),
                        ("message", 2, "I will inspect it."),
                        ("tool", 3, "true"),
                        ("reasoning", 4, "private conclusion"),
                        ("message", 5, "Inspection complete.")
                    ],
                    transcript);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task AssistantContentBeforeToolCallPersistsInTranscriptSequence()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "call_1", "exec", "{\"command\":\"true\",\"background\":false}", assistantContent: "I will inspect it."))
                        : Sse(HttpStatusCode.OK, TextStream("Inspection complete."));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var followupAssistant = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray()[^2];
                Assert.Equal("I will inspect it.", followupAssistant.GetProperty("content").GetString());

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT 'message', run_sequence, content
                    FROM messages
                    WHERE run_id = @run_id AND role = 'assistant'
                    UNION ALL
                    SELECT 'tool', run_sequence, command
                    FROM tool_executions
                    WHERE run_id = @run_id
                    ORDER BY run_sequence;
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                var transcript = new List<(string Kind, int Sequence, string Content)>();
                while (await reader.ReadAsync())
                    transcript.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

                Assert.Equal(
                    [("message", 1, "I will inspect it."), ("tool", 2, "true"), ("message", 3, "Inspection complete.")],
                    transcript);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCases3
    {
        [PostgreSqlFact]
        public async Task AssistantUsageDeltasIncludeToolOnlyCallsAndRemainFixed()
        {
            var fixture = await CreateFixture();
            try
            {
                var calls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(Sse(HttpStatusCode.OK,
                    ++calls switch
                    {
                        1 => ToolStream("call_1", "exec", "{\"command\":\"true\",\"background\":false}", 10, 2),
                        2 => ToolStream("call_2", "exec", "{\"command\":\"true\",\"background\":false}", 20, 3,
                            assistantContent: "First update."),
                        3 => ToolStream("call_3", "exec", "{\"command\":\"true\",\"background\":false}", 30, 7),
                        _ => TextStream("Finished.", 40, 11)
                    }))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT completion_tokens, cumulative_completion_tokens FROM messages
                    WHERE run_id = @run AND role = 'assistant' ORDER BY run_sequence;
                    """, connection);
                query.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await query.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(5, reader.GetInt64(0));
                Assert.Equal(5, reader.GetInt64(1));
                Assert.True(await reader.ReadAsync());
                Assert.Equal(18, reader.GetInt64(0));
                Assert.Equal(23, reader.GetInt64(1));
                Assert.False(await reader.ReadAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AssistantUsageDoesNotBridgeUnknownBoundariesAndPreservesZero()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using (var usage = new NpgsqlCommand("""
                    UPDATE runs SET prompt_tokens=1, completion_tokens=10, total_tokens=11 WHERE id=@run;
                    """, connection, transaction))
                {
                    usage.Parameters.AddWithValue("run", fixture.RunId);
                    await usage.ExecuteNonQueryAsync();
                }
                // Intermediate native output or a historical message lacks a usage checkpoint.
                await RunWorker.InsertNativeOutputAsync(connection, transaction, claim, 1, "Unknown boundary", false, CancellationToken.None);
                await RunWorker.InsertNativeOutputAsync(connection, transaction, claim, 2, "Known boundary", false, CancellationToken.None);
                await RunWorker.CaptureAssistantUsageAsync(connection, transaction, claim, 2, CancellationToken.None);
                await RunWorker.InsertNativeOutputAsync(connection, transaction, claim, 3, "No further generation", false, CancellationToken.None);
                await RunWorker.CaptureAssistantUsageAsync(connection, transaction, claim, 3, CancellationToken.None);
                await using var query = new NpgsqlCommand("""
                    SELECT completion_tokens, cumulative_completion_tokens FROM messages
                    WHERE run_id=@run AND role='assistant' ORDER BY run_sequence;
                    """, connection, transaction);
                query.Parameters.AddWithValue("run", fixture.RunId);
                await using (var reader = await query.ExecuteReaderAsync())
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.IsDBNull(0));
                    Assert.True(reader.IsDBNull(1));
                    Assert.True(await reader.ReadAsync());
                    Assert.True(reader.IsDBNull(0));
                    Assert.Equal(10, reader.GetInt64(1));
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(0, reader.GetInt64(0));
                    Assert.Equal(10, reader.GetInt64(1));
                    Assert.False(await reader.ReadAsync());
                }
                await transaction.CommitAsync();
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task MissingUsageOnAnyCompletedProviderCallLeavesTotalsUnknown()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"true\",\"background\":false}", 10, 2))
                    : Sse(HttpStatusCode.OK, TextStream("done")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Null(state.PromptTokens);
                Assert.Null(state.CompletionTokens);
                Assert.Null(state.TotalTokens);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task LaterProviderFailurePreservesPriorCompletedCallUsage()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, ToolStream("call_1", "exec", "{\"command\":\"true\",\"background\":false}", 10, 2))
                    : Sse(HttpStatusCode.InternalServerError, "provider failed"))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture), client, claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.OwnerUserId, claim.Id, exception.Message);

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal((10L, 2L, 12L), (state.PromptTokens, state.CompletionTokens, state.TotalTokens));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task MalformedToolArgumentsPersistAuditAndReturnErrorToProvider()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("bad_1", "exec", "{\"command\":\"   \"}"))
                        : Sse(HttpStatusCode.OK, TextStream("Malformed call handled"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var execution = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("malformed_arguments", execution.Status);
                Assert.Null(execution.Command);
                Assert.Contains("nonblank", execution.Error, StringComparison.Ordinal);
                var correctionMessages = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.Equal("assistant", correctionMessages[^2].GetProperty("role").GetString());
                Assert.Equal("bad_1", correctionMessages[^2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
                Assert.Equal("tool", correctionMessages[^1].GetProperty("role").GetString());
                Assert.Equal("bad_1", correctionMessages[^1].GetProperty("tool_call_id").GetString());
                using (var failure = JsonDocument.Parse(correctionMessages[^1].GetProperty("content").GetString()!))
                    Assert.Equal(execution.Error, failure.RootElement.GetProperty("error").GetString());
                Assert.Equal(execution.ProviderResultContent,
                    requests[1].RootElement.GetProperty("messages").EnumerateArray().Last()
                        .GetProperty("content").GetString());
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, state.AssistantCount);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlTheory]
        [InlineData("{\"command\":")]
        [InlineData("[1,{\"command\":\"never dispatch\"}]")]
        [InlineData("\"not an object\"")]
        [InlineData("null")]
        [InlineData("17")]
        [InlineData("true")]
        [InlineData("{\"command\":\"first\",\"command\":\"second\"}")]
        [InlineData("{\"command\":\"never\\u0000dispatch\"}")]
        public async Task InvalidToolDocumentsReplayAsObjectsWithOriginalProvenanceWithoutChangingDurableAudit(string receivedArguments)
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = _ => throw new InvalidOperationException("Invalid arguments dispatched a command.")
                };
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    if (requests.Count > 1)
                        _ = AssertInvalidToolReplay(requests[^1], "invalid_replay", receivedArguments);
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("invalid_replay", ExecTool.Name, receivedArguments))
                        : Sse(HttpStatusCode.OK, TextStream("Invalid call safely corrected."));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(2, requests.Count);
                Assert.Equal(0, runtime.CallCount);
                var audit = Assert.Single(await ReadToolReplayAuditAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("invalid_replay", audit.CallId);
                Assert.Equal(receivedArguments, audit.Arguments);
                Assert.Equal("malformed_arguments", audit.Status);
                Assert.Null(audit.Command);
                Assert.Equal(audit.Result, AssertInvalidToolReplay(requests[1], audit.CallId, receivedArguments));
                using (var storedResult = JsonDocument.Parse(audit.Result))
                {
                    Assert.False(storedResult.RootElement.TryGetProperty("harnessReplay", out _));
                    Assert.False(string.IsNullOrWhiteSpace(storedResult.RootElement.GetProperty("error").GetString()));
                }
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);

                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(3, requests.Count);
                Assert.Equal(0, runtime.CallCount);
                Assert.Equal(audit.Result, AssertInvalidToolReplay(requests[2], audit.CallId, receivedArguments));
                Assert.Equal(audit, Assert.Single(await ReadToolReplayAuditAsync(fixture.ConnectionString, fixture.RunId)));
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, continuedId));
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, continuedId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task MixedFailedToolReplayPreservesGroupOrderValidObjectsAndByteExactResultsAcrossNewRuns()
        {
            var fixture = await CreateFixture();
            try
            {
                const string invalidJson = "{\"command\":\"unfinished\",";
                const string invalidNonobject = "[\"not executable\"]";
                const string validArguments = " \n{ \"path\": \"replay-valid.txt\" }\n ";
                const string schemaInvalidObject = "{\"command\":\"   \"}";
                var ids = new[] { "mixed_bad_json", "mixed_valid", "mixed_nonobject", "mixed_schema_error" };
                var rawArguments = new[] { invalidJson, validArguments, invalidNonobject, schemaInvalidObject };
                var calls = ids.Select((id, index) => new
                {
                    index,
                    id,
                    type = "function",
                    function = new { name = index == 1 ? FileTools.ReadName : ExecTool.Name, arguments = rawArguments[index] }
                }).ToArray();
                var workspace = Workspace(fixture);
                await File.WriteAllTextAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "replay-valid.txt"), "Valid sibling content\n");
                var runtime = new RecordingExecRuntime(workspace)
                { ExecutionOverride = _ => throw new InvalidOperationException("A malformed sibling dispatched a command.") };
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    if (requests.Count > 1)
                    {
                        _ = AssertInvalidToolReplay(requests[^1], ids[0], invalidJson);
                        _ = AssertInvalidToolReplay(requests[^1], ids[2], invalidNonobject);
                        Assert.Equal(validArguments, ReplayCall(requests[^1], ids[1]).GetProperty("function").GetProperty("arguments").GetString());
                        Assert.Equal(schemaInvalidObject, ReplayCall(requests[^1], ids[3]).GetProperty("function").GetProperty("arguments").GetString());
                    }
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Mixed call group safely corrected."));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(2, requests.Count);
                Assert.Equal(0, runtime.CallCount);
                var audit = await ReadToolReplayAuditAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(ids, audit.Select(row => row.CallId));
                Assert.Equal(rawArguments, audit.Select(row => row.Arguments));
                Assert.Equal(new[] { "malformed_arguments", "succeeded", "malformed_arguments", "malformed_arguments" }, audit.Select(row => row.Status));
                Assert.Single(audit.Select(row => row.TurnId).Distinct());
                Assert.Equal(new[] { 1, 2, 3, 4 }, audit.Select(row => row.Sequence));
                Assert.All(audit.Where(row => row.Status == "malformed_arguments"), row => Assert.Null(row.Command));
                Assert.Equal(FileTools.ReadName, audit[1].Command);
                using (var validResult = JsonDocument.Parse(audit[1].Result))
                {
                    Assert.Equal("success", validResult.RootElement.GetProperty("outcome").GetString());
                    Assert.Equal("Valid sibling content\n", validResult.RootElement.GetProperty("content").GetString());
                }

                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(3, requests.Count);
                Assert.Equal(0, runtime.CallCount);
                foreach (var request in requests.Skip(1))
                {
                    var group = ReplayGroup(request, ids[0]);
                    Assert.Equal(ids, group.GetProperty("tool_calls").EnumerateArray().Select(call => call.GetProperty("id").GetString()));
                    var results = request.GetProperty("messages").EnumerateArray()
                        .Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
                    Assert.Equal(ids, results.Select(result => result.GetProperty("tool_call_id").GetString()));
                    Assert.Equal(audit[0].Result, AssertInvalidToolReplay(request, ids[0], invalidJson));
                    Assert.Equal(audit[2].Result, AssertInvalidToolReplay(request, ids[2], invalidNonobject));
                    Assert.Equal(audit[1].Result, results[1].GetProperty("content").GetString());
                    Assert.Equal(audit[3].Result, results[3].GetProperty("content").GetString());
                    using var unchangedSchemaFailure = JsonDocument.Parse(results[3].GetProperty("content").GetString()!);
                    Assert.False(unchangedSchemaFailure.RootElement.TryGetProperty("harnessReplay", out _));
                    Assert.Contains("nonblank", unchangedSchemaFailure.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                }
                Assert.Equal(audit, await ReadToolReplayAuditAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, continuedId));
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, continuedId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AskUserCompletesDeterministicallyWithoutAnotherProviderTurn()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "ask_1",
                            AskUserTool.Name,
                            """
                            {"prompt":"Where should this deploy?","choices":[{"label":"Staging"},{"label":"Production"}],"allow_custom_response":true}
                            """, 20, 10, assistantContent: "I need a deployment target."))
                        : throw new InvalidOperationException(
                            "ask_user made an unnecessary follow-up provider request."))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(1, providerCalls);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var query = new NpgsqlCommand("""
                        SELECT completion_tokens FROM messages
                        WHERE run_id=@run AND role='assistant' ORDER BY run_sequence;
                        """, connection);
                    query.Parameters.AddWithValue("run", fixture.RunId);
                    await using var reader = await query.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(10, reader.GetInt64(0));
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(0, reader.GetInt64(0));
                    Assert.False(await reader.ReadAsync());
                }

                var execution = Assert.Single(
                    await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(AskUserTool.Name, execution.Command);
                Assert.Equal("succeeded", execution.Status);
                Assert.Equal("", execution.Stdout);
                Assert.Equal("", execution.Stderr);
                using var result = JsonDocument.Parse(execution.ProviderResultContent!);
                Assert.Equal("awaiting_user", result.RootElement.GetProperty("status").GetString());
                Assert.False(result.RootElement.TryGetProperty("question", out _));

                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(
                    "Where should this deploy?\n\n" +
                    "1. Staging\n" +
                    "2. Production\n\n" +
                    "Answer with one number, or in your own words.",
                    state.Messages[^1]);
                Assert.NotNull(
                    await ReadPendingQuestionId(fixture.ConnectionString, fixture.ConversationId));
                Assert.Equal("needs_input", await ReadRunNotificationKind(
                    fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task YieldUntilDurablySchedulesAndEndsWithoutAnotherProviderTurn()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                var now = new DateTimeOffset(2026, 9, 2, 12, 0, 0, TimeSpan.Zero);
                using var wakeSignal = new ConversationWakeSignal();
                var wakeStore = new ConversationWakeStore(
                    PostgresTestSupport.Configuration(
                        fixture.ConnectionString, "unused", "unused"),
                    wakeSignal);
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolStream(
                            "yield_1",
                            YieldUntilTool.Name,
                            """{"delay_seconds":90,"reason":"Check the rollout health."}"""))
                        : throw new InvalidOperationException(
                            "yield_until made an unnecessary follow-up provider request."))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    timeProvider: new StaticTimeProvider(now),
                    conversationWakeStore: wakeStore);

                Assert.Equal(1, providerCalls);
                var execution = Assert.Single(
                    await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(YieldUntilTool.Name, execution.Command);
                Assert.Equal("succeeded", execution.Status);
                using var result = JsonDocument.Parse(execution.ProviderResultContent!);
                Assert.Equal("scheduled", result.RootElement.GetProperty("status").GetString());
                Assert.Equal("2026-09-02T12:01:30.000Z",
                    result.RootElement.GetProperty("wake_at_utc").GetString());

                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(
                    // In the instance zone of this host (the format is YieldUntilToolTests's).
                    YieldUntilTool.AssistantContent(new DateTime(2026, 9, 2, 12, 1, 30, DateTimeKind.Utc), "Check the rollout health.", InstanceTimeZone.Current),
                    state.Messages[^1]);

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT kind, wake_at, delivered_at, content
                    FROM conversation_wakes
                    WHERE source_id=(
                        SELECT id FROM tool_executions
                        WHERE run_id=@run_id AND command='yield_until');
                    """, connection);
                command.Parameters.AddWithValue("run_id", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal("timer", reader.GetString(0));
                Assert.Equal(now.UtcDateTime.AddSeconds(90), reader.GetDateTime(1));
                Assert.True(reader.IsDBNull(2));
                Assert.Contains("Check the rollout health.", reader.GetString(3),
                    StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task AskUserMustBeTheFinalDeferredToolCallBeforeItCanEndTheRun()
        {
            var fixture = await CreateFixture();
            try
            {
                var calls = new object[]
                {
                    new
                    {
                        index = 0,
                        id = "ask_not_terminal",
                        type = "function",
                        function = new
                        {
                            name = AskUserTool.Name,
                            arguments =
                                "{\"prompt\":\"Choose a target.\",\"choices\":[{\"label\":\"Staging\"},{\"label\":\"Production\"}]}"
                        }
                    },
                    ExecCall(1, "exec_after_ask", "true")
                };
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Recovered after the invalid ordering.")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(2, providerCalls);
                var executions = await ReadToolExecutions(
                    fixture.ConnectionString, fixture.RunId);
                Assert.Equal(2, executions.Length);
                Assert.Equal("malformed_arguments", executions[0].Status);
                Assert.Contains("must be the final tool call", executions[0].Error);
                Assert.Equal("succeeded", executions[1].Status);
                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal("Recovered after the invalid ordering.", state.Messages[^1]);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineAskUserAcceptsAnEmptyProviderTailAndPersistsCoreQuestion()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var providerCalls = 0;
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    providerCalls++;
                    var result = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall(
                            "inline_ask_1",
                            AskUserTool.Name,
                            """
                            {"prompt":"Choose a release lane.","choices":[{"label":"Canary"},{"label":"Stable"}]}
                            """),
                        []), cancellationToken);
                    Assert.True(result.Success);
                    using var content = JsonDocument.Parse(result.Content);
                    Assert.Equal("awaiting_user",
                        content.RootElement.GetProperty("status").GetString());
                    return new HarnessTurnResult(
                        "thread-inline-ask", "turn-inline-ask", null, null, [],
                        new HarnessTurnUsage(null, null, null),
                        HarnessFinishReason.Completed, []);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException(
                        "Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation
                        | ProviderCapabilities.InlineToolExecution);

                Assert.Equal(1, providerCalls);
                var execution = Assert.Single(
                    await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(AskUserTool.Name, execution.Command);
                Assert.Equal("succeeded", execution.Status);
                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(
                    "Choose a release lane.\n\n" +
                    "1. Canary\n" +
                    "2. Stable\n\n" +
                    "Answer with one number, or in your own words.",
                    state.Messages[^1]);
                Assert.NotNull(
                    await ReadPendingQuestionId(fixture.ConnectionString, fixture.ConversationId));
                Assert.Equal("needs_input", await ReadRunNotificationKind(
                    fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task InlineYieldUntilAcceptsAnEmptyProviderTailAndPersistsWake()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var now = new DateTimeOffset(2026, 9, 2, 14, 0, 0, TimeSpan.Zero);
                using var wakeSignal = new ConversationWakeSignal();
                var wakeStore = new ConversationWakeStore(
                    PostgresTestSupport.Configuration(
                        fixture.ConnectionString, "unused", "unused"),
                    wakeSignal);
                var providerCalls = 0;
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    providerCalls++;
                    var result = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall(
                            "inline_yield_1",
                            YieldUntilTool.Name,
                            """{"wake_at_utc":"2026-09-02T14:05:00Z","reason":"Recheck the canary."}"""),
                        []), cancellationToken);
                    Assert.True(result.Success);
                    using var content = JsonDocument.Parse(result.Content);
                    Assert.Equal("scheduled", content.RootElement.GetProperty("status").GetString());
                    return new HarnessTurnResult(
                        "thread-inline-yield", "turn-inline-yield", null, null, [],
                        new HarnessTurnUsage(null, null, null),
                        HarnessFinishReason.Completed, []);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    null,
                    Workspace(fixture),
                    null,
                    claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation
                        | ProviderCapabilities.InlineToolExecution,
                    timeProvider: new StaticTimeProvider(now),
                    conversationWakeStore: wakeStore);

                Assert.Equal(1, providerCalls);
                var state = await ReadState(
                    fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(
                    // In the instance zone of this host (the format is YieldUntilToolTests's).
                    YieldUntilTool.AssistantContent(new DateTime(2026, 9, 2, 14, 5, 0, DateTimeKind.Utc), "Recheck the canary.", InstanceTimeZone.Current),
                    state.Messages[^1]);
                var execution = Assert.Single(
                    await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(YieldUntilTool.Name, execution.Command);
                Assert.Equal("succeeded", execution.Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MalformedMemoryToolArgumentsPersistAuditAndReturnErrorToProvider()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK,
                        ToolStream("bad_memory", MemoryTools.SearchName, "{\"query\":\"   \",\"limit\":5}"))
                    : Sse(HttpStatusCode.OK, TextStream("Malformed memory call handled")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                var execution = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("malformed_arguments", execution.Status);
                Assert.Null(execution.Command);
                Assert.Contains("query", execution.Error, StringComparison.Ordinal);
                Assert.Equal("succeeded",
                    (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MalformedFirstCallIsDurablyNotifiedBeforeBlockedSequentialSiblingCompletes()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var releasePath = Path.Combine(workspace, "release-sibling");
                var calls = new[]
                {
                    new
                    {
                        index = 0,
                        id = "bad_batch",
                        type = "function",
                        function = new { name = "exec", arguments = "{\"command\":\"   \"}" }
                    },
                    new
                    {
                        index = 1,
                        id = "good_batch",
                        type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = $"while [ ! -f {JsonSerializer.Serialize(releasePath)} ]; do sleep 0.02; done; printf survived",
                                background = false
                            })
                        }
                    }
                };
                var firstTurn = "data: " + JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = calls }, finish_reason = (string?)null } }
                }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
                  + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, firstTurn)
                        : Sse(HttpStatusCode.OK, TextStream("Batch handled"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                _ = await subscription.Reader.ReadAsync();
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim, broadcaster,
                    providerContextService: CreateProviderContextService());

                ToolState[] visibleExecutions;
                using (var visibilityTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    while (true)
                    {
                        await subscription.DurableStateChanges.ReadAsync(visibilityTimeout.Token);
                        visibleExecutions = await ReadToolExecutions(
                            fixture.ConnectionString, fixture.RunId);
                        if (visibleExecutions.Length == 2
                            && visibleExecutions[0].Status == "malformed_arguments"
                            && visibleExecutions[1].Status == "running")
                            break;
                    }
                }
                Assert.False(execution.IsCompleted);
                Assert.Equal(new[] { "bad_batch", "good_batch" },
                    visibleExecutions.Select(item => item.ProviderCallId));
                Assert.False(string.IsNullOrWhiteSpace(visibleExecutions[0].ProviderResultContent));
                Assert.Null(visibleExecutions[1].ProviderResultContent);

                await File.WriteAllTextAsync(releasePath, "release");
                await execution;

                Assert.Equal(new[] { "bad_batch", "good_batch" }, ToolResultIds(requests[1]));
                var results = requests[1].RootElement.GetProperty("messages").EnumerateArray()
                    .Where(message => message.GetProperty("role").GetString() == "tool").ToArray();
                Assert.Equal(2, results.Length);
                Assert.Equal(new[] { "bad_batch", "good_batch" },
                    results.Select(result => result.GetProperty("tool_call_id").GetString()));
                using (var malformed = JsonDocument.Parse(results[0].GetProperty("content").GetString()!))
                    Assert.Contains("nonblank", malformed.RootElement.GetProperty("error").GetString(),
                        StringComparison.Ordinal);
                using (var successful = JsonDocument.Parse(results[1].GetProperty("content").GetString()!))
                {
                    Assert.Equal("succeeded", successful.RootElement.GetProperty("status").GetString());
                    Assert.Equal("survived", successful.RootElement.GetProperty("stdout").GetString());
                }

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "malformed_arguments", "succeeded" },
                    executions.Select(execution => execution.Status));
                Assert.Equal(new[] { 1, 2 }, executions.Select(execution => execution.Sequence));
                Assert.Equal("succeeded",
                    (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        private const string WordsOnlyNote = "Search by meaning is temporarily unavailable: the embedding service is unreachable or busy. " +
            "Everything was searched by words only: try other words before concluding that nothing is known.";

        [PostgreSqlFact]
        public async Task MemorySearchAndGetHideStorageTopologyBehindNeutralResults()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreateFixtureWithInstanceEmbeddings(schema);
            try
            {
                var wikiStore = new MemoryWikiStore(fixture.ConnectionString);
                var page = await wikiStore.UpsertAsync(
                    fixture.UserId, fixture.AgentId, "preferences/editor", "Editor",
                    "The alpha editor preference is modal editing.");
                var queue = new MemoryEditQueue(fixture.ConnectionString);
                await queue.EnqueueAsync(
                    fixture.UserId, fixture.AgentId,
                    MemoryEditAction.Remember, "The alpha shell preference is strict error handling.");
                // Said in another conversation; in this one, before a compaction and after it.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var said = new NpgsqlCommand("""
                        INSERT INTO conversations (id, owner_user_id, agent_id, title) VALUES (gen_random_uuid(), @owner, @agent, 'Terminal');
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                        SELECT gen_random_uuid(), @owner, id, 'user', 'The alpha terminal preference is a dark theme.', '2025-12-31T12:00:00Z'
                        FROM conversations WHERE agent_id=@agent AND title='Terminal';
                        UPDATE messages SET content='The alpha font preference is large.' WHERE conversation_id=@conversation AND content='First user';
                        INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at)
                        VALUES (gen_random_uuid(), @owner, @conversation, 'user', 'The alpha colour preference is visible above.', '2026-01-01T00:00:02.5Z');
                        UPDATE messages SET content='What are my alpha preferences?' WHERE conversation_id=@conversation AND content='Second user';
                        WITH compaction AS (
                            INSERT INTO conversation_compactions (id, owner_user_id, conversation_id, status, cutoff_kind, cutoff_source_id, cutoff_created_at,
                                source_unit_count, source_rendered_tokens, source_digest, output_rendered_tokens, context_tokens_before, context_tokens_after,
                                context_maximum_tokens, context_usage_unit, model, content, recent_content, completed_at, provider_id, provider_name,
                                provider_type, provider_base_url, provider_model, provider_request_timeout_seconds, provider_configuration)
                            SELECT gen_random_uuid(), @owner, @conversation, 'succeeded', 'ordinary_turn', m.id, clock_timestamp(), 1, 20, repeat('b', 64),
                                100, 180, 120, 200, 'tokens', 'summary-model', 'Summary of the earlier work.', '', clock_timestamp(),
                                p.id, p.name, p.type, p.base_url, 'summary-model', p.request_timeout_seconds, p.configuration
                            FROM messages m CROSS JOIN (SELECT * FROM providers LIMIT 1) p
                            WHERE m.conversation_id=@conversation AND m.content='Earlier assistant' RETURNING id)
                        UPDATE execution_scopes SET active_compaction_id=(SELECT id FROM compaction) WHERE conversation_id=@conversation AND kind='ordinary';
                        """, connection);
                    said.Parameters.AddWithValue("owner", fixture.UserId);
                    said.Parameters.AddWithValue("agent", fixture.AgentId);
                    said.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    await said.ExecuteNonQueryAsync();
                }
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK,
                        ToolStream("memory_search_neutral", MemoryTools.SearchName,
                            "{\"query\":\"please recall alpha preferences\"}")),
                    2 => Sse(HttpStatusCode.OK,
                        ToolStream("memory_get_neutral", MemoryTools.GetName,
                            JsonSerializer.Serialize(new { id = MemoryTools.StableId(page.Id) }))),
                    3 => Sse(HttpStatusCode.OK,
                        ToolStream("memory_list_neutral", MemoryTools.ListName, "{\"limit\":3}")),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture, failEmbeddings: true),
                    memoryWikiStore: wikiStore,
                    memoryEditQueue: queue);

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                using var search = JsonDocument.Parse(executions[0].ProviderResultContent!);
                var results = search.RootElement.GetProperty("results").EnumerateArray().ToArray();
                // A saved memory says when it was last changed; a message says when, by whom and in which conversation it was
                // written, so that the model can tell the two apart and weigh them. What
                // stays hidden: which table or index a hit comes from, scores, and curation's internal states.
                Assert.Equal(4, results.Length);
                Assert.All(results, result =>
                {
                    Assert.StartsWith("memory:", result.GetProperty("id").GetString(),
                        StringComparison.Ordinal);
                    Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("snippet").GetString()));
                    string[] fields = result.TryGetProperty("from", out _) ? ["id", "when", "from", "conversation", "snippet"] : ["id", "updated", "snippet"];
                    Assert.Equal(fields, result.EnumerateObject().Select(property => property.Name));
                });
                Assert.Equal(2, results.Count(result => result.TryGetProperty("updated", out _)));
                Assert.Contains(results, result => result.GetProperty("id").GetString()
                    == MemoryTools.StableId(page.Id));
                // The message a summary replaced is found; the one after it and the question itself are in the model's context.
                Assert.Equal([("Terminal", "The alpha terminal preference is a dark theme."), ("this conversation", "The alpha font preference is large.")],
                    results.Where(result => result.TryGetProperty("from", out _))
                        .Select(result => (result.GetProperty("conversation").GetString()!, result.GetProperty("snippet").GetString()!))
                        .OrderBy(result => result.Item1, StringComparer.Ordinal));
                // Without the embedding provider the search went by words; say so rather than
                // presenting that as complete recall.
                Assert.Equal(WordsOnlyNote, search.RootElement.GetProperty("note").GetString());

                using var get = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.True(get.RootElement.GetProperty("found").GetBoolean());
                var memory = get.RootElement.GetProperty("memory");
                Assert.Equal(MemoryTools.StableId(page.Id), memory.GetProperty("id").GetString());
                Assert.Equal("The alpha editor preference is modal editing.",
                    memory.GetProperty("content").GetString());
                // The neutral contract (22efd2d2 "Unify agent memory contract", docs/memory.md): memory:<uuid> references,
                // content and receipts, with no database tier or index internals. A curated memory's title and path are
                // within it: they are the header its search snippet already shows and what the owner sees in the Wiki,
                // and they name no tier (no source kind appears; curation_status already tells curated from pending).
                Assert.Equal(["id", "title", "path", "updated", "content"], memory.EnumerateObject().Select(property => property.Name));
                Assert.False(string.IsNullOrWhiteSpace(memory.GetProperty("title").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(memory.GetProperty("path").GetString()));
                Assert.DoesNotContain(get.RootElement.EnumerateObject().Concat(memory.EnumerateObject()),
                    property => property.Name is "source" or "tier" or "kind" or "table");
                using var list = JsonDocument.Parse(executions[2].ProviderResultContent!);
                var recent = list.RootElement.GetProperty("memories").EnumerateArray().ToArray();
                Assert.Equal(2, recent.Length);
                Assert.Contains(recent, item => item.GetProperty("curation_status").GetString() == "pending");
                Assert.Contains(recent, item => item.GetProperty("curation_status").GetString() == "curated");
                // The curated page is listed with its title and path; a memory awaiting curation has neither.
                Assert.All(recent, item => Assert.Equal(item.GetProperty("curation_status").GetString() == "curated",
                    item.TryGetProperty("title", out _) && item.TryGetProperty("path", out _)));
                Assert.DoesNotContain("wiki", executions[0].ProviderResultContent!,
                    StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("candidate", executions[0].ProviderResultContent!,
                    StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("source", executions[0].ProviderResultContent!,
                    StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A hung (not yet outage-tracked) embedding server held memory_search's Wiki results until the provider timeout: the
        // query embedding is bounded, the Wiki is searched lexically and the note says recall was narrowed (R9).
        [PostgreSqlFact]
        public async Task MemorySearchBoundsAHungQueryEmbeddingAndStillReturnsTheWiki()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreateFixtureWithInstanceEmbeddings(schema);
            try
            {
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var slow = new NpgsqlCommand(
                        "UPDATE providers SET request_timeout_seconds = 120 WHERE id = (SELECT default_embedding_provider_id FROM provider_defaults WHERE owner_user_id IS NULL)",
                        connection);
                    Assert.Equal(1, await slow.ExecuteNonQueryAsync());
                }
                var page = await new MemoryWikiStore(fixture.ConnectionString).UpsertAsync(
                    fixture.UserId, fixture.AgentId, "preferences/editor", "Editor", "The alpha editor preference is modal editing.");
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("memory_search_hung", MemoryTools.SearchName,
                        "{\"query\":\"alpha editor preference\",\"limit\":3}")),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture, hangEmbeddings: true),
                    memoryWikiStore: new MemoryWikiStore(fixture.ConnectionString),
                    memoryEditQueue: new MemoryEditQueue(fixture.ConnectionString));
                Assert.InRange(watch.Elapsed, MemoryTools.SearchEmbeddingBudget, MemoryTools.SearchEmbeddingBudget + TimeSpan.FromSeconds(20));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                using var search = JsonDocument.Parse(executions[0].ProviderResultContent!);
                Assert.Equal(MemoryTools.StableId(page.Id),
                    Assert.Single(search.RootElement.GetProperty("results").EnumerateArray()).GetProperty("id").GetString());
                Assert.Equal($"{WordsOnlyNote} {MemoryRecallTool.InContextNote}", search.RootElement.GetProperty("note").GetString());
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Production memory_search failed outright when the embedding provider was unavailable
        // and nothing saved matched, and read failures told the model a write may have
        // happened. Recall degrades explicitly, bare memory UUIDs resolve with a canonical
        // note, and a failed read says that nothing changed.
        [PostgreSqlFact]
        public async Task ReadOnlyMemoryToolsDegradeExplicitlyAndNeverImplyAWrite()
        {
            var fixture = await CreateFixture();
            try
            {
                var page = await new MemoryWikiStore(fixture.ConnectionString).UpsertAsync(
                    fixture.UserId, fixture.AgentId, "preferences/shell", "Shell", "Strict error handling.");
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("search_unavailable", MemoryTools.SearchName,
                        "{\"query\":\"unmatched zeta\"}")),
                    2 => Sse(HttpStatusCode.OK, ToolStream("get_bare", MemoryTools.GetName,
                        JsonSerializer.Serialize(new { id = page.Id.ToString("D") }))),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture, failEmbeddings: true),
                    memoryWikiStore: new MemoryWikiStore(fixture.ConnectionString));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.All(executions, execution => Assert.Equal("succeeded", execution.Status));
                using var search = JsonDocument.Parse(executions[0].ProviderResultContent!);
                Assert.Empty(search.RootElement.GetProperty("results").EnumerateArray());
                Assert.Equal("Search by meaning is unavailable: no usable embedding provider is configured (the owner can set one in Settings). " +
                    $"Everything was searched by words only: try other words before concluding that nothing is known. {MemoryRecallTool.InContextNote}",
                    search.RootElement.GetProperty("note").GetString());
                using var get = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.True(get.RootElement.GetProperty("found").GetBoolean());
                Assert.Equal(MemoryTools.StableId(page.Id),
                    get.RootElement.GetProperty("memory").GetProperty("id").GetString());
                Assert.Equal($"Interpreted id as {MemoryTools.StableId(page.Id)}; pass ids in that form.",
                    get.RootElement.GetProperty("note").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }

            fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("search_storage", MemoryTools.SearchName, "{\"query\":\"alpha\"}")),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture),
                    memoryWikiStore: new MemoryWikiStore(
                        "Host=127.0.0.1;Port=1;Database=unavailable;Username=unavailable;Password=unavailable;Timeout=1"));

                var failed = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("execution_failed", failed.Status);
                Assert.Equal("memory_search could not read memory right now; nothing was changed. Retry once later, " +
                    "or continue without recalled memory and say that recall was unavailable.", failed.Error);
                Assert.DoesNotContain("write", failed.ProviderResultContent!, StringComparison.OrdinalIgnoreCase);
                // A tool that is not exec fails with a status and an error, not an exec result's stdout and exit code.
                using var failure = JsonDocument.Parse(failed.ProviderResultContent!);
                Assert.Equal(["status", "error"], failure.RootElement.EnumerateObject().Select(property => property.Name));
                Assert.Equal("execution_failed", failure.RootElement.GetProperty("status").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task SuccessfulMemoryToolsPersistResultsInProviderAndRunSequenceOrder()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreateFixtureWithInstanceEmbeddings(schema);
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
                {
                    1 => Sse(HttpStatusCode.OK,
                        ToolStream("memory_search_1", MemoryTools.SearchName, "{\"query\":\"alpha\",\"limit\":3}")),
                    2 => Sse(HttpStatusCode.OK,
                        ToolStream("memory_get_1", MemoryTools.GetName,
                            $"{{\"id\":\"memory:{Guid.NewGuid():D}\"}}")),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture),
                    memoryWikiStore: new MemoryWikiStore(fixture.ConnectionString));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { 1, 2 }, executions.Select(execution => execution.Sequence));
                Assert.Equal(new[] { 1, 2 }, executions.Select(execution => execution.RunSequence));
                Assert.Equal(new[] { MemoryTools.SearchName, MemoryTools.GetName },
                    executions.Select(execution => execution.Command));
                Assert.All(executions, execution =>
                {
                    Assert.Equal("succeeded", execution.Status);
                    Assert.Equal("", execution.Stdout);
                    Assert.Equal("", execution.Stderr);
                });
                // The fixture's two earlier messages have queued index jobs; the run's own
                // prompt is already in context and is not counted.
                Assert.Equal(
                    "{\"results\":[],\"note\":\"2 conversation messages are still being indexed and are not searchable yet; " +
                    "retry later if older conversation details may matter. " + MemoryRecallTool.InContextNote + "\"}",
                    executions[0].ProviderResultContent);
                Assert.Equal("{\"found\":false}", executions[1].ProviderResultContent);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MemoryToolResultIsReconstructedByteExactlyAfterContextReload()
        {
            await using var schema = new PrivatePostgresSchema();
            var fixture = await CreateFixtureWithInstanceEmbeddings(schema);
            try
            {
                // The fixture's two earlier messages are queued for indexing; that coverage
                // note is part of the durable receipt and must survive reload byte-exactly.
                const string expectedResult = "{\"results\":[],\"note\":\"2 conversation messages are still being " +
                    "indexed and are not searchable yet; retry later if older conversation details may matter. " + MemoryRecallTool.InContextNote + "\"}";
                var requests = new List<JsonDocument>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK,
                            ToolStream("memory_search_restart", MemoryTools.SearchName,
                                "{\"query\":\"alpha\",\"limit\":3}"))
                        : Sse(HttpStatusCode.OK, TextStream("done"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryStore: CreateMemoryStore(fixture),
                    memoryWikiStore: new MemoryWikiStore(fixture.ConnectionString));

                var liveFollowup = requests[1].RootElement.GetProperty("messages").EnumerateArray().ToArray();
                var liveToolResult = liveFollowup[^1];
                Assert.Equal(expectedResult, liveToolResult.GetProperty("content").GetString());

                var restartedRunId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT provider_result_content
                        FROM tool_executions
                        WHERE run_id = @run_id;

                        INSERT INTO runs (id, owner_user_id, conversation_id, status)
                        VALUES (@restarted_run_id, @owner_user_id, @conversation_id, 'queued');
                        INSERT INTO messages (
                            id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                        VALUES (
                            @message_id, @owner_user_id, @conversation_id,
                            @restarted_run_id, 0, 'user', 'after restart');
                        """, connection);
                    command.Parameters.AddWithValue("run_id", fixture.RunId);
                    command.Parameters.AddWithValue("restarted_run_id", restartedRunId);
                    command.Parameters.AddWithValue("owner_user_id", fixture.UserId);
                    command.Parameters.AddWithValue("conversation_id", fixture.ConversationId);
                    command.Parameters.AddWithValue("message_id", Guid.NewGuid());
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(expectedResult, reader.GetString(0));
                }

                JsonDocument? restartedRequest = null;
                using (var restartedClient = new HttpClient(new StubHandler(async request =>
                       {
                           restartedRequest = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                           return Sse(HttpStatusCode.OK, TextStream("continued"));
                       })))
                {
                    var restartedClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    Assert.Equal(restartedRunId, restartedClaim.Id);
                    await ExecuteClaimedRunAsync(
                            fixture.ConnectionString,
                            new LlamaCppSettings(
                                new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                            Workspace(fixture), restartedClient, restartedClaim,
                            providerContextService: CreateProviderContextService());
                }

                Assert.NotNull(restartedRequest);
                var reconstructedResult = Assert.Single(
                    restartedRequest.RootElement.GetProperty("messages").EnumerateArray(),
                    message => message.GetProperty("role").GetString() == "tool");
                Assert.Equal("memory_search_restart",
                    reconstructedResult.GetProperty("tool_call_id").GetString());
                Assert.Equal(expectedResult, reconstructedResult.GetProperty("content").GetString());

                restartedRequest.Dispose();
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MemoryGetReturnsCompletedReceiptWithoutResurrectingCuratedContent()
        {
            var fixture = await CreateFixture();
            try
            {
                var queue = new MemoryEditQueue(fixture.ConnectionString);
                var saved = await queue.EnqueueAsync(fixture.UserId, fixture.AgentId,
                    MemoryEditAction.Remember, "obsolete original content");
                var claimed = await queue.ClaimBatchAsync(10);
                Assert.Equal(saved.Id, Assert.Single(claimed).Id);
                Assert.True(await queue.ApplyAndCompleteAsync(claimed, [], [], [], []));
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("get_curated_receipt", MemoryTools.GetName,
                            JsonSerializer.Serialize(new { id = MemoryTools.StableId(saved.Id) })))
                        : Sse(HttpStatusCode.OK, TextStream("done")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(), memoryEditQueue: queue);
                var execution = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("succeeded", execution.Status);
                using var result = JsonDocument.Parse(execution.ProviderResultContent!);
                Assert.True(result.RootElement.GetProperty("found").GetBoolean());
                Assert.False(result.RootElement.TryGetProperty("memory", out _));
                var receipt = result.RootElement.GetProperty("receipt");
                Assert.Equal(MemoryTools.StableId(saved.Id), receipt.GetProperty("id").GetString());
                Assert.Equal("remember", receipt.GetProperty("action").GetString());
                Assert.Equal("curated", receipt.GetProperty("curation_status").GetString());
                Assert.False(receipt.GetProperty("recall_suppressed").GetBoolean());
                Assert.DoesNotContain("obsolete original content", execution.ProviderResultContent!);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MemoryEditQueuesDurablyWithoutSynchronousWikiMutation()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    providerCalls++;
                    if (providerCalls == 1)
                        return Sse(HttpStatusCode.OK,
                            ToolStream("memory_edit_1", MemoryTools.EditName,
                                "{\"action\":\"remember\",\"content\":\" stable preference \"}"));
                    if (providerCalls == 2)
                    {
                        await using var lookup = new NpgsqlConnection(fixture.ConnectionString);
                        await lookup.OpenAsync();
                        await using var command = new NpgsqlCommand(
                            "SELECT id FROM memory_write_candidates WHERE owner_user_id=@owner AND agent_id=@agent;",
                            lookup);
                        command.Parameters.AddWithValue("owner", fixture.UserId);
                        command.Parameters.AddWithValue("agent", fixture.AgentId);
                        var candidateId = (Guid)(await command.ExecuteScalarAsync())!;
                        return Sse(HttpStatusCode.OK,
                            ToolStream("memory_get_candidate_1", MemoryTools.GetName,
                                JsonSerializer.Serialize(new
                                {
                                    id = MemoryTools.StableId(candidateId)
                                })));
                    }
                    return Sse(HttpStatusCode.OK, TextStream("done"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    memoryEditQueue: new MemoryEditQueue(fixture.ConnectionString));

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(2, executions.Length);
                var execution = executions[0];
                Assert.Equal(MemoryTools.EditName, execution.Command);
                Assert.Equal("succeeded", execution.Status);
                Assert.Equal("", execution.Stdout);
                Assert.Equal("", execution.Stderr);
                Assert.False(string.IsNullOrWhiteSpace(execution.ProviderResultContent));
                using var providerResult = JsonDocument.Parse(execution.ProviderResultContent);
                Assert.True(providerResult.RootElement.GetProperty("queued").GetBoolean());
                Assert.True(providerResult.RootElement.GetProperty("saved").GetBoolean());
                Assert.True(providerResult.RootElement.GetProperty("searchable_now").GetBoolean());
                Assert.Equal("pending", providerResult.RootElement.GetProperty("curation_status").GetString());
                var candidateReference = providerResult.RootElement.GetProperty("id").GetString()!;
                var candidateId = Guid.Parse(candidateReference["memory:".Length..]);
                // queued, action, saved, searchable_now, curation_status, id, note: the receipt names what was queued.
                Assert.Equal("remember", providerResult.RootElement.GetProperty("action").GetString());
                Assert.Equal(7, providerResult.RootElement.EnumerateObject().Count());
                using var receiptResult = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.True(receiptResult.RootElement.GetProperty("found").GetBoolean());
                var remembered = receiptResult.RootElement.GetProperty("memory");
                Assert.Equal(candidateReference, remembered.GetProperty("id").GetString());
                Assert.Equal("stable preference", remembered.GetProperty("content").GetString());
                Assert.Equal(2, remembered.EnumerateObject().Count());
                Assert.Equal("pending", receiptResult.RootElement.GetProperty("receipt")
                    .GetProperty("curation_status").GetString());

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT id, created_at, action, content, status, attempts
                    FROM memory_write_candidates
                    WHERE owner_user_id = @owner AND agent_id = @agent;
                    SELECT count(*)
                    FROM agent_memory_wiki_pages
                    WHERE owner_user_id = @owner AND agent_id = @agent;
                    """, connection);
                command.Parameters.AddWithValue("owner", fixture.UserId);
                command.Parameters.AddWithValue("agent", fixture.AgentId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(candidateId, reader.GetGuid(0));
                Assert.Equal("remember", reader.GetString(2));
                Assert.Equal("stable preference", reader.GetString(3));
                Assert.Equal("pending", reader.GetString(4));
                Assert.Equal(0, reader.GetInt32(5));
                Assert.False(await reader.ReadAsync());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0L, reader.GetInt64(0));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CronToolsCreateListEditAndRemoveOnlyForTheExecutingAgent()
        {
            var fixture = await CreateFixture();
            try
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Postgres"] = fixture.ConnectionString
                    })
                    .Build();
                var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
                var registry = new ProviderRegistryStore(configuration);
                using var wakeSignal = new CronJobWakeSignal();
                var providerCalls = 0;
                Guid jobId = default;
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    providerCalls++;
                    if (providerCalls == 1)
                    {
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cron-create", CronTools.EditName,
                            "{\"action\":\"create\",\"prompt\":\"Inspect once.\",\"interval_seconds\":3600,\"isolated\":true,\"one_shot\":true}"));
                    }

                    var jobs = await store.ListAsync(fixture.UserId, fixture.AgentId, default);
                    var job = providerCalls > 5 ? null : jobs?.SingleOrDefault();
                    if (job is not null) jobId = job.Id;
                    if (providerCalls == 2)
                    {
                        Assert.NotNull(job);
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cron-edit", CronTools.EditName,
                            JsonSerializer.Serialize(new
                            {
                                action = "edit",
                                job_id = job.Id,
                                expected_revision = job.Revision,
                                prompt = "Inspect once, carefully."
                            })));
                    }
                    if (providerCalls == 3)
                    {
                        Assert.NotNull(job);
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cron-list", CronTools.ListName,
                            JsonSerializer.Serialize(new { job_id = job.Id })));
                    }
                    if (providerCalls == 5)
                    {
                        // A second job that keeps its results to itself.
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cron-create-quiet", CronTools.EditName,
                            "{\"action\":\"create\",\"prompt\":\"Tidy quietly.\",\"interval_seconds\":3600,\"deliver\":false}"));
                    }
                    if (providerCalls == 4)
                    {
                        Assert.NotNull(job);
                        return Sse(HttpStatusCode.OK, ToolStream(
                            "cron-remove", CronTools.EditName,
                            JsonSerializer.Serialize(new
                            {
                                action = "remove",
                                job_id = job.Id,
                                expected_revision = job.Revision
                            })));
                    }
                    return Sse(HttpStatusCode.OK, TextStream("done"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(
                        new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService(),
                    cronJobStore: store,
                    providerRegistry: registry,
                    cronJobWakeSignal: wakeSignal);

                Assert.NotEqual(Guid.Empty, jobId);
                // The first job was removed; the second, which does not deliver, remains.
                var quiet = Assert.Single((await store.ListAsync(fixture.UserId, fixture.AgentId, default))!);
                Assert.False(quiet.DeliverToOrigin);
                Assert.Equal("conversation", quiet.Origin!.Kind);
                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(5, executions.Length);
                Assert.All(executions, execution => Assert.Equal("succeeded", execution.Status));
                using var createReceipt = JsonDocument.Parse(executions[0].ProviderResultContent!);
                var createdJob = createReceipt.RootElement.GetProperty("job");
                Assert.True(createdJob.GetProperty("isolated").GetBoolean());
                Assert.True(createdJob.GetProperty("one_shot").GetBoolean());
                Assert.Equal("test-model", createdJob.GetProperty("model").GetString());
                // Only the create receipt says where results go. A job created in a conversation posts them back there...
                Assert.Equal(RunWorker.CronDeliversNote, createReceipt.RootElement.GetProperty("note").GetString());
                Assert.Equal("the conversation that created it", createdJob.GetProperty("delivers_to").GetString());
                // ...and one created with deliver false keeps them in its own conversation, which the receipt says.
                using var quietReceipt = JsonDocument.Parse(executions[4].ProviderResultContent!);
                Assert.Equal(RunWorker.CronCreatedNote, quietReceipt.RootElement.GetProperty("note").GetString());
                Assert.False(quietReceipt.RootElement.GetProperty("job").TryGetProperty("delivers_to", out _));
                using var editReceipt = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.Equal("updated", editReceipt.RootElement.GetProperty("status").GetString());
                Assert.False(editReceipt.RootElement.TryGetProperty("note", out _));
                using var listReceipt = JsonDocument.Parse(executions[2].ProviderResultContent!);
                Assert.True(listReceipt.RootElement.GetProperty("found").GetBoolean());
                Assert.Equal(
                    "Inspect once, carefully.",
                    listReceipt.RootElement.GetProperty("job").GetProperty("prompt").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // A finished one-shot tells how it went and refuses to be started again. Its reply comes from a conversation of its
        // own, so one that may not look up memory gets the run without it.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CronListShowsAFinishedOneShotsRunAndCronEditCannotRestartIt(bool mayLookUpMemory)
        {
            var fixture = await CreateFixture();
            try
            {
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = fixture.ConnectionString }).Build();
                var store = new CronJobStore(configuration, new ConversationDeletionSettlement(configuration, new RunExecutionSettlement(), new TestOwnerRuntimes(new NoopExecRuntime()), new RunWorkerWakeSignal(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationDeletionSettlement>.Instance));
                var registry = new ProviderRegistryStore(configuration);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                if (!mayLookUpMemory) claim = claim with { DisabledToolSet = ChannelToolSwitches.Set([MemoryTools.SearchName]) };
                var provider = (await registry.GetDefaultChatAsync(fixture.UserId, default))!;
                var job = (await store.CreateAsync(fixture.UserId, fixture.AgentId,
                    new("Look once.", 60, 60, false, true, provider, "test-model", null), DateTime.UtcNow, default)).Job!;
                Assert.Equal(CronMutationStatus.Succeeded, await store.RunNowAsync(fixture.UserId, job.Id, DateTime.UtcNow, default));
                var run = (await store.ProcessOneAsync(fixture.UserId, DateTime.UtcNow, default)).QueuedRunId!.Value;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var finish = new NpgsqlCommand("""
                        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                            SELECT gen_random_uuid(),owner_user_id,conversation_id,id,1,'assistant','The private answer.' FROM runs WHERE id=@run;
                        UPDATE runs SET status='succeeded',started_at=created_at,completed_at=clock_timestamp() WHERE id=@run;
                        """, connection);
                    finish.Parameters.AddWithValue("run", run);
                    await finish.ExecuteNonQueryAsync();
                }
                var calls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++calls switch
                {
                    1 => Sse(HttpStatusCode.OK, ToolStream("cron-list", CronTools.ListName, JsonSerializer.Serialize(new { job_id = job.Id }))),
                    2 => Sse(HttpStatusCode.OK, ToolStream("cron-again", CronTools.EditName,
                        JsonSerializer.Serialize(new { action = "run_now", job_id = job.Id, expected_revision = job.Revision }))),
                    _ => Sse(HttpStatusCode.OK, TextStream("done"))
                })));
                await ExecuteClaimedRunAsync(fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)), Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(), cronJobStore: store, providerRegistry: registry);

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(["succeeded", "execution_failed"], executions.Select(execution => execution.Status));
                using var list = JsonDocument.Parse(executions[0].ProviderResultContent!);
                Assert.True(list.RootElement.GetProperty("job").TryGetProperty("finished_at", out _));
                var shown = Assert.Single(list.RootElement.GetProperty("runs").EnumerateArray());
                Assert.Equal("succeeded", shown.GetProperty("status").GetString());
                Assert.Equal(mayLookUpMemory, shown.TryGetProperty("reply", out var reply));
                if (mayLookUpMemory) Assert.Equal("The private answer.", reply.GetString());
                else Assert.DoesNotContain("private answer", executions[0].ProviderResultContent!);
                Assert.Contains("will not run again", executions[1].ProviderResultContent!);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ProviderToolLoopCanContinueWithoutArbitraryRunWideLimit()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    providerCalls++;
                    return Task.FromResult(providerCalls < 9
                        ? Sse(HttpStatusCode.OK,
                            ToolStream($"loop_{providerCalls}", "exec", "{\"command\":\"true\",\"background\":false}"))
                        : Sse(HttpStatusCode.OK, TextStream("finished after nine provider calls")));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture),
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                Assert.Equal(9, providerCalls);
                Assert.Equal(8, (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId)).Length);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal(2, state.AssistantCount);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task OmittedAndFalseParallelExecCallsRemainSerial()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var firstStarted = Path.Combine(workspace, "serial-first-started");
                var releaseFirst = Path.Combine(workspace, "serial-release-first");
                var secondStarted = Path.Combine(workspace, "serial-second-started");
                var calls = new object[]
                {
                    new
                    {
                        index = 0, id = "serial_omitted", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "touch serial-first-started; while [ ! -f serial-release-first ]; do sleep 0.02; done; printf first"
                            })
                        }
                    },
                    new
                    {
                        index = 1, id = "serial_false", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "touch serial-second-started; printf second",
                                parallel = false
                            })
                        }
                    }
                };
                var firstTurn = ToolCallsStream(calls);
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, firstTurn)
                        : Sse(HttpStatusCode.OK, TextStream("Serial complete"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim,
                    providerContextService: CreateProviderContextService(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 10));

                await WaitForFileAsync(firstStarted);
                await Task.Delay(100);
                Assert.False(File.Exists(secondStarted));
                var running = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "running", "pending" }, running.Select(item => item.Status));

                await File.WriteAllTextAsync(releaseFirst, "release");
                await execution;

                Assert.True(File.Exists(secondStarted));
                Assert.Equal(new[] { "serial_omitted", "serial_false" }, ToolResultIds(requests[1]));
                Assert.Equal(new[] { "succeeded", "succeeded" },
                    (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId))
                        .Select(item => item.Status));
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task OptInParallelExecWaveRunsConcurrentlyAndPersistsResultsInCallOrder()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var firstStarted = Path.Combine(workspace, "first-started");
                var secondStarted = Path.Combine(workspace, "second-started");
                var calls = new[]
                {
                    new
                    {
                        index = 0, id = "parallel_first", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "touch first-started; while [ ! -f second-started ]; do sleep 0.02; done; printf first",
                                parallel = true
                            })
                        }
                    },
                    new
                    {
                        index = 1, id = "parallel_second", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "touch second-started; while [ ! -f first-started ]; do sleep 0.02; done; printf second",
                                parallel = true
                            })
                        }
                    }
                };
                var firstTurn = "data: " + JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = calls }, finish_reason = (string?)null } }
                }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
                  + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, firstTurn)
                        : Sse(HttpStatusCode.OK, TextStream("Parallel complete"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim,
                    providerContextService: CreateProviderContextService(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 5));

                Assert.True(File.Exists(firstStarted));
                Assert.True(File.Exists(secondStarted));
                Assert.Equal(new[] { "parallel_first", "parallel_second" }, ToolResultIds(requests[1]));
                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "parallel_first", "parallel_second" },
                    executions.Select(item => item.ProviderCallId));
                Assert.Equal(new[] { "succeeded", "succeeded" }, executions.Select(item => item.Status));
                using var firstResult = JsonDocument.Parse(executions[0].ProviderResultContent!);
                using var secondResult = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.Equal("first", firstResult.RootElement.GetProperty("stdout").GetString());
                Assert.Equal("second", secondResult.RootElement.GetProperty("stdout").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCases4
    {
        [PostgreSqlFact]
        public async Task LaterParallelCompletionIsDurableBeforeBlockedSiblingButProviderOrderIsStable()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var firstStarted = Path.Combine(workspace, "durable-first-started");
                var releaseFirst = Path.Combine(workspace, "durable-release-first");
                var laterFinished = Path.Combine(workspace, "durable-later-finished");
                var calls = new object[]
                {
                    new
                    {
                        index = 0, id = "durable_slow", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "touch durable-first-started; while [ ! -f durable-release-first ]; do sleep 0.02; done; printf slow",
                                parallel = true
                            })
                        }
                    },
                    new
                    {
                        index = 1, id = "durable_fast_failure", type = "function",
                        function = new
                        {
                            name = "exec",
                            arguments = JsonSerializer.Serialize(new
                            {
                                command = "while [ ! -f durable-first-started ]; do sleep 0.02; done; touch durable-later-finished; printf fast >&2; exit 9",
                                parallel = true
                            })
                        }
                    }
                };
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Durable complete"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                _ = await subscription.Reader.ReadAsync();
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim, broadcaster,
                    providerContextService: CreateProviderContextService(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 10));

                await WaitForFileAsync(laterFinished);
                ToolState[] visibleExecutions;
                using (var visibilityTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                {
                    while (true)
                    {
                        await subscription.DurableStateChanges.ReadAsync(visibilityTimeout.Token);
                        visibleExecutions = await ReadToolExecutions(
                            fixture.ConnectionString, fixture.RunId);
                        if (visibleExecutions.Length == 2
                            && visibleExecutions[0].Status == "running"
                            && visibleExecutions[1].Status == "failed")
                            break;
                    }
                }
                Assert.False(execution.IsCompleted);
                Assert.Null(visibleExecutions[0].ProviderResultContent);
                Assert.Equal(9, visibleExecutions[1].ExitCode);
                Assert.False(string.IsNullOrWhiteSpace(visibleExecutions[1].ProviderResultContent));
                Assert.Single(requests);

                await File.WriteAllTextAsync(releaseFirst, "release");
                await execution;

                Assert.Equal(new[] { "durable_slow", "durable_fast_failure" },
                    ToolResultIds(requests[1]));
                var completed = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "succeeded", "failed" }, completed.Select(item => item.Status));
                using var first = JsonDocument.Parse(completed[0].ProviderResultContent!);
                using var second = JsonDocument.Parse(completed[1].ProviderResultContent!);
                Assert.Equal("slow", first.RootElement.GetProperty("stdout").GetString());
                Assert.Equal("fast", second.RootElement.GetProperty("stderr").GetString());
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task OptInParallelExecFailureDoesNotSuppressSiblingResult()
        {
            var fixture = await CreateFixture();
            try
            {
                var providerCalls = 0;
                var calls = new[]
                {
                    new { index = 0, id = "parallel_failed", type = "function", function = new { name = "exec", arguments = "{\"command\":\"exit 7\",\"parallel\":true}" } },
                    new { index = 1, id = "parallel_ok", type = "function", function = new { name = "exec", arguments = "{\"command\":\"printf ok\",\"parallel\":true}" } }
                };
                var firstTurn = "data: " + JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = calls }, finish_reason = (string?)null } }
                }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
                  + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, firstTurn)
                    : Sse(HttpStatusCode.OK, TextStream("Failure isolated")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                var executions = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[] { "parallel_failed", "parallel_ok" },
                    executions.Select(item => item.ProviderCallId));
                Assert.Equal(new[] { "failed", "succeeded" }, executions.Select(item => item.Status));
                Assert.Equal(7, executions[0].ExitCode);
                using var successful = JsonDocument.Parse(executions[1].ProviderResultContent!);
                Assert.Equal("ok", successful.RootElement.GetProperty("stdout").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task MixedParallelExecBoundariesAreDeterministicSerialBarriers()
        {
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonDocument>();
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var releaseFirstWave = Path.Combine(workspace, "mixed-release-first-wave");
                var releaseSerialBoundary = Path.Combine(workspace, "mixed-release-serial-boundary");
                var releaseSecondWave = Path.Combine(workspace, "mixed-release-second-wave");
                var calls = new object[]
                {
                    ExecCall(0, "wave1_a", "touch mixed-wave1-a; while [ ! -f mixed-wave1-b ]; do sleep 0.02; done; while [ ! -f mixed-release-first-wave ]; do sleep 0.02; done; printf a", parallel: true),
                    ExecCall(1, "wave1_b", "touch mixed-wave1-b; while [ ! -f mixed-wave1-a ]; do sleep 0.02; done; while [ ! -f mixed-release-first-wave ]; do sleep 0.02; done; printf b", parallel: true),
                    ExecCall(2, "serial_boundary", "touch mixed-serial; while [ ! -f mixed-release-serial-boundary ]; do sleep 0.02; done; printf serial"),
                    ExecCall(3, "background_boundary", "printf background", background: true, parallel: true),
                    new { index = 4, id = "malformed_boundary", type = "function", function = new { name = "exec", arguments = "{\"command\":\"bad\",\"parallel\":1}" } },
                    new { index = 5, id = "non_exec_boundary", type = "function", function = new { name = FileTools.ReadName, arguments = "{\"path\":\"mixed-read.txt\"}" } },
                    ExecCall(6, "wave2_a", "touch mixed-wave2-a; while [ ! -f mixed-wave2-b ]; do sleep 0.02; done; while [ ! -f mixed-release-second-wave ]; do sleep 0.02; done; printf c", parallel: true),
                    ExecCall(7, "wave2_b", "touch mixed-wave2-b; while [ ! -f mixed-wave2-a ]; do sleep 0.02; done; while [ ! -f mixed-release-second-wave ]; do sleep 0.02; done; printf d", parallel: true)
                };
                await File.WriteAllTextAsync(Path.Combine(workspace, "mixed-read.txt"), "read");
                using var broadcaster = new AssistantDeltaBroadcaster();
                using var cancellations = new ExecJobCancellationCoordinator();
                var wake = new ExecJobWakeSignal();
                var store = new ExecJobStore(
                    PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                    workspaceSettings.AgentRoots(), wake, broadcaster, cancellations);
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Mixed complete"));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim, broadcaster,
                    providerContextService: CreateProviderContextService(),
                    execJobStore: store,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(
                        4096, foregroundExecTimeoutSeconds: 10));

                await WaitForFileAsync(Path.Combine(workspace, "mixed-wave1-a"));
                await WaitForFileAsync(Path.Combine(workspace, "mixed-wave1-b"));
                Assert.False(File.Exists(Path.Combine(workspace, "mixed-serial")));
                Assert.Equal(new[]
                {
                    "running", "running", "pending", "pending",
                    "malformed_arguments", "pending", "pending", "pending"
                }, (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId))
                    .Select(item => item.Status));
                await File.WriteAllTextAsync(releaseFirstWave, "release");

                await WaitForFileAsync(Path.Combine(workspace, "mixed-serial"));
                Assert.False(File.Exists(Path.Combine(workspace, "mixed-wave2-a")));
                Assert.False(File.Exists(Path.Combine(workspace, "mixed-wave2-b")));
                var atSerialBoundary = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(new[]
                {
                    "succeeded", "succeeded", "running", "pending",
                    "malformed_arguments", "pending", "pending", "pending"
                }, atSerialBoundary.Select(item => item.Status));
                await File.WriteAllTextAsync(releaseSerialBoundary, "release");

                await WaitForFileAsync(Path.Combine(workspace, "mixed-wave2-a"));
                await WaitForFileAsync(Path.Combine(workspace, "mixed-wave2-b"));
                var atSecondWave = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal("succeeded", atSecondWave[3].Status);
                Assert.Equal("malformed_arguments", atSecondWave[4].Status);
                Assert.Equal("succeeded", atSecondWave[5].Status);
                Assert.Equal(new[] { "running", "running" }, atSecondWave.Skip(6).Select(item => item.Status));
                await File.WriteAllTextAsync(releaseSecondWave, "release");
                await execution;

                Assert.Equal(calls.Select((_, index) => new[]
                {
                    "wave1_a", "wave1_b", "serial_boundary", "background_boundary",
                    "malformed_boundary", "non_exec_boundary", "wave2_a", "wave2_b"
                }[index]), ToolResultIds(requests[1]));
                Assert.Equal(new[]
                {
                    "succeeded", "succeeded", "succeeded", "succeeded",
                    "malformed_arguments", "succeeded", "succeeded", "succeeded"
                }, (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId))
                    .Select(item => item.Status));
                foreach (var request in requests) request.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompleteProviderTurnPersistsEveryRequestedToolPendingBeforeSequentialExecution()
        {
            var fixture = await CreateFixture();
            try
            {
                const int callCount = 9;
                var providerCalls = 0;
                var workspace = Workspace(fixture);
                var releaseFirstTool = Path.Combine(
                    workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "release-first-tool");
                var calls = Enumerable.Range(0, callCount).Select(index => new
                {
                    index,
                    id = $"batch_{index}",
                    type = "function",
                    function = new
                    {
                        name = "exec",
                        arguments = JsonSerializer.Serialize(new
                        {
                            command = index == 0
                                ? "while [ ! -f release-first-tool ]; do sleep 0.02; done"
                                : "true",
                            background = false
                        })
                    }
                }).ToArray();
                var firstTurn = "data: " + JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, delta = new { role = "assistant", tool_calls = calls }, finish_reason = (string?)null } }
                }) + "\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
                  + "data: [DONE]\n\n";
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls == 1
                    ? Sse(HttpStatusCode.OK, firstTurn)
                    : Sse(HttpStatusCode.OK, TextStream("finished")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var execution = ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspace,
                    client,
                    claim,
                    providerContextService: CreateProviderContextService());

                ToolState[] accepted = [];
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    accepted = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                    if (accepted.Length == callCount && accepted[0].Status == "running") break;
                    await Task.Delay(20);
                }

                Assert.Equal(callCount, accepted.Length);
                Assert.Equal("running", accepted[0].Status);
                Assert.All(accepted.Skip(1), tool => Assert.Equal("pending", tool.Status));
                Assert.Equal(Enumerable.Range(1, callCount), accepted.Select(tool => tool.Sequence));
                Assert.Equal(Enumerable.Range(1, callCount), accepted.Select(tool => tool.RunSequence));

                await File.WriteAllTextAsync(releaseFirstTool, "go");
                await execution;
                Assert.All(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId),
                    tool => Assert.Equal("succeeded", tool.Status));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task AttachFileSnapshotsNextAssistantMessageAndFlowsThroughChannelOutbox()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspaceSettings = Workspace(fixture);
                var workspace = workspaceSettings.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var sourceBytes = new byte[] { 82, 73, 70, 70, 1, 2, 3, 4 };
                await File.WriteAllBytesAsync(
                    Path.Combine(workspace, "welcome.wav"), sourceBytes);
                var configuration = PostgresTestSupport.Configuration(
                    fixture.ConnectionString, "unused", "unused");
                var attachmentService = new AssistantAttachmentService(
                    configuration, new ProviderSpeechService(null!, null!));

                var accountId = Guid.NewGuid();
                var eventId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO channel_accounts (
                            id, state_namespace, name, type, configuration,
                            authentication_state, authentication_display_name, enabled)
                        VALUES (@account, @owner, 'Attachment route', 'cloak', '{}'::jsonb,
                                'authenticated', 'test-bot', TRUE);
                        INSERT INTO channel_bindings (id, owner_user_id, account_id, agent_id, conversation_id, display_name,
                            conversation_kind, native_scope_id, native_conversation_id, enabled)
                        SELECT @binding, owner_user_id, @account, agent_id, id, 'Attachment route', 'group', 'server', 'room', TRUE
                        FROM conversations WHERE id=@conversation;
                        INSERT INTO channel_inbound_events (
                            id, owner_user_id, account_id, event_key, kind,
                            conversation_kind, native_scope_id, native_conversation_id,
                            native_user_id, native_message_id, native_group_id, content,
                            occurred_at, status, disposition, conversation_id, run_id,
                            binding_id, route_generation, connection_generation)
                        VALUES (@event, @owner, @account, @event_key, 'message',
                                'group', 'server', 'room', 'user', 'message', 'group',
                                'send a file', clock_timestamp(), 'admitted', 'admitted',
                                @conversation, @run, @binding, 1, 1);
                        UPDATE runs SET channel_origin_event_id=@event WHERE id=@run;
                        """, connection);
                    command.Parameters.AddWithValue("account", accountId);
                    command.Parameters.AddWithValue("event", eventId);
                    command.Parameters.AddWithValue("event_key", $"message:{eventId:N}");
                    command.Parameters.AddWithValue("binding", Guid.NewGuid());
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await command.ExecuteNonQueryAsync();
                }

                var calls = new[]
                {
                    new
                    {
                        index = 0,
                        id = "attach-welcome",
                        type = "function",
                        function = new
                        {
                            name = AttachFileTool.Name,
                            arguments = "{\"path\":\"welcome.wav\"}"
                        }
                    }
                };
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Here is the welcome clip.")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    workspaceSettings, client, claim,
                    providerContextService: CreateProviderContextService(),
                    assistantAttachments: attachmentService);

                await File.WriteAllBytesAsync(
                    Path.Combine(workspace, "welcome.wav"), [9, 9, 9]);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT attachment.original_file_name, attachment.kind,
                               attachment.media_type, attachment.content,
                               attachment.workspace_relative_path,
                               message.content, message.run_sequence,
                               tool.status, tool.exit_code, tool.provider_result_content
                        FROM message_attachments attachment
                        INNER JOIN tool_executions tool
                          ON tool.id=attachment.source_tool_execution_id
                        INNER JOIN messages message ON message.id=attachment.message_id
                        WHERE tool.run_id=@run;
                        """, connection);
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("welcome.wav", reader.GetString(0));
                    Assert.Equal("audio", reader.GetString(1));
                    Assert.Equal("audio/wav", reader.GetString(2));
                    Assert.Equal(sourceBytes, reader.GetFieldValue<byte[]>(3));
                    var managedPath = reader.GetString(4);
                    Assert.StartsWith("outbox/", managedPath, StringComparison.Ordinal);
                    Assert.Equal("Here is the welcome clip.", reader.GetString(5));
                    Assert.True(reader.GetInt32(6) > 1);
                    Assert.Equal("succeeded", reader.GetString(7));
                    Assert.Equal(0, reader.GetInt32(8));
                    using var result = JsonDocument.Parse(reader.GetString(9));
                    Assert.Equal("next_assistant_message",
                        result.RootElement.GetProperty("delivery").GetString());
                    Assert.Equal(sourceBytes,
                        await File.ReadAllBytesAsync(Path.Combine(workspace, managedPath)));
                    Assert.False(await reader.ReadAsync());
                }

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var release = new NpgsqlCommand(
                        "UPDATE channel_outbox SET presentation_pending=FALSE WHERE source_run_id=@run",
                        connection);
                    release.Parameters.AddWithValue("run", fixture.RunId);
                    Assert.Equal(1, await release.ExecuteNonQueryAsync());
                }
                var outbox = new ChannelOutboxStore(
                    configuration,
                    new ChannelTransportWakeSignal(),
                    new ChannelTypingWakeSignal(),
                    new ChannelActivityWakeSignal(),
                    null!,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ChannelOutboxStore>.Instance);
                var delivery = await outbox.ClaimAsync(CancellationToken.None);
                Assert.NotNull(delivery);
                Assert.Equal("Here is the welcome clip.", delivery!.Delivery.Content);
                var outbound = Assert.Single(delivery.Delivery.Attachments!);
                Assert.Equal("welcome.wav", outbound.FileName);
                Assert.Equal("audio/wav", outbound.MediaType);
                await using var outboundStream = await outbound.OpenReadAsync(CancellationToken.None);
                await using var outboundBytes = new MemoryStream();
                await outboundStream.CopyToAsync(outboundBytes);
                Assert.Equal(sourceBytes, outboundBytes.ToArray());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task TextToSpeechUsesOwnerDefaultAndAttachesBoundedAudio()
        {
            var fixture = await CreateFixture();
            try
            {
                var audioBytes = new byte[] { 79, 103, 103, 83, 7, 8, 9 };
                var ttsCapability = new StubTextToSpeechProvider(audioBytes, "audio/ogg");
                var ttsProvider = new ProviderConfig(
                    Guid.NewGuid(), fixture.UserId, "Test speech", ttsCapability.Descriptor.Type,
                    new Uri("https://speech.invalid/"), "speech-model",
                    TimeSpan.FromSeconds(10), true, 0, ConfigurationJson: "{}");
                var speech = new ProviderSpeechService(
                    new StaticTextToSpeechRegistry(fixture.UserId, ttsProvider),
                    new ProviderAdapterCatalog([ttsCapability]));
                var attachmentService = new AssistantAttachmentService(
                    PostgresTestSupport.Configuration(
                        fixture.ConnectionString, "unused", "unused"),
                    speech);
                var calls = new[]
                {
                    new
                    {
                        index = 0,
                        id = "speak-welcome",
                        type = "function",
                        function = new
                        {
                            name = TextToSpeechTool.Name,
                            arguments = "{\"text\":\"Welcome to Harness.\"}"
                        }
                    }
                };
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    ++providerCalls == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                        : Sse(HttpStatusCode.OK, TextStream("Welcome!")))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(
                    fixture.ConnectionString,
                    new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                    Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService(),
                    assistantAttachments: attachmentService);

                var request = Assert.Single(ttsCapability.Requests);
                Assert.Equal("Welcome to Harness.", request.Text);
                Assert.Null(request.Voice);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT attachment.original_file_name, attachment.kind,
                           attachment.media_type, attachment.content, message.content
                    FROM message_attachments attachment
                    INNER JOIN tool_executions tool
                      ON tool.id=attachment.source_tool_execution_id
                    INNER JOIN messages message ON message.id=attachment.message_id
                    WHERE tool.run_id=@run;
                    """, connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("speech.ogg", reader.GetString(0));
                Assert.Equal("audio", reader.GetString(1));
                Assert.Equal("audio/ogg", reader.GetString(2));
                Assert.Equal(audioBytes, reader.GetFieldValue<byte[]>(3));
                Assert.Equal("Welcome!", reader.GetString(4));
                Assert.False(await reader.ReadAsync());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ProviderFailurePersistsFailureWithoutAssistantMessage()
        {
            var fixture = await CreateFixture();
            try
            {
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    Sse(HttpStatusCode.OK, "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture),
                        client,
                        claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.OwnerUserId, claim.Id, exception.Message);

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal(1, state.AssistantCount);
                Assert.DoesNotContain("Assistant answer", state.Messages);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task EmptyTerminalResponseUsesVllmSnapshottedProviderTypeLabel()
        {
            await AssertEmptyTerminalResponseProviderLabel(ProviderTypes.Vllm, "vLLM");
        }

        [PostgreSqlFact]
        public async Task EmptyTerminalResponsePreservesLlamaCppProviderLabel()
        {
            await AssertEmptyTerminalResponseProviderLabel(ProviderTypes.LlamaCpp, "llama.cpp");
        }

        // A thinking model can stop (finish_reason stop) inside or right after its
        // reasoning without an answer or tool call. Harness retries that turn once with
        // another sampling seed; when the retry stops the same way the run fails, and the
        // billed reasoning and usage remain durable instead of vanishing with the exception.
        [PostgreSqlFact]
        public async Task EmptyTerminalResponseAfterReasoningRetriesOnceThenPersistsReasoningAndUsage()
        {
            var fixture = await CreateFixture();
            try
            {
                // TensorFold's shape for a reply that stopped without an answer: reasoning
                // deltas, then a terminal stop frame carrying usage and native timings.
                var attempt = 0;
                var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
                    TensorFoldTestHttpClientFactory.Sse(TensorFoldWorkerTelemetryStream(
                        $$"""{"reasoning_content":"Reasoning {{++attempt}} never reached an answer."}""", "stop",
                        """{"prompt_tokens":100,"completion_tokens":30,"total_tokens":130,"prompt_tokens_details":{"cached_tokens":96}}""",
                        """{"prefill_s":0.05,"decode_s":0.02}"""))));
                var adapter = CreateTensorFoldTransportAdapter(factory);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = ProviderTypes.TensorFold,
                    ProviderConfigurationJson = ThinkingTestConfiguration.Boolean
                };

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                        providerTurnExecutor: adapter.TurnExecutor,
                        providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        providerCapabilities: adapter.Descriptor.Capabilities,
                        providerDisplayName: "TensorFold",
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(64)));
                await RunWorker.MarkFailedAsync(
                    fixture.ConnectionString, claim.OwnerUserId, claim.Id, RunWorker.FailureText(exception));

                const string expected =
                    "TensorFold returned an empty terminal assistant response after reasoning; partial output was saved.";
                Assert.Equal(expected, exception.Message);
                Assert.Equal(expected, await ReadRunError(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(new int?[] { null, RunWorker.EmptyTerminalRetrySeed(claim.Id, 1) }, ChatRequestSeeds(factory));
                // The retry's reasoning is saved; the stopped attempt's is not.
                Assert.Equal(
                    [("reasoning", 1, "Reasoning 2 never reached an answer.")],
                    await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal(200, state.PromptTokens);
                Assert.Equal(60, state.CompletionTokens);
                Assert.Equal(192, state.CachedPromptTokens);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // The retry's answer completes the run; the stopped attempt's reasoning stays out of
        // the transcript while its usage is still billed.
        [PostgreSqlFact]
        public async Task EmptyTerminalResponseAfterReasoningRetrySucceedsWithAnotherSeed()
        {
            var fixture = await CreateFixture();
            try
            {
                var streams = new[]
                {
                    TensorFoldWorkerTelemetryStream(
                        """{"reasoning_content":"Stopped mid-thought"}""", "stop",
                        """{"prompt_tokens":100,"completion_tokens":30,"total_tokens":130,"prompt_tokens_details":{"cached_tokens":96}}""",
                        """{"prefill_s":0.05,"decode_s":0.02}"""),
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"Second thought.\"},\"finish_reason\":null}]}\n\n"
                    + TensorFoldWorkerTelemetryStream(
                        """{"content":"Hello there."}""", "stop",
                        """{"prompt_tokens":100,"completion_tokens":12,"total_tokens":112,"prompt_tokens_details":{"cached_tokens":100}}""",
                        """{"prefill_s":0.01,"decode_s":0.02}""")
                };
                var calls = 0;
                var factory = new TensorFoldTestHttpClientFactory((request, _) =>
                {
                    Assert.EndsWith("/v1/chat/completions", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                    return Task.FromResult(TensorFoldTestHttpClientFactory.Sse(streams[calls++]));
                });
                var adapter = CreateTensorFoldTransportAdapter(factory);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = ProviderTypes.TensorFold,
                    ProviderConfigurationJson = ThinkingTestConfiguration.Boolean
                };
                using var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id));
                using var subscription = broadcaster.Subscribe(claim.OwnerUserId, claim.ConversationId)!;
                _ = await subscription.Reader.ReadAsync(TestContext.Current.CancellationToken);

                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    deltaBroadcaster: broadcaster,
                    providerTurnExecutor: adapter.TurnExecutor,
                    providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    providerCapabilities: adapter.Descriptor.Capabilities,
                    providerDisplayName: "TensorFold",
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(64));

                Assert.Equal(2, calls);
                Assert.Equal(new int?[] { null, RunWorker.EmptyTerminalRetrySeed(claim.Id, 1) }, ChatRequestSeeds(factory));
                // Live viewers see the stopped attempt's streamed reasoning withdrawn before the
                // retry streams its own; the two attempts are never shown as one reply. Replay the
                // reasoning stream as a client does: a reset clears it, a delta appends.
                var liveReasoning = new StringBuilder();
                while (subscription.Reader.TryRead(out var item))
                {
                    if (!item.Reasoning || item.Complete) continue;
                    if (item.Reset) liveReasoning.Clear();
                    else liveReasoning.Append(item.Text);
                }
                Assert.Equal("Second thought.", liveReasoning.ToString());
                Assert.Equal(
                    [("reasoning", 1, "Second thought."), ("message", 2, "Hello there.")],
                    await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Equal((200L, 42L, 196L), (state.PromptTokens, state.CompletionTokens, state.CachedPromptTokens));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Without reasoning there is nothing to recover from a resample: one request, then failure.
        [PostgreSqlFact]
        public async Task EmptyTerminalResponseWithoutReasoningDoesNotRetry()
        {
            var fixture = await CreateFixture();
            try
            {
                var factory = new TensorFoldTestHttpClientFactory((_, _) => Task.FromResult(
                    TensorFoldTestHttpClientFactory.Sse(TensorFoldWorkerTelemetryStream(
                        """{"content":""}""", "stop",
                        """{"prompt_tokens":100,"completion_tokens":1,"total_tokens":101,"prompt_tokens_details":{"cached_tokens":0}}""",
                        """{"prefill_s":0.05,"decode_s":0.01}"""))));
                var adapter = CreateTensorFoldTransportAdapter(factory);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with
                {
                    ProviderType = ProviderTypes.TensorFold,
                    ProviderConfigurationJson = ThinkingTestConfiguration.Boolean
                };

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                        providerTurnExecutor: adapter.TurnExecutor,
                        providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        providerCapabilities: adapter.Descriptor.Capabilities,
                        providerDisplayName: "TensorFold",
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(64)));

                Assert.Equal("TensorFold returned an empty terminal assistant response.", exception.Message);
                Assert.Equal(new int?[] { null }, ChatRequestSeeds(factory));
                Assert.Empty(await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Only an executor that carries the seed can resample; others fail without a retry.
        [PostgreSqlFact]
        public async Task EmptyTerminalResponseAfterReasoningIsNotRetriedWithoutSeedSupport()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var calls = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    calls++;
                    Assert.Null(request.SamplingSeed);
                    return Task.FromResult(new HarnessTurnResult(null, null, null, "Stopped mid-thought", [],
                        new(null, null, null), HarnessFinishReason.Completed));
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                        providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100)));

                Assert.Equal(1, calls);
                Assert.Equal(
                    "Provider returned an empty terminal assistant response after reasoning; partial output was saved.",
                    exception.Message);
                Assert.Equal([("reasoning", 1, "Stopped mid-thought")], await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // The stopped attempt is discarded, so the seeded retry repeats its input: pixels from a
        // media_view result reach the retry as they reached the attempt.
        [PostgreSqlFact]
        public async Task EmptyTerminalRetryResendsPendingImage()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "fixture.png"),
                    GeneratedImageSanitizerTests.CreatePng(false));
                var seeds = new List<int?>();
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    seeds.Add(request.SamplingSeed);
                    if (seeds.Count == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("view", MediaViewTool.Name, "{\"path\":\"fixture.png\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    Assert.Single(request.Messages, message => message.Image is not null);
                    return Task.FromResult(seeds.Count == 2
                        ? new HarnessTurnResult(null, null, null, "Stopped before describing it.", [],
                            new(null, null, null), HarnessFinishReason.Completed)
                        : new HarnessTurnResult(null, null, "A small test image.", null, [],
                            new(null, null, null), HarnessFinishReason.Completed));
                }, supportsImageToolResults: true, supportsSamplingSeed: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: new RuntimeStatusPromptMetrics(),
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

                Assert.Equal(new int?[] { null, null, RunWorker.EmptyTerminalRetrySeed(claim.Id, 2) }, seeds);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InlineEmptyTerminalResponseAfterReasoningPersistsReasoning(bool ordered)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor((_, _, _) => Task.FromResult(new HarnessTurnResult(
                    "thread-native-1", "turn-native-1", " ", "First thought\nSecond thought", [],
                    new HarnessTurnUsage(5, 2, null), HarnessFinishReason.Completed,
                    ordered
                        ? [new(true, "First thought"), new(false, " "), new(true, "Second thought")]
                        : null)));
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                        Workspace(fixture), client, claim,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

                Assert.Equal(
                    "Provider returned an empty terminal assistant response after reasoning; partial output was saved.",
                    exception.Message);
                (string Kind, int Sequence, string Content)[] expected = ordered
                    ? [("reasoning", 1, "First thought"), ("reasoning", 2, "Second thought")]
                    : [("reasoning", 1, "First thought\nSecond thought")];
                Assert.Equal(expected, await ReadRunOutput(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task OversizeContextPersistsFailureWithoutProviderCallOrAssistantMessage()
        {
            var fixture = await CreateFixture();
            try
            {
                await AddOversizeContext(fixture.ConnectionString, fixture.ConversationId,
                    HarnessProviderLimits.MaxConversationContextContentBytes);
                var providerCalls = 0;
                using var client = new HttpClient(new StubHandler(_ =>
                {
                    providerCalls++;
                    return Task.FromResult(Sse(HttpStatusCode.OK, TextStream("unexpected")));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                        Workspace(fixture),
                        client,
                        claim,
                        providerContextService: CreateProviderContextService()));
                await RunWorker.MarkFailedAsync(fixture.ConnectionString, claim.OwnerUserId, claim.Id, exception.Message);

                Assert.Equal(0, providerCalls);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
                Assert.Equal(1, state.AssistantCount);
                Assert.DoesNotContain("unexpected", state.Messages);
                Assert.Equal(
                    "Provider context exceeded the 8 MiB aggregate UTF-8 content limit.",
                    await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        // Native continuation injects rebuilt history in one 1 MiB app-server message;
        // its transcript bound is unchanged by the larger deferred conversation bound.
        [PostgreSqlFact]
        public async Task NativeOversizeContextKeepsItsOneMebibyteBoundWithoutProviderCall()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                await AddOversizeContext(fixture.ConnectionString, fixture.ConversationId,
                    HarnessProviderLimits.MaxNativeContextContentBytes);
                var providerCalls = 0;
                var executor = new DelegateTurnExecutor((_, _, _) =>
                {
                    providerCalls++;
                    throw new InvalidOperationException("The oversized native context reached the provider.");
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Codex run used the legacy HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;

                var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ExecuteClaimedRunAsync(
                        fixture.ConnectionString,
                        new LlamaCppSettings(new Uri("http://unused.invalid/"), "unused", TimeSpan.FromSeconds(30)),
                        Workspace(fixture), client, claim,
                        providerTurnExecutor: executor,
                        providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));

                Assert.Equal(0, providerCalls);
                Assert.Equal("Provider context exceeded the 1 MiB aggregate UTF-8 content limit.", exception.Message);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task StartupMarksOnlyRunningRowsFailed()
        {
            var fixture = await CreateFixture();
            try
            {
                await RunWorker.ClaimAsync(fixture.ConnectionString);
                await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task StartupRecoveryTerminatesPendingAndRunningToolsWithDistinctTruthfulErrors()
        {
            var fixture = await CreateFixture();
            try
            {
                await RunWorker.ClaimAsync(fixture.ConnectionString);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO tool_executions (
                            id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                            provider_call_id, command, status, requested_at, started_at)
                        VALUES
                            (@pending, @owner, @agent, @conversation, @run, 1, 1,
                             'pending_restart', 'true', 'pending', clock_timestamp(), NULL),
                            (@running, @owner, @agent, @conversation, @run, 2, 2,
                             'running_restart', 'sleep 30', 'running', clock_timestamp(), clock_timestamp());
                        """, connection);
                    command.Parameters.AddWithValue("pending", Guid.NewGuid());
                    command.Parameters.AddWithValue("running", Guid.NewGuid());
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("agent", fixture.AgentId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await command.ExecuteNonQueryAsync();
                }

                await RunWorker.FailInterruptedRunsAsync(fixture.ConnectionString);

                await using var verifyConnection = new NpgsqlConnection(fixture.ConnectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT status, started_at, error, completed_at >= requested_at
                    FROM tool_executions
                    WHERE run_id = @run
                    ORDER BY sequence;
                    SELECT count(*) FROM tool_executions
                    WHERE run_id = @run AND status IN ('pending', 'running');
                    """, verifyConnection);
                verify.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("execution_failed", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal("Server restarted before this tool began.", reader.GetString(2));
                Assert.True(reader.GetBoolean(3));
                Assert.True(await reader.ReadAsync());
                Assert.Equal("execution_failed", reader.GetString(0));
                Assert.False(reader.IsDBNull(1));
                Assert.Equal("Server restarted while this tool was executing.", reader.GetString(2));
                Assert.True(reader.GetBoolean(3));
                Assert.False(await reader.ReadAsync());
                Assert.True(await reader.NextResultAsync());
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0L, reader.GetInt64(0));

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("failed", state.Status);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task FailureTransitionsUseDatabaseOrderedTerminalTimestamps()
        {
            var fixture = await CreateFixture();
            try
            {
                await RunWorker.ClaimAsync(fixture.ConnectionString);
                var toolId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        UPDATE runs
                        SET started_at = clock_timestamp() + interval '1 hour'
                        WHERE id = @run;

                        INSERT INTO tool_executions (
                            id, owner_user_id, agent_id, conversation_id, run_id,
                            sequence, run_sequence, provider_call_id, command, status, started_at)
                        VALUES (
                            @tool, @owner, @agent, @conversation, @run,
                            1, 1, 'future_started', 'sleep 30', 'running',
                            clock_timestamp() + interval '1 hour');
                        """, connection);
                    command.Parameters.AddWithValue("tool", toolId);
                    command.Parameters.AddWithValue("owner", fixture.UserId);
                    command.Parameters.AddWithValue("agent", fixture.AgentId);
                    command.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    command.Parameters.AddWithValue("run", fixture.RunId);
                    await command.ExecuteNonQueryAsync();
                }

                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId, "synthetic failure");

                await using var verifyConnection = new NpgsqlConnection(fixture.ConnectionString);
                await verifyConnection.OpenAsync();
                await using var verify = new NpgsqlCommand("""
                    SELECT status, completed_at >= started_at
                    FROM runs
                    WHERE id = @run;

                    SELECT status, completed_at >= started_at
                    FROM tool_executions
                    WHERE id = @tool;
                    """, verifyConnection);
                verify.Parameters.AddWithValue("run", fixture.RunId);
                verify.Parameters.AddWithValue("tool", toolId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("failed", reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
                await reader.NextResultAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("execution_failed", reader.GetString(0));
                Assert.True(reader.GetBoolean(1));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task ToolExecutionConstraintsMatchTerminalStatusFacts()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                    ["TestDatabase:IdentityKey"] = $"constraints-{Guid.NewGuid():N}",
                    ["TestDatabase:DisplayName"] = "Constraint User"
                }).Build());
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT pg_get_constraintdef(oid)
                    FROM pg_constraint
                    WHERE conrelid = 'tool_executions'::regclass
                      AND contype = 'c';
                    """, connection);
                await using var reader = await command.ExecuteReaderAsync();
                var definitions = new List<string>();
                while (await reader.ReadAsync()) definitions.Add(reader.GetString(0));

                Assert.Contains(definitions, item => item.Contains(
                    "completed_at >= COALESCE(started_at, requested_at)", StringComparison.Ordinal));
                Assert.Contains(definitions, item => item.Contains("(status = ANY (ARRAY['succeeded'", StringComparison.Ordinal)
                                                   && item.Contains("exit_code IS NOT NULL", StringComparison.Ordinal));
                Assert.Contains(definitions, item => item.Contains("status <> 'succeeded'", StringComparison.Ordinal)
                                                   && item.Contains("exit_code = 0", StringComparison.Ordinal));
                Assert.Contains(definitions, item => item.Contains("status <> 'failed'", StringComparison.Ordinal)
                                                   && item.Contains("exit_code <> 0", StringComparison.Ordinal));
                Assert.Contains(definitions, item => item.Contains("'malformed_arguments'", StringComparison.Ordinal)
                                                   && item.Contains("'execution_failed'", StringComparison.Ordinal)
                                                   && item.Contains("'timed_out'", StringComparison.Ordinal)
                                                   && item.Contains("error IS NOT NULL", StringComparison.Ordinal)
                                                   && item.Contains("error IS NULL", StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task ProviderSnapshotConstraintsReconcileWrongDefinitionsAndValidate()
        {
            var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
            var schema = $"codex_native_upgrade_{Guid.NewGuid():N}";
            var schemaConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
            {
                SearchPath = schema
            }.ConnectionString;
            await using var administrativeConnection = new NpgsqlConnection(administrativeConnectionString);
            await administrativeConnection.OpenAsync();
            try
            {
                await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", administrativeConnection))
                    await create.ExecuteNonQueryAsync();

                var configuration = PostgresTestSupport.Configuration(
                    schemaConnectionString,
                    $"codex-native-upgrade-{Guid.NewGuid():N}",
                    "Codex native upgrade");
                await TestDatabase.InitializeAsync(configuration);

                await using (var connection = new NpgsqlConnection(schemaConnectionString))
                {
                    await connection.OpenAsync();
                    await using var corrupt = new NpgsqlCommand("""
                        ALTER TABLE runs DROP CONSTRAINT runs_provider_snapshot_check;
                        ALTER TABLE runs ADD CONSTRAINT runs_provider_snapshot_check
                            CHECK (provider_type IS NULL OR provider_type = 'codex') NOT VALID;
                        ALTER TABLE conversation_compactions
                            DROP CONSTRAINT conversation_compactions_provider_snapshot_check;
                        ALTER TABLE conversation_compactions
                            ADD CONSTRAINT conversation_compactions_provider_snapshot_check
                            CHECK (provider_type IS NULL OR provider_type = 'codex') NOT VALID;
                        """, connection);
                    await corrupt.ExecuteNonQueryAsync();
                }

                await DatabaseInitializer.MigrateAsync(configuration);
                await DatabaseInitializer.MigrateAsync(configuration);

                await using var verify = new NpgsqlConnection(schemaConnectionString);
                await verify.OpenAsync();
                await using var query = new NpgsqlCommand("""
                    SELECT conname, convalidated, pg_get_constraintdef(oid)
                    FROM pg_constraint
                    WHERE (conrelid = 'runs'::regclass AND conname = 'runs_provider_snapshot_check')
                       OR (conrelid = 'conversation_compactions'::regclass
                           AND conname = 'conversation_compactions_provider_snapshot_check')
                    ORDER BY conname;
                    """, verify);
                await using var reader = await query.ExecuteReaderAsync();
                var constraints = new Dictionary<string, (bool Validated, string Definition)>();
                while (await reader.ReadAsync())
                    constraints.Add(reader.GetString(0), (reader.GetBoolean(1), reader.GetString(2)));

                Assert.Equal(2, constraints.Count);
                Assert.All(constraints.Values, constraint => Assert.True(constraint.Validated));
                Assert.Contains("provider_base_url IS NULL",
                    constraints["runs_provider_snapshot_check"].Definition,
                    StringComparison.Ordinal);
                Assert.Contains("btrim(provider_type)",
                    constraints["runs_provider_snapshot_check"].Definition,
                    StringComparison.Ordinal);
                Assert.Contains("provider_base_url IS NULL",
                    constraints["conversation_compactions_provider_snapshot_check"].Definition,
                    StringComparison.Ordinal);
                Assert.Contains("btrim(provider_type)",
                    constraints["conversation_compactions_provider_snapshot_check"].Definition,
                    StringComparison.Ordinal);
            }
            finally
            {
                await using var drop = new NpgsqlCommand(
                    $"DROP SCHEMA IF EXISTS {schema} CASCADE", administrativeConnection);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }
}
