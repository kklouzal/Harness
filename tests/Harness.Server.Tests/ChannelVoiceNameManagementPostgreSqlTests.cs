using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static Task WithVoiceNameFixtureAsync(
        Func<VoiceNameFixture, Task> body, VoiceNameDiscoveryPlugin? discovery = null) =>
        WithVoiceNameFixtureAsync(body, discovery, discovery?.Inner);

    // wrapper is the registered plugin around inner, which keeps the fixture's channel state.
    private static async Task WithVoiceNameFixtureAsync(
        Func<VoiceNameFixture, Task> body, IChannelPlugin? wrapper, TestChannelPlugin? inner)
    {
        var fixture = await VoiceNameFixture.CreateAsync(wrapper, inner);
        Exception? primary = null;
        try
        {
            await body(fixture);
        }
        catch (Exception exception)
        {
            primary = exception;
            throw;
        }
        finally
        {
            try
            {
                await fixture.DisposeAsync();
            }
            catch (Exception cleanup) when (primary is not null)
            {
                throw new AggregateException("Voice name test and fixture cleanup both failed.", primary, cleanup);
            }
        }
    }

    private static async Task<bool> ReadStoredVoiceNameAsync(NpgsqlConnection connection, Guid binding)
    {
        await using var command = new NpgsqlCommand(
            "SELECT require_agent_name FROM channel_bindings WHERE id=@id", connection);
        command.Parameters.AddWithValue("id", binding);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertVoiceNameColumnAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT a.attnotnull, pg_get_expr(d.adbin,d.adrelid)
            FROM pg_attribute a
            JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
            WHERE a.attrelid='channel_bindings'::regclass AND a.attname='require_agent_name';
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal("false", reader.GetString(1));
    }

    private sealed class VoiceNameFixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly Guid _owner;
        private readonly DatabaseApplicationFactory _factory;
        private HttpClient? _client;
        internal HttpClient Client => _client
            ?? throw new InvalidOperationException("Voice name fixture client has not started.");
        internal TestChannelPlugin Plugin { get; }
        internal IServiceProvider Services => _factory.Services;
        internal Guid AccountId { get; private set; }
        private Guid AgentId { get; set; }

        private VoiceNameFixture(string connectionString, Guid owner,
            DatabaseApplicationFactory factory, TestChannelPlugin plugin)
        {
            _connectionString = connectionString;
            _owner = owner;
            _factory = factory;
            Plugin = plugin;
        }

        internal static async Task<VoiceNameFixture> CreateAsync(
            IChannelPlugin? wrapper, TestChannelPlugin? inner)
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(connectionString,
                $"voice-name-{Guid.NewGuid():N}", "Voice name fixture");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var plugin = inner ?? new TestChannelPlugin();
            var modelCatalog = new ModelCatalogHandler();
            var factory = new DatabaseApplicationFactory(connectionString, owner,
                configureServices: services =>
                {
                    services.AddSingleton<IChannelPlugin>(wrapper ?? plugin);
                    services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => modelCatalog);
                });
            var fixture = new VoiceNameFixture(connectionString, owner.Id,
                factory, plugin);
            try
            {
                fixture._client = factory.CreateClient();
                using var response = await fixture.Client.PostAsJsonAsync("/api/channel-accounts", new
                {
                    name = "Voice name fixture",
                    type = wrapper?.Descriptor.Type ?? TestChannelPlugin.Type,
                    configuration = new { endpoint = "https://channels.example/api/" }
                });
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                fixture.AccountId = (await Json(response)).GetProperty("id").GetGuid();
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var ready = new NpgsqlCommand(
                    "UPDATE channel_accounts SET enabled=TRUE,authentication_state='authenticated' WHERE id=@id", connection);
                ready.Parameters.AddWithValue("id", fixture.AccountId);
                Assert.Equal(1, await ready.ExecuteNonQueryAsync());
                fixture.AgentId = await CreateAgent(fixture.Client, "Voice name agent");
                return fixture;
            }
            catch (Exception primary)
            {
                try
                {
                    await fixture.DisposeAsync();
                }
                catch (Exception cleanup)
                {
                    throw new AggregateException("Voice name fixture setup and cleanup both failed.", primary, cleanup);
                }
                throw;
            }
        }

        internal Dictionary<string, object?> Binding(string channel) => new()
        {
            ["accountId"] = AccountId,
            ["agentId"] = AgentId,
            ["displayName"] = channel,
            ["conversationKind"] = "group",
            ["nativeScopeId"] = "voice-name-scope",
            ["nativeConversationId"] = channel,
            ["routingMode"] = "single",
            ["channelMode"] = "voice",
            ["enabled"] = true,
            ["allowedUsers"] = new[] { new { nativeUserId = "allowed-speaker", enabled = true } }
        };

        internal async Task<JsonElement> SaveAsync(JsonElement binding, Dictionary<string, object?> body)
        {
            body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
            using var response = await Client.PutAsJsonAsync(
                $"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var updated = await Json(response);
            Assert.Equal(binding.GetProperty("revision").GetInt64() + 1, updated.GetProperty("revision").GetInt64());
            return updated;
        }

        // Why the last channel-name read missed and whether its time is set ("offline:t"), or ":f" when nothing is recorded.
        internal async Task<string> NameMissAsync(Guid binding)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT concat(native_conversation_name_miss, ':', native_conversation_name_missed_at IS NOT NULL) FROM channel_bindings WHERE id=@id",
                connection);
            command.Parameters.AddWithValue("id", binding);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        internal async Task MissNameAsync(Guid binding)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE channel_bindings SET native_conversation_name_miss='offline', native_conversation_name_missed_at=clock_timestamp() WHERE id=@id",
                connection);
            command.Parameters.AddWithValue("id", binding);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        internal async Task<bool> StoredAsync(Guid binding)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT require_agent_name FROM channel_bindings WHERE id=@id AND owner_user_id=@owner", connection);
            command.Parameters.AddWithValue("id", binding);
            command.Parameters.AddWithValue("owner", _owner);
            return (bool)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            var failures = new List<Exception>();
            try { _client?.Dispose(); }
            catch (Exception exception) { failures.Add(exception); }
            try
            {
                await _factory.DisposeAsync();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
                // An unretired host may still own requests using these rows.
                throw new AggregateException(
                    $"Voice name fixture host retirement failed; owned user {_owner} retained for diagnosis.", failures);
            }
            try { await PostgresTestSupport.DeleteUsers(_connectionString, _owner); }
            catch (Exception exception) { failures.Add(exception); }
            if (failures.Count != 0)
                throw new AggregateException($"Voice name fixture cleanup failed for owned user {_owner}.", failures);
        }
    }

    private sealed class VoiceNameDiscoveryPlugin : IChannelPlugin,
        IChannelAuthenticationCapability, IChannelInboundTextCapability,
        IChannelInboundGroupMessagesCapability, IChannelInboundThreadsCapability,
        IChannelVoiceControlCapability, IChannelBindingDiscoveryCapability
    {
        internal TestChannelPlugin Inner { get; } = new();
        internal string Mode { get; set; } = "voice";
        internal int Calls { get; private set; }
        internal string? ChannelName { get; set; }
        public ChannelPluginDescriptor Descriptor => Inner.Descriptor with
        {
            Type = "test-voice-name-discovery",
            BindingPresentation = Inner.Descriptor.BindingPresentation! with { DiscoverTopology = true }
        };

        public Task<ChannelBindingTopology> ResolveBindingTopologyAsync(ChannelAccountContext account,
            string conversationKind, ChannelNativeAddress address, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new ChannelBindingTopology("single", Mode, ChannelName));
        }

        public Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(ChannelAccountContext account,
            CancellationToken cancellationToken) => Inner.GetAuthenticationStatusAsync(account, cancellationToken);
        public Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(ChannelAccountContext account,
            IReadOnlyDictionary<string, string> credentials, CancellationToken cancellationToken) =>
            Inner.ConfigureAuthenticationAsync(account, credentials, cancellationToken);
        public Task ClearAuthenticationAsync(ChannelAccountContext account, CancellationToken cancellationToken) =>
            Inner.ClearAuthenticationAsync(account, cancellationToken);
        public Task<ChannelVoiceSession> ReadVoiceSessionAsync(ChannelAccountContext account,
            CancellationToken cancellationToken) => Inner.ReadVoiceSessionAsync(account, cancellationToken);
        public Task<ChannelVoiceSession> JoinVoiceAsync(ChannelAccountContext account, ChannelVoiceTarget target,
            CancellationToken cancellationToken) => Inner.JoinVoiceAsync(account, target, cancellationToken);
        public Task<ChannelVoiceLeave> LeaveVoiceAsync(ChannelAccountContext account, ChannelVoiceTarget room,
            CancellationToken cancellationToken) => Inner.LeaveVoiceAsync(account, room, cancellationToken);
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelVoiceNameManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task VoiceNameOptionDefaultsPreservesAndClearsWithoutRejoiningVoice()
        {
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var body = fixture.Binding("voice-default");
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var binding = await Json(create);
                Assert.False(binding.GetProperty("requireAgentName").GetBoolean());
                var bindingId = binding.GetProperty("id").GetGuid();
                var conversation = binding.GetProperty("conversationId").GetGuid();

                foreach (var value in new bool?[] { true, false, null })
                {
                    var other = fixture.Binding($"voice-create-{value?.ToString() ?? "null"}");
                    other["requireAgentName"] = value;
                    using var response = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", other);
                    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                    Assert.Equal(value ?? false, (await Json(response)).GetProperty("requireAgentName").GetBoolean());
                }

                var accountBefore = await AccountJsonAsync(fixture.Client, fixture.AccountId);
                using var join = await fixture.Client.PostAsync($"/api/channel-bindings/{bindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.OK, join.StatusCode);
                Assert.True(fixture.Plugin.IsVoiceConnected(fixture.AccountId));
                var originalRevision = binding.GetProperty("revision").GetInt64();
                body["requireAgentName"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                Assert.True(fixture.Plugin.IsVoiceConnected(fixture.AccountId));

                // Omitted and explicit-null values preserve the current voice policy.
                body.Remove("requireAgentName");
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                body["requireAgentName"] = null;
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                var listed = (await fixture.Client.GetFromJsonAsync<JsonElement[]>("/api/channel-bindings"))!
                    .Single(row => row.GetProperty("id").GetGuid() == bindingId);
                Assert.True(listed.GetProperty("requireAgentName").GetBoolean());

                body["expectedRevision"] = originalRevision;
                body["requireAgentName"] = false;
                using var stale = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.True(await fixture.StoredAsync(bindingId));
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(binding.GetProperty("requireAgentName").GetBoolean());
                body["requireAgentName"] = true;
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());

                // The requirement is one setting of a server channel: it stays when the binding becomes a text channel
                // (there it means "mentioned or named"), and a text binding can set and clear it.
                body["channelMode"] = "text";
                body.Remove("requireAgentName");
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                Assert.True(await fixture.StoredAsync(bindingId));
                Assert.False(fixture.Plugin.IsVoiceConnected(fixture.AccountId));
                Assert.Equal(conversation, binding.GetProperty("conversationId").GetGuid());
                Assert.Equal(accountBefore, await AccountJsonAsync(fixture.Client, fixture.AccountId));
                body["requireAgentName"] = false;
                binding = await fixture.SaveAsync(binding, body);
                Assert.False(await fixture.StoredAsync(bindingId));

                var text = fixture.Binding("text-create");
                text["channelMode"] = "text";
                text["requireAgentName"] = true;
                using var textCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", text);
                Assert.Equal(HttpStatusCode.Created, textCreate.StatusCode);
                Assert.True((await Json(textCreate)).GetProperty("requireAgentName").GetBoolean());
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                body["requireAgentName"] = "true";
                using var malformed = await fixture.Client.PutAsJsonAsync($"/api/channel-bindings/{bindingId}", body);
                Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
                Assert.False(await fixture.StoredAsync(bindingId));
            });
        }

        [PostgreSqlFact]
        public async Task ASaveTakesTheChannelNameItsLookupReturnedAndKeepsItOnlyForTheSameChannel()
        {
            var discovery = new VoiceNameDiscoveryPlugin { ChannelName = "Lounge" };
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                static string? Name(JsonElement binding) => binding.GetProperty("nativeConversationName").ValueKind == JsonValueKind.Null
                    ? null : binding.GetProperty("nativeConversationName").GetString();
                var body = fixture.Binding("named-voice");
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var binding = await Json(create);
                Assert.Equal("Lounge", Name(binding));
                Assert.NotEqual(JsonValueKind.Null, binding.GetProperty("nativeConversationNameObservedAt").ValueKind);

                // The lookup gave no name (blank is none): the same channel keeps the one it had...
                discovery.ChannelName = "   ";
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal("Lounge", Name(binding));
                // ...a new name replaces it...
                discovery.ChannelName = "Hall";
                binding = await fixture.SaveAsync(binding, body);
                Assert.Equal("Hall", Name(binding));
                // ...and another channel never inherits it, nor the last read's miss (a save made its own lookup).
                await fixture.MissNameAsync(binding.GetProperty("id").GetGuid());
                discovery.ChannelName = null;
                body["nativeConversationId"] = "named-voice-two";
                binding = await fixture.SaveAsync(binding, body);
                Assert.Null(Name(binding));
                Assert.Equal(JsonValueKind.Null, binding.GetProperty("nativeConversationNameObservedAt").ValueKind);
                Assert.Equal(":f", await fixture.NameMissAsync(binding.GetProperty("id").GetGuid()));
            }, discovery);
        }

        [PostgreSqlFact]
        public async Task VoiceNameOptionUsesDiscoveredTopologyRatherThanProvisionalClientMode()
        {
            var discovery = new VoiceNameDiscoveryPlugin();
            await WithVoiceNameFixtureAsync(async fixture =>
            {
                var body = fixture.Binding("discovered-voice");
                body.Remove("channelMode");
                body.Remove("routingMode");
                body["requireAgentName"] = true;
                using var create = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var binding = await Json(create);
                Assert.Equal("voice", binding.GetProperty("channelMode").GetString());
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                binding = await fixture.SaveAsync(binding, body);
                Assert.True(binding.GetProperty("requireAgentName").GetBoolean());
                Assert.Equal(2, discovery.Calls);

                discovery.Mode = "text";
                body["channelMode"] = "voice";
                body["expectedRevision"] = binding.GetProperty("revision").GetInt64();
                var before = await fixture.Client.GetStringAsync("/api/channel-bindings");
                using var update = await fixture.Client.PutAsJsonAsync(
                    $"/api/channel-bindings/{binding.GetProperty("id").GetGuid()}", body);
                // A channel discovered to be text keeps the requirement: on a server channel it is one setting of either format.
                Assert.Equal(HttpStatusCode.OK, update.StatusCode);
                var asText = await Json(update);
                Assert.Equal("text", asText.GetProperty("channelMode").GetString());
                Assert.True(asText.GetProperty("requireAgentName").GetBoolean());
                body["nativeConversationId"] = "discovered-text";
                using var textCreate = await fixture.Client.PostAsJsonAsync("/api/channel-bindings", body);
                Assert.Equal(HttpStatusCode.Created, textCreate.StatusCode);
                Assert.True((await Json(textCreate)).GetProperty("requireAgentName").GetBoolean());
                Assert.NotEqual(before, await fixture.Client.GetStringAsync("/api/channel-bindings"));
                Assert.Equal(4, discovery.Calls);
            }, discovery);
        }

        [PostgreSqlFact]
        public async Task VoiceNameSchemaKeepsFalseDefaultAndVoiceOnlyInvariant()
        {
            var baseConnection = PostgreSqlFactAttribute.ConnectionString!;
            var schema = $"voice_name_schema_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(baseConnection))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection);
                await command.ExecuteNonQueryAsync();
            }
            Exception? primary = null;
            try
            {
                var scoped = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = $"{schema},public" };
                var configuration = PostgresTestSupport.Configuration(scoped.ConnectionString,
                    $"voice-name-schema-{Guid.NewGuid():N}", "Voice name schema fixture");
                var owner = await TestDatabase.InitializeAsync(configuration);
                var provider = await new ProviderRegistryStore(configuration).GetDefaultChatAsync(
                    owner.Id, TestContext.Current.CancellationToken);
                Assert.NotNull(provider);
                var voiceId = Guid.NewGuid();
                var textId = Guid.NewGuid();
                await using var connection = new NpgsqlConnection(scoped.ConnectionString);
                await connection.OpenAsync();
                await using (var seed = new NpgsqlCommand("""
                    INSERT INTO agents(id,owner_user_id,name,system_prompt)
                        VALUES(@agent,@owner,'Voice name schema agent','Answer carefully.');
                    INSERT INTO channel_accounts(id,state_namespace,name,type,configuration,
                        authentication_state,enabled)
                        VALUES(@account,@owner,'Schema account','test-managed-channel','{}',
                               'not_required',TRUE);
                    INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model)
                        VALUES(@voice_conversation,@owner,@agent,'Schema voice',@provider,@model),
                              (@text_conversation,@owner,@agent,'Schema text',@provider,@model);
                    INSERT INTO channel_bindings(id,owner_user_id,account_id,agent_id,conversation_id,
                        display_name,conversation_kind,native_scope_id,native_conversation_id,channel_mode)
                        VALUES(@voice,@owner,@account,@agent,@voice_conversation,'Schema voice',
                               'group','schema-scope','voice','voice'),
                              (@text,@owner,@account,@agent,@text_conversation,'Schema text',
                               'group','schema-scope','text','text');
                    """, connection))
                {
                    seed.Parameters.AddWithValue("owner", owner.Id);
                    seed.Parameters.AddWithValue("agent", Guid.NewGuid());
                    seed.Parameters.AddWithValue("account", Guid.NewGuid());
                    seed.Parameters.AddWithValue("voice_conversation", Guid.NewGuid());
                    seed.Parameters.AddWithValue("text_conversation", Guid.NewGuid());
                    seed.Parameters.AddWithValue("voice", voiceId);
                    seed.Parameters.AddWithValue("text", textId);
                    seed.Parameters.AddWithValue("provider", provider.Id);
                    seed.Parameters.AddWithValue("model", provider.Model);
                    await seed.ExecuteNonQueryAsync();
                }
                await AssertVoiceNameColumnAsync(connection);
                Assert.False(await ReadStoredVoiceNameAsync(connection, voiceId));
                Assert.False(await ReadStoredVoiceNameAsync(connection, textId));
                await using (var enable = new NpgsqlCommand(
                    "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@id", connection))
                {
                    enable.Parameters.AddWithValue("id", voiceId);
                    Assert.Equal(1, await enable.ExecuteNonQueryAsync());
                }
                await TestDatabase.InitializeAsync(configuration);
                await TestDatabase.InitializeAsync(configuration);
                Assert.True(await ReadStoredVoiceNameAsync(connection, voiceId));
                // Schema 17: a group text binding may have it; a direct one may not.
                await using (var text = new NpgsqlCommand(
                    "UPDATE channel_bindings SET require_agent_name=TRUE WHERE id=@id", connection))
                {
                    text.Parameters.AddWithValue("id", textId);
                    Assert.Equal(1, await text.ExecuteNonQueryAsync());
                }
                await using (var invalid = new NpgsqlCommand(
                    "UPDATE channel_bindings SET conversation_kind='direct', native_scope_id=NULL WHERE id=@id", connection))
                {
                    invalid.Parameters.AddWithValue("id", textId);
                    var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
                    Assert.Equal("channel_bindings_require_agent_name_group_check", error.ConstraintName);
                }
                await using (var invalid = new NpgsqlCommand(
                    "UPDATE channel_bindings SET require_agent_name=NULL WHERE id=@id", connection))
                {
                    invalid.Parameters.AddWithValue("id", voiceId);
                    var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                    Assert.Equal(PostgresErrorCodes.NotNullViolation, error.SqlState);
                }
            }
            catch (Exception exception)
            {
                primary = exception;
                throw;
            }
            finally
            {
                try
                {
                    await using var connection = new NpgsqlConnection(baseConnection);
                    await connection.OpenAsync();
                    await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
                    await drop.ExecuteNonQueryAsync();
                }
                catch (Exception cleanup) when (primary is not null)
                {
                    throw new AggregateException("Voice name schema test and cleanup both failed.", primary, cleanup);
                }
            }
        }
    }
}
