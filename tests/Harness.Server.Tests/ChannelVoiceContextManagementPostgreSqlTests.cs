using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    // The route a room's live speech is read back through (ChannelVoiceContextStore): the room's current binding.
    private static async Task<ChannelVoiceContextRoute> VoiceContextRouteAsync(ChannelAccountContext account, ChannelVoiceTarget target)
    {
        await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT binding_id, generation FROM channel_routes
            WHERE account_id=@account AND native_scope_id=@scope AND native_conversation_id=@conversation AND native_thread_id IS NULL
            """, connection);
        command.Parameters.AddWithValue("account", account.Id);
        command.Parameters.AddWithValue("scope", target.ScopeId);
        command.Parameters.AddWithValue("conversation", target.ConversationId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(reader.GetGuid(0), reader.GetInt64(1));
    }

    private static async Task<ChannelAccountContext> UseCloakContextAccountAsync(
        NpgsqlConnection connection, Guid accountId)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE channel_accounts SET type='cloak', state_namespace=COALESCE(created_by_user_id, state_namespace) WHERE id=@id
            RETURNING id,state_namespace,type,configuration::text;
            """, connection);
        command.Parameters.AddWithValue("id", accountId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            ChannelConfiguration.Parse(reader.GetString(3)));
    }

    private static async Task ObserveContextBindingAvailabilityAsync(
        NpgsqlConnection connection, ChannelAccountContext account, string conversation, bool available)
    {
        var floor = await ChannelNativeAvailability.ReadObservedAtFloorAsync(
            PostgreSqlFactAttribute.ConnectionString!, account.Id, default);
        var now = DateTime.UtcNow;
        var observedAt = (floor is { } prior && prior > now ? prior : now).AddMilliseconds(1);
        await using var transaction = await connection.BeginTransactionAsync();
        await ChannelNativeAvailability.ApplyCompleteBindingObservationAsync(connection, transaction,
            account.StateNamespace, account.Id, "voice-name-scope", conversation, null,
            available, available ? null : "conversation_unavailable", observedAt, default);
        await transaction.CommitAsync();
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceContextManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceContextReadRequiresOwnedEnabledAvailableCloakVoiceBinding()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var voiceCreate = await fixture.Client.PostAsJsonAsync(
                    "/api/channel-bindings", fixture.Binding("voice-context"));
                Assert.Equal(HttpStatusCode.Created, voiceCreate.StatusCode);
                var voiceId = (await Json(voiceCreate)).GetProperty("id").GetGuid();
                var path = $"/api/channel-bindings/{voiceId}/voice/context";

                var textBody = fixture.Binding("voice-context-text");
                textBody["channelMode"] = "text";
                using var textCreate = await fixture.Client.PostAsJsonAsync(
                    "/api/channel-bindings", textBody);
                Assert.Equal(HttpStatusCode.Created, textCreate.StatusCode);
                var textId = (await Json(textCreate)).GetProperty("id").GetGuid();
                using var otherRoomCreate = await fixture.Client.PostAsJsonAsync(
                    "/api/channel-bindings", fixture.Binding("voice-context-other-room"));
                Assert.Equal(HttpStatusCode.Created, otherRoomCreate.StatusCode);
                var otherRoomId = (await Json(otherRoomCreate)).GetProperty("id").GetGuid();

                using var missing = await fixture.Client.GetAsync(
                    $"/api/channel-bindings/{Guid.NewGuid()}/voice/context");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                Assert.True(missing.Headers.CacheControl?.NoStore);

                using var nonVoice = await fixture.Client.GetAsync(
                    $"/api/channel-bindings/{textId}/voice/context");
                Assert.Equal(HttpStatusCode.BadRequest, nonVoice.StatusCode);
                using var otherAdapter = await fixture.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.BadRequest, otherAdapter.StatusCode);

                await using var connection = new NpgsqlConnection(PostgreSqlFactAttribute.ConnectionString!);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);

                using var empty = await fixture.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
                Assert.True(empty.Headers.CacheControl?.NoStore);
                Assert.Equal(JsonValueKind.Null, (await Json(empty)).GetProperty("context").ValueKind);

                var contexts = fixture.Services.GetRequiredService<ChannelVoiceContextStore>();
                var sessionId = Guid.NewGuid();
                var now = DateTime.UtcNow;
                contexts.Observe(account, 1, sessionId, new("connected", "voice-name-scope", "voice-context", now,
                    [new("context-only-speaker", false, false, false, false, false)],
                    MediaReady: true, MediaState: "duplexReady", CanListen: true, CanSpeak: true));
                var utterance = new CloakVoiceUtterance("context-event", "context-message", "voice-name-scope",
                    "voice-context", "context-only-speaker", "Context speaker", "/unused.wav", "audio/wav", now,
                    sessionId, now.AddSeconds(-1), now);
                Assert.True(contexts.TryCapture(account, utterance, out var token));
                async Task<ChannelVoiceContextRoute> RouteAsync()
                {
                    await using var read = new NpgsqlCommand("SELECT route_generation FROM channel_bindings WHERE id=@id", connection);
                    read.Parameters.AddWithValue("id", voiceId);
                    return new(voiceId, (long)(await read.ExecuteScalarAsync())!);
                }
                Assert.True(contexts.Append(account, token!, utterance, "Speech retained without an agent turn.", await RouteAsync()));
                using var populated = await fixture.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, populated.StatusCode);
                var snapshot = (await Json(populated)).GetProperty("context");
                Assert.Equal(sessionId, snapshot.GetProperty("sessionId").GetGuid());
                Assert.Equal("voice-context", snapshot.GetProperty("conversationId").GetString());
                Assert.Equal("context-only-speaker", snapshot.GetProperty("participants")[0]
                    .GetProperty("nativeUserId").GetString());
                Assert.True(snapshot.GetProperty("participants")[0].GetProperty("connected").GetBoolean());
                Assert.Equal("Context speaker", snapshot.GetProperty("participants")[0].GetProperty("displayName").GetString());
                var transcript = Assert.Single(snapshot.GetProperty("transcripts").EnumerateArray());
                Assert.Equal("context-event", transcript.GetProperty("eventKey").GetString());
                Assert.Equal("context-only-speaker", transcript.GetProperty("nativeUserId").GetString());
                Assert.Equal("Speech retained without an agent turn.", transcript.GetProperty("text").GetString());
                Assert.Equal(transcript.GetRawText(), Assert.Single(snapshot.GetProperty("participants")[0]
                    .GetProperty("transcripts").EnumerateArray()).GetRawText());
                using var otherRoom = await fixture.Client.GetAsync(
                    $"/api/channel-bindings/{otherRoomId}/voice/context");
                Assert.Equal(HttpStatusCode.OK, otherRoom.StatusCode);
                Assert.Equal(JsonValueKind.Null, (await Json(otherRoom)).GetProperty("context").ValueKind);

                await using (var disable = new NpgsqlCommand(
                    "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", connection))
                {
                    disable.Parameters.AddWithValue("id", voiceId);
                    Assert.Equal(1, await disable.ExecuteNonQueryAsync());
                    using var rejected = await fixture.Client.GetAsync(path);
                    Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
                    Assert.True(rejected.Headers.CacheControl?.NoStore);
                    await using var restore = new NpgsqlCommand(
                        "UPDATE channel_bindings SET enabled=TRUE WHERE id=@id", connection);
                    restore.Parameters.AddWithValue("id", voiceId);
                    Assert.Equal(1, await restore.ExecuteNonQueryAsync());
                }
                // Closed and reopened, the binding is a new route generation: the speech captured for the old one is not
                // read back through it, and the roster stays.
                using (var reopened = await fixture.Client.GetAsync(path))
                {
                    var context = (await Json(reopened)).GetProperty("context");
                    Assert.Empty(context.GetProperty("transcripts").EnumerateArray());
                    Assert.Equal(JsonValueKind.Null, context.GetProperty("participants")[0].GetProperty("displayName").ValueKind);
                    Assert.DoesNotContain("Speech retained", context.GetRawText(), StringComparison.Ordinal);
                }
                await ObserveContextBindingAvailabilityAsync(connection, account, "voice-context", false);
                using (var unavailable = await fixture.Client.GetAsync(path))
                {
                    Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
                    Assert.True(unavailable.Headers.CacheControl?.NoStore);
                }
                await ObserveContextBindingAvailabilityAsync(connection, account, "voice-context", true);
                using (var restored = await fixture.Client.GetAsync(path))
                    Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
                foreach (var assignment in new[] { "enabled=FALSE", "enabled=FALSE,authentication_state='unconfigured'" })
                {
                    await using var disable = new NpgsqlCommand(
                        $"UPDATE channel_accounts SET {assignment} WHERE id=@id", connection);
                    disable.Parameters.AddWithValue("id", fixture.AccountId);
                    Assert.Equal(1, await disable.ExecuteNonQueryAsync());
                    using var rejected = await fixture.Client.GetAsync(path);
                    Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
                    await using var restore = new NpgsqlCommand(
                        "UPDATE channel_accounts SET enabled=TRUE,authentication_state='authenticated' WHERE id=@id", connection);
                    restore.Parameters.AddWithValue("id", fixture.AccountId);
                    Assert.Equal(1, await restore.ExecuteNonQueryAsync());
                }

                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                    connectionString, $"voice-context-other-{Guid.NewGuid():N}", "Voice context other owner"));
                Exception? primary = null;
                try
                {
                    await using var otherFactory = new DatabaseApplicationFactory(connectionString, other);
                    using var otherClient = otherFactory.CreateClient();
                    using var foreign = await otherClient.GetAsync(path);
                    Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
                    Assert.True(foreign.Headers.CacheControl?.NoStore);
                }
                catch (Exception exception)
                {
                    primary = exception;
                    throw;
                }
                finally
                {
                    try { await PostgresTestSupport.DeleteUsers(connectionString, other.Id); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Voice context owner test and cleanup both failed.", primary, cleanup); }
                }
            });
        }

        [PostgreSqlFact]
        public async Task VoiceContextCollectionAndAllowedUserTriggerAuthorizationAreIndependent()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                using var create = await fixture.Client.PostAsJsonAsync(
                    "/api/channel-bindings", fixture.Binding("voice-context-authority"));
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var bindingId = (await Json(create)).GetProperty("id").GetGuid();
                var connectionString = PostgreSqlFactAttribute.ConnectionString!;
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                var account = await UseCloakContextAccountAsync(connection, fixture.AccountId);
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = connectionString }).Build();
                var authority = new ChannelVoiceContextAuthorization(configuration);
                var target = new ChannelVoiceTarget("voice-name-scope", "voice-context-authority");
                static (bool, bool, Guid?) Shape(ChannelVoiceContextAuthority read) => (read.CanCollect, read.CanTrigger, read.OwnerUserId);

                Assert.Equal((true, false, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, null, default)));
                Assert.Equal((true, false, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, "context-only-speaker", default)));
                Assert.Equal((true, true, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, "allowed-speaker", default)));
                Assert.Equal((true, false, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, "Allowed-Speaker", default)));
                Assert.Equal(new(false, false), await authority.ReadAsync(
                    account with { Id = Guid.NewGuid() }, target, "allowed-speaker", default));
                Assert.Equal(new(false, false), await authority.ReadAsync(
                    account, target with { ScopeId = "other-scope" }, "allowed-speaker", default));
                Assert.Equal(new(false, false), await authority.ReadAsync(
                    account, target with { ConversationId = "other-room" }, "allowed-speaker", default));

                await using (var disableUser = new NpgsqlCommand(
                    "UPDATE channel_allowed_users SET enabled=FALSE WHERE binding_id=@id", connection))
                {
                    disableUser.Parameters.AddWithValue("id", bindingId);
                    Assert.Equal(1, await disableUser.ExecuteNonQueryAsync());
                }
                Assert.Equal((true, false, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, "allowed-speaker", default)));
                await using (var disableBinding = new NpgsqlCommand(
                    "UPDATE channel_bindings SET enabled=FALSE WHERE id=@id", connection))
                {
                    disableBinding.Parameters.AddWithValue("id", bindingId);
                    Assert.Equal(1, await disableBinding.ExecuteNonQueryAsync());
                }
                Assert.Equal(new(false, false), await authority.ReadAsync(account, target, "allowed-speaker", default));
                await using (var restoreBinding = new NpgsqlCommand(
                    "UPDATE channel_bindings SET enabled=TRUE WHERE id=@id", connection))
                {
                    restoreBinding.Parameters.AddWithValue("id", bindingId);
                    Assert.Equal(1, await restoreBinding.ExecuteNonQueryAsync());
                }
                await using (var disableAccount = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=FALSE WHERE id=@id", connection))
                {
                    disableAccount.Parameters.AddWithValue("id", account.Id);
                    Assert.Equal(1, await disableAccount.ExecuteNonQueryAsync());
                }
                Assert.Equal(new(false, false), await authority.ReadAsync(account, target, "allowed-speaker", default));
                await using (var restoreAccount = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=TRUE WHERE id=@id", connection))
                {
                    restoreAccount.Parameters.AddWithValue("id", account.Id);
                    Assert.Equal(1, await restoreAccount.ExecuteNonQueryAsync());
                }
                await ObserveContextBindingAvailabilityAsync(connection, account, "voice-context-authority", false);
                Assert.Equal(new(false, false), await authority.ReadAsync(account, target, "context-only-speaker", default));
                await ObserveContextBindingAvailabilityAsync(connection, account, "voice-context-authority", true);
                Assert.Equal((true, false, (Guid?)account.StateNamespace), Shape(await authority.ReadAsync(account, target, "context-only-speaker", default)));
                await using (var unauthenticated = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=FALSE,authentication_state='unconfigured' WHERE id=@id", connection))
                {
                    unauthenticated.Parameters.AddWithValue("id", account.Id);
                    Assert.Equal(1, await unauthenticated.ExecuteNonQueryAsync());
                }
                Assert.Equal(new(false, false), await authority.ReadAsync(account, target, "context-only-speaker", default));
                await using (var wrongAdapter = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=TRUE,authentication_state='authenticated',type=@type WHERE id=@id", connection))
                {
                    wrongAdapter.Parameters.AddWithValue("id", account.Id);
                    wrongAdapter.Parameters.AddWithValue("type", TestChannelPlugin.Type);
                    Assert.Equal(1, await wrongAdapter.ExecuteNonQueryAsync());
                }
                Assert.Equal(new(false, false), await authority.ReadAsync(account, target, "context-only-speaker", default));
            });
        }
    }
}
