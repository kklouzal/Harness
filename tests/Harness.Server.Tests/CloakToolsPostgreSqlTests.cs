using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{
    private sealed class ControlledCloakMediaTransport : ICloakMediaTransport
    {
        internal int Captures;
        internal Func<Task>? BeforeResult;
        internal Exception? CaptureFailure;
        internal bool ReturnAudio;
        internal bool ReturnMalformedImage;
        internal CloakToolArguments? LastArguments;
        internal int StreamReads;
        internal IReadOnlyList<CloakMediaStream> Streams = [];
        internal CloakMediaUserResult UserLookup = new([], []);
        internal readonly List<(Guid AccountId, string ScopeId, IReadOnlyList<string> Rooms, string RequesterTag,
            CloakToolArguments Arguments, string? Requester)> MusicCalls = [];
        internal Exception? MusicFailure;
        internal JsonElement? MusicResult;
        public Task<JsonElement> MusicAsync(Guid accountId, string scopeId, IReadOnlyList<string> conversationIds, string requesterTag,
            CloakToolArguments arguments, string? requester, CancellationToken cancellationToken)
        {
            MusicCalls.Add((accountId, scopeId, conversationIds, requesterTag, arguments, requester));
            return MusicFailure is null
                ? Task.FromResult(MusicResult ?? JsonSerializer.SerializeToElement(new { message = "Queued." }))
                : Task.FromException<JsonElement>(MusicFailure);
        }
        public Task<CloakMediaUserResult> LookupMediaUserAsync(Guid accountId, ChannelVoiceTarget target, string query, CancellationToken cancellationToken) =>
            Task.FromResult(UserLookup);
        public Task<IReadOnlyList<CloakMediaStream>> ReadMediaStreamsAsync(Guid accountId, ChannelVoiceTarget target, CancellationToken cancellationToken)
        { StreamReads++; return Task.FromResult(Streams); }
        public async Task<CloakCaptureResult> CaptureMediaAsync(Guid accountId, ChannelVoiceTarget target, CloakToolArguments arguments, CancellationToken cancellationToken)
        {
            Captures++; LastArguments = arguments;
            if (CaptureFailure is not null) throw CaptureFailure;
            if (BeforeResult is not null) await BeforeResult();
            if (ReturnAudio)
            {
                var duration = arguments.DurationSeconds ?? CloakTools.DefaultDurationSeconds;
                var wave = CloakMediaFilesTests.Wave(duration);
                var metadata = CloakMediaFiles.ParseCaptureMetadata(JsonSerializer.SerializeToElement(new
                {
                    startedAt = "2026-10-22T00:00:00.000Z",
                    completedAt = "2026-10-22T00:00:03.100Z",
                    requestedDurationSeconds = duration,
                    captureWindow = new { clock = "receiver_monotonic", durationSeconds = duration, startedAt = "2026-10-22T00:00:00.000Z", alignment = "best_effort_receiver_clock" },
                    audio = new
                    {
                        publicationId = arguments.PublicationId,
                        sampleRate = 48_000,
                        channels = 2,
                        bitsPerSample = 16,
                        samples = duration * 48_000,
                        capturedSamples = duration * 48_000,
                        durationSeconds = duration,
                        firstAudioOffsetSeconds = 0,
                        lastAudioOffsetSeconds = duration - 0.02,
                        synchronization = "best_effort_receiver_clock; source synchronization not guaranteed",
                        continuity = "Only received samples are retained; source packet timing and gaps are not known."
                    }
                }), arguments);
                return new([new("audio/wav", wave, Convert.ToHexString(SHA256.HashData(wave)).ToLowerInvariant())], metadata);
            }
            var bytes = ReturnMalformedImage ? new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }
                : GeneratedImageSanitizerTests.CreatePng(false, 64);
            return new([new("image/png", bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant())],
                CloakMediaFiles.ParseCaptureMetadata(JsonSerializer.SerializeToElement(new
                {
                    startedAt = "2026-10-22T00:00:00.000Z",
                    completedAt = "2026-10-22T00:00:00.100Z",
                    width = 64,
                    height = 64,
                    video = new { outputFrames = 1, sampledSourceFrames = 1, sourceTimestampsUs = new[] { "1234567890123456" }, capture = "next_received_frame" }
                }), arguments));
        }
    }

    private sealed class ControlledCaptureException : Exception;


    private static async Task ApplyCloakToolTopologyAsync(string cs, Guid owner, Guid account, string kind, DateTime at, string? child)
    {
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ChannelNativeAvailability.ApplyTopologyAsync(connection, transaction, owner, account,
            new(Guid.NewGuid().ToString("N"), kind, "server", "channel", child, null, at), CancellationToken.None);
        await transaction.CommitAsync();
    }

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CloakToolsPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task CloakToolEligibilityTracksExactOwnerBindingChildAndCurrentAccountState()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"cloak-tools-scope-{Guid.NewGuid():N}", "Cloak scope"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var parent = await PostgresTestSupport.CreateConversation(client);
                using var response = await client.PostAsJsonAsync($"/api/agents/{parent.AgentId}/conversations", new { title = "Native child" });
                response.EnsureSuccessStatusCode();
                var child = (await response.Content.ReadFromJsonAsync<ConversationResponse>())!;
                var account = Guid.NewGuid(); var binding = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, account, binding, parent.AgentId, parent.Id, routingMode: "subconversation");
                var observed = DateTime.UtcNow.AddMinutes(1);
                await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, account, null, true, null, observed);
                var service = factory.Services.GetRequiredService<ICloakToolService>();
                Assert.False(await service.IsBoundAsync(owner.Id, parent.Id, CancellationToken.None));
                Assert.False(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
                await ApplyCloakToolTopologyAsync(cs, owner.Id, account, "subconversation_available", observed.AddSeconds(1), "native-child");
                await using var connection = new NpgsqlConnection(cs);
                await connection.OpenAsync();
                await using (var command = new NpgsqlCommand("""
                    INSERT INTO channel_binding_subconversations(id,owner_user_id,binding_id,agent_id,native_subconversation_id,conversation_id)
                    VALUES(gen_random_uuid(),@owner,@binding,@agent,'native-child',@child);
                    """, connection))
                {
                    command.Parameters.AddWithValue("owner", owner.Id); command.Parameters.AddWithValue("binding", binding);
                    command.Parameters.AddWithValue("agent", parent.AgentId); command.Parameters.AddWithValue("child", child.Id);
                    await command.ExecuteNonQueryAsync();
                }
                Assert.True(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
                Assert.False(await service.IsBoundAsync(Guid.NewGuid(), child.Id, CancellationToken.None));
                await ApplyCloakToolTopologyAsync(cs, owner.Id, account, "subconversation_unavailable", observed.AddSeconds(2), "native-child");
                Assert.False(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
                await ApplyCloakToolTopologyAsync(cs, owner.Id, account, "subconversation_available", observed.AddSeconds(3), "native-child");
                await ExecuteAsync(cs, "UPDATE channel_accounts SET enabled=FALSE WHERE id=@id", account);
                Assert.False(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
                await ExecuteAsync(cs, "UPDATE channel_accounts SET enabled=TRUE WHERE id=@id", account);
                Assert.True(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
                await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, account, null, false, "conversation_unavailable", observed.AddSeconds(4));
                Assert.False(await service.IsBoundAsync(owner.Id, child.Id, CancellationToken.None));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task ACatalogRefreshReadsTheBindingAndEveryProbeInOneOwnerTransaction()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, $"cloak-tools-refresh-{Guid.NewGuid():N}", "Catalog refresh"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                await InsertRoutingAsync(cs, owner.Id, Guid.NewGuid(), Guid.NewGuid(), conversation.AgentId, conversation.Id, channelMode: "voice");
                var service = factory.Services.GetRequiredService<ICloakToolService>();
                var transactions = new List<NpgsqlTransaction>();
                ToolAvailabilityProbe Probe(bool available) => (connection, transaction, token) =>
                {
                    Assert.Same(connection, transaction.Connection);
                    transactions.Add(transaction);
                    return Task.FromResult(available);
                };
                var catalog = new ConversationToolCatalog(false, service, owner.Id, conversation.Id, Probe(true), null,
                    Probe(false), Probe(true), connectionString: cs);
                Assert.True(await catalog.RefreshAsync(CancellationToken.None));
                Assert.Equal(3, transactions.Count);
                Assert.Single(transactions.Distinct());
                // The binding was read in that transaction too: a voice binding, so the music tool is offered.
                Assert.Contains(catalog.Tools, tool => tool.Name == CloakTools.MusicName);
                Assert.Contains(catalog.Tools, tool => tool.Name == SshTool.Name);
                // A step takes the read that was begun for it; whoever needs the state of this moment reads anew.
                catalog.BeginRefresh(CancellationToken.None);
                Assert.False(await catalog.RefreshAsync(CancellationToken.None, recent: true));
                Assert.Equal(6, transactions.Count);
                Assert.False(await catalog.RefreshAsync(CancellationToken.None));
                Assert.Equal(9, transactions.Count);
                Assert.Throws<ArgumentException>(() => new ConversationToolCatalog(false, service, owner.Id, conversation.Id, Probe(true)));
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }

        [PostgreSqlFact]
        public async Task CloakCaptureRetainsUnsupportedMediaAndRejectsRevokedBindingBeforeWorkspacePublication()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, $"cloak-tools-capture-{Guid.NewGuid():N}", "Cloak capture");
            var owner = await TestDatabase.InitializeAsync(config);
            var workspace = Directory.CreateTempSubdirectory("harness-cloak-workspace-").FullName;
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid(); var binding = Guid.NewGuid(); var run = Guid.NewGuid(); var execution = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, account, binding, conversation.AgentId, conversation.Id, channelMode: "voice");
                await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, account, null, true, null, DateTime.UtcNow.AddMinutes(1));
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at)
                        VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                        INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                          provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,started_at)
                        VALUES(@execution,@owner,@agent,@conversation,@run,1,1,'cloak-capture',gen_random_uuid(),'cloak_capture','{}','cloak_capture','running',clock_timestamp());
                        """, connection);
                    command.Parameters.AddWithValue("run", run); command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", conversation.Id); command.Parameters.AddWithValue("execution", execution);
                    command.Parameters.AddWithValue("agent", conversation.AgentId); await command.ExecuteNonQueryAsync();
                }
                var fake = new ControlledCloakMediaTransport();
                var service = new CloakToolService(config, fake);
                var claim = new RunWorker.RunClaim(run, owner.Id, conversation.Id, Guid.NewGuid(), "provider", "test", null, "model", null, TimeSpan.FromSeconds(30), AgentId: conversation.AgentId);
                var arguments = new CloakToolArguments(binding, "other-visible-user", "camera-publication", "image");
                var unsupported = await service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", arguments, false, false, false, CancellationToken.None);
                Assert.True(unsupported.Success); Assert.Null(unsupported.Image); Assert.NotNull(unsupported.MediaPreview);
                using var unsupportedJson = JsonDocument.Parse(unsupported.Content);
                Assert.False(unsupportedJson.RootElement.GetProperty("model_image_input").GetBoolean());
                Assert.False(unsupportedJson.RootElement.TryGetProperty("transcript", out _));
                Assert.Equal(1, fake.Captures);
                fake.BeforeResult = () => ExecuteAsync(cs, "UPDATE channel_bindings SET enabled=FALSE,revision=revision+1 WHERE id=@id", binding);
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", arguments, true, false, false, CancellationToken.None));
                Assert.Equal(2, fake.Captures);
                Assert.Single(Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories));
                await ExecuteAsync(cs, "UPDATE channel_bindings SET enabled=TRUE,revision=revision+1 WHERE id=@id", binding);
                fake.BeforeResult = null;
                var receipt = await service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", arguments, true, false, false, CancellationToken.None);
                Assert.True(receipt.Success); Assert.NotNull(receipt.Image); Assert.NotNull(receipt.MediaPreview);
                using var json = JsonDocument.Parse(receipt.Content);
                var artifact = Assert.Single(json.RootElement.GetProperty("artifacts").EnumerateArray());
                Assert.Equal("next_received_frame", json.RootElement.GetProperty("capture_metadata").GetProperty("video").GetProperty("capture").GetString());
                Assert.Equal(GeneratedImageSanitizerTests.CreatePng(false, 64), await File.ReadAllBytesAsync(Path.Combine(workspace, artifact.GetProperty("workspace_path").GetString()!)));
                Assert.Contains("No capture was attached", json.RootElement.GetProperty("delivery").GetString());
                Assert.Equal(0L, await ScalarAsync<long>(cs, "SELECT count(*) FROM message_attachments WHERE conversation_id=@id", conversation.Id));

                fake.ReturnMalformedImage = true;
                var unprocessed = await service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", arguments, true, false, false, CancellationToken.None);
                Assert.True(unprocessed.Success); Assert.Null(unprocessed.Image); Assert.NotNull(unprocessed.MediaPreview);
                using var unprocessedJson = JsonDocument.Parse(unprocessed.Content);
                Assert.False(unprocessedJson.RootElement.GetProperty("model_image_input").GetBoolean());
                Assert.False(unprocessedJson.RootElement.TryGetProperty("model_capabilities", out _));
                var processing = Assert.Single(unprocessedJson.RootElement.GetProperty("media_preparation").EnumerateArray());
                Assert.Equal("unavailable", processing.GetProperty("status").GetString());
                Assert.True(processing.GetProperty("captured_file_retained").GetBoolean());
                var unprocessedArtifact = Assert.Single(unprocessedJson.RootElement.GetProperty("artifacts").EnumerateArray());
                Assert.True(File.Exists(Path.Combine(workspace, unprocessedArtifact.GetProperty("workspace_path").GetString()!)));
                fake.ReturnMalformedImage = false;

                fake.ReturnAudio = true;
                var audioArguments = new CloakToolArguments(binding, "other-visible-user", "music-publication", "audio", 3);
                var unsupportedAudio = await service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", audioArguments, false, false, false, CancellationToken.None);
                Assert.Null(unsupportedAudio.Audio); Assert.Equal("audio/wav", unsupportedAudio.MediaPreview!.MediaType);
                using var retainedAudio = JsonDocument.Parse(unsupportedAudio.Content);
                Assert.False(retainedAudio.RootElement.GetProperty("model_audio_input").GetBoolean());
                Assert.False(retainedAudio.RootElement.TryGetProperty("transcript", out _));
                var suppliedAudio = await service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", audioArguments, false, false, true, CancellationToken.None);
                Assert.NotNull(suppliedAudio.Audio);
                Assert.Equal(CloakMediaFilesTests.Wave(3), Convert.FromBase64String(suppliedAudio.Audio!.Data));
                Assert.Equal("wav", suppliedAudio.Audio.Format);
                using var rawInput = JsonDocument.Parse(suppliedAudio.Content);
                Assert.True(rawInput.RootElement.GetProperty("model_audio_input").GetBoolean());
                Assert.Equal("raw_audio_input", rawInput.RootElement.GetProperty("audio_input").GetProperty("status").GetString());
                fake.ReturnAudio = false;

                var nativeIdentity = Guid.NewGuid();
                fake.UserLookup = new([new(nativeIdentity.ToString("N"), "oracle", "OracleWizard", null, false)],
                    [new(nativeIdentity.ToString("D").ToUpperInvariant(), "screen-publication", "video", "screen_share", false, true)]);
                await ExecuteAsync(cs, "UPDATE tool_executions SET provider_tool_name='cloak_user',command='cloak_user' WHERE id=@id", execution);
                var userResult = await service.ExecuteAsync(claim, conversation.AgentId, execution, workspace,
                    "cloak_user", new(Query: "OracleWizard"), true, false, false, CancellationToken.None);
                using var lookup = JsonDocument.Parse(userResult.Content);
                var user = Assert.Single(lookup.RootElement.GetProperty("users").EnumerateArray());
                var stream = Assert.Single(user.GetProperty("streams").EnumerateArray());
                Assert.Equal("screen-publication", stream.GetProperty("publication_id").GetString());
                Assert.Equal(nativeIdentity.ToString("D").ToUpperInvariant(), stream.GetProperty("user_id").GetString());

                await ExecuteAsync(cs, "UPDATE tool_executions SET provider_tool_name='cloak_capture',command='cloak_capture' WHERE id=@id", execution);
                var video = new CloakToolArguments(binding, "selected-user", "selected-screen", "video", 3);
                fake.Streams = [new("selected-user", "selected-screen", "video", "screen_share", false, true),
                    new("selected-user", "same-user-mic", "audio", "microphone", false, true),
                    new("another-user", "other-stream-audio", "audio", "screen_share_audio", false, true)];
                fake.CaptureFailure = new ControlledCaptureException();
                await Assert.ThrowsAsync<ControlledCaptureException>(() => service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", video, false, false, false, CancellationToken.None));
                Assert.Null(fake.LastArguments!.AudioPublicationId); // No microphone/other-user fallback for screen audio.
                fake.Streams = fake.Streams.Concat([new CloakMediaStream("selected-user", "selected-stream-audio", "audio", "screen_share_audio", false, false)]).ToArray();
                await Assert.ThrowsAsync<ControlledCaptureException>(() => service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", video, false, false, false, CancellationToken.None));
                Assert.Equal("selected-stream-audio", fake.LastArguments!.AudioPublicationId);
                var beforeAmbiguous = fake.Captures;
                fake.Streams = fake.Streams.Concat([new CloakMediaStream("selected-user", "second-stream-audio", "audio", "screen_share_audio", false, true)]).ToArray();
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", video, false, false, false, CancellationToken.None));
                Assert.Equal(beforeAmbiguous, fake.Captures);
                var discoveryReads = fake.StreamReads;
                await Assert.ThrowsAsync<ControlledCaptureException>(() => service.ExecuteAsync(claim, conversation.AgentId, execution,
                    workspace, "cloak_capture", video with { IncludeAudio = false }, false, false, false, CancellationToken.None));
                Assert.Null(fake.LastArguments!.AudioPublicationId);
                Assert.Equal(discoveryReads, fake.StreamReads);
            }
            finally { Directory.Delete(workspace, recursive: true); await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
