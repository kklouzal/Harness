using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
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
            var requests = new List<JsonDocument>();
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(async request =>
            {
                requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()));
                // The lead-in and the call in one turn, then the text after the clip.
                return ++providerCalls == 1 ? Sse(HttpStatusCode.OK, ToolStream("generate-audio", GenerateAudioTool.Name,
                        """{"prompt":"Short marimba jingle","kind":"sound_effect","duration_seconds":2.5,"seed":11}""",
                        assistantContent: "The bard lifts her marimba."))
                    : Sse(HttpStatusCode.OK, TextStream("The tavern cheers."));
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
                    // The model is told the clip plays at its call, so it carries on without announcing it.
                    Assert.Equal("here", result.RootElement.GetProperty("delivery").GetString());
                    Assert.Equal("It has just played for the listener, right after what you wrote before this call (you have not "
                        + "heard it). They already have that text: write only what comes next, as if the sound just happened; "
                        + "never refer to, announce or describe it.",
                        result.RootElement.GetProperty("playback").GetString());
                    var generation = result.RootElement.GetProperty("generation");
                    Assert.Equal("sound_effect", generation.GetProperty("kind").GetString());
                    Assert.Equal(2.5, generation.GetProperty("duration_seconds").GetDouble());
                    Assert.Equal(7, generation.GetProperty("seed").GetInt64());
                    Assert.Equal("sound-effect.ogg", reader.GetString(2));
                    Assert.Equal("audio", reader.GetString(3));
                    Assert.Equal("audio/ogg", reader.GetString(4));
                    Assert.True(reader.GetFieldValue<byte[]>(5).AsSpan().StartsWith("OggS"u8));
                    Assert.Equal("The tavern cheers.", reader.GetString(6));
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

            // The voice reply of this run: the lead-in, the clip at its call, then the text after it.
            var store = new ChannelVoiceOutboxStore(PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused"));
            var item = new ChannelVoiceOutboxItem(Guid.NewGuid(), fixture.UserId, Guid.NewGuid(), 1, new("scope", "room"),
                "The tavern cheers.", true, fixture.RunId);
            var playback = await store.ReadPlaybackAsync(item, CancellationToken.None);
            if (!configured) Assert.Equal([new ChannelVoiceSegment("The tavern cheers.", null)], playback);
            else
            {
                Assert.Equal(3, playback.Count);
                Assert.Equal(new ChannelVoiceSegment("The bard lifts her marimba.", null), playback[0]);
                var clip = Assert.NotNull(playback[1].Clip);
                Assert.Null(playback[1].Text);
                Assert.Equal(new ChannelVoiceSegment("The tavern cheers.", null), playback[2]);
                Assert.True((await store.ReadClipAsync(item, clip, CancellationToken.None))!.AsSpan().StartsWith("OggS"u8));
                Assert.Null(await store.ReadClipAsync(item with { OwnerUserId = Guid.NewGuid() }, clip, CancellationToken.None));
                Assert.Equal([new ChannelVoiceSegment("The tavern cheers.", null)],
                    await store.ReadPlaybackAsync(item with { SourceRunId = null }, CancellationToken.None));
                Assert.Equal([new ChannelVoiceSegment("The tavern cheers.", null)],
                    await store.ReadPlaybackAsync(item with { OwnerUserId = Guid.NewGuid() }, CancellationToken.None));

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

    // A call with a workspace clip as its source: the source is decoded for the provider, the receipt names it (never its
    // audio), and the temporary WAV is gone afterwards. A source that cannot be read asks the provider nothing.
    private static async Task VerifyAudioSourceAsync()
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
                UPDATE provider_defaults SET default_music_generation_provider_id=@id WHERE owner_user_id IS NULL;
                """, connection))
            {
                insert.Parameters.AddWithValue("id", providerId);
                await insert.ExecuteNonQueryAsync();
            }
            var registry = new StaticAudioRegistry(provider);
            var adapters = new ProviderAdapterCatalog([capability]);
            var configuration = PostgresTestSupport.Configuration(fixture.ConnectionString, "unused", "unused");
            var service = new AssistantAttachmentService(configuration, new ProviderSpeechService(registry, adapters),
                audio: new ProviderAudioGenerationService(registry, adapters), audioSources: new AudioSourceResolver(configuration));
            var workspace = Workspace(fixture);
            using (var ffmpeg = System.Diagnostics.Process.Start("ffmpeg", ["-v", "error", "-f", "lavfi", "-i", "sine=duration=3",
                "-c:a", "libopus", Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "earlier.ogg")]))
                await ffmpeg.WaitForExitAsync();
            var providerCalls = 0;
            using var client = new HttpClient(new StubHandler(_ => Task.FromResult(++providerCalls switch
            {
                1 => Sse(HttpStatusCode.OK, ToolStream("from-missing", GenerateAudioTool.Name,
                    """{"prompt":"Music box","kind":"music","duration_seconds":2,"source":"missing.ogg"}""")),
                2 => Sse(HttpStatusCode.OK, ToolStream("from-earlier", GenerateAudioTool.Name,
                    """{"prompt":"Music box","kind":"music","duration_seconds":2,"source":"earlier.ogg","strength":0.3}""")),
                _ => Sse(HttpStatusCode.OK, TextStream("Again, softer."))
            })));
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            await ExecuteClaimedRunAsync(fixture.ConnectionString,
                new LlamaCppSettings(new Uri("http://stub/"), "test-model", TimeSpan.FromSeconds(10)),
                workspace, client, claim, providerContextService: CreateProviderContextService(), assistantAttachments: service);

            await using var command = new NpgsqlCommand("""
                SELECT tool.status, tool.provider_result_content FROM tool_executions tool
                WHERE tool.run_id=@run AND tool.provider_tool_name='generate_audio' ORDER BY tool.run_sequence;
                """, connection);
            command.Parameters.AddWithValue("run", fixture.RunId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.NotEqual("succeeded", reader.GetString(0));
            Assert.Contains("could not be read", reader.GetString(1));
            Assert.Contains("No audio was generated.", reader.GetString(1));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("succeeded", reader.GetString(0));
            using var result = JsonDocument.Parse(reader.GetString(1));
            var generation = result.RootElement.GetProperty("generation");
            Assert.Equal("variation", generation.GetProperty("mode").GetString());
            Assert.Equal(0.3, generation.GetProperty("strength").GetDouble());
            Assert.False(generation.TryGetProperty("section_start", out _));
            var source = generation.GetProperty("source");
            Assert.Equal("file", source.GetProperty("kind").GetString());
            Assert.Equal("earlier.ogg", source.GetProperty("reference").GetString());
            Assert.Equal(2, source.GetProperty("seconds_used").GetDouble(), 2);
            Assert.False(await reader.ReadAsync());

            // The provider was asked once, with 2 s of 44.1 kHz stereo 16-bit WAV, and that file is gone.
            var request = Assert.Single(capability.Requests);
            Assert.Equal(("variation", 0.3), (request.Mode, request.Strength));
            Assert.Equal(new AudioSourceReference(AudioSourceKind.File, "earlier.ogg"), request.Source);
            Assert.InRange(Assert.Single(capability.Sources).Length - 44 - 2 * AudioSourceResolver.BytesPerSecond, -4096, 4096);
            Assert.False(File.Exists(request.SourceWavePath));

            // A bare file name that is not at the workspace root names the conversation's newest attachment of that name:
            // here the clip just made (its stand-in bytes are not audio, so it is found, then refused as unreadable).
            Assert.True(AudioSourceReference.TryParse("music.ogg", out var bare, out _));
            var resolver = new AudioSourceResolver(configuration);
            var named = await Assert.ThrowsAsync<AudioSourceException>(() => resolver.ResolveAsync(claim,
                workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                new("Again", AudioGenerationKind.Music, 2, Source: bare), CancellationToken.None));
            Assert.StartsWith("The source has no audio ffmpeg can read", named.Message);
            // last_clip is the conversation's newest generate_audio clip, the same one.
            Assert.True(AudioSourceReference.TryParse("last_clip", out var last, out _));
            Assert.StartsWith("The source has no audio ffmpeg can read", (await Assert.ThrowsAsync<AudioSourceException>(() =>
                resolver.ResolveAsync(claim, workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                    new("Again", AudioGenerationKind.Music, 2, Source: last), CancellationToken.None))).Message);
            Assert.True(AudioSourceReference.TryParse("other.ogg", out var unknown, out _));
            Assert.Contains("could not be read", (await Assert.ThrowsAsync<AudioSourceException>(() => resolver.ResolveAsync(claim,
                workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                new("Again", AudioGenerationKind.Music, 2, Source: unknown), CancellationToken.None))).Message);
        }
        finally
        {
            await using (var clear = new NpgsqlCommand("""
                UPDATE provider_defaults SET default_music_generation_provider_id=NULL
                WHERE owner_user_id IS NULL AND default_music_generation_provider_id=@id;
                DELETE FROM providers WHERE id=@id;
                """, connection))
            {
                clear.Parameters.AddWithValue("id", providerId);
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
                await clear.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class StaticAudioRegistry(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid owner, Guid id, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultMusicGenerationAsync(Guid owner, CancellationToken token) => Task.FromResult<ProviderConfig?>(provider);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class AudioGenerationToolPostgreSqlCases
    {
        [PostgreSqlFact]
        public Task AudioGenerationAttachesTheClipOnceAndPlaysItAtItsCall() => VerifyAudioGenerationAsync(true);

        [PostgreSqlFact]
        public Task AudioGenerationWithoutAnAudioDefaultIsNotOffered() => VerifyAudioGenerationAsync(false);

        [PostgreSqlFact]
        public Task AudioGenerationFromAWorkspaceClipDecodesItForTheProviderAndNamesItInTheReceipt() => VerifyAudioSourceAsync();
    }
}
