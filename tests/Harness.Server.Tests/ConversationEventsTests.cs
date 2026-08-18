using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationEventsTests
{
    [PostgreSqlFact]
    public async Task Stream_HidesMissingAndAnotherUsersConversationsBeforeOpening()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var firstUser = await DatabaseInitializer.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"sse-owner-a-{Guid.NewGuid():N}", "SSE Owner A"));
        var secondUser = await DatabaseInitializer.InitializeAsync(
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
            Assert.NotEqual("text/event-stream", missing.Content.Headers.ContentType?.MediaType);
            Assert.NotEqual("text/event-stream", notOwned.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, firstUser.Id, secondUser.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Stream_EmitsOrderedInitialSnapshotAndRelevantDurableUpdatesWithoutLeakage()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var user = await DatabaseInitializer.InitializeAsync(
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
            var initial = await ReadStateEvent(reader, requestCancellation.Token);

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
            Assert.False(initial.TryGetProperty("latestRunId", out _));
            Assert.Equal(
                [1, 1, 2],
                initial.GetProperty("toolExecutions").EnumerateArray()
                    .Select(tool => tool.GetProperty("sequence").GetInt32()).ToArray());
            Assert.Equal(
                [fixture.OlderRunId, fixture.ActiveRunId, fixture.ActiveRunId],
                initial.GetProperty("toolExecutions").EnumerateArray()
                    .Select(tool => tool.GetProperty("runId").GetGuid()).ToArray());

            var newMessageId = await PersistUpdate(connectionString, conversation.Id, fixture.ActiveRunId);
            factory.Services.GetRequiredService<AssistantDeltaBroadcaster>()
                .NotifyDurableStateChanged(user.Id, conversation.Id);
            var updated = await ReadStateEvent(reader, requestCancellation.Token);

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
            Assert.Equal(
                ["succeeded", "succeeded", "failed"],
                updated.GetProperty("toolExecutions").EnumerateArray()
                    .Select(tool => tool.GetProperty("status").GetString()!).ToArray());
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
        var user = await DatabaseInitializer.InitializeAsync(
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
            var reset = await ReadNamedEvent(reader, "assistant-reset", cancellation.Token);
            Assert.Equal(runId, reset.GetProperty("runId").GetGuid());
            Assert.True(reset.GetProperty("reset").GetBoolean());

            broadcaster.Publish(user.Id, conversation.Id, runId, "partial");
            var delta = await ReadNamedEvent(reader, "assistant-delta", cancellation.Token);
            Assert.Equal(conversation.Id, delta.GetProperty("conversationId").GetGuid());
            Assert.Equal(runId, delta.GetProperty("runId").GetGuid());
            Assert.Equal(1, delta.GetProperty("sequence").GetInt64());
            Assert.Equal("partial", delta.GetProperty("text").GetString());

            broadcaster.Complete(user.Id, conversation.Id, runId);
            var completion = await ReadNamedEvent(reader, "assistant-reset", cancellation.Token);
            Assert.True(completion.GetProperty("complete").GetBoolean());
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
        var user = await DatabaseInitializer.InitializeAsync(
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
        var user = await DatabaseInitializer.InitializeAsync(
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
        var user = await DatabaseInitializer.InitializeAsync(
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

    private static Task<JsonElement> ReadStateEvent(StreamReader reader, CancellationToken cancellationToken) =>
        ReadNamedEvent(reader, "conversation-state", cancellationToken);

    private static async Task<JsonElement> ReadNamedEvent(
        StreamReader reader,
        string expectedEvent,
        CancellationToken cancellationToken)
    {
        string? eventName = null;
        string? data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            if (line.Length == 0)
            {
                if (eventName == expectedEvent && data is not null)
                {
                    using var document = JsonDocument.Parse(data);
                    return document.RootElement.Clone();
                }

                eventName = null;
                data = null;
                continue;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal)) eventName = line[7..];
            if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
    }

    private static async Task<ConversationResponse> CreateSecondConversation(HttpClient client)
    {
        using var agentsResponse = await client.GetAsync("/api/agents");
        var agents = (await agentsResponse.Content.ReadFromJsonAsync<AgentResponse[]>())!;
        using var response = await client.PostAsJsonAsync(
            $"/api/agents/{agents[0].Id}/conversations", new { title = "Other conversation" });
        return (await response.Content.ReadFromJsonAsync<ConversationResponse>())!;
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
                provider_call_id, command, status, stdout, stderr, exit_code, started_at, completed_at)
            VALUES
                (@older_tool, @owner, @agent, @conversation, @older_run, 1, 1,
                 'call_old', 'printf old', 'succeeded', 'old', '', 0,
                 '2026-01-01 00:00:03+00', '2026-01-01 00:00:03+00'),
                (@second_tool, @owner, @agent, @conversation, @latest_run, 2, 2,
                 'call_2', 'exit 7', 'running', '', '', NULL, '2026-01-01 00:00:07+00', NULL),
                (@first_tool, @owner, @agent, @conversation, @latest_run, 1, 1,
                 'call_1', 'printf hello', 'succeeded', 'hello', '', 0,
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
        await command.ExecuteNonQueryAsync();
        return new StateFixture(olderRunId, activeRunId);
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
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            SELECT @message_id, owner_user_id, conversation_id, id, 5, 'assistant', 'assistant done'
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

    private sealed record StateFixture(Guid OlderRunId, Guid ActiveRunId);
}
