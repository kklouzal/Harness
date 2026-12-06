using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexProviderReconciliationTests
{
    [PostgreSqlFact]
    public async Task AuthenticatedAccountRefresh_ConcurrentlyCreatesOneProviderFromLiveDefaultModel()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await InitializeOwnerAsync(connectionString, "codex-reconcile-create");
        var account = AuthenticatedAccount([
            Model("first-visible", isDefault: false),
            Model("upstream-default", isDefault: true)
        ]);
        try
        {
            await using var factory = Factory(connectionString, owner, account);
            using var client = factory.CreateClient();

            var responses = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => client.PostAsync(
                    "/api/account/providers/codex/refresh", null)));
            foreach (var response in responses)
            {
                using (response) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var providers = (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!;
            var codex = Assert.Single(providers, provider => provider.Type == ProviderTypes.Codex);
            Assert.Equal(CodexProviderReconciler.ManagedProviderName, codex.Name);
            Assert.Equal("upstream-default", codex.Model);
            Assert.True(codex.Enabled);
            // Ordered within this account's own registry, apart from the shared catalog.
            Assert.Equal(0, codex.DisplayOrder);

            using var modelsResponse = await client.GetAsync($"/api/providers/{codex.Id}/models");
            Assert.Equal(HttpStatusCode.OK, modelsResponse.StatusCode);
            var afterRefresh = (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!;
            Assert.Equal(codex.Id, Assert.Single(
                afterRefresh, provider => provider.Type == ProviderTypes.Codex).Id);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Reconciliation_AdoptsEarliestExistingCodexWithoutChurnAndPreservesOtherOwnersAndThreads()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await InitializeOwnerAsync(connectionString, "codex-reconcile-existing");
        var other = await InitializeOwnerAsync(connectionString, "codex-reconcile-foreign");
        var account = AuthenticatedAccount([
            Model("saved-valid", isDefault: false),
            Model("new-default", isDefault: true)
        ]);
        try
        {
            await using var ownerFactory = Factory(connectionString, owner, account);
            await using var otherFactory = Factory(connectionString, other, account);
            using var client = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();

            var adopted = await CreateCodexAsync(client, "User Codex A", "saved-valid", 0);
            var preserved = await CreateCodexAsync(client, "User Codex B", "new-default", 2);
            var foreign = await CreateCodexAsync(otherClient, "Foreign Codex", "saved-valid", 1);
            using (var setDefault = await client.PutAsync($"/api/providers/default-chat/{adopted.Id}", null))
                Assert.Equal(HttpStatusCode.NoContent, setDefault.StatusCode);
            var conversation = await PostgresTestSupport.CreateConversation(client);
            const string threadId = "thread-preserved-by-reconciliation";
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var disable = new NpgsqlCommand(
                    "UPDATE providers SET enabled=FALSE WHERE id=@id; UPDATE conversations SET provider_continuation_id=@thread, provider_continuation_fingerprint=repeat('a', 64) WHERE id=@conversation;",
                    connection);
                disable.Parameters.AddWithValue("id", adopted.Id);
                disable.Parameters.AddWithValue("thread", threadId);
                disable.Parameters.AddWithValue("conversation", conversation.Id);
                await disable.ExecuteNonQueryAsync();
            }

            using var response = await client.PostAsync(
                "/api/account/providers/codex/refresh", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var codexProviders = (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!
                .Where(provider => provider.Type == ProviderTypes.Codex).ToArray();
            Assert.Equal(2, codexProviders.Length);
            var reconciled = codexProviders.Single(provider => provider.Id == adopted.Id);
            Assert.Equal("User Codex A", reconciled.Name);
            Assert.Equal("saved-valid", reconciled.Model);
            Assert.True(reconciled.Enabled);
            Assert.Equal(preserved.Id, codexProviders.Single(provider => provider.Id == preserved.Id).Id);

            var foreignAfter = (await otherClient.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!
                .Single(provider => provider.Id == foreign.Id);
            Assert.Equal("Foreign Codex", foreignAfter.Name);
            Assert.Equal("saved-valid", foreignAfter.Model);

            await using var check = new NpgsqlConnection(connectionString);
            await check.OpenAsync();
            await using var thread = new NpgsqlCommand(
                "SELECT provider_continuation_id FROM conversations WHERE id=@id AND owner_user_id=@owner", check);
            thread.Parameters.AddWithValue("id", conversation.Id);
            thread.Parameters.AddWithValue("owner", owner.Id);
            Assert.Equal(threadId, await thread.ExecuteScalarAsync());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task UnauthenticatedOrUnavailableDiscovery_DoesNotFabricateProvider()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var unauthenticatedOwner = await InitializeOwnerAsync(connectionString, "codex-reconcile-unauthenticated");
        var unavailableOwner = await InitializeOwnerAsync(connectionString, "codex-reconcile-unavailable");
        var malformedOwner = await InitializeOwnerAsync(connectionString, "codex-reconcile-malformed");
        try
        {
            await using (var factory = Factory(connectionString, unauthenticatedOwner, new StubAccountService()))
            using (var client = factory.CreateClient())
            {
                using var response = await client.PostAsync(
                    "/api/account/providers/codex/refresh", null);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.DoesNotContain(
                    (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!,
                    provider => provider.Type == ProviderTypes.Codex);
            }

            var unavailable = AuthenticatedAccount([]);
            await AssertDiscoveryFailureCreatesNothingAsync(
                connectionString, unavailableOwner, unavailable, refreshFailed: false);

            var malformed = AuthenticatedAccount([
                Model("duplicate", false), Model("duplicate", true)
            ]);
            await AssertDiscoveryFailureCreatesNothingAsync(
                connectionString, malformedOwner, malformed);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(
                connectionString, unauthenticatedOwner.Id, unavailableOwner.Id, malformedOwner.Id);
        }
    }

    private static async Task AssertDiscoveryFailureCreatesNothingAsync(
        string connectionString,
        CurrentUser owner,
        ICodexAccountService accountService,
        bool refreshFailed = true)
    {
        await using var factory = Factory(connectionString, owner, accountService);
        using var client = factory.CreateClient();
        using var response = await client.PostAsync(
            "/api/account/providers/codex/refresh", null);
        // A failed check is the panel's to show: the last good state stays, marked as possibly out of date.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var view = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
            Assert.Equal(refreshFailed, view.RootElement.GetProperty("kinds").EnumerateArray().Single(kind => kind.GetProperty("kind").GetString() == ProviderTypes.Codex)
                .GetProperty("status").GetProperty("refreshFailed").GetBoolean());
        Assert.DoesNotContain(
            (await client.GetFromJsonAsync<ProviderResponse[]>("/api/providers"))!,
            provider => provider.Type == ProviderTypes.Codex);
    }

    private static DatabaseApplicationFactory Factory(
        string connectionString,
        CurrentUser owner,
        ICodexAccountService accountService) =>
        new(connectionString, owner, configureServices: services =>
        {
            NativeAdapters.UseInProcessWorker(services, new InProcessNativeWorker(accountService), durableMetadata: true);
            services.RemoveAll<LlamaCppSettings>();
            services.AddSingleton(new LlamaCppSettings(
                new Uri("http://provider.invalid/"), "test-model", TimeSpan.FromSeconds(30)));
        });

    private static StubAccountService AuthenticatedAccount(
        IReadOnlyList<CodexAppServerProtocol.Model> models) => new()
        {
            Status = new CodexAccountStatus("chatgpt", "owner@example.test", "plus", true, false),
            Models = models
        };

    private static CodexAppServerProtocol.Model Model(string id, bool isDefault) => new(
        id, id, null, null, null, id, "Supported model", null, false,
        [new CodexAppServerProtocol.ReasoningEffortOption("high", "High")],
        "high", ["text"], false, null, [], [], null, isDefault);

    private static async Task<ProviderResponse> CreateCodexAsync(
        HttpClient client,
        string name,
        string model,
        int displayOrder)
    {
        using var response = await client.PostAsJsonAsync("/api/providers", new
        {
            name,
            type = ProviderTypes.Codex,
            baseUrl = (string?)null,
            model,
            requestTimeoutSeconds = 120,
            enabled = true,
            displayOrder
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProviderResponse>())!;
    }

    private static Task<CurrentUser> InitializeOwnerAsync(string connectionString, string prefix)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["TestDatabase:IdentityKey"] = $"{prefix}-{Guid.NewGuid():N}",
                ["TestDatabase:DisplayName"] = prefix,
                ["LlamaCpp:BaseUrl"] = $"https://{prefix}.invalid/root",
                ["LlamaCpp:Model"] = $"{prefix}-model",
                ["LlamaCpp:RequestTimeoutSeconds"] = "30"
            }).Build();
        return TestDatabase.InitializeAsync(configuration);
    }

    private sealed class StubAccountService : ICodexAccountService
    {
        internal CodexAccountStatus Status { get; init; } = new(null, null, null, null, true);
        internal IReadOnlyList<CodexAppServerProtocol.Model> Models { get; init; } = [];

        public Task<CodexLoginCompletion> CancelLoginAsync(
            string loginId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexAccountStatus> ReadAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Status);

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CodexAppServerProtocol.ModelListResponse(Models, null));

        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId,
            TimeSpan wait,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed record ProviderResponse(
        Guid Id,
        string Name,
        string Type,
        string Model,
        bool Enabled,
        int DisplayOrder);
}
