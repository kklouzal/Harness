using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelManagementPostgreSqlTests
{

    /// <summary>One of ChannelManagementPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelSelectedModelPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task BindingSelectionUsesSelectedModelCapabilitiesWithoutReplacingProviderSnapshot()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"channel-selected-model-{Guid.NewGuid():N}", "Channel Selected Model User");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var providerPlugin = new ProviderSelectedModelEndpointTests.SelectedModelPlugin();
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner,
                    configureServices: services =>
                    {
                        services.AddSingleton<IProviderPlugin>(providerPlugin);
                        services.AddSingleton<IChannelPlugin>(new TestChannelPlugin());
                    });
                using var client = factory.CreateClient();
                using var providerResponse = await client.PostAsJsonAsync("/api/providers", new
                {
                    name = "Channel multi-model provider",
                    type = ProviderSelectedModelEndpointTests.SelectedModelPlugin.Type,
                    model = "configured-model",
                    requestTimeoutSeconds = 60,
                    enabled = true,
                    displayOrder = 0,
                    configuration = new { }
                });
                Assert.Equal(HttpStatusCode.Created, providerResponse.StatusCode);
                var provider = await providerResponse.Content.ReadFromJsonAsync<JsonElement>();
                var providerId = provider.GetProperty("id").GetGuid();
                var agentId = await CreateAgent(client, "Selected-model channel agent");
                using var accountResponse = await client.PostAsJsonAsync("/api/channel-accounts", new
                {
                    name = "Selected-model channel",
                    type = TestChannelPlugin.Type,
                    configuration = new { endpoint = "https://channels.example/api/" }
                });
                Assert.Equal(HttpStatusCode.Created, accountResponse.StatusCode);
                var account = await accountResponse.Content.ReadFromJsonAsync<JsonElement>();
                var accountId = account.GetProperty("id").GetGuid();
                using var authenticatedResponse = await client.PutAsJsonAsync(
                    $"/api/channel-accounts/{accountId}/authentication", new
                    {
                        credentials = new { token = "opaque-test-token" }
                    });
                Assert.Equal(HttpStatusCode.OK, authenticatedResponse.StatusCode);
                var authenticated = await authenticatedResponse.Content.ReadFromJsonAsync<JsonElement>();
                using var enabledResponse = await client.PutAsJsonAsync($"/api/channel-accounts/{accountId}", new
                {
                    name = "Selected-model channel",
                    configuration = new { endpoint = "https://channels.example/api/" },
                    enabled = true,
                    expectedRevision = authenticated.GetProperty("revision").GetInt64()
                });
                Assert.Equal(HttpStatusCode.OK, enabledResponse.StatusCode);
                using var bindingResponse = await client.PostAsJsonAsync("/api/channel-bindings", new
                {
                    accountId,
                    agentId,
                    displayName = "Selected-model binding",
                    conversationKind = "group",
                    nativeScopeId = "server-1",
                    nativeConversationId = "channel-1",
                    enabled = false,
                    allowedUsers = new[] { new { nativeUserId = "user-1", displayName = "Selected-model user", enabled = true } },
                    providerId,
                    model = "secondary/model",
                    reasoningEffort = "elevated"
                });

                Assert.Equal(HttpStatusCode.Created, bindingResponse.StatusCode);
                var binding = await bindingResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("secondary/model", binding.GetProperty("selectedModel").GetString());
                Assert.Equal("high", binding.GetProperty("reasoningEffort").GetString());
                Assert.Equal("secondary/model", Assert.Single(providerPlugin.DiscoveredProviders).Model);
                var unchanged = await new ProviderRegistryStore(configuration).GetAsync(
                    owner.Id, providerId, TestContext.Current.CancellationToken);
                Assert.Equal("configured-model", unchanged!.Model);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
