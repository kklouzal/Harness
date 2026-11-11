using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeSettingsEndpointTests
{
    [Fact]
    public async Task MissingExpectedRevisionIsRejectedBeforeProviderLookupOrMutation()
    {
        var handler = new MetadataHandler();
        var store = new MemoryRuntimeSettingsStore();
        await using var factory = new SettingsFactory(store, handler);
        using var client = factory.CreateClient();
        var before = await client.GetFromJsonAsync<RuntimeSettings>("/api/settings");
        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 1024,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(before, await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));
    }

    [Theory]
    [InlineData("reservedCompletionTokens")]
    [InlineData("foregroundExecTimeoutSeconds")]
    [InlineData("backgroundExecTimeoutSeconds")]
    [InlineData("interactiveSessionLimit")]
    [InlineData("archiveSummaryTargetCharacters")]
    [InlineData("recentSummaryTargetCharacters")]
    [InlineData("expectedRevision")]
    public async Task NumericStringsAreRejectedBeforeProviderLookupOrSettingsMutation(string field)
    {
        var handler = new MetadataHandler();
        var store = new MemoryRuntimeSettingsStore();
        await using var factory = new SettingsFactory(store, handler);
        using var client = factory.CreateClient();
        var before = await client.GetFromJsonAsync<RuntimeSettings>("/api/settings");
        var body = new Dictionary<string, object>
        {
            ["reservedCompletionTokens"] = 1024,
            ["foregroundExecTimeoutSeconds"] = 900,
            ["backgroundExecTimeoutSeconds"] = 3600,
            ["interactiveSessionLimit"] = 3,
            ["archiveSummaryTargetCharacters"] = 4096,
            ["recentSummaryTargetCharacters"] = 8192,
            ["expectedRevision"] = 0
        };
        body[field] = body[field].ToString()!;
        using var response = await client.PutAsJsonAsync("/api/settings", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(before, await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));
    }

    [Fact]
    public async Task PutAllowsCodexDefaultWithoutHttpMetadataResolution()
    {
        var store = new MemoryRuntimeSettingsStore();
        var handler = new MetadataHandler();
        var codex = new ProviderConfig(
            Guid.NewGuid(),
            TestApplicationFactory.User.Id,
            "Codex subscription",
            ProviderTypes.Codex,
            null,
            "gpt-codex",
            TimeSpan.FromSeconds(30),
            true,
            0);
        await using var factory = new SettingsFactory(store, handler, codex);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 8192,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 7200,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 2048,
            recentSummaryTargetCharacters = 4096,
            goalLedgerMaxTokens = 12000,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
        var saved = await response.Content.ReadFromJsonAsync<RuntimeSettings>();
        Assert.Equal(8192, saved?.ReservedCompletionTokens);
        Assert.Equal(2048, saved?.ArchiveSummaryTargetCharacters);
        Assert.Equal(4096, saved?.RecentSummaryTargetCharacters);
        Assert.Equal(12000, saved?.GoalLedgerMaxTokens);
    }

    [Fact]
    public async Task GetPutRoundTripUsesRevisionAndInstanceDefaultProviderValidation()
    {
        var store = new MemoryRuntimeSettingsStore();
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(store, handler);
        using var client = factory.CreateClient();

        Assert.Equal(new RuntimeSettings(4096, 900, 3600, 3, 4096, 8192, 0, GoalLedgerMode: "disabled"),
            await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));

        using var update = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 1024,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 7200,
            interactiveSessionLimit = 5,
            archiveSummaryTargetCharacters = 2048,
            recentSummaryTargetCharacters = 4096,
            goalLedgerMaxTokens = 12000,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await update.Content.ReadFromJsonAsync<RuntimeSettings>();
        Assert.Equal(1024, updated?.ReservedCompletionTokens);
        Assert.Equal(5, updated?.InteractiveSessionLimit);
        Assert.Equal(2048, updated?.ArchiveSummaryTargetCharacters);
        Assert.Equal(4096, updated?.RecentSummaryTargetCharacters);
        Assert.Equal(updated, await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));

        using var stale = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 2048,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 7200,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(
            "Settings changed since they were loaded. Refresh and try again.",
            (await stale.Content.ReadFromJsonAsync<SettingsErrorResponse>())?.Error);

        using var impossible = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 5000,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 7200,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 1
        });
        Assert.Equal(HttpStatusCode.BadRequest, impossible.StatusCode);
        Assert.Equal(updated, await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"));
        using var olderClientUpdate = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 2048,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 7200,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 1
        });
        Assert.Equal(HttpStatusCode.OK, olderClientUpdate.StatusCode);
        Assert.Equal(12000, (await olderClientUpdate.Content.ReadFromJsonAsync<RuntimeSettings>())?.GoalLedgerMaxTokens);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, request =>
            Assert.StartsWith("http://durable-provider.invalid/current/", request.AbsoluteUri, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PutRejectsStaticBoundsBeforeProviderLookup()
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 0,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData(0, 3600, "Foreground exec timeout seconds must be from 1 to 86400.")]
    [InlineData(86401, 3600, "Foreground exec timeout seconds must be from 1 to 86400.")]
    [InlineData(900, 0, "Background exec timeout seconds must be from 1 to 604800.")]
    [InlineData(900, 604801, "Background exec timeout seconds must be from 1 to 604800.")]
    public async Task PutRejectsExecTimeoutBoundsBeforeProviderLookup(
        int foregroundSeconds,
        int backgroundSeconds,
        string expectedError)
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = foregroundSeconds,
            backgroundExecTimeoutSeconds = backgroundSeconds,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedError, (await response.Content.ReadFromJsonAsync<SettingsErrorResponse>())?.Error);
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData(511, 8192, "Archive summary target characters must be from 512 to 32768.")]
    [InlineData(4096, 32769, "Recent summary target characters must be from 512 to 32768.")]
    [InlineData(8192, 4096, "Recent summary target characters must be greater than or equal to the archive target.")]
    public async Task PutRejectsSummaryTargetBoundsBeforeProviderLookup(
        int archiveCharacters,
        int recentCharacters,
        string expectedError)
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = archiveCharacters,
            recentSummaryTargetCharacters = recentCharacters,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedError,
            (await response.Content.ReadFromJsonAsync<SettingsErrorResponse>())?.Error);
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public async Task PutRejectsInteractiveSessionLimitBeforeProviderLookup(int limit)
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();

        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = limit,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Interactive session limit must be from 1 to 8.",
            (await response.Content.ReadFromJsonAsync<SettingsErrorResponse>())?.Error);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task AuxiliaryControlsPreserveDeploymentDefaultAndUpdateStatusWithoutRestart()
    {
        var store = new MemoryRuntimeSettingsStore();
        await using var factory = new SettingsFactory(store, goalMode: "active-canary");
        using var client = factory.CreateClient();
        var current = (await client.GetFromJsonAsync<RuntimeSettings>("/api/settings"))!;
        Assert.Equal("activeCanary", current.GoalLedgerMode);
        Assert.False(current.GoalLedgerEnableThinking);
        Assert.False(current.CompactionEnableThinking);
        Assert.True(current.GoalLedgerPromptCaching);
        Assert.True(current.CompactionPromptCaching);
        Assert.True(current.MemoryPromptCaching);
        Assert.True(current.SkillLearningPromptCaching);
        foreach (var mode in new[] { "active", "shadow", "disabled", "activeCanary" })
        {
            using var response = await client.PutAsJsonAsync("/api/settings", new
            {
                current.ReservedCompletionTokens,
                current.ForegroundExecTimeoutSeconds,
                current.BackgroundExecTimeoutSeconds,
                current.InteractiveSessionLimit,
                current.ArchiveSummaryTargetCharacters,
                current.RecentSummaryTargetCharacters,
                expectedRevision = current.Revision,
                goalLedgerMode = mode,
                goalLedgerEnableThinking = true,
                compactionEnableThinking = true,
                goalLedgerPromptCaching = true,
                compactionPromptCaching = true,
                memoryPromptCaching = true,
                skillLearningPromptCaching = true
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            current = (await response.Content.ReadFromJsonAsync<RuntimeSettings>())!;
            Assert.Equal(mode, current.GoalLedgerMode);
            Assert.True(current.GoalLedgerEnableThinking);
            Assert.True(current.CompactionEnableThinking);
            Assert.True(current.GoalLedgerPromptCaching);
            Assert.True(current.CompactionPromptCaching);
            Assert.True(current.MemoryPromptCaching);
            Assert.True(current.SkillLearningPromptCaching);
            var status = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/goal-ledger/status");
            Assert.Equal(mode, status.GetProperty("mode").GetString());
            Assert.Equal(mode != "disabled", status.GetProperty("observes").GetBoolean());
            Assert.Equal(mode == "active", status.GetProperty("activeForAll").GetBoolean());
        }
        using var legacyUpdate = await client.PutAsJsonAsync("/api/settings", new
        {
            current.ReservedCompletionTokens,
            current.ForegroundExecTimeoutSeconds,
            current.BackgroundExecTimeoutSeconds,
            current.InteractiveSessionLimit,
            current.ArchiveSummaryTargetCharacters,
            current.RecentSummaryTargetCharacters,
            expectedRevision = current.Revision
        });
        Assert.Equal(HttpStatusCode.OK, legacyUpdate.StatusCode);
        var preserved = (await legacyUpdate.Content.ReadFromJsonAsync<RuntimeSettings>())!;
        Assert.Equal(current with { Revision = current.Revision + 1 }, preserved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ACTIVE")]
    [InlineData("unknown")]
    public async Task InvalidGoalModeIsRejectedBeforeProviderLookup(string mode)
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new(), handler);
        using var client = factory.CreateClient();
        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0,
            goalLedgerMode = mode
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
    }

    private sealed class SettingsFactory(
        MemoryRuntimeSettingsStore store,
        MetadataHandler? handler = null,
        ProviderConfig? provider = null,
        string goalMode = "disabled") : HarnessWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = NoDatabase,
                    ["GoalLedger:Mode"] = goalMode,
                    ["GoalLedger:CanaryOwnerIds"] = TestApplicationFactory.User.Id.ToString(),
                    ["LlamaCpp:BaseUrl"] = "http://provider.invalid/prefix/",
                    ["LlamaCpp:Model"] = "test-model",
                    ["LlamaCpp:RequestTimeoutSeconds"] = "120"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<CurrentIdentity>();
                services.RemoveAll<IProviderRegistryReader>();
                services.RemoveAll<IRuntimeSettingsStore>();
                services.RemoveAll<IRuntimeSettingsAccessor>();
                // Runtime settings are instance policy.
                services.AddSingleton(new CurrentIdentity(TestApplicationFactory.User with { Role = AccountRoles.Administrator }));
                services.AddSingleton<IProviderRegistryReader>(new StaticProviderRegistryReader(provider));
                services.AddSingleton<IRuntimeSettingsStore>(store);
                services.AddSingleton<IRuntimeSettingsAccessor>(store);
                // The static registry above has no credential columns behind it.
                services.AddSingleton<IProviderCredentialSource>(NoProviderCredentials.Instance);
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler ?? new MetadataHandler());
            });
        }
    }

    private sealed class StaticProviderRegistryReader(ProviderConfig? configuredProvider = null) : IProviderRegistryReader
    {
        private static readonly ProviderConfig DefaultProvider = new(
            Guid.Parse("97b57c30-22d6-4cf2-896f-e19133d01b10"),
            null,
            "Durable default",
            ProviderTypes.LlamaCpp,
            new Uri("http://durable-provider.invalid/current/"),
            "durable-model",
            TimeSpan.FromSeconds(30),
            true,
            0);
        private readonly ProviderConfig _provider = configuredProvider ?? DefaultProvider;

        public Task<ProviderConfig?> GetAsync(
            Guid ownerUserId,
            Guid providerId,
            CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(_provider);

        public Task<ProviderConfig?> GetDefaultChatAsync(
            Guid ownerUserId,
            CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(_provider);

        public Task<ProviderConfig?> GetInstanceDefaultChatAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProviderConfig?>(_provider);

        public Task<ProviderConfig?> GetDefaultCompactionAsync(
            Guid ownerUserId,
            CancellationToken cancellationToken) => Task.FromResult<ProviderConfig?>(_provider);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(131073)]
    public async Task PutRejectsInvalidGoalLedgerBudgetBeforeProviderLookup(int tokens)
    {
        var handler = new MetadataHandler();
        await using var factory = new SettingsFactory(new MemoryRuntimeSettingsStore(), handler);
        using var client = factory.CreateClient();
        using var response = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = 900,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            goalLedgerMaxTokens = tokens,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task OnlyAChangedHeadroomAsksTheChatDefaultForItsContextWindow()
    {
        var store = new MemoryRuntimeSettingsStore();
        var handler = new MetadataHandler { Failing = true };
        await using var factory = new SettingsFactory(store, handler);
        using var client = factory.CreateClient();

        // Another setting with the stored headroom: saved without asking the provider anything.
        using var other = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 4096,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 0
        });
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(1200, (await other.Content.ReadFromJsonAsync<RuntimeSettings>())?.ForegroundExecTimeoutSeconds);
        Assert.Equal(0, handler.RequestCount);

        // A changed headroom is the one case that asks for the context window. This provider type reports an
        // unreachable server as an unknown window, so the save goes through without a maximum to check against.
        using var headroom = await client.PutAsJsonAsync("/api/settings", new
        {
            reservedCompletionTokens = 2048,
            foregroundExecTimeoutSeconds = 1200,
            backgroundExecTimeoutSeconds = 3600,
            interactiveSessionLimit = 3,
            archiveSummaryTargetCharacters = 4096,
            recentSummaryTargetCharacters = 8192,
            expectedRevision = 1
        });
        Assert.Equal(HttpStatusCode.OK, headroom.StatusCode);
        Assert.True(handler.RequestCount > 0);
    }

    private sealed class MemoryRuntimeSettingsStore : IRuntimeSettingsStore
    {
        private RuntimeSettings _value = new(4096, 900, 3600, 3, 4096, 8192, 0);

        public Task<RuntimeSettings> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_value);

        public Task<RuntimeSettings?> UpdateAsync(
            int reservedCompletionTokens,
            int foregroundExecTimeoutSeconds,
            int backgroundExecTimeoutSeconds,
            int interactiveSessionLimit,
            int archiveSummaryTargetCharacters,
            int recentSummaryTargetCharacters,
            int goalLedgerMaxTokens,
            long expectedRevision,
            CancellationToken cancellationToken = default,
            string? goalLedgerMode = null,
            bool? goalLedgerEnableThinking = null,
            bool? compactionEnableThinking = null,
            bool? goalLedgerPromptCaching = null,
            bool? compactionPromptCaching = null,
            bool? memoryPromptCaching = null,
            bool? skillLearningPromptCaching = null,
            int? deviceCaptureRetentionDays = null)
        {
            if (_value.Revision != expectedRevision) return Task.FromResult<RuntimeSettings?>(null);
            _value = new RuntimeSettings(
                reservedCompletionTokens,
                foregroundExecTimeoutSeconds,
                backgroundExecTimeoutSeconds,
                interactiveSessionLimit,
                archiveSummaryTargetCharacters,
                recentSummaryTargetCharacters,
                expectedRevision + 1,
                goalLedgerMaxTokens, goalLedgerMode ?? _value.GoalLedgerMode,
                goalLedgerEnableThinking ?? _value.GoalLedgerEnableThinking,
                compactionEnableThinking ?? _value.CompactionEnableThinking,
                goalLedgerPromptCaching ?? _value.GoalLedgerPromptCaching,
                compactionPromptCaching ?? _value.CompactionPromptCaching,
                memoryPromptCaching ?? _value.MemoryPromptCaching,
                skillLearningPromptCaching ?? _value.SkillLearningPromptCaching);
            return Task.FromResult<RuntimeSettings?>(_value);
        }
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        internal int RequestCount { get; private set; }
        /// <summary>The provider cannot be reached at all: every request fails to connect.</summary>
        internal bool Failing { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                RequestCount++;
                Requests.Add(request.RequestUri!);
            }
            if (Failing) throw new HttpRequestException("Connection refused", new System.Net.Sockets.SocketException(111));
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/current/props" => "{\"default_generation_settings\":{\"n_ctx\":5000}}",
                "/current/v1/models" => "{\"data\":[{\"id\":\"durable-model\",\"meta\":{\"n_ctx_train\":5000}}]}",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }

        internal List<Uri> Requests { get; } = [];
    }

    private sealed record SettingsErrorResponse(string Error);
}
