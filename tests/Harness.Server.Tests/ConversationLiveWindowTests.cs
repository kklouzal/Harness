using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationEventsTests
{

    /// <summary>One of ConversationEventsTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ConversationLiveWindowCases
    {
        [Fact]
        public void SnapshotSerializerChecksTransportBudgetIncludingJsonEscaping()
        {
            var exact = new string('a', ConversationEvents.MaxSnapshotBytes - 2);
            Assert.Equal(ConversationEvents.MaxSnapshotBytes, ConversationEvents.SerializeBounded(exact).Length);
            Assert.Throws<ConversationEvents.SnapshotTransportLimitException>(() =>
                ConversationEvents.SerializeBounded(exact + "a"));
            // Each control character occupies six JSON bytes although its UTF-8 storage is one.
            var rows = Enumerable.Repeat(new string('\u0001', 1_048_576), 3).ToArray();
            Assert.Throws<ConversationEvents.SnapshotTransportLimitException>(() => ConversationEvents.SerializeBounded(rows));
        }

        [PostgreSqlFact]
        public async Task LiveWindowBoundsHugeToolHistoryAndReasoningWithoutLosingRestContent()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-large-window-{Guid.NewGuid():N}", "SSE large window owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var runId = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var seed = new NpgsqlCommand("""
                        INSERT INTO runs(id,owner_user_id,conversation_id,status,completed_at)
                        VALUES(@run,@owner,@conversation,'succeeded',clock_timestamp());
                        INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                            sequence,run_sequence,provider_call_id,command,status,stdout,stderr,requested_at,started_at,completed_at,exit_code)
                        SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'large-'||n,
                            'true','succeeded',repeat('x',65536),repeat('y',65536),statement_timestamp()-interval '10 minutes',statement_timestamp()-interval '10 minutes',statement_timestamp()-interval '10 minutes',0
                        FROM generate_series(1,320) n;
                        INSERT INTO reasoning_messages(id,owner_user_id,conversation_id,run_id,run_sequence,content)
                        SELECT gen_random_uuid(),@owner,@conversation,@run,320+n,repeat('r',1048576)
                        FROM generate_series(1,55) n;
                        """, connection);
                    seed.Parameters.AddWithValue("run", runId);
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", conversation.AgentId);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    await seed.ExecuteNonQueryAsync();
                }
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true&includeOutput=false",
                    HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                var frame = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.True(System.Text.Encoding.UTF8.GetByteCount(frame.GetRawText()) < ConversationEvents.MaxSnapshotBytes);
                var tools = frame.GetProperty("toolExecutions").EnumerateArray().ToArray();
                Assert.Equal(100, tools.Length);
                Assert.Equal(Enumerable.Range(221, 100), tools.Select(row => row.GetProperty("runSequence").GetInt32()));
                Assert.All(tools, row =>
                {
                    Assert.False(row.TryGetProperty("stdout", out _));
                    Assert.False(row.TryGetProperty("stderr", out _));
                    Assert.Equal(65536, row.GetProperty("stdoutBytes").GetInt32());
                });
                var reasoning = frame.GetProperty("reasoningMessages").EnumerateArray().ToArray();
                Assert.Equal(50, reasoning.Length);
                Assert.All(reasoning, row =>
                {
                    Assert.False(row.TryGetProperty("content", out _));
                    Assert.Equal(1048576, row.GetProperty("contentBytes").GetInt32());
                });
                var coverage = frame.GetProperty("coverage");
                Assert.False(coverage.GetProperty("toolsComplete").GetBoolean());
                Assert.False(coverage.GetProperty("reasoningComplete").GetBoolean());
                Assert.False(coverage.GetProperty("historyComplete").GetBoolean());
                using var allToolsResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/tool-executions?includeOutput=false");
                using var allTools = JsonDocument.Parse(await allToolsResponse.Content.ReadAsStringAsync());
                Assert.Equal(320, allTools.RootElement.GetArrayLength());
                var firstToolId = tools[0].GetProperty("id").GetGuid();
                using var outputResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/tool-executions/output?ids={firstToolId}");
                using var output = JsonDocument.Parse(await outputResponse.Content.ReadAsStringAsync());
                Assert.Equal(new string('x', 65536), output.RootElement[0].GetProperty("stdout").GetString());
                using var legacy = await client.GetAsync($"/api/conversations/{conversation.Id}/events", cancellation.Token);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, legacy.StatusCode);
                using var error = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync(cancellation.Token));
                Assert.Contains("Reload Harness", error.RootElement.GetProperty("error").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task PartialWindowInvalidationSurvivesInvisibleOldEditsAndConcurrentNewRows()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-continuity-{Guid.NewGuid():N}", "SSE continuity owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,'user','message-'||n,
                        '2026-01-01'::timestamptz + n * interval '1 second'
                    FROM generate_series(1,80) n;
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("conversation", conversation.Id);
                    await seed.ExecuteNonQueryAsync();
                }
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true",
                    HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                var initial = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.Equal(50, initial.GetProperty("messages").GetArrayLength());
                Assert.False(initial.GetProperty("coverage").GetProperty("messagesComplete").GetBoolean());
                var broadcaster = factory.Services.GetRequiredService<AssistantDeltaBroadcaster>();
                await using (var edit = new NpgsqlCommand("""
                    UPDATE messages SET content='edited old history'
                    WHERE conversation_id=@conversation AND content='message-1';
                    DELETE FROM messages WHERE conversation_id=@conversation AND content='message-2';
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content)
                    VALUES(gen_random_uuid(),@owner,@conversation,'assistant','new live row');
                    """, connection))
                {
                    edit.Parameters.AddWithValue("owner", owner.Id);
                    edit.Parameters.AddWithValue("conversation", conversation.Id);
                    await edit.ExecuteNonQueryAsync();
                }
                broadcaster.NotifyDurableStateChanged(owner.Id, conversation.Id);
                var updated = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.Contains(updated.GetProperty("messages").EnumerateArray(), row => row.GetProperty("content").GetString() == "new live row");
                var invalidation = await ReadNamedFrame(reader, "conversation-history-invalidated", cancellation.Token);
                Assert.Equal(conversation.Id, invalidation.Data.GetProperty("conversationId").GetGuid());
                using var historyResponse = await client.GetAsync($"/api/conversations/{conversation.Id}/messages");
                using var history = JsonDocument.Parse(await historyResponse.Content.ReadAsStringAsync());
                Assert.Contains(history.RootElement.EnumerateArray(), row => row.GetProperty("content").GetString() == "edited old history");
                Assert.DoesNotContain(history.RootElement.EnumerateArray(), row => row.GetProperty("content").GetString() == "message-2");
                // A mutation with identical visible bytes still emits the reconciliation signal.
                await using var invisible = new NpgsqlCommand("UPDATE messages SET content='second old edit' WHERE conversation_id=@conversation AND content='edited old history'", connection);
                invisible.Parameters.AddWithValue("conversation", conversation.Id);
                await invisible.ExecuteNonQueryAsync();
                broadcaster.NotifyDurableStateChanged(owner.Id, conversation.Id);
                Assert.Equal(conversation.Id, (await ReadNamedFrame(reader, "conversation-history-invalidated", cancellation.Token)).Data.GetProperty("conversationId").GetGuid());
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task LiveWindowAppliesByteBudgetBeforeReturningWholeMessages()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-byte-window-{Guid.NewGuid():N}", "SSE byte window owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    SELECT gen_random_uuid(),@owner,@conversation,'user',repeat(chr(1),1048576),
                        '2026-01-01'::timestamptz+n*interval '1 second'
                    FROM generate_series(1,12) n;
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation.Id);
                await seed.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true",
                    HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                var state = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                var message = Assert.Single(state.GetProperty("messages").EnumerateArray());
                Assert.Equal(1048576, message.GetProperty("content").GetString()!.Length);
                Assert.False(state.GetProperty("coverage").GetProperty("messagesComplete").GetBoolean());
                Assert.True(System.Text.Encoding.UTF8.GetByteCount(state.GetRawText()) <= ConversationEvents.MaxSnapshotBytes);
                foreach (var query in new[] { "?liveWindow=", "?liveWindow=true&liveWindow=false", "?liveWindow=1" })
                {
                    using var rejected = await client.GetAsync($"/api/conversations/{conversation.Id}/events{query}", cancellation.Token);
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task LiveWindowRetainsOldActiveRunAndHeartbeatSendsOnlyInteractiveMetadata()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-active-window-{Guid.NewGuid():N}", "SSE active window owner"));
            var runtime = new ObservabilityExecRuntime();
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner, configureServices: services =>
                {
                    services.RemoveAll<IOwnerRuntimes>();
                    services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
                });
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var activeRun = Guid.NewGuid();
                var activeTool = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,started_at)
                    VALUES(@run,@owner,@conversation,'running','2026-01-01','2026-01-01');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,created_at,completed_at)
                    SELECT gen_random_uuid(),@owner,@conversation,'succeeded',
                        '2026-01-02'::timestamptz+n*interval '1 second', '2026-01-02'::timestamptz+n*interval '1 second'
                    FROM generate_series(1,120) n;
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,command,status)
                    VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'active-old-run','true','pending');
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,command,status,requested_at,started_at,completed_at,exit_code)
                    SELECT gen_random_uuid(),owner_user_id,@agent,conversation_id,id,1,1,'historical-'||id,
                        'true','succeeded',completed_at,completed_at,completed_at,0 FROM runs WHERE conversation_id=@conversation AND id<>@run;
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id);
                seed.Parameters.AddWithValue("conversation", conversation.Id);
                seed.Parameters.AddWithValue("agent", conversation.AgentId);
                seed.Parameters.AddWithValue("run", activeRun);
                seed.Parameters.AddWithValue("tool", activeTool);
                await seed.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true",
                    HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                var state = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.Contains(state.GetProperty("runs").EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeRun);
                Assert.Contains(state.GetProperty("toolExecutions").EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeTool);
                Assert.Equal(activeRun, runtime.RunId);
                var knownRunIds = state.GetProperty("runs").EnumerateArray().Select(row => row.GetProperty("id").GetGuid()).ToHashSet();
                Assert.All(state.GetProperty("toolExecutions").EnumerateArray(), row => Assert.Contains(row.GetProperty("runId").GetGuid(), knownRunIds));
                runtime.SessionStatus = "succeeded";
                var heartbeat = (await ReadNamedFrame(reader, "conversation-interactive-sessions", cancellation.Token)).Data;
                Assert.Equal(conversation.Id, heartbeat.GetProperty("conversationId").GetGuid());
                Assert.False(heartbeat.TryGetProperty("messages", out _));
                Assert.False(heartbeat.TryGetProperty("toolExecutions", out _));
                Assert.Equal("succeeded", Assert.Single(heartbeat.GetProperty("interactiveSessions").EnumerateArray()).GetProperty("status").GetString());
                // A new active run can lose its runtime listing while the previous
                // terminal's evidence still requires an older run identity.
                runtime.FailListing = true;
                var nextRun = Guid.NewGuid();
                await using var advance = new NpgsqlCommand("""
                    UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@old;
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                    VALUES(@next,@owner,@conversation,'running',clock_timestamp());
                    """, connection);
                advance.Parameters.AddWithValue("old", activeRun);
                advance.Parameters.AddWithValue("next", nextRun);
                advance.Parameters.AddWithValue("owner", owner.Id);
                advance.Parameters.AddWithValue("conversation", conversation.Id);
                await advance.ExecuteNonQueryAsync();
                factory.Services.GetRequiredService<AssistantDeltaBroadcaster>().NotifyDurableStateChanged(owner.Id, conversation.Id);
                var fallback = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.Contains(fallback.GetProperty("runs").EnumerateArray(), row => row.GetProperty("id").GetGuid() == activeRun);
                Assert.Contains(fallback.GetProperty("runs").EnumerateArray(), row => row.GetProperty("id").GetGuid() == nextRun);
                Assert.Equal(activeRun, Assert.Single(fallback.GetProperty("interactiveSessions").EnumerateArray()).GetProperty("runId").GetGuid());
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task SnapshotOutputPolicyUsesOneTransactionClockAcrossPreflightAndBody()
        {
            await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using var clock = new NpgsqlCommand("SELECT transaction_timestamp()", connection, transaction);
            var start = (DateTime)(await clock.ExecuteScalarAsync())!;
            var snapshotOutput = ToolOutputColumns.Output("te", include: false, transactionTime: true);
            var snapshotBytes = ToolOutputColumns.Bytes("te", include: false, transactionTime: true);
            Assert.Contains("transaction_timestamp()", snapshotOutput);
            Assert.Contains("transaction_timestamp()", snapshotBytes);
            Assert.DoesNotContain("statement_timestamp()", snapshotOutput);
            Assert.Contains("statement_timestamp()", ToolOutputColumns.Output("te", include: false));
            await using var command = new NpgsqlCommand($"""
                WITH te AS (SELECT 'succeeded'::text AS status,
                    @start - interval '120 seconds' + interval '1 microsecond' AS completed_at,
                    'recent'::text AS stdout, 'err'::text AS stderr)
                SELECT statement_timestamp()>@start+interval '1 microsecond',
                    {snapshotOutput}, {snapshotBytes},
                    {ToolOutputColumns.Output("te", include: false)}, {ToolOutputColumns.Bytes("te", include: false)}
                FROM te;
                """, connection, transaction);
            command.Parameters.AddWithValue("start", start);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.Equal("recent", reader.GetString(1));
            Assert.Equal("err", reader.GetString(2));
            Assert.Equal(9, reader.GetInt32(3));
            Assert.True(reader.IsDBNull(4));
            Assert.True(reader.IsDBNull(5));
            Assert.Equal(0, reader.GetInt32(6));
        }

        [PostgreSqlFact]
        public async Task TransportSheddingCanOmitTheOnlyMessageWithoutTruncatingReceipts()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"sse-empty-message-window-{Guid.NewGuid():N}", "SSE empty message window owner"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                client.Timeout = Timeout.InfiniteTimeSpan;
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var message = Guid.NewGuid(); var run = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand($"""
                    INSERT INTO messages(id,owner_user_id,conversation_id,role,content,created_at)
                    VALUES(@message,@owner,@conversation,'user',repeat(chr(1),1048576),'2026-01-01');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                    VALUES(@run,@owner,@conversation,'running',statement_timestamp());
                    -- With the message and the tool output more than one snapshot carries: summaries no longer bring their texts.
                    INSERT INTO run_steering_requests(id,owner_user_id,conversation_id,run_id,request_id,content,disposition,delivery_status)
                    SELECT gen_random_uuid(),@owner,@conversation,@run,'queued-'||n,repeat(chr(1),20000),'queued','pending' FROM generate_series(1,30) n;
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,
                        sequence,run_sequence,provider_call_id,command,status,stdout,stderr,exit_code,
                        requested_at,started_at,completed_at)
                    SELECT gen_random_uuid(),@owner,@agent,@conversation,@run,n,n,'escaped-'||n,
                        'true','failed',repeat(chr(1),65536),repeat(chr(1),65536),7,
                        statement_timestamp(),statement_timestamp(),statement_timestamp()
                    FROM generate_series(1,10) n;
                    INSERT INTO conversation_compactions(id,owner_user_id,conversation_id,status,
                        cutoff_kind,cutoff_source_id,cutoff_created_at,source_unit_count,source_rendered_tokens,
                        source_digest,output_rendered_tokens,context_tokens_before,context_tokens_after,
                        context_maximum_tokens,context_usage_unit,model,content,recent_content,created_at,completed_at,
                        {PostgresTestSupport.CompactionProviderColumns})
                    SELECT gen_random_uuid(),@owner,@conversation,'succeeded','ordinary_turn',@message,'2026-01-01',
                        1,100,repeat('a',64),20,150,70,200,'tokens','fixture-model',repeat(chr(1),100000),
                        repeat(chr(1),100000),statement_timestamp()+n*interval '1 microsecond',
                        statement_timestamp()+n*interval '1 microsecond',{PostgresTestSupport.CompactionProviderValues}
                    FROM generate_series(1,3) n;
                    """, connection);
                seed.Parameters.AddWithValue("owner", owner.Id); seed.Parameters.AddWithValue("conversation", conversation.Id);
                seed.Parameters.AddWithValue("agent", conversation.AgentId); seed.Parameters.AddWithValue("message", message);
                seed.Parameters.AddWithValue("run", run);
                await seed.ExecuteNonQueryAsync();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?liveWindow=true&includeOutput=false",
                    HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation.Token));
                var state = (await ReadNamedFrame(reader, "conversation-state", cancellation.Token)).Data;
                Assert.Empty(state.GetProperty("messages").EnumerateArray());
                Assert.False(state.GetProperty("coverage").GetProperty("messagesComplete").GetBoolean());
                Assert.Equal(10, state.GetProperty("toolExecutions").GetArrayLength());
                Assert.All(state.GetProperty("toolExecutions").EnumerateArray(), row => Assert.Equal(65536, row.GetProperty("stdout").GetString()!.Length));
                Assert.Equal(3, state.GetProperty("compactions").GetArrayLength());
                Assert.Equal(30, state.GetProperty("queuedTurns").GetArrayLength());
                Assert.True(System.Text.Encoding.UTF8.GetByteCount(state.GetRawText()) <= ConversationEvents.MaxSnapshotBytes);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
