using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private static async Task ExerciseWebSearch(bool inline, bool fail, bool transportCancellation = false)
    {
        var fixture = await CreateFixture();
        using var search = new WebSearchServiceTests.Fixture();
        try
        {
            await search.Service.UpdateAsync(new(Guid.Empty, true, "moderate", "US", "en", "replace", WebSearchServiceTests.Fixture.Key), TestContext.Current.CancellationToken);
            if (transportCancellation) search.Response = (_, _) => throw new TaskCanceledException("PRIVATE_PROVIDER_ERROR");
            else if (fail) search.Response = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            { Content = new StringContent(WebSearchServiceTests.Fixture.Key + " PRIVATE_PROVIDER_ERROR") });
            var failureCode = transportCancellation ? "transport_unavailable" : "credentials_rejected";
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var turns = 0;
            var initialUsers = 0;
            var executor = new DelegateTurnExecutor(async (_, request, token) =>
            {
                turns++;
                Assert.Single(request.Tools!, tool => tool.Name == WebSearchTool.Name);
                if (turns == 1)
                {
                    initialUsers = request.Messages.Count(message => message.Kind == HarnessMessageKind.User);
                    if (!inline) return new(null, null, null, null,
                        [new("search-call", WebSearchTool.Name, "{\"query\":\"q\",\"spellcheck\":false}")], new(null, null, null), HarnessFinishReason.ToolCalls);
                    Assert.NotNull(request.OrderedToolCallback);
                    var result = await request.OrderedToolCallback(new(new("search-call", WebSearchTool.Name, "{\"query\":\"q\",\"spellcheck\":false}"), []), token);
                    Assert.Equal(!fail, result.Success);
                    AssertWebPayload(result.Content, fail, failureCode);
                }
                else
                {
                    Assert.False(inline); Assert.Equal(2, turns);
                    Assert.Equal(initialUsers, request.Messages.Count(message => message.Kind == HarnessMessageKind.User));
                    var tool = Assert.Single(request.Messages, message => message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId == "search-call");
                    AssertWebPayload(tool.Content!, fail, failureCode);
                    using var wire = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", request.Messages, true, 64, tools: request.Tools));
                    var reply = Assert.Single(wire.RootElement.GetProperty("messages").EnumerateArray(), message =>
                        message.TryGetProperty("tool_call_id", out var id) && id.GetString() == "search-call");
                    Assert.Equal("tool", reply.GetProperty("role").GetString());
                }
                return new(null, null, fail ? "Search access failed; no sources verified." : "Search located a source; full-page verification is separate.", null,
                    [], new(null, null, null), HarnessFinishReason.Completed);
            }, providerType: claim.ProviderType);
            await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor, new WebMetrics(),
                inline ? ProviderCapabilities.Chat | ProviderCapabilities.InlineToolExecution : ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution,
                cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), webSearch: search.Service);
            Assert.Equal(inline ? 1 : 2, turns); Assert.Equal(1, search.Calls);
            await using var connection = new NpgsqlConnection(fixture.ConnectionString); await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("SELECT status,provider_result_content,error FROM tool_executions WHERE run_id=@run AND provider_tool_name='web_search'", connection);
            command.Parameters.AddWithValue("run", fixture.RunId);
            await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(fail ? "execution_failed" : "succeeded", reader.GetString(0));
            AssertWebPayload(reader.GetString(1), fail, failureCode);
            Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken));
            await reader.DisposeAsync();
            await using var terminal = new NpgsqlCommand("SELECT status FROM runs WHERE id=@run", connection);
            terminal.Parameters.AddWithValue("run", fixture.RunId);
            Assert.Equal("succeeded", await terminal.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    private static void AssertWebPayload(string content, bool failed, string failureCode)
    {
        Assert.DoesNotContain(WebSearchServiceTests.Fixture.Key, content); Assert.DoesNotContain("PRIVATE_PROVIDER_ERROR", content);
        using var json = JsonDocument.Parse(content);
        if (failed)
        {
            Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(failureCode, json.RootElement.GetProperty("code").GetString());
        }
        else Assert.NotEmpty(json.RootElement.GetProperty("results").EnumerateArray());
    }

    [PostgreSqlFact]
    public async Task SearchesOfOneTurnAreAtTheProviderTogetherOnceItReportedItsBurst()
    {
        var fixture = await CreateFixture();
        using var search = new WebSearchServiceTests.Fixture();
        try
        {
            await search.Configure();
            search.Response = (query, _) => Task.FromResult(WebSearchServiceTests.Fixture.WithBurst(WebSearchServiceTests.Fixture.Success(query), 20));
            await search.Service.ExecuteAsync(search.Owner, new("earlier"), TestContext.Current.CancellationToken);
            var together = 0;
            var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            search.Response = async (query, token) =>
            {
                if (Interlocked.Increment(ref together) == 4) all.TrySetResult();
                // Answered only when all four are here: one after another they would never be.
                await all.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                return WebSearchServiceTests.Fixture.WithBurst(WebSearchServiceTests.Fixture.Success(query), 20);
            };
            var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
            var turns = 0;
            var executor = new DelegateTurnExecutor((_, request, _) =>
            {
                if (++turns == 1) return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                    [.. Enumerable.Range(0, 4).Select(index => new HarnessToolCall($"search-{index}", WebSearchTool.Name, $$"""{"query":"q{{index}}"}"""))],
                    new(null, null, null), HarnessFinishReason.ToolCalls));
                Assert.Equal(["search-0", "search-1", "search-2", "search-3"],
                    request.Messages.Where(message => message.Kind == HarnessMessageKind.ToolResult).Select(message => message.ToolCallId));
                return Task.FromResult(new HarnessTurnResult(null, null, "done", null, [], new(null, null, null), HarnessFinishReason.Completed));
            }, providerType: claim.ProviderType);
            await RunWorker.ExecuteClaimedRunAsync(fixture.ConnectionString, Workspace(fixture), claim, executor, new WebMetrics(),
                ProviderCapabilities.Chat | ProviderCapabilities.DeferredToolExecution, cancellationToken: TestContext.Current.CancellationToken,
                runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), webSearch: search.Service);
            Assert.Equal(2, turns);
            Assert.True(all.Task.IsCompletedSuccessfully);
        }
        finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
    }

    private sealed class WebMetrics : IProviderPromptMetricsCapability
    {
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) => Task.FromResult(
            new ProviderMetadata(new(ProviderContextState.Available, 65536), new(ProviderCompatibilityState.Compatible, null)));
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) => GetMetadataAsync(provider, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, choice, HarnessToolCatalog.All, token);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice choice,
            IReadOnlyList<HarnessToolDefinition> tools, CancellationToken token)
        { token.ThrowIfCancellationRequested(); HarnessTranscript.Validate(messages); return Task.FromResult(200 + HarnessTranscript.MeasureUtf8(messages) / 4); }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, CancellationToken token) =>
            CountPromptTokensAsync(provider, messages, HarnessToolChoice.Auto, [], token);
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class WebSearchIntegrationCases
    {
        [PostgreSqlFact]
        public Task DeferredWebSearchReturnsPairedSuccessfulEvidence() => ExerciseWebSearch(false, false);

        [PostgreSqlFact]
        public Task DeferredWebSearchFailureIsAToolResultNotANewUserMessage() => ExerciseWebSearch(false, true);

        [PostgreSqlFact]
        public Task InlineWebSearchReturnsSuccessfulCallbackEvidence() => ExerciseWebSearch(true, false);

        [PostgreSqlFact]
        public Task InlineWebSearchFailurePreservesTheFailedCallbackFlag() => ExerciseWebSearch(true, true);

        [PostgreSqlFact]
        public Task DeferredTransportCancellationIsAFailedToolReplyAndTheRunContinues() => ExerciseWebSearch(false, true, true);

        [PostgreSqlFact]
        public Task InlineTransportCancellationIsAFailedCallbackAndTheRunContinues() => ExerciseWebSearch(true, true, true);
    }
}

