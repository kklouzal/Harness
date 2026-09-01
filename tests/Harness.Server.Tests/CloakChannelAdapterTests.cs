using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakChannelAdapterTests
{
    [Fact]
    public void InboundMapperPreservesCloakTopologyAndRejectsContradictions()
    {
        var group = CloakInboundMapper.Parse(JsonSerializer.SerializeToElement(new
        {
            type = "inbound",
            eventKey = "message:m1",
            kind = "message",
            conversationKind = "group",
            scopeId = "server",
            conversationId = "channel",
            threadId = (string?)null,
            userId = "user",
            userDisplayName = "Person",
            messageId = "m1",
            groupId = "group",
            content = "hello",
            occurredAt = "2026-08-30T12:00:00.000Z"
        }));

        Assert.Equal("message:m1", group.EventKey);
        Assert.Equal("server", group.Address.ScopeId);
        Assert.Equal("channel", group.Address.ConversationId);
        Assert.Equal("group", group.NativeGroupId);
        Assert.Equal(DateTimeKind.Utc, group.OccurredAt!.Value.Kind);

        var contradictory = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m2",
            kind = "message",
            conversationKind = "direct",
            scopeId = "server",
            conversationId = "dm",
            userId = "user",
            messageId = "m2",
            content = "hello"
        });
        Assert.Throws<ChannelProtocolException>(() =>
            CloakInboundMapper.Parse(contradictory));

        var oversizedCommand = JsonSerializer.SerializeToElement(new
        {
            eventKey = "message:m3",
            kind = "model",
            conversationKind = "direct",
            scopeId = (string?)null,
            conversationId = "dm",
            userId = "user",
            messageId = "m3",
            content = new string('x', 501)
        });
        Assert.Throws<ChannelProtocolException>(() =>
            CloakInboundMapper.Parse(oversizedCommand));
    }

    [Fact]
    public void CoreIngressContractRejectsBlankMessagesAndAmbiguousTimes()
    {
        var input = new ChannelInboundEnvelope(
            "message:1", "message", "direct", new(null, "dm", null),
            "user", null, "1", null, "   ", DateTime.UtcNow);
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(input));

        input = input with
        {
            Content = "hello",
            OccurredAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
        };
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelInboundContract.Validate(input));
    }

    [Fact]
    public void CoreIngressContractAcceptsOnlySemanticCommandArguments()
    {
        var command = new ChannelInboundEnvelope(
            "message:command", "status", "direct", new(null, "dm", null),
            "user", null, "command", null, null, DateTime.UtcNow);
        Assert.Equal("status", ChannelInboundContract.Validate(command).Kind);
        Assert.Equal("model-id", ChannelInboundContract.Validate(
            command with { Kind = "model", Content = "model-id" }).Content);
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { Kind = "cancel", Content = "unexpected" }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { Kind = "think", Content = " high " }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(
            command with { Kind = "provider_specific" }));
    }

    [Fact]
    public void VoiceContractNormalizesSafeStateAndRejectsContradictions()
    {
        var joined = ChannelVoiceContract.Validate(new(
            "connected", "server", "voice", DateTime.UtcNow,
            [new("user", false, false, false, false, false)]));
        Assert.Equal("voice", joined.ConversationId);
        Assert.Single(joined.Participants!);
        Assert.Empty(ChannelVoiceContract.Validate(new("disconnected")).Participants!);
        Assert.Throws<ChannelProtocolException>(() => ChannelVoiceContract.Validate(
            new("disconnected", "server")));
        Assert.Throws<ChannelProtocolException>(() => ChannelVoiceContract.Validate(new(
            "connected", "server", "voice", DateTime.UtcNow,
            [
                new("user", false, false, false, false, false),
                new("user", true, false, false, false, false)
            ])));
    }

    [Fact]
    public async Task CredentialStoreIsWriteOnlyPreservesKeysOnClearAndPurgesOnDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"harness-cloak-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Channels:Cloak:StatePath"] = root
            }).Build();
        var store = new CloakCredentialStore(new CloakAdapterSettings(configuration));
        var account = new ChannelAccountContext(
            Guid.NewGuid(), Guid.NewGuid(), CloakChannelAdapter.Type,
            JsonSerializer.SerializeToElement(new { }));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store.KeystorePath(account))!);
            await File.WriteAllTextAsync(store.KeystorePath(account), "durable-keys");
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);

            Assert.Equal("bot.token.secret",
                await store.ReadTokenAsync(account, CancellationToken.None));
            Assert.Equal(new CloakStoredIdentity("bot-id", "Harness bot"),
                await store.ReadIdentityAsync(account, CancellationToken.None));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(Path.Combine(
                    Path.GetDirectoryName(store.KeystorePath(account))!, "token"));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(store.KeystorePath(account))!, "token"),
                "corrupt-token");
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.ReadTokenAsync(account, CancellationToken.None));
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);
            await File.WriteAllTextAsync(
                Path.Combine(Path.GetDirectoryName(store.KeystorePath(account))!, "identity.json"),
                "{\"botId\":null,\"displayName\":\"Harness bot\"}");
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.ReadIdentityAsync(account, CancellationToken.None));
            await store.WriteAsync(account, "bot.token.secret",
                new("bot-id", "Harness bot"), CancellationToken.None);

            store.ClearToken(account);
            Assert.Null(await store.ReadTokenAsync(account, CancellationToken.None));
            Assert.True(File.Exists(store.KeystorePath(account)));

            store.DeleteAccountState(account);
            Assert.False(Directory.Exists(Path.GetDirectoryName(store.KeystorePath(account))!));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeCatalogRequiresOutboundDescriptorsAndTransportsToAgree()
    {
        var adapter = new OutboundPlugin();
        var adapters = new ChannelAdapterCatalog([adapter]);
        Assert.Throws<InvalidOperationException>(() =>
            new ChannelRuntimeTransportCatalog([], adapters));
        var transport = new TestTransport("other");
        Assert.Throws<InvalidOperationException>(() =>
            new ChannelRuntimeTransportCatalog([transport], adapters));
        var catalog = new ChannelRuntimeTransportCatalog(
            [new TestTransport("outbound")], adapters);
        Assert.Equal("outbound", catalog.Resolve("outbound").ChannelType);
    }

    [Fact]
    public void PermissionUpdatesRequireBoundedServerAndAllRequiredVerdicts()
    {
        var value = JsonSerializer.SerializeToElement(new
        {
            serverId = "server-1",
            viewText = true,
            messageSend = false,
            sendInThread = true,
            reactionAdd = true,
            messageReadHistory = true,
            commands = true,
            voiceConnect = true
        });
        Assert.True(CloakRuntimeHost.TryReadPermissions(
            value, out var serverId, out var viewText, out var messageSend,
            out var sendInThread, out var reactionAdd, out var messageReadHistory,
            out var commands, out var voiceConnect));
        Assert.Equal("server-1", serverId);
        Assert.True(viewText);
        Assert.False(messageSend);
        Assert.True(sendInThread);
        Assert.True(reactionAdd);
        Assert.True(messageReadHistory);
        Assert.True(commands);
        Assert.True(voiceConnect);
        Assert.False(CloakRuntimeHost.TryReadPermissions(
            JsonSerializer.SerializeToElement(new
            {
                serverId = "server-1",
                viewText = true
            }), out _, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void BridgeFatalCategoryRecognizesOnlyProtocolValues()
    {
        Assert.Equal("credentials_rejected", CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "credentials_rejected"
            })));
        Assert.Equal("sdk_outdated", CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "sdk_outdated"
            })));
        Assert.Null(CloakBridgeLauncher.ReadFatalCategory(
            JsonSerializer.SerializeToElement(new
            {
                type = "fatal",
                category = "invented"
            })));
    }

    [Fact]
    public void BridgeTypingResultsRequireExactOperationIdentityAndBooleanOutcome()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "typing_result",
                indicatorId = id,
                succeeded = true
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result.Succeeded);
        Assert.Null(result.Error);

        Assert.False(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                indicatorId = "not-a-guid",
                succeeded = true
            }), out _, out _));
        Assert.False(CloakBridgeProcess.TryReadTypingResult(
            JsonSerializer.SerializeToElement(new
            {
                indicatorId = id,
                succeeded = "true"
            }), out _, out _));
    }

    [Fact]
    public void BridgeActivityResultsRequireExactOperationIdentityAndBooleanOutcome()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "activity_result",
                activityId = id,
                succeeded = true,
                retryable = false
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Null(result.Error);

        Assert.False(CloakBridgeProcess.TryReadActivityResult(
            JsonSerializer.SerializeToElement(new
            {
                activityId = "not-a-guid",
                succeeded = true,
                retryable = true
            }), out _, out _));
    }

    [Fact]
    public void BridgeVoiceResultsExposeOnlyBoundedSanitizedSessionState()
    {
        var id = Guid.NewGuid();
        Assert.True(CloakBridgeProcess.TryReadVoiceResult(
            JsonSerializer.SerializeToElement(new
            {
                type = "voice_result",
                operationId = id,
                succeeded = true,
                session = new
                {
                    status = "connected",
                    scopeId = "server",
                    conversationId = "voice",
                    joinedAt = "2026-09-01T00:00:00Z",
                    participants = new[]
                    {
                        new
                        {
                            nativeUserId = "user",
                            muted = false,
                            deafened = false,
                            serverMuted = false,
                            serverDeafened = false,
                            reconnecting = false
                        }
                    },
                    token = "must-not-be-read",
                    url = "wss://must-not-be-read.example"
                }
            }), out var parsedId, out var result));
        Assert.Equal(id, parsedId);
        Assert.True(result!.Succeeded);
        Assert.Equal("voice", result.Session!.ConversationId);
        Assert.Equal("user", Assert.Single(result.Session.Participants!).NativeUserId);

        Assert.False(CloakBridgeProcess.TryReadVoiceResult(
            JsonSerializer.SerializeToElement(new
            {
                operationId = id,
                succeeded = true,
                session = new
                {
                    status = "connected",
                    scopeId = "server",
                    conversationId = "voice",
                    joinedAt = "not-a-time",
                    participants = Array.Empty<object>()
                }
            }), out _, out _));
    }

    [Fact]
    public void CloakBindingTopologyRequiresServerChannelsAndUnscopedDms()
    {
        Assert.Equal(new ChannelNativeAddress("server", "channel", null),
            CloakChannelAdapter.ValidateAddress("group", new("server", "channel", null)));
        Assert.Equal(new ChannelNativeAddress(null, "dm", null),
            CloakChannelAdapter.ValidateAddress("direct", new(null, "dm", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("group", new(null, "channel", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("direct", new("server", "dm", null)));
        Assert.Throws<ChannelManagementValidationException>(() =>
            CloakChannelAdapter.ValidateAddress("group", new("server", "channel", "thread")));
    }

    private sealed class OutboundPlugin :
        IChannelPlugin,
        IChannelOutboundTextCapability,
        IChannelOutboundDirectMessagesCapability
    {
        public ChannelPluginDescriptor Descriptor { get; } = new(
            "outbound", "Outbound",
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.OutboundDirectMessages, []);
    }

    private sealed class TestTransport(string type) : IChannelRuntimeTransport
    {
        public string ChannelType => type;
        public Task<ChannelSendResult> SendAsync(
            Guid accountId,
            ChannelDelivery delivery,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelSendResult(ChannelSendOutcome.Indeterminate));
    }
}
