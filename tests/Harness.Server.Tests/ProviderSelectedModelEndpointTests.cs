using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderSelectedModelEndpointTests
{
    [Theory]
    [InlineData(null, "configured-model")]
    [InlineData("secondary/model", "secondary/model")]
    public async Task CatalogUsesRequestedModelWithoutChangingProviderConfiguration(
        string? requestedModel, string effectiveModel)
    {
        var provider = Provider();
        var plugin = new SelectedModelPlugin();
        await using var factory = new CatalogFactory(provider, plugin);
        using var client = factory.CreateClient();
        var query = requestedModel is null ? "" : $"?model={Uri.EscapeDataString(requestedModel)}";

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models{query}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["configured-model", "secondary/model"], body.RootElement.GetProperty("models")
            .EnumerateArray().Select(model => model.GetProperty("id").GetString()));
        Assert.Equal(effectiveModel, Assert.Single(plugin.DiscoveredProviders).Model);
        Assert.Equal("configured-model", provider.Model);
        var target = body.RootElement.GetProperty("models").EnumerateArray()
            .Single(model => model.GetProperty("id").GetString() == effectiveModel);
        Assert.Equal(["low", "high"], target.GetProperty("supportedReasoningEfforts")
            .EnumerateArray().Select(effort => effort.GetString()));
        Assert.Equal("high", target.GetProperty("reasoningEffortAliases").GetProperty("elevated").GetString());
    }

    [Theory]
    [InlineData("?model=")]
    [InlineData("?model=%20secondary/model")]
    [InlineData("?model=secondary/model%20")]
    [InlineData("?model=invalid%00model")]
    [InlineData("?model=one&model=two")]
    public async Task InvalidRequestedModelsAreRejectedBeforeDiscovery(string query)
    {
        var provider = Provider();
        var plugin = new SelectedModelPlugin();
        await using var factory = new CatalogFactory(provider, plugin);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/api/providers/{provider.Id}/models{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(plugin.DiscoveredProviders);
    }

    [Fact]
    public async Task RequestedModelLengthAndProviderOwnershipAreValidated()
    {
        var provider = Provider();
        var plugin = new SelectedModelPlugin();
        await using var factory = new CatalogFactory(provider, plugin);
        using var client = factory.CreateClient();

        using var oversized = await client.GetAsync(
            $"/api/providers/{provider.Id}/models?model={new string('m', ProviderConfig.MaxModelLength + 1)}");
        using var hidden = await client.GetAsync(
            $"/api/providers/{Guid.NewGuid()}/models?model=secondary/model");

        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Empty(plugin.DiscoveredProviders);
    }

    [Theory]
    [InlineData(null, "model-discovery")]
    [InlineData("", "model-discovery")]
    [InlineData("secondary/model", "secondary/model")]
    public async Task UnsavedCatalogUsesSuppliedModelOrInitialDiscoveryPlaceholder(
        string? model, string effectiveModel)
    {
        var plugin = new SelectedModelPlugin();
        await using var factory = new CatalogFactory(Provider(), plugin);
        using var client = factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/providers/model-catalog", new
        {
            type = SelectedModelPlugin.Type,
            model,
            requestTimeoutSeconds = 60,
            enabled = true,
            configuration = new { }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(effectiveModel, Assert.Single(plugin.DiscoveredProviders).Model);
    }

    [PostgreSqlFact]
    public async Task ConversationAndCronValidateSelectedModelCapabilitiesAndRetainOriginalProviderSnapshot()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"selected-model-{Guid.NewGuid():N}", "Selected Model User");
        var owner = await TestDatabase.InitializeAsync(configuration);
        var plugin = new SelectedModelPlugin();
        try
        {
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, configureServices: services =>
                    services.AddSingleton<IProviderPlugin>(plugin));
            using var client = factory.CreateClient();
            using var providerResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Multi-model provider",
                type = SelectedModelPlugin.Type,
                model = "configured-model",
                requestTimeoutSeconds = 60,
                enabled = true,
                displayOrder = 0,
                configuration = new { }
            });
            Assert.Equal(HttpStatusCode.Created, providerResponse.StatusCode);
            var provider = await providerResponse.Content.ReadFromJsonAsync<JsonElement>();
            var providerId = provider.GetProperty("id").GetGuid();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "Selected-model agent",
                systemPrompt = "Complete the task."
            });
            var agent = await agentResponse.Content.ReadFromJsonAsync<JsonElement>();
            var agentId = agent.GetProperty("id").GetGuid();
            using var conversationResponse = await client.PostAsJsonAsync(
                $"/api/agents/{agentId}/conversations", new { title = "Selected model" });
            Assert.Equal(HttpStatusCode.Created, conversationResponse.StatusCode);
            var conversation = await conversationResponse.Content.ReadFromJsonAsync<JsonElement>();
            var conversationId = conversation.GetProperty("id").GetGuid();

            using var selected = await client.PutAsJsonAsync(
                $"/api/conversations/{conversationId}/provider-selection", new
                {
                    providerId,
                    model = "secondary/model",
                    reasoningEffort = "elevated"
                });
            Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
            var selectedConversation = await selected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("secondary/model", selectedConversation.GetProperty("selectedModel").GetString());
            Assert.Equal("high", selectedConversation.GetProperty("reasoningEffort").GetString());
            using var scheduled = await client.PostAsJsonAsync($"/api/agents/{agentId}/cron-jobs", new
            {
                prompt = "Perform the scheduled task.",
                intervalSeconds = 60,
                maxRunDurationSeconds = 60,
                isolated = false,
                oneShot = false,
                providerId,
                model = "secondary/model",
                reasoningEffort = "elevated"
            });
            Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
            Assert.All(plugin.DiscoveredProviders, item => Assert.Equal("secondary/model", item.Model));
            var unchanged = await new ProviderRegistryStore(configuration).GetAsync(
                owner.Id, providerId, TestContext.Current.CancellationToken);
            Assert.Equal("configured-model", unchanged!.Model);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static ProviderConfig Provider() => new(
        Guid.NewGuid(), null, "Catalog provider", SelectedModelPlugin.Type,
        null, "configured-model", TimeSpan.FromSeconds(60), true, 0);

    private sealed class CatalogFactory(ProviderConfig provider, SelectedModelPlugin plugin)
        : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = NoDatabase }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ICodexStartupAdmission>();
                services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
                services.RemoveAll<CurrentIdentity>();
                services.RemoveAll<IProviderRegistryReader>();
                // Discovering a shared kind's catalog is shared-provider management.
                services.AddSingleton(new CurrentIdentity(TestApplicationFactory.User with { Role = AccountRoles.Administrator }));
                services.AddSingleton<IProviderRegistryReader>(new StaticProviderReader(provider));
                services.AddSingleton<IProviderPlugin>(plugin);
            });
        }
    }

    private sealed class StaticProviderReader(ProviderConfig provider) : IProviderRegistryReader
    {
        public Task<ProviderConfig?> GetAsync(Guid ownerUserId, Guid providerId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(provider.Id == providerId && provider.VisibleTo(ownerUserId) ? provider : null);
        public Task<ProviderConfig?> GetDefaultChatAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);
        public Task<ProviderConfig?> GetDefaultCompactionAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(null);
    }

    internal sealed class SelectedModelPlugin : IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor,
        IProviderModelCatalogCapability, IProviderPromptMetricsCapability,
        IProviderReasoningEffortSelectionCapability, IProviderDeferredToolExecutionCapability
    {
        internal const string Type = "test-selected-model";
        internal List<ProviderConfig> DiscoveredProviders { get; } = [];
        public string ProviderType => Type;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(
            Type, "Selected-model fixture",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.PromptMetrics
            | ProviderCapabilities.ModelCatalog | ProviderCapabilities.ReasoningEffortSelection
            | ProviderCapabilities.DeferredToolExecution, []);
        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken)
        {
            DiscoveredProviders.Add(provider);
            return Task.FromResult<IReadOnlyList<ProviderModel>>([Model("configured-model"), Model("secondary/model")]);
            ProviderModel Model(string id) => new(id,
                SupportedReasoningEfforts: provider.Model == id ? ["low", "high"] : null,
                DefaultReasoningEffort: provider.Model == id ? "low" : null,
                IsDefault: id == "configured-model",
                ReasoningEffortAliases: provider.Model == id
                    ? new Dictionary<string, string> { ["elevated"] = "high" } : null);
        }
        public Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice toolChoice, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