public sealed class WebSearchEndpointTests
{
    [PostgreSqlFact]
    public async Task SettingsUseTheServerOwnerAndNeverReturnKeysOrAcceptUnknownSecretFields()
    {
        var cs = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(cs, "brave-api-" + Guid.NewGuid(), "Search settings"));
        using var fixture = new WebSearchServiceTests.Fixture();
        try
        {
            await using var app = new DatabaseApplicationFactory(cs, owner, configureServices: services =>
            {
                services.RemoveAll<WebSearchSettingsStore>(); services.AddSingleton(fixture.Store);
                services.RemoveAll<WebSearchService>(); services.AddSingleton(fixture.Service);
            });
            using var client = app.CreateClient();
            using var first = await client.GetAsync("/api/web-search/settings");
            first.EnsureSuccessStatusCode(); Assert.True(first.Headers.CacheControl!.NoStore);
            using var unknown = await client.PutAsJsonAsync("/api/web-search/settings", new
            {
                owner = Guid.NewGuid(),
                expectedRevision = Guid.Empty,
                enabled = false,
                safeSearch = "moderate",
                country = "US",
                language = "en",
                apiKey = "PRIVATE_REJECTED",
                keyAction = "replace"
            });
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode); Assert.DoesNotContain("PRIVATE_REJECTED", await unknown.Content.ReadAsStringAsync());
            using var saved = await client.PutAsJsonAsync("/api/web-search/settings", new
            {
                expectedRevision = Guid.Empty,
                enabled = false,
                safeSearch = "moderate",
                country = "US",
                language = "en",
                apiKey = WebSearchServiceTests.Fixture.Key,
                keyAction = "replace"
            });
            saved.EnsureSuccessStatusCode(); var body = await saved.Content.ReadAsStringAsync(); Assert.DoesNotContain(WebSearchServiceTests.Fixture.Key, body);
            using var savedDocument = JsonDocument.Parse(body);
            var revision = savedDocument.RootElement.GetProperty("settings").GetProperty("revision").GetGuid();
            using var tested = await client.PostAsJsonAsync("/api/web-search/test", new { expectedRevision = revision });
            tested.EnsureSuccessStatusCode(); Assert.Equal(1, fixture.Calls);
            using var stale = await client.PutAsJsonAsync("/api/web-search/settings", new
            {
                expectedRevision = Guid.Empty,
                enabled = false,
                safeSearch = "strict",
                country = "GB",
                language = "en",
                keyAction = "remove"
            });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(WebSearchServiceTests.Fixture.Key, (await fixture.Store.ReadAsync(TestContext.Current.CancellationToken)).Key);
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }
}
