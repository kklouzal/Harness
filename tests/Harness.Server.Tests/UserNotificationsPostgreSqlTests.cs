using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UserNotificationsPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task PushSubscriptionsAreBoundedAndEndpointOwnershipTransfers()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"push-owner-{Guid.NewGuid():N}", "Push Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"push-other-{Guid.NewGuid():N}", "Push Other"));
        var keys = P256Keys();
        var settings = new WebPushSettings(
            true, keys.Public, keys.Private, "mailto:operator@example.test");
        try
        {
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var fill = new NpgsqlCommand("""
                    INSERT INTO web_push_subscriptions (
                        id, owner_user_id, endpoint, p256dh, auth)
                    SELECT gen_random_uuid(), @owner,
                           'https://fcm.googleapis.com/fcm/send/existing-' || ordinal,
                           @p256dh, @auth
                    FROM generate_series(1, @maximum) ordinal;
                    INSERT INTO web_push_endpoint_claims (endpoint_sha256, owner_user_id)
                    SELECT sha256(convert_to('https://fcm.googleapis.com/fcm/send/existing-' || ordinal, 'UTF8')), @owner
                    FROM generate_series(1, @maximum) ordinal;
                    """, connection);
                fill.Parameters.AddWithValue("owner", owner.Id);
                fill.Parameters.AddWithValue("p256dh", keys.Public);
                fill.Parameters.AddWithValue("auth", Encode(new byte[16]));
                fill.Parameters.AddWithValue(
                    "maximum", UserNotificationEndpoints.MaxPushSubscriptionsPerOwner);
                Assert.Equal(2 * UserNotificationEndpoints.MaxPushSubscriptionsPerOwner,
                    await fill.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            }

            await using var ownerFactory = PushFactory(connectionString, owner, settings);
            using var ownerClient = ownerFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(ownerClient);
            var request = new
            {
                endpoint = "https://fcm.googleapis.com/fcm/send/overflow",
                p256dh = keys.Public,
                auth = Encode(new byte[16]),
                notifyNeedsInput = true,
                notifyTurnCompleted = false,
                notifyTurnFailed = true
            };
            using (var overflow = await ownerClient.PostAsJsonAsync(
                       "/api/push/subscriptions", request,
                       TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.Conflict, overflow.StatusCode);

            var pendingDeliveryRunId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var queueDelivery = new NpgsqlCommand("""
                    INSERT INTO runs (id, owner_user_id, conversation_id, status)
                    VALUES (@run, @owner, @conversation, 'succeeded');
                    WITH notification AS (
                        INSERT INTO user_notification_events (
                            owner_user_id, conversation_id, run_id, kind)
                        VALUES (@owner, @conversation, @run, 'turn_completed')
                        RETURNING id)
                    INSERT INTO web_push_deliveries (
                        event_id, subscription_id, owner_user_id)
                    SELECT notification.id, subscription.id, subscription.owner_user_id
                    FROM notification
                    JOIN web_push_subscriptions subscription
                      ON subscription.owner_user_id=@owner
                     AND subscription.endpoint=@endpoint;
                    """, connection);
                queueDelivery.Parameters.AddWithValue("run", pendingDeliveryRunId);
                queueDelivery.Parameters.AddWithValue("owner", owner.Id);
                queueDelivery.Parameters.AddWithValue("conversation", conversation.Id);
                queueDelivery.Parameters.AddWithValue(
                    "endpoint", "https://fcm.googleapis.com/fcm/send/existing-1");
                Assert.Equal(2, await queueDelivery.ExecuteNonQueryAsync(
                    TestContext.Current.CancellationToken));
            }

            var existingRequest = new
            {
                endpoint = "https://fcm.googleapis.com/fcm/send/existing-1",
                request.p256dh,
                request.auth,
                request.notifyNeedsInput,
                request.notifyTurnCompleted,
                request.notifyTurnFailed
            };
            using (var update = await ownerClient.PostAsJsonAsync(
                       "/api/push/subscriptions", existingRequest,
                       TestContext.Current.CancellationToken))
                update.EnsureSuccessStatusCode();
            Assert.False(await ExistsAsync(connectionString, """
                SELECT EXISTS (
                    SELECT 1 FROM web_push_deliveries delivery
                    JOIN user_notification_events event ON event.id=delivery.event_id
                    WHERE event.run_id=@id);
                """, pendingDeliveryRunId));

            await using var otherFactory = PushFactory(connectionString, other, settings);
            using var otherClient = otherFactory.CreateClient();
            using (var transfer = await otherClient.PostAsJsonAsync(
                       "/api/push/subscriptions", existingRequest,
                       TestContext.Current.CancellationToken))
                transfer.EnsureSuccessStatusCode();

            // Claiming the endpoint touched no row of the previous owner. Their row delivers nothing now,
            // and leaves in their own next write.
            Assert.True(await ExistsAsync(connectionString, """
                SELECT EXISTS (
                    SELECT 1 FROM web_push_subscriptions subscription
                    WHERE subscription.owner_user_id=@id
                      AND subscription.endpoint='https://fcm.googleapis.com/fcm/send/existing-1');
                """, owner.Id));
            Assert.True(await ExistsAsync(connectionString, """
                SELECT EXISTS (
                    SELECT 1 FROM web_push_endpoint_claims
                    WHERE endpoint_sha256=sha256(convert_to('https://fcm.googleapis.com/fcm/send/existing-1', 'UTF8'))
                      AND owner_user_id=@id);
                """, other.Id));
            using (var ownerUpdate = await ownerClient.PostAsJsonAsync(
                       "/api/push/subscriptions",
                       existingRequest with { endpoint = "https://fcm.googleapis.com/fcm/send/existing-2" },
                       TestContext.Current.CancellationToken))
                ownerUpdate.EnsureSuccessStatusCode();

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var counts = new NpgsqlCommand("""
                SELECT count(*) FILTER (WHERE owner_user_id=@owner),
                       count(*) FILTER (WHERE owner_user_id=@other),
                       count(*) FILTER (WHERE endpoint=@endpoint)
                FROM web_push_subscriptions
                WHERE owner_user_id IN (@owner, @other);
                """, verify);
            counts.Parameters.AddWithValue("owner", owner.Id);
            counts.Parameters.AddWithValue("other", other.Id);
            counts.Parameters.AddWithValue("endpoint", existingRequest.endpoint);
            await using var reader = await counts.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(31, reader.GetInt64(0));
            Assert.Equal(1, reader.GetInt64(1));
            Assert.Equal(1, reader.GetInt64(2));
            await reader.DisposeAsync();

            // The worker removes a superseded row in its owner's own pass, with no delivery attempt.
            using (var back = await ownerClient.PostAsJsonAsync(
                       "/api/push/subscriptions", existingRequest, TestContext.Current.CancellationToken))
                back.EnsureSuccessStatusCode();
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            using var broadcaster = new UserNotificationBroadcaster();
            using var worker = new UserNotificationWorker(
                PostgresTestSupport.Configuration(connectionString, "push-worker", "Push Worker"),
                readiness, broadcaster, settings, NullLogger<UserNotificationWorker>.Instance);
            await worker.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (await ExistsAsync(connectionString,
                           "SELECT EXISTS (SELECT 1 FROM web_push_subscriptions WHERE owner_user_id=@id);", other.Id))
                {
                    Assert.True(DateTime.UtcNow < deadline);
                    await Task.Delay(100, TestContext.Current.CancellationToken);
                }
            }
            finally
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AStandaloneUserMessageLeavesAnOpenQuestion()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"notification-message-{Guid.NewGuid():N}",
            "Notification Message User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var executionId = await InsertPendingQuestionAsync(
                connectionString, owner.Id, conversation);

            using var response = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/messages",
                new { content = "Record this without starting a run." },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(executionId, await ReadPendingId(connectionString, conversation.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task DueQuestionProducesExactlyOneNotificationWithoutAProviderRun()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"notification-reminder-{Guid.NewGuid():N}",
            "Notification Reminder User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        try
        {
            ConversationResponse conversation;
            await using (var factory = new DatabaseApplicationFactory(connectionString, owner))
            using (var client = factory.CreateClient())
                conversation = await PostgresTestSupport.CreateConversation(client);

            var executionId = await InsertPendingQuestionAsync(
                connectionString, owner.Id, conversation);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var due = new NpgsqlCommand("""
                    UPDATE pending_user_questions
                    SET reminder_due_at=clock_timestamp() - interval '1 second'
                    WHERE tool_execution_id=@execution;
                    """, connection);
                due.Parameters.AddWithValue("execution", executionId);
                Assert.Equal(1, await due.ExecuteNonQueryAsync(
                    TestContext.Current.CancellationToken));
            }

            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            using var broadcaster = new UserNotificationBroadcaster();
            using var subscription = broadcaster.Subscribe(owner.Id);
            Assert.NotNull(subscription);
            using var worker = new UserNotificationWorker(
                configuration, readiness, broadcaster,
                WebPushSettings.FromConfiguration(configuration),
                NullLogger<UserNotificationWorker>.Instance);
            await worker.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                var notification = (await subscription!.Reader.ReadAsync(
                    TestContext.Current.CancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))).Notification;
                Assert.NotNull(notification);
                Assert.Equal("needs_input_reminder", notification.Kind);
                Assert.Equal(executionId, notification.QuestionExecutionId);
                await Task.Delay(1_200, TestContext.Current.CancellationToken);
            }
            finally
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
            }

            await using var verify = new NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT q.reminded_at IS NOT NULL,
                       (SELECT count(*) FROM user_notification_events event
                        WHERE event.question_execution_id=q.tool_execution_id
                          AND event.kind='needs_input_reminder'),
                       (SELECT count(*) FROM runs run
                        WHERE run.conversation_id=q.conversation_id)
                FROM pending_user_questions q
                WHERE q.tool_execution_id=@execution;
                """, verify);
            command.Parameters.AddWithValue("execution", executionId);
            await using var reader = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(reader.GetBoolean(0));
            Assert.Equal(1L, reader.GetInt64(1));
            Assert.Equal(1L, reader.GetInt64(2));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The worker tells the owner's companion, with the title and the agent, and nobody else's; what it missed is the last
    // day's events after its last one, and a question only while it still waits.
    [PostgreSqlFact]
    public async Task ACompanionHearsOfItsOwnersTurnsAndOfWhatItMissed()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"companion-notify-{Guid.NewGuid():N}", "Companion Notify User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"companion-other-{Guid.NewGuid():N}", "Companion Other User"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            async Task<long> EventAsync(string kind, string age, bool published, Guid? question = null)
            {
                await using var insert = new NpgsqlCommand($"""
                    WITH run AS (INSERT INTO runs (id, owner_user_id, conversation_id, status)
                        SELECT gen_random_uuid(), @owner, @conversation, 'succeeded' WHERE @question IS NULL RETURNING id)
                    INSERT INTO user_notification_events (owner_user_id, conversation_id, run_id, question_execution_id, kind, created_at, published_at)
                    SELECT @owner, @conversation, turn.id, @question, @kind, clock_timestamp() - @age::interval, CASE WHEN @published THEN clock_timestamp() END
                    FROM (SELECT id FROM run UNION ALL SELECT run_id FROM tool_executions WHERE id = @question) turn RETURNING id;
                    """, connection);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversation.Id);
                insert.Parameters.Add(new("question", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)question ?? DBNull.Value });
                insert.Parameters.AddWithValue("kind", kind);
                insert.Parameters.AddWithValue("age", age);
                insert.Parameters.AddWithValue("published", published);
                return (long)(await insert.ExecuteScalarAsync(token))!;
            }

            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            using var broadcaster = new UserNotificationBroadcaster();
            await using var mine = new CompanionDeviceRouterTests.FakeDevice();
            await using var theirs = new CompanionDeviceRouterTests.FakeDevice();
            var persistence = factory.Services.GetRequiredService<ICompanionRouterPersistence>();
            var companions = new CompanionDeviceRouter(new AnyDevice(persistence), TimeProvider.System, NullLogger<CompanionDeviceRouter>.Instance);
            foreach (var (device, account) in new[] { (mine, owner.Id), (theirs, other.Id) })
            {
                _ = companions.RunConnectionAsync(device.Server, CompanionDeviceRouterTests.Authenticated(Guid.NewGuid(), owner: account), CancellationToken.None);
                await device.SendAsync("hello", CompanionDeviceRouterTests.FakeDevice.Hello(1, 1, "dev-01") with { Capabilities = [CompanionProtocol.NotificationsCapability] });
                using var missed = await device.ReceiveAsync("missed_notifications");
                Assert.Equal(0, missed.RootElement.GetProperty("turn_completed").GetInt32());
            }
            var id = await EventAsync("turn_completed", "0 seconds", published: false);
            using (var worker = new UserNotificationWorker(configuration, readiness, broadcaster, WebPushSettings.FromConfiguration(configuration),
                NullLogger<UserNotificationWorker>.Instance, companions: companions))
            {
                await worker.StartAsync(token);
                using var shown = await mine.ReceiveAsync("notification");
                Assert.Equal(id, shown.RootElement.GetProperty("event_id").GetInt64());
                Assert.Equal(conversation.Id.ToString("D"), shown.RootElement.GetProperty("conversation_id").GetString());
                Assert.Equal(conversation.Title, shown.RootElement.GetProperty("conversation_title").GetString());
                await worker.StopAsync(token);
            }
            Assert.DoesNotContain("notification", await theirs.DrainAsync());

            // A new companion starts from now, one that was away hears what is still worth telling.
            var none = await persistence.ReadMissedNotificationsAsync(owner.Id, null, token);
            Assert.Equal(id, none.LastEventId);
            Assert.Empty(none.Events);
            await EventAsync("turn_completed", "25 hours", published: true);
            var failed = await EventAsync("turn_failed", "2 hours", published: true);
            var answered = await InsertPendingQuestionAsync(connectionString, owner.Id, conversation);
            await EventAsync("needs_input", "1 hour", published: true, question: answered);
            await using (var answer = new NpgsqlCommand("DELETE FROM pending_user_questions WHERE tool_execution_id = @question;", connection))
            {
                answer.Parameters.AddWithValue("question", answered);
                Assert.Equal(1, await answer.ExecuteNonQueryAsync(token));
            }
            var waiting = await InsertPendingQuestionAsync(connectionString, owner.Id, conversation);
            var asked = await EventAsync("needs_input", "1 hour", published: true, question: waiting);
            await EventAsync("turn_completed", "0 seconds", published: false);
            var away = await persistence.ReadMissedNotificationsAsync(owner.Id, id, token);
            Assert.Equal(asked, away.LastEventId);
            Assert.Equal([asked, failed], away.Events.Select(item => item.Id));
            Assert.Equal(waiting, away.Events[0].QuestionExecutionId);
            Assert.Empty((await persistence.ReadMissedNotificationsAsync(other.Id, 0, token)).Events);
            Assert.Null(await persistence.ReadNotificationAsync(other.Id, failed, token));
            Assert.Equal("turn_failed", (await persistence.ReadNotificationAsync(owner.Id, failed, token))!.Kind);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    // The real reads behind connections of devices that are not in the database.
    private sealed class AnyDevice(ICompanionRouterPersistence inner) : ICompanionRouterPersistence
    {
        public Task<CompanionWelcomeContext> GetWelcomeContextAsync(string os, string architecture, string version, CancellationToken cancellationToken) =>
            inner.GetWelcomeContextAsync(os, architecture, version, cancellationToken);
        public Task<bool> ApplyHelloAsync(Guid ownerUserId, Guid deviceId, DeviceHelloUpdate update, DateTimeOffset now, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task ApplyDeviceStateAsync(Guid ownerUserId, Guid deviceId, DeviceStateUpdate update, DateTimeOffset now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task TouchLastSeenAsync(Guid ownerUserId, Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<MissedNotifications> ReadMissedNotificationsAsync(Guid ownerUserId, long? lastEventId, CancellationToken cancellationToken) =>
            inner.ReadMissedNotificationsAsync(ownerUserId, lastEventId, cancellationToken);
        public Task<UserNotification?> ReadNotificationAsync(Guid ownerUserId, long eventId, CancellationToken cancellationToken) =>
            inner.ReadNotificationAsync(ownerUserId, eventId, cancellationToken);
    }

    [PostgreSqlFact]
    public async Task NotificationStateAndDismissalAreOwnerScoped()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"notification-owner-{Guid.NewGuid():N}", "Notification Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"notification-other-{Guid.NewGuid():N}", "Notification Other"));
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var ownerClient = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(ownerClient);
            var executionId = await InsertPendingQuestionAsync(
                connectionString, owner.Id, conversation);

            using (var state = await ownerClient.GetAsync(
                       "/api/notifications/state/v2", TestContext.Current.CancellationToken))
            {
                state.EnsureSuccessStatusCode();
                using var body = await JsonDocument.ParseAsync(
                    await state.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken),
                    cancellationToken: TestContext.Current.CancellationToken);
                var question = Assert.Single(body.RootElement.GetProperty("pendingQuestions")
                    .EnumerateArray());
                Assert.Equal(executionId, question.GetProperty("executionId").GetGuid());
                Assert.Equal(conversation.Id, question.GetProperty("conversationId").GetGuid());
            }
            using (var state = await otherClient.GetAsync(
                       "/api/notifications/state/v2", TestContext.Current.CancellationToken))
            {
                state.EnsureSuccessStatusCode();
                using var body = await JsonDocument.ParseAsync(
                    await state.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken),
                    cancellationToken: TestContext.Current.CancellationToken);
                Assert.Empty(body.RootElement.GetProperty("pendingQuestions").EnumerateArray());
            }

            var path = $"/api/conversations/{conversation.Id}/pending-question/{executionId}";
            using (var denied = await otherClient.DeleteAsync(
                       path, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var dismissed = await ownerClient.DeleteAsync(
                       path, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.NoContent, dismissed.StatusCode);
            Assert.Null(await ReadPendingId(connectionString, conversation.Id));

            using var configuration = await ownerClient.GetAsync(
                "/api/push/configuration", TestContext.Current.CancellationToken);
            configuration.EnsureSuccessStatusCode();
            using var configurationJson = await JsonDocument.ParseAsync(
                await configuration.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken),
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(configurationJson.RootElement.GetProperty("available").GetBoolean());
            Assert.Equal(900,
                configurationJson.RootElement.GetProperty("reminderSeconds").GetInt32());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OnlyTheAnswerEndsAnOpenQuestionAndItsQueuedNotifications()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"notification-admission-{Guid.NewGuid():N}",
            "Notification Admission User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = Guid.NewGuid();
            var executionId = Guid.NewGuid();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var insert = new NpgsqlCommand("""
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
                        1, 1, 'pending-question', @turn,
                        'ask_user', '{"prompt":"Continue?","choices":[{"label":"Yes"},{"label":"No"}]}',
                        '{"status":"awaiting_user"}', 'ask_user', 'succeeded', 0,
                        clock_timestamp() - interval '1 second', clock_timestamp());
                    INSERT INTO pending_user_questions (
                        conversation_id, owner_user_id, run_id, tool_execution_id)
                    VALUES (@conversation, @owner, @run, @execution);
                    INSERT INTO user_notification_events (
                        owner_user_id, conversation_id, run_id,
                        question_execution_id, kind)
                    VALUES (@owner, @conversation, @run, @execution, 'needs_input');
                    """, connection);
                insert.Parameters.AddWithValue("run", runId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("agent", conversation.AgentId);
                insert.Parameters.AddWithValue("conversation", conversation.Id);
                insert.Parameters.AddWithValue("execution", executionId);
                insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            // The same words as an ordinary turn are not the answer.
            var turns = $"/api/conversations/{conversation.Id}/turns";
            Guid ordinary;
            using (var response = await client.PostAsJsonAsync(turns, new { content = "Yes", requestId = "message-1" }, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                ordinary = (await response.Content.ReadFromJsonAsync<TurnResponse>(TestContext.Current.CancellationToken))!.Run.Id;
            }
            Assert.Equal((true, true), await OpenAsync());
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var end = new NpgsqlCommand("UPDATE runs SET status='succeeded', completed_at=clock_timestamp() WHERE id=@run", connection);
                end.Parameters.AddWithValue("run", ordinary);
                await end.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            Assert.Equal((true, true), await OpenAsync());

            using (var response = await client.PostAsJsonAsync(turns,
                       new { content = "Yes", requestId = "answer-1", answerToQuestionId = executionId }, TestContext.Current.CancellationToken))
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal((false, false), await OpenAsync());

            async Task<(bool Question, bool Notification)> OpenAsync()
            {
                await using var verify = new NpgsqlConnection(connectionString);
                await verify.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = new NpgsqlCommand("""
                    SELECT
                      EXISTS (SELECT 1 FROM pending_user_questions
                              WHERE tool_execution_id=@execution),
                      EXISTS (SELECT 1 FROM user_notification_events
                              WHERE question_execution_id=@execution);
                    """, verify);
                command.Parameters.AddWithValue("execution", executionId);
                await using var reader = await command.ExecuteReaderAsync(
                    TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                return (reader.GetBoolean(0), reader.GetBoolean(1));
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task<Guid?> ReadPendingId(
        string connectionString, Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT tool_execution_id FROM pending_user_questions WHERE conversation_id=@conversation",
            connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (Guid?)await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    private sealed record TurnResponse(MessageResponse Message, RunResponse Run);

    [PostgreSqlFact]
    public async Task QuestionBoundTurnRejectsStaleAnswersAndReplaysImmutableIdentity()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"question-turn-{Guid.NewGuid():N}", "Question Turn User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var questionId = await InsertPendingQuestionAsync(connectionString, owner.Id, conversation);
            var endpoint = $"/api/conversations/{conversation.Id}/turns";
            using (var stale = await client.PostAsJsonAsync(endpoint, new
            {
                content = "Yes",
                requestId = "answer",
                answerToQuestionId = Guid.NewGuid()
            }))
            {
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Contains("stale_question", await stale.Content.ReadAsStringAsync());
            }
            Assert.Equal(questionId, await ReadPendingId(connectionString, conversation.Id));
            var answer = new { content = "Yes", requestId = "answer", answerToQuestionId = questionId };
            using var admitted = await client.PostAsJsonAsync(endpoint, answer);
            Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
            var turn = await admitted.Content.ReadFromJsonAsync<TurnResponse>();
            Assert.NotNull(turn);
            Assert.Null(await ReadPendingId(connectionString, conversation.Id));
            using var replay = await client.PostAsJsonAsync(endpoint, answer);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal(turn.Run.Id, (await replay.Content.ReadFromJsonAsync<TurnResponse>())!.Run.Id);
            using var missingIdentity = await client.PostAsJsonAsync(endpoint,
                new { content = "Yes", requestId = "answer" });
            Assert.Equal(HttpStatusCode.Conflict, missingIdentity.StatusCode);
            using var changedIdentity = await client.PostAsJsonAsync(endpoint,
                new { content = "Yes", requestId = "answer", answerToQuestionId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Conflict, changedIdentity.StatusCode);
            using var staleRetry = await client.PostAsJsonAsync(endpoint,
                new { content = "Yes", requestId = "new-answer", answerToQuestionId = questionId });
            Assert.Equal(HttpStatusCode.Conflict, staleRetry.StatusCode);
            Assert.Contains("stale_question", await staleRetry.Content.ReadAsStringAsync());
            using var steer = await client.PostAsJsonAsync($"/api/runs/{turn.Run.Id}/steer", answer);
            Assert.Equal(HttpStatusCode.BadRequest, steer.StatusCode);
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    [PostgreSqlFact]
    public async Task IsolatedQuestionAndExplicitFollowUpStayWithinTheirOccurrence()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"scope-answer-{Guid.NewGuid():N}", "Scope Answer User"));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var question = await InsertPendingQuestionAsync(connectionString, owner.Id, conversation, isolated: true);
            var endpoint = $"/api/conversations/{conversation.Id}/turns";
            using var unscoped = await client.PostAsJsonAsync(endpoint, new { content = "Unbound answer", requestId = "unscoped" });
            Assert.Equal(HttpStatusCode.Conflict, unscoped.StatusCode);
            Assert.Contains("scope_selection_required", await unscoped.Content.ReadAsStringAsync());
            using var admitted = await client.PostAsJsonAsync(endpoint,
                new { content = "Yes", requestId = "scoped-answer", answerToQuestionId = question });
            Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
            var turn = (await admitted.Content.ReadFromJsonAsync<TurnResponse>())!;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using (var check = new NpgsqlCommand("""
                SELECT r.execution_scope_id=origin.execution_scope_id, m.execution_scope_id=r.execution_scope_id
                FROM runs r JOIN messages m ON m.run_id=r.id
                JOIN tool_executions question ON question.id=@question
                JOIN runs origin ON origin.id=question.run_id WHERE r.id=@run;
                """, connection))
            {
                check.Parameters.AddWithValue("question", question);
                check.Parameters.AddWithValue("run", turn.Run.Id);
                await using var reader = await check.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
            }
            await using (var finish = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@id", connection))
            {
                finish.Parameters.AddWithValue("id", turn.Run.Id);
                await finish.ExecuteNonQueryAsync();
            }
            var followUp = new { content = "Now test the result", requestId = "scoped-follow-up", resumeRunId = turn.Run.Id };
            using var resumed = await client.PostAsJsonAsync(endpoint, followUp);
            Assert.Equal(HttpStatusCode.Accepted, resumed.StatusCode);
            using var replay = await client.PostAsJsonAsync(endpoint, followUp);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            using var changed = await client.PostAsJsonAsync(endpoint,
                new { content = followUp.content, requestId = followUp.requestId, resumeRunId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            using var scopeList = await client.GetAsync($"/api/conversations/{conversation.Id}/execution-scopes");
            Assert.Equal(HttpStatusCode.OK, scopeList.StatusCode);
            var scopes = JsonDocument.Parse(await scopeList.Content.ReadAsStringAsync());
            Assert.True(scopes.RootElement.GetProperty("selectionRequired").GetBoolean());
            Assert.Single(scopes.RootElement.GetProperty("scopes").EnumerateArray());
        }
        finally { await PostgresTestSupport.DeleteUsers(connectionString, owner.Id); }
    }

    // The owned bounded protocol: at most 50 rows per page, an exact owner total, keyset
    // navigation reaching every retained question once, and independent agent/selected reads.
    [PostgreSqlFact]
    public async Task AttentionPagesAreBoundedOwnerScopedAndReachEveryQuestion()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attention-owner-{Guid.NewGuid():N}", "Attention Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attention-other-{Guid.NewGuid():N}", "Attention Other"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var ownerClient = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var first = await PostgresTestSupport.CreateConversation(ownerClient);
            var conversations = new List<ConversationResponse> { first };
            for (var index = 1; index < 53; index++)
            {
                using var created = await ownerClient.PostAsJsonAsync(
                    $"/api/agents/{first.AgentId}/conversations", new { title = $"Question {index}" }, token);
                conversations.Add((await created.Content.ReadFromJsonAsync<ConversationResponse>(token))!);
            }
            foreach (var conversation in conversations)
                await InsertPendingQuestionAsync(connectionString, owner.Id, conversation);
            var foreign = await PostgresTestSupport.CreateConversation(otherClient);
            await InsertPendingQuestionAsync(connectionString, other.Id, foreign);
            // Thirty questions share one timestamp: the execution ID orders them.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var stamp = new NpgsqlCommand("""
                    UPDATE pending_user_questions q SET created_at=
                        CASE WHEN ordered.position <= 30 THEN timestamptz '2026-01-01 00:00:00.123456+00'
                             ELSE timestamptz '2026-01-01 00:00:00.123456+00' + ordered.position * interval '1 microsecond' END
                    FROM (SELECT conversation_id, row_number() OVER (ORDER BY conversation_id) AS position
                          FROM pending_user_questions WHERE owner_user_id=@owner) ordered
                    WHERE q.conversation_id=ordered.conversation_id;
                    """, connection);
                stamp.Parameters.AddWithValue("owner", owner.Id);
                Assert.Equal(53, await stamp.ExecuteNonQueryAsync(token));
            }

            // Independent oracle: every owned question in (created_at, execution) order, read directly.
            var ordered = new List<Guid>();
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var all = new NpgsqlCommand("""
                    SELECT tool_execution_id FROM pending_user_questions WHERE owner_user_id=@owner
                    ORDER BY created_at, tool_execution_id;
                    """, connection);
                all.Parameters.AddWithValue("owner", owner.Id);
                await using var reader = await all.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) ordered.Add(reader.GetGuid(0));
            }
            var expected = ordered.ToArray();
            Assert.Equal(53, expected.Length);

            using var firstPage = await GetJsonAsync(ownerClient, "/api/notifications/state/v2", token);
            var root = firstPage.RootElement;
            Assert.Equal("attention-pages-v1", root.GetProperty("protocol").GetString());
            Assert.Equal(53, root.GetProperty("totalCount").GetInt64());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("previousCursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("selected").ValueKind);
            Assert.Equal(expected[..50], Executions(root));
            // Every conversation that waits, for the list's badges, also those beyond this page.
            Assert.Equal(conversations.Select(conversation => conversation.Id).Order(), PendingConversations(root).Order());
            var next = root.GetProperty("nextCursor").GetString()!;

            using var lastPage = await GetJsonAsync(ownerClient,
                $"/api/notifications/state/v2?cursor={Uri.EscapeDataString(next)}", token);
            Assert.Equal(expected[50..], Executions(lastPage.RootElement));
            Assert.Equal(JsonValueKind.Null, lastPage.RootElement.GetProperty("nextCursor").ValueKind);
            var previous = lastPage.RootElement.GetProperty("previousCursor").GetString()!;

            using var backPage = await GetJsonAsync(ownerClient,
                $"/api/notifications/state/v2?cursor={Uri.EscapeDataString(previous)}", token);
            Assert.Equal(expected[..50], Executions(backPage.RootElement));
            Assert.Equal(JsonValueKind.Null, backPage.RootElement.GetProperty("previousCursor").ValueKind);
            Assert.Equal(next, backPage.RootElement.GetProperty("nextCursor").GetString());

            var selected = conversations[^1];
            using var scoped = await GetJsonAsync(ownerClient,
                $"/api/notifications/state/v2?conversationId={selected.Id}", token);
            var point = scoped.RootElement.GetProperty("selected");
            Assert.Equal(selected.Id, point.GetProperty("conversationId").GetGuid());
            Assert.Equal(selected.Id, Assert.Single(point.GetProperty("pendingQuestions").EnumerateArray()).GetProperty("conversationId").GetGuid());

            // Another owner's identifiers read as absence and are never disclosed.
            using var foreignPoint = await GetJsonAsync(ownerClient,
                $"/api/notifications/state/v2?conversationId={foreign.Id}", token);
            Assert.DoesNotContain(foreign.Id, PendingConversations(foreignPoint.RootElement));
            Assert.Empty(foreignPoint.RootElement.GetProperty("selected").GetProperty("pendingQuestions").EnumerateArray());
            using var otherPage = await GetJsonAsync(otherClient, "/api/notifications/state/v2", token);
            Assert.Equal(1, otherPage.RootElement.GetProperty("totalCount").GetInt64());
            Assert.Equal(foreign.Id, Assert.Single(otherPage.RootElement.GetProperty("pendingQuestions").EnumerateArray())
                .GetProperty("conversationId").GetGuid());
            Assert.Equal([foreign.Id], PendingConversations(otherPage.RootElement));

            foreach (var malformed in new[]
                     {
                         "cursor=a1.00", "cursor=a01.00000000000000000000000000000000", "cursor=a1.0&cursor=a2.0",
                         "conversationId=nope", $"agentId={first.AgentId}", "limit=10", $"conversationId={selected.Id:N}"
                     })
            {
                using var rejected = await ownerClient.GetAsync($"/api/notifications/state/v2?{malformed}", token);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }

            // A cursor stays a position after its rows are gone: the page is empty, not an error.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var clear = new NpgsqlCommand(
                    "DELETE FROM pending_user_questions WHERE owner_user_id=@owner", connection);
                clear.Parameters.AddWithValue("owner", owner.Id);
                Assert.Equal(53, await clear.ExecuteNonQueryAsync(token));
            }
            using var emptied = await GetJsonAsync(ownerClient,
                $"/api/notifications/state/v2?cursor={Uri.EscapeDataString(next)}", token);
            Assert.Equal(0, emptied.RootElement.GetProperty("totalCount").GetInt64());
            Assert.Empty(emptied.RootElement.GetProperty("pendingQuestions").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, emptied.RootElement.GetProperty("previousCursor").ValueKind);
            Assert.Equal(JsonValueKind.Null, emptied.RootElement.GetProperty("nextCursor").ValueKind);

            static Guid[] PendingConversations(JsonElement page) => page.GetProperty("pendingConversationIds").EnumerateArray()
                .Select(id => id.GetGuid()).ToArray();
            static Guid[] Executions(JsonElement page) => page.GetProperty("pendingQuestions").EnumerateArray()
                .Select(question => question.GetProperty("executionId").GetGuid()).ToArray();
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    // The bounded event stream never carries question rows: it opens with one constant
    // invalidation (and repeats it on attention changes) so the client rereads its own page.
    [PostgreSqlFact]
    public async Task AttentionEventStreamSendsOnlyConstantInvalidations()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"attention-events-{Guid.NewGuid():N}", "Attention Events"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var execution = await InsertPendingQuestionAsync(connectionString, owner.Id, conversation);
            using var response = await client.GetAsync("/api/notifications/events/v2",
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var reader = new StreamReader(body);
            Assert.Equal("retry: 2000", await reader.ReadLineAsync(deadline.Token));
            Assert.Equal("", await reader.ReadLineAsync(deadline.Token));
            const string invalidation = "data: {\"protocol\":\"attention-pages-v1\"}";
            Assert.Equal("event: attention-invalidated", await reader.ReadLineAsync(deadline.Token));
            Assert.Equal(invalidation, await reader.ReadLineAsync(deadline.Token));
            Assert.Equal("", await reader.ReadLineAsync(deadline.Token));

            using (var dismissed = await client.DeleteAsync(
                       $"/api/conversations/{conversation.Id}/pending-question/{execution}", deadline.Token))
                Assert.Equal(HttpStatusCode.NoContent, dismissed.StatusCode);
            Assert.Equal("event: attention-invalidated", await reader.ReadLineAsync(deadline.Token));
            Assert.Equal(invalidation, await reader.ReadLineAsync(deadline.Token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    // The open questions' exact receipts (C-ATT-1), oldest first: the chat reads them when a question's run is
    // outside its loaded history, so it can still show and answer it.
    [PostgreSqlFact]
    public async Task PendingQuestionReceiptsAreTheExactOwnedQuestionRows()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"receipt-owner-{Guid.NewGuid():N}", "Receipt Owner"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"receipt-other-{Guid.NewGuid():N}", "Receipt Other"));
        var token = TestContext.Current.CancellationToken;
        try
        {
            await using var ownerFactory = new DatabaseApplicationFactory(connectionString, owner);
            await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
            using var ownerClient = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var asked = await PostgresTestSupport.CreateConversation(ownerClient);
            var quiet = await PostgresTestSupport.CreateConversation(ownerClient);
            var execution = await InsertPendingQuestionAsync(connectionString, owner.Id, asked);

            using var receipt = await GetJsonAsync(ownerClient, $"/api/conversations/{asked.Id}/pending-question", token);
            var question = Assert.Single(receipt.RootElement.GetProperty("questions").EnumerateArray());
            Assert.Equal(execution, question.GetProperty("id").GetGuid());
            Assert.Equal(asked.Id, question.GetProperty("conversationId").GetGuid());
            Assert.Equal("succeeded", question.GetProperty("status").GetString());
            Assert.Equal("Continue?", Assert.Single(question.GetProperty("questions").EnumerateArray()).GetProperty("prompt").GetString());
            using (var none = await GetJsonAsync(ownerClient, $"/api/conversations/{quiet.Id}/pending-question", token))
                Assert.Empty(none.RootElement.GetProperty("questions").EnumerateArray());

            // The agent asked again: both are open, oldest first, and count as two questions of one conversation.
            var again = await InsertPendingQuestionAsync(connectionString, owner.Id, asked);
            using (var both = await GetJsonAsync(ownerClient, $"/api/conversations/{asked.Id}/pending-question", token))
                Assert.Equal([execution, again], both.RootElement.GetProperty("questions").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            using (var page = await GetJsonAsync(ownerClient, $"/api/notifications/state/v2?conversationId={asked.Id}", token))
            {
                Assert.Equal(2, page.RootElement.GetProperty("totalCount").GetInt64());
                Assert.Equal([asked.Id], page.RootElement.GetProperty("pendingConversationIds").EnumerateArray().Select(id => id.GetGuid()));
                Guid[] Executions(JsonElement questions) => questions.EnumerateArray().Select(item => item.GetProperty("executionId").GetGuid()).ToArray();
                Assert.Equal([execution, again], Executions(page.RootElement.GetProperty("selected").GetProperty("pendingQuestions")));
                Assert.Equal([execution, again], Executions(page.RootElement.GetProperty("pendingQuestions")));
            }
            // Each is dismissed on its own.
            using (var dismissed = await ownerClient.DeleteAsync($"/api/conversations/{asked.Id}/pending-question/{again}", token))
                Assert.Equal(HttpStatusCode.NoContent, dismissed.StatusCode);
            Assert.Equal(execution, await ReadPendingId(connectionString, asked.Id));
            using (var foreign = await otherClient.GetAsync($"/api/conversations/{asked.Id}/pending-question", token))
                Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using (var response = await ownerClient.GetAsync($"/api/conversations/{asked.Id}/pending-question", token))
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

            // A question in a rewound run is no longer answerable: no receipt.
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(token);
            await using (var hide = new NpgsqlCommand(
                "UPDATE runs SET transcript_hidden_by=gen_random_uuid() WHERE id=(SELECT run_id FROM tool_executions WHERE id=@id)",
                connection))
            {
                hide.Parameters.AddWithValue("id", execution);
                Assert.Equal(1, await hide.ExecuteNonQueryAsync(token));
            }
            using (var hidden = await GetJsonAsync(ownerClient, $"/api/conversations/{asked.Id}/pending-question", token))
                Assert.Empty(hidden.RootElement.GetProperty("questions").EnumerateArray());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path, CancellationToken token)
    {
        using var response = await client.GetAsync(path, token);
        response.EnsureSuccessStatusCode();
        if (path.StartsWith("/api/notifications/state/v2", StringComparison.Ordinal))
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    private static async Task<Guid> InsertPendingQuestionAsync(
        string connectionString, Guid ownerId, ConversationResponse conversation, bool isolated = false)
    {
        var runId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
            SELECT @run,@owner,@conversation,'isolated',@run WHERE @isolated;
            INSERT INTO runs (id, owner_user_id, conversation_id, execution_scope_id, status)
            VALUES (@run, @owner, @conversation,
                CASE WHEN @isolated THEN @run ELSE (SELECT id FROM execution_scopes
                    WHERE conversation_id=@conversation AND kind='ordinary') END, 'succeeded');
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json,
                provider_result_content, command, status, exit_code,
                requested_at, completed_at)
            VALUES (
                @execution, @owner, @agent, @conversation, @run,
                1, 1, 'pending-question', @turn,
                'ask_user', '{"prompt":"Continue?","choices":[{"label":"Yes"},{"label":"No"}]}',
                '{"status":"awaiting_user"}', 'ask_user', 'succeeded', 0,
                clock_timestamp() - interval '1 second', clock_timestamp());
            INSERT INTO pending_user_questions (
                conversation_id, owner_user_id, run_id, tool_execution_id)
            VALUES (@conversation, @owner, @run, @execution);
            """, connection);
        insert.Parameters.AddWithValue("isolated", isolated);
        insert.Parameters.AddWithValue("run", runId);
        insert.Parameters.AddWithValue("owner", ownerId);
        insert.Parameters.AddWithValue("agent", conversation.AgentId);
        insert.Parameters.AddWithValue("conversation", conversation.Id);
        insert.Parameters.AddWithValue("execution", executionId);
        insert.Parameters.AddWithValue("turn", Guid.NewGuid());
        await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return executionId;
    }

    private static async Task<bool> ExistsAsync(
        string connectionString, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        return (bool)(await command.ExecuteScalarAsync(
            TestContext.Current.CancellationToken))!;
    }

    private sealed class PushService(HttpStatusCode status) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    // Account → Notifications → Send test notification: one push to one of the owner's own subscriptions through the worker
    // that owns the push transport, with the push service's answer as the result. A subscription the push service has
    // forgotten is removed; another account's subscription does not exist; once the worker stopped, nothing is sent.
    [PostgreSqlFact]
    public async Task ATestPushReportsThePushServicesAnswerAndCreatesNoNotification()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"push-test-{Guid.NewGuid():N}", "Push Tester"));
        var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"push-test-other-{Guid.NewGuid():N}", "Push Other"));
        var keys = P256Keys();
        var settings = new WebPushSettings(true, keys.Public, keys.Private, "mailto:operator@example.test");
        // What a browser gives for a subscription: an uncompressed P-256 point and a 16-byte secret.
        var browser = P256Keys();
        var auth = Encode(RandomNumberGenerator.GetBytes(16));
        async Task<Guid> SubscriptionAsync(Guid account)
        {
            var id = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO web_push_subscriptions (id, owner_user_id, endpoint, p256dh, auth) VALUES (@id, @owner, @endpoint, @p256dh, @auth)", connection);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", account);
            insert.Parameters.AddWithValue("endpoint", $"https://fcm.googleapis.com/fcm/send/test-{id:N}");
            insert.Parameters.AddWithValue("p256dh", browser.Public);
            insert.Parameters.AddWithValue("auth", auth);
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            return id;
        }
        UserNotificationWorker Worker(HttpMessageHandler handler, WebPushSettings? with = null)
        {
            var readiness = new DatabaseInitializationReadiness();
            readiness.MarkReady();
            return new UserNotificationWorker(PostgresTestSupport.Configuration(connectionString, "push-test-worker", "Push Test Worker"),
                readiness, new UserNotificationBroadcaster(), with ?? settings, NullLogger<UserNotificationWorker>.Instance, handler);
        }
        try
        {
            var mine = await SubscriptionAsync(owner.Id);
            var theirs = await SubscriptionAsync(other.Id);
            var token = TestContext.Current.CancellationToken;

            var accepting = new PushService(HttpStatusCode.Created);
            using (var worker = Worker(accepting))
            {
                Assert.Equal(PushTestOutcome.Sent, await worker.SendTestAsync(owner.Id, mine, token));
                Assert.Equal(1, accepting.Requests);
                Assert.Equal(PushTestOutcome.NotFound, await worker.SendTestAsync(owner.Id, theirs, token));
                Assert.Equal(PushTestOutcome.NotFound, await worker.SendTestAsync(owner.Id, Guid.NewGuid(), token));
                Assert.Equal(1, accepting.Requests);
            }
            Assert.False(await ExistsAsync(connectionString, "SELECT EXISTS (SELECT 1 FROM user_notification_events WHERE owner_user_id=@id);", owner.Id));

            using (var worker = Worker(new PushService(HttpStatusCode.Forbidden)))
                Assert.Equal(PushTestOutcome.Rejected, await worker.SendTestAsync(owner.Id, mine, token));
            using (var worker = Worker(new PushService(HttpStatusCode.ServiceUnavailable)))
                Assert.Equal(PushTestOutcome.Failed, await worker.SendTestAsync(owner.Id, mine, token));
            Assert.True(await ExistsAsync(connectionString, "SELECT EXISTS (SELECT 1 FROM web_push_subscriptions WHERE owner_user_id=@id);", owner.Id));

            // Released: a worker that was disposed sends nothing more.
            var afterStop = new PushService(HttpStatusCode.Created);
            var stopped = Worker(afterStop);
            stopped.Dispose();
            Assert.Equal(PushTestOutcome.Unavailable, await stopped.SendTestAsync(owner.Id, mine, token));
            Assert.Equal(0, afterStop.Requests);
            using (var unconfigured = Worker(afterStop, new WebPushSettings(false, null, null, null)))
                Assert.Equal(PushTestOutcome.Unavailable, await unconfigured.SendTestAsync(owner.Id, mine, token));

            using (var worker = Worker(new PushService(HttpStatusCode.Gone)))
                Assert.Equal(PushTestOutcome.Expired, await worker.SendTestAsync(owner.Id, mine, token));
            Assert.False(await ExistsAsync(connectionString, "SELECT EXISTS (SELECT 1 FROM web_push_subscriptions WHERE owner_user_id=@id);", owner.Id));
            Assert.True(await ExistsAsync(connectionString, "SELECT EXISTS (SELECT 1 FROM web_push_subscriptions WHERE owner_user_id=@id);", other.Id));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private static DatabaseApplicationFactory PushFactory(
        string connectionString, CurrentUser owner, WebPushSettings settings) =>
        new(connectionString, owner, configureServices: services =>
        {
            services.RemoveAll<WebPushSettings>();
            services.AddSingleton(settings);
        });

    private static (string Public, string Private) P256Keys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(true);
        return (Encode([4, .. parameters.Q.X!, .. parameters.Q.Y!]), Encode(parameters.D!));
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
