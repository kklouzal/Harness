using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The eBay keyset's storage, service and Settings endpoints (docs/ebay.md). ebay_settings is one row per instance, so every
/// test uses a schema of its own: a keyset enabled here must never offer ebay_search to a class running beside it.
/// </summary>
public sealed class EbaySettingsPostgreSqlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal sealed class Instance : IAsyncDisposable
    {
        internal PrivatePostgresSchema Schema { get; } = new();
        internal CurrentUser Owner { get; private set; } = null!;
        internal EbaySettingsStore Store { get; private set; } = null!;
        internal EbayService Service { get; private set; } = null!;
        internal EbayTests.Fake Fake { get; } = new();
        internal string ConnectionString => Schema.ConnectionString;

        internal static async Task<Instance> CreateAsync(CredentialProtector? protector = null)
        {
            var instance = new Instance();
            await instance.Schema.InitializeAsync();
            var configuration = PostgresTestSupport.Configuration(instance.ConnectionString, $"ebay-{Guid.NewGuid():N}", "eBay owner");
            instance.Owner = await TestDatabase.InitializeAsync(configuration, Token);
            instance.Store = new(configuration, protector ?? new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
            instance.Service = new(instance.Store, instance.Fake.Client, instance.Fake.Clock);
            return instance;
        }

        internal Task<EbaySettingsResponse> Configure(bool enabled = true, Guid? revision = null) => Service.UpdateAsync(Owner.Id,
            new(revision ?? Guid.Empty, enabled, "EBAY_US", "replace", EbayTests.Fake.Id, EbayTests.Fake.Secret), Token);

        internal async Task<bool> OfferedAsync()
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync(Token);
            return await EbaySettingsStore.ConfiguredAsync(connection, null, Token);
        }

        public async ValueTask DisposeAsync() { Fake.Dispose(); await Schema.DisposeAsync(); }
    }

    [PostgreSqlFact]
    public async Task TheSecretIsStoredEncryptedRevisionsConflictAndOnlyAnEnabledKeysetOffersTheTool()
    {
        await using var instance = await Instance.CreateAsync();
        var initial = await instance.Service.SettingsAsync(Token);
        Assert.Equal(Guid.Empty, initial.Settings.Revision); Assert.Equal("unconfigured", initial.Availability.State);
        Assert.Equal("EBAY_US", initial.Settings.Marketplace); Assert.Contains("EBAY_GB", initial.Settings.Marketplaces);
        Assert.False(await instance.OfferedAsync());

        // Enabling needs a keyset; a replacement needs both parts.
        Assert.Equal("invalid_settings", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(Guid.Empty, true, "EBAY_US"), Token))).Code);
        Assert.Equal("invalid_settings", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(Guid.Empty, false, "EBAY_US", "replace", EbayTests.Fake.Id, null), Token))).Code);
        Assert.Equal("invalid_settings", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(Guid.Empty, false, "EBAY_XX", "replace", EbayTests.Fake.Id, EbayTests.Fake.Secret), Token))).Code);
        Assert.Equal("invalid_settings", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(Guid.Empty, false, "EBAY_US", "replace", EbayTests.Fake.Id, "has space"), Token))).Code);

        var saved = await instance.Configure(enabled: false);
        Assert.Equal(EbayTests.Fake.Id, saved.Settings.ClientId); Assert.True(saved.Settings.SecretConfigured);
        Assert.Equal("disabled", saved.Availability.State);
        Assert.DoesNotContain(EbayTests.Fake.Secret, JsonSerializer.Serialize(saved), StringComparison.Ordinal);
        Assert.False(await instance.OfferedAsync());
        await using (var connection = new NpgsqlConnection(instance.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("SELECT protected_client_secret FROM ebay_settings", connection);
            var stored = (byte[])(await command.ExecuteScalarAsync(Token))!;
            Assert.Equal(-1, stored.AsSpan().IndexOf(Encoding.UTF8.GetBytes(EbayTests.Fake.Secret)));
            await using var audit = new NpgsqlCommand("SELECT metadata::text FROM account_audit_events WHERE action='ebay.settings.save'", connection);
            Assert.DoesNotContain(EbayTests.Fake.Secret, (string)(await audit.ExecuteScalarAsync(Token))!, StringComparison.Ordinal);
        }
        var read = await instance.Store.ReadAsync(decrypt: true, Token);
        Assert.Equal(EbayTests.Fake.Secret, read.Credentials!.ClientSecret);
        Assert.Equal(EbayTests.Fake.Id, read.Credentials.ClientId);

        // A stale revision changes nothing.
        Assert.Equal("settings_conflict", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(Guid.Empty, false, "EBAY_US", "remove"), Token))).Code);
        // Keep: marketplace and switch change, the keyset stays.
        var enabled = await instance.Service.UpdateAsync(instance.Owner.Id, new(saved.Settings.Revision, true, "EBAY_GB"), Token);
        Assert.True(await instance.OfferedAsync());
        Assert.Equal(EbayTests.Fake.Secret, (await instance.Store.ReadAsync(decrypt: true, Token)).Credentials!.ClientSecret);
        Assert.Equal("EBAY_GB", enabled.Settings.Marketplace);
        // Remove: the keyset goes, and so does the offer.
        Assert.Equal("invalid_settings", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.UpdateAsync(instance.Owner.Id,
            new(enabled.Settings.Revision, true, "EBAY_GB", "remove"), Token))).Code);
        var removed = await instance.Service.UpdateAsync(instance.Owner.Id, new(enabled.Settings.Revision, false, "EBAY_GB", "remove"), Token);
        Assert.Null(removed.Settings.ClientId); Assert.False(removed.Settings.SecretConfigured);
        Assert.False(await instance.OfferedAsync());
        Assert.Null((await instance.Store.ReadAsync(decrypt: true, Token)).Credentials);
    }

    [PostgreSqlFact]
    public async Task ACiphertextFromAnotherKeyOrClientIdIsReportedNotUsed()
    {
        await using var instance = await Instance.CreateAsync();
        await instance.Configure();
        // The secret is bound to its Client ID: a row edited to another one cannot be decrypted.
        await using (var connection = new NpgsqlConnection(instance.ConnectionString))
        {
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand("UPDATE ebay_settings SET client_id='Someone-Else'", connection);
            await command.ExecuteNonQueryAsync(Token);
        }
        var failure = await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token));
        Assert.Equal("credential_storage_unavailable", failure.Code);
        Assert.Equal(0, instance.Fake.Searches);
        // Without any credential key nothing can be saved.
        await using var keyless = await Instance.CreateAsync(new CredentialProtector(new ConfigurationBuilder().Build()));
        Assert.Equal("credential_storage_unavailable", (await Assert.ThrowsAsync<EbayException>(() => keyless.Configure())).Code);
    }

    [PostgreSqlFact]
    public async Task TheServiceRefusesUnconfiguredOrDisabledUseHonoursRateLimitsAndTheTestWorksWhileDisabled()
    {
        await using var instance = await Instance.CreateAsync();
        Assert.Equal("not_configured", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token))).Code);
        var saved = await instance.Configure(enabled: false);
        Assert.Equal("disabled", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token))).Code);
        Assert.Equal(0, instance.Fake.Searches);

        // The test forces a fresh token and one one-result search, and records success for this revision only.
        var tested = await instance.Service.TestAsync(saved.Settings.Revision, Token);
        Assert.Equal("available", tested.Availability.State); Assert.NotNull(tested.Availability.CheckedAt);
        Assert.Equal(1, instance.Fake.Mints); Assert.Equal(1, instance.Fake.Searches);
        Assert.Equal("settings_changed", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.TestAsync(Guid.NewGuid(), Token))).Code);
        await instance.Service.TestAsync(saved.Settings.Revision, Token);
        Assert.Equal(2, instance.Fake.Mints);

        var enabled = await instance.Service.UpdateAsync(instance.Owner.Id, new(saved.Settings.Revision, true, "EBAY_US"), Token);
        Assert.Equal("configured", enabled.Availability.State);
        var result = JsonDocument.Parse(await instance.Service.ExecuteAsync(new("camera"), Token));
        Assert.Equal("EBAY_US", result.RootElement.GetProperty("marketplace").GetString());
        Assert.Equal(3, instance.Fake.Mints); // A save forgets the cached token.

        // After eBay reports its limit, calls fail locally until retry_at.
        instance.Fake.SearchResponse = _ => new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        var limited = await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token));
        Assert.Equal("rate_limited", limited.Code);
        var searches = instance.Fake.Searches;
        var local = await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token));
        Assert.Equal("rate_limited", local.Code); Assert.Equal(limited.RetryAt, local.RetryAt);
        Assert.Equal(searches, instance.Fake.Searches);
        Assert.Equal("rate_limited", (await instance.Service.SettingsAsync(Token)).Availability.State);
        // The window belongs to the keyset: a save that keeps it (here, the marketplace) does not reopen eBay.
        var switched = await instance.Service.UpdateAsync(instance.Owner.Id, new(enabled.Settings.Revision, true, "EBAY_GB"), Token);
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token))).Code);
        Assert.Equal(searches, instance.Fake.Searches);
        await instance.Service.UpdateAsync(instance.Owner.Id, new(switched.Settings.Revision, true, "EBAY_US"), Token);
        instance.Fake.Clock.Advance(EbayClient.DefaultRateLimitWait + TimeSpan.FromSeconds(1));
        instance.Fake.SearchResponse = _ => new(HttpStatusCode.OK) { Content = new StringContent("""{"total":0}""", Encoding.UTF8, "application/json") };
        Assert.Contains("\"total\":0", await instance.Service.ExecuteAsync(new("camera"), Token), StringComparison.Ordinal);
        // Another keyset saved while a request with the old one is under way does not inherit that request's refusal.
        var before = await instance.Service.SettingsAsync(Token);
        instance.Fake.SearchResponse = _ =>
        {
            instance.Service.UpdateAsync(instance.Owner.Id, new(before.Settings.Revision, true, "EBAY_US", "replace", "Other-Client-Id", EbayTests.Fake.Secret), Token)
                .GetAwaiter().GetResult();
            return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        };
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new("camera"), Token))).Code);
        instance.Fake.SearchResponse = _ => new(HttpStatusCode.OK) { Content = new StringContent("""{"total":0}""", Encoding.UTF8, "application/json") };
        Assert.Contains("\"total\":0", await instance.Service.ExecuteAsync(new("camera"), Token), StringComparison.Ordinal);
        // A refused item says nothing about the keyset: the status stays available.
        instance.Fake.ItemResponse = _ => new(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        Assert.Equal("not_found", (await Assert.ThrowsAsync<EbayException>(() => instance.Service.ExecuteAsync(new(null, "v1|1|0"), Token))).Code);
        Assert.Equal("available", (await instance.Service.SettingsAsync(Token)).Availability.State);
    }

    [PostgreSqlFact]
    public async Task TheSettingsEndpointsNeverReturnTheSecretAndRefuseUnknownFieldsAndStaleRevisions()
    {
        await using var instance = await Instance.CreateAsync();
        await using var app = new DatabaseApplicationFactory(instance.ConnectionString, instance.Owner, configureServices: services =>
        {
            services.RemoveAll<EbaySettingsStore>(); services.AddSingleton(instance.Store);
            services.RemoveAll<EbayService>(); services.AddSingleton(instance.Service);
        });
        using var client = app.CreateClient();
        using var first = await client.GetAsync("/api/ebay/settings", Token);
        first.EnsureSuccessStatusCode(); Assert.True(first.Headers.CacheControl!.NoStore);
        using var unknown = await client.PutAsJsonAsync("/api/ebay/settings", new
        {
            expectedRevision = Guid.Empty,
            enabled = false,
            marketplace = "EBAY_US",
            credentialAction = "replace",
            clientId = EbayTests.Fake.Id,
            clientSecret = "PRIVATE_REJECTED",
            owner = Guid.NewGuid()
        }, Token);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.DoesNotContain("PRIVATE_REJECTED", await unknown.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        using var saved = await client.PutAsJsonAsync("/api/ebay/settings", new
        {
            expectedRevision = Guid.Empty,
            enabled = true,
            marketplace = "EBAY_US",
            credentialAction = "replace",
            clientId = EbayTests.Fake.Id,
            clientSecret = EbayTests.Fake.Secret
        }, Token);
        saved.EnsureSuccessStatusCode();
        var body = await saved.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain(EbayTests.Fake.Secret, body, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(body);
        var settings = document.RootElement.GetProperty("settings");
        Assert.True(settings.GetProperty("secretConfigured").GetBoolean());
        Assert.Equal(EbayTests.Fake.Id, settings.GetProperty("clientId").GetString());
        var revision = settings.GetProperty("revision").GetGuid();
        using var tested = await client.PostAsJsonAsync("/api/ebay/test", new { expectedRevision = revision }, Token);
        tested.EnsureSuccessStatusCode();
        Assert.DoesNotContain(EbayTests.Fake.Secret, await tested.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
        Assert.Equal(1, instance.Fake.Searches);
        using var stale = await client.PutAsJsonAsync("/api/ebay/settings", new
        { expectedRevision = Guid.Empty, enabled = false, marketplace = "EBAY_US", credentialAction = "remove" }, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var staleTest = await client.PostAsJsonAsync("/api/ebay/test", new { expectedRevision = Guid.NewGuid() }, Token);
        Assert.Equal(HttpStatusCode.Conflict, staleTest.StatusCode);
        Assert.NotNull((await instance.Store.ReadAsync(decrypt: false, Token)).Credentials);
    }
}

public sealed partial class RunWorkerPostgreSqlTests
{
    // ebay_search through the real worker pipeline: offered from the database, executed, paired and persisted.
    private static async Task ExerciseEbay(bool inline, bool fail)
    {
        await using var schema = new PrivatePostgresSchema();
        var fixture = await CreatePrivateInstanceFixture(schema);
        using var fake = new EbayTests.Fake();
        var store = new EbaySettingsStore(PostgresTestSupport.Configuration(fixture.ConnectionString, $"ebay-{Guid.NewGuid():N}", "eBay"),
            new CredentialProtector(RandomNumberGenerator.GetBytes(32)));
        var service = new EbayService(store, fake.Client, fake.Clock);
        await service.UpdateAsync(fixture.UserId, new(Guid.Empty, true, "EBAY_US", "replace", EbayTests.Fake.Id, EbayTests.Fake.Secret), TestContext.Current.CancellationToken);
        if (fail) fake.SearchResponse = _ => new(HttpStatusCode.Forbidden) { Content = new StringContent(EbayTests.Fake.Secret + " PRIVATE_PROVIDER_ERROR") };
        const string arguments = """{"query":"film camera","max_price":200}""";
        var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
        var turns = 0;
        var executor = new DelegateTurnExecutor(async (_, request, token) =>
        {
            turns++;
            Assert.Equal(EbayTool.Name, request.Tools![^1].Name);
            if (turns == 1)
            {
                if (!inline) return new(null, null, null, null, [new("ebay-call", EbayTool.Name, arguments)], new(null, null, null), HarnessFinishReason.ToolCalls);
                var result = await request.OrderedToolCallback!(new(new("ebay-call", EbayTool.Name, arguments), []), token);
                Assert.Equal(!fail, result.Success);
                AssertEbayPayload(result.Content, fail);
            }
            else
            {
                var tool = Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId == "ebay-call");
                AssertEbayPayload(tool.Content!, fail);
            }
            return new(null, null, "Done.", null, [], new(null, null, null), HarnessFinishReason.Completed);
        }, providerType: claim.ProviderType);
        await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor, new WebMetrics(),
            inline ? ProviderCapabilities.Chat | ProviderCapabilities.InlineToolExecution : ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
            cancellationToken: TestContext.Current.CancellationToken,
            runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), ebay: service);
        Assert.Equal(inline ? 1 : 2, turns); Assert.Equal(1, fake.Searches);
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SELECT status,provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='ebay_search'", connection);
        command.Parameters.AddWithValue("run", fixture.RunId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(fail ? "execution_failed" : "succeeded", reader.GetString(0));
        AssertEbayPayload(reader.GetString(1), fail);
    }

    private static void AssertEbayPayload(string content, bool failed)
    {
        Assert.DoesNotContain(EbayTests.Fake.Secret, content, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_PROVIDER_ERROR", content, StringComparison.Ordinal);
        Assert.DoesNotContain("TOKEN", content, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(content);
        if (failed)
        {
            Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
            Assert.Equal("access_denied", json.RootElement.GetProperty("code").GetString());
        }
        else Assert.NotEmpty(json.RootElement.GetProperty("results").EnumerateArray());
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups, with a schema of its own per test (the keyset is per instance).</summary>
    public sealed class EbayIntegrationCases
    {
        [PostgreSqlFact]
        public Task DeferredEbaySearchIsOfferedExecutedAndPersisted() => ExerciseEbay(false, false);

        [PostgreSqlFact]
        public Task InlineEbayFailureIsAFailedToolReplyWithoutEbayText() => ExerciseEbay(true, true);
    }
}
