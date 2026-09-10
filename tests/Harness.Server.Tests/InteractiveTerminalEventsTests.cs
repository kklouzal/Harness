using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class InteractiveTerminalEventsTests
{
    [PostgreSqlFact]
    public async Task Stream_HidesMissingAndAnotherUsersSessionsBeforeCallingTheRuntime()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-owner-{Guid.NewGuid():N}", "Terminal Owner"));
        var other = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-other-{Guid.NewGuid():N}", "Terminal Other"));
        var runtime = new TerminalExecRuntime();
        try
        {
            await using var ownerFactory = Factory(connectionString, owner, runtime);
            await using var otherFactory = Factory(connectionString, other, runtime);
            using var ownerClient = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(ownerClient);
            var runId = await InsertRunningRun(connectionString, owner.Id, conversation.Id);
            var anotherConversation = await PostgresTestSupport.CreateConversation(ownerClient);
            var anotherRunId = await InsertRunningRun(
                connectionString, owner.Id, anotherConversation.Id);

            using var missing = await ownerClient.GetAsync(Path(Guid.NewGuid(), runId, runtime.SessionId));
            using var mismatched = await ownerClient.GetAsync(
                Path(conversation.Id, anotherRunId, runtime.SessionId));
            using var hidden = await otherClient.GetAsync(Path(conversation.Id, runId, runtime.SessionId));

            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, mismatched.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
            Assert.Equal("application/json", mismatched.Content.Headers.ContentType?.MediaType);
            Assert.Equal("application/json", hidden.Content.Headers.ContentType?.MediaType);
            Assert.Equal(0, runtime.ListCalls);
            Assert.Empty(runtime.ReadCalls);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Stream_UsesReconnectCursorAndEmitsOneBoundedTerminalFrame()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-stream-{Guid.NewGuid():N}", "Terminal Stream"));
        var runtime = new TerminalExecRuntime { SummaryOutputBytes = 5 };
        runtime.Results.Enqueue(new InteractiveResult(
            runtime.SessionId,
            "succeeded",
            0,
            " world",
            5,
            11,
            11,
            false,
            24,
            80,
            DateTime.UtcNow.AddSeconds(-1),
            DateTime.UtcNow,
            null));
        try
        {
            await using var factory = Factory(connectionString, owner, runtime);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = await InsertRunningRun(connectionString, owner.Id, conversation.Id);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                Path(conversation.Id, runId, runtime.SessionId) + "?offset=0");
            request.Headers.TryAddWithoutValidation("Last-Event-ID", "5");

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-cache", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
            Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
            Assert.Contains("retry: 2000\n", body, StringComparison.Ordinal);
            Assert.Contains("id: 11\nevent: terminal-output\ndata: ", body, StringComparison.Ordinal);
            var payload = ParseData(body);
            Assert.Equal(runtime.SessionId, payload.GetProperty("sessionId").GetGuid());
            Assert.Equal("succeeded", payload.GetProperty("status").GetString());
            Assert.Equal(" world", payload.GetProperty("output").GetString());
            Assert.Equal(5, payload.GetProperty("startOffset").GetInt64());
            Assert.Equal(11, payload.GetProperty("nextOffset").GetInt64());
            Assert.Equal([(5L, InteractiveTerminalEvents.ReadWaitSeconds)], runtime.ReadCalls);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Stream_HeartbeatsWhileQuietThenPublishesTerminalState()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-heartbeat-{Guid.NewGuid():N}", "Terminal Heartbeat"));
        var runtime = new TerminalExecRuntime();
        runtime.Results.Enqueue(Result(runtime.SessionId, "running", null));
        runtime.Results.Enqueue(Result(runtime.SessionId, "terminated", DateTime.UtcNow));
        try
        {
            await using var factory = Factory(connectionString, owner, runtime);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = await InsertRunningRun(connectionString, owner.Id, conversation.Id);

            using var response = await client.GetAsync(Path(conversation.Id, runId, runtime.SessionId));
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(": heartbeat\n\n", body, StringComparison.Ordinal);
            Assert.Contains("event: terminal-state", body, StringComparison.Ordinal);
            Assert.Equal(2, runtime.ReadCalls.Count);
            Assert.All(runtime.ReadCalls, call => Assert.Equal(
                InteractiveTerminalEvents.ReadWaitSeconds, call.WaitSeconds));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Stream_RejectsInvalidAndUnavailableCursorsBeforeOpeningSse()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-cursor-{Guid.NewGuid():N}", "Terminal Cursor"));
        var runtime = new TerminalExecRuntime { SummaryOutputBytes = 4 };
        try
        {
            await using var factory = Factory(connectionString, owner, runtime);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = await InsertRunningRun(connectionString, owner.Id, conversation.Id);

            using var invalid = await client.GetAsync(
                Path(conversation.Id, runId, runtime.SessionId) + "?offset=-1");
            using var unavailable = await client.GetAsync(
                Path(conversation.Id, runId, runtime.SessionId) + "?offset=5");

            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
            Assert.Equal("application/json", invalid.Content.Headers.ContentType?.MediaType);
            Assert.Equal("application/json", unavailable.Content.Headers.ContentType?.MediaType);
            Assert.Empty(runtime.ReadCalls);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public Task Stream_WaitsWhenRawBacklogCannotYetMakeDecodedProgress() => VerifyBacklogAsync(true);

    [PostgreSqlFact]
    public Task Stream_DrainsDecodableBacklogWithoutWaiting() => VerifyBacklogAsync(false);

    private static async Task VerifyBacklogAsync(bool partialUtf8)
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
            connectionString, $"terminal-backlog-{Guid.NewGuid():N}", "Terminal Backlog"));
        var runtime = new TerminalExecRuntime { SummaryOutputBytes = partialUtf8 ? 2 : 4 };
        runtime.Results.Enqueue(new InteractiveResult(
            runtime.SessionId, "running", null, partialUtf8 ? "" : "ab", 0,
            partialUtf8 ? 0 : 2, partialUtf8 ? 2 : 4, true, 24, 80,
            DateTime.UtcNow.AddSeconds(-1), null, null));
        runtime.Results.Enqueue(new InteractiveResult(
            runtime.SessionId, "succeeded", 0, partialUtf8 ? "€" : "cd",
            partialUtf8 ? 0 : 2, partialUtf8 ? 3 : 4, partialUtf8 ? 3 : 4, false,
            24, 80, DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow, null));
        try
        {
            await using var factory = Factory(connectionString, owner, runtime);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var runId = await InsertRunningRun(connectionString, owner.Id, conversation.Id);
            using var response = await client.GetAsync(Path(conversation.Id, runId, runtime.SessionId));
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, runtime.ReadCalls.Count);
            Assert.Equal((0L, 0), runtime.ReadCalls[0]);
            Assert.Equal((partialUtf8 ? 0L : 2L, partialUtf8 ? InteractiveTerminalEvents.ReadWaitSeconds : 0),
                runtime.ReadCalls[1]);
            Assert.Contains("event: terminal-output", body, StringComparison.Ordinal);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static DatabaseApplicationFactory Factory(
        string connectionString,
        CurrentUser user,
        TerminalExecRuntime runtime) =>
        new(connectionString, user, configureServices: services =>
        {
            services.RemoveAll<IExecRuntime>();
            services.AddSingleton<IExecRuntime>(runtime);
        });

    private static string Path(Guid conversationId, Guid runId, Guid sessionId) =>
        $"/api/conversations/{conversationId}/runs/{runId}/interactive-sessions/{sessionId}/events";

    private static JsonElement ParseData(string body)
    {
        var data = body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.StartsWith("data: ", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(data[6..]);
        return document.RootElement.Clone();
    }

    private static InteractiveResult Result(Guid sessionId, string status, DateTime? completedAt) =>
        new(sessionId, status, null, "", 0, 0, 0, false, 24, 80,
            DateTime.UtcNow.AddSeconds(-1), completedAt, null);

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

    private sealed class TerminalExecRuntime : IExecRuntime
    {
        internal Guid SessionId { get; } = Guid.NewGuid();
        internal long SummaryOutputBytes { get; init; }
        internal int ListCalls { get; private set; }
        internal Queue<InteractiveResult> Results { get; } = [];
        internal List<(long Offset, int WaitSeconds)> ReadCalls { get; } = [];

        public Task<ExecTool.ExecResult> ExecuteAsync(
            Guid agentId, string command, TimeSpan timeout, Guid executionId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ExecFileResult> ExecuteToFilesAsync(
            Guid agentId, string command, string stdoutRelativePath, string stderrRelativePath,
            TimeSpan? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ExecuteInteractiveAsync(
            Guid agentId, Guid runId, ExecInteractiveTool.Arguments arguments,
            int? activeSessionLimit,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(
            Guid agentId, Guid conversationId, PlaywrightPageTool.Arguments arguments,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InteractiveResult> ReadInteractiveAsync(
            Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds,
            CancellationToken cancellationToken)
        {
            Assert.Equal(SessionId, sessionId);
            ReadCalls.Add((offset, waitSeconds));
            return Task.FromResult(Results.Dequeue());
        }

        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([
                new InteractiveSessionSummary(
                    SessionId, agentId, runId, "bash", "running", null,
                    SummaryOutputBytes, 24, 80, DateTime.UtcNow, null, null)
            ]);
        }

        public Task CloseInteractiveSessionsAsync(
            Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
