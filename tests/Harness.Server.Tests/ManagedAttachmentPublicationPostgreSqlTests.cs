using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedAttachmentPublicationPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualMultipartPublisherCommitsOrRollsBackTheRowAndItsManagedCopy(bool rejectInsert)
    {
        await using var fixture = await Fixture.CreateAsync("upload");
        await using var rejection = rejectInsert ? await fixture.RejectInsertAsync() : null;
        await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Identity.OwnerUserId, "Managed upload fixture"), fixture.Workspace);
        using var client = factory.CreateClient();
        using var body = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(Fixture.Bytes);
        bytes.Headers.ContentType = new("text/plain");
        body.Add(bytes, "file", "actual-upload.txt");
        using var response = await client.PostAsync(
            $"/api/conversations/{fixture.Identity.ConversationId}/attachments", body);
        var workspace = factory.Services.GetRequiredService<WorkspaceSettings>()
            .EnsureAgentWorkspace(fixture.Identity.AgentId);
        if (rejectInsert)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.DoesNotContain("Synthetic", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.DoesNotContain(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories),
                path => path.StartsWith(System.IO.Path.Combine(workspace, "inbox") + "/", StringComparison.Ordinal));
            Assert.Equal(0L, await fixture.ConversationAttachmentCountAsync());
        }
        else
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var receipt = (await response.Content.ReadFromJsonAsync<AttachmentResponse>())!;
            Assert.Equal($"/api/conversations/{fixture.Identity.ConversationId}/attachments/{receipt.Id}",
                response.Headers.Location?.OriginalString);
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(System.IO.Path.Combine(workspace, receipt.WorkspacePath)));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Fixture.Bytes)).ToLowerInvariant(), receipt.Sha256);
            Assert.Equal(Fixture.Bytes.LongLength, receipt.ByteLength);
            Assert.Equal(1L, await fixture.ConversationAttachmentCountAsync());
            using (var staged = await client.GetAsync($"/api/attachments/{receipt.Id}/content"))
                Assert.Equal(HttpStatusCode.NotFound, staged.StatusCode); // Drafts are not published downloads.
            await using (var connection = await fixture.OpenAsync())
            await using (var terminal = new NpgsqlCommand("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE conversation_id=@conversation", connection))
            {
                terminal.Parameters.AddWithValue("conversation", fixture.Identity.ConversationId);
                await terminal.ExecuteNonQueryAsync();
            }
            using var admission = await client.PostAsJsonAsync($"/api/conversations/{fixture.Identity.ConversationId}/turns",
                new { content = "Publish staged attachment", requestId = Guid.NewGuid().ToString("N"), attachmentIds = new[] { receipt.Id } });
            Assert.Equal(HttpStatusCode.Accepted, admission.StatusCode); // Actual turn binding; hosted workers are absent.
            using var download = await client.GetAsync($"/api/attachments/{receipt.Id}/content");
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal(Fixture.Bytes, await download.Content.ReadAsByteArrayAsync());
        }
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualAssistantPublisherCommitsTheToolReceiptOrRetainsTheSourceOnRollback(bool rejectInsert)
    {
        await using var fixture = await Fixture.CreateAsync("tool");
        await using var rejection = rejectInsert ? await fixture.RejectInsertAsync() : null;
        await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Identity.OwnerUserId, "Managed assistant fixture"), fixture.Workspace);
        using var client = factory.CreateClient(); // Initialize actual dependency registration, no hosted workers.
        var workspace = factory.Services.GetRequiredService<WorkspaceSettings>()
            .EnsureAgentWorkspace(fixture.Identity.AgentId);
        var source = System.IO.Path.Combine(workspace, "actual-source.txt");
        await File.WriteAllBytesAsync(source, Fixture.Bytes);
        await using var connection = await fixture.OpenAsync();
        await using (var running = new NpgsqlCommand("""
            UPDATE tool_executions SET status='running',completed_at=NULL,exit_code=NULL,
                provider_result_content=NULL WHERE id=@id;
            """, connection))
        {
            running.Parameters.AddWithValue("id", fixture.Identity.ToolExecutionId!.Value);
            Assert.Equal(1, await running.ExecuteNonQueryAsync());
        }
        var claim = new RunWorker.RunClaim(fixture.Identity.RunId!.Value, fixture.Identity.OwnerUserId,
            fixture.Identity.ConversationId, Guid.NewGuid(), "Unused offline provider", "fixture", null,
            "fixture-model", null, TimeSpan.FromSeconds(30), AgentId: fixture.Identity.AgentId);
        Task<string> Publish() => factory.Services.GetRequiredService<AssistantAttachmentService>().AttachFileAsync(
            claim, fixture.Identity.AgentId, fixture.Identity.ToolExecutionId.Value, workspace,
            new("actual-source.txt", "text/plain"), CancellationToken.None);
        if (rejectInsert)
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(Publish);
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.DoesNotContain(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories),
                path => path.StartsWith(System.IO.Path.Combine(workspace, "outbox") + "/", StringComparison.Ordinal));
            Assert.Equal(0L, await fixture.ConversationAttachmentCountAsync());
        }
        else
        {
            var result = await Publish();
            using var receipt = JsonDocument.Parse(result);
            Assert.Equal("attached", receipt.RootElement.GetProperty("status").GetString());
            Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(System.IO.Path.Combine(workspace,
                receipt.RootElement.GetProperty("workspace_path").GetString()!)));
            Assert.Equal(1L, await fixture.ConversationAttachmentCountAsync());
            await using var tool = new NpgsqlCommand("SELECT status,provider_result_content FROM tool_executions WHERE id=@id", connection);
            tool.Parameters.AddWithValue("id", fixture.Identity.ToolExecutionId.Value);
            await using var reader = await tool.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("succeeded", reader.GetString(0));
            Assert.Equal(result, reader.GetString(1));
        }
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(source));
    }

    [PostgreSqlTheory]
    [InlineData("upload")]
    [InlineData("tool")]
    [InlineData("channel")]
    public async Task LostRealCommitAcknowledgementRecoversTheExactReceiptAndRetainsItsCopy(string source)
    {
        await using var fixture = await Fixture.CreateAsync(source);
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await fixture.LockFenceAsync(connection, transaction);
        using var file = await WorkspaceFileSystem.CreateNewFileAsync(
            fixture.Identity.WorkspacePath, fixture.Workspace, Fixture.Bytes, CancellationToken.None);
        await fixture.InsertAsync(connection, transaction);
        var lostAcknowledgement = new IOException("Synthetic lost COMMIT acknowledgement after actual commit");
        await ManagedAttachmentPublication.CommitAsync(connection, transaction,
            fixture.ConnectionString, file, fixture.Identity, CancellationToken.None, async token =>
            {
                await transaction.CommitAsync(token);
                throw lostAcknowledgement;
            });
        file.Rollback(); // A later error cannot unlink the recovered canonical copy.
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.Path));
        Assert.Equal(1L, await fixture.CountAsync());
    }

    [PostgreSqlFact]
    public async Task ProvenRollbackKeepsTheExactPrimaryAndExplicitlyRemovesOnlyItsCopy()
    {
        await using var fixture = await Fixture.CreateAsync("upload");
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await fixture.LockFenceAsync(connection, transaction);
        using var file = await WorkspaceFileSystem.CreateNewFileAsync(
            fixture.Identity.WorkspacePath, fixture.Workspace, Fixture.Bytes, CancellationToken.None);
        await fixture.InsertAsync(connection, transaction);
        var original = new IOException("Synthetic failure before COMMIT was dispatched");
        var failure = await Assert.ThrowsAsync<IOException>(() => ManagedAttachmentPublication.CommitAsync(
            connection, transaction, fixture.ConnectionString, file, fixture.Identity,
            CancellationToken.None, _ => Task.FromException(original)));
        Assert.Same(original, failure);
        file.Rollback(failure);
        Assert.False(File.Exists(fixture.Path));
        Assert.Equal(0L, await fixture.CountAsync());
    }

    [PostgreSqlTheory]
    [InlineData("unknown")]
    [InlineData("conflict")]
    public async Task UnknownOrConflictingDurabilityRetainsTheCopyAndReportsItsExactIdentity(string state)
    {
        await using var fixture = await Fixture.CreateAsync("upload");
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await fixture.LockFenceAsync(connection, transaction);
        using var file = await WorkspaceFileSystem.CreateNewFileAsync(
            fixture.Identity.WorkspacePath, fixture.Workspace, Fixture.Bytes, CancellationToken.None);
        await fixture.InsertAsync(connection, transaction);
        var original = new IOException("Synthetic lost acknowledgement");
        var expected = state == "conflict" ? fixture.Identity with { FileName = "conflicting.txt" } : fixture.Identity;
        // A deliberately unreachable local fixture destination, never production.
        var recoveryString = state == "unknown"
            ? new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            { Host = "127.0.0.1", Port = 1, Timeout = 1, SslMode = SslMode.Disable }.ConnectionString
            : fixture.ConnectionString;
        var failure = await Assert.ThrowsAsync<AttachmentPublicationUnconfirmedException>(() =>
            ManagedAttachmentPublication.CommitAsync(connection, transaction, recoveryString,
                file, expected, CancellationToken.None, async token =>
                {
                    await transaction.CommitAsync(token);
                    throw original;
                }));
        Assert.Equal(fixture.Identity.Id, failure.AttachmentId);
        Assert.Equal(fixture.Identity.WorkspacePath, failure.WorkspacePath);
        Assert.Contains(original, Flatten(failure));
        file.Rollback(failure);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.Path));
        Assert.Equal(1L, await fixture.CountAsync());
    }

    [PostgreSqlFact]
    public async Task RecoveryWaitsForTheNaturalFenceRatherThanReadingThroughAnUnsettledPublisher()
    {
        await using var fixture = await Fixture.CreateAsync("upload");
        await using var connection = await fixture.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await fixture.LockFenceAsync(connection, transaction);
        using var file = await WorkspaceFileSystem.CreateNewFileAsync(
            fixture.Identity.WorkspacePath, fixture.Workspace, Fixture.Bytes, CancellationToken.None);
        await fixture.InsertAsync(connection, transaction);
        await using var holding = await fixture.OpenAsync();
        await using var holdingTransaction = await holding.BeginTransactionAsync();
        var fenceHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new IOException("Synthetic lost COMMIT acknowledgement");
        var publication = ManagedAttachmentPublication.CommitAsync(connection, transaction,
            fixture.ConnectionString, file, fixture.Identity, CancellationToken.None, async token =>
            {
                await transaction.CommitAsync(token);
                await fixture.LockFenceAsync(holding, holdingTransaction);
                fenceHeld.TrySetResult();
                throw original;
            });
        await fenceHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(publication.IsCompleted);
        Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(fixture.Path));
        await holdingTransaction.CommitAsync();
        await publication.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1L, await fixture.CountAsync());
    }

    [Fact]
    public async Task RollbackCleanupFailurePreservesThePrimaryAndItsOwnedArtifact()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-managed-cleanup-");
        const string relative = "inbox/00000000-0000-0000-0000-000000000001/fixture.txt";
        var path = System.IO.Path.Combine(workspace.FullName, relative);
        try
        {
            using var file = await WorkspaceFileSystem.CreateNewFileAsync(relative, workspace.FullName,
                Fixture.Bytes, CancellationToken.None);
            File.Delete(path);
            Directory.CreateDirectory(path);
            var original = new IOException("Original owned publication failure");
            var failure = Assert.Throws<IOException>(() => file.Rollback(original));
            Assert.Contains(original, Flatten(failure));
            Assert.True(Directory.Exists(path));
        }
        finally { workspace.Delete(recursive: true); }
    }

    private static IEnumerable<Exception> Flatten(Exception exception)
    {
        yield return exception;
        if (exception is AggregateException aggregate)
            foreach (var inner in aggregate.InnerExceptions)
                foreach (var item in Flatten(inner)) yield return item;
        else if (exception.InnerException is { } inner)
            foreach (var item in Flatten(inner)) yield return item;
    }

    private sealed class Fixture(string connectionString, Guid owner, Guid agent, Guid conversation,
        Guid run, Guid tool, Guid channelEvent, DirectoryInfo workspace,
        AttachmentPublicationIdentity identity) : IAsyncDisposable
    {
        internal static readonly byte[] Bytes = Encoding.UTF8.GetBytes("Managed publication fixture 🌄");
        internal string ConnectionString => connectionString;
        internal string Workspace => workspace.FullName;
        internal string Path => System.IO.Path.Combine(Workspace, Identity.WorkspacePath);
        internal AttachmentPublicationIdentity Identity => identity;

        internal static async Task<Fixture> CreateAsync(string source)
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var user = await DatabaseInitializer.InitializeAsync(PostgresTestSupport.Configuration(
                cs, $"managed-publication-{Guid.NewGuid():N}", "Managed publication fixture"));
            var root = Directory.CreateTempSubdirectory("harness-managed-publication-");
            var agent = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
            var tool = Guid.NewGuid(); var channelEvent = Guid.NewGuid(); var attachment = Guid.NewGuid();
            var relative = $"{(source == "tool" ? "outbox" : "inbox")}/{attachment:D}/fixture.txt";
            var identity = new AttachmentPublicationIdentity(attachment, user.Id, agent, conversation,
                "fixture.txt", "file", "text/plain", Bytes.LongLength, SHA256.HashData(Bytes), relative,
                source == "tool" ? tool : null, source == "tool" ? run : null,
                source == "tool" ? AttachFileTool.Name : null, source == "tool" ? "Canonical attached fixture result" : null,
                source == "channel" ? channelEvent : null, source == "channel" ? "fixture-native-attachment" : null);
            var fixture = new Fixture(cs, user.Id, agent, conversation, run, tool, channelEvent, root, identity);
            try
            {
                await using var connection = await fixture.OpenAsync();
                await using var command = fixture.Command("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Publication','Fixture policy');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Publication');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',now());
                    INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                        provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,
                        command,status,provider_result_content,exit_code,requested_at,started_at,completed_at)
                    VALUES(@tool,@owner,@agent,@conversation,@run,1,0,'fixture',@tool,'attach_file','{}',
                        'fixture','succeeded','Canonical attached fixture result',0,now(),now(),now());
                    INSERT INTO channel_accounts(id,owner_user_id,name,type,authentication_state)
                    VALUES(@tool,@owner,'Publication fixture','fixture','not_required');
                    INSERT INTO channel_inbound_events(id,owner_user_id,account_id,event_key,kind,conversation_kind,
                        native_conversation_id,native_user_id,native_message_id,content,status)
                    VALUES(@event,@owner,@tool,'fixture','message','group','fixture-room','fixture-user','fixture-native','Fixture source','ignored');
                    """, connection);
                await command.ExecuteNonQueryAsync();
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        internal async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(connectionString);
            try { await connection.OpenAsync(); return connection; }
            catch { await connection.DisposeAsync(); throw; }
        }

        internal async Task LockFenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            var sql = Identity.ToolExecutionId is not null ? "SELECT id FROM runs WHERE id=@run FOR UPDATE"
                : Identity.ChannelEventId is not null ? "SELECT id FROM channel_inbound_events WHERE id=@event FOR UPDATE"
                : "SELECT id FROM conversations WHERE id=@conversation FOR UPDATE";
            await using var command = Command(sql, connection, transaction);
            Assert.NotNull(await command.ExecuteScalarAsync());
        }

        internal async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
        {
            await using var command = Command("""
                INSERT INTO message_attachments(id,owner_user_id,agent_id,conversation_id,original_file_name,kind,
                    media_type,byte_length,sha256,content,workspace_relative_path,source_tool_execution_id,
                    source_channel_event_id,native_source_attachment_id)
                VALUES(@id,@owner,@agent,@conversation,'fixture.txt','file','text/plain',@length,@hash,@content,@path,@source_tool,@source_event,@native);
                """, connection, transaction);
            command.Parameters.AddWithValue("id", Identity.Id);
            command.Parameters.AddWithValue("length", Bytes.LongLength);
            command.Parameters.AddWithValue("hash", Identity.Sha256);
            command.Parameters.AddWithValue("content", Bytes);
            command.Parameters.AddWithValue("path", Identity.WorkspacePath);
            command.Parameters.Add("source_tool", NpgsqlDbType.Uuid).Value = (object?)Identity.ToolExecutionId ?? DBNull.Value;
            command.Parameters.Add("source_event", NpgsqlDbType.Uuid).Value = (object?)Identity.ChannelEventId ?? DBNull.Value;
            command.Parameters.Add("native", NpgsqlDbType.Text).Value = (object?)Identity.NativeAttachmentId ?? DBNull.Value;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        internal async Task<long> CountAsync()
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand("SELECT count(*) FROM message_attachments WHERE id=@id", connection);
            command.Parameters.AddWithValue("id", Identity.Id);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        internal async Task<long> ConversationAttachmentCountAsync()
        {
            await using var connection = await OpenAsync();
            await using var command = Command("SELECT count(*) FROM message_attachments WHERE conversation_id=@conversation", connection);
            return (long)(await command.ExecuteScalarAsync())!;
        }

        internal async Task<InsertRejection> RejectInsertAsync()
        {
            var name = "harness_publication_fixture_" + Guid.NewGuid().ToString("N");
            await using var connection = await OpenAsync();
            // Names and UUID are generated/owned fixture identities, never external SQL.
            await using var command = new NpgsqlCommand($"""
                CREATE FUNCTION {name}() RETURNS trigger LANGUAGE plpgsql AS $fixture$
                BEGIN
                    IF NEW.conversation_id='{conversation:D}'::uuid THEN
                        RAISE EXCEPTION 'Synthetic managed publication insert failure' USING ERRCODE='23514';
                    END IF;
                    RETURN NEW;
                END $fixture$;
                CREATE TRIGGER {name} BEFORE INSERT ON message_attachments
                    FOR EACH ROW EXECUTE FUNCTION {name}();
                """, connection);
            await command.ExecuteNonQueryAsync();
            return new(connectionString, name);
        }

        private NpgsqlCommand Command(string sql, NpgsqlConnection connection, NpgsqlTransaction? transaction = null)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (key, value) in new[] { ("owner", owner), ("agent", agent), ("conversation", conversation),
                ("run", run), ("tool", tool), ("event", channelEvent) }) command.Parameters.AddWithValue(key, value);
            return command;
        }

        public async ValueTask DisposeAsync()
        {
            try { await PostgresTestSupport.DeleteUsers(connectionString, owner); }
            finally { workspace.Delete(recursive: true); }
        }
    }

    private sealed class InsertRejection(string connectionString, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP TRIGGER {name} ON message_attachments; DROP FUNCTION {name}();", connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
