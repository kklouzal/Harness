using System.Text.Json;
using ModelContextProtocol.Protocol;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Elicitation and progress of MCP calls in a conversation's run (docs/mcp.md#elicitation,
// docs/mcp.md#progress): pending requests are durable rows listed for the transcript, answered
// through the service with validation, bounded by a timeout, declined when nobody attends, and
// reported in the receipt; progress reaches the live tail bounded and rate limited.
public sealed partial class RunWorkerPostgreSqlTests
{
    private static McpToolExecutor.Request ElicitingRequest(Fixture fixture, McpServerConfig server, Guid execution,
        Action<McpProgress>? progress = null) =>
        new(fixture.UserId, fixture.ConversationId, fixture.RunId, execution, Workspace(fixture).EnsureOwner(fixture.UserId).RootPath,
            new(server.Id, server.Name, "ask", new string('a', 64)), """{"text":"x"}""", false, false, progress);

    private static async Task<McpElicitationService.View> PendingAsync(Fixture fixture, int count = 1)
    {
        IReadOnlyList<McpElicitationService.View> pending = [];
        await TestWait.UntilAsync(async () =>
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            pending = await McpElicitationService.ListPendingAsync(connection, null, fixture.UserId, fixture.ConversationId, CancellationToken.None);
            return pending.Count == count;
        });
        return pending[^1];
    }

    private static async Task<string> StatusAsync(Fixture fixture, Guid id)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT status FROM mcp_elicitations WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static JsonElement Receipt(HarnessToolResult result) => JsonDocument.Parse(result.Content).RootElement.Clone();

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web);

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerMcpElicitationCases
    {
        [PostgreSqlTheory]
        [InlineData(McpEra.July2026)]
        [InlineData(McpEra.November2025)]
        public async Task McpElicitationsAreListedAnsweredWithValidationAndReported(McpEra era)
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(era);
            reference.Tools = [McpReferenceServer.Tool("ask")];
            var ask = new ElicitRequestParams
            {
                Message = "Which branch should be deployed?",
                RequestedSchema = new()
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["branch"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema { Enum = ["main", "next"] },
                        ["count"] = new ElicitRequestParams.NumberSchema { Type = "integer", Minimum = 1, Maximum = 3 }
                    },
                    Required = ["branch"]
                }
            };
            reference.Call = McpElicitationTests.Eliciting(era, ask);
            var token = TestContext.Current.CancellationToken;
            try
            {
                var (store, connections, server) = await McpServerAsync(fixture, reference);
                var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(fixture.UserId, fixture.ConversationId, fixture.RunId));
                using var subscription = broadcaster.Subscribe(fixture.UserId, fixture.ConversationId)!;
                var elicitations = McpTestServices.Elicitations(store, broadcaster, TimeSpan.FromSeconds(30));
                var executor = McpTestServices.Executor(store, connections, elicitations);
                var target = await executor.SwitchedOnTargetAsync(fixture.UserId, new(server.Id, server.Name, "ask", ""), token);

                // Form: listed for the transcript, invalid answers refused, a valid one sent.
                var call = executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token);
                var pending = await PendingAsync(fixture);
                McpWireContract.Elicitation(JsonSerializer.SerializeToElement(pending, SnapshotJson));
                Assert.Equal(("ref", "ask", "form", "Which branch should be deployed?"), (pending.ServerName, pending.ToolName, pending.Mode, pending.Message));
                // The change is signalled after its commit, so the row can be visible a moment before the signal.
                Assert.True(await subscription.DurableStateChanges.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token));
                foreach (var (content, field) in new[] { ("""{"count":2}""", "content.branch"), ("""{"branch":"prod"}""", "content.branch"),
                    ("""{"branch":"main","count":7}""", "content.count"), ("""{"branch":"main","extra":1}""", "content") })
                {
                    var invalid = await Assert.ThrowsAsync<McpException>(() => elicitations.AnswerAsync(fixture.UserId, fixture.ConversationId,
                        pending.Id, "accept", JsonDocument.Parse(content).RootElement, token));
                    Assert.Equal((400, field), (invalid.HttpStatus, invalid.Field));
                }
                Assert.Equal("elicitation_not_found", (await Assert.ThrowsAsync<McpException>(() => elicitations.AnswerAsync(fixture.UserId,
                    Guid.NewGuid(), pending.Id, "decline", null, token))).Code);
                Assert.Equal("accepted", await elicitations.AnswerAsync(fixture.UserId, fixture.ConversationId, pending.Id, "accept",
                    JsonDocument.Parse("""{"branch":"next","count":2}""").RootElement, token));
                var receipt = Receipt(await call);
                Assert.Equal("succeeded", receipt.GetProperty("status").GetString());
                var received = JsonDocument.Parse(receipt.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
                Assert.Equal(("accept", "next", 2), (received.GetProperty("action").GetString(),
                    received.GetProperty("content").GetProperty("branch").GetString(), received.GetProperty("content").GetProperty("count").GetInt32()));
                var outcome = Assert.Single(receipt.GetProperty("elicitations").EnumerateArray());
                Assert.Equal(("form", "accepted"), (outcome.GetProperty("mode").GetString(), outcome.GetProperty("outcome").GetString()));
                Assert.Equal("accepted", await StatusAsync(fixture, pending.Id));
                Assert.Equal("elicitation_closed", (await Assert.ThrowsAsync<McpException>(() => elicitations.AnswerAsync(fixture.UserId,
                    fixture.ConversationId, pending.Id, "decline", null, token))).Code);

                // Decline and cancel reach the server as such.
                foreach (var action in new[] { "decline", "cancel" })
                {
                    call = executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token);
                    pending = await PendingAsync(fixture);
                    await Assert.ThrowsAsync<McpException>(() => elicitations.AnswerAsync(fixture.UserId, fixture.ConversationId, pending.Id,
                        action, JsonDocument.Parse("{}").RootElement, token));
                    await elicitations.AnswerAsync(fixture.UserId, fixture.ConversationId, pending.Id, action, null, token);
                    receipt = Receipt(await call);
                    Assert.Equal(action, JsonDocument.Parse(receipt.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement
                        .GetProperty("action").GetString());
                }

                // URL mode: accept is consent only and takes no content.
                reference.Call = McpElicitationTests.Eliciting(era, new ElicitRequestParams
                {
                    Mode = "url",
                    Message = "Connect your account.",
                    Url = "https://xn--80ak6aa92e.example/connect",
                    ElicitationId = "c1"
                });
                call = executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token);
                pending = await PendingAsync(fixture);
                McpWireContract.Elicitation(JsonSerializer.SerializeToElement(pending, SnapshotJson));
                Assert.Equal(("url", "https://xn--80ak6aa92e.example/connect", null), (pending.Mode, pending.Url, pending.Fields));
                Assert.Equal("content", (await Assert.ThrowsAsync<McpException>(() => elicitations.AnswerAsync(fixture.UserId,
                    fixture.ConversationId, pending.Id, "accept", JsonDocument.Parse("""{"x":1}""").RootElement, token))).Field);
                await elicitations.AnswerAsync(fixture.UserId, fixture.ConversationId, pending.Id, "accept", null, token);
                Assert.Equal("accept", JsonDocument.Parse(Receipt(await call).GetProperty("content")[0].GetProperty("text").GetString()!).RootElement
                    .GetProperty("action").GetString());

                // A URL that is not https is never shown: declined at once.
                reference.Call = McpElicitationTests.Eliciting(era, new ElicitRequestParams
                {
                    Mode = "url",
                    Message = "Open this.",
                    Url = "javascript:alert(1)",
                    ElicitationId = "c2"
                });
                receipt = Receipt(await executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token));
                Assert.Equal("declined", receipt.GetProperty("elicitations")[0].GetProperty("outcome").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(McpEra.July2026)]
        [InlineData(McpEra.November2025)]
        public async Task UnansweredElicitationsExpireAndUnattendedRunsDeclineAtOnce(McpEra era)
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(era);
            reference.Tools = [McpReferenceServer.Tool("ask")];
            reference.Call = McpElicitationTests.Eliciting(era, new ElicitRequestParams
            {
                Message = "Proceed?",
                RequestedSchema = new() { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { ["ok"] = new ElicitRequestParams.BooleanSchema() } }
            });
            var token = TestContext.Current.CancellationToken;
            try
            {
                // The call's own timeout (1 s) pauses while the owner is asked.
                var (store, connections, server) = await McpServerAsync(fixture, reference, callTimeoutSeconds: 1);
                var executor = McpTestServices.Executor(store, connections, McpTestServices.Elicitations(store, timeout: TimeSpan.FromSeconds(2)));
                var target = await executor.SwitchedOnTargetAsync(fixture.UserId, new(server.Id, server.Name, "ask", ""), token);
                var started = DateTimeOffset.UtcNow;
                var receipt = Receipt(await executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token));
                Assert.True(DateTimeOffset.UtcNow - started >= TimeSpan.FromSeconds(2));
                Assert.Equal("succeeded", receipt.GetProperty("status").GetString());
                Assert.Equal("decline", JsonDocument.Parse(receipt.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement
                    .GetProperty("action").GetString());
                Assert.Equal("expired", receipt.GetProperty("elicitations")[0].GetProperty("outcome").GetString());
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    Assert.Empty(await McpElicitationService.ListPendingAsync(connection, null, fixture.UserId, fixture.ConversationId, token));
                    await using var status = new NpgsqlCommand("SELECT status, resolution FROM mcp_elicitations WHERE run_id=@run", connection);
                    status.Parameters.AddWithValue("run", fixture.RunId);
                    await using var reader = await status.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    Assert.Equal("expired", reader.GetString(0));
                    Assert.Contains("Not answered", reader.GetString(1), StringComparison.Ordinal);
                }

                // A scheduled run: nobody attends, so the request is declined without a row.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var cron = new NpgsqlCommand("""
                        INSERT INTO cron_jobs(id, owner_user_id, agent_id, conversation_id, prompt, interval_seconds, max_run_duration_seconds,
                            isolated, one_shot, next_run_at)
                        VALUES(@job, @owner, @agent, @conversation, 'Check', 3600, 60, false, false, clock_timestamp() + interval '1 hour');
                        INSERT INTO cron_job_runs(cron_job_id, run_id, owner_user_id, agent_id, conversation_id, scheduled_for)
                        VALUES(@job, @run, @owner, @agent, @conversation, clock_timestamp());
                        """, connection);
                    cron.Parameters.AddWithValue("job", Guid.NewGuid());
                    cron.Parameters.AddWithValue("owner", fixture.UserId);
                    cron.Parameters.AddWithValue("agent", fixture.AgentId);
                    cron.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    cron.Parameters.AddWithValue("run", fixture.RunId);
                    await cron.ExecuteNonQueryAsync(token);
                }
                started = DateTimeOffset.UtcNow;
                receipt = Receipt(await executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, token));
                Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(2));
                var outcome = receipt.GetProperty("elicitations")[0];
                Assert.Equal("declined", outcome.GetProperty("outcome").GetString());
                Assert.Contains("Nobody attends", outcome.GetProperty("reason").GetString(), StringComparison.Ordinal);
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var count = new NpgsqlCommand("SELECT count(*) FROM mcp_elicitations WHERE run_id=@run", connection);
                    count.Parameters.AddWithValue("run", fixture.RunId);
                    Assert.Equal(1L, await count.ExecuteScalarAsync(token));
                }
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task LegacyElicitationsEndWithTheirCallAndOnlyLiveRequestsCountTowardTheLimit()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.November2025);
            reference.Tools = [McpReferenceServer.Tool("ask")];
            reference.Call = McpElicitationTests.Eliciting(McpEra.November2025, new ElicitRequestParams
            {
                Message = "Proceed?",
                RequestedSchema = new() { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { ["ok"] = new ElicitRequestParams.BooleanSchema() } }
            });
            var token = TestContext.Current.CancellationToken;
            try
            {
                var (store, connections, server) = await McpServerAsync(fixture, reference);
                var executor = McpTestServices.Executor(store, connections, McpTestServices.Elicitations(store, timeout: TimeSpan.FromMinutes(5)));
                var target = await executor.SwitchedOnTargetAsync(fixture.UserId, new(server.Id, server.Name, "ask", ""), token);
                // Eight requests left pending past their expiry (closing them is best effort) do not use up the conversation's eight.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using var stale = new NpgsqlCommand("""
                        INSERT INTO mcp_elicitations(id, owner_user_id, conversation_id, run_id, tool_execution_id, server_id, tool_name, mode,
                            message, fields, expires_at)
                        SELECT gen_random_uuid(), @owner, @conversation, @run, gen_random_uuid(), @server, 'ask', 'form', 'Old', '[]'::jsonb,
                            clock_timestamp() - interval '1 minute'
                        FROM generate_series(1, @count)
                        """, connection);
                    stale.Parameters.AddWithValue("owner", fixture.UserId);
                    stale.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    stale.Parameters.AddWithValue("run", fixture.RunId);
                    stale.Parameters.AddWithValue("server", server.Id);
                    stale.Parameters.AddWithValue("count", McpElicitationService.MaxPendingPerConversation);
                    await stale.ExecuteNonQueryAsync(token);
                }
                using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
                var call = executor.ExecuteAsync(ElicitingRequest(fixture, server, Guid.NewGuid()), target, run.Token);
                var pending = await PendingAsync(fixture);
                // The run is cancelled while the server's elicitation/create waits: a legacy request names no
                // call, but it still ends with the call it was attributed to, not at its five-minute timeout.
                await run.CancelAsync();
                try { await call; }
                catch (OperationCanceledException) { }
                await TestWait.UntilAsync(async () => await StatusAsync(fixture, pending.Id) == "cancelled");
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task McpProgressReachesTheLiveTailBoundedAndRateLimited()
        {
            var fixture = await CreateFixture();
            await using var reference = await McpReferenceServer.StartAsync(McpEra.July2026);
            reference.Tools = [McpReferenceServer.Tool("ask")];
            DateTimeOffset producingFrom = default, producedAt = default;
            reference.Call = async (request, context, token) =>
            {
                producingFrom = DateTimeOffset.UtcNow;
                for (var step = 1; step <= 40; step++)
                {
                    await context.Server.NotifyProgressAsync(request.ProgressToken!.Value,
                        new() { Progress = step, Total = 40, Message = step == 40 ? "done\u0007" + new string('m', 300) : $"step {step}" },
                        cancellationToken: token);
                    await Task.Delay(10, token);
                }
                producedAt = DateTimeOffset.UtcNow;
                // Past the rate limit's interval, so the latest report is delivered while the call runs.
                await Task.Delay(400, token);
                return new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] };
            };
            var token = TestContext.Current.CancellationToken;
            try
            {
                var (store, connections, server) = await McpServerAsync(fixture, reference);
                var broadcaster = new AssistantDeltaBroadcaster();
                Assert.True(broadcaster.Start(fixture.UserId, fixture.ConversationId, fixture.RunId));
                using var subscription = broadcaster.Subscribe(fixture.UserId, fixture.ConversationId)!;
                var executor = McpTestServices.Executor(store, connections);
                var target = await executor.SwitchedOnTargetAsync(fixture.UserId, new(server.Id, server.Name, "ask", ""), token);
                var execution = Guid.NewGuid();
                var reports = new List<(DateTimeOffset At, McpProgress Progress)>();
                var result = await executor.ExecuteAsync(ElicitingRequest(fixture, server, execution, progress =>
                {
                    lock (reports) reports.Add((DateTimeOffset.UtcNow, progress));
                    broadcaster.PublishToolProgress(fixture.UserId, fixture.ConversationId, fixture.RunId, execution, progress);
                }), target, token);
                Assert.True(result.Success);
                lock (reports)
                {
                    // 40 notifications over at least 400 ms (longer on a busy host), at most one report per interval while
                    // they arrive plus the trailing latest one: far fewer than 40. The bound follows the actual span.
                    var intervals = (int)Math.Ceiling((producedAt - producingFrom) / McpToolExecutor.ProgressInterval);
                    Assert.InRange(reports.Count, 2, intervals + 2);
                    Assert.All(reports.Zip(reports.Skip(1)), pair => Assert.True(pair.Second.At - pair.First.At >= TimeSpan.FromMilliseconds(200)));
                    var last = reports[^1].Progress;
                    Assert.Equal((40d, 40d), (last.Progress, last.Total));
                    Assert.Equal(McpToolExecutor.MaxProgressMessageLength, last.Message!.Length);
                    Assert.DoesNotContain('\u0007', last.Message);
                }
                // Latest wins on the live tail.
                Assert.True(subscription.ToolProgress.TryRead(out var live));
                Assert.Equal((execution, 40d, fixture.RunId), (live.ToolExecutionId, live.Progress, live.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
