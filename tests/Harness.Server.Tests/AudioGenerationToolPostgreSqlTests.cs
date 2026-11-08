using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    [PostgreSqlFact]
    public Task AudioGenerationAttachesTheClipOnceAndOffersItToTheVoiceReply() => VerifyAudioGenerationAsync(true);

    [PostgreSqlFact]
    public Task AudioGenerationWithoutAnAudioDefaultIsNotOffered() => VerifyAudioGenerationAsync(false);

    // The instance defaults are shared by the schema's tests: the default is set for this run and removed after it.
    private static async Task VerifyAudioGenerationAsync(bool configured)
    {
        var fixture = await CreateFixture();
        var providerId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            var capability = new StableAudioProviderTests.RecordingAudioPlugin("test-audio-generation",
                ProviderCapabilities.MusicGeneration | ProviderCapabilities.SoundEffectGeneration);
            var provider = new ProviderConfig(providerId, null, "Audio", capability.Descriptor.Type,
                new Uri("http://audio.invalid/"), "stable-audio-3-medium", TimeSpan.FromSeconds(10), true, 0);
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO providers (id, owner_user_id, name, type, base_url, model, request_timeout_seconds, enabled, display_order)
                VALUES (@id, NULL, 'Audio test', 'test-audio-generation', 'http://audio.invalid/', 'stable-audio-3-medium', 10, TRUE, 900);
                """, connection))
            {
                insert.Parameters.AddWithValue("id", providerId);
                await insert.ExecuteNonQueryAsync();
            }
            if (configured)
                await using (var set = new NpgsqlCommand(
                    "UPDATE provider_defaults SET default_music_generation_provider_id=@id WHERE owner_user_id IS NULL", connection))
                {
                    set.Parameters.AddWithValue("id", providerId);
                    await set.ExecuteNonQueryAsync();
                }
            var registry = new StaticAudioRegistry(provider);
            var adapters = new ProviderAdapterCatalog([capability]);
            var service = new AssistantAttachmentService(
                PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"),
                new ProviderSpeechService(registry, adapters), audio: new ProviderAudioGenerationService(registry, adapters));
            var calls = new[]
            {
                new
                {
                    index = 0, id = "generate-audio", type = "function",
                    function = new
                    {
                        name = GenerateAudioTool.Name,
                        arguments = """{"prompt":"Short marimba jingle","kind":"sound_effect","duration_seconds":2.5,"seed":11}"""
                    }
                }
            };
            var requests = new List<JsonDocument>();
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(async request =>
            {
                requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                return ++providerCalls == 1 ? Sse(HttpStatusCode.OK, ToolCallsStream(calls))
                    : Sse(HttpStatusCode.OK, TextStream("Here is your jingle."));
            }));
            var workspace = Workspace(fixture);
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString,
                new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                workspace, client, claim, providerContextService: CreateProviderContextService(),
                assistantAttachments: service);

            // The tool is offered, last, exactly while an audio default is configured.
            var offered = requests[0].RootElement.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
            Assert.Equal(configured, offered.Contains(GenerateAudioTool.Name));
            if (configured) Assert.Equal(GenerateAudioTool.Name, offered[^1]);

            await using (var command = new NpgsqlCommand("""
                SELECT tool.status, tool.provider_result_content, attachment.original_file_name, attachment.kind,
                       attachment.media_type, attachment.content, message.content
                FROM tool_executions tool
                LEFT JOIN message_attachments attachment ON attachment.source_tool_execution_id=tool.id
                LEFT JOIN messages message ON message.id=attachment.message_id
                WHERE tool.run_id=@run AND tool.provider_tool_name='generate_audio';
                """, connection))
            {
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                if (configured)
                {
                    Assert.Equal("succeeded", reader.GetString(0));
                    using var result = JsonDocument.Parse(reader.GetString(1));
                    Assert.Equal("next_assistant_message", result.RootElement.GetProperty("delivery").GetString());
                    var generation = result.RootElement.GetProperty("generation");
                    Assert.Equal("sound_effect", generation.GetProperty("kind").GetString());
                    Assert.Equal(2.5, generation.GetProperty("duration_seconds").GetDouble());
                    Assert.Equal(7, generation.GetProperty("seed").GetInt64());
                    Assert.Equal("sound-effect.ogg", reader.GetString(2));
                    Assert.Equal("audio", reader.GetString(3));
                    Assert.Equal("audio/ogg", reader.GetString(4));
                    Assert.True(reader.GetFieldValue<byte[]>(5).AsSpan().StartsWith("OggS"u8));
                    Assert.Equal("Here is your jingle.", reader.GetString(6));
                    Assert.Equal(new ProviderAudioGenerationRequest("Short marimba jingle", AudioGenerationKind.SoundEffect, 2.5, 11),
                        Assert.Single(capability.Requests));
                }
                else
                {
                    // Not offered: the call is refused before any provider is asked.
                    Assert.NotEqual("succeeded", reader.GetString(0));
                    Assert.True(reader.IsDBNull(2));
                    Assert.Empty(capability.Requests);
                }
                Assert.False(await reader.ReadAsync());
            }

            // The voice reply of this run plays the published clip after its speech.
            var store = new ChannelVoiceOutboxStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"));
            var item = new ChannelVoiceOutboxItem(Guid.NewGuid(), fixture.UserId, Guid.NewGuid(), 1, new("scope", "room"),
                "Here is your jingle.", true, fixture.RunId);
            var clips = await store.ReadGeneratedClipsAsync(item, CancellationToken.None);
            Assert.Equal(configured ? 1 : 0, clips.Count);
            if (configured)
            {
                Assert.True((await store.ReadClipAsync(item, clips[0], CancellationToken.None))!.AsSpan().StartsWith("OggS"u8));
                Assert.Null(await store.ReadClipAsync(item with { OwnerUserId = Guid.NewGuid() }, clips[0], CancellationToken.None));
                Assert.Empty(await store.ReadGeneratedClipsAsync(item with { SourceRunId = null }, CancellationToken.None));

                await using var toolIdQuery = new NpgsqlCommand(
                    "SELECT id FROM tool_executions WHERE run_id=@run AND provider_tool_name='generate_audio'", connection);
                toolIdQuery.Parameters.AddWithValue("run", fixture.RunId);
                var toolId = (Guid)(await toolIdQuery.ExecuteScalarAsync())!;
                var previewConfig = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
                var preview = await AttachmentEndpoints.PreviewGeneratedAudioAsync(toolId, new Microsoft.AspNetCore.Http.DefaultHttpContext().Response,
                    previewConfig, new CurrentIdentity(new CurrentUser(fixture.UserId, "Owner")), new MediaMemoryGate(), CancellationToken.None);
                Assert.Equal("audio/ogg", Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult>(preview).ContentType);
                // The image route does not serve the clip, and another owner sees nothing.
                Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.NotFound>(await AttachmentEndpoints.PreviewGeneratedImageAsync(toolId,
                    new Microsoft.AspNetCore.Http.DefaultHttpContext().Response, previewConfig,
                    new CurrentIdentity(new CurrentUser(fixture.UserId, "Owner")), new MediaMemoryGate(), CancellationToken.None));
                Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.NotFound>(await AttachmentEndpoints.PreviewGeneratedAudioAsync(toolId,
                    new Microsoft.AspNetCore.Http.DefaultHttpContext().Response, previewConfig,
                    new CurrentIdentity(new CurrentUser(Guid.NewGuid(), "Other")), new MediaMemoryGate(), CancellationToken.None));
            }
        }
        finally
        {
            await using (var clear = new NpgsqlCommand("""
                UPDATE provider_defaults SET default_music_generation_provider_id=NULL
                WHERE owner_user_id IS NULL AND default_music_generation_provider_id=@id;
                """, connection))
            {
                clear.Parameters.AddWithValue("id", providerId);
                await clear.ExecuteNonQueryAsync();
            }
            await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            await using var delete = new NpgsqlCommand("DELETE FROM providers WHERE id=@id", connection);
            delete.Parameters.AddWithValue("id", providerId);
            await delete.ExecuteNonQueryAsync();
        }
    }

    private sealed class StaticAudioRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultMusicGenerationAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(provider);
    }
}
