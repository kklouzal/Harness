using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class ChannelTransportPostgreSqlTests
{

    /// <summary>One of ChannelTransportPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class ChannelCommandSelectedModelPostgreSqlCases
    {
        [PostgreSqlFact]
        public async Task ChannelModelAndThinkingCommandsUseEffectiveModelAliasesAndTrueProviderDefault()
        {
            var connectionString = PostgreSqlFactAttribute.ConnectionString!;
            var configuration = PostgresTestSupport.Configuration(
                connectionString, $"channel-command-model-{Guid.NewGuid():N}", "Selected Model Commands");
            var owner = await TestDatabase.InitializeAsync(configuration);
            var plugin = new ProviderSelectedModelEndpointTests.SelectedModelPlugin();
            try
            {
                await using var factory = new DatabaseApplicationFactory(connectionString, owner,
                    configureServices: services => services.AddSingleton<IProviderPlugin>(plugin));
                using var client = factory.CreateClient();
                var conversation = await PostgresTestSupport.CreateConversation(client);
                using var providerResponse = await client.PostAsJsonAsync("/api/providers", new
                {
                    name = "Command multi-model provider",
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
                using var selectionResponse = await client.PutAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/provider-selection", new
                    {
                        providerId,
                        model = "secondary/model",
                        reasoningEffort = "low"
                    });
                Assert.Equal(HttpStatusCode.OK, selectionResponse.StatusCode);
                plugin.DiscoveredProviders.Clear();
                await ExecuteAsync(connectionString,
                    "UPDATE conversations SET reasoning_effort='elevated' WHERE id=@id AND owner_user_id=@owner",
                    conversation.Id, owner.Id);
                var accountId = Guid.NewGuid();
                await InsertRoutingAsync(connectionString, owner.Id, accountId, Guid.NewGuid(),
                    conversation.AgentId, conversation.Id);
                var commands = factory.Services.GetRequiredService<ChannelCommandService>();
                var receipt = new ChannelInboundReceipt(
                    Guid.NewGuid(), owner.Id, accountId, "command:fixture", "command", "group",
                    new("server", "channel", null), "allowed", "Allowed", "command-fixture",
                    "group", null, null, "text", null, [], [], 1, 0, CommandName: "think");

                var thinkingList = await commands.ExecuteAsync(receipt, TestContext.Current.CancellationToken);
                Assert.Equal("command_thinking_listed", thinkingList.Disposition);
                Assert.Contains("Current thinking: \"high\".", thinkingList.Response, StringComparison.Ordinal);
                Assert.Equal("elevated", await ScalarAsync<string>(connectionString,
                    "SELECT reasoning_effort FROM conversations WHERE id=@id", conversation.Id));
                Assert.DoesNotContain("elevated", thinkingList.Response, StringComparison.Ordinal);
                Assert.Equal("secondary/model", Assert.Single(plugin.DiscoveredProviders).Model);
                plugin.DiscoveredProviders.Clear();

                var alias = await commands.ExecuteAsync(receipt with { Content = "elevated" },
                    TestContext.Current.CancellationToken);
                Assert.Equal("command_thinking_selected", alias.Disposition);
                Assert.Equal("high", await ScalarAsync<string>(connectionString,
                    "SELECT reasoning_effort FROM conversations WHERE id=@id", conversation.Id));
                Assert.Equal("secondary/model", Assert.Single(plugin.DiscoveredProviders).Model);
                plugin.DiscoveredProviders.Clear();

                var defaultThinking = await commands.ExecuteAsync(receipt with { Content = "default" },
                    TestContext.Current.CancellationToken);
                Assert.Equal("command_thinking_selected", defaultThinking.Disposition);
                Assert.Contains("default", defaultThinking.Response, StringComparison.Ordinal);
                Assert.True(await IsNullAsync(connectionString,
                    "SELECT reasoning_effort FROM conversations WHERE id=@id", conversation.Id));
                Assert.Equal("secondary/model", Assert.Single(plugin.DiscoveredProviders).Model);
                plugin.DiscoveredProviders.Clear();

                var unknown = await commands.ExecuteAsync(receipt with { Content = "invented" },
                    TestContext.Current.CancellationToken);
                Assert.Equal("command_thinking_rejected", unknown.Disposition);
                Assert.True(await IsNullAsync(connectionString,
                    "SELECT reasoning_effort FROM conversations WHERE id=@id", conversation.Id));
                plugin.DiscoveredProviders.Clear();

                var modelList = await commands.ExecuteAsync(receipt with { CommandName = "model" },
                    TestContext.Current.CancellationToken);
                Assert.Equal("command_model_listed", modelList.Disposition);
                Assert.Equal("secondary/model", Assert.Single(plugin.DiscoveredProviders).Model);
                plugin.DiscoveredProviders.Clear();
                foreach (var model in new[] { "configured-model", "secondary/model" })
                {
                    var changed = await commands.ExecuteAsync(receipt with { CommandName = "model", Content = model },
                        TestContext.Current.CancellationToken);
                    Assert.Equal("command_model_selected", changed.Disposition);
                    Assert.Equal(model, Assert.Single(plugin.DiscoveredProviders).Model);
                    Assert.Equal(model, await ScalarAsync<string>(connectionString,
                        "SELECT selected_model FROM conversations WHERE id=@id", conversation.Id));
                    Assert.True(await IsNullAsync(connectionString,
                        "SELECT reasoning_effort FROM conversations WHERE id=@id", conversation.Id));
                    plugin.DiscoveredProviders.Clear();
                }
                var unchangedProvider = await new ProviderRegistryStore(configuration).GetAsync(
                    owner.Id, providerId, TestContext.Current.CancellationToken);
                Assert.Equal("configured-model", unchangedProvider!.Model);
                Assert.Equal(providerId, await ScalarAsync<Guid>(connectionString,
                    "SELECT provider_id FROM conversations WHERE id=@id", conversation.Id));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }
    }
}
