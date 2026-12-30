using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{
    private static async Task<Guid> CreateAgent(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/agents", new { name, systemPrompt = "Answer only admitted channel users." });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentResponse>())!.Id;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>());

    private static async Task AssertConversationExists(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid agentId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM conversations
            WHERE id = @id AND owner_user_id = @owner AND agent_id = @agent;
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("agent", agentId);
        Assert.Equal(1L, await command.ExecuteScalarAsync());
    }

    private static async Task<string?> ConversationTitle(
        string connectionString,
        Guid ownerId,
        Guid conversationId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT title FROM conversations
            WHERE id = @id AND owner_user_id = @owner;
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerId);
        return (string?)await command.ExecuteScalarAsync();
    }

    private static async Task AssertConversationSelection(
        string connectionString,
        Guid ownerId,
        Guid conversationId,
        Guid providerId,
        string model,
        string? reasoningEffort,
        int? subagentNumber = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT provider_id, selected_model, reasoning_effort, subagent_number
            FROM conversations
            WHERE id = @id AND owner_user_id = @owner;
            """, connection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner", ownerId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(providerId, reader.GetGuid(0));
        Assert.Equal(model, reader.GetString(1));
        Assert.Equal(reasoningEffort,
            reader.IsDBNull(2) ? null : reader.GetString(2));
        // A number set for the conversation goes with it to the binding's next one.
        if (subagentNumber is not null) Assert.Equal(subagentNumber, reader.GetInt16(3));
    }

    private static async Task<Guid> InsertQueuedRun(
        string connectionString,
        Guid ownerId,
        Guid conversationId)
    {
        var runId = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (id, owner_user_id, conversation_id, status)
            VALUES (@id, @owner, @conversation, 'queued');
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await command.ExecuteNonQueryAsync();
        return runId;
    }

    private static async Task DeleteRun(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "DELETE FROM runs WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", runId);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ModelCatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath.EndsWith(
                "/v1/models", StringComparison.Ordinal)
                ? "{\"data\":[{\"id\":\"test-model\",\"n_ctx\":8192},{\"id\":\"alternate-model\",\"n_ctx\":8192}]}"
                : "{\"n_ctx\":8192}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task ExecuteBindingSqlAsync(string connectionString, string sql, Guid bindingId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", bindingId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertBindingRowsFreeAsync(string connectionString, Guid bindingId, Guid accountId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT b.id FROM channel_bindings b
            INNER JOIN channel_accounts a ON a.id=b.account_id
            WHERE b.id=@binding AND a.id=@account
            FOR UPDATE OF b, a NOWAIT;
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("account", accountId);
        Assert.Equal(bindingId, await command.ExecuteScalarAsync());
    }

    private sealed class TestChannelPlugin :
        IChannelPlugin,
        IChannelAuthenticationCapability,
        IChannelInboundTextCapability,
        IChannelInboundGroupMessagesCapability,
        IChannelInboundThreadsCapability,
        IChannelVoiceControlCapability
    {
        internal const string Type = "test-managed-channel";
        private readonly ConcurrentDictionary<Guid, string> _credentials = new();
        private readonly ConcurrentDictionary<Guid, byte> _cleared = new();
        private readonly ConcurrentDictionary<Guid, ChannelVoiceSession> _voice = new();
        internal bool FailClear { get; set; }
        internal Func<Task>? DuringVoiceLeave { get; set; }

        public ChannelPluginDescriptor Descriptor { get; } = new(
            Type,
            "Test managed channel",
            ChannelCapabilities.Authentication |
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundGroupMessages |
            ChannelCapabilities.InboundThreads |
            ChannelCapabilities.VoiceControl,
            [
                new("endpoint", "Endpoint", ChannelConfigurationFieldType.HttpUrl,
                    Required: true, MaximumLength: 2_048),
                new("token", "Bot token", ChannelConfigurationFieldType.Secret,
                    Required: true, MaximumLength: 4_096)
            ],
            ChannelBindingPresentationDescriptor.Generic with
            {
                Group = ChannelBindingPresentationDescriptor.Generic.Group! with
                {
                    ThreadId = new("Native thread ID", "The exact provider thread ID.",
                        Required: false),
                    Subconversations = new(
                        "One conversation per child", "Dynamically route child conversations.")
                }
            });

        public Task<ChannelAuthenticationStatus> GetAuthenticationStatusAsync(
            ChannelAccountContext account,
            CancellationToken cancellationToken) => Task.FromResult(
                new ChannelAuthenticationStatus(
                    _credentials.ContainsKey(account.Id),
                    _credentials.ContainsKey(account.Id) ? "test-bot" : null));

        public Task<ChannelAuthenticationStatus> ConfigureAuthenticationAsync(
            ChannelAccountContext account,
            IReadOnlyDictionary<string, string> credentials,
            CancellationToken cancellationToken)
        {
            Assert.Contains(account.Configuration.GetProperty("endpoint").GetString(),
                new[] { "https://channels.example/api/", "https://channels.example/v2/" });
            if (credentials["token"] == "rejected-token")
                return Task.FromResult(new ChannelAuthenticationStatus(false));
            Assert.Equal("opaque-test-token", credentials["token"]);
            _credentials[account.Id] = credentials["token"];
            return Task.FromResult(new ChannelAuthenticationStatus(true, "test-bot"));
        }

        public Task ClearAuthenticationAsync(
            ChannelAccountContext account,
            CancellationToken cancellationToken)
        {
            if (FailClear)
                throw new ChannelAuthenticationUnavailableException(
                    "Simulated credential-store outage.");
            _credentials.TryRemove(account.Id, out _);
            _cleared[account.Id] = 0;
            return Task.CompletedTask;
        }

        internal bool WasCleared(Guid accountId) => _cleared.ContainsKey(accountId);
        internal bool IsVoiceConnected(Guid accountId) => _voice.ContainsKey(accountId);
        internal ChannelVoiceSession? VoiceSession(Guid accountId) => _voice.GetValueOrDefault(accountId);
        // Where the bot is natively, with its roster, or in a room no binding chose (as a follow or another client puts it).
        internal void PlaceVoice(Guid accountId, ChannelVoiceSession session) => _voice[accountId] = session;

        public Task<ChannelVoiceSession> ReadVoiceSessionAsync(
            ChannelAccountContext account,
            CancellationToken cancellationToken) => Task.FromResult(
                _voice.TryGetValue(account.Id, out var session)
                    ? session : new ChannelVoiceSession("disconnected"));

        public Task<ChannelVoiceSession> JoinVoiceAsync(
            ChannelAccountContext account,
            ChannelVoiceTarget target,
            CancellationToken cancellationToken)
        {
            var session = new ChannelVoiceSession(
                "connected", target.ScopeId, target.ConversationId, DateTime.UtcNow,
                Array.Empty<ChannelVoiceParticipant>(), MediaState: "unavailable");
            _voice[account.Id] = session;
            return Task.FromResult(session);
        }

        // As the bridge does: the room check and the leave are one step, after whatever the hook did meanwhile.
        public async Task<ChannelVoiceLeave> LeaveVoiceAsync(
            ChannelAccountContext account,
            ChannelVoiceTarget room,
            CancellationToken cancellationToken)
        {
            if (DuringVoiceLeave is { } during) await during();
            if (_voice.TryGetValue(account.Id, out var session)
                && (session.ScopeId != room.ScopeId || session.ConversationId != room.ConversationId))
                return new(false, session);
            var left = _voice.TryRemove(account.Id, out _);
            return new(left, new ChannelVoiceSession("disconnected"));
        }
    }

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelManagementPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task AccountsBindingsAndAllowedUsersEnforceExactOwnerScopedRouting()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var ownerConfiguration = PostgresTestSupport.Configuration(
                connectionString, $"channels-owner-{Guid.NewGuid():N}", "Channels Owner");
            var owner = await TestDatabase.InitializeAsync(ownerConfiguration);
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"channels-other-{Guid.NewGuid():N}", "Channels Other"));
            var plugin = new TestChannelPlugin();

            try
            {
                var modelCatalog = new ModelCatalogHandler();
                await using var factory = new DatabaseApplicationFactory(
                    connectionString, owner,
                    configureServices: services =>
                    {
                        services.AddSingleton<IChannelPlugin>(plugin);
                        services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                            .ConfigurePrimaryHttpMessageHandler(() => modelCatalog);
                    });
                using var client = factory.CreateClient();
                var provider = await new ProviderRegistryStore(ownerConfiguration)
                    .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
                Assert.NotNull(provider);

                using var createAccount = await client.PostAsJsonAsync(
                    "/api/channel-accounts", new
                    {
                        name = "Community bot",
                        type = TestChannelPlugin.Type,
                        configuration = new { endpoint = "https://channels.example/api/" }
                    });
                Assert.Equal(HttpStatusCode.Created, createAccount.StatusCode);
                var account = await Json(createAccount);
                var accountId = account.GetProperty("id").GetGuid();
                Assert.Equal("unconfigured",
                    account.GetProperty("authenticationState").GetString());
                Assert.False(account.GetProperty("enabled").GetBoolean());
                Assert.False(account.GetProperty("configuration").TryGetProperty("token", out _));

                using var prematureEnable = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}", new
                    {
                        name = "Community bot",
                        configuration = new { endpoint = "https://channels.example/api/" },
                        enabled = true,
                        expectedRevision = account.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.Conflict, prematureEnable.StatusCode);

                using var rejectedAuthentication = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/authentication", new
                    {
                        credentials = new { token = "rejected-token" }
                    });
                Assert.Equal(HttpStatusCode.BadRequest, rejectedAuthentication.StatusCode);
                var afterRejection = Assert.Single(
                    (await client.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts"))!,
                    item => item.GetProperty("id").GetGuid() == accountId);
                Assert.Equal("invalid",
                    afterRejection.GetProperty("authenticationState").GetString());
                Assert.False(afterRejection.GetProperty("enabled").GetBoolean());

                using var authenticate = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/authentication", new
                    {
                        credentials = new { token = "opaque-test-token" }
                    });
                Assert.Equal(HttpStatusCode.OK, authenticate.StatusCode);
                Assert.Equal("no-store", authenticate.Headers.CacheControl?.ToString());
                var authenticationText = await authenticate.Content.ReadAsStringAsync();
                Assert.DoesNotContain("opaque-test-token", authenticationText,
                    StringComparison.Ordinal);
                var authentication = JsonDocument.Parse(authenticationText).RootElement.Clone();
                Assert.True(authentication.GetProperty("authenticated").GetBoolean());

                using var changeConfiguration = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}", new
                    {
                        name = "Community bot",
                        configuration = new { endpoint = "https://channels.example/v2/" },
                        enabled = false,
                        expectedRevision = authentication.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.OK, changeConfiguration.StatusCode);
                var changedAccount = await Json(changeConfiguration);
                Assert.Equal("unconfigured",
                    changedAccount.GetProperty("authenticationState").GetString());
                Assert.False(changedAccount.GetProperty("enabled").GetBoolean());
                Assert.True(plugin.WasCleared(accountId));

                using var reauthenticate = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/authentication", new
                    {
                        credentials = new { token = "opaque-test-token" }
                    });
                Assert.Equal(HttpStatusCode.OK, reauthenticate.StatusCode);
                var reauthentication = await Json(reauthenticate);
                var authenticatedRevision = reauthentication.GetProperty("revision").GetInt64();
                using var enable = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}", new
                    {
                        name = "Community bot",
                        configuration = new { endpoint = "https://channels.example/v2/" },
                        enabled = true,
                        expectedRevision = authenticatedRevision
                    });
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
                using var rejectEnabledCredentialReplacement = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/authentication", new
                    {
                        credentials = new { token = "opaque-test-token" }
                    });
                Assert.Equal(HttpStatusCode.Conflict,
                    rejectEnabledCredentialReplacement.StatusCode);

                var firstAgent = await CreateAgent(client, "Channel helper one");
                var secondAgent = await CreateAgent(client, "Channel helper two");
                using var createBinding = await client.PostAsJsonAsync(
                    "/api/channel-bindings", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Guild / support / triage",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = provider.Model,
                        reasoningEffort = (string?)null,
                        showThinking = false,
                        showTokenUsage = true,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "user-7", displayName = "Allowed user", enabled = true },
                            new { nativeUserId = "user-disabled", displayName = "Disabled user", enabled = false }
                        }
                    });
                Assert.Equal(HttpStatusCode.Created, createBinding.StatusCode);
                var binding = await Json(createBinding);
                var bindingId = binding.GetProperty("id").GetGuid();
                var firstConversation = binding.GetProperty("conversationId").GetGuid();
                Assert.Equal(2, binding.GetProperty("allowedUsers").GetArrayLength());
                Assert.Equal(provider.Id, binding.GetProperty("providerId").GetGuid());
                Assert.Equal(provider.Name, binding.GetProperty("providerName").GetString());
                Assert.Equal(provider.Model, binding.GetProperty("selectedModel").GetString());
                Assert.Equal(JsonValueKind.Null,
                    binding.GetProperty("reasoningEffort").ValueKind);
                Assert.Equal("text", binding.GetProperty("channelMode").GetString());
                Assert.False(binding.GetProperty("showThinking").GetBoolean());
                Assert.True(binding.GetProperty("showTokenUsage").GetBoolean());
                Assert.StartsWith("Guild / support / triage · ",
                    await ConversationTitle(connectionString, owner.Id, firstConversation));

                var router = factory.Services.GetRequiredService<ChannelSubconversationRouter>();
                // A receipt as admission would have written it: the address's current route and connection generation.
                async Task<ChannelRoutePreparation> PrepareRouteAsync(
                    ChannelNativeAddress address, string nativeUserId,
                    Guid? ownerId = null, Guid? routeAccountId = null)
                {
                    var normalized = ChannelManagementValidation.ValidateNativeAddress(address);
                    await using var generations = new NpgsqlConnection(connectionString);
                    await generations.OpenAsync();
                    var route = await ChannelRouteAdmission.ResolveAsync(generations, null, accountId, normalized, CancellationToken.None);
                    await using var generation = new NpgsqlCommand("SELECT connection_generation FROM channel_accounts WHERE id=@id", generations);
                    generation.Parameters.AddWithValue("id", accountId);
                    return await router.EnsureAsync(new ChannelInboundReceipt(
                        Guid.NewGuid(), ownerId ?? owner.Id, routeAccountId ?? accountId,
                        "message:route-fixture", "message", "group",
                        normalized,
                        ChannelManagementValidation.ValidateNativeIdentifier(nativeUserId, "Native user ID"),
                        null, "route-fixture", null, "Routing fixture", DateTime.UtcNow,
                        "text", null, [], [], 1, 0, BindingId: route?.BindingId, RouteGeneration: route?.Generation,
                        ConnectionGeneration: (long?)await generation.ExecuteScalarAsync()), CancellationToken.None);
                }

                var allowed = await PrepareRouteAsync(
                    new("guild-1", "channel-9", "thread-4"), "user-7");
                Assert.Equal(ChannelRoutePreparationStatus.Ready, allowed.Status);
                Assert.Equal(firstAgent, allowed.AgentId);
                Assert.Equal(firstConversation, allowed.ConversationId);
                Assert.Equal(allowed, await PrepareRouteAsync(
                    new(" guild-1 ", " channel-9 ", " thread-4 "), " user-7 "));
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", "thread-4"),
                        "user-7", ownerId: other.Id)).Status);
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", "thread-4"),
                        "user-7", routeAccountId: Guid.NewGuid())).Status);
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", "thread-4"), "stranger")).Status);
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", "thread-4"), "user-disabled")).Status);
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", null), "user-7")).Status);

                var conversationControl = factory.Services
                    .GetRequiredService<IChannelConversationControl>();
                var deniedRotation = await conversationControl.StartFreshFromChannelAsync(
                    new(owner.Id, accountId, new("guild-1", "channel-9", "thread-4"),
                        "stranger", "message:denied"), CancellationToken.None);
                Assert.Equal(ChannelConversationRotationStatus.DeniedOrNotFound,
                    deniedRotation.Status);

                var concurrentRotations = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                    conversationControl.StartFreshFromChannelAsync(
                        new(owner.Id, accountId, new("guild-1", "channel-9", "thread-4"),
                            "user-7", "message:new-1"), CancellationToken.None)));
                var channelRotation = Assert.Single(concurrentRotations,
                    outcome => outcome.Status == ChannelConversationRotationStatus.Started);
                var concurrentReplay = Assert.Single(concurrentRotations,
                    outcome => outcome.Status == ChannelConversationRotationStatus.Replayed);
                Assert.Equal(ChannelConversationRotationStatus.Started, channelRotation.Status);
                var channelConversation = channelRotation.Rotation!.ConversationId;
                Assert.Equal(firstConversation,
                    channelRotation.Rotation.PreviousConversationId);
                Assert.NotEqual(firstConversation, channelConversation);
                Assert.Equal(channelConversation, (await PrepareRouteAsync(
                    new("guild-1", "channel-9", "thread-4"), "user-7")).ConversationId);
                Assert.Equal(channelConversation,
                    concurrentReplay.Rotation!.ConversationId);
                await AssertConversationSelection(
                    connectionString, owner.Id, channelConversation,
                    provider.Id, provider.Model, null);

                var replayedChannelRotation = await conversationControl
                    .StartFreshFromChannelAsync(
                        new(owner.Id, accountId, new("guild-1", "channel-9", "thread-4"),
                            "user-7", "message:new-1"), CancellationToken.None);
                Assert.Equal(ChannelConversationRotationStatus.Replayed,
                    replayedChannelRotation.Status);
                Assert.Equal(channelConversation,
                    replayedChannelRotation.Rotation!.ConversationId);

                using var rejectBoundDeletion = await client.DeleteAsync(
                    $"/api/conversations/{channelConversation}");
                Assert.Equal(HttpStatusCode.Conflict, rejectBoundDeletion.StatusCode);

                var busyRun = await InsertQueuedRun(
                    connectionString, owner.Id, channelConversation);
                using var rejectBusyRotation = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}/conversation", new
                    {
                        requestId = "management:busy",
                        expectedRevision = channelRotation.Rotation.BindingRevision
                    });
                Assert.Equal(HttpStatusCode.Conflict, rejectBusyRotation.StatusCode);
                await DeleteRun(connectionString, busyRun);

                using var changeSourceSelection = await client.PutAsJsonAsync(
                    $"/api/conversations/{channelConversation}/provider-selection", new
                    {
                        providerId = provider.Id,
                        model = "alternate-model",
                        reasoningEffort = (string?)null
                    });
                Assert.Equal(HttpStatusCode.OK, changeSourceSelection.StatusCode);
                using var changeSubagents = await client.PutAsJsonAsync(
                    $"/api/conversations/{channelConversation}/subagent-number", new { number = 2 });
                Assert.Equal(HttpStatusCode.NoContent, changeSubagents.StatusCode);

                const string managementRequestId = "management:new-1";
                using var managementRotationResponse = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}/conversation", new
                    {
                        requestId = managementRequestId,
                        expectedRevision = channelRotation.Rotation.BindingRevision
                    });
                Assert.Equal(HttpStatusCode.OK, managementRotationResponse.StatusCode);
                var managementRotation = await Json(managementRotationResponse);
                var managedConversation = managementRotation
                    .GetProperty("conversationId").GetGuid();
                Assert.Equal(channelConversation, managementRotation
                    .GetProperty("previousConversationId").GetGuid());
                Assert.False(managementRotation.GetProperty("replayed").GetBoolean());
                var managedRevision = managementRotation
                    .GetProperty("bindingRevision").GetInt64();
                await AssertConversationSelection(
                    connectionString, owner.Id, managedConversation,
                    provider.Id, "alternate-model", null, subagentNumber: 2);

                // HTTP retries retain the original optimistic revision and must not create
                // another conversation.
                using var replayManagementResponse = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}/conversation", new
                    {
                        requestId = managementRequestId,
                        expectedRevision = channelRotation.Rotation.BindingRevision
                    });
                Assert.Equal(HttpStatusCode.OK, replayManagementResponse.StatusCode);
                var replayManagement = await Json(replayManagementResponse);
                Assert.True(replayManagement.GetProperty("replayed").GetBoolean());
                Assert.Equal(managedConversation,
                    replayManagement.GetProperty("conversationId").GetGuid());
                using var rejectRequestIdReuse = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}/conversation", new
                    {
                        requestId = managementRequestId,
                        expectedRevision = managedRevision
                    });
                Assert.Equal(HttpStatusCode.Conflict, rejectRequestIdReuse.StatusCode);
                await AssertConversationExists(
                    connectionString, owner.Id, firstConversation, firstAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, channelConversation, firstAgent);

                using var renameBinding = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Guild / support / renamed",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = provider.Model,
                        reasoningEffort = (string?)null,
                        showThinking = true,
                        showTokenUsage = false,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "user-7", displayName = "Allowed user", enabled = true },
                            new { nativeUserId = "user-disabled", displayName = "Disabled user", enabled = false }
                        },
                        expectedRevision = managedRevision
                    });
                Assert.Equal(HttpStatusCode.OK, renameBinding.StatusCode);
                var renamedBinding = await Json(renameBinding);
                Assert.StartsWith("Guild / support / renamed · ",
                    await ConversationTitle(connectionString, owner.Id, managedConversation));
                Assert.Equal(provider.Model,
                    renamedBinding.GetProperty("selectedModel").GetString());
                Assert.True(renamedBinding.GetProperty("showThinking").GetBoolean());
                Assert.False(renamedBinding.GetProperty("showTokenUsage").GetBoolean());
                await AssertConversationSelection(
                    connectionString, owner.Id, managedConversation,
                    provider.Id, provider.Model, null);

                using var duplicate = await client.PostAsJsonAsync(
                    "/api/channel-bindings", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Duplicate label",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = "alternate-model",
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = Array.Empty<object>()
                    });
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

                var reassignBusyRun = await InsertQueuedRun(
                    connectionString, owner.Id, managedConversation);
                using var rejectBusySelectionChange = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Guild / support / renamed",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = "alternate-model",
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "user-7", displayName = "Allowed user", enabled = true }
                        },
                        expectedRevision = renamedBinding.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.Conflict,
                    rejectBusySelectionChange.StatusCode);
                using var rejectBusyReassign = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}", new
                    {
                        accountId,
                        agentId = secondAgent,
                        displayName = "Guild / support / renamed",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = "alternate-model",
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "user-7", displayName = "Allowed user", enabled = true }
                        },
                        expectedRevision = renamedBinding.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.Conflict, rejectBusyReassign.StatusCode);
                await DeleteRun(connectionString, reassignBusyRun);

                using var successfulReassign = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{bindingId}", new
                    {
                        accountId,
                        agentId = secondAgent,
                        displayName = "Guild / support / renamed",
                        conversationKind = "group",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "channel-9",
                        nativeThreadId = "thread-4",
                        providerId = provider.Id,
                        model = "alternate-model",
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "user-7", displayName = "Allowed user", enabled = true }
                        },
                        expectedRevision = renamedBinding.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.OK, successfulReassign.StatusCode);
                var reassigned = await Json(successfulReassign);
                Assert.True(reassigned.GetProperty("showThinking").GetBoolean());
                Assert.False(reassigned.GetProperty("showTokenUsage").GetBoolean());
                var secondConversation = reassigned.GetProperty("conversationId").GetGuid();
                Assert.NotEqual(firstConversation, secondConversation);
                await AssertConversationSelection(
                    connectionString, owner.Id, secondConversation,
                    provider.Id, "alternate-model", null);
                Assert.Equal(secondAgent, (await PrepareRouteAsync(
                    new("guild-1", "channel-9", "thread-4"), "user-7")).AgentId);
                await AssertConversationExists(
                    connectionString, owner.Id, managedConversation, firstAgent);

                await using (var otherFactory = new DatabaseApplicationFactory(
                    connectionString, other,
                    configureServices: services =>
                        services.AddSingleton<IChannelPlugin>(plugin)))
                using (var otherClient = otherFactory.CreateClient())
                {
                    var otherAccounts = await otherClient.GetFromJsonAsync<JsonElement[]>(
                        "/api/channel-accounts");
                    var otherBindings = await otherClient.GetFromJsonAsync<JsonElement[]>(
                        "/api/channel-bindings");
                    // The connection is shared configuration; another administrator's bindings are not.
                    var sharedAccount = Assert.Single(otherAccounts!, item => item.GetProperty("id").GetGuid() == accountId);
                    Assert.Equal(0, sharedAccount.GetProperty("bindingCount").GetInt32());
                    Assert.DoesNotContain(otherBindings!, item => item.GetProperty("accountId").GetGuid() == accountId);
                    using var otherDelete = await otherClient.DeleteAsync(
                        $"/api/channel-bindings/{bindingId}");
                    Assert.Equal(HttpStatusCode.NotFound, otherDelete.StatusCode);
                    using var otherRotation = await otherClient.PostAsJsonAsync(
                        $"/api/channel-bindings/{bindingId}/conversation", new
                        {
                            requestId = "other-owner",
                            expectedRevision = reassigned.GetProperty("revision").GetInt64()
                        });
                    Assert.Equal(HttpStatusCode.NotFound, otherRotation.StatusCode);
                }

                using var deleteBinding = await client.DeleteAsync(
                    $"/api/channel-bindings/{bindingId}");
                Assert.Equal(HttpStatusCode.NoContent, deleteBinding.StatusCode);
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "channel-9", "thread-4"), "user-7")).Status);
                await AssertConversationExists(
                    connectionString, owner.Id, secondConversation, secondAgent);

                using var createForumBinding = await client.PostAsJsonAsync(
                    "/api/channel-bindings", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Guild / forum",
                        conversationKind = "group",
                        routingMode = "subconversation",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "forum-1",
                        nativeThreadId = (string?)null,
                        providerId = provider.Id,
                        model = provider.Model,
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "forum-user", displayName = "Forum user", enabled = true }
                        }
                    });
                Assert.Equal(HttpStatusCode.Created, createForumBinding.StatusCode);
                var forumBinding = await Json(createForumBinding);
                var forumBindingId = forumBinding.GetProperty("id").GetGuid();
                var forumTemplate = forumBinding.GetProperty("conversationId").GetGuid();
                Assert.Equal("subconversation",
                    forumBinding.GetProperty("routingMode").GetString());
                using var ambiguousForumRotation = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{forumBindingId}/conversation", new
                    {
                        requestId = "management:forum",
                        expectedRevision = forumBinding.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.Conflict, ambiguousForumRotation.StatusCode);

                using var createVoiceBinding = await client.PostAsJsonAsync(
                    "/api/channel-bindings", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Guild / voice",
                        conversationKind = "group",
                        channelMode = "voice",
                        routingMode = "single",
                        nativeScopeId = "guild-1",
                        nativeConversationId = "voice-1",
                        nativeThreadId = (string?)null,
                        providerId = provider.Id,
                        model = provider.Model,
                        reasoningEffort = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "voice-user", displayName = "Future speaker", enabled = true }
                        }
                    });
                Assert.Equal(HttpStatusCode.Created, createVoiceBinding.StatusCode);
                var voiceBinding = await Json(createVoiceBinding);
                var voiceBindingId = voiceBinding.GetProperty("id").GetGuid();
                Assert.Equal("voice", voiceBinding.GetProperty("channelMode").GetString());
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new("guild-1", "voice-1", null), "voice-user")).Status);
                var disconnectedVoice = await client.GetFromJsonAsync<JsonElement>(
                    $"/api/channel-bindings/{voiceBindingId}/voice");
                Assert.Equal("disconnected",
                    disconnectedVoice.GetProperty("status").GetString());
                using var joinVoice = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.OK, joinVoice.StatusCode);
                var joinedVoice = await Json(joinVoice);
                Assert.Equal("connected", joinedVoice.GetProperty("status").GetString());
                Assert.Equal("guild-1", joinedVoice.GetProperty("scopeId").GetString());
                Assert.Equal("voice-1", joinedVoice.GetProperty("conversationId").GetString());
                Assert.False(joinedVoice.GetProperty("mediaReady").GetBoolean());
                Assert.Equal("unavailable",
                    joinedVoice.GetProperty("mediaState").GetString());
                using var leaveVoice = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/leave", null);
                Assert.Equal(HttpStatusCode.OK, leaveVoice.StatusCode);
                Assert.Equal("disconnected",
                    (await Json(leaveVoice)).GetProperty("status").GetString());
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var unavailable = new NpgsqlCommand("""
                        UPDATE channel_bindings
                        SET native_conversation_available=FALSE
                        WHERE id=@id;
                        """, connection);
                    unavailable.Parameters.AddWithValue("id", voiceBindingId);
                    Assert.Equal(1, await unavailable.ExecuteNonQueryAsync());
                }
                using var unavailableJoin = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.Conflict, unavailableJoin.StatusCode);
                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var available = new NpgsqlCommand("""
                        UPDATE channel_bindings
                        SET native_conversation_available=TRUE
                        WHERE id=@id;
                        """, connection);
                    available.Parameters.AddWithValue("id", voiceBindingId);
                    Assert.Equal(1, await available.ExecuteNonQueryAsync());
                }
                using var rejoinVoice = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.OK, rejoinVoice.StatusCode);
                Assert.True(plugin.IsVoiceConnected(accountId));
                object MoveVoiceRequest() => new
                {
                    accountId,
                    agentId = firstAgent,
                    displayName = "Guild / moved voice",
                    conversationKind = "group",
                    channelMode = "voice",
                    routingMode = "single",
                    nativeScopeId = "guild-1",
                    nativeConversationId = "voice-2",
                    nativeThreadId = (string?)null,
                    providerId = provider.Id,
                    model = provider.Model,
                    reasoningEffort = (string?)null,
                    enabled = true,
                    expectedRevision = voiceBinding.GetProperty("revision").GetInt64(),
                    allowedUsers = new[]
                    {
                        new { nativeUserId = "voice-user", displayName = "Future speaker", enabled = true }
                    }
                };
                // A change while the session is being left refuses the update; the binding stays as it was.
                plugin.DuringVoiceLeave = () => ExecuteBindingSqlAsync(connectionString,
                    "UPDATE channel_bindings SET revision=revision+1 WHERE id=@id", voiceBindingId);
                using var racedMove = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{voiceBindingId}", MoveVoiceRequest());
                Assert.Equal(HttpStatusCode.Conflict, racedMove.StatusCode);
                await ExecuteBindingSqlAsync(connectionString,
                    "UPDATE channel_bindings SET revision=revision-1 WHERE id=@id AND native_conversation_id='voice-1'", voiceBindingId);
                using var rejoinAfterRace = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal("voice-1",
                    (await Json(rejoinAfterRace)).GetProperty("conversationId").GetString());

                // The bridge wait holds no row: another transaction can lock the binding and its account.
                plugin.DuringVoiceLeave = () => AssertBindingRowsFreeAsync(connectionString, voiceBindingId, accountId);
                using var moveVoice = await client.PutAsJsonAsync(
                    $"/api/channel-bindings/{voiceBindingId}", MoveVoiceRequest());
                Assert.Equal(HttpStatusCode.OK, moveVoice.StatusCode);
                Assert.False(plugin.IsVoiceConnected(accountId));
                using var joinMovedVoice = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.OK, joinMovedVoice.StatusCode);
                Assert.Equal("voice-2",
                    (await Json(joinMovedVoice)).GetProperty("conversationId").GetString());
                // A voice binding's conversation is started fresh from management like a text channel's (nobody can
                // say /new in a call); the bot stays in the room and the earlier transcript is kept.
                var movedVoice = await Json(moveVoice);
                using var freshVoice = await client.PostAsJsonAsync(
                    $"/api/channel-bindings/{voiceBindingId}/conversation", new
                    {
                        requestId = "management:voice-fresh",
                        expectedRevision = movedVoice.GetProperty("revision").GetInt64()
                    });
                Assert.True(freshVoice.IsSuccessStatusCode, freshVoice.StatusCode.ToString());
                var freshVoiceRotation = await Json(freshVoice);
                Assert.Equal(movedVoice.GetProperty("conversationId").GetGuid(),
                    freshVoiceRotation.GetProperty("previousConversationId").GetGuid());
                Assert.NotEqual(movedVoice.GetProperty("conversationId").GetGuid(),
                    freshVoiceRotation.GetProperty("conversationId").GetGuid());
                Assert.True(plugin.IsVoiceConnected(accountId));
                // Deleting revalidates the channel it left: a binding moved meanwhile survives.
                plugin.DuringVoiceLeave = () => ExecuteBindingSqlAsync(connectionString,
                    "UPDATE channel_bindings SET native_conversation_id='voice-3' WHERE id=@id", voiceBindingId);
                using var racedDelete = await client.DeleteAsync(
                    $"/api/channel-bindings/{voiceBindingId}");
                Assert.Equal(HttpStatusCode.Conflict, racedDelete.StatusCode);
                await ExecuteBindingSqlAsync(connectionString,
                    "UPDATE channel_bindings SET native_conversation_id='voice-2' WHERE id=@id", voiceBindingId);
                await ExecuteBindingSqlAsync(connectionString,
                    "UPDATE channel_bindings SET native_scope_available=TRUE, native_conversation_available=TRUE, native_subconversation_available=TRUE, native_type_matches=TRUE WHERE id=@id", voiceBindingId);
                using var rejoinBeforeDelete = await client.PostAsync(
                    $"/api/channel-bindings/{voiceBindingId}/voice/join", null);
                Assert.Equal(HttpStatusCode.OK, rejoinBeforeDelete.StatusCode);
                plugin.DuringVoiceLeave = () => AssertBindingRowsFreeAsync(connectionString, voiceBindingId, accountId);
                using var deleteVoice = await client.DeleteAsync(
                    $"/api/channel-bindings/{voiceBindingId}");
                Assert.Equal(HttpStatusCode.NoContent, deleteVoice.StatusCode);
                Assert.False(plugin.IsVoiceConnected(accountId));
                plugin.DuringVoiceLeave = null;

                using var createUnscopedBinding = await client.PostAsJsonAsync(
                    "/api/channel-bindings", new
                    {
                        accountId,
                        agentId = firstAgent,
                        displayName = "Unscoped room",
                        conversationKind = "group",
                        nativeScopeId = (string?)null,
                        nativeConversationId = "room-without-scope",
                        nativeThreadId = (string?)null,
                        enabled = true,
                        allowedUsers = new[]
                        {
                            new { nativeUserId = "unscoped-user", displayName = (string?)null, enabled = true }
                        }
                    });
                Assert.Equal(HttpStatusCode.Created, createUnscopedBinding.StatusCode);
                var unscopedBinding = await Json(createUnscopedBinding);
                var unscopedConversation = unscopedBinding
                    .GetProperty("conversationId").GetGuid();
                Assert.Equal(ChannelRoutePreparationStatus.Ready,
                    (await PrepareRouteAsync(new(null, "room-without-scope", null), "unscoped-user")).Status);

                plugin.FailClear = true;
                using var failedClear = await client.DeleteAsync(
                    $"/api/channel-accounts/{accountId}/authentication");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedClear.StatusCode);
                var failedClosedAccount = Assert.Single(
                    (await client.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts"))!,
                    item => item.GetProperty("id").GetGuid() == accountId);
                Assert.False(failedClosedAccount.GetProperty("enabled").GetBoolean());
                Assert.Equal("unconfigured",
                    failedClosedAccount.GetProperty("authenticationState").GetString());
                plugin.FailClear = false;

                using var deleteAccount = await client.DeleteAsync(
                    $"/api/channel-accounts/{accountId}");
                Assert.Equal(HttpStatusCode.NoContent, deleteAccount.StatusCode);
                Assert.True(plugin.WasCleared(accountId));
                Assert.Equal(ChannelRoutePreparationStatus.DeniedOrNotFound,
                    (await PrepareRouteAsync(new(null, "room-without-scope", null), "unscoped-user")).Status);
                await AssertConversationExists(
                    connectionString, owner.Id, firstConversation, firstAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, channelConversation, firstAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, managedConversation, firstAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, secondConversation, secondAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, unscopedConversation, firstAgent);
                await AssertConversationExists(
                    connectionString, owner.Id, forumTemplate, firstAgent);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
            }
        }

        [PostgreSqlFact]
        public async Task CloakVoiceFollowTargetIsAccountScopedAndDoesNotInvalidateAuthentication()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var ownerConfiguration = PostgresTestSupport.Configuration(
                connectionString, $"cloak-follow-{Guid.NewGuid():N}", "Cloak Follow Owner");
            var owner = await TestDatabase.InitializeAsync(ownerConfiguration);
            var other = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"cloak-follow-other-{Guid.NewGuid():N}",
                "Cloak Follow Other"));
            try
            {
                await using var factory = new DatabaseApplicationFactory(
                    connectionString, owner);
                using var client = factory.CreateClient();
                using var create = await client.PostAsJsonAsync("/api/channel-accounts", new
                {
                    name = "Cloak bot",
                    type = "cloak",
                    configuration = new { }
                });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
                var account = await Json(create);
                var accountId = account.GetProperty("id").GetGuid();
                Assert.Equal(JsonValueKind.Null,
                    account.GetProperty("voiceFollowTargetUserId").ValueKind);

                await using (var connection = new NpgsqlConnection(connectionString))
                {
                    await connection.OpenAsync();
                    await using var authenticate = new NpgsqlCommand("""
                        UPDATE channel_accounts
                        SET authentication_state='authenticated',
                            authentication_display_name='Cloak bot', enabled=TRUE
                        WHERE id=@id;
                        """, connection);
                    authenticate.Parameters.AddWithValue("id", accountId);
                    Assert.Equal(1, await authenticate.ExecuteNonQueryAsync());
                }

                using var save = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/voice-follow-target", new
                    {
                        userId = "  cloak-user-id  ",
                        expectedRevision = account.GetProperty("revision").GetInt64()
                    });
                Assert.Equal(HttpStatusCode.OK, save.StatusCode);
                var saved = await Json(save);
                Assert.Equal("cloak-user-id",
                    saved.GetProperty("voiceFollowTargetUserId").GetString());
                Assert.Equal("authenticated",
                    saved.GetProperty("authenticationState").GetString());
                Assert.True(saved.GetProperty("enabled").GetBoolean());
                Assert.Equal(1, saved.GetProperty("revision").GetInt64());

                await using (var otherFactory = new DatabaseApplicationFactory(
                                 connectionString, other))
                using (var otherClient = otherFactory.CreateClient())
                using (var shared = await otherClient.PutAsJsonAsync(
                           $"/api/channel-accounts/{accountId}/voice-follow-target", new
                           { userId = "from-another-administrator", expectedRevision = 0 }))
                    // Another administrator manages the connection too, under the same revision check (spec 10.1).
                    Assert.Equal(HttpStatusCode.Conflict, shared.StatusCode);

                using var stale = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/voice-follow-target", new
                    { userId = "other", expectedRevision = 0 });
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

                var listed = Assert.Single(
                    (await client.GetFromJsonAsync<JsonElement[]>("/api/channel-accounts"))!,
                    item => item.GetProperty("id").GetGuid() == accountId);
                Assert.Equal("cloak-user-id",
                    listed.GetProperty("voiceFollowTargetUserId").GetString());

                using var clear = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/voice-follow-target", new
                    { userId = "", expectedRevision = 1 });
                Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
                Assert.Equal(JsonValueKind.Null,
                    (await Json(clear)).GetProperty("voiceFollowTargetUserId").ValueKind);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
            }
        }
    }
}
