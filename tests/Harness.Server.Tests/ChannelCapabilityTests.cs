using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelCapabilityTests
{
    [Fact]
    public void QuestionCorrelationIsOnlyAllowedOnTextMessages()
    {
        var question = Guid.NewGuid();
        var message = new ChannelInboundEnvelope("event", "message", "group", new("server", "channel", null),
            "user", null, "message", null, "answer", DateTime.UtcNow, QuestionId: question);
        Assert.Equal(question, ChannelInboundContract.Validate(message).QuestionId);
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { QuestionId = Guid.Empty }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Kind = "cancel", Content = null }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { ChannelMode = "voice" }));
    }

    [Fact]
    public void SentReceiptRequiresBoundedNativeIdentityAndNoFailureFields()
    {
        new ChannelSendResult(ChannelSendOutcome.Sent, ExternalMessageId: "native-message").Validate();
        new ChannelSendResult(ChannelSendOutcome.Indeterminate).Validate();
        foreach (var id in new string?[] { null, "", " ", " padded", "line\nfeed", new('x', 501) })
            Assert.Throws<ChannelProtocolException>(() =>
                new ChannelSendResult(ChannelSendOutcome.Sent, ExternalMessageId: id).Validate());
        Assert.Throws<ChannelProtocolException>(() =>
            new ChannelSendResult(ChannelSendOutcome.Sent, "failure", ExternalMessageId: "id").Validate());
        Assert.Throws<ChannelProtocolException>(() =>
            new ChannelSendResult(ChannelSendOutcome.Sent, RejectionCode: -1, ExternalMessageId: "id").Validate());
        Assert.Throws<ChannelProtocolException>(() =>
            new ChannelSendResult(ChannelSendOutcome.Indeterminate, ExternalMessageId: "id").Validate());
        Assert.Throws<ChannelProtocolException>(() =>
            new ChannelSendResult((ChannelSendOutcome)123).Validate());
    }

    [Fact]
    public void ChannelPayloadsRejectUnpersistableUnicodeWithoutRewritingValidContent()
    {
        var message = new ChannelInboundEnvelope("event", "message", "group", new("scope", "channel", null),
            "user", null, "message", null, "  valid 😀\ncontent  ", DateTime.UtcNow);
        var mutation = new ChannelMessageMutationEnvelope("edit", "edit", "message", "scope", "channel",
            message.Content);
        Assert.Equal(message.Content, ChannelInboundContract.Validate(message).Content);
        Assert.Equal(message.Content, ChannelMessageMutationContract.Validate(mutation).Content);
        foreach (var invalid in new[] { "nul\0text", "unpaired\ud800", "unpaired\udfff" })
        {
            Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Content = invalid }));
            Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Kind = "model", Content = invalid }));
            Assert.Throws<ChannelProtocolException>(() => ChannelMessageMutationContract.Validate(mutation with { Content = invalid }));
            Assert.Throws<ChannelProtocolException>(() => ChannelMessageMutationContract.Validate(mutation with { EventKey = invalid }));
            Assert.Throws<ChannelProtocolException>(() => new ChannelSendResult(ChannelSendOutcome.Sent, ExternalMessageId: invalid).Validate());
            Assert.Throws<ChannelProtocolException>(() => new ChannelSendResult(ChannelSendOutcome.Indeterminate, Error: invalid).Validate());
            Assert.Throws<ChannelProtocolException>(() => ChannelAuthenticationContract.Validate(new(true, invalid)));
        }
        // Existing opaque diagnostic length is bounded by the durable receipt owner, not coerced by this contract.
        new ChannelSendResult(ChannelSendOutcome.Failed, Error: new('x', 2_000)).Validate();
    }

    [Fact]
    public void NullForeignPayloadElementsProduceProtocolErrorsBeforeDereference()
    {
        var message = new ChannelInboundEnvelope("event", "message", "group", new("scope", "channel", null),
            "user", null, "message", null, "content", DateTime.UtcNow);
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Address = null! }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Address = null!, ChannelMode = "voice" }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Mentions = [null!] }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Attachments = [null!] }));
        var attachment = new ChannelAttachmentReference("file", "file.txt", "file", null, null, message.Address);
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Attachments = [attachment with { Address = null! }] }));
        Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(message with { Attachments = [attachment with { MediaType = "application/\ud800" }] }));
        var mutation = new ChannelMessageMutationEnvelope("edit", "edit", "message", "scope", "channel", "content", [null!]);
        Assert.Throws<ChannelProtocolException>(() => ChannelMessageMutationContract.Validate(mutation));
        Assert.Throws<ChannelProtocolException>(() => ChannelMessageMutationContract.Validate(mutation with
        {
            Attachments = [new("file", "file.txt", "file", "application/\ud800")]
        }));
    }

    [Fact]
    public void PluginMetadataRejectsMalformedUnicodeAndTrailingNewlineKeys()
    {
        var descriptor = new ChannelPluginDescriptor("test", "Test", ChannelCapabilities.None, []);
        foreach (var invalid in new[] { "nul\0text", "unpaired\ud800", "unpaired\udfff" })
        {
            Assert.Throws<InvalidOperationException>(() => ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor with { Type = invalid }));
            Assert.Throws<InvalidOperationException>(() => ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor with { DisplayName = invalid }));
            Assert.Throws<InvalidOperationException>(() => ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor with
            {
                ConfigurationFields = [new("token", invalid, ChannelConfigurationFieldType.Secret)]
            }));
            Assert.Throws<InvalidOperationException>(() => ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor with
            {
                ConfigurationFields = [new("token", "Token", ChannelConfigurationFieldType.Secret, HelpText: invalid)]
            }));
        }
        Assert.Throws<InvalidOperationException>(() => ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor with
        {
            ConfigurationFields = [new("token\n", "Token", ChannelConfigurationFieldType.Secret)]
        }));
    }

    [Fact]
    public void EmptyCatalogIsValidBeforeTheFirstExternalAdapterIsInstalled()
    {
        var catalog = new ChannelAdapterCatalog([]);

        Assert.Empty(catalog.All);
        Assert.Empty(catalog.Descriptors);
        Assert.False(catalog.TryResolvePlugin("web", out _));
        Assert.Throws<UnsupportedChannelTypeException>(() =>
            catalog.ResolvePlugin("web"));
    }

    [Fact]
    public void PublishedCatalogIsSortedAndSnapshotsRuntimeDescriptors()
    {
        var mutableFields = new ChannelConfigurationFieldDescriptor[]
        {
            new("token", "Token", ChannelConfigurationFieldType.Secret,
                Required: true, MaximumLength: 4_096)
        };
        var second = new DirectTextPlugin("zeta", mutableFields);
        var first = new DirectTextPlugin("alpha", []);

        var catalog = new ChannelAdapterCatalog([second, first]);

        Assert.Equal(["alpha", "zeta"],
            catalog.Descriptors.Select(descriptor => descriptor.Type));
        Assert.Same(first, catalog.ResolvePlugin("alpha"));
        Assert.Same(second,
            catalog.ResolveCapability<IChannelOutboundTextCapability>("zeta"));
        mutableFields[0] = new(
            "changed", "Changed", ChannelConfigurationFieldType.Boolean);
        Assert.Equal("token", catalog.GetDescriptor("zeta").ConfigurationFields[0].Key);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<ChannelConfigurationFieldDescriptor>)catalog
                .GetDescriptor("zeta").ConfigurationFields).Clear());
    }

    [Fact]
    public void CatalogRejectsDuplicatesAndDescriptorImplementationDrift()
    {
        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            new ChannelAdapterCatalog([
                new DirectTextPlugin("duplicate", []),
                new DirectTextPlugin("duplicate", [])
            ]));
        Assert.Contains("registered more than once", duplicate.Message,
            StringComparison.Ordinal);

        var falseClaim = new DescriptorOnlyPlugin(new ChannelPluginDescriptor(
            "false-claim", "False claim",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundDirectMessages,
            [], ChannelBindingPresentationDescriptor.Generic));
        var falseClaimError = Assert.Throws<InvalidOperationException>(() =>
            new ChannelAdapterCatalog([falseClaim]));
        Assert.Contains("advertised=True but implemented=False", falseClaimError.Message,
            StringComparison.Ordinal);

        var hiddenImplementation = new HiddenInboundPlugin();
        var hiddenImplementationError = Assert.Throws<InvalidOperationException>(() =>
            new ChannelAdapterCatalog([hiddenImplementation]));
        Assert.Contains("advertised=False but implemented=True", hiddenImplementationError.Message,
            StringComparison.Ordinal);

        var falsePresenceClaim = new DescriptorOnlyPlugin(new ChannelPluginDescriptor(
            "false-presence", "False presence",
            ChannelCapabilities.OutboundPresence, []));
        var falsePresenceError = Assert.Throws<InvalidOperationException>(() =>
            new ChannelAdapterCatalog([falsePresenceClaim]));
        Assert.Contains(nameof(ChannelCapabilities.OutboundPresence),
            falsePresenceError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DescriptorValidationRejectsIncoherentCapabilitySets()
    {
        ChannelPluginDescriptorCatalog.ValidateDescriptor(new(
            "asymmetric", "Asymmetric",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundGroupMessages |
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.OutboundDirectMessages,
            [], ChannelBindingPresentationDescriptor.Generic));

        AssertInvalid(
            ChannelCapabilities.InboundText,
            "inbound direct or group messages");
        AssertInvalid(
            ChannelCapabilities.OutboundDirectMessages,
            "outbound text");
        AssertInvalid(
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundDirectMessages |
            ChannelCapabilities.OutboundStreaming,
            "outbound text and outbound message edits");
        AssertInvalid(
            ChannelCapabilities.InteractiveAuthentication,
            "authentication");
        AssertInvalid(
            ChannelCapabilities.InboundReadReceipts,
            "outbound text");
        AssertInvalid(
            ChannelCapabilities.OutboundReadReceipts,
            "inbound text");
        AssertInvalid(
            (ChannelCapabilities)(1L << 40),
            "unknown capability flags");
    }

    [Fact]
    public void EffectiveCapabilitiesMayOnlyRemoveCoherentInstalledBehavior()
    {
        var installed = new ChannelPluginDescriptor(
            "effective", "Effective",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.InboundDirectMessages |
            ChannelCapabilities.OutboundDirectMessages |
            ChannelCapabilities.InboundGroupMessages |
            ChannelCapabilities.OutboundGroupMessages,
            [], ChannelBindingPresentationDescriptor.Generic);

        var directOnly = ChannelCapabilities.InboundText |
                         ChannelCapabilities.OutboundText |
                         ChannelCapabilities.InboundDirectMessages |
                         ChannelCapabilities.OutboundDirectMessages;
        Assert.Equal(directOnly,
            ChannelCapabilityContract.ValidateEffective(installed, directOnly));

        var added = Assert.Throws<InvalidOperationException>(() =>
            ChannelCapabilityContract.ValidateEffective(
                installed, directOnly | ChannelCapabilities.OutboundReplies));
        Assert.Contains("did not advertise", added.Message, StringComparison.Ordinal);

        var incoherent = Assert.Throws<InvalidOperationException>(() =>
            ChannelCapabilityContract.ValidateEffective(
                installed,
                ChannelCapabilities.InboundText |
                ChannelCapabilities.OutboundDirectMessages));
        Assert.Contains("inbound direct or group messages", incoherent.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigurationSchemaValidationIncludesCredentialSafeSecretFields()
    {
        var valid = new ChannelPluginDescriptor(
            "configured", "Configured", ChannelCapabilities.None,
            [
                new("token", "Bot token", ChannelConfigurationFieldType.Secret,
                    Required: true, HelpText: "Stored as a write-only credential.",
                    MaximumLength: 4_096),
                new("endpoint", "Endpoint", ChannelConfigurationFieldType.HttpUrl,
                    MaximumLength: 2_048),
                new("port", "Port", ChannelConfigurationFieldType.Integer,
                    Minimum: 1, Maximum: 65_535),
                new("enabled", "Enabled", ChannelConfigurationFieldType.Boolean)
            ]);
        ChannelPluginDescriptorCatalog.ValidateDescriptor(valid);
        Assert.Equal(["secret", "httpUrl", "integer", "boolean"],
            valid.ConfigurationFields.Select(field => field.Kind));

        var duplicate = valid with
        {
            Type = "duplicate-fields",
            DisplayName = "Duplicate fields",
            ConfigurationFields =
            [
                new("token", "Token", ChannelConfigurationFieldType.Secret),
                new("token", "Again", ChannelConfigurationFieldType.String)
            ]
        };
        Assert.Contains("invalid or duplicate configuration key",
            Assert.Throws<InvalidOperationException>(() =>
                ChannelPluginDescriptorCatalog.ValidateDescriptor(duplicate)).Message,
            StringComparison.Ordinal);

        var invalidSecretBounds = valid with
        {
            Type = "invalid-secret",
            DisplayName = "Invalid secret",
            ConfigurationFields =
            [
                new("token", "Token", ChannelConfigurationFieldType.Secret,
                    Minimum: 1)
            ]
        };
        Assert.Contains("invalid text configuration bounds",
            Assert.Throws<InvalidOperationException>(() =>
                ChannelPluginDescriptorCatalog.ValidateDescriptor(invalidSecretBounds)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void InboundPluginsMustDescribeProviderSpecificBindingFields()
    {
        var missing = new ChannelPluginDescriptor(
            "missing-help", "Missing help",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundGroupMessages,
            []);
        Assert.Contains("must describe its binding fields",
            Assert.Throws<InvalidOperationException>(() =>
                ChannelPluginDescriptorCatalog.ValidateDescriptor(missing)).Message,
            StringComparison.Ordinal);

        var missingThread = missing with
        {
            Type = "missing-thread-help",
            DisplayName = "Missing thread help",
            Capabilities = missing.Capabilities | ChannelCapabilities.InboundThreads,
            BindingPresentation = ChannelBindingPresentationDescriptor.Generic
        };
        Assert.Contains("must describe its inbound thread ID field",
            Assert.Throws<InvalidOperationException>(() =>
                ChannelPluginDescriptorCatalog.ValidateDescriptor(missingThread)).Message,
            StringComparison.Ordinal);

        var unadvertisedThread = missing with
        {
            Type = "unadvertised-thread-help",
            DisplayName = "Unadvertised thread help",
            BindingPresentation = ChannelBindingPresentationDescriptor.Generic with
            {
                Group = ChannelBindingPresentationDescriptor.Generic.Group! with
                {
                    Subconversations = new("Topics", "One conversation per topic.")
                }
            }
        };
        Assert.Contains("without advertising that capability",
            Assert.Throws<InvalidOperationException>(() =>
                ChannelPluginDescriptorCatalog.ValidateDescriptor(unadvertisedThread)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublicConfigurationIsCanonicalAndCannotContainCredentials()
    {
        var descriptor = ConfiguredDescriptor();
        var supplied = JsonSerializer.SerializeToElement(new
        {
            endpoint = "https://channels.example/api/",
            shard = 2,
            enabled = false
        });

        Assert.True(ChannelConfiguration.TryNormalizePublic(
            descriptor, supplied, out var normalized, out var error), error);
        using var document = JsonDocument.Parse(normalized!.Json);
        Assert.Equal("https://channels.example/api/",
            document.RootElement.GetProperty("endpoint").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("shard").GetInt32());
        Assert.False(document.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("token", out _));

        var leaked = JsonSerializer.SerializeToElement(new
        {
            endpoint = "https://channels.example/",
            token = "must-not-persist"
        });
        Assert.False(ChannelConfiguration.TryNormalizePublic(
            descriptor, leaked, out _, out error));
        Assert.Contains("write-only authentication endpoint", error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void CredentialNormalizationIsWriteOnlyAndPreservesOpaqueValuesExactly()
    {
        var descriptor = ConfiguredDescriptor();
        const string opaqueToken = " token-with-significant-outer-space ";
        var supplied = JsonSerializer.SerializeToElement(new { token = opaqueToken });

        Assert.True(ChannelConfiguration.TryNormalizeCredentials(
            descriptor, supplied, out var normalized, out var error), error);
        Assert.Equal(opaqueToken, Assert.Single(normalized!).Value);

        var publicField = JsonSerializer.SerializeToElement(new
        {
            token = "valid",
            endpoint = "https://channels.example/"
        });
        Assert.False(ChannelConfiguration.TryNormalizeCredentials(
            descriptor, publicField, out _, out error));
        Assert.Contains("is not a credential", error, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthenticationMetadataAndNativeAddressesFailClosedAtTheirBounds()
    {
        Assert.Equal("identity@example",
            ChannelAuthenticationContract.Validate(
                new(true, "identity@example")).DisplayName);
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelAuthenticationContract.Validate(new(true, " padded ")));

        var normalized = ChannelManagementValidation.ValidateNativeAddress(
            new("scope", "conversation", "thread"));
        Assert.Equal("scope", normalized.ScopeId);
        Assert.Throws<ChannelManagementValidationException>(() =>
            ChannelManagementValidation.ValidateNativeAddress(
                new(null, " ", null)));
    }

    private static ChannelPluginDescriptor ConfiguredDescriptor() => new(
        "configured-normalization",
        "Configured normalization",
        ChannelCapabilities.Authentication,
        [
            new("endpoint", "Endpoint", ChannelConfigurationFieldType.HttpUrl,
                Required: true, MaximumLength: 2_048),
            new("shard", "Shard", ChannelConfigurationFieldType.Integer,
                Minimum: 0, Maximum: 10),
            new("enabled", "Enabled", ChannelConfigurationFieldType.Boolean),
            new("token", "Token", ChannelConfigurationFieldType.Secret,
                Required: true, MaximumLength: 4_096)
        ]);

    private static void AssertInvalid(
        ChannelCapabilities capabilities,
        string expectedMessage)
    {
        var descriptor = new ChannelPluginDescriptor(
            "invalid", "Invalid", capabilities, []);
        var error = Assert.Throws<InvalidOperationException>(() =>
            ChannelPluginDescriptorCatalog.ValidateDescriptor(descriptor));
        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
    }

    private sealed record DescriptorOnlyPlugin(ChannelPluginDescriptor Descriptor)
        : IChannelPlugin;

    private sealed class DirectTextPlugin :
        IChannelPlugin,
        IChannelInboundTextCapability,
        IChannelOutboundTextCapability,
        IChannelInboundDirectMessagesCapability,
        IChannelOutboundDirectMessagesCapability
    {
        internal DirectTextPlugin(
            string type,
            IReadOnlyList<ChannelConfigurationFieldDescriptor> fields)
        {
            Descriptor = new ChannelPluginDescriptor(
                type,
                char.ToUpperInvariant(type[0]) + type[1..],
                ChannelCapabilities.InboundText |
                ChannelCapabilities.OutboundText |
                ChannelCapabilities.InboundDirectMessages |
                ChannelCapabilities.OutboundDirectMessages,
                fields,
                ChannelBindingPresentationDescriptor.Generic);
        }

        public ChannelPluginDescriptor Descriptor { get; }
    }

    private sealed class HiddenInboundPlugin : IChannelPlugin, IChannelInboundTextCapability
    {
        public ChannelPluginDescriptor Descriptor { get; } = new(
            "hidden", "Hidden", ChannelCapabilities.None, []);
    }
}

public sealed class ChannelPluginEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly TestApplicationFactory _factory;

    public ChannelPluginEndpointTests(TestApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task DiscoveryPublishesCloakAndDoesNotMisrepresentWebChatAsAPlugin()
    {
        using var response = await _client.GetAsync("/api/channel-plugins");
        var descriptors = await response.Content
            .ReadFromJsonAsync<ChannelPluginDescriptorResponse[]>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(descriptors);
        var cloak = Assert.Single(descriptors!);
        Assert.Equal("cloak", cloak.Type);
        Assert.NotNull(cloak.BindingPresentation);
        Assert.Equal("Cloak server ID", cloak.BindingPresentation.Group!.ScopeId!.Label);
        Assert.Equal("Cloak channel ID", cloak.BindingPresentation.Group.ConversationId.Label);
        Assert.Equal("Cloak DM ID", cloak.BindingPresentation.Direct!.ConversationId.Label);
        Assert.Equal("Allowed Cloak user IDs", cloak.BindingPresentation.AllowedUsers.Label);
        Assert.True(cloak.BindingPresentation.DiscoverTopology);
        Assert.Contains("outboundTypingIndicators", cloak.CapabilityNames);
        Assert.Contains("outboundReactions", cloak.CapabilityNames);
        Assert.Contains("outboundPresence", cloak.CapabilityNames);
        Assert.Contains("outboundRichMessages", cloak.CapabilityNames);
        Assert.Contains(cloak.ConfigurationFields,
            field => field is { Key: "restUrl", Kind: "httpUrl" });
        Assert.Contains(cloak.ConfigurationFields,
            field => field is { Key: "livekitUrl", Kind: "string" });
        Assert.NotNull(cloak.BindingPresentation.Group?.ThreadId);
        Assert.False(cloak.BindingPresentation.Group!.ThreadId!.Required);
        Assert.DoesNotContain(descriptors!, descriptor => descriptor.Type == "web");
    }

    [Fact]
    public async Task DiscoveryPublishesTheValidatedRuntimeDescriptor()
    {
        await using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IChannelPlugin>(new EndpointPlugin());
                services.AddSingleton<IChannelRuntimeTransport>(new EndpointTransport());
            }));
        using var client = factory.CreateClient();

        var descriptors = await client
            .GetFromJsonAsync<ChannelPluginDescriptorResponse[]>("/api/channel-plugins");

        var descriptor = Assert.Single(descriptors!, item => item.Type == "endpoint-test");
        Assert.Equal("endpoint-test", descriptor.Type);
        Assert.Equal("Endpoint test", descriptor.DisplayName);
        Assert.Equal(
            (long)(ChannelCapabilities.InboundText |
                   ChannelCapabilities.OutboundText |
                   ChannelCapabilities.InboundDirectMessages |
                   ChannelCapabilities.OutboundDirectMessages),
            descriptor.Capabilities);
        Assert.Equal([
                "inboundText", "outboundText", "inboundDirectMessages",
                "outboundDirectMessages"
            ],
            descriptor.CapabilityNames);
        var field = Assert.Single(descriptor.ConfigurationFields);
        Assert.Equal("token", field.Key);
        Assert.Equal("secret", field.Kind);
        Assert.True(field.Required);
        Assert.Equal("Native conversation ID",
            descriptor.BindingPresentation!.Direct!.ConversationId.Label);
    }

    [Fact]
    public void ApplicationStartupRejectsDescriptorImplementationDrift()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IChannelPlugin>(new InvalidEndpointPlugin())));

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("advertised=True but implemented=False", error.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ChannelConversationTitlesRemainBoundedAndDistinguishGenerations()
    {
        var firstId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var secondId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var label = new string('x', ChannelManagementValidation.MaxBindingDisplayNameLength);

        var first = ChannelConversationControl.ConversationTitle(label, firstId);
        var second = ChannelConversationControl.ConversationTitle(label, secondId);

        Assert.Equal(ChannelManagementValidation.MaxBindingDisplayNameLength, first.Length);
        Assert.EndsWith(" · 11111111", first, StringComparison.Ordinal);
        Assert.EndsWith(" · 22222222", second, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
    }

    private sealed record ChannelPluginDescriptorResponse(
        string Type,
        string DisplayName,
        long Capabilities,
        string[] CapabilityNames,
        ChannelConfigurationFieldResponse[] ConfigurationFields,
        ChannelBindingPresentationResponse? BindingPresentation);

    private sealed record ChannelConfigurationFieldResponse(
        string Key,
        string Label,
        string Kind,
        bool Required);

    private sealed record ChannelBindingPresentationResponse(
        string HelpText,
        ChannelBindingFieldResponse DisplayName,
        ChannelBindingFieldResponse AllowedUsers,
        ChannelBindingKindResponse? Direct,
        ChannelBindingKindResponse? Group,
        bool DiscoverTopology = false);

    private sealed record ChannelBindingKindResponse(
        string Label,
        string HelpText,
        ChannelBindingFieldResponse ConversationId,
        ChannelBindingFieldResponse? ScopeId,
        ChannelBindingFieldResponse? ThreadId);

    private sealed record ChannelBindingFieldResponse(
        string Label,
        string HelpText,
        string? Placeholder,
        bool Required);

    private sealed class EndpointPlugin :
        IChannelPlugin,
        IChannelInboundTextCapability,
        IChannelOutboundTextCapability,
        IChannelInboundDirectMessagesCapability,
        IChannelOutboundDirectMessagesCapability
    {
        public ChannelPluginDescriptor Descriptor { get; } = new(
            "endpoint-test",
            "Endpoint test",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.OutboundText |
            ChannelCapabilities.InboundDirectMessages |
            ChannelCapabilities.OutboundDirectMessages,
            [
                new("token", "Token", ChannelConfigurationFieldType.Secret,
                    Required: true, MaximumLength: 4_096)
            ],
            ChannelBindingPresentationDescriptor.Generic);
    }

    private sealed class InvalidEndpointPlugin : IChannelPlugin
    {
        public ChannelPluginDescriptor Descriptor { get; } = new(
            "invalid-endpoint",
            "Invalid endpoint",
            ChannelCapabilities.InboundText |
            ChannelCapabilities.InboundDirectMessages,
            [],
            ChannelBindingPresentationDescriptor.Generic);
    }

    private sealed class EndpointTransport : IChannelRuntimeTransport
    {
        public string ChannelType => "endpoint-test";
        public Task<ChannelSendResult> SendAsync(
            Guid accountId,
            ChannelDelivery delivery,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ChannelSendResult(ChannelSendOutcome.Indeterminate));
    }
}
