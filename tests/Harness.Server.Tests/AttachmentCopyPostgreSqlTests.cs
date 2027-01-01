using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>POST /api/conversations/{id}/attachments/copy (docs/media.md "Attach a file again"): a file that Harness already has
/// becomes a staged file of a conversation, without the browser sending it.</summary>
public sealed class AttachmentCopyPostgreSqlTests
{
    private static readonly byte[] Picture = [0x89, .. "PNG\r\n\x1a\nteal kettle"u8];

    // Two staged files with their own copies in the workspace; the bytes are stored once and stay for the one that is left.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileOfAMessageIsAttachedAgainAndEachOfTheTwoOutlivesTheOther(bool firstGoesFirst)
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.UploadAsync(fixture.Conversation);
        await fixture.SendAsync(fixture.Conversation, first);
        var other = (await PostgresTestSupport.CreateConversation(fixture.Client)).Id;
        var (status, copy) = await fixture.CopyAsync(other, new { attachmentId = first });
        Assert.Equal(HttpStatusCode.Created, status);
        var id = copy.GetProperty("id").GetGuid();
        Assert.NotEqual(first, id);
        Assert.Equal(("kettle.png", "image", "image/png", Picture.Length, true), (copy.GetProperty("fileName").GetString(), copy.GetProperty("kind").GetString(),
            copy.GetProperty("mediaType").GetString(), copy.GetProperty("byteLength").GetInt32(), copy.GetProperty("previewable").GetBoolean()));
        Assert.Equal(id, Assert.Single(await fixture.StagedAsync(other)));
        // The agent of the conversation has a file of its own to work with.
        Assert.Equal(Picture, await File.ReadAllBytesAsync(fixture.WorkspaceFile(copy.GetProperty("workspacePath").GetString()!)));
        Assert.Equal((long)Picture.Length, await fixture.ScalarAsync<long>("SELECT sum(octet_length(content)) FROM message_attachments WHERE owner_user_id=@owner"));

        // A third one is made from the copy, whose bytes are the first one's.
        var (_, again) = await fixture.CopyAsync(other, new { attachmentId = id });
        Assert.Equal((long)Picture.Length, await fixture.ScalarAsync<long>("SELECT sum(octet_length(content)) FROM message_attachments WHERE owner_user_id=@owner"));
        await fixture.SendAsync(other, id, again.GetProperty("id").GetGuid());

