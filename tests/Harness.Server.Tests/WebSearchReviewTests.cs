using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WebSearchReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportCancellationWithoutCallerCancellationIsAFailedSearch(bool taskCancellation)
    {
        using var f = new WebSearchServiceTests.Fixture();
        await f.Configure();
        f.Response = (_, _) => throw (taskCancellation
            ? new TaskCanceledException("PRIVATE_TRANSPORT_DIAGNOSTIC")
            : new OperationCanceledException("PRIVATE_TRANSPORT_DIAGNOSTIC"));
        var failure = await Assert.ThrowsAsync<WebSearchException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.Equal("transport_unavailable", failure.Code);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("PRIVATE_TRANSPORT_DIAGNOSTIC", failure.ToString());
        Assert.Equal("transport_unavailable", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
        Assert.False(f.Token.IsCancellationRequested);
        Assert.Equal(1, f.Calls);
        f.Response = (query, _) => Task.FromResult(WebSearchServiceTests.Fixture.Success(query));
        f.Clock.Advance(TimeSpan.FromSeconds(3));
        using var next = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.False(next.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(2, f.Calls); // no hidden retry and no failed-result cache
    }

    [Fact]
    public async Task ActualSocketsConnectTimeoutIsNotARunCancellation()
    {
        using var f = new WebSearchServiceTests.Fixture();
        await f.Configure();
        var attempts = 0;
        // No real DNS, network or Brave key is used. Exercise the framework's
        // connect-deadline exception rather than guessing its exception text.
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ConnectCallback = async (_, cancellation) =>
            {
                Interlocked.Increment(ref attempts);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                throw new InvalidOperationException("An expired connect cannot produce a stream.");
            }
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var transport = new BraveSearchClient(http);
        var service = new WebSearchService(f.Store, transport, f.Clock);
        using var outer = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        outer.CancelAfter(TimeSpan.FromSeconds(10));
        var failure = await Assert.ThrowsAsync<WebSearchException>(() => service.ExecuteAsync(f.Owner, new("q"), outer.Token));
        Assert.Equal("transport_unavailable", failure.Code);
        Assert.False(outer.IsCancellationRequested);
        Assert.True(attempts > 0);
    }

    [Fact]
    public async Task CallerCancellationStillWinsWhenTheTransportReportsItsOwnFailure()
    {
        using var f = new WebSearchServiceTests.Fixture();
        await f.Configure();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(f.Token);
        f.Response = (_, _) =>
        {
            caller.Cancel();
            throw new OperationCanceledException("transport", new CancellationToken(canceled: true));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Service.ExecuteAsync(f.Owner, new("q"), caller.Token));
        Assert.Equal(1, f.Calls);
    }

    [Theory]
    [InlineData("different query")]
    [InlineData("Q")]
    [InlineData("q ")]
    public void AnotherQueriesResponseCannotBeAttributedToTheRequest(string providerOriginal)
    {
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "search",
            query = new { original = providerOriginal },
            web = new { results = new[] { new { title = "PRIVATE_SOURCE", url = "https://example.org/", description = "wrong subject" } } }
        }));
        var failure = Assert.Throws<WebSearchException>(() => Parse(body));
        Assert.Equal("invalid_response", failure.Code);
        Assert.DoesNotContain("PRIVATE_SOURCE", failure.ToolResult());
        Assert.DoesNotContain(providerOriginal, failure.Message);
    }

    [Fact]
    public async Task AQueryMismatchCannotBecomeACacheEntryOrVerifiedConnection()
    {
        using var f = new WebSearchServiceTests.Fixture();
        var saved = await f.Configure();
        f.Response = (_, _) => Task.FromResult(WebSearchServiceTests.Fixture.Success("different query"));
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<WebSearchException>(() =>
            f.Service.TestAsync(f.Owner, saved.Settings.Revision, f.Token))).Code);
        Assert.NotEqual("available", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
        f.Clock.Advance(TimeSpan.FromSeconds(3));
        f.Response = (query, _) => Task.FromResult(WebSearchServiceTests.Fixture.Success(query));
        using var retry = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.False(retry.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(2, f.Calls);
    }

    [Fact]
    public void AlteredQueryIsSearchSyntaxNotHtmlAndItsOverflowIsDisclosed()
    {
        const string syntax = "\"<b>CaseSensitive</b>\" &amp; site:example.org";
        using var exact = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "search", query = new { original = "q", altered = syntax } }));
        var result = Parse(exact);
        Assert.Equal(syntax, result.AlteredQuery);
        Assert.Empty(result.Warnings);
        using var longer = JsonDocument.Parse(JsonSerializer.Serialize(new
        { type = "search", query = new { original = "q", altered = string.Concat(Enumerable.Repeat("😀", 601)) } }));
        result = Parse(longer);
        Assert.Equal(["altered_query is shortened."], result.Warnings);
        Assert.Equal(600, result.AlteredQuery!.EnumerateRunes().Count());
        Assert.True(TextBounds.IsPersistable(result.AlteredQuery));
    }

    [Fact]
    public void SerializationExpansionCannotTurnNonemptySourcesIntoEmptySuccess()
    {
        // Ampersands are valid URL characters but the safe JSON encoder expands
        // them. A URL can satisfy its own bound and still exceed the whole reply.
        var url = "https://example.org/?q=" + new string('&', 4000);
        Assert.True(BraveSearchResults.ValidUrl(url));
        Assert.True(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(url, BraveSearchResults.Json)) > WebSearchTool.MaximumResultBytes);
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new
        { type = "search", query = new { original = "q" }, web = new { results = new[] { new { title = "reference", url, description = "Claim requiring verification." } } } }));
        var failure = Assert.Throws<WebSearchException>(() => Parse(body));
        Assert.Equal("result_too_large", failure.Code);
        Assert.DoesNotContain(url, failure.ToolResult());
        Assert.Contains("No empty-search conclusion", failure.Message);
    }

    [Fact]
    public void OutputFittingStillPreservesCompleteUsableUrlsWhenAnotherRowMustBeDropped()
    {
        var rows = Enumerable.Range(0, 10).Select(index => new
        {
            title = new string('文', 256),
            url = "https://example.org/" + index + "?q=" + new string('x', 3000),
            description = string.Concat(Enumerable.Repeat("😀 source qualification ", 90))
        });
        using var body = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "search", query = new { original = "q" }, web = new { results = rows } }));
        var result = BraveSearchResults.Parse(body.RootElement, new("q", Count: 10), new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.NotEmpty(result.Results);
        Assert.True(result.Results.Length < 10);
        Assert.Equal([$"The last {10 - result.Results.Length} results were left out to fit the size limit; ask for fewer with count."], result.Warnings);
        Assert.All(result.Results, row => Assert.EndsWith(new string('x', 3000), row.Url));
        Assert.InRange(Encoding.UTF8.GetByteCount(BraveSearchResults.Serialize(result)), 1, WebSearchTool.MaximumResultBytes);
    }

    [Fact]
    public async Task PublicationAndConfigurationReplacementHaveOneShortOrderingBoundary()
    {
        using var f = new WebSearchServiceTests.Fixture();
        var saved = await f.Configure();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var order = new List<string>();
        var publication = Task.Run(async () => await f.Store.ReadAndUseAsync(config =>
        {
            Assert.Equal(saved.Settings.Revision, config.Revision);
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10), f.Token));
            order.Add("published old revision");
            return config.Revision;
        }, f.Token), f.Token);
        Task<WebSearchSettingsView>? change = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
            change = f.Store.UpdateAsync(new(saved.Settings.Revision, false, "moderate", "US", "en"), f.Token,
                () => order.Add("invalidated after commit"));
            Assert.False(change.IsCompleted);
            release.Set();
            await publication;
            var current = await change;
            Assert.Equal(new[] { "published old revision", "invalidated after commit" }, order);
            Assert.Equal(current.Revision, (await f.Store.ReadAsync(f.Token)).Revision);
            Assert.False(current.Enabled);
        }
        finally
        {
            release.Set();
            await publication;
            if (change is not null) await change;
        }
    }

    [Fact]
    public async Task CommitInvalidationCompletesBeforeTheNewConfigurationCanBeConsumed()
    {
        using var f = new WebSearchServiceTests.Fixture();
        var saved = await f.Configure();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var invalidated = false;
        var changing = Task.Run(async () => await f.Store.UpdateAsync(new(saved.Settings.Revision, false, "strict", "GB", "en"), f.Token, () =>
            {
                committed.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10), f.Token));
                invalidated = true;
            }), f.Token);
        Task<Guid>? reading = null;
        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), f.Token);
            reading = f.Store.ReadAndUseAsync(config =>
            {
                Assert.True(invalidated);
                return config.Revision;
            }, f.Token);
            Assert.False(reading.IsCompleted);
            release.Set();
            Assert.Equal((await changing).Revision, await reading);
        }
        finally
        {
            release.Set();
            await changing;
            if (reading is not null) await reading;
        }
    }

    [Fact]
    public async Task FailedConsumerDoesNotPoisonTheStoreOrMasqueradeAsAReadFailure()
    {
        using var f = new WebSearchServiceTests.Fixture();
        var saved = await f.Configure();
        var original = new IOException("test-only consumer failure");
        var failure = await Assert.ThrowsAsync<IOException>(() => f.Store.ReadAndUseAsync<bool>(_ => throw original, f.Token));
        Assert.Same(original, failure);
        Assert.Equal(saved.Settings.Revision, (await f.Store.ReadAsync(f.Token)).Revision);
        Assert.True((await f.Service.UpdateAsync(new(saved.Settings.Revision, true, "strict", "US", "en"), f.Token)).Settings.Enabled);
    }

    [Fact]
    public async Task InvalidSavesDoNotInvalidateAnAcceptedCachedResult()
    {
        using var f = new WebSearchServiceTests.Fixture();
        await f.Configure();
        await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token);
        await Assert.ThrowsAsync<WebSearchException>(() => f.Service.UpdateAsync(new(Guid.Empty, false, "moderate", "US", "en", "remove"), f.Token));
        using var result = JsonDocument.Parse(await f.Service.ExecuteAsync(f.Owner, new("q"), f.Token));
        Assert.True(result.RootElement.GetProperty("cached").GetBoolean());
        Assert.Equal(1, f.Calls);
        Assert.Equal("available", (await f.Service.SettingsAsync(f.Owner, f.Token)).Availability.State);
    }

    [Fact]
    public async Task SavedDisabledConfigurationHasTheSameFallbackStatusAfterReload()
    {
        using var f = new WebSearchServiceTests.Fixture();
        var saved = await f.Configure(enabled: false);
        Assert.Equal("disabled", saved.Availability.State);
        var loaded = await f.Service.SettingsAsync(f.Owner, f.Token);
        Assert.Equal("disabled", loaded.Availability.State);
        Assert.True(loaded.Settings.KeyConfigured);
        Assert.Null(loaded.Availability.CheckedAt);
    }

    private static WebSearchResult Parse(JsonDocument document) => BraveSearchResults.Parse(document.RootElement,
        new("q"), new(true, "moderate", "US", "en"), DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
}
