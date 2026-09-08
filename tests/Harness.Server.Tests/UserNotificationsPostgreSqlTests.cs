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
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"push-owner-{Guid.NewGuid():N}", "Push Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                    """, connection);
                fill.Parameters.AddWithValue("owner", owner.Id);
                fill.Parameters.AddWithValue("p256dh", keys.Public);
                fill.Parameters.AddWithValue("auth", Encode(new byte[16]));
                fill.Parameters.AddWithValue(
                    "maximum", UserNotificationEndpoints.MaxPushSubscriptionsPerOwner);
                Assert.Equal(UserNotificationEndpoints.MaxPushSubscriptionsPerOwner,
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
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task PostingStandaloneUserMessageAlsoClearsPendingQuestion()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                new { content = "Record this answer without starting a run." },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Null(await ReadPendingId(connectionString, conversation.Id));
            Assert.False(await ExistsAsync(connectionString, """
                SELECT EXISTS (SELECT 1 FROM user_notification_events
                               WHERE question_execution_id=@id);
                """, executionId));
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
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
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

    [PostgreSqlFact]
    public async Task NotificationStateAndDismissalAreOwnerScoped()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"notification-owner-{Guid.NewGuid():N}", "Notification Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
                       "/api/notifications/state", TestContext.Current.CancellationToken))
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
                       "/api/notifications/state", TestContext.Current.CancellationToken))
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
    public async Task AdmittingUserTurnClearsPendingQuestionAndItsQueuedNotifications()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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

            using var response = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/turns",
                new { content = "Yes", requestId = $"answer-{Guid.NewGuid():N}" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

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
            Assert.False(reader.GetBoolean(0));
            Assert.False(reader.GetBoolean(1));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HistoricalQuestionBackfillRunsOnceAndNeverResurrectsDismissal()
    {
        var baseConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_notifications_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(baseConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = $"{schema},public"
            }.ConnectionString;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"notification-{Guid.NewGuid():N}", "Notification User");
            var owner = await DatabaseInitializer.InitializeAsync(
                configuration, TestContext.Current.CancellationToken);
            var agentId = Guid.NewGuid();
            var conversationId = Guid.NewGuid();
            var runId = Guid.NewGuid();
            var executionId = Guid.NewGuid();

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO agents (id, owner_user_id, name, system_prompt)
                    VALUES (@agent, @owner, 'Worker', 'Policy');
                    INSERT INTO conversations (id, owner_user_id, agent_id, title)
                    VALUES (@conversation, @owner, @agent, 'Question');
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
                        1, 1, 'historical-question', @turn,
                        'ask_user', '{"prompt":"Continue?","choices":[{"label":"Yes"},{"label":"No"}]}',
                        '{"status":"awaiting_user"}', 'ask_user', 'succeeded', 0,
                        clock_timestamp() - interval '1 second', clock_timestamp());
                    DELETE FROM harness_schema_migrations
                    WHERE name='2026-09-04-pending-user-question-backfill';
                    """, connection);
                insert.Parameters.AddWithValue("agent", agentId);
                insert.Parameters.AddWithValue("owner", owner.Id);
                insert.Parameters.AddWithValue("conversation", conversationId);
                insert.Parameters.AddWithValue("run", runId);
                insert.Parameters.AddWithValue("execution", executionId);
                insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            _ = await DatabaseInitializer.InitializeAsync(
                configuration, TestContext.Current.CancellationToken);
            Assert.Equal(executionId, await ReadPendingId(connectionString, conversationId));

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var dismiss = new NpgsqlCommand(
                    "DELETE FROM pending_user_questions WHERE conversation_id=@conversation",
                    connection);
                dismiss.Parameters.AddWithValue("conversation", conversationId);
                Assert.Equal(1, await dismiss.ExecuteNonQueryAsync(
                    TestContext.Current.CancellationToken));
            }

            _ = await DatabaseInitializer.InitializeAsync(
                configuration, TestContext.Current.CancellationToken);
            Assert.Null(await ReadPendingId(connectionString, conversationId));
        }
        finally
        {
            await using var connection = new NpgsqlConnection(baseConnectionString);
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var drop = new NpgsqlCommand(
                $"DROP SCHEMA \"{schema}\" CASCADE;", connection);
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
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
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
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
