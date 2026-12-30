using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RunSteeringPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task SteeringRecountsCanonicalBytesAfterWaitingForRunLock()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var applicationName = $"steer-lock-{Guid.NewGuid():N}";
        var scopedCs = new NpgsqlConnectionStringBuilder(cs) { ApplicationName = applicationName }.ConnectionString;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(scopedCs, applicationName, "Steering Lock"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(scopedCs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var turn = await CreateTurnAsync(client, conversation.Id, "Initially small");
            await SetRunningProviderAsync(cs, owner.Id, conversation.Id, turn.Run.Id, "codex");
            await using var blocker = new NpgsqlConnection(cs);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand("SELECT id FROM runs WHERE id=@id FOR UPDATE", blocker, transaction))
            {
                command.Parameters.AddWithValue("id", turn.Run.Id);
                Assert.Equal(turn.Run.Id, await command.ExecuteScalarAsync());
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var admission = factory.Services.GetRequiredService<RunSteeringService>()
                .ApplyAsync(owner.Id, turn.Run.Id, "late-follow-up", "one more", timeout.Token);
            try
            {
                await using var monitor = new NpgsqlConnection(cs);
                await monitor.OpenAsync(timeout.Token);
                await using var waiting = new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM pg_stat_activity
                        WHERE application_name=@application AND wait_event_type='Lock'
                          AND query LIKE '%FOR UPDATE OF r%');
                    """, monitor);
                waiting.Parameters.AddWithValue("application", applicationName);
                while (await waiting.ExecuteScalarAsync(timeout.Token) is not true)
                    await Task.Delay(10, timeout.Token);
                await using var fill = new NpgsqlCommand(
                    "UPDATE messages SET content=repeat('x',1048576) WHERE run_id=@id AND role='user'", blocker, transaction);
                fill.Parameters.AddWithValue("id", turn.Run.Id);
                Assert.Equal(1, await fill.ExecuteNonQueryAsync(timeout.Token));
                await transaction.CommitAsync(timeout.Token);
                Assert.Equal(RunSteeringRequestStatus.TranscriptLimit, (await admission).Status);
            }
            finally
            {
                await timeout.CancelAsync();
                try { await admission; }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task WakeReservationsAndUserFollowUpsShareExactCapacityAcrossReceipts()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"steering-budget-{Guid.NewGuid():N}", "Steering Budget");
        var owner = await TestDatabase.InitializeAsync(config);
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var turn = await CreateTurnAsync(client, conversation.Id, "Original work");
            await SetRunningProviderAsync(cs, owner.Id, conversation.Id, turn.Run.Id, "codex");
            var store = factory.Services.GetRequiredService<ConversationWakeStore>();
            var service = factory.Services.GetRequiredService<RunSteeringService>();
            var wake = Guid.NewGuid();
            var otherWake = Guid.NewGuid();
            const string content = "Runtime notice 😀";
            var additionBytes = System.Text.Encoding.UTF8.GetByteCount(
                "\n\n[Harness event delivered during this turn]\n" + content);
            await using var connection = new NpgsqlConnection(cs);
            await connection.OpenAsync();
            await using (var setup = new NpgsqlCommand("""
                UPDATE messages SET content=repeat('x',1048576-@bytes) WHERE run_id=@run AND role='user';
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at)
                VALUES(@wake,@owner,@conversation,'runtime',@wake,@content,clock_timestamp()),
                      (@other,@owner,@conversation,'runtime',@other,@content,clock_timestamp());
                """, connection))
            {
                setup.Parameters.AddWithValue("bytes", additionBytes);
                setup.Parameters.AddWithValue("run", turn.Run.Id);
                setup.Parameters.AddWithValue("owner", owner.Id);
                setup.Parameters.AddWithValue("conversation", conversation.Id);
                setup.Parameters.AddWithValue("wake", wake);
                setup.Parameters.AddWithValue("other", otherWake);
                setup.Parameters.AddWithValue("content", content);
                await setup.ExecuteNonQueryAsync();
            }
            var token = TestContext.Current.CancellationToken;
            Assert.Equal(content, await store.ReserveSteeringAsync(owner.Id, wake, turn.Run.Id, token));
            // A detached/timed-out waiter can retry without double-reserving its offer.
            Assert.Equal(content, await store.ReserveSteeringAsync(owner.Id, wake, turn.Run.Id, token));
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, otherWake, turn.Run.Id, token));
            Assert.Equal(RunSteeringRequestStatus.TranscriptLimit,
                (await service.ApplyAsync(owner.Id, turn.Run.Id, "cannot-fit", "follow up", token)).Status);
            await store.MarkSteeredAsync(owner.Id, wake, turn.Run.Id, token);
            await store.MarkSteeredAsync(owner.Id, wake, turn.Run.Id, token);
            Assert.Equal(1_048_576, await ScalarAsync<int>(cs,
                "SELECT octet_length(content) FROM messages WHERE run_id=@id AND role='user'", turn.Run.Id));
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, otherWake, turn.Run.Id, token));

            // Pending user delivery reserves the same bytes before and after its
            // atomic receipt; a later wake cannot spend either representation twice.
            const string userAddition = "\n\n[User steering follow-up]\nfollow up";
            await using (var pending = new NpgsqlCommand("""
                UPDATE messages SET content=repeat('x',1048576-@bytes) WHERE run_id=@run AND role='user';
                INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                VALUES(gen_random_uuid(),@owner,@conversation,@run,'pending-budget','follow up','steer','pending');
                """, connection))
            {
                pending.Parameters.AddWithValue("bytes", userAddition.Length);
                pending.Parameters.AddWithValue("run", turn.Run.Id);
                pending.Parameters.AddWithValue("owner", owner.Id);
                pending.Parameters.AddWithValue("conversation", conversation.Id);
                await pending.ExecuteNonQueryAsync();
            }
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, otherWake, turn.Run.Id, token));
            await using (var receipt = new NpgsqlCommand("""
                WITH delivered AS (
                    UPDATE run_steering_requests SET delivery_status='delivered',delivered_at=clock_timestamp()
                    WHERE run_id=@run AND request_id='pending-budget' RETURNING run_id)
                UPDATE messages SET content=content || @addition FROM delivered
                WHERE messages.run_id=delivered.run_id AND role='user';
                """, connection))
            {
                receipt.Parameters.AddWithValue("run", turn.Run.Id);
                receipt.Parameters.AddWithValue("addition", userAddition);
                Assert.Equal(1, await receipt.ExecuteNonQueryAsync());
            }
            Assert.Null(await store.ReserveSteeringAsync(owner.Id, otherWake, turn.Run.Id, token));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task WebSteeringIsIdempotentAndProvidersWithoutAnySteeringCancelForRestart()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"run-steering-{Guid.NewGuid():N}", "Run Steering"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var turn = await CreateTurnAsync(client, conversation.Id, "Original work");
            await SetRunningProviderAsync(
                connectionString, owner.Id, conversation.Id, turn.Run.Id, "codex");

            var coordinator = factory.Services.GetRequiredService<RunSteeringCoordinator>();
            var notificationBroadcaster = factory.Services
                .GetRequiredService<UserNotificationBroadcaster>();
            using var notificationSubscription = notificationBroadcaster.Subscribe(owner.Id);
            Assert.NotNull(notificationSubscription);
            var pendingExecutionId = await InsertPendingQuestionAsync(
                connectionString, owner.Id, conversation.Id, conversation.AgentId);
            using var registration = coordinator.Register(turn.Run.Id);
            const string requestId = "queued-turn-steer-1";
            const string followUp = "Use the queued follow-up now";
            var responseTask = client.PostAsJsonAsync(
                $"/api/runs/{turn.Run.Id}/steer",
                new { content = followUp, requestId });
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await using (var instructions = registration.ReadAllAsync(timeout.Token)
                             .GetAsyncEnumerator())
            {
                Assert.True(await instructions.MoveNextAsync());
                Assert.Contains(
                    followUp, instructions.Current.Content, StringComparison.Ordinal);
                instructions.Current.Accept();
            }
            using (var response = await responseTask)
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                using var body = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync());
                Assert.Equal("steered",
                    body.RootElement.GetProperty("disposition").GetString());
            }
            Assert.Null(await ScalarOrDefaultAsync<Guid>(connectionString,
                "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id",
                conversation.Id));
            Assert.False(await ScalarAsync<bool>(connectionString, """
                SELECT EXISTS (SELECT 1 FROM user_notification_events
                               WHERE question_execution_id=@id);
                """, pendingExecutionId));
            var attention = await notificationSubscription!.Reader.ReadAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(attention.AttentionChanged);

            using (var replay = await client.PostAsJsonAsync(
                       $"/api/runs/{turn.Run.Id}/steer",
                       new { content = followUp, requestId }))
                Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            using (var conflict = await client.PostAsJsonAsync(
                       $"/api/runs/{turn.Run.Id}/steer",
                       new { content = "Different", requestId }))
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

            var canonical = await ScalarAsync<string>(connectionString, """
                SELECT content FROM messages WHERE run_id=@id AND role='user';
                """, turn.Run.Id);
            Assert.Equal(1, Count(canonical, "[User steering follow-up]"));
            Assert.EndsWith(followUp, canonical, StringComparison.Ordinal);
            Assert.Equal("delivered", await ScalarAsync<string>(connectionString, """
                SELECT delivery_status FROM run_steering_requests
                WHERE run_id=@id AND request_id='queued-turn-steer-1';
                """, turn.Run.Id));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var reserve = new NpgsqlCommand("""
                    INSERT INTO run_steering_requests (
                        id, owner_user_id, conversation_id, run_id, request_id,
                        content, disposition, delivery_status)
                    SELECT gen_random_uuid(), @owner, @conversation, @run,
                           'reserved-' || ordinal::text, repeat('x', 20000),
                           'steer', 'pending'
                    FROM generate_series(1, 53) ordinal;
                    """, connection);
                reserve.Parameters.AddWithValue("owner", owner.Id);
                reserve.Parameters.AddWithValue("conversation", conversation.Id);
                reserve.Parameters.AddWithValue("run", turn.Run.Id);
                Assert.Equal(53, await reserve.ExecuteNonQueryAsync());
            }
            using (var overflow = await client.PostAsJsonAsync(
                       $"/api/runs/{turn.Run.Id}/steer",
                       new { content = "one more", requestId = "overflow" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, overflow.StatusCode);
                using var body = await JsonDocument.ParseAsync(
                    await overflow.Content.ReadAsStreamAsync());
                Assert.Equal("transcript_limit",
                    body.RootElement.GetProperty("code").GetString());
            }

            var fallbackConversation = await PostgresTestSupport.CreateConversation(client);
            var fallback = await CreateTurnAsync(
                client, fallbackConversation.Id, "Unsupported active work");
            // Native Claude Code runs its own tool loop inside the CLI: Harness has no
            // boundary at which to deliver, so it keeps the cancel-and-restart policy.
            await SetRunningProviderAsync(
                connectionString, owner.Id, fallbackConversation.Id,
                fallback.Run.Id, ProviderTypes.ClaudeCode);
            const string promoted = "Promote me after cancellation";
            using (var response = await client.PostAsJsonAsync(
                       $"/api/runs/{fallback.Run.Id}/steer",
                       new { content = promoted, requestId = "queued-turn-restart-1" }))
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                using var body = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync());
                Assert.Equal("restart",
                    body.RootElement.GetProperty("disposition").GetString());
            }
            Assert.Equal("cancelled", await ScalarAsync<string>(connectionString,
                "SELECT status FROM runs WHERE id=@id", fallback.Run.Id));
            Assert.Equal("Unsupported active work", await ScalarAsync<string>(
                connectionString,
                "SELECT content FROM messages WHERE run_id=@id AND role='user'",
                fallback.Run.Id));

            var replacement = await CreateTurnAsync(
                client, fallbackConversation.Id, promoted, "queued-turn-restart-1");
            Assert.Equal("queued", replacement.Run.Status);
            Assert.Equal(promoted, replacement.Message.Content);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HarnessLoopProvidersAcceptSteeringDurablyAndPromoteItWhenTheRunEndsFirst()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"boundary-steering-{Guid.NewGuid():N}", "Boundary Steering"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var turn = await CreateTurnAsync(client, conversation.Id, "Original work");
            await SetRunningProviderAsync(cs, owner.Id, conversation.Id, turn.Run.Id, ProviderTypes.LlamaCpp);
            var pendingQuestion = await InsertPendingQuestionAsync(cs, owner.Id, conversation.Id, conversation.AgentId);

            Assert.Equal("pending", await SteerAsync(client, turn.Run.Id, "Also check the tests", "steer-a"));
            // An identical retry replays the receipt; a reused ID with other text conflicts.
            Assert.Equal("pending", await SteerAsync(client, turn.Run.Id, "Also check the tests", "steer-a"));
            using (var conflict = await client.PostAsJsonAsync($"/api/runs/{turn.Run.Id}/steer",
                       new { content = "Different", requestId = "steer-a" }))
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("pending", await SteerAsync(client, turn.Run.Id, "And update the docs", "steer-b"));
            // The run is not cancelled, and its transcript is unchanged until a boundary.
            Assert.Equal("running", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", turn.Run.Id));
            Assert.Equal("Original work", await ScalarAsync<string>(cs,
                "SELECT content FROM messages WHERE run_id=@id AND role='user'", turn.Run.Id));

            // The conversation's live state names what waits (a reload or another tab shows the notice from it), beside
            // the clock its timestamps were written by.
            async Task<(JsonElement State, JsonElement Clock)> LiveStateAsync()
            {
                using var stream = await client.GetAsync($"/api/conversations/{conversation.Id}/events", HttpCompletionOption.ResponseHeadersRead);
                stream.EnsureSuccessStatusCode();
                await using var body = await stream.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(body);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var state = (await SseFrames.NextAsync(reader, "conversation-state", limit.Token)).Data;
                var (clock, skipped) = await SseFrames.NextAsync(reader, "server-time", limit.Token);
                Assert.Empty(skipped);
                return (state, clock);
            }
            await using (var connection = new NpgsqlConnection(cs))
            {
                // A third request with a long text, accepted last.
                await connection.OpenAsync();
                await using var third = new NpgsqlCommand("""
                    INSERT INTO run_steering_requests(id, owner_user_id, conversation_id, run_id, request_id, content, disposition, delivery_status, created_at)
                    VALUES(gen_random_uuid(), @owner, @conversation, @run, 'steer-long', repeat('x', 5000), 'boundary', 'pending', clock_timestamp() + interval '1 second');
                    """, connection);
                third.Parameters.AddWithValue("owner", owner.Id);
                third.Parameters.AddWithValue("conversation", conversation.Id);
                third.Parameters.AddWithValue("run", turn.Run.Id);
                await third.ExecuteNonQueryAsync();
            }
            var (waiting, clock) = await LiveStateAsync();
            var pending = waiting.GetProperty("pendingSteering");
            Assert.Equal(turn.Run.Id, pending.GetProperty("runId").GetGuid());
            Assert.Equal(3, pending.GetProperty("count").GetInt32());
            Assert.Equal(["steer-a", "steer-b", "steer-long"],
                pending.GetProperty("requests").EnumerateArray().Select(request => request.GetProperty("requestId").GetString()!));
            Assert.Equal(["Also check the tests", "And update the docs", new string('x', RunSteeringStore.PendingPreviewCharacters)],
                pending.GetProperty("requests").EnumerateArray().Select(request => request.GetProperty("preview").GetString()!));
            Assert.Equal([false, false, true], pending.GetProperty("requests").EnumerateArray().Select(request => request.GetProperty("shortened").GetBoolean()));
            Assert.All(pending.GetProperty("requests").EnumerateArray(), request =>
            {
                Assert.NotEqual(Guid.Empty, request.GetProperty("id").GetGuid());
                Assert.True(request.GetProperty("acceptedAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
            });
            // The database clock, the one that wrote the run's creation time.
            var serverNow = clock.GetProperty("now").GetDateTimeOffset().UtcDateTime;
            Assert.InRange(serverNow, await ScalarAsync<DateTime>(cs, "SELECT created_at FROM runs WHERE id=@id", turn.Run.Id),
                await ScalarAsync<DateTime>(cs, "SELECT clock_timestamp() + interval '1 second' FROM runs WHERE id=@id", turn.Run.Id));
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var remove = new NpgsqlCommand("DELETE FROM run_steering_requests WHERE run_id=@run AND request_id='steer-long'", connection);
                remove.Parameters.AddWithValue("run", turn.Run.Id);
                Assert.Equal(1, await remove.ExecuteNonQueryAsync());
            }

            // The run reaches its answer with both requests still pending: at that commit
            // they become one queued next turn, in order, attributed as user input.
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var finish = new NpgsqlCommand("""
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 1, 'assistant', 'Done.');
                    UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run;
                    """, connection);
                finish.Parameters.AddWithValue("owner", owner.Id);
                finish.Parameters.AddWithValue("conversation", conversation.Id);
                finish.Parameters.AddWithValue("run", turn.Run.Id);
                await finish.ExecuteNonQueryAsync();
            }
            var next = await ScalarAsync<Guid>(cs, """
                SELECT id FROM runs WHERE conversation_id=@id AND status='queued';
                """, conversation.Id);
            Assert.Equal("steer-a", await ScalarAsync<string>(cs, "SELECT request_id FROM runs WHERE id=@id", next));
            // Nothing waits any more: the requests are the next turn's message.
            Assert.False((await LiveStateAsync()).State.TryGetProperty("pendingSteering", out _));
            Assert.Equal("Also check the tests\n\n[User steering follow-up]\nAnd update the docs",
                await ScalarAsync<string>(cs, "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
            Assert.Equal("user_steering:steer-b", await ScalarAsync<string>(cs, """
                SELECT appended.origin || ':' || appended.receipt FROM conversation_input_appends appended
                JOIN messages message ON message.id=appended.message_id WHERE message.run_id=@id;
                """, next));
            Assert.Equal(2L, await ScalarAsync<long>(cs, """
                SELECT count(*) FROM run_steering_requests
                WHERE run_id=@id AND disposition='next_turn' AND delivery_status='delivered' AND promoted_run_id IS NOT NULL;
                """, turn.Run.Id));
            // New user input supersedes the question, as for any admitted turn.
            Assert.Null(await ScalarOrDefaultAsync<Guid>(cs,
                "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@id", conversation.Id));
            Assert.False(await ScalarAsync<bool>(cs,
                "SELECT EXISTS (SELECT 1 FROM user_notification_events WHERE question_execution_id=@id)", pendingQuestion));

            // A replay after promotion names the next turn; it never sends twice.
            using (var replay = await client.PostAsJsonAsync($"/api/runs/{turn.Run.Id}/steer",
                       new { content = "And update the docs", requestId = "steer-b" }))
            {
                Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
                using var body = await JsonDocument.ParseAsync(await replay.Content.ReadAsStreamAsync());
                Assert.Equal("next_turn", body.RootElement.GetProperty("disposition").GetString());
                Assert.Equal(next, body.RootElement.GetProperty("runId").GetGuid());
            }
            // A client that sends the promoted request as an ordinary turn resolves the same run.
            var replayed = await CreateTurnAsync(client, conversation.Id, "Also check the tests", "steer-a");
            Assert.Equal(next, replayed.Run.Id);
            // After the run is terminal a new request is refused for the client to send as a turn.
            using (var late = await client.PostAsJsonAsync($"/api/runs/{turn.Run.Id}/steer",
                       new { content = "Too late", requestId = "steer-c" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
                using var body = await JsonDocument.ParseAsync(await late.Content.ReadAsStreamAsync());
                Assert.Equal("run_terminal", body.RootElement.GetProperty("code").GetString());
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task PendingSteeringSurvivesCancellationAndClientOwnedTurns()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"boundary-cancel-{Guid.NewGuid():N}", "Boundary Cancel"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var turn = await CreateTurnAsync(client, conversation.Id, "Long task");
            await SetRunningProviderAsync(cs, owner.Id, conversation.Id, turn.Run.Id, ProviderTypes.LlamaCpp);
            Assert.Equal("pending", await SteerAsync(client, turn.Run.Id, "Use the staging database", "steer-cancel"));

            // Stop is a terminal transition like any other: the accepted instruction is not lost.
            using (var cancel = await client.PostAsync($"/api/runs/{turn.Run.Id}/cancel", null))
                Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", turn.Run.Id));
            var next = await ScalarAsync<Guid>(cs, "SELECT id FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id);
            Assert.Equal("Use the staging database", await ScalarAsync<string>(cs,
                "SELECT content FROM messages WHERE run_id=@id AND role='user'", next));
            var owned = Guid.NewGuid();

            // A queued run is steerable too; when the client had already sent that
            // request as an ordinary turn, promotion resolves to it rather than duplicating.
            Assert.Equal("pending", await SteerAsync(client, next, "Second thought", "steer-owned"));
            Assert.Equal("pending", await SteerAsync(client, next, "Third thought", "steer-moved"));
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE runs SET status='failed', completed_at=clock_timestamp(), error='Provider failed.' WHERE id=@run;
                    INSERT INTO runs (id, owner_user_id, conversation_id, request_id, request_content_sha256, status)
                    VALUES (@owned, @owner, @conversation, 'steer-owned', sha256(convert_to('Second thought', 'UTF8')), 'queued');
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (gen_random_uuid(), @owner, @conversation, @owned, 0, 'user', 'Second thought');
                    """, connection, transaction);
                command.Parameters.AddWithValue("run", next);
                command.Parameters.AddWithValue("owned", owned);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                // Same transaction, before the deferred promotion runs at commit.
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            Assert.Equal(1L, await ScalarAsync<long>(cs,
                "SELECT count(*) FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id));
            Assert.Equal(owned, await ScalarAsync<Guid>(cs,
                "SELECT promoted_run_id FROM run_steering_requests WHERE request_id='steer-owned' AND run_id=@id", next));
            // The unexpected active run does not make that terminal transition fail: it
            // takes the other request at its own boundary, or end, instead.
            Assert.Equal("boundary:pending", await ScalarAsync<string>(cs, """
                SELECT disposition || ':' || delivery_status FROM run_steering_requests
                WHERE request_id='steer-moved' AND run_id=@id;
                """, owned));

            // An ID that names an existing turn belongs to it: the same content resolves
            // to that turn, other content conflicts.
            Assert.Equal("next_turn", await SteerAsync(client, owned, "Second thought", "steer-owned"));
            using (var conflict = await client.PostAsJsonAsync($"/api/runs/{owned}/steer",
                       new { content = "Not the same", requestId = "steer-owned" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                using var body = await JsonDocument.ParseAsync(await conflict.Content.ReadAsStreamAsync());
                Assert.Equal("request_content_conflict", body.RootElement.GetProperty("code").GetString());
            }
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task IsolatedOccurrencesKeepTheRestartPolicyOnHarnessLoopProviders()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            cs, $"boundary-isolated-{Guid.NewGuid():N}", "Boundary Isolated"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(cs, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var run = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO execution_scopes (id, owner_user_id, conversation_id, kind, root_run_id)
                    VALUES (@run, @owner, @conversation, 'isolated', @run);
                    INSERT INTO runs (id, owner_user_id, conversation_id, status, started_at, execution_scope_id)
                    VALUES (@run, @owner, @conversation, 'running', clock_timestamp(), @run);
                    INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                    VALUES (gen_random_uuid(), @owner, @conversation, @run, 0, 'user', 'Scheduled work');
                    """, connection);
                command.Parameters.AddWithValue("run", run);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                await command.ExecuteNonQueryAsync();
            }
            Assert.Equal(ProviderTypes.LlamaCpp, await ScalarAsync<string>(cs, "SELECT provider_type FROM runs WHERE id=@id", run));
            // No ordinary next turn exists to fall back to, so the run is not left
            // with an instruction it might never receive.
            Assert.Equal("restart", await SteerAsync(client, run, "Change the schedule output", "steer-isolated"));
            Assert.Equal("cancelled", await ScalarAsync<string>(cs, "SELECT status FROM runs WHERE id=@id", run));
            Assert.Equal(0L, await ScalarAsync<long>(cs,
                "SELECT count(*) FROM runs WHERE conversation_id=@id AND status='queued'", conversation.Id));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static async Task<string> SteerAsync(HttpClient client, Guid runId, string content, string requestId)
    {
        using var response = await client.PostAsJsonAsync($"/api/runs/{runId}/steer", new { content, requestId });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return body.RootElement.GetProperty("disposition").GetString()!;
    }

    private static async Task<CreatedTurn> CreateTurnAsync(
        HttpClient client,
        Guid conversationId,
        string content,
        string? requestId = null)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/turns", new { content, requestId });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedTurn>())!;
    }

    private static async Task SetRunningProviderAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid runId,
        string providerType)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order, configuration)
            SELECT gen_random_uuid(), @owner, 'Steerable', 'codex', NULL, 'test-model', 120, TRUE, 0, '{}'::jsonb
            WHERE @type='codex' AND NOT EXISTS (SELECT 1 FROM providers WHERE owner_user_id=@owner AND name='Steerable');
            UPDATE conversations SET provider_id=(SELECT id FROM providers WHERE owner_user_id=@owner AND name='Steerable')
            WHERE id=@conversation AND owner_user_id=@owner AND @type='codex';

            UPDATE runs
            SET status='running', started_at=clock_timestamp(), provider_type=@type
            WHERE id=@run;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("type", providerType);
        Assert.True(await command.ExecuteNonQueryAsync() >= (providerType == "codex" ? 2 : 1));
    }

    private static async Task<Guid> InsertPendingQuestionAsync(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid agentId)
    {
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@run, @owner, @conversation, 'succeeded');
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json,
                provider_result_content, command, status, exit_code,
                requested_at, completed_at)
            VALUES (
                @execution, @owner, @agent, @conversation, @run,
                1, 1, 'pending-steering-question', @turn,
                'ask_user', '{"prompt":"Continue?","choices":[{"label":"Yes"},{"label":"No"}]}',
                '{"status":"awaiting_user"}', 'ask_user', 'succeeded', 0,
                clock_timestamp() - interval '1 second', clock_timestamp());
            INSERT INTO pending_user_questions (
                conversation_id, owner_user_id, run_id, tool_execution_id)
            VALUES (@conversation, @owner, @run, @execution);
            INSERT INTO user_notification_events (
                owner_user_id, conversation_id, run_id, question_execution_id, kind)
            VALUES (@owner, @conversation, @run, @execution, 'needs_input');
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("execution", executionId);
        command.Parameters.AddWithValue("turn", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();
        return executionId;
    }

    private static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<T?> ScalarOrDefaultAsync<T>(
        string connectionString,
        string sql,
        Guid id) where T : struct
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync() is T value ? value : null;
    }

    private static int Count(string value, string fragment) =>
        value.Split(fragment, StringSplitOptions.None).Length - 1;

    private sealed record CreatedTurn(CreatedMessage Message, CreatedRun Run);
    private sealed record CreatedMessage(Guid Id, string Content);
    private sealed record CreatedRun(Guid Id, string Status);
}
