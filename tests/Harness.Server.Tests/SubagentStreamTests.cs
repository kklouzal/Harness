using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ConversationEventsTests
{
    // The parent's conversation-state snapshot lists its children and updates when a child's
    // run changes; the hidden child conversation's transcript and stream stay owner-readable.
    [PostgreSqlFact]
    public async Task Stream_ListsSubagentsLiveAndChildConversationsAreReadableOnlyByTheirOwner()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"sse-subagents-{Guid.NewGuid():N}", "SSE Subagent Owner"));
        var stranger = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"sse-subagents-other-{Guid.NewGuid():N}", "SSE Subagent Stranger"));
        // SubagentStore cancels a retiring member's jobs through ExecJobStore, which resolves execution roots.
        var workspace = Directory.CreateTempSubdirectory("harness-sse-subagents-").FullName;
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            await using var strangerFactory = new DatabaseApplicationFactory(connectionString, stranger, workspace);
            using var client = factory.CreateClient();
            client.Timeout = Timeout.InfiniteTimeSpan;
            using var strangerClient = strangerFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var token = TestContext.Current.CancellationToken;

            var parentRun = Guid.NewGuid();
            var creationTool = Guid.NewGuid();
            RunWorker.RunClaim parent;
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,provider_id,provider_name,provider_type,
                        provider_base_url,provider_model,provider_request_timeout_seconds,provider_configuration)
                        SELECT @run,@owner,@conversation,'running',clock_timestamp(),id,name,type,base_url,model,request_timeout_seconds,'{}'::jsonb
                        FROM providers WHERE id=(SELECT provider_id FROM conversations WHERE id=@conversation);
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,command,status,requested_at,started_at)
                        VALUES(@tool,@owner,@agent,@conversation,@run,1,1,'create','subagent','running',clock_timestamp(),clock_timestamp());
                    SELECT provider_name,provider_type,provider_base_url,provider_model,provider_id FROM runs WHERE id=@run;
                    """, connection);
                command.Parameters.AddWithValue("run", parentRun);
                command.Parameters.AddWithValue("tool", creationTool);
                command.Parameters.AddWithValue("owner", owner.Id);
                command.Parameters.AddWithValue("agent", conversation.AgentId);
                command.Parameters.AddWithValue("conversation", conversation.Id);
                await using var row = await command.ExecuteReaderAsync(token);
                Assert.True(await row.ReadAsync(token));
                parent = new RunWorker.RunClaim(parentRun, owner.Id, conversation.Id, row.GetGuid(4), row.GetString(0),
                    row.GetString(1), row.IsDBNull(2) ? null : new Uri(row.GetString(2)), row.GetString(3), null,
                    TimeSpan.FromSeconds(60), AgentId: conversation.AgentId);
            }
            var started = await SubagentTestSupport.CreateAndStartAsync(factory.Services.GetRequiredService<SubagentStore>(),
                factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(), connectionString, parent, creationTool,
                "Parser audit", "Inspect the parser and report evidence.", token);
            var childId = started.RunId;
            var childConversation = started.ConversationId;
            var handle = started.Handle;

            using var requestCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await client.GetAsync($"/api/conversations/{conversation.Id}/events?includeOutput=false&liveWindow=true",
                HttpCompletionOption.ResponseHeadersRead, requestCancellation.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync(requestCancellation.Token);
            using var reader = new StreamReader(stream);
            var initial = (await ReadNamedFrame(reader, "conversation-state", requestCancellation.Token)).Data.GetProperty("subagents");
            Assert.False(initial.GetProperty("truncated").GetBoolean());
            var item = Assert.Single(initial.GetProperty("items").EnumerateArray());
            Assert.Equal(handle, item.GetProperty("handle").GetString());
            Assert.Equal(childConversation, item.GetProperty("conversationId").GetGuid());
            Assert.Equal("Parser audit", item.GetProperty("title").GetString());
            Assert.Equal("queued", item.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("startedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("outputTokensPerSecond").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("error").ValueKind);

            // The child's worker starts it and records a provider call; its notification reaches the parent's stream.
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand("""
                    UPDATE runs SET status='running',started_at=clock_timestamp(),
                        provider_metrics='{"outputTokens":90,"generationMilliseconds":1500,"derivedOutputTokensPerSecond":60}'::jsonb
                    WHERE id=@child;
                    """, connection);
                command.Parameters.AddWithValue("child", childId);
                await command.ExecuteNonQueryAsync(token);
            }
            RunWorker.NotifySubagentParent(factory.Services.GetRequiredService<AssistantDeltaBroadcaster>(),
                parent with { Id = childId, ConversationId = childConversation, ParentConversationId = conversation.Id });
            var updated = Assert.Single((await ReadNamedFrame(reader, "conversation-state", requestCancellation.Token))
                .Data.GetProperty("subagents").GetProperty("items").EnumerateArray());
            Assert.Equal("running", updated.GetProperty("status").GetString());
            Assert.Equal(60d, updated.GetProperty("outputTokensPerSecond").GetDouble());
            Assert.NotEqual(JsonValueKind.Null, updated.GetProperty("startedAt").ValueKind);

            // The child conversation: its owner reads its transcript and live stream (which lists no children of its own).
            using (var messages = await client.GetAsync($"/api/conversations/{childConversation}/messages", token))
            {
                Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
                using var body = JsonDocument.Parse(await messages.Content.ReadAsStringAsync(token));
                Assert.Equal("Inspect the parser and report evidence.", Assert.Single(body.RootElement.EnumerateArray()).GetProperty("content").GetString());
            }
            using (var childStream = await client.GetAsync($"/api/conversations/{childConversation}/events?includeOutput=false&liveWindow=true",
                HttpCompletionOption.ResponseHeadersRead, requestCancellation.Token))
            {
                Assert.Equal(HttpStatusCode.OK, childStream.StatusCode);
                using var childReader = new StreamReader(await childStream.Content.ReadAsStreamAsync(requestCancellation.Token));
                var child = (await ReadNamedFrame(childReader, "conversation-state", requestCancellation.Token)).Data;
                Assert.Equal(childConversation, child.GetProperty("conversationId").GetGuid());
                Assert.Equal(childId, Assert.Single(child.GetProperty("runs").EnumerateArray()).GetProperty("id").GetGuid());
                Assert.False(child.TryGetProperty("subagents", out _));
            }
            // The chat list has no child; a read by ID names its parent (the web shows it only there), and the parent has none.
            Assert.Equal([conversation.Id], (await client.GetFromJsonAsync<ConversationPage<ConversationResponse>>("/api/conversations", token))!
                .Conversations.Select(row => row.Id));
            {
                var rows = (await client.GetFromJsonAsync<ConversationPage<JsonElement>>(
                    $"/api/conversations?ids={conversation.Id},{childConversation}", token))!.Conversations.ToDictionary(row => row.GetProperty("id").GetGuid());
                Assert.Equal(conversation.Id, rows[childConversation].GetProperty("parentConversationId").GetGuid());
                Assert.Equal(JsonValueKind.Null, rows[conversation.Id].GetProperty("parentConversationId").ValueKind);
                Assert.Equal(JsonValueKind.Null, rows[childConversation].GetProperty("projectId").ValueKind);
            }
            using (var renamed = await client.PutAsJsonAsync($"/api/conversations/{childConversation}", new { title = "[Subagent] Parser audit" }, token))
            {
                using var body = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync(token));
                Assert.Equal(conversation.Id, body.RootElement.GetProperty("parentConversationId").GetGuid());
            }
            // A transcript row's children, at any status; the live list is in the snapshot, so a selector is required.
            using (var linked = await client.GetAsync($"/api/conversations/{conversation.Id}/subagents?toolExecutionId={creationTool}", token))
            {
                Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
                using var body = JsonDocument.Parse(await linked.Content.ReadAsStringAsync(token));
                var child = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
                Assert.Equal(childConversation, child.GetProperty("conversationId").GetGuid());
                Assert.Equal("running", child.GetProperty("status").GetString());
            }
            using (var linked = await client.GetAsync($"/api/conversations/{conversation.Id}/subagents?subagent={handle}", token))
                Assert.Equal(childConversation, Assert.Single(JsonDocument.Parse(await linked.Content.ReadAsStringAsync(token)).RootElement
                    .GetProperty("items").EnumerateArray()).GetProperty("conversationId").GetGuid());
            foreach (var query in new[] { "", $"?subagent={handle}&toolExecutionId={creationTool}", "?subagent=Not%20A%20Handle",
                $"?subagent={handle}&extra=1", $"?subagentId={childId}" })
            {
                using var invalid = await client.GetAsync($"/api/conversations/{conversation.Id}/subagents{query}", token);
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            // Another owner can read neither the parent's list nor the child.
            foreach (var path in new[] { $"/api/conversations/{conversation.Id}/events", $"/api/conversations/{childConversation}/events",
                $"/api/conversations/{childConversation}/messages", $"/api/conversations/{childConversation}/tool-executions",
                $"/api/conversations/{conversation.Id}/subagents?subagent={handle}" })
            {
                using var refused = await strangerClient.GetAsync(path, token);
                Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            }
            Assert.Empty((await strangerClient.GetFromJsonAsync<ConversationPage<JsonElement>>(
                $"/api/conversations?ids={conversation.Id},{childConversation}", token))!.Conversations);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, stranger.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }
}
