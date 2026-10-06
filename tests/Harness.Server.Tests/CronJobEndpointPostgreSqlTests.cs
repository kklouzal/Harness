using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CronJobEndpointPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task InvalidTextIsRejectedBeforeProviderLookupOrScheduleMutation()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-text-{Guid.NewGuid():N}", "Cron Text Boundary User");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner);
            using var client = factory.CreateClient();
            foreach (var field in new[] { "prompt", "model", "reasoningEffort" })
            {
                var body = new Dictionary<string, object?>
                {
                    ["prompt"] = "Inspect workspace",
                    ["intervalSeconds"] = 60,
                    ["maxRunDurationSeconds"] = 60,
                    ["isolated"] = true,
                    ["oneShot"] = false,
                    ["providerId"] = Guid.NewGuid(),
                    ["model"] = "test-model",
                    ["reasoningEffort"] = null,
                    [field] = "invalid\0text"
                };
                using var response = await client.PostAsJsonAsync(
                    $"/api/agents/{Guid.NewGuid()}/cron-jobs", body);
                // Unknown resource/provider would be 404 if validation let the
                // malformed durable text reach the read/mutation boundary.
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CrudIsOwnerScopedValidatedAndDoesNotExposeHiddenSchedulePhase()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(
            connectionString, $"cron-api-{Guid.NewGuid():N}", "Cron API User");
        var owner = await DatabaseInitializer.InitializeAsync(configuration);
        var otherConfiguration = PostgresTestSupport.Configuration(
            connectionString, $"cron-api-other-{Guid.NewGuid():N}", "Other Cron API User");
        var other = await DatabaseInitializer.InitializeAsync(otherConfiguration);
        try
        {
            var handler = new ModelCatalogHandler();
            await using var factory = new DatabaseApplicationFactory(
                connectionString, owner, configureServices: services =>
                {
                    services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => handler);
                });
            using var client = factory.CreateClient();
            using var agentResponse = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "Scheduled agent",
                systemPrompt = "Work carefully."
            });
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>())!;
            var provider = await new ProviderRegistryStore(configuration)
                .GetDefaultChatAsync(owner.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(provider);

            using var create = await client.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/cron-jobs", new
                {
                    prompt = "Inspect the workspace.",
                    intervalSeconds = 3_600,
                    maxRunDurationSeconds = 600,
                    isolated = true,
                    oneShot = true,
                    providerId = provider.Id,
                    model = provider.Model,
                    reasoningEffort = (string?)null
                });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            var jobId = created.RootElement.GetProperty("id").GetGuid();
            Assert.False(created.RootElement.TryGetProperty("scheduleOffsetSeconds", out _));
            Assert.Equal("Inspect the workspace.",
                created.RootElement.GetProperty("prompt").GetString());
            Assert.True(created.RootElement.GetProperty("isolated").GetBoolean());
            Assert.True(created.RootElement.GetProperty("oneShot").GetBoolean());

            await using (var otherFactory = new DatabaseApplicationFactory(
                connectionString, other))
            using (var otherClient = otherFactory.CreateClient())
            {
                using var hiddenList = await otherClient.GetAsync(
                    $"/api/agents/{agent.Id}/cron-jobs");
                Assert.Equal(HttpStatusCode.NotFound, hiddenList.StatusCode);
                using var hiddenDelete = await otherClient.DeleteAsync(
                    $"/api/cron-jobs/{jobId}");
                Assert.Equal(HttpStatusCode.NotFound, hiddenDelete.StatusCode);
            }

            using var update = await client.PutAsJsonAsync($"/api/cron-jobs/{jobId}", new
            {
                prompt = "Inspect and report.",
                intervalSeconds = 7_200,
                maxRunDurationSeconds = 1_200,
                isolated = false,
                oneShot = false,
                providerId = provider.Id,
                model = provider.Model,
                reasoningEffort = (string?)null,
                expectedRevision = 0
            });
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            using var updated = JsonDocument.Parse(await update.Content.ReadAsStringAsync());
            Assert.Equal(1, updated.RootElement.GetProperty("revision").GetInt64());
            Assert.False(updated.RootElement.GetProperty("isolated").GetBoolean());
            Assert.False(updated.RootElement.GetProperty("oneShot").GetBoolean());

            using var list = await client.GetAsync($"/api/agents/{agent.Id}/cron-jobs");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var listed = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            Assert.Single(listed.RootElement.EnumerateArray());
            Assert.Equal("Inspect and report.", listed.RootElement[0]
                .GetProperty("prompt").GetString());

            using var delete = await client.DeleteAsync($"/api/cron-jobs/{jobId}");
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            using var afterDelete = await client.GetAsync(
                $"/api/agents/{agent.Id}/cron-jobs");
            using var empty = JsonDocument.Parse(await afterDelete.Content.ReadAsStringAsync());
            Assert.Empty(empty.RootElement.EnumerateArray());
            Assert.Contains("/v1/models", handler.Paths);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private sealed class ModelCatalogHandler : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var json = path.EndsWith("/v1/models", StringComparison.Ordinal)
                ? "{\"data\":[{\"id\":\"test-model\",\"n_ctx\":8192}]}"
                : "{\"n_ctx\":8192}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
