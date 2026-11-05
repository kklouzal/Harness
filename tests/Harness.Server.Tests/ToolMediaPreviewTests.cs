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
    public async Task CloakPreviewStorageAccepts25MiBAndRejectsOversizeWithoutCompletingTheTool()
    {
        var fixture = await CreateFixture();
        try
        {
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var tool = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO tool_executions (id,owner_user_id,agent_id,conversation_id,run_id,
                    sequence,run_sequence,provider_call_id,provider_turn_id,provider_tool_name,
                    provider_arguments_json,command,status,started_at)
                VALUES (@tool,@owner,@agent,@conversation,@run,1,1,'capture-preview',@turn,
                    'cloak_capture','{}','cloak_capture','running',clock_timestamp());
                """, connection))
            {
                insert.Parameters.AddWithValue("tool", tool);
                insert.Parameters.AddWithValue("owner", fixture.UserId);
                insert.Parameters.AddWithValue("agent", fixture.AgentId);
                insert.Parameters.AddWithValue("conversation", fixture.ConversationId);
                insert.Parameters.AddWithValue("run", fixture.RunId);
                insert.Parameters.AddWithValue("turn", Guid.NewGuid());
                await insert.ExecuteNonQueryAsync();
            }
            // This is the storage-size boundary; media decoding and provenance
            // admission are exercised by the capture and media input fixtures.
            var oversized = new byte[25 * 1024 * 1024 + 1];
            var failure = await Assert.ThrowsAsync<PostgresException>(() => RunWorker.PersistStructuredToolCompletedAsync(
                fixture.ConnectionString, claim, tool, "capture receipt", "succeeded", null, CancellationToken.None,
                mediaPreview: new(oversized, "image/png", SHA256.HashData(oversized))));
            Assert.Equal("tool_media_previews_content_check", failure.ConstraintName);
            await using (var status = new NpgsqlCommand("SELECT status FROM tool_executions WHERE id=@tool", connection))
            {
                status.Parameters.AddWithValue("tool", tool);
                Assert.Equal("running", await status.ExecuteScalarAsync());
            }
            var exact = oversized[..^1];
            await RunWorker.PersistStructuredToolCompletedAsync(fixture.ConnectionString, claim, tool,
                "capture receipt", "succeeded", null, CancellationToken.None,
                mediaPreview: new(exact, "image/png", SHA256.HashData(exact)));
            var result = await ToolMediaPreviews.MetadataAsync(tool, new DefaultHttpContext().Response,
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                new CurrentIdentity(new CurrentUser(fixture.UserId, "Owner")), CancellationToken.None);
            Assert.Equal(exact.Length, Assert.IsType<Ok<ToolMediaPreviewMetadata>>(result).Value!.ByteLength);
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    [PostgreSqlFact]
    public async Task MediaPreviewsServeExactSnapshotsWithRangesOwnershipAndCascadeWithoutAttachments()
    {
        foreach (var format in new[] { "png", "mp4", "webm", "wav" })
        {
            var fixture = await CreateFixture();
            var workspace = Workspace(fixture);
            try
            {
                await ConfigureCodexProvider(fixture);
                var bytes = format == "png" ? GeneratedImageSanitizerTests.CreatePng(false, 512)
                    : format == "wav" ? WaveAudioValidationTests.Wave(channels: 2)
                    : MediaViewVideoTests.ClipBytes(format);
                var mediaType = format switch
                {
                    "png" => "image/png",
                    "mp4" => "video/mp4",
                    "wav" => "audio/wav",
                    _ => "video/x-matroska"
                };
                var source = Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "viewed.bin");
                await File.WriteAllBytesAsync(source, bytes);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("view", MediaViewTool.Name,
                        "{\"path\":\"viewed.bin\"}"), []), token);
                    Assert.True(result.Success);
                    Assert.Null(result.MediaPreview); // UI bytes never cross the provider callback contract.
                    Assert.Equal($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}",
                        result.Image?.DataUrl ?? result.Video?.DataUrl
                            ?? (result.Audio is null ? null : $"data:audio/{result.Audio.Format};base64,{result.Audio.Data}"));
                    await File.WriteAllBytesAsync(source, [9, 8, 7], token);
                    return new HarnessTurnResult("preview-thread", "preview-turn", "Observed.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                }, supportsImageToolResults: true, supportsVideoToolResults: true, supportsAudioToolResults: true);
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
                    new CurrentUser(fixture.UserId, "Preview owner"), workspace.ManagedRootPath);
                using var client = factory.CreateClient();
                var endpoint = $"/api/tool-executions/{toolId}/media";
                using var metadata = await client.GetAsync(endpoint);
                Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
                var details = await metadata.Content.ReadFromJsonAsync<ToolMediaPreviewMetadata>();
                Assert.Equal(mediaType, details!.MediaType);
                Assert.Equal(bytes.Length, details.ByteLength);
                Assert.Equal(format == "png" ? "image" : format == "wav" ? "audio" : "video", details.Kind);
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
                    new CurrentUser(Guid.NewGuid(), "Other owner"), workspace.ManagedRootPath);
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
                Directory.Delete(workspace.ManagedRootPath, true);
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

public sealed class ToolMediaPreviewMigrationTests
{
    [PostgreSqlFact]
    public async Task KnownLegacyPreviewLimitUpgradesIdempotentlyInAnIsolatedSchema()
    {
        var source = PostgreSqlFactAttribute.ConnectionString!;
        var schema = $"harness_cloak_preview_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(source);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin))
            await create.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(source) { SearchPath = $"{schema},public" }.ConnectionString;
        try
        {
            var configuration = PostgresTestSupport.Configuration(connectionString, $"preview-{Guid.NewGuid():N}", "Preview Migration");
            await TestDatabase.InitializeAsync(configuration);
            await using var isolated = new NpgsqlConnection(connectionString);
            await isolated.OpenAsync();
            await using (var owner = new NpgsqlCommand("SELECT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE c.oid='tool_media_previews'::regclass", isolated))
                Assert.Equal(schema, await owner.ExecuteScalarAsync());
            await using (var legacy = new NpgsqlCommand("""
                ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_content_check;
                ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_content_check
                    CHECK(octet_length(content) BETWEEN 1 AND 10485760);
                ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_media_type_check;
                ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_media_type_check
                    CHECK(media_type IN ('image/png','image/jpeg','image/webp','video/mp4','video/x-matroska'));
                """, isolated)) await legacy.ExecuteNonQueryAsync();
            for (var pass = 0; pass < 2; pass++)
            {
                await TestDatabase.InitializeAsync(configuration);
                await using var definition = new NpgsqlCommand("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='tool_media_previews'::regclass AND conname='tool_media_previews_content_check'", isolated);
                var sql = Assert.IsType<string>(await definition.ExecuteScalarAsync());
                Assert.Contains("26214400", sql);
                Assert.DoesNotContain("10485760", sql);
                await using var types = new NpgsqlCommand("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='tool_media_previews'::regclass AND conname='tool_media_previews_media_type_check'", isolated);
                Assert.Contains("audio/wav", Assert.IsType<string>(await types.ExecuteScalarAsync()));
            }
            // An independent bound or extra predicate containing the same
            // decimal digits must never be mistaken for our legacy definition.
            foreach (var custom in new[]
            {
                "octet_length(content) BETWEEN 1 AND 104857600",
                "octet_length(content) BETWEEN 1 AND 10485760 AND octet_length(sha256)=32"
            })
            {
                await using (var replace = new NpgsqlCommand($"ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_content_check; ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_content_check CHECK ({custom})", isolated))
                    await replace.ExecuteNonQueryAsync();
                await using var definition = new NpgsqlCommand("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='tool_media_previews'::regclass AND conname='tool_media_previews_content_check'", isolated);
                var before = Assert.IsType<string>(await definition.ExecuteScalarAsync());
                await TestDatabase.InitializeAsync(configuration);
                Assert.Equal(before, await definition.ExecuteScalarAsync());
            }
            await using (var customTypes = new NpgsqlCommand("ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_media_type_check; ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_media_type_check CHECK (media_type IN ('image/png','image/webp'))", isolated))
                await customTypes.ExecuteNonQueryAsync();
            await using var typeDefinition = new NpgsqlCommand("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='tool_media_previews'::regclass AND conname='tool_media_previews_media_type_check'", isolated);
            var customTypeDefinition = Assert.IsType<string>(await typeDefinition.ExecuteScalarAsync());
            await TestDatabase.InitializeAsync(configuration);
            Assert.Equal(customTypeDefinition, await typeDefinition.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
