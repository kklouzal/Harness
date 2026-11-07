using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
            .EnsureAgentWorkspace(fixture.Identity.OwnerUserId, fixture.Identity.AgentId);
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
    public async Task FullSizeMultipartUploadSurvivesFreshOrKnownLegacyBoundAndRestart(bool legacyBound)
    {
        var administrativeConnectionString = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_attachment_limit_{Guid.NewGuid():N}";
        await using var administrative = new NpgsqlConnection(administrativeConnectionString);
        await administrative.OpenAsync(TestContext.Current.CancellationToken);
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", administrative))
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(administrativeConnectionString)
            { SearchPath = $"{schema},public", Pooling = false }.ConnectionString;
            var identityKey = $"attachment-limit-{Guid.NewGuid():N}";
            await using var fixture = await Fixture.CreateAsync("upload", connectionString, identityKey);
            if (legacyBound)
            {
                await using var legacy = await fixture.OpenAsync();
                await using var oldBound = new NpgsqlCommand("""
                    ALTER TABLE message_attachments ADD CONSTRAINT message_attachments_byte_length_check
                        CHECK (byte_length BETWEEN 0 AND 10485760);
                    """, legacy);
                await oldBound.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var configuration = PostgresTestSupport.Configuration(connectionString, identityKey, "Attachment limit fixture");
            await TestDatabase.InitializeAsync(configuration, TestContext.Current.CancellationToken);
            await TestDatabase.InitializeAsync(configuration, TestContext.Current.CancellationToken);
            await using var factory = new DatabaseApplicationFactory(connectionString,
                new(fixture.Identity.OwnerUserId, "Attachment limit fixture"), fixture.Workspace);
            using var client = factory.CreateClient();
            var payload = new byte[checked((int)AttachmentLimits.MaxFileBytes)];
            Array.Fill(payload, (byte)0x5a);
            payload[0] = 0;
            payload[^1] = 0xff;
            var expectedHash = SHA256.HashData(payload);
            using var body = new MultipartFormDataContent();
            using var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new("application/octet-stream");
            body.Add(content, "file", "full-size.bin");
            using var response = await client.PostAsync(
                $"/api/conversations/{fixture.Identity.ConversationId}/attachments", body,
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var receipt = (await response.Content.ReadFromJsonAsync<AttachmentResponse>(
                TestContext.Current.CancellationToken))!;
            Assert.Equal(AttachmentLimits.MaxFileBytes, receipt.ByteLength);
            Assert.Equal(Convert.ToHexString(expectedHash).ToLowerInvariant(), receipt.Sha256);
            Assert.Equal($"/api/conversations/{fixture.Identity.ConversationId}/attachments/{receipt.Id}",
                response.Headers.Location?.OriginalString);
            var workspace = factory.Services.GetRequiredService<WorkspaceSettings>()
                .EnsureAgentWorkspace(fixture.Identity.OwnerUserId, fixture.Identity.AgentId);
            await using (var saved = File.OpenRead(System.IO.Path.Combine(workspace, receipt.WorkspacePath)))
            {
                Assert.Equal(AttachmentLimits.MaxFileBytes, saved.Length);
                Assert.Equal(expectedHash, await SHA256.HashDataAsync(saved, TestContext.Current.CancellationToken));
            }
            await using var verify = await fixture.OpenAsync();
            // The bound follows the deployment ceiling, from a fresh schema or a known older bound, and it is not a size
            // CHECK: a release predating the ceiling refuses to start on one it does not recognize.
            await using (var bound = new NpgsqlCommand("""
                SELECT count(*) FROM pg_constraint
                WHERE conrelid='message_attachments'::regclass AND contype='c'
                    AND conkey && (SELECT array_agg(attnum) FROM pg_attribute
                        WHERE attrelid='message_attachments'::regclass AND attname='byte_length')
                    AND pg_get_expr(conbin,conrelid) NOT LIKE '%octet_length(content)%';
                """, verify))
                Assert.Equal(0L, Assert.IsType<long>(await bound.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
            await using (var trigger = new NpgsqlCommand("""
                SELECT tgfoid::regproc::text, pg_get_functiondef(tgfoid) FROM pg_trigger
                WHERE tgrelid='message_attachments'::regclass AND tgname='message_attachments_within_ceiling' AND tgenabled='O';
                """, verify))
            await using (var definition = await trigger.ExecuteReaderAsync(TestContext.Current.CancellationToken))
            {
                Assert.True(await definition.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Contains(AttachmentLimits.MediaCeilingBytes.ToString(CultureInfo.InvariantCulture), definition.GetString(1));
            }
            await using (var over = new NpgsqlCommand($"""
                UPDATE message_attachments SET byte_length = {AttachmentLimits.MediaCeilingBytes + 1}
                WHERE id = (SELECT id FROM message_attachments LIMIT 1);
                """, verify))
            {
                var refusal = await Assert.ThrowsAsync<PostgresException>(() => over.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                Assert.Equal(PostgresErrorCodes.CheckViolation, refusal.SqlState);
                Assert.Contains("file bound", refusal.MessageText, StringComparison.Ordinal);
            }
            // A file that can never be a model's media keeps the old 25 MiB limit, decided by its content.
            var overFile = new byte[checked((int)AttachmentLimits.MaxFileBytes) + 1];
            using (var overBody = new MultipartFormDataContent())
            using (var overContent = new ByteArrayContent(overFile))
            {
                overContent.Headers.ContentType = new("application/octet-stream");
                overBody.Add(overContent, "file", "over.bin");
                using var refused = await client.PostAsync(
                    $"/api/conversations/{fixture.Identity.ConversationId}/attachments", overBody,
                    TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
                using var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
                Assert.Equal("file_too_large", error.RootElement.GetProperty("code").GetString());
            }
            // The same size of a recognized media file is admitted: compression or refusal comes at model admission.
            ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
            pngSignature.CopyTo(overFile);
            using (var mediaBody = new MultipartFormDataContent())
            using (var mediaContent = new ByteArrayContent(overFile))
            {
                mediaContent.Headers.ContentType = new("image/png");
                mediaBody.Add(mediaContent, "file", "large.png");
                using var admitted = await client.PostAsync(
                    $"/api/conversations/{fixture.Identity.ConversationId}/attachments", mediaBody,
                    TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.Created, admitted.StatusCode);
                var large = (await admitted.Content.ReadFromJsonAsync<AttachmentResponse>(TestContext.Current.CancellationToken))!;
                Assert.Equal(overFile.LongLength, large.ByteLength);
            }
            // Above the ceiling the declared length is enough: nothing is read.
            using (var overCeiling = new HttpRequestMessage(HttpMethod.Post, $"/api/conversations/{fixture.Identity.ConversationId}/attachments"))
            {
                overCeiling.Content = new ByteArrayContent([]);
                overCeiling.Content.Headers.ContentType = new("multipart/form-data") { Parameters = { new("boundary", "x") } };
                overCeiling.Content.Headers.ContentLength = AttachmentLimits.MaxMultipartBytes + 1;
                using var refused = await client.SendAsync(overCeiling, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
                using var error = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
                Assert.Equal("media_over_ceiling", error.RootElement.GetProperty("code").GetString());
            }
            await using var persisted = new NpgsqlCommand("""
                SELECT byte_length,octet_length(content),sha256,sha256(content)
                FROM message_attachments WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation;
                """, verify);
            persisted.Parameters.AddWithValue("id", receipt.Id);
            persisted.Parameters.AddWithValue("owner", fixture.Identity.OwnerUserId);
            persisted.Parameters.AddWithValue("conversation", fixture.Identity.ConversationId);
            await using var reader = await persisted.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(AttachmentLimits.MaxFileBytes, reader.GetInt64(0));
            Assert.Equal(payload.Length, reader.GetInt32(1));
            Assert.Equal(expectedHash, reader.GetFieldValue<byte[]>(2));
            Assert.Equal(expectedHash, reader.GetFieldValue<byte[]>(3));
            Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", administrative);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MultipartUploadAndAgentDeletionSerializeWithoutReversingParentLocks(
        bool deleteFirst, bool abortUpload)
    {
        await using var fixture = await Fixture.CreateAsync("upload");
        await using (var setup = await fixture.OpenAsync())
        await using (var idle = new NpgsqlCommand("""
            UPDATE runs SET status='succeeded',completed_at=clock_timestamp()
            WHERE conversation_id=@conversation;
            """, setup))
        {
            idle.Parameters.AddWithValue("conversation", fixture.Identity.ConversationId);
            Assert.Equal(1, await idle.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }
        var application = $"upload-delete-order-{Guid.NewGuid():N}";
        // Keep the fixture's two named HTTP sessions bounded to this test.
        var requestConnection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        { ApplicationName = application, Pooling = false }.ConnectionString;
        var nativeBoundary = new PublicationOrderRuntime(deleteFirst);
        await using var factory = new DatabaseApplicationFactory(requestConnection,
            new(fixture.Identity.OwnerUserId, "Upload deletion fixture"), fixture.Workspace, services =>
            {
                services.RemoveAll<IOwnerRuntimes>();
                services.AddSingleton<IOwnerRuntimes>(new TestOwnerRuntimes(nativeBoundary));
            });
        using var client = factory.CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var uploadCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var holding = await fixture.OpenAsync();
        await using var gate = await holding.BeginTransactionAsync(deadline.Token);
        if (!deleteFirst)
        {
            await using var block = new NpgsqlCommand("SELECT id FROM conversations WHERE id=@id FOR UPDATE", holding, gate);
            block.Parameters.AddWithValue("id", fixture.Identity.ConversationId);
            Assert.IsType<Guid>(await block.ExecuteScalarAsync(deadline.Token));
        }
        using var body = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(Fixture.Bytes);
        bytes.Headers.ContentType = new("text/plain");
        body.Add(bytes, "file", "ordered-upload.txt");
        Task<HttpResponseMessage>? upload = null;
        Task<HttpResponseMessage>? deletion = null;
        var released = false;
        Exception? primary = null;
        try
        {
            int uploadPid;
            if (deleteFirst)
            {
                deletion = client.DeleteAsync($"/api/agents/{fixture.Identity.AgentId}", deadline.Token);
                // The native handoff follows phase one's committed/disposed
                // transaction. Block phase TWO's agent admission before the
                // upload queues behind it; a phase-one lock does not order the
                // eventual DELETE after the intentional unlocked native gap.
                await nativeBoundary.Entered.Task.WaitAsync(deadline.Token);
                await using (var block = new NpgsqlCommand("SELECT id FROM agents WHERE id=@id FOR UPDATE", holding, gate))
                {
                    block.Parameters.AddWithValue("id", fixture.Identity.AgentId);
                    Assert.IsType<Guid>(await block.ExecuteScalarAsync(deadline.Token));
                }
                nativeBoundary.Release.TrySetResult();
                var deletingPid = await WaitForPublicationLockAsync(fixture.ConnectionString, application, 0, deadline.Token);
                upload = client.PostAsync($"/api/conversations/{fixture.Identity.ConversationId}/attachments", body, uploadCancellation.Token);
                uploadPid = await WaitForPublicationLockAsync(fixture.ConnectionString, application, deletingPid, deadline.Token);
            }
            else
            {
                upload = client.PostAsync($"/api/conversations/{fixture.Identity.ConversationId}/attachments", body, uploadCancellation.Token);
                uploadPid = await WaitForPublicationLockAsync(fixture.ConnectionString, application, 0, deadline.Token);
                deletion = client.DeleteAsync($"/api/agents/{fixture.Identity.AgentId}", deadline.Token);
                _ = await WaitForPublicationLockAsync(fixture.ConnectionString, application, uploadPid, deadline.Token);
            }
            if (abortUpload)
            {
                uploadCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload.WaitAsync(deadline.Token));
                // A cancelled client receipt is insufficient: wait until the
                // server's transaction has actually released its row locks.
                await WaitForPublicationTransactionsEndAsync(fixture.ConnectionString, application, deadline.Token, uploadPid);
            }
            await gate.RollbackAsync(deadline.Token);
            released = true;
            using var deleted = await deletion.WaitAsync(deadline.Token);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            if (!abortUpload)
            {
                using var uploaded = await upload.WaitAsync(deadline.Token);
                Assert.Equal(deleteFirst ? HttpStatusCode.NotFound : HttpStatusCode.Created, uploaded.StatusCode);
                if (deleteFirst) Assert.Null(uploaded.Headers.Location);
                else
                {
                    var receipt = (await uploaded.Content.ReadFromJsonAsync<AttachmentResponse>(deadline.Token))!;
                    Assert.Equal($"/api/conversations/{fixture.Identity.ConversationId}/attachments/{receipt.Id}",
                        uploaded.Headers.Location?.OriginalString);
                    Assert.Equal(Fixture.Bytes.LongLength, receipt.ByteLength);
                    Assert.Equal(Convert.ToHexString(SHA256.HashData(Fixture.Bytes)).ToLowerInvariant(), receipt.Sha256);
                    Assert.Equal(Fixture.Bytes, await File.ReadAllBytesAsync(System.IO.Path.Combine(
                        fixture.Workspace, WorkspaceSettings.UsersDirectory, fixture.Identity.OwnerUserId.ToString("D"), fixture.Identity.AgentId.ToString("D"), receipt.WorkspacePath), deadline.Token));
                }
            }
            Assert.Equal(0L, await fixture.ConversationAttachmentCountAsync());
            if (abortUpload || deleteFirst)
                Assert.DoesNotContain(Directory.EnumerateFiles(fixture.Workspace, "*", SearchOption.AllDirectories),
                    path => path.Contains(System.IO.Path.DirectorySeparatorChar + "inbox" + System.IO.Path.DirectorySeparatorChar,
                        StringComparison.Ordinal));
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            nativeBoundary.Release.TrySetResult();
            var failures = new List<Exception>();
            if (!released)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await gate.RollbackAsync(cleanup.Token);
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            try { uploadCancellation.Cancel(); }
            catch (Exception failure) { failures.Add(failure); }
            foreach (var request in new[] { upload, deletion }.OfType<Task<HttpResponseMessage>>())
            {
                try { using var response = await request.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (OperationCanceledException) when (ReferenceEquals(request, upload) && uploadCancellation.IsCancellationRequested) { }
                catch (Exception failure) { failures.Add(failure); }
            }
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await WaitForPublicationTransactionsEndAsync(fixture.ConnectionString, application, cleanup.Token);
            }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count > 0)
            {
                if (primary is not null) failures.Insert(0, primary);
                throw new AggregateException("Upload/deletion fixture and owned request cleanup failed.",
                    failures);
            }
        }
    }

    private sealed class PublicationOrderRuntime(bool holdCatalogue) : IExecRuntime
    {
        private readonly IExecRuntime noAdmission = new NoopExecRuntime();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExecFileFence? FileExecutionFence => noAdmission.FileExecutionFence;
        public async Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            if (holdCatalogue) await Release.Task.WaitAsync(token);
            return await noAdmission.GetPlaywrightOwnershipAsync(token);
        }
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid run, string command, TimeSpan timeout,
            Guid execution, CancellationToken token) => noAdmission.ExecuteAsync(root, run, command, timeout, execution, token);
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid run, ExecInteractiveTool.Arguments args,
            int? limit, CancellationToken token) => noAdmission.ExecuteInteractiveAsync(root, run, args, limit, token);
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agent, Guid run, Guid conversation,
            PlaywrightPageTool.Arguments args, CancellationToken token) => noAdmission.ExecutePlaywrightAsync(agent, run, conversation, args, token);
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agent, Guid run, Guid session, long offset,
            int seconds, CancellationToken token) => noAdmission.ReadInteractiveAsync(agent, run, session, offset, seconds, token);
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agent, Guid run,
            CancellationToken token) => noAdmission.ListInteractiveSessionsAsync(agent, run, token);
        public Task CloseInteractiveSessionsAsync(Guid agent, Guid run, CancellationToken token) => noAdmission.CloseInteractiveSessionsAsync(agent, run, token);
        public Task CloseAllInteractiveSessionsAsync(CancellationToken token) => noAdmission.CloseAllInteractiveSessionsAsync(token);
    }

    private static async Task<int> WaitForPublicationLockAsync(string connectionString,
        string application, int excludedPid, CancellationToken token)
    {
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT pid FROM pg_stat_activity WHERE datname=current_database()
              AND application_name=@application AND pid<>@excluded AND wait_event_type='Lock'
              AND (query LIKE '%FROM agents%' OR query LIKE '%FROM conversations%'
                   OR query LIKE '%INSERT INTO message_attachments%')
            ORDER BY pid LIMIT 1;
            """, observer);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.AddWithValue("excluded", excludedPid);
        while (true)
        {
            if (await command.ExecuteScalarAsync(token) is int pid) return pid;
            await Task.Delay(10, token);
        }
    }

    private static async Task WaitForPublicationTransactionsEndAsync(string connectionString,
        string application, CancellationToken token, int? pid = null)
    {
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT 1 FROM pg_stat_activity
              WHERE application_name=@application AND (@pid IS NULL OR pid=@pid)
              AND (state='active' OR state LIKE 'idle in transaction%'));
            """, observer);
        command.Parameters.AddWithValue("application", application);
        command.Parameters.Add(new NpgsqlParameter("pid", NpgsqlDbType.Integer)
        { Value = pid.HasValue ? pid.Value : DBNull.Value });
        while (await command.ExecuteScalarAsync(token) is not true) await Task.Delay(10, token);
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
            .EnsureAgentWorkspace(fixture.Identity.OwnerUserId, fixture.Identity.AgentId);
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

    private static async Task<(DatabaseApplicationFactory Factory, Func<string, Task<string>> Attach, string Workspace)> AttachRigAsync(
        Fixture fixture, MediaMemoryGate gate)
    {
        var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
            new(fixture.Identity.OwnerUserId, "Managed assistant fixture"), fixture.Workspace, services =>
            {
                services.RemoveAll<MediaMemoryGate>();
                services.AddSingleton(gate);
            });
        factory.CreateClient().Dispose(); // Initialize actual dependency registration, no hosted workers.
        var workspace = factory.Services.GetRequiredService<WorkspaceSettings>()
            .EnsureAgentWorkspace(fixture.Identity.OwnerUserId, fixture.Identity.AgentId);
        await using (var connection = await fixture.OpenAsync())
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
        return (factory, path => factory.Services.GetRequiredService<AssistantAttachmentService>().AttachFileAsync(
            claim, fixture.Identity.AgentId, fixture.Identity.ToolExecutionId!.Value, workspace,
            new(path, null), CancellationToken.None), workspace);
    }

    [PostgreSqlFact]
    public async Task AttachFileHoldsTheFileUnderTheMediaMemoryBudget()
    {
        // review/whole-audit-20261106 C-AT-2: attach_file held files of up to 256 MiB in memory outside the budget
        // that bounds uploads and views together.
        await using var fixture = await Fixture.CreateAsync("tool");
        var gate = new MediaMemoryGate(budgetBytes: 1024 * 1024, maximumWaiters: 0);
        var (factory, attach, workspace) = await AttachRigAsync(fixture, gate);
        await using var disposeFactory = factory;
        await File.WriteAllBytesAsync(System.IO.Path.Combine(workspace, "held.txt"), Fixture.Bytes);
        using (var held = await gate.AcquireAsync(1024 * 1024, TimeSpan.Zero, CancellationToken.None))
        {
            Assert.NotNull(held);
            var refusal = await Assert.ThrowsAsync<MediaRefusalException>(() => attach("held.txt"));
            Assert.Equal(NodeErrors.MediaBusy, refusal.Code);
            Assert.Contains("\"retryable\":true", refusal.ToolResult(), StringComparison.Ordinal);
            Assert.Equal(0L, await fixture.ConversationAttachmentCountAsync());
        }
        Assert.Equal(0L, gate.HeldBytes);
        using var receipt = JsonDocument.Parse(await attach("held.txt"));
        Assert.Equal("attached", receipt.RootElement.GetProperty("status").GetString());
        Assert.Equal(1L, await fixture.ConversationAttachmentCountAsync());
        Assert.Equal(0L, gate.HeldBytes);
    }

    [PostgreSqlFact]
    public async Task AttachFileRefusesALargeNonMediaFileBeforeReadingIt()
    {
        // review/whole-audit-20261106 C-AT-2: a file over 25 MiB whose head is not media was read whole (up to
        // 256 MiB) before the content-decided limit refused it; the upload endpoint checks the head first.
        await using var fixture = await Fixture.CreateAsync("tool");
        var gate = new MediaMemoryGate();
        var (factory, attach, workspace) = await AttachRigAsync(fixture, gate);
        await using var disposeFactory = factory;
        const long size = 40L * 1024 * 1024;
        await using (var file = File.Create(System.IO.Path.Combine(workspace, "large.bin"))) file.SetLength(size);
        // Everything up to the first incomplete wait runs on this thread; the old path sized its buffer there.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var attempt = attach("large.bin");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var refusal = await Assert.ThrowsAsync<IOException>(() => attempt);
        Assert.Contains("25 MiB for any other file", refusal.Message, StringComparison.Ordinal);
        Assert.True(allocated < 1024 * 1024, $"Refusing the file allocated {allocated} bytes.");
        Assert.Equal(0L, gate.HeldBytes);
        Assert.Equal(0L, await fixture.ConversationAttachmentCountAsync());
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

        internal static async Task<Fixture> CreateAsync(string source,
            string? isolatedConnectionString = null, string? identityKey = null)
        {
            var cs = isolatedConnectionString ?? PostgreSqlFactAttribute.ConnectionString!;
            var user = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                cs, identityKey ?? $"managed-publication-{Guid.NewGuid():N}", "Managed publication fixture"));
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
                    INSERT INTO channel_accounts(id,state_namespace,name,type,authentication_state)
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
