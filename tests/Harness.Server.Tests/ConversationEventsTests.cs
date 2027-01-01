using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationEventsTests
{
    // Read-only scheduling barrier on the exact actual subscription. No receipt
    // is acknowledged or invented, and all acceptance assertions use SSE/REST.
    private static AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent> ExactSseProgressStream(
        AssistantDeltaBroadcaster broadcaster, Guid owner, Guid conversation)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var subscriber = ExactSseSubscriber(broadcaster, owner, conversation);
        return (AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent>)subscriber.GetType()
            .GetProperty("ProviderProgress", flags | System.Reflection.BindingFlags.Public)!.GetValue(subscriber)!;
    }

    private static object ExactSseSubscriber(AssistantDeltaBroadcaster broadcaster, Guid owner, Guid conversation)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var hubs = (System.Collections.Concurrent.ConcurrentDictionary<AssistantDeltaBroadcaster.ConversationKey, AssistantDeltaBroadcaster.Hub>)
            typeof(AssistantDeltaBroadcaster).GetField("_hubs", flags)!.GetValue(broadcaster)!;
        var hub = hubs[new(owner, conversation)];
        var gate = typeof(AssistantDeltaBroadcaster.Hub).GetField("_gate", flags)!.GetValue(hub)!;
        lock (gate)
        {
            var subscribers = (System.Collections.IDictionary)typeof(AssistantDeltaBroadcaster.Hub)
                .GetField("_subscribers", flags)!.GetValue(hub)!;
            return Assert.Single(subscribers.Values.Cast<object>());
        }
    }

    private static async Task WaitForCapturedProgressAsync(AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent> progress,
        bool reset, CancellationToken token)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = typeof(AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent>).GetField("_gate", flags)!.GetValue(progress)!;
        var field = typeof(AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent>).GetField(reset ? "_reset" : "_latest", flags)!;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (gate) if (field.GetValue(progress) is null) return;
            await Task.Yield();
        }
    }

    private sealed class CapturedProgressWriteBarrier
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int blocked;
        internal async ValueTask WriteAsync(Stream destination, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (bytes.Span.IndexOf("event: tool-call-started\n"u8) >= 0 && Interlocked.Exchange(ref blocked, 1) == 0)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            await destination.WriteAsync(bytes, token);
        }
    }

    private sealed class CapturedProgressStartupFilter(CapturedProgressWriteBarrier barrier) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (!context.Request.Path.Value!.EndsWith("/events", StringComparison.Ordinal))
                { await continuation(context); return; }
                var original = context.Response.Body;
                context.Response.Body = new CapturedProgressStream(original, barrier.WriteAsync);
                try { await continuation(context); }
                finally { context.Response.Body = original; }
            });
            next(app);
        };
    }

    private sealed class CapturedProgressStream(Stream inner,
        Func<Stream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> write) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override void Write(byte[] bytes, int offset, int count) => inner.Write(bytes, offset, count);
        public override Task WriteAsync(byte[] bytes, int offset, int count, CancellationToken token) =>
            WriteAsync(bytes.AsMemory(offset, count), token).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default) =>
            write(inner, bytes, token);
        public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        // The response server owns inner; restoring the feature must not close it.
    }

    private sealed class ConversationRetirementProbe : IDisposable
    {
        internal TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancellationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Exception?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim ReleaseCancellation { get; } = new(initialState: false);
        internal Exception Primary { get; set; } = new IOException("Controlled conversation response failure.");
        internal Action? Callback;
        internal HttpContext? Context;
        internal CancellationToken OwnerToken;
        private CancellationTokenRegistration registration;
        private int registered;
        internal void ObserveOwnerToken(CancellationToken token)
        {
            if (Interlocked.Exchange(ref registered, 1) == 0)
            {
                Assert.True(token.CanBeCanceled);
                OwnerToken = token;
                // Register before activity reads/timer, so their cancellation
                // can settle while this actual first callback remains held.
                registration = token.Register(() => { CancellationEntered.TrySetResult(); Callback?.Invoke(); });
            }
        }
        internal async ValueTask WriteAsync(Stream destination, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (bytes.Span.IndexOf("event: tool-call-started\n"u8) >= 0)
            {
                WriteEntered.TrySetResult();
                await ReleaseWrite.Task;
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(Primary).Throw();
            }
            await destination.WriteAsync(bytes, token);
        }
        public void Dispose() { ReleaseWrite.TrySetResult(); ReleaseCancellation.Set(); registration.Dispose(); ReleaseCancellation.Dispose(); }
    }

    private sealed class ConversationRetirementResponseBody(
        Stream stream, IHttpResponseBodyFeature prior, ConversationRetirementProbe probe)
        : StreamResponseBodyFeature(stream, prior)
    {
        public override Task StartAsync(CancellationToken token = default)
        {
            // StreamPipeWriter forwards a temporary adapter token to Stream.
            // Observe the caller's actual owner before that boundary instead.
            probe.ObserveOwnerToken(token);
            return base.StartAsync(token);
        }
    }

    private sealed class ConversationRetirementStartupFilter(ConversationRetirementProbe probe) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (!context.Request.Path.Value!.EndsWith("/events", StringComparison.Ordinal))
                { await continuation(context); return; }
                probe.Context = context;
                var original = context.Features.Get<IHttpResponseBodyFeature>()!;
                var body = new ConversationRetirementResponseBody(
                    new CapturedProgressStream(original.Stream, probe.WriteAsync), original, probe);
                context.Features.Set<IHttpResponseBodyFeature>(body);
                Exception? outcome = null;
                try { await continuation(context); }
                catch (Exception failure) { outcome = failure; throw; }
                finally
                {
                    Exception? cleanupFailure = null;
                    try
                    {
                        // Retire failed-write buffers without retrying the
                        // injected write, leaving the server's stream open.
                        body.Writer.Complete(probe.Primary);
                    }
                    catch (Exception cleanup)
                    {
                        cleanupFailure = cleanup;
                    }
                    try { body.Dispose(); }
                    catch (Exception cleanup)
                    {
                        cleanupFailure = cleanupFailure is null ? cleanup
                            : new AggregateException("Conversation borrowed writer cleanup failed.", cleanupFailure, cleanup);
                    }
                    finally
                    {
                        if (cleanupFailure is not null)
                            outcome = outcome is null ? cleanupFailure
                                : new AggregateException("Conversation fixture and borrowed writer cleanup failed.", outcome, cleanupFailure);
                        try { context.Features.Set(original); }
                        finally { probe.Finished.TrySetResult(outcome); }
                    }
                    if (cleanupFailure is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(outcome!).Throw();
                }
            });
            next(app);
        };
    }

    private static Task<JsonElement> ReadStateEvent(StreamReader reader, CancellationToken cancellationToken) =>
        ReadNamedEvent(reader, "conversation-state", cancellationToken);

    private static async Task<JsonElement> ReadNamedEvent(
        StreamReader reader,
        string expectedEvent,
        CancellationToken cancellationToken) =>
        (await ReadNamedFrame(reader, expectedEvent, cancellationToken)).Data;

    private static async Task<SseFrame> ReadNamedFrame(
        StreamReader reader,
        string expectedEvent,
        CancellationToken cancellationToken)
    {
        string? id = null;
        string? eventName = null;
        string? data = null;
        var unexpectedEvents = new List<string>();
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException exception)
            {
                var observed = unexpectedEvents.Count == 0
                    ? "none"
                    : string.Join(", ", unexpectedEvents);
                throw new OperationCanceledException(
                    $"Timed out waiting for SSE event '{expectedEvent}'; observed: {observed}.",
                    exception,
                    cancellationToken);
            }
            Assert.NotNull(line);
            if (line.Length == 0)
            {
                if (eventName == expectedEvent && data is not null)
                {
                    using var document = JsonDocument.Parse(data);
                    return new SseFrame(id, document.RootElement.Clone());
                }

                if (eventName is not null) unexpectedEvents.Add(eventName);
                id = null;
                eventName = null;
                data = null;
                continue;
            }

            if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
            if (line.StartsWith("event: ", StringComparison.Ordinal)) eventName = line[7..];
            if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
    }

    private static async Task<OpenSseStream> OpenStream(
        HttpClient client,
        Guid conversationId,
        string? lastEventId)
    {
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/conversations/{conversationId}/events");
        if (lastEventId is not null) request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        return new OpenSseStream(cancellation, response, stream);
    }

    private static void AssertBaselineId(string? id)
    {
        Assert.NotNull(id);
        Assert.Matches("^v1\\.[0-9a-f]{32}\\.[1-9][0-9]*$", id);
    }

    private static void AssertSameEpochAndIncreasing(string earlier, string later)
    {
        AssertBaselineId(earlier);
        AssertBaselineId(later);
        var earlierParts = earlier.Split('.');
        var laterParts = later.Split('.');
        Assert.Equal(earlierParts[1], laterParts[1]);
        Assert.True(long.Parse(laterParts[2]) > long.Parse(earlierParts[2]));
    }

    private static async Task<ConversationResponse> CreateSecondConversation(HttpClient client)
    {
        using var agentsResponse = await client.GetAsync("/api/agents");
        var agents = (await agentsResponse.Content.ReadFromJsonAsync<AgentResponse[]>())!;
        using var response = await client.PostAsJsonAsync(
            $"/api/agents/{agents[0].Id}/conversations", new { title = "Other conversation" });
        return (await response.Content.ReadFromJsonAsync<ConversationResponse>())!;
    }

    private static async Task<Guid[]> InsertNinePendingTools(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid agentId)
    {
        var runId = Guid.NewGuid();
        var toolIds = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var run = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
            VALUES (@run, @owner, @conversation, 'running', clock_timestamp());
            """, connection))
        {
            run.Parameters.AddWithValue("run", runId);
            run.Parameters.AddWithValue("owner", ownerId);
            run.Parameters.AddWithValue("conversation", conversationId);
            await run.ExecuteNonQueryAsync();
        }

        for (var index = 0; index < toolIds.Length; index++)
        {
            await using var tool = new NpgsqlCommand("""
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                    provider_call_id, command, status, requested_at)
                VALUES (
                    @id, @owner, @agent, @conversation, @run, @sequence, @run_sequence,
                    @provider_call_id, 'true', 'pending', clock_timestamp());
                """, connection);
            tool.Parameters.AddWithValue("id", toolIds[index]);
            tool.Parameters.AddWithValue("owner", ownerId);
            tool.Parameters.AddWithValue("agent", agentId);
            tool.Parameters.AddWithValue("conversation", conversationId);
            tool.Parameters.AddWithValue("run", runId);
            tool.Parameters.AddWithValue("sequence", index + 1);
            tool.Parameters.AddWithValue("run_sequence", index + 1);
            tool.Parameters.AddWithValue("provider_call_id", $"call_{index + 1}");
            await tool.ExecuteNonQueryAsync();
        }
        return toolIds;
    }

    private static async Task<Guid> InsertActiveCompactionFollowedByFailures(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        int failureCount = 50)
    {
        var cutoffMessageId = Guid.NewGuid();
        var activeCompactionId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            INSERT INTO messages (
                id, owner_user_id, conversation_id, role, content, created_at)
            VALUES (@cutoff, @owner, @conversation, 'user', 'Historical boundary.',
                    clock_timestamp() - interval '2 hours');

            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                output_rendered_tokens, context_tokens_before, context_tokens_after,
                context_maximum_tokens, context_usage_unit, model, content,
                recent_content, created_at, completed_at, {PostgresTestSupport.CompactionProviderColumns})
            VALUES (@active, @owner, @conversation, 'succeeded',
                    'ordinary_turn', @cutoff, clock_timestamp() - interval '2 hours',
                    1, 100, repeat('a', 64), 20, 150, 70, 200, 'tokens',
                    'summary-model', 'Durable active summary.', '',
                    clock_timestamp() - interval '1 hour',
                    clock_timestamp() - interval '1 hour', {PostgresTestSupport.CompactionProviderValues});
            UPDATE execution_scopes
            SET active_compaction_id = @active
            WHERE conversation_id = @conversation AND owner_user_id = @owner AND kind='ordinary';

            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, status,
                cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                context_tokens_before, context_maximum_tokens, context_usage_unit,
                model, error, created_at, completed_at, {PostgresTestSupport.CompactionProviderColumns})
            SELECT gen_random_uuid(), @owner, @conversation, 'failed',
                   'ordinary_turn', @cutoff, clock_timestamp() - interval '2 hours',
                   1, 100, repeat('b', 64), 150, 200, 'tokens',
                   'summary-model', 'Synthetic compaction failure.',
                   statement_timestamp(),
                   statement_timestamp(), {PostgresTestSupport.CompactionProviderValues}
            FROM generate_series(1, @failure_count) attempt;
            """, connection);
        command.Parameters.AddWithValue("failure_count", failureCount);
        command.Parameters.AddWithValue("cutoff", cutoffMessageId);
        command.Parameters.AddWithValue("active", activeCompactionId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
        return activeCompactionId;
    }

    private static void AssertProviderSnapshot(JsonElement run, ProviderSnapshot expected)
    {
        Assert.Equal(expected.Id, run.GetProperty("providerId").GetGuid());
        Assert.Equal(expected.Name, run.GetProperty("providerName").GetString());
        Assert.Equal(expected.Model, run.GetProperty("providerModel").GetString());
        if (expected.ReasoningEffort is null)
            Assert.Equal(JsonValueKind.Null, run.GetProperty("providerReasoningEffort").ValueKind);
        else
            Assert.Equal(expected.ReasoningEffort,
                run.GetProperty("providerReasoningEffort").GetString());
    }

    private static void AssertNinePendingTools(JsonElement[] tools, Guid[] expectedIds)
    {
        Assert.Equal(9, tools.Length);
        Assert.Equal(expectedIds, tools.Select(tool => tool.GetProperty("id").GetGuid()));
        Assert.Equal(Enumerable.Range(1, 9),
            tools.Select(tool => tool.GetProperty("runSequence").GetInt32()));
        Assert.All(tools, tool =>
        {
            Assert.Equal("pending", tool.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.String, tool.GetProperty("requestedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, tool.GetProperty("startedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, tool.GetProperty("completedAt").ValueKind);
        });
        Assert.Equal(9, tools.Select(tool => tool.GetProperty("id").GetGuid()).Distinct().Count());
    }

    private static async Task<StateFixture> InsertInitialState(
        string connectionString,
        Guid ownerId,
        ConversationResponse conversation,
        Guid otherConversationId)
    {
        var firstMessageId = Guid.NewGuid();
        var secondMessageId = Guid.NewGuid();
        var otherMessageId = Guid.NewGuid();
        var olderRunId = Guid.NewGuid();
        var activeRunId = Guid.NewGuid();
        var otherRunId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content, created_at) VALUES
                (@second_message, @owner, @conversation, 'user', 'second', '2026-01-01 00:00:02+00'),
                (@first_message, @owner, @conversation, 'user', 'first', '2026-01-01 00:00:01+00'),
                (@other_message, @owner, @other_conversation, 'user', 'other secret', '2026-01-01 00:00:00+00');

            INSERT INTO runs (id, owner_user_id, conversation_id, status, created_at, started_at, completed_at) VALUES
                (@latest_run, @owner, @conversation, 'running', '2026-01-01 00:00:04+00', '2026-01-01 00:00:05+00', NULL),
                (@older_run, @owner, @conversation, 'succeeded', '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00'),
                (@other_run, @owner, @other_conversation, 'succeeded', '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00');

            INSERT INTO reasoning_messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, content, created_at)
            VALUES
                (@reasoning, @owner, @conversation, @latest_run, 3, 'initial reasoning', '2026-01-01 00:00:06.5+00'),
                (@other_reasoning, @owner, @other_conversation, @other_run, 1, 'other reasoning secret', '2026-01-01 00:00:06.5+00');

            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id, sequence, run_sequence,
                provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json,
                command, status, stdout, stderr, exit_code, started_at, completed_at)
            VALUES
                (@older_tool, @owner, @agent, @conversation, @older_run, 1, 1,
                 'call_old', @older_provider_turn, 'ask_user',
                 '{"prompt":"Choose an environment.","choices":[{"label":"Staging"},{"label":"Production"}],"allow_custom_response":true}',
                 'printf old', 'succeeded', 'old', '', 0,
                 '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00'),
                (@second_tool, @owner, @agent, @conversation, @latest_run, 2, 2,
                 'call_2', @active_provider_turn, 'write_memory', '{}',
                 'exit 7', 'running', '', '', NULL,
                 '2026-01-01 00:00:07+00', NULL),
                (@first_tool, @owner, @agent, @conversation, @latest_run, 1, 1,
                 'call_1', @active_provider_turn, 'file_read', '{}',
                 'printf hello', 'succeeded', 'hello', '', 0,
                 '2026-01-01 00:00:06+00', '2026-01-01 00:00:06+00');
            """, connection);
        command.Parameters.AddWithValue("first_message", firstMessageId);
        command.Parameters.AddWithValue("second_message", secondMessageId);
        command.Parameters.AddWithValue("other_message", otherMessageId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.AddWithValue("other_conversation", otherConversationId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("older_run", olderRunId);
        command.Parameters.AddWithValue("latest_run", activeRunId);
        command.Parameters.AddWithValue("other_run", otherRunId);
        command.Parameters.AddWithValue("reasoning", Guid.NewGuid());
        command.Parameters.AddWithValue("other_reasoning", Guid.NewGuid());
        command.Parameters.AddWithValue("older_tool", Guid.NewGuid());
        command.Parameters.AddWithValue("first_tool", Guid.NewGuid());
        command.Parameters.AddWithValue("second_tool", Guid.NewGuid());
        command.Parameters.AddWithValue("older_provider_turn", Guid.NewGuid());
        command.Parameters.AddWithValue("active_provider_turn", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();

        await using var providerCommand = new NpgsqlCommand("""
            SELECT provider_id, provider_name, provider_model, provider_reasoning_effort
            FROM runs
            WHERE id = @run_id;
            """, connection);
        providerCommand.Parameters.AddWithValue("run_id", activeRunId);
        await using var providerReader = await providerCommand.ExecuteReaderAsync();
        Assert.True(await providerReader.ReadAsync());
        var provider = new ProviderSnapshot(
            providerReader.GetGuid(0),
            providerReader.GetString(1),
            providerReader.GetString(2),
            providerReader.IsDBNull(3) ? null : providerReader.GetString(3));
        return new StateFixture(olderRunId, activeRunId, provider);
    }

    private static async Task<Guid> PersistUpdate(string connectionString, Guid conversationId, Guid runId)
    {
        var messageId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            BEGIN;
            UPDATE tool_executions
            SET status = 'failed', exit_code = 7, completed_at = clock_timestamp()
            WHERE run_id = @run_id AND sequence = 2;
            INSERT INTO reasoning_messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, content)
            SELECT gen_random_uuid(), owner_user_id, conversation_id, id, 4, 'final reasoning'
            FROM runs
            WHERE id = @run_id AND conversation_id = @conversation_id;
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content, completion_tokens)
            SELECT @message_id, owner_user_id, conversation_id, id, 5, 'assistant', 'assistant done', 215
            FROM runs
            WHERE id = @run_id AND conversation_id = @conversation_id;
            UPDATE runs
            SET status = 'succeeded', completed_at = clock_timestamp()
            WHERE id = @run_id;
            COMMIT;
            """, connection);
        command.Parameters.AddWithValue("message_id", messageId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("run_id", runId);
        await command.ExecuteNonQueryAsync();
        return messageId;
    }

    private static async Task<Guid> InsertDurableMessage(
        string connectionString,
        Guid ownerId,
        Guid conversationId)
    {
        var messageId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO messages (id, owner_user_id, conversation_id, role, content)
            VALUES (@id, @owner, @conversation, 'assistant', 'durable during active deltas');
            """, connection);
        command.Parameters.AddWithValue("id", messageId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
        return messageId;
    }

    private static async Task<Guid> InsertRunningRun(
        string connectionString,
        Guid ownerId,
        Guid conversationId)
    {
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at)
            VALUES (@id, @owner, @conversation, 'running', clock_timestamp());
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
        return runId;
    }

    private static async Task<long> CountApplicationConnections(string connectionString, string applicationName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity WHERE application_name = @application_name;
            """, connection);
        command.Parameters.AddWithValue("application_name", applicationName);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed record ProviderSnapshot(Guid Id, string Name, string Model, string? ReasoningEffort);
    private sealed record StateFixture(Guid OlderRunId, Guid ActiveRunId, ProviderSnapshot Provider);

    private sealed class ObservabilityExecRuntime : IExecRuntime
    {
        internal Guid[] SessionIds { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        internal Guid SessionId => SessionIds[0];
        internal int SessionCount { get; init; } = 1;
        internal Guid AgentId { get; private set; }
        internal Guid RunId { get; private set; }
        internal bool FailListing { get; set; }
        internal string SessionStatus { get; set; } = "running";
        internal TaskCompletionSource ListingFailed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ExecTool.ExecResult> ExecuteAsync(
            ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ReadInteractiveAsync(
            Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            AgentId = agentId;
            RunId = runId;
            if (FailListing)
            {
                ListingFailed.TrySetResult();
                throw new InvalidOperationException("Transient interactive runtime failure.");
            }
            var completedAt = SessionStatus == "running" ? (DateTime?)null : DateTime.UtcNow;
            return Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>(
                SessionIds.Take(SessionCount).Select((sessionId, index) =>
                new InteractiveSessionSummary(
                    sessionId,
                    agentId,
                    runId,
                    index == 0 ? "python3" : "bash",
                    SessionStatus,
                    SessionStatus == "succeeded" ? 0 : null,
                    128,
                    24,
                    80,
                    DateTime.UtcNow,
                    completedAt,
                    null)).ToArray());
        }

        public Task CloseInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
    private sealed record SseFrame(string? Id, JsonElement Data);

    private sealed class OpenSseStream(
        CancellationTokenSource cancellation,
        HttpResponseMessage response,
        Stream stream) : IDisposable
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal Stream Stream { get; } = stream;

        public void Dispose()
        {
            Cancellation.Cancel();
            response.Dispose();
            Cancellation.Dispose();
        }
    }

    /// <summary>One of ConversationEventsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationEventsCases
    {
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CapturedProgressFromAnOlderBoundaryCannotBlockOrOverwriteTheNewerTurn(bool oldWasReset)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-captured-progress-{Guid.NewGuid():N}", "SSE captured progress"));
            var barrier = new CapturedProgressWriteBarrier();
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, user, configureServices: services =>
                    services.AddSingleton<IStartupFilter>(new CapturedProgressStartupFilter(barrier)));
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var run = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, run));
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                cancellation.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true",
                        HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    response.EnsureSuccessStatusCode();
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                    await ReadStateEvent(reader, cancellation.Token);
                    await ReadNamedFrame(reader, "assistant-reset", cancellation.Token);
                    if (!oldWasReset)
                        for (var sequence = 1; sequence <= 2; sequence++)
                        {
                            broadcaster.PublishProviderProgress(user.Id, conversation.Id, run,
                                new(HarnessProviderProgressPhase.InputProcessing, 100, 0, sequence, 1));
                            Assert.Equal(sequence, (await ReadNamedFrame(reader, "provider-progress", cancellation.Token))
                                .Data.GetProperty("sequence").GetInt64());
                        }

                    // Tool-write admission occurs only after all four pending reads
                    // exist. Hold actual HTTP output while an earlier progress read
                    // consumes its item, then replace its queued delta baselines.
                    var progress = ExactSseProgressStream(broadcaster, user.Id, conversation.Id);
                    broadcaster.PublishToolCallStarted(user.Id, conversation.Id, run, new("held-tool", "exec"));
                    await barrier.Entered.Task.WaitAsync(cancellation.Token);
                    if (oldWasReset) broadcaster.ResetProviderTurn(user.Id, conversation.Id, run);
                    else broadcaster.PublishProviderProgress(user.Id, conversation.Id, run,
                        new(HarnessProviderProgressPhase.InputProcessing, 100, 0, 3, 1));
                    await WaitForCapturedProgressAsync(progress, oldWasReset, cancellation.Token);
                    broadcaster.ResetProviderTurn(user.Id, conversation.Id, run);
                    broadcaster.PublishProviderProgress(user.Id, conversation.Id, run,
                        new(HarnessProviderProgressPhase.InputProcessing, 200, 0, 1, 1));
                    barrier.Release.TrySetResult();

                    var reset = (await ReadNamedFrame(reader, "provider-progress", cancellation.Token)).Data;
                    Assert.True(reset.GetProperty("reset").GetBoolean());
                    Assert.Equal(0, reset.GetProperty("sequence").GetInt64());
                    var fresh = (await ReadNamedFrame(reader, "provider-progress", cancellation.Token)).Data;
                    Assert.False(fresh.GetProperty("reset").GetBoolean());
                    Assert.Equal(1, fresh.GetProperty("sequence").GetInt64());
                    Assert.Equal(200, fresh.GetProperty("totalInputTokens").GetInt64());

                    using var saved = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
                        new { content = "Durable state after superseded progress." }, cancellation.Token);
                    saved.EnsureSuccessStatusCode();
                    var durable = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                    Assert.Contains(durable.GetProperty("messages").EnumerateArray(),
                        item => item.GetProperty("content").GetString() == "Durable state after superseded progress.");
                    if (oldWasReset)
                    {
                        string? line;
                        do { line = await reader.ReadLineAsync(cancellation.Token); Assert.NotNull(line); }
                        while (line != ": heartbeat");
                    }
                }
                finally { barrier.Release.TrySetResult(); cancellation.Cancel(); }
            }
            finally { barrier.Release.TrySetResult(); await PostgresTestSupport.DeleteUsers(cs, user.Id); }
        }

        [PostgreSqlTheory]
        [InlineData("io-held")]
        [InlineData("already-canceled-callback-fault")]
        [InlineData("foreign-cancellation")]
        [InlineData("producer-fault")]
        public async Task ActualConversationStreamJoinsItsReadsTimerAndFirstCancellationReceipt(string scenario)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-retirement-{Guid.NewGuid():N}", "SSE retirement"));
            using var probe = new ConversationRetirementProbe();
            using var foreign = new CancellationTokenSource();
            var primary = scenario == "foreign-cancellation"
                ? (Exception)new OperationCanceledException(foreign.Token)
                : new IOException("Controlled conversation socket failure.");
            var callbackFailure = new InvalidOperationException("Controlled conversation cancellation callback failure.");
            var producerFailure = new InvalidOperationException("Controlled conversation activity producer failure.");
            probe.Primary = primary;
            if (scenario == "io-held") probe.Callback = () => Assert.True(probe.ReleaseCancellation.Wait(TimeSpan.FromSeconds(10)));
            if (scenario == "already-canceled-callback-fault") probe.Callback = () => throw callbackFailure;
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, user, configureServices: services =>
                    services.AddSingleton<IStartupFilter>(new ConversationRetirementStartupFilter(probe)));
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var run = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, run));
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                cancellation.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true",
                        HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    response.EnsureSuccessStatusCode();
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                    await ReadStateEvent(reader, cancellation.Token);
                    await ReadNamedFrame(reader, "assistant-reset", cancellation.Token);
                    var subscriber = ExactSseSubscriber(broadcaster, user.Id, conversation.Id);
                    const System.Reflection.BindingFlags memberFlags = System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                    object SubscriberProperty(string name) => subscriber.GetType().GetProperty(name, memberFlags)!.GetValue(subscriber)!;
                    var delta = (System.Threading.Channels.Channel<AssistantDeltaBroadcaster.DeltaEvent>)SubscriberProperty("Channel");
                    var tools = (System.Threading.Channels.Channel<AssistantDeltaBroadcaster.ToolCallStartedEvent>)SubscriberProperty("ToolCalls");
                    var durable = (System.Threading.Channels.Channel<bool>)SubscriberProperty("DurableStateChanges");
                    var progress = (AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ProviderProgressEvent>)SubscriberProperty("ProviderProgress");
                    var progressAvailable = (System.Threading.Channels.Channel<bool>)progress.GetType()
                        .GetField("_available", memberFlags)!.GetValue(progress)!;
                    var toolProgress = (AssistantDeltaBroadcaster.LatestEventStream<AssistantDeltaBroadcaster.ToolProgressEvent>)SubscriberProperty("ToolProgress");
                    var toolProgressAvailable = (System.Threading.Channels.Channel<bool>)toolProgress.GetType()
                        .GetField("_available", memberFlags)!.GetValue(toolProgress)!;
                    broadcaster.PublishToolCallStarted(user.Id, conversation.Id, run, new("retiring-tool", "exec"));
                    await probe.WriteEntered.Task.WaitAsync(cancellation.Token);
                    Assert.NotEqual(probe.Context!.RequestAborted, probe.OwnerToken);
                    if (scenario == "already-canceled-callback-fault")
                    {
                        probe.Context.Abort();
                        await probe.CancellationEntered.Task.WaitAsync(cancellation.Token);
                    }
                    if (scenario == "producer-fault")
                        Assert.True(delta.Writer.TryComplete(producerFailure));
                    probe.ReleaseWrite.TrySetResult();
                    await probe.CancellationEntered.Task.WaitAsync(cancellation.Token);
                    if (scenario == "io-held")
                    {
                        Assert.False(probe.Finished.Task.IsCompleted);
                        probe.ReleaseCancellation.Set();
                    }
                    var outcome = await probe.Finished.Task.WaitAsync(cancellation.Token);
                    Assert.True(probe.OwnerToken.IsCancellationRequested);
                    if (scenario == "io-held") Assert.Null(outcome);
                    else if (scenario == "foreign-cancellation") Assert.Same(primary, outcome);
                    else
                    {
                        var causes = Assert.IsType<AggregateException>(outcome).Flatten().InnerExceptions;
                        Assert.Contains(primary, causes);
                        if (scenario == "already-canceled-callback-fault") Assert.Contains(callbackFailure, causes);
                        else Assert.Contains(causes, error => error is System.Threading.Channels.ChannelClosedException closed
                            && ReferenceEquals(closed.InnerException, producerFailure));
                    }
                    // The request returns after the actual subscriber's five channel
                    // owners retire; no replacement channel is used as an oracle.
                    Task[] completions = [delta.Reader.Completion, tools.Reader.Completion,
                        durable.Reader.Completion, progressAvailable.Reader.Completion, toolProgressAvailable.Reader.Completion];
                    for (var index = 0; index < completions.Length; index++)
                    {
                        var completion = completions[index];
                        if (scenario == "producer-fault" && index == 0)
                            Assert.Same(producerFailure, await Assert.ThrowsAsync<InvalidOperationException>(
                                () => completion.WaitAsync(cancellation.Token)));
                        else await completion.WaitAsync(cancellation.Token);
                        Assert.True(completion.IsCompleted);
                    }
                }
                finally { probe.ReleaseWrite.TrySetResult(); probe.ReleaseCancellation.Set(); cancellation.Cancel(); }
            }
            finally { probe.ReleaseWrite.TrySetResult(); probe.ReleaseCancellation.Set(); await PostgresTestSupport.DeleteUsers(cs, user.Id); }
        }

        [PostgreSqlFact]
        public async Task SnapshotCarriesRealUnsettledLeaseAndPreSummaryFailureContracts()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(cs, $"sse-maintenance-{Guid.NewGuid():N}", "SSE maintenance owner");
            var owner = await TestDatabase.InitializeAsync(configuration);
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var run = Guid.NewGuid(); var tool = Guid.NewGuid(); var job = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using (var insert = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status)
                        VALUES(@run,@owner,@conversation,'succeeded');
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,command,status)
                        VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'background-fixture','true','pending');
                    INSERT INTO exec_jobs(id,owner_user_id,agent_id,conversation_id,originating_run_id,
                        tool_execution_id,command,status,started_at,completed_at)
                        VALUES(@job,@owner,@agent,@conversation,@run,@tool,'true','cancelled',clock_timestamp(),clock_timestamp());
                    """, connection))
                {
                    insert.Parameters.AddWithValue("run", run); insert.Parameters.AddWithValue("owner", owner.Id);
                    insert.Parameters.AddWithValue("conversation", conversation.Id); insert.Parameters.AddWithValue("agent", conversation.AgentId);
                    insert.Parameters.AddWithValue("tool", tool); insert.Parameters.AddWithValue("job", job);
                    await insert.ExecuteNonQueryAsync();
                }
                await using var scopeQuery = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run", connection);
                scopeQuery.Parameters.AddWithValue("run", run);
                var scope = Assert.IsType<Guid>(await scopeQuery.ExecuteScalarAsync());
                await ConversationMaintenanceFailures.RecordAsync(cs, owner.Id, conversation.Id, scope,
                    "conversation", "measurement", null, new ProviderContextDiagnosticException("private input"), CancellationToken.None);
                using var stream = await OpenStream(client, conversation.Id, null);
                using var reader = new StreamReader(stream.Stream);
                var snapshot = (await ReadNamedFrame(reader, "conversation-state", stream.Cancellation.Token)).Data;
                var observed = Assert.Single(snapshot.GetProperty("execJobs").EnumerateArray());
                Assert.Equal(job, observed.GetProperty("id").GetGuid());
                var scheduling = observed.GetProperty("scheduling");
                Assert.Equal("finite", scheduling.GetProperty("lane").GetString());
                Assert.True(scheduling.GetProperty("leaseHeld").GetBoolean());
                Assert.Equal("unconfirmed", scheduling.GetProperty("settlement").GetString());
                Assert.Equal(JsonValueKind.Null, scheduling.GetProperty("serviceReady").ValueKind);
                Assert.Equal(1, scheduling.GetProperty("capacity").GetProperty("ownerOutstanding").GetInt64());
                var failure = Assert.Single(snapshot.GetProperty("maintenanceFailures").EnumerateArray());
                Assert.Equal("failed", failure.GetProperty("state").GetString());
                Assert.Equal("measurement", failure.GetProperty("phase").GetString());
                Assert.DoesNotContain("private", failure.GetProperty("diagnostic").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task Stream_HidesMissingAndAnotherUsersConversationsBeforeOpening()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var firstUser = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-owner-a-{Guid.NewGuid():N}", "SSE Owner A"));
            var secondUser = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-owner-b-{Guid.NewGuid():N}", "SSE Owner B"));

            try
            {
                await using var firstFactory = new DatabaseApplicationFactory(connectionString, firstUser);
                await using var secondFactory = new DatabaseApplicationFactory(connectionString, secondUser);
                using var firstClient = firstFactory.CreateClient();
                using var secondClient = secondFactory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(firstClient);

                using var missing = await firstClient.GetAsync($"/api/conversations/{Guid.NewGuid()}/events");
                using var notOwned = await secondClient.GetAsync($"/api/conversations/{conversation.Id}/events");

                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, notOwned.StatusCode);
                Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
                Assert.Equal("application/json", notOwned.Content.Headers.ContentType?.MediaType);
                Assert.NotEqual("text/event-stream", missing.Content.Headers.ContentType?.MediaType);
                Assert.NotEqual("text/event-stream", notOwned.Content.Headers.ContentType?.MediaType);
                Assert.DoesNotContain("event:", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.DoesNotContain("event:", await notOwned.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, firstUser.Id, secondUser.Id);
            }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PartialWindowRepairsOnlyUncoveredToolChangesWhenNegotiated(bool targeted)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(cs, $"sse-targeted-history-{Guid.NewGuid():N}", "SSE History Owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, user);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var tools = await FeatureEndpointTests.InsertToolRows(cs, user.Id, conversation,
                    Enumerable.Range(1, 101).Select(index =>
                        new FeatureEndpointTests.ToolRow($"tool-{index}", "succeeded", "original", "", 5)).ToArray());
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var token = deadline.Token;
                async Task<string> ReadVersion() =>
                    (await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{conversation.Id}/history?limit=200", token)).GetProperty("version").GetString()!;
                static long Number(string version) => long.Parse(version.Split('.')[1]);
                var beforeChange = await ReadVersion();
                broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);
                var afterChange = await ReadVersion();
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events?liveWindow=true&targetedHistory={targeted.ToString().ToLowerInvariant()}",
                    HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
                if (targeted)
                {
                    // It precedes the baseline, so that a client knows which of its reads the partial baseline leaves whole.
                    Assert.Equal("retry: 2000", await reader.ReadLineAsync(token));
                    Assert.Equal("event: history-version", await reader.ReadLineAsync(token));
                    var last = JsonDocument.Parse((await reader.ReadLineAsync(token))!["data: ".Length..]).RootElement;
                    Assert.Equal(conversation.Id, last.GetProperty("conversationId").GetGuid());
                    var lastChange = last.GetProperty("version").GetString()!;
                    Assert.Equal(afterChange.Split('.')[0], lastChange.Split('.')[0]);
                    Assert.True(Number(beforeChange) < Number(lastChange) && Number(lastChange) <= Number(afterChange));
                }
                var initial = (await ReadNamedFrame(reader, "conversation-state", token)).Data;
                Assert.False(initial.GetProperty("coverage").GetProperty("historyComplete").GetBoolean());
                Assert.Equal(targeted, initial.TryGetProperty("targetedHistoryInvalidation", out var capability) && capability.GetBoolean());
                Assert.DoesNotContain(initial.GetProperty("toolExecutions").EnumerateArray(),
                    tool => tool.GetProperty("id").GetGuid() == tools[0].Id);
                await ReadNamedFrame(reader, "server-time", token);

                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync(token);
                async Task UpdateReceipt(FeatureEndpointTests.ToolRow tool)
                {
                    await using var command = new NpgsqlCommand("UPDATE tool_executions SET stdout='updated' WHERE id=@id", connection);
                    command.Parameters.AddWithValue("id", tool.Id);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                    broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id, tool.Id);
                }

                await UpdateReceipt(tools[^1]);
                var update = (await ReadNamedFrame(reader, "conversation-state", token)).Data;
                Assert.Contains(update.GetProperty("toolExecutions").EnumerateArray(),
                    tool => tool.GetProperty("id").GetGuid() == tools[^1].Id && tool.GetProperty("stdout").GetString() == "updated");
                await ReadNamedFrame(reader, "server-time", token);
                if (!targeted)
                    await ReadNamedFrame(reader, "conversation-history-invalidated", token);

                // The omitted mutation leaves the transmitted snapshot unchanged.
                // Its server-time must come before any history invalidation.
                await UpdateReceipt(tools[0]);
                Assert.Equal("event: server-time", await reader.ReadLineAsync(token));
                await ReadNamedFrame(reader, "conversation-history-invalidated", token);

                broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);
                await ReadNamedFrame(reader, "conversation-history-invalidated", token);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, user.Id); }
        }

        [PostgreSqlFact]
        public async Task Stream_WithoutToolOutputOmitsOnlyOlderSucceededOutput()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-tool-output-{Guid.NewGuid():N}", "SSE Tool Output User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await FeatureEndpointTests.InsertToolRows(connectionString, user.Id, conversation,
                    new FeatureEndpointTests.ToolRow("old-succeeded", "succeeded", "old \u2192 out", "old err", 600),
                    new FeatureEndpointTests.ToolRow("recent-succeeded", "succeeded", "recent out", "", 5),
                    new FeatureEndpointTests.ToolRow("old-failed", "failed", "failed out", "failed err", 600));

                async Task<Dictionary<string, JsonElement>> FirstSnapshotTools(string query)
                {
                    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var response = await client.GetAsync(
                        $"/api/conversations/{conversation.Id}/events{query}", HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                    using var reader = new StreamReader(stream);
                    var frame = await ReadNamedFrame(reader, "conversation-state", cancellation.Token);
                    return frame.Data.GetProperty("toolExecutions").EnumerateArray()
                        .ToDictionary(row => row.GetProperty("providerCallId").GetString()!, row => row.Clone());
                }

                var outputless = await FirstSnapshotTools("?includeOutput=false");
                Assert.False(outputless["old-succeeded"].TryGetProperty("stdout", out _));
                Assert.False(outputless["old-succeeded"].TryGetProperty("stderr", out _));
                Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("old \u2192 out"), outputless["old-succeeded"].GetProperty("stdoutBytes").GetInt32());
                Assert.Equal(7, outputless["old-succeeded"].GetProperty("stderrBytes").GetInt32());
                Assert.Equal("recent out", outputless["recent-succeeded"].GetProperty("stdout").GetString());
                Assert.Equal("failed err", outputless["old-failed"].GetProperty("stderr").GetString());
                Assert.False(outputless["old-failed"].TryGetProperty("stdoutBytes", out _));

                var live = await FirstSnapshotTools("?includeOutput=false&liveWindow=true");
                Assert.False(live["old-succeeded"].TryGetProperty("stdout", out _));
                Assert.Equal("recent out", live["recent-succeeded"].GetProperty("stdout").GetString());
                Assert.Equal("failed err", live["old-failed"].GetProperty("stderr").GetString());
                var liveFull = await FirstSnapshotTools("?includeOutput=true&liveWindow=true");
                Assert.Equal("old \u2192 out", liveFull["old-succeeded"].GetProperty("stdout").GetString());

                var full = await FirstSnapshotTools("");
                Assert.Equal("old \u2192 out", full["old-succeeded"].GetProperty("stdout").GetString());
                Assert.All(full.Values, row => Assert.False(row.TryGetProperty("stdoutBytes", out _)));

                using var rejected = await client.GetAsync($"/api/conversations/{conversation.Id}/events?includeOutput=maybe");
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
                Assert.Equal("includeOutput must be true or false.", error.RootElement.GetProperty("error").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
        }

        [PostgreSqlFact]
        public async Task Stream_EmitsOrderedInitialSnapshotAndRelevantDurableUpdatesWithoutLeakage()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-state-{Guid.NewGuid():N}", "SSE State User"));

            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var otherConversation = await CreateSecondConversation(client);
                var fixture = await InsertInitialState(connectionString, user.Id, conversation, otherConversation.Id);

                using var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    requestCancellation.Token);

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
                Assert.Contains("no-cache", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
                Assert.Contains("no-store", response.Headers.CacheControl.ToString(), StringComparison.Ordinal);
                Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));

                await using var stream = await response.Content.ReadAsStreamAsync(requestCancellation.Token);
                using var reader = new StreamReader(stream);
                var initialFrame = await ReadNamedFrame(reader, "conversation-state", requestCancellation.Token);
                var initial = initialFrame.Data;
                AssertBaselineId(initialFrame.Id);

                Assert.Equal(conversation.Id, initial.GetProperty("conversationId").GetGuid());
                Assert.Equal(
                    ["first", "second"],
                    initial.GetProperty("messages").EnumerateArray()
                        .Select(message => message.GetProperty("content").GetString()!).ToArray());
                Assert.DoesNotContain(
                    initial.GetProperty("messages").EnumerateArray(),
                    message => message.GetProperty("content").GetString() == "other secret");
                Assert.Equal(
                    ["initial reasoning"],
                    initial.GetProperty("reasoningMessages").EnumerateArray()
                        .Select(message => message.GetProperty("content").GetString()!).ToArray());
                Assert.Equal(3, initial.GetProperty("reasoningMessages")[0].GetProperty("runSequence").GetInt32());
                Assert.DoesNotContain(
                    initial.GetProperty("reasoningMessages").EnumerateArray(),
                    message => message.GetProperty("content").GetString() == "other reasoning secret");
                Assert.Equal(
                    [fixture.OlderRunId, fixture.ActiveRunId],
                    initial.GetProperty("runs").EnumerateArray()
                        .Select(run => run.GetProperty("id").GetGuid()).ToArray());
                Assert.All(initial.GetProperty("runs").EnumerateArray(),
                    run => AssertProviderSnapshot(run, fixture.Provider));
                Assert.False(initial.TryGetProperty("latestRunId", out _));
                Assert.Equal(
                    [1, 1, 2],
                    initial.GetProperty("toolExecutions").EnumerateArray()
                        .Select(tool => tool.GetProperty("sequence").GetInt32()).ToArray());
                Assert.Equal(
                    [fixture.OlderRunId, fixture.ActiveRunId, fixture.ActiveRunId],
                    initial.GetProperty("toolExecutions").EnumerateArray()
                        .Select(tool => tool.GetProperty("runId").GetGuid()).ToArray());
                Assert.Equal(
                    ["ask_user", "file_read", "write_memory"],
                    initial.GetProperty("toolExecutions").EnumerateArray()
                        .Select(tool => tool.GetProperty("providerToolName").GetString()!).ToArray());
                var projectedQuestion = Assert.Single(initial.GetProperty("toolExecutions")[0]
                    .GetProperty("questions").EnumerateArray());
                Assert.Equal("Choose an environment.",
                    projectedQuestion.GetProperty("prompt").GetString());
                Assert.Equal(["Staging", "Production"],
                    projectedQuestion.GetProperty("choices").EnumerateArray()
                        .Select(choice => choice.GetProperty("label").GetString()).ToArray());
                Assert.True(projectedQuestion.GetProperty("allowCustomResponse").GetBoolean());
                Assert.False(initial.GetProperty("toolExecutions")[1].TryGetProperty("questions", out _));
                Assert.All(initial.GetProperty("toolExecutions").EnumerateArray(), tool =>
                    Assert.False(tool.TryGetProperty("providerArgumentsJson", out _)));

                var newMessageId = await PersistUpdate(connectionString, conversation.Id, fixture.ActiveRunId);
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>()
                    .NotifyDurableStateChanged(user.Id, conversation.Id);
                var updatedFrame = await ReadNamedFrame(reader, "conversation-state", requestCancellation.Token);
                var updated = updatedFrame.Data;
                AssertSameEpochAndIncreasing(initialFrame.Id!, updatedFrame.Id!);

                Assert.Equal(
                    ["first", "second", "assistant done"],
                    updated.GetProperty("messages").EnumerateArray()
                        .Select(message => message.GetProperty("content").GetString()!).ToArray());
                Assert.Equal(
                    newMessageId,
                    updated.GetProperty("messages")[2].GetProperty("id").GetGuid());
                Assert.Equal(
                    fixture.ActiveRunId,
                    updated.GetProperty("messages")[2].GetProperty("runId").GetGuid());
                Assert.Equal(215, updated.GetProperty("messages")[2].GetProperty("completionTokens").GetInt64());
                Assert.Equal(JsonValueKind.Null, initial.GetProperty("messages")[0].GetProperty("completionTokens").ValueKind);
                Assert.Equal(
                    ["initial reasoning", "final reasoning"],
                    updated.GetProperty("reasoningMessages").EnumerateArray()
                        .Select(message => message.GetProperty("content").GetString()!).ToArray());
                Assert.Equal(
                    [3, 4],
                    updated.GetProperty("reasoningMessages").EnumerateArray()
                        .Select(message => message.GetProperty("runSequence").GetInt32()).ToArray());
                var latestRun = updated.GetProperty("runs")[1];
                Assert.Equal("succeeded", latestRun.GetProperty("status").GetString());
                Assert.All(updated.GetProperty("runs").EnumerateArray(),
                    run => AssertProviderSnapshot(run, fixture.Provider));
                Assert.Equal(
                    ["succeeded", "succeeded", "failed"],
                    updated.GetProperty("toolExecutions").EnumerateArray()
                        .Select(tool => tool.GetProperty("status").GetString()!).ToArray());
                Assert.All(updated.GetProperty("toolExecutions").EnumerateArray(), tool =>
                    Assert.True(tool.TryGetProperty("providerTurnId", out _)));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_ReportsAllAuthoritativeInteractiveSessionsForTheActiveRunOnly()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(
                    connectionString, $"sse-interactive-{Guid.NewGuid():N}", "SSE Interactive User"));
            var runtime = new ObservabilityExecRuntime { SessionCount = 2 };
            try
            {
                await using var factory = new DatabaseApplicationFactory(
                    connectionString,
                    user,
                    configureServices: services =>
                    {
                        services.RemoveAll<IOwnerRuntimes>();
                        services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
                    });
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var otherConversation = await CreateSecondConversation(client);
                var fixture = await InsertInitialState(
                    connectionString, user.Id, conversation, otherConversation.Id);

                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                using var reader = new StreamReader(stream);
                var frame = await ReadNamedFrame(reader, "conversation-state", cancellation.Token);
                var sessions = frame.Data.GetProperty("interactiveSessions").EnumerateArray().ToArray();

                Assert.Equal(conversation.AgentId, frame.Data.GetProperty("agentId").GetGuid());
                Assert.Equal(runtime.SessionIds, sessions
                    .Select(session => session.GetProperty("sessionId").GetGuid()).ToArray());
                Assert.All(sessions, session =>
                {
                    Assert.Equal(fixture.ActiveRunId, session.GetProperty("runId").GetGuid());
                    Assert.Equal("running", session.GetProperty("status").GetString());
                });
                Assert.Equal(conversation.AgentId, runtime.AgentId);
                Assert.Equal(fixture.ActiveRunId, runtime.RunId);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_PreservesLiveInteractiveSessionAcrossTransientRuntimeFailure()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(
                    connectionString, $"sse-interactive-retry-{Guid.NewGuid():N}",
                    "SSE Interactive Retry User"));
            var runtime = new ObservabilityExecRuntime();
            try
            {
                await using var factory = new DatabaseApplicationFactory(
                    connectionString,
                    user,
                    configureServices: services =>
                    {
                        services.RemoveAll<IOwnerRuntimes>();
                        services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
                    });
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var otherConversation = await CreateSecondConversation(client);
                _ = await InsertInitialState(
                    connectionString, user.Id, conversation, otherConversation.Id);

                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                using var reader = new StreamReader(stream);
                var initial = await ReadNamedFrame(reader, "conversation-state", cancellation.Token);
                Assert.Equal("running", Assert.Single(initial.Data.GetProperty("interactiveSessions")
                    .EnumerateArray()).GetProperty("status").GetString());

                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                runtime.FailListing = true;
                broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);
                await runtime.ListingFailed.Task.WaitAsync(cancellation.Token);
                runtime.FailListing = false;
                runtime.SessionStatus = "succeeded";
                broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);

                var recovered = await ReadNamedFrame(reader, "conversation-state", cancellation.Token);
                var session = Assert.Single(recovered.Data.GetProperty("interactiveSessions")
                    .EnumerateArray());
                Assert.Equal("succeeded", session.GetProperty("status").GetString());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CompactionHistoryPagesCoverTimestampTiesAndRejectForeignCursors()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"compaction-pages-{Guid.NewGuid():N}", "Compaction Pages"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var otherConversation = await PostgresTestSupport.CreateConversation(client);
                var activeId = await InsertActiveCompactionFollowedByFailures(
                    connectionString, user.Id, conversation.Id, 120);
                var foreignId = await InsertActiveCompactionFollowedByFailures(
                    connectionString, user.Id, otherConversation.Id);
                var expected = new List<Guid>();
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT id FROM conversation_compactions WHERE conversation_id=@conversation
                        ORDER BY created_at, id
                        """, connection);
                    command.Parameters.AddWithValue("conversation", conversation.Id);
                    await using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) expected.Add(reader.GetGuid(0));
                }

                var path = $"/api/conversations/{conversation.Id}/compactions";
                var initial = await client.GetFromJsonAsync<JsonElement[]>(path);
                Assert.Equal(50, initial!.Length);
                Assert.Contains(initial, row => row.GetProperty("id").GetGuid() == activeId);
                var loaded = new List<Guid>();
                string query = "?history=true";
                foreach (var count in new[] { 50, 50, 21, 0 })
                {
                    var page = await client.GetFromJsonAsync<JsonElement[]>(path + query);
                    Assert.Equal(count, page!.Length);
                    var ids = page.Select(row => row.GetProperty("id").GetGuid()).ToArray();
                    Assert.Equal(expected.Skip(Math.Max(0, expected.Count - loaded.Count - count)).Take(count), ids);
                    loaded.InsertRange(0, ids);
                    if (ids.Length > 0) query = $"?beforeId={ids[0]}";
                }
                Assert.Equal(expected, loaded);
                Assert.Equal(121, loaded.Distinct().Count());
                using var missing = await client.GetAsync(path + $"?beforeId={Guid.NewGuid()}");
                using var foreign = await client.GetAsync(path + $"?beforeId={foreignId}");
                using var wrongConversation = await client.GetAsync(
                    $"/api/conversations/{Guid.NewGuid()}/compactions?beforeId={activeId}");
                using var malformed = await client.GetAsync(path + "?beforeId=invalid");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, wrongConversation.StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            }
            finally { await PostgresTestSupport.DeleteUsers(connectionString, user.Id); }
        }

        [PostgreSqlFact]
        public async Task RestAndStreamAlwaysIncludeTheActiveCompactionWithinTheBoundedLifecycle()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(
                    connectionString, $"sse-active-compaction-{Guid.NewGuid():N}",
                    "SSE Compaction User"));

            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var activeCompactionId = await InsertActiveCompactionFollowedByFailures(
                    connectionString, user.Id, conversation.Id);

                var rest = await client.GetFromJsonAsync<JsonElement[]>(
                    $"/api/conversations/{conversation.Id}/compactions");
                Assert.Equal(50, rest!.Length);
                Assert.Contains(rest, item =>
                    item.GetProperty("id").GetGuid() == activeCompactionId
                    && item.GetProperty("active").GetBoolean());

                var stream = await OpenStream(client, conversation.Id, null);
                await using var responseStream = stream.Stream;
                using var reader = new StreamReader(responseStream);
                var snapshot = await ReadNamedFrame(
                    reader, "conversation-state", stream.Cancellation.Token);
                var compactions = snapshot.Data.GetProperty("compactions")
                    .EnumerateArray().ToArray();
                Assert.Equal(50, compactions.Length);
                Assert.Contains(compactions, item =>
                    item.GetProperty("id").GetGuid() == activeCompactionId
                    && item.GetProperty("active").GetBoolean());
                stream.Dispose();
                // A failed first attempt or an invalidated summary can leave history
                // without an active compaction. Both transports must still load it.
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var clearActive = new NpgsqlCommand(
                        "UPDATE execution_scopes SET active_compaction_id = NULL WHERE conversation_id = @conversation AND kind='ordinary'", connection);
                    clearActive.Parameters.AddWithValue("conversation", conversation.Id);
                    Assert.Equal(1, await clearActive.ExecuteNonQueryAsync());
                }

                var inactiveRest = await client.GetFromJsonAsync<JsonElement[]>(
                    $"/api/conversations/{conversation.Id}/compactions");
                Assert.Equal(50, inactiveRest!.Length);
                Assert.All(inactiveRest, item => Assert.False(item.GetProperty("active").GetBoolean()));

                using var inactiveStream = await OpenStream(client, conversation.Id, null);
                using var inactiveReader = new StreamReader(inactiveStream.Stream);
                var inactiveSnapshot = await ReadNamedFrame(
                    inactiveReader, "conversation-state", inactiveStream.Cancellation.Token);
                var inactiveCompactions = inactiveSnapshot.Data.GetProperty("compactions")
                    .EnumerateArray().ToArray();
                Assert.Equal(50, inactiveCompactions.Length);
                Assert.All(inactiveCompactions, item => Assert.False(item.GetProperty("active").GetBoolean()));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_EmitsOwnedTransientDeltaAndResetBetweenDurableNotifications()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-delta-{Guid.NewGuid():N}", "SSE Delta User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, runId));
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                using var reader = new StreamReader(stream);
                await ReadStateEvent(reader, cancellation.Token);
                var resetFrame = await ReadNamedFrame(reader, "assistant-reset", cancellation.Token);
                var reset = resetFrame.Data;
                AssertBaselineId(resetFrame.Id);
                Assert.Equal(runId, reset.GetProperty("runId").GetGuid());
                Assert.True(reset.GetProperty("reset").GetBoolean());

                broadcaster.PublishProviderProgress(user.Id, conversation.Id, runId, new(
                    HarnessProviderProgressPhase.InputProcessing, 12, 4, 8, 25.5));
                var progressFrame = await ReadNamedFrame(
                    reader, "provider-progress", cancellation.Token);
                Assert.Null(progressFrame.Id);
                Assert.Equal(conversation.Id,
                    progressFrame.Data.GetProperty("conversationId").GetGuid());
                Assert.Equal(runId, progressFrame.Data.GetProperty("runId").GetGuid());
                Assert.Equal("input_processing",
                    progressFrame.Data.GetProperty("phase").GetString());
                Assert.False(progressFrame.Data.GetProperty("reset").GetBoolean());
                Assert.Equal(12, progressFrame.Data.GetProperty("totalInputTokens").GetInt64());
                Assert.Equal(4, progressFrame.Data.GetProperty("cachedInputTokens").GetInt64());
                Assert.Equal(8, progressFrame.Data.GetProperty("processedInputTokens").GetInt64());
                Assert.Equal(25.5,
                    progressFrame.Data.GetProperty("elapsedMilliseconds").GetDouble());

                broadcaster.PublishReasoning(user.Id, conversation.Id, runId, "thinking");
                var reasoningBaseline = await ReadNamedFrame(
                    reader, "assistant-reset", cancellation.Token);
                Assert.True(reasoningBaseline.Data.GetProperty("reasoning").GetBoolean());
                var reasoningDelta = await ReadNamedFrame(
                    reader, "assistant-delta", cancellation.Token);
                Assert.True(reasoningDelta.Data.GetProperty("reasoning").GetBoolean());

                broadcaster.ResetProviderTurn(user.Id, conversation.Id, runId);
                var providerBoundary = await ReadNamedFrame(
                    reader, "assistant-reset", cancellation.Token);
                Assert.True(providerBoundary.Data.GetProperty("reset").GetBoolean());
                Assert.False(providerBoundary.Data.GetProperty("reasoning").GetBoolean());
                var reasoningBoundary = await ReadNamedFrame(
                    reader, "assistant-reset", cancellation.Token);
                Assert.True(reasoningBoundary.Data.GetProperty("reasoning").GetBoolean());
                var progressReset = await ReadNamedFrame(
                    reader, "provider-progress", cancellation.Token);
                Assert.True(progressReset.Data.GetProperty("reset").GetBoolean());
                Assert.Equal(0, progressReset.Data.GetProperty("sequence").GetInt64());
                Assert.False(progressReset.Data.TryGetProperty("phase", out _));

                broadcaster.PublishToolCallStarted(
                    user.Id, conversation.Id, runId,
                    new HarnessToolCallStart("call-live", "exec"));
                var toolFrame = await ReadNamedFrame(
                    reader, "tool-call-started", cancellation.Token);
                Assert.Null(toolFrame.Id);
                Assert.Equal(conversation.Id,
                    toolFrame.Data.GetProperty("conversationId").GetGuid());
                Assert.Equal(runId, toolFrame.Data.GetProperty("runId").GetGuid());
                Assert.Equal(1, toolFrame.Data.GetProperty("sequence").GetInt64());
                Assert.Equal("call-live",
                    toolFrame.Data.GetProperty("providerCallId").GetString());
                Assert.Equal("exec", toolFrame.Data.GetProperty("name").GetString());

                broadcaster.Publish(user.Id, conversation.Id, runId, "partial");
                var deltaFrame = await ReadNamedFrame(reader, "assistant-delta", cancellation.Token);
                var delta = deltaFrame.Data;
                Assert.Null(deltaFrame.Id);
                Assert.Equal(conversation.Id, delta.GetProperty("conversationId").GetGuid());
                Assert.Equal(runId, delta.GetProperty("runId").GetGuid());
                Assert.Equal(1, delta.GetProperty("sequence").GetInt64());
                Assert.Equal("partial", delta.GetProperty("text").GetString());

                broadcaster.Complete(user.Id, conversation.Id, runId);
                var completionFrame = await ReadNamedFrame(reader, "assistant-reset", cancellation.Token);
                var completion = completionFrame.Data;
                AssertSameEpochAndIncreasing(resetFrame.Id!, completionFrame.Id!);
                Assert.True(completion.GetProperty("complete").GetBoolean());
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        // Whoever watches, from the first piece or from the middle, has the call's text so far; a recorded call ends before the state that has it.
        [PostgreSqlFact]
        public async Task Stream_EmitsACallWhileItIsWrittenAndItsEndBeforeTheState()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-call-{Guid.NewGuid():N}", "SSE Call User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, runId));
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                async Task<StreamReader> OpenAsync()
                {
                    var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events", HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                    await ReadStateEvent(reader, cancellation.Token);
                    return reader;
                }
                async Task AssertPieceAsync(StreamReader reader, string? providerCallId, long offset, string text, string? ended = null)
                {
                    var frame = await ReadNamedFrame(reader, "tool-call-delta", cancellation.Token);
                    Assert.Null(frame.Id);
                    Assert.Equal(JsonSerializer.Serialize(new { conversationId = conversation.Id, runId, call = 1, providerCallId, name = "exec", offset, text, ended }),
                        JsonSerializer.Serialize(frame.Data));
                }

                using var first = await OpenAsync();
                broadcaster.PublishToolCallDelta(user.Id, conversation.Id, runId, new(0, null, "exec", "ab"));
                await AssertPieceAsync(first, null, 0, "ab");
                broadcaster.PublishToolCallDelta(user.Id, conversation.Id, runId, new(0, "call-live", null, "cd"));
                await AssertPieceAsync(first, "call-live", 2, "cd");
                using var second = await OpenAsync();
                await AssertPieceAsync(second, "call-live", 0, "abcd");

                await InsertDurableMessage(connectionString, user.Id, conversation.Id);
                broadcaster.AcknowledgeToolCallStarted(user.Id, conversation.Id, runId, "call-live");
                broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);
                foreach (var reader in new[] { first, second })
                {
                    await AssertPieceAsync(reader, "call-live", 4, "", "kept");
                    await ReadStateEvent(reader, cancellation.Token);
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_ReconnectIgnoresLastEventIdAndEmitsFreshSnapshotAndActiveResetBaselines()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-reconnect-{Guid.NewGuid():N}", "SSE Reconnect User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, runId));
                broadcaster.Publish(user.Id, conversation.Id, runId, "accumulated");
                broadcaster.PublishProviderProgress(user.Id, conversation.Id, runId, new(
                    HarnessProviderProgressPhase.InputProcessing, 12, 4, 12, 30));

                var first = await OpenStream(client, conversation.Id, null);
                await using var firstStream = first.Stream;
                using var firstReader = new StreamReader(firstStream);
                var firstState = await ReadNamedFrame(firstReader, "conversation-state", first.Cancellation.Token);
                var firstReset = await ReadNamedFrame(firstReader, "assistant-reset", first.Cancellation.Token);
                var firstProgress = await ReadNamedFrame(
                    firstReader, "provider-progress", first.Cancellation.Token);
                AssertBaselineId(firstState.Id);
                AssertSameEpochAndIncreasing(firstState.Id!, firstReset.Id!);
                Assert.Equal("accumulated", firstReset.Data.GetProperty("text").GetString());
                Assert.Equal(12,
                    firstProgress.Data.GetProperty("processedInputTokens").GetInt64());
                first.Dispose();

                var reconnect = await OpenStream(
                    client, conversation.Id, "v1.00000000000000000000000000000000.999999");
                await using var reconnectStream = reconnect.Stream;
                using var reconnectReader = new StreamReader(reconnectStream);
                var reconnectState = await ReadNamedFrame(
                    reconnectReader, "conversation-state", reconnect.Cancellation.Token);
                var reconnectReset = await ReadNamedFrame(
                    reconnectReader, "assistant-reset", reconnect.Cancellation.Token);
                var reconnectProgress = await ReadNamedFrame(
                    reconnectReader, "provider-progress", reconnect.Cancellation.Token);

                AssertSameEpochAndIncreasing(firstReset.Id!, reconnectState.Id!);
                AssertSameEpochAndIncreasing(reconnectState.Id!, reconnectReset.Id!);
                Assert.Equal(conversation.Id, reconnectState.Data.GetProperty("conversationId").GetGuid());
                Assert.Equal("accumulated", reconnectReset.Data.GetProperty("text").GetString());
                Assert.Equal(12,
                    reconnectProgress.Data.GetProperty("processedInputTokens").GetInt64());
                reconnect.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task RestAndReconnectSnapshotsProjectAllNineToolsOnceInStableRunOrder()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-nine-tools-{Guid.NewGuid():N}", "SSE Nine Tools User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var expectedIds = await InsertNinePendingTools(
                    connectionString, user.Id, conversation.Id, conversation.AgentId);

                var rest = await client.GetFromJsonAsync<JsonElement[]>(
                    $"/api/conversations/{conversation.Id}/tool-executions");
                AssertNinePendingTools(rest!, expectedIds);

                var first = await OpenStream(client, conversation.Id, null);
                await using var firstStream = first.Stream;
                using var firstReader = new StreamReader(firstStream);
                var firstState = await ReadNamedFrame(
                    firstReader, "conversation-state", first.Cancellation.Token);
                AssertBaselineId(firstState.Id);
                AssertNinePendingTools(
                    firstState.Data.GetProperty("toolExecutions").EnumerateArray().ToArray(), expectedIds);
                first.Dispose();

                var reconnect = await OpenStream(client, conversation.Id, firstState.Id);
                await using var reconnectStream = reconnect.Stream;
                using var reconnectReader = new StreamReader(reconnectStream);
                var reconnectState = await ReadNamedFrame(
                    reconnectReader, "conversation-state", reconnect.Cancellation.Token);
                AssertSameEpochAndIncreasing(firstState.Id!, reconnectState.Id!);
                AssertNinePendingTools(
                    reconnectState.Data.GetProperty("toolExecutions").EnumerateArray().ToArray(), expectedIds);
                reconnect.Dispose();
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_EmitsFailedTerminalStateOnlyAfterFailureCommit()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-failure-{Guid.NewGuid():N}", "SSE Failure User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = await InsertRunningRun(connectionString, user.Id, conversation.Id);
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                using var reader = new StreamReader(stream);
                var initial = await ReadStateEvent(reader, cancellation.Token);
                Assert.Equal("running", initial.GetProperty("runs")[0].GetProperty("status").GetString());

                await RunWorker.MarkFailedAsync(
                    connectionString,
                    user.Id,
                    runId,
                    "synthetic failure",
                    cancellation.Token,
                    factory.Services.GetRequiredService<AssistantDeltaBroadcaster>());

                var terminal = await ReadStateEvent(reader, cancellation.Token);
                var run = Assert.Single(terminal.GetProperty("runs").EnumerateArray());
                Assert.Equal("failed", run.GetProperty("status").GetString());
                Assert.Equal("synthetic failure", run.GetProperty("error").GetString());
                Assert.NotEqual(JsonValueKind.Null, run.GetProperty("completedAt").ValueKind);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_EmitsNotifiedDurableStatePromptlyWhileDeltasRemainContinuouslyActive()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(connectionString, $"sse-cadence-{Guid.NewGuid():N}", "SSE Cadence User"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = Guid.NewGuid();
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                Assert.True(broadcaster.Start(user.Id, conversation.Id, runId));
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                using var reader = new StreamReader(stream);
                await ReadStateEvent(reader, cancellation.Token);
                await ReadNamedEvent(reader, "assistant-reset", cancellation.Token);

                using var producerCancellation = new CancellationTokenSource();
                var producer = Task.Run(async () =>
                {
                    for (var index = 0; index < 150; index++)
                    {
                        broadcaster.Publish(user.Id, conversation.Id, runId, "x");
                        await Task.Delay(15, producerCancellation.Token);
                    }
                }, producerCancellation.Token);
                try
                {
                    await Task.Delay(100, cancellation.Token);
                    var startedAt = DateTime.UtcNow;
                    var messageId = await InsertDurableMessage(connectionString, user.Id, conversation.Id);
                    broadcaster.NotifyDurableStateChanged(user.Id, conversation.Id);
                    using var promptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                    promptCancellation.CancelAfter(TimeSpan.FromMilliseconds(750));
                    var reconciled = await ReadStateEvent(reader, promptCancellation.Token);

                    Assert.Contains(reconciled.GetProperty("messages").EnumerateArray(),
                        message => message.GetProperty("id").GetGuid() == messageId);
                    Assert.True(DateTime.UtcNow - startedAt < TimeSpan.FromMilliseconds(750),
                        "Durable state should follow commit notification rather than a polling cadence.");
                    Assert.False(producer.IsCompleted,
                        "Durable notification must be handled before the sustained delta stream ends.");
                }
                finally
                {
                    producerCancellation.Cancel();
                    try { await producer; }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, user.Id);
            }
        }

        [PostgreSqlFact]
        public async Task Stream_ClientCancellationDoesNotKeepDatabaseConnectionOpen()
        {
            var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
            var applicationName = $"harness-sse-cancel-{Guid.NewGuid():N}";
            var endpointConnectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
            {
                ApplicationName = applicationName,
                Pooling = false
            }.ConnectionString;
            var user = await TestDatabase.InitializeAsync(
                PostgresTestSupport.Configuration(endpointConnectionString, $"sse-cancel-{Guid.NewGuid():N}", "SSE Cancel User"));

            try
            {
                await using var factory = new DatabaseApplicationFactory(endpointConnectionString, user);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var cancellation = new CancellationTokenSource();
                using var response = await client.GetAsync(
                    $"/api/conversations/{conversation.Id}/events",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellation.Token);
                await using var stream = await response.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(stream);
                await ReadStateEvent(reader, CancellationToken.None);

                cancellation.Cancel();
                response.Dispose();

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (await CountApplicationConnections(administrativeConnectionString, applicationName) != 0)
                {
                    await Task.Delay(25, timeout.Token);
                }
            }
            finally
            {
                NpgsqlConnection.ClearAllPools();
                await PostgresTestSupport.DeleteUsers(administrativeConnectionString, user.Id);
            }
        }
    }
}
