using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class CloakMusicToolPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task CloakMusicIsOfferedOnlyForAVoiceChannelAndCarriesTheActionAndTheSpeaker()
        {
            var cs = PostgreSqlFactAttribute.ConnectionString!;
            var config = PostgresTestSupport.Configuration(cs, $"cloak-music-{Guid.NewGuid():N}", "Cloak music");
            var owner = await TestDatabase.InitializeAsync(config);
            try
            {
                await using var factory = new DatabaseApplicationFactory(cs, owner);
                using var client = factory.CreateClient();
                var voice = await PostgresTestSupport.CreateConversation(client);
                var text = await PostgresTestSupport.CreateConversation(client);
                var account = Guid.NewGuid(); var textAccount = Guid.NewGuid();
                await InsertRoutingAsync(cs, owner.Id, account, Guid.NewGuid(), voice.AgentId, voice.Id, channelMode: "voice");
                await InsertRoutingAsync(cs, owner.Id, textAccount, Guid.NewGuid(), text.AgentId, text.Id);
                await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, account, null, true, null, DateTime.UtcNow.AddMinutes(1));
                await ApplyFullVisibilityForFixtureAsync(cs, owner.Id, textAccount, null, true, null, DateTime.UtcNow.AddMinutes(1));
                var service = factory.Services.GetRequiredService<ICloakToolService>();

                Assert.Equal(CloakToolScope.Voice, await service.ReadScopeAsync(owner.Id, voice.Id, CancellationToken.None));
                Assert.Equal(CloakToolScope.None, await service.ReadScopeAsync(owner.Id, Guid.NewGuid(), CancellationToken.None));
                var voiceTools = await ConversationToolCatalog.ResolveAsync(false, cs, owner.Id, voice.Id, CancellationToken.None);
                Assert.Contains(voiceTools, tool => tool.Name == CloakTools.MusicName);
                Assert.Contains(voiceTools, tool => tool.Name == CloakTools.CaptureName);
                // A text channel gets the other Cloak tools but no music.
                Assert.Equal(CloakToolScope.Bound, await service.ReadScopeAsync(owner.Id, text.Id, CancellationToken.None));
                var textTools = await ConversationToolCatalog.ResolveAsync(false, cs, owner.Id, text.Id, CancellationToken.None);
                Assert.Contains(textTools, tool => tool.Name == CloakTools.CaptureName);
                Assert.DoesNotContain(textTools, tool => tool.Name == CloakTools.MusicName);
                // The voice conversation, and only it, is told that its replies are spoken (VoiceChannel.PromptBlock);
                // a subagent member of it has no binding of its own and gets no block.
                await using (var ownerDb = await OwnerDb.ScopeAsync(cs, owner.Id, CancellationToken.None))
                {
                    Assert.True(await VoiceChannel.LoadAsync(ownerDb.Connection, ownerDb.Transaction, owner.Id, voice.Id, false, CancellationToken.None));
                    Assert.False(await VoiceChannel.LoadAsync(ownerDb.Connection, ownerDb.Transaction, owner.Id, voice.Id, true, CancellationToken.None));
                    Assert.False(await VoiceChannel.LoadAsync(ownerDb.Connection, ownerDb.Transaction, owner.Id, text.Id, false, CancellationToken.None));
                }

                // The speaker of the voice turn behind the run is who asked.
                var inbox = factory.Services.GetRequiredService<ChannelInboxStore>();
                var context = new ChannelAccountContext(account, owner.Id, CloakChannelAdapter.Type, JsonSerializer.SerializeToElement(new { }));
                await AddTestRouteAsync(cs, owner.Id, account, "elsewhere", "channel", allowedUser: "kyle");
                await inbox.ReceiveAsync(context, Envelope("asked", "kyle", "play something") with
                {
                    Address = new("elsewhere", "channel", null),
                    NativeUserDisplayName = "Kyle\nK",
                    NativeUserName = "schwi"
                }, CancellationToken.None);
                var origin = await ScalarAsync<Guid>(cs,
                    "SELECT id FROM channel_inbound_events WHERE owner_user_id=@id ORDER BY created_at DESC LIMIT 1", owner.Id);
                var run = Guid.NewGuid(); var execution = Guid.NewGuid();
                await using (var connection = new NpgsqlConnection(cs))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at,channel_origin_event_id)
                        VALUES(@run,@owner,@conversation,'running',clock_timestamp(),@origin);
                        INSERT INTO tool_executions(id,owner_user_id,agent_id,conversation_id,run_id,sequence,run_sequence,
                          provider_call_id,provider_turn_id,provider_tool_name,provider_arguments_json,command,status,started_at)
                        VALUES(@execution,@owner,@agent,@conversation,@run,1,1,'cloak-music',gen_random_uuid(),'cloak_music','{}','cloak_music','running',clock_timestamp());
                        """, connection);
                    command.Parameters.AddWithValue("run", run); command.Parameters.AddWithValue("owner", owner.Id);
                    command.Parameters.AddWithValue("conversation", voice.Id); command.Parameters.AddWithValue("execution", execution);
                    command.Parameters.AddWithValue("agent", voice.AgentId); command.Parameters.AddWithValue("origin", origin);
                    await command.ExecuteNonQueryAsync();
                }
                var fake = new ControlledCloakMediaTransport();
                var tools = new CloakToolService(config, fake);
                var claim = new RunWorker.RunClaim(run, owner.Id, voice.Id, Guid.NewGuid(), "provider", "test", null, "model", null,
                    TimeSpan.FromSeconds(30), AgentId: voice.AgentId);
                Assert.True(CloakTools.TryParseArguments(CloakTools.MusicName, """{"action":"play","query":"bohemian rhapsody","when":"next"}""",
                    out var arguments, out var error), error);
                var result = await tools.ExecuteAsync(claim, voice.AgentId, execution, "/tmp", CloakTools.MusicName, arguments!,
                    false, false, false, CancellationToken.None);
                Assert.True(result.Success);
                Assert.Equal("""{"message":"Queued."}""", result.Content);
                var call = Assert.Single(fake.MusicCalls);
                Assert.Equal((account, "server", "Kyle K"), (call.AccountId, call.ScopeId, call.Requester));
                // The bridge acts only in this conversation's bound room, and tags the request with its owner alone.
                Assert.Equal(["channel"], call.Rooms);
                Assert.Equal(owner.Id.ToString("N"), call.RequesterTag);
                Assert.Equal(("play", "bohemian rhapsody", "next"), (call.Arguments.MusicAction, call.Arguments.Query, call.Arguments.When));

                // The bridge's refusal is the tool's failure.
                fake.MusicFailure = new InvalidOperationException("The bot is not in a voice channel in this server, so nothing was queued.");
                var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ExecuteAsync(claim, voice.AgentId, execution,
                    "/tmp", CloakTools.MusicName, arguments!, false, false, false, CancellationToken.None));
                Assert.Contains("not in a voice channel", refused.Message);
            }
            finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
        }
    }
}
