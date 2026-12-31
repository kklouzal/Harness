using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WebSearchServiceTests
{
    [Fact]
    public async Task DefaultsDoNotSearchAndCredentialsRoundTripOnlyThroughProtectedFiles()
    {
        using var f = new Fixture();
        var initial = await f.Service.SettingsAsync(f.Owner, f.Token);
        Assert.False(initial.Settings.Enabled); Assert.False(initial.Settings.KeyConfigured);
        await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.Equal(0, f.Calls);
        var saved = await f.Configure();
        Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(saved));
        Assert.Contains(Fixture.Key, await File.ReadAllTextAsync(Path.Combine(f.Root, "instance.json"), f.Token));
        var reloaded = await new WebSearchSettingsStore(f.Root).ReadAsync(f.Token);
        Assert.Equal(saved.Settings.Revision, reloaded.Revision);
        Assert.Equal(Fixture.Key, reloaded.Key); Assert.DoesNotContain(Fixture.Key, reloaded.ToString());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(Path.Combine(f.Root, "instance.json")));
        // One instance configuration: another account sees that a key is configured, and only the same safe view.
        var seenByOther = await f.Service.SettingsAsync(Guid.NewGuid(), f.Token);
        Assert.True(seenByOther.Settings.KeyConfigured);
        Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(seenByOther));
    }

    [Fact]
    public async Task StaleSavesDoNotOverwriteKeysAndBlankReplacementDoesNotErase()
    {
        using var f = new Fixture(); var saved = await f.Configure();
        var old = new WebSearchSettingsUpdate(Guid.Empty, true, "moderate", "US", "en", "replace", "other-key");
        Assert.Equal("settings_conflict", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.UpdateAsync(old, f.Token))).Code);
        await Assert.ThrowsAsync<WebSearchException>(() => f.Service.UpdateAsync(old with { ExpectedRevision = saved.Settings.Revision, ApiKey = "" }, f.Token));
        Assert.Equal(Fixture.Key, (await f.Store.ReadAsync(f.Token)).Key);
        var removed = await f.Service.UpdateAsync(new(saved.Settings.Revision, false, "moderate", "US", "en", "remove"), f.Token);
        Assert.False(removed.Settings.Enabled); Assert.False(removed.Settings.KeyConfigured);
        Assert.Null((await f.Store.ReadAsync(f.Token)).Key);
    }

    [Fact]
    public async Task CachePreservesRetrievalTimeAndIsInvalidatedBySettings()
    {
        using var f = new Fixture(); var settings = await f.Configure();
        var first = await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        var again = await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token);
        using var a = JsonDocument.Parse(first); using var b = JsonDocument.Parse(again);
        Assert.False(a.RootElement.GetProperty("cached").GetBoolean()); Assert.True(b.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(a.RootElement.GetProperty("searched_at").GetString(), b.RootElement.GetProperty("searched_at").GetString());
        Assert.Equal(1, f.Calls);
        await f.Service.UpdateAsync(new(settings.Settings.Revision, false, "moderate", "US", "en"), f.Token);
        Assert.Equal("disabled", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token))).Code);
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task RefreshBypassesLocalCacheAndRequestsBestEffortUpstreamFreshness()
    {
        using var f = new Fixture(); await f.Configure();
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        var fresh = await f.Service.ExecuteAsync(f.Owner, new("q", Refresh: true), f.Token);
        Assert.Equal(2, f.Calls); Assert.True(f.LastNoCache);
        using var json = JsonDocument.Parse(fresh); Assert.False(json.RootElement.GetProperty("cached").GetBoolean());
        f.Clock.Advance(WebSearchService.CacheLifetime + TimeSpan.FromSeconds(1));
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        Assert.Equal(3, f.Calls);
    }

    [Fact]
    public async Task OwnersDoNotShareResultPayloadsEvenWithTheSameCredential()
    {
        using var f = new Fixture(); await f.Configure();
        var other = Guid.NewGuid();
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token); f.Clock.Advance(TimeSpan.FromSeconds(2));
        using var json = JsonDocument.Parse(await f.Service.ExecuteAsync(other, new("q"), f.Token));
        Assert.False(json.RootElement.GetProperty("cached").GetBoolean()); Assert.Equal(2, f.Calls);
    }

    [Theory]
    [InlineData(401, "credentials_rejected")]
    [InlineData(403, "credentials_rejected")]
    [InlineData(429, "rate_limited")]
    [InlineData(500, "provider_unavailable")]
    [InlineData(302, "redirect_rejected")]
    [InlineData(422, "request_rejected")]
    public async Task FailureReturnsNoRawProviderBodyAndDoesNotBecomeCachedEmptySuccess(int status, string code)
    {
        using var f = new Fixture
        {
            Response = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent(Fixture.Key + " PRIVATE_RESPONSE") })
        };
        await f.Configure();
        var failure = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.Equal(code, failure.Code); Assert.DoesNotContain(Fixture.Key, failure.ToString()); Assert.DoesNotContain("PRIVATE_RESPONSE", failure.ToolResult());
        Assert.Equal("failed", JsonDocument.Parse(failure.ToolResult()).RootElement.GetProperty("status").GetString());
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task ConnectionTestWorksWhileDisabledWithoutCachingItsResults()
    {
        using var f = new Fixture(); var saved = await f.Configure(enabled: false);
        var result = await f.Service.TestAsync(f.Owner, saved.Settings.Revision, f.Token);
        Assert.False(result.Settings.Enabled); Assert.Equal("available", result.Availability.State); Assert.Equal(1, f.Calls);
        Assert.Equal("Brave Search API", f.LastQuery); Assert.True(f.LastNoCache);
        await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("Brave Search API"), f.Token));
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task SettingsChangeDuringRemoteWorkPreventsPublishingOrCachingThatResult()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var f = new Fixture();
        f.Response = async (query, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return Fixture.Success(query); };
        var settings = await f.Configure();
        var pending = f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
        try
        {
            var replaced = await f.Service.UpdateAsync(new(settings.Settings.Revision, false, "moderate", "US", "en", "replace", "NEW_KEY"), f.Token);
            release.TrySetResult();
            Assert.Equal("settings_changed", (await Assert.ThrowsAsync<WebSearchException>(() => pending)).Code);
            var status = await f.Service.SettingsAsync(f.Owner, f.Token);
            Assert.Equal(replaced.Settings.Revision, status.Settings.Revision);
            Assert.NotEqual("available", status.Availability.State);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task CancelledCallerDoesNotPublishAResultOrPoisonTheNextRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var f = new Fixture(); await f.Configure();
        f.Response = async (_, token) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return Fixture.Success("q"); };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var work = f.Service.ExecuteAsync(f.Owner, new("q"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        f.Response = (query, _) => Task.FromResult(Fixture.Success(query)); f.Clock.Advance(TimeSpan.FromSeconds(3));
        using var result = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.False(result.RootElement.GetProperty("cached").GetBoolean()); Assert.Equal(2, f.Calls);
    }

    [Fact]
    public async Task SharedLongQuotaWindowPreventsAnotherRequestIncludingAnExplicitRefresh()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (query, _) =>
        {
            var response = Fixture.Success(query);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "1, 100");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0, 0");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "1, 86400");
            return Task.FromResult(response);
        };
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        var limited = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("other", Refresh: true), f.Token));
        Assert.Equal("rate_limited", limited.Code); Assert.Equal(f.Clock.GetUtcNow().AddDays(1), limited.RetryAt);
        Assert.Equal(1, f.Calls);
    }

    [Fact]
    public async Task WallClockStepsDoNotExtendCachesOrRateWindows()
    {
        using var f = new Fixture(); await f.Configure();
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        // Back one hour: the 1 s request spacing must not become an hour-long rate_limited refusal.
        f.Clock.StepWallClock(TimeSpan.FromHours(-1)); f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Service.ExecuteAsync(f.Owner, new("other"), f.Token);
        Assert.Equal(2, f.Calls);
        // ...and the cached "q" must still expire after 15 minutes of elapsed time.
        f.Clock.Advance(WebSearchService.CacheLifetime);
        using var expired = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.False(expired.RootElement.GetProperty("cached").GetBoolean()); Assert.Equal(3, f.Calls);

        // A reported reset window keeps its length across a forward step, and retry_at is shown in wall time.
        f.Response = (query, _) =>
        {
            var response = Fixture.Success(query);
            response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "1, 100");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0, 0");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "1, 600");
            return Task.FromResult(response);
        };
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Service.ExecuteAsync(f.Owner, new("third"), f.Token);
        f.Clock.StepWallClock(TimeSpan.FromHours(2)); f.Clock.Advance(TimeSpan.FromSeconds(60));
        var limited = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("fourth"), f.Token));
        Assert.Equal("rate_limited", limited.Code);
        Assert.Equal(f.Clock.GetUtcNow().AddSeconds(540), limited.RetryAt);
        Assert.Equal(4, f.Calls);
    }

    [Fact]
    public async Task OversizedAndMalformedBodiesHaveNoSecretBearingInnerException()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(Fixture.Key, Encoding.UTF8, "application/json") });
        var invalid = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.Equal("invalid_response", invalid.Code); Assert.Null(invalid.InnerException); Assert.DoesNotContain(Fixture.Key, invalid.ToString());
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        f.Response = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(new string('a', BraveSearchClient.MaximumResponseBytes + 1), Encoding.UTF8, "application/json") });
        Assert.Equal("response_too_large", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token))).Code);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        foreach (var brotli in new[] { false, true })
        {
            f.Response = (_, _) => Task.FromResult(NotCompressed(brotli));
            Assert.Equal("invalid_response", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token))).Code);
            Assert.Equal("invalid_response", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
            f.Clock.Advance(TimeSpan.FromSeconds(2));
        }
    }

    // What the HTTP handler hands over when a body is not what its Content-Encoding says.
    internal static HttpResponseMessage NotCompressed(bool brotli)
    {
        var plain = new MemoryStream(Encoding.UTF8.GetBytes("""{"type":"never compressed"}"""));
        var content = new StreamContent(brotli ? new BrotliStream(plain, CompressionMode.Decompress) : new GZipStream(plain, CompressionMode.Decompress));
        content.Headers.ContentType = new("application/json");
        return new(HttpStatusCode.OK) { Content = content };
    }

    [Fact]
    public void CredentialDirectoryCannotBePlacedInsideExecutionExposedStorage()
    {
        foreach (var path in new[] { "/tmp/workspaces", "/tmp/workspaces/secrets", "/tmp/exec-control/search" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["WebSearch:StatePath"] = path, ["Workspaces:RootPath"] = "/tmp/workspaces", ["Execution:ServerControlRoot"] = "/tmp/exec-control" }).Build();
            Assert.Throws<InvalidOperationException>(() => new WebSearchSettingsStore(configuration));
        }
    }

    [Fact]
    public async Task IdenticalOverlappingCallsReuseTheCompletedCacheRatherThanSendingTwice()
    {
        using var f = new Fixture(); await f.Configure();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return Fixture.Success(query); };
        var first = f.Service.ExecuteAsync(f.Owner, new("same exact query"), f.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
        var second = f.Service.ExecuteAsync(f.Owner, new("same exact query"), f.Token);
        try
        {
            release.TrySetResult();
            using var one = JsonDocument.Parse(await first); using var two = JsonDocument.Parse(await second);
            Assert.False(one.RootElement.GetProperty("cached").GetBoolean());
            Assert.True(two.RootElement.GetProperty("cached").GetBoolean());
            Assert.Equal(1, f.Calls);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task SearchesRunTogetherButNeverMoreThanTheReportedBurstInASecond()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (query, _) => Task.FromResult(Fixture.WithBurst(Fixture.Success(query), 3));
        Assert.Equal(1, f.Service.ConcurrentRequests);
        await f.Service.ExecuteAsync(f.Owner, new("first"), f.Token);
        Assert.Equal(3, f.Service.ConcurrentRequests);
        f.Clock.Advance(TimeSpan.FromSeconds(1));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) => { await release.Task.WaitAsync(token); return Fixture.WithBurst(Fixture.Success(query), 3); };
        f.Calls = 0;
        var searches = Enumerable.Range(0, 5).Select(index => f.Service.ExecuteAsync(f.Owner, new($"query {index}"), f.Token)).ToArray();
        await f.WaitForCallsAsync(3);
        release.TrySetResult();
        await Task.WhenAll(searches[..3]);
        // The three were answered at this moment, so the provider may have counted them within this second.
        await Task.Delay(100, f.Token);
        Assert.Equal(3, f.Calls);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await Task.WhenAll(searches);
        Assert.Equal(5, f.Calls);
    }

    [Fact]
    public async Task WithoutAReportedBurstTheNextSearchWaitsForTheAnswerAndASecond()
    {
        using var f = new Fixture(); await f.Configure();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) => { await release.Task.WaitAsync(token); return Fixture.Success(query); };
        var first = f.Service.ExecuteAsync(f.Owner, new("one"), f.Token);
        await f.WaitForCallsAsync(1);
        var second = f.Service.ExecuteAsync(f.Owner, new("two"), f.Token);
        await Task.Delay(100, f.Token);
        Assert.Equal(1, f.Calls);
        release.TrySetResult();
        await first;
        await Task.Delay(100, f.Token);
        Assert.Equal(1, f.Calls);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await second;
        Assert.Equal(2, f.Calls);
    }

    [Fact]
    public async Task FullWavesOfSeveralRunsAreNotRefusedAsBusy()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (query, _) => Task.FromResult(Fixture.WithBurst(Fixture.Success(query), 50));
        await f.Service.ExecuteAsync(f.Owner, new("first"), f.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) => { await release.Task.WaitAsync(token); return Fixture.WithBurst(Fixture.Success(query), 50); };
        f.Calls = 0;
        const int runs = 3, wave = 8;
        var searches = Enumerable.Range(0, runs * wave).Select(index => f.Service.ExecuteAsync(f.Owner, new($"query {index}"), f.Token)).ToArray();
        await f.WaitForCallsAsync(runs * wave);
        release.TrySetResult();
        await Task.WhenAll(searches);
    }

    [Fact]
    public async Task ALaterAnswerWithoutABlockDoesNotLiftTheBlockOfAnEarlierOne()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (query, _) => Task.FromResult(Fixture.WithBurst(Fixture.Success(query), 3));
        await f.Service.ExecuteAsync(f.Owner, new("first"), f.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) =>
        {
            if (query == "refused")
            {
                var refused = Fixture.WithBurst(new HttpResponseMessage(HttpStatusCode.TooManyRequests), 3);
                refused.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
                return refused;
            }
            await release.Task.WaitAsync(token);
            return Fixture.WithBurst(Fixture.Success(query), 3);
        };
        var slow = f.Service.ExecuteAsync(f.Owner, new("slow"), f.Token);
        await f.WaitForCallsAsync(2);
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("refused"), f.Token))).Code);
        release.TrySetResult();
        await slow;
        var limited = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("next"), f.Token));
        Assert.Equal("rate_limited", limited.Code); Assert.Equal(f.Clock.GetUtcNow().AddSeconds(30), limited.RetryAt);
        Assert.Equal(3, f.Calls);
    }

    [Fact]
    public async Task CancellingASearchDoesNotEndTheEqualOneThatWaitsForIt()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); throw new InvalidOperationException(); };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        var cancelled = f.Service.ExecuteAsync(f.Owner, new("same"), cancellation.Token);
        await f.WaitForCallsAsync(1);
        var waits = f.Service.ExecuteAsync(f.Owner, new("same"), f.Token);
        f.Response = (query, _) => Task.FromResult(Fixture.Success(query));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        using var result = JsonDocument.Parse(await waits);
        Assert.False(result.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(2, f.Calls);
    }

    [Fact]
    public async Task AnEarlierSearchThatEndsLastDoesNotHideANewerOutcome()
    {
        using var f = new Fixture(); await f.Configure();
        f.Response = (query, _) => Task.FromResult(Fixture.WithBurst(Fixture.Success(query), 3));
        await f.Service.ExecuteAsync(f.Owner, new("first"), f.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) =>
        {
            if (query != "slow failure") return Fixture.WithBurst(Fixture.Success(query), 3);
            await release.Task.WaitAsync(token);
            return Fixture.WithBurst(new HttpResponseMessage(HttpStatusCode.InternalServerError), 3);
        };
        var slow = f.Service.ExecuteAsync(f.Owner, new("slow failure"), f.Token);
        await f.WaitForCallsAsync(2);
        await f.Service.ExecuteAsync(f.Owner, new("newer"), f.Token);
        release.TrySetResult();
        Assert.Equal("provider_unavailable", (await Assert.ThrowsAsync<WebSearchException>(() => slow)).Code);
        Assert.Equal("available", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
    }

    [Fact]
    public async Task ConfigurationChangeWhileQueuedPreventsTheQueuedExternalRequest()
    {
        using var f = new Fixture(); var saved = await f.Configure();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Response = async (query, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return Fixture.Success(query); };
        var first = f.Service.ExecuteAsync(f.Owner, new("in flight"), f.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
        var queued = f.Service.ExecuteAsync(f.Owner, new("still waiting"), f.Token);
        try
        {
            await f.Service.UpdateAsync(new(saved.Settings.Revision, false, "moderate", "US", "en"), f.Token);
            release.TrySetResult();
            Assert.Equal("settings_changed", (await Assert.ThrowsAsync<WebSearchException>(() => first)).Code);
            Assert.Equal("settings_changed", (await Assert.ThrowsAsync<WebSearchException>(() => queued)).Code);
            Assert.Equal(1, f.Calls);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task CacheIdentityIncludesEveryEffectiveSearchInputButNotRefresh()
    {
        using var f = new Fixture(); await f.Configure();
        var config = await f.Store.ReadAsync(f.Token);
        var original = new WebSearchTool.Arguments("Quoted exact text");
        var key = WebSearchService.CacheKey(f.Owner, config, original);
        foreach (var variant in new[] { original with { Query = "quoted exact text" }, original with { Count = 4 },
            original with { Page = 1 }, original with { Country = "GB" }, original with { Language = "de" },
            original with { Freshness = "day" }, original with { Spellcheck = false } })
            Assert.NotEqual(key, WebSearchService.CacheKey(f.Owner, config, variant));
        Assert.Equal(key, WebSearchService.CacheKey(f.Owner, config, original with { Refresh = true }));
        Assert.Equal(key, WebSearchService.CacheKey(f.Owner, config, original with { Country = "US", Language = "en" }));
        Assert.NotEqual(key, WebSearchService.CacheKey(Guid.NewGuid(), config, original));
        Assert.NotEqual(key, WebSearchService.CacheKey(f.Owner, new(Guid.NewGuid(), config.Preferences, config.Key), original));
    }

    [Fact]
    public async Task VisibleReplacementInvalidatesObservedResultsEvenWhenDirectoryConfirmationFails()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        var publications = 0;
        var failConfirmation = false;
        var injected = new IOException(Fixture.Key + " PRIVATE_QUERY_VALUE");
        using var f = new Fixture(root => new(root, (path, noFollow) =>
        {
            if (failConfirmation && publications > 1) throw injected;
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, target) => { File.Move(source, target, overwrite: true); publications++; }, File.Delete));
        var initial = await f.Configure();
        _ = await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token);
        using (var cached = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token)))
            Assert.True(cached.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal("available", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
        failConfirmation = true;
        var failure = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.UpdateAsync(new(initial.Settings.Revision, true, "strict", "US", "en"), f.Token));
        Assert.Equal("configuration_unavailable", failure.Code);
        Assert.Same(injected, failure.InnerException);
        Assert.DoesNotContain(Fixture.Key, failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE_QUERY_VALUE", failure.ToolResult(), StringComparison.Ordinal);
        failConfirmation = false;
        var current = await f.Service.SettingsAsync(f.Owner, f.Token);
        Assert.NotEqual(initial.Settings.Revision, current.Settings.Revision);
        Assert.Equal("strict", current.Settings.SafeSearch);
        Assert.Equal("configured", current.Availability.State);
        Assert.Null(current.Availability.CheckedAt);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        using (var fresh = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token)))
            Assert.False(fresh.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(2, f.Calls);
        Assert.Equal("settings_conflict", (await Assert.ThrowsAsync<WebSearchException>(() => f.Service.UpdateAsync(new(initial.Settings.Revision, false, "moderate", "US", "en"), f.Token))).Code);
        Assert.Equal(2, publications);
    }

    [Fact]
    public async Task ASearchReadsAndConfirmsTheSettingsFileOnce()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        var confirmations = 0;
        using var f = new Fixture(root => new(root, (path, noFollow) =>
        {
            if (path == root) confirmations++;
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, target) => File.Move(source, target, overwrite: true), File.Delete));
        var configured = await f.Configure();
        // Network search: one read at its start; the three later revision checks use what it confirmed.
        confirmations = 0;
        _ = await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token);
        Assert.Equal(1, confirmations);
        // Cached result: the same single read.
        confirmations = 0;
        using (var cached = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("Exact Query"), f.Token)))
            Assert.True(cached.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(1, confirmations);
        // Settings reads always confirm the stored state.
        confirmations = 0;
        Assert.Equal(configured.Settings.Revision, (await f.Service.SettingsAsync(f.Owner, f.Token)).Settings.Revision);
        Assert.Equal(1, confirmations);
        // A replacement during an operation is still seen by its later checks.
        f.Response = async (query, token) =>
        {
            await f.Service.UpdateAsync(new(configured.Settings.Revision, true, "strict", "US", "en"), token);
            return Fixture.Success(query);
        };
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("settings_changed", (await Assert.ThrowsAsync<WebSearchException>(
            () => f.Service.ExecuteAsync(f.Owner, new("Other Query"), f.Token))).Code);
    }

    internal sealed class Fixture : IDisposable
    {
        internal const string Key = "TEST_KEY_not_for_prompts";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "harness-brave-" + Guid.NewGuid().ToString("N"));
        internal Guid Owner { get; } = Guid.NewGuid();
        internal TestClock Clock { get; } = new();
        internal WebSearchSettingsStore Store { get; }
        internal WebSearchService Service { get; }
        internal int Calls;
        internal string? LastQuery;
        internal bool LastNoCache;
        internal Func<string, CancellationToken, Task<HttpResponseMessage>> Response = (query, _) => Task.FromResult(Success(query));
        internal CancellationToken Token => TestContext.Current.CancellationToken;
        private readonly HttpClient client;
        private readonly BraveSearchClient transport;
        internal Fixture(Func<string, WebSearchSettingsStore>? createStore = null)
        {
            Store = createStore is null ? new(Root) : createStore(Root);
            client = new(new Handler(async (request, token) =>
            {
                Interlocked.Increment(ref Calls);
                Assert.Equal("https", request.RequestUri!.Scheme); Assert.Equal("api.search.brave.com", request.RequestUri.Host);
                Assert.DoesNotContain(Key, request.RequestUri.ToString());
                Assert.NotEmpty(request.Headers.GetValues("X-Subscription-Token"));
                // Searches overlap, so the shared field may already hold another one's query.
                var query = LastQuery = Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?').Split('&').Single(pair => pair.StartsWith("q=", StringComparison.Ordinal))[2..]);
                LastNoCache = request.Headers.CacheControl?.NoCache == true;
                return await Response(query, token);
            }))
            { Timeout = Timeout.InfiniteTimeSpan };
            transport = new(client); Service = new(Store, transport, Clock);
        }
        internal Task<WebSearchSettingsResponse> Configure(bool enabled = true) => Service.UpdateAsync(new(Guid.Empty, enabled, "moderate", "US", "en", "replace", Key), Token);
        internal async Task WaitForCallsAsync(int count)
        {
            for (var tries = 0; Volatile.Read(ref Calls) < count; tries++)
            {
                Assert.True(tries < 500, $"{Calls} of {count} requests were sent.");
                await Task.Delay(10, Token);
            }
        }
        internal static HttpResponseMessage WithBurst(HttpResponseMessage response, int burst)
        {
            response.Headers.TryAddWithoutValidation("X-RateLimit-Policy", $"{burst};w=1, 0;w=2592000");
            return response;
        }
        internal static HttpResponseMessage Success(string query) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                type = "search",
                query = new { original = query, more_results_available = false },
                web = new { results = new[] { new { title = "Reference", url = "https://example.org/reference", description = "A useful result; check its qualifications." } } }
            }), Encoding.UTF8, "application/json")
        };
        public void Dispose() { transport.Dispose(); client.Dispose(); if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => action(request, cancellationToken); }
    // Wall and monotonic time advance together; StepWallClock moves only the wall clock (an NTP or
    // operator correction), which must not change cache lifetime, request spacing or reset windows.
    internal sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);
        private long ticks = 1_000_000_000;
        public override DateTimeOffset GetUtcNow() => now;
        public override long GetTimestamp() => ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan value) { now += value; ticks += value.Ticks; }
        internal void StepWallClock(TimeSpan value) => now += value;
    }
}