        await fixture.DeleteAsync(firstGoesFirst ? fixture.Conversation : other);
        foreach (var left in firstGoesFirst ? new[] { id, again.GetProperty("id").GetGuid() } : [first])
            Assert.Equal(Picture, await fixture.Client.GetByteArrayAsync($"/api/attachments/{left}/content"));
        Assert.Equal((long)Picture.Length, await fixture.ScalarAsync<long>("SELECT sum(octet_length(content)) FROM message_attachments WHERE owner_user_id=@owner"));
    }

    [PostgreSqlFact]
    public async Task ACopyTakenOffTheMessageLeavesTheFirstFileAlone()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.UploadAsync(fixture.Conversation);
        await fixture.SendAsync(fixture.Conversation, first);
        var (_, copy) = await fixture.CopyAsync(fixture.Conversation, new { attachmentId = first });
        var firstPath = await fixture.ScalarAsync<string>("SELECT workspace_relative_path FROM message_attachments WHERE id=@id", ("id", first));
        using (var delete = await fixture.Client.DeleteAsync($"/api/conversations/{fixture.Conversation}/attachments/{copy.GetProperty("id").GetGuid()}"))
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.False(File.Exists(fixture.WorkspaceFile(copy.GetProperty("workspacePath").GetString()!)));
        Assert.Equal(Picture, await File.ReadAllBytesAsync(fixture.WorkspaceFile(firstPath)));
        Assert.Equal(Picture, await fixture.Client.GetByteArrayAsync($"/api/attachments/{first}/content"));
    }

    // By its tool call: the file a tool made, or the picture kept of a file it viewed. That one goes with its call, the copy stays.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AToolsMediaIsAttachedByItsCallAndOutlivesIt(bool generated)
    {
        await using var fixture = await Fixture.CreateAsync();
        var file = await fixture.UploadAsync(fixture.Conversation);
        var run = await fixture.SendAsync(fixture.Conversation, file);
        var tool = Guid.NewGuid();
        await fixture.ExecuteAsync("""
            INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,provider_call_id,command,status,
                requested_at,started_at,completed_at,exit_code)
            VALUES (@tool,@owner,@agent,@conversation,@run,1,1,'call-1','x','succeeded',clock_timestamp(),clock_timestamp(),clock_timestamp(),0);
            """, ("tool", tool), ("agent", fixture.Agent), ("conversation", fixture.Conversation), ("run", run));
        await fixture.ExecuteAsync(generated
            ? "UPDATE message_attachments SET source_tool_execution_id=@tool, original_file_name='generated.png' WHERE id=@file AND octet_length(@bytes)>0"
            : "INSERT INTO tool_media_previews(tool_execution_id,media_type,content,sha256) SELECT @tool,'image/png',@bytes,sha256(@bytes) WHERE @file IS NOT NULL",
            ("tool", tool), ("file", file), ("bytes", Picture));
        var other = (await PostgresTestSupport.CreateConversation(fixture.Client)).Id;
        var (status, copy) = await fixture.CopyAsync(other, new { toolExecutionId = tool });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal((generated ? "generated.png" : "viewed-media.png", JsonValueKind.Null),
            (copy.GetProperty("fileName").GetString(), copy.GetProperty("sourceToolExecutionId").ValueKind));
        await fixture.DeleteAsync(fixture.Conversation);
        Assert.Equal(Picture, await fixture.Client.GetByteArrayAsync($"/api/attachments/{copy.GetProperty("id").GetGuid()}/preview"));
    }

    [PostgreSqlFact]
    public async Task NobodyAttachesAnotherAccountsFileOrIntoItsConversation()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var stranger = await Fixture.CreateAsync();
        var file = await fixture.UploadAsync(fixture.Conversation);
        var foreign = await stranger.UploadAsync(stranger.Conversation);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.CopyAsync(stranger.Conversation, new { attachmentId = file })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.CopyAsync(fixture.Conversation, new { attachmentId = foreign })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.CopyAsync(stranger.Conversation, new { toolExecutionId = Guid.NewGuid() })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.CopyAsync(stranger.Conversation, new { })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.CopyAsync(stranger.Conversation, new { attachmentId = foreign, toolExecutionId = foreign })).Status);
        Assert.Equal(foreign, Assert.Single(await stranger.StagedAsync(stranger.Conversation)));
    }

    // The same file twice is two files, as when it is uploaded twice, and they count toward the message's six.
    [PostgreSqlFact]
    public async Task CopiesCountTowardTheMessagesLimitAsUploadsDo()
    {
        await using var fixture = await Fixture.CreateAsync();
        var file = await fixture.UploadAsync(fixture.Conversation);
        for (var copies = 1; copies < AttachmentLimits.MaxFilesPerTurn; copies++)
            Assert.Equal(HttpStatusCode.Created, (await fixture.CopyAsync(fixture.Conversation, new { attachmentId = file })).Status);
        var (status, body) = await fixture.CopyAsync(fixture.Conversation, new { attachmentId = file });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Contains(AttachmentLimits.TurnLimitDescription, body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(AttachmentLimits.MaxFilesPerTurn, (await fixture.StagedAsync(fixture.Conversation)).Length);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _connectionString = PostgreSqlFactAttribute.ConnectionString!;
        private readonly DatabaseApplicationFactory _factory;
        private readonly Guid _owner;
        private readonly string _root;

        private Fixture(DatabaseApplicationFactory factory, HttpClient client, Guid owner, ConversationResponse conversation, string root) =>
            (_factory, Client, _owner, Conversation, Agent, _root) = (factory, client, owner, conversation.Id, conversation.AgentId, root);

        internal HttpClient Client { get; }
        internal Guid Agent { get; }
        internal Guid Conversation { get; }

        internal static async Task<Fixture> CreateAsync()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"attach-again-{Guid.NewGuid():N}", "Files"));
            var root = Directory.CreateTempSubdirectory("harness-attach-again-").FullName;
            var factory = new DatabaseApplicationFactory(cs, owner, root);
            var client = factory.CreateClient();
            return new(factory, client, owner.Id, await PostgresTestSupport.CreateConversation(client), root);
        }

        internal async Task<Guid> UploadAsync(Guid conversation)
        {
            using var body = new MultipartFormDataContent();
            using var file = new ByteArrayContent(Picture);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            body.Add(file, "file", "kettle.png");
            using var response = await Client.PostAsync($"/api/conversations/{conversation}/attachments", body);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        internal async Task<(HttpStatusCode Status, JsonElement Body)> CopyAsync(Guid conversation, object source)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{conversation}/attachments/copy", source);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        /// <summary>Sends the files with a message; its run ends at once.</summary>
        internal async Task<Guid> SendAsync(Guid conversation, params Guid[] files)
        {
            using var response = await Client.PostAsJsonAsync($"/api/conversations/{conversation}/turns",
                new { content = "What is this?", requestId = Guid.NewGuid().ToString("N"), attachmentIds = files });
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            var run = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("id").GetGuid();
            await ExecuteAsync("UPDATE runs SET status='cancelled',completed_at=clock_timestamp() WHERE id=@run", ("run", run));
            return run;
        }

        internal async Task<Guid[]> StagedAsync(Guid conversation) =>
            [.. (await Client.GetFromJsonAsync<JsonElement[]>($"/api/conversations/{conversation}/attachments"))!.Select(file => file.GetProperty("id").GetGuid())];

        internal string WorkspaceFile(string relative) =>
            Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).FirstOrDefault(path => path.EndsWith("/" + relative, StringComparison.Ordinal))
                ?? Path.Combine(_root, "missing", relative);

        internal async Task DeleteAsync(Guid conversation)
        {
            using var response = await Client.DeleteAsync($"/api/conversations/{conversation}");
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        internal Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) => ScalarAsync<object?>(sql, parameters);

        internal async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            if (sql.Contains("@owner", StringComparison.Ordinal)) command.Parameters.AddWithValue("owner", _owner);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            Directory.Delete(_root, recursive: true);
        }
    }
}
