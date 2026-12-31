using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Moving a running command to the background as the web client asks for it, and the agent's setting for it.</summary>
public sealed class BackgroundCommandEndpointTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [PostgreSqlFact]
    public async Task ARunningCommandMovesOnceAndItsCallShowsHowItStands()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"background-{Guid.NewGuid():N}", "Background"));
        var root = Directory.CreateTempSubdirectory("harness-background-").FullName;
        var workspaces = TestWorkspaces.Create(root);
        await using var runtime = new MovableExecRuntime(descriptor => workspaces.EnsureAgentWorkspace(descriptor.OwnerUserId, descriptor.AgentId));
        try
        {
            await using var app = new DatabaseApplicationFactory(cs, owner, root, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(runtime));
            });
            using var client = app.CreateClient();
            app.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
            // Stopped before the application is disposed, as a host does: a worker that still waits on a disposed signal never ends.
            var worker = app.Services.GetRequiredService<ExecJobWorker>();
            await using var stopping = new StoppedOnDispose(worker);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var directory = workspaces.EnsureAgentWorkspace(owner.Id, conversation.AgentId);
            Guid run;
            using (var turn = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns", new { content = "Build it" }, Token))
                run = (await Body(turn)).GetProperty("run").GetProperty("id").GetGuid();
            var (moving, other) = (Guid.NewGuid(), Guid.NewGuid());
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(Token);
                await using var calls = new NpgsqlCommand("""
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,started_at)
                    VALUES (@moving,@owner,@agent,@conversation,@run,1,1,'call-1','make','running',clock_timestamp()),
                           (@other,@owner,@agent,@conversation,@run,2,2,'call-2','device command','running',clock_timestamp());
                    """, connection);
                calls.Parameters.AddWithValue("moving", moving);
                calls.Parameters.AddWithValue("other", other);
                calls.Parameters.AddWithValue("owner", owner.Id);
                calls.Parameters.AddWithValue("agent", conversation.AgentId);
                calls.Parameters.AddWithValue("conversation", conversation.Id);
                calls.Parameters.AddWithValue("run", run);
                await calls.ExecuteNonQueryAsync(Token);
            }
            var claim = (await RunWorker.ClaimAsync(cs))!;
            Assert.Equal(run, claim.Id);
            var roots = workspaces.AgentRoots();
            var commands = app.Services.GetRequiredService<ForegroundCommands>();
            var outcome = commands.ExecuteAsync(new(claim, conversation.AgentId, roots.Prepare(await roots.ResolveAsync(owner.Id, conversation.AgentId, conversation.Id, Token)),
                moving, "printf built; while [ ! -e go ]; do sleep 0.02; done; exit 3", TimeSpan.FromMinutes(1), ExecTool.MaxOutputBytes), runtime, Token);
            var toolCalls = $"/api/conversations/{conversation.Id}/tool-executions";

            // Before the job worker runs, nothing could take the command over.
            using (var early = await client.PostAsync($"{toolCalls}/{moving}/background", null, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
                Assert.Contains("stays in the foreground", (await Body(early)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            app.Services.GetRequiredService<ServerRecoveryReadiness>().MarkRunsRecovered(); // The run worker's part; it is not hosted here.
            await worker.StartAsync(CancellationToken.None);
            await TestWait.UntilAsync(() => worker.TryAdopt(_ => Task.CompletedTask));

            Assert.True(await AvailableAsync(moving));
            // Only a call that a run waits for on this server.
            Assert.False(await AvailableAsync(other));
            using (var refused = await client.PostAsync($"{toolCalls}/{other}/background", null, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("Only a running command, on Harness, a device or an SSH host, a running MCP call or a picture or video in the making", (await Body(refused)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }
            using (var unknown = await client.PostAsync($"{toolCalls}/{Guid.NewGuid()}/background", null, Token))
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.False((await CallAsync(moving)).TryGetProperty("background", out _));

            for (var click = 0; click < 2; click++)
            {
                using var moved = await client.PostAsync($"{toolCalls}/{moving}/background", null, Token);
                Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
                Assert.Equal(moving, (await Body(moved)).GetProperty("jobId").GetGuid());
            }
            var receipt = (await outcome).Receipt;
            Assert.False(await AvailableAsync(moving));
            var running = await CallAsync(moving);
            Assert.Equal(("succeeded", receipt, "running"), (running.GetProperty("status").GetString(), running.GetProperty("stdout").GetString(),
                running.GetProperty("background").GetProperty("status").GetString()));

            // The context is not cleared away under a command that still reports to it.
            await ExecuteAsync(cs, "UPDATE tool_executions SET status='execution_failed', error='Stopped with its run.', completed_at=clock_timestamp() WHERE id=@id", other);
            await ExecuteAsync(cs, "UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@id", run);
            using (var clear = await client.PostAsync($"/api/conversations/{conversation.Id}/context-reset", null, Token))
            {
                Assert.Equal(HttpStatusCode.Conflict, clear.StatusCode);
                Assert.Contains("A background command of this conversation is still running", (await Body(clear)).GetProperty("error").GetString(), StringComparison.Ordinal);
            }

            await File.WriteAllTextAsync(Path.Combine(directory, "go"), "", Token);
            await TestWait.UntilAsync(async () => (await CallAsync(moving)).GetProperty("background").GetProperty("status").GetString() != "running");
            var ended = await CallAsync(moving);
            Assert.Equal(("succeeded", receipt), (ended.GetProperty("status").GetString(), ended.GetProperty("stdout").GetString()));
            Assert.Equal(("failed", 3), (ended.GetProperty("background").GetProperty("status").GetString(), ended.GetProperty("background").GetProperty("exitCode").GetInt32()));
            Assert.Equal(JsonValueKind.String, ended.GetProperty("background").GetProperty("completedAt").ValueKind);
            using (var finished = await client.PostAsync($"{toolCalls}/{other}/background", null, Token))
                Assert.Equal("This command has already finished.", (await Body(finished)).GetProperty("error").GetString());

            async Task<bool> AvailableAsync(Guid call) =>
                (await client.GetFromJsonAsync<JsonElement>($"{toolCalls}/{call}/background", Token)).GetProperty("available").GetBoolean();
            async Task<JsonElement> CallAsync(Guid call) =>
                (await client.GetFromJsonAsync<JsonElement>($"/api/runs/{run}/tool-executions", Token)).EnumerateArray()
                    .Single(row => row.GetProperty("id").GetGuid() == call);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(cs, owner.Id);
            Directory.Delete(root, true);
        }
    }

    [PostgreSqlFact]
    public async Task AnAgentsTimeBeforeCommandsMoveIsOptionalBoundedAndClearedWhenOmitted()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"background-after-{Guid.NewGuid():N}", "Background After"));
        try
        {
            await using var app = new DatabaseApplicationFactory(cs, owner);
            using var client = app.CreateClient();
            JsonElement created;
            using (var response = await client.PostAsJsonAsync("/api/agents", new { name = "Plain", systemPrompt = "" }, Token)) created = await Body(response);
            Assert.Equal(JsonValueKind.Null, created.GetProperty("backgroundAfterSeconds").ValueKind);
            var agent = $"/api/agents/{created.GetProperty("id").GetGuid()}";
            foreach (var invalid in new[] { 4, 86_401, -1 })
            {
                using var refused = await client.PutAsJsonAsync(agent, new { name = "Plain", systemPrompt = "", backgroundAfterSeconds = invalid }, Token);
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("from 5 to 86400 seconds", await refused.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
            }
            foreach (var valid in new[] { 5, 86_400, 60 })
            {
                using var updated = await client.PutAsJsonAsync(agent, new { name = "Plain", systemPrompt = "", backgroundAfterSeconds = valid }, Token);
                Assert.Equal(valid, (await Body(updated)).GetProperty("backgroundAfterSeconds").GetInt32());
            }
            using (var second = await client.PostAsJsonAsync("/api/agents", new { name = "Quick", systemPrompt = "", backgroundAfterSeconds = 30 }, Token))
                Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            Assert.Equal([60, 30], (await client.GetFromJsonAsync<JsonElement>("/api/agents", Token)).EnumerateArray()
                .Select(row => row.GetProperty("backgroundAfterSeconds").GetInt32()));
            using var cleared = await client.PutAsJsonAsync(agent, new { name = "Plain", systemPrompt = "" }, Token);
            Assert.Equal(JsonValueKind.Null, (await Body(cleared)).GetProperty("backgroundAfterSeconds").ValueKind);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private sealed class StoppedOnDispose(ExecJobWorker worker) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(worker.StopAsync(CancellationToken.None));
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Token), cancellationToken: Token);
        return document.RootElement.Clone();
    }

    private static async Task ExecuteAsync(string cs, string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await command.ExecuteNonQueryAsync(Token);
    }
}
