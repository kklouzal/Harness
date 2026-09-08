using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task MediaPreviewsServeExactSnapshotsWithRangesOwnershipAndCascadeWithoutAttachments()
    {
        foreach (var format in new[] { "png", "mp4", "webm" })
        {
            var fixture = await CreateFixture();
            var workspace = Workspace(fixture);
            try
            {
                await ConfigureCodexProvider(fixture);
                var bytes = format == "png" ? GeneratedImageSanitizerTests.CreatePng(false, 512)
                    : MediaViewVideoTests.ClipBytes(format);
                var mediaType = format == "png" ? "image/png" : format == "mp4" ? "video/mp4" : "video/x-matroska";
                var source = Path.Combine(workspace.EnsureAgentWorkspace(fixture.AgentId), "viewed.bin");
                await File.WriteAllBytesAsync(source, bytes);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("view", MediaViewTool.Name,
                        "{\"path\":\"viewed.bin\"}"), []), token);
                    Assert.True(result.Success);
                    Assert.Null(result.MediaPreview); // UI bytes never cross the provider callback contract.
                    Assert.Equal($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}",
                        result.Image?.DataUrl ?? result.Video?.DataUrl);
                    await File.WriteAllBytesAsync(source, [9, 8, 7], token);
                    return new HarnessTurnResult("preview-thread", "preview-turn", "Observed.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                }, supportsImageToolResults: true, supportsVideoToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("SELECT id FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
                query.Parameters.AddWithValue("run", fixture.RunId);
                var toolId = (Guid)(await query.ExecuteScalarAsync())!;
                await using var factory = new DatabaseApplicationFactory(fixture.ConnectionString,
                    new CurrentUser(fixture.UserId, "Preview owner"), workspace.RootPath);
                using var client = factory.CreateClient();
                var endpoint = $"/api/tool-executions/{toolId}/media";
                using var metadata = await client.GetAsync(endpoint);
                Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
                var details = await metadata.Content.ReadFromJsonAsync<ToolMediaPreviewMetadata>();
                Assert.Equal(mediaType, details!.MediaType);
                Assert.Equal(bytes.Length, details.ByteLength);
                Assert.Equal(format == "png" ? "image" : "video", details.Kind);
                using var ranged = new HttpRequestMessage(HttpMethod.Get, endpoint + "/content");
                ranged.Headers.Range = new RangeHeaderValue(0, 3);
                using var preview = await client.SendAsync(ranged);
                Assert.Equal(HttpStatusCode.PartialContent, preview.StatusCode);
                Assert.Equal(bytes[..4], await preview.Content.ReadAsByteArrayAsync());
                Assert.Equal(mediaType, preview.Content.Headers.ContentType?.MediaType);
                Assert.True(preview.Headers.CacheControl?.Private);
                Assert.True(preview.Headers.CacheControl?.NoStore);
                Assert.Equal("nosniff", Assert.Single(preview.Headers.GetValues("X-Content-Type-Options")));
                Assert.Equal($"\"{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}\"", preview.Headers.ETag?.Tag);
                using var download = await client.GetAsync(endpoint + "/content?download=true");
                Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
                Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
                await using var hiddenFactory = new DatabaseApplicationFactory(fixture.ConnectionString,
                    new CurrentUser(Guid.NewGuid(), "Other owner"), workspace.RootPath);
                using var hiddenClient = hiddenFactory.CreateClient();
                using var hiddenMetadata = await hiddenClient.GetAsync(endpoint);
                using var hiddenContent = await hiddenClient.GetAsync(endpoint + "/content");
                Assert.Equal(HttpStatusCode.NotFound, hiddenMetadata.StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, hiddenContent.StatusCode);
                await using var attachments = new NpgsqlCommand("SELECT count(*) FROM message_attachments WHERE conversation_id=@conversation", connection);
                attachments.Parameters.AddWithValue("conversation", fixture.ConversationId);
                Assert.Equal(0L, await attachments.ExecuteScalarAsync());
                using var deleted = await client.DeleteAsync($"/api/conversations/{fixture.ConversationId}");
                Assert.True(deleted.IsSuccessStatusCode);
                await using var remaining = new NpgsqlCommand("SELECT count(*) FROM tool_media_previews WHERE tool_execution_id=@tool", connection);
                remaining.Parameters.AddWithValue("tool", toolId);
                Assert.Equal(0L, await remaining.ExecuteScalarAsync());
                using var missing = await client.GetAsync(endpoint);
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                Directory.Delete(workspace.RootPath, true);
            }
        }
    }

    [PostgreSqlFact]
    public async Task PreviewInsertFailureRollsBackCompletionAndOlderCallsHaveNoInventedPreview()
    {
        var fixture = await CreateFixture();
        try
        {
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var toolId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO tool_executions (id, owner_user_id, agent_id, conversation_id, run_id,
                    sequence, run_sequence, provider_call_id, provider_turn_id, provider_tool_name, provider_arguments_json, command, status, started_at)
                VALUES (@id, @owner, @agent, @conversation, @run, 1, 1, 'preview', @turn, 'media_view', '{}', 'media_view', 'running', clock_timestamp());
                """, connection))
            {
                insert.Parameters.AddWithValue("id", toolId);
                insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                insert.Parameters.AddWithValue("owner", fixture.UserId);
                insert.Parameters.AddWithValue("agent", fixture.AgentId);
                insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                insert.Parameters.AddWithValue("run", fixture.RunId);
                await insert.ExecuteNonQueryAsync();
            }
            var error = await Assert.ThrowsAsync<PostgresException>(() => RunWorker.PersistStructuredToolCompletedAsync(
                fixture.ConnectionString, claim, toolId, "receipt", "succeeded", null, CancellationToken.None,
                mediaPreview: new([1, 2, 3], "image/svg+xml", new byte[32])));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("tool_media_previews_media_type_check", error.ConstraintName);
            await using (var verify = new NpgsqlCommand("""
                SELECT status, provider_result_content, completed_at,
                  (SELECT count(*) FROM tool_media_previews WHERE tool_execution_id=@id)
                FROM tool_executions WHERE id=@id;
                """, connection))
            {
                verify.Parameters.AddWithValue("id", toolId);
                await using var reader = await verify.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("running", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                Assert.True(reader.IsDBNull(2));
                Assert.Equal(0L, reader.GetInt64(3));
            }
            // Historical success without a snapshot must not read today's workspace.
            await RunWorker.PersistStructuredToolCompletedAsync(fixture.ConnectionString, claim, toolId,
                "older receipt", "succeeded", null, CancellationToken.None);
            var config = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            var identity = new CurrentIdentity(new CurrentUser(fixture.UserId, "Owner"));
            Assert.IsType<NotFound>(await ToolMediaPreviews.MetadataAsync(toolId, new DefaultHttpContext().Response,
                config, identity, CancellationToken.None));
            Assert.IsType<NotFound>(await ToolMediaPreviews.ContentAsync(toolId, false, new DefaultHttpContext().Response,
                config, identity, CancellationToken.None));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }
}
