using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// ebay_search without eBay: a fake transport answers the token and Browse requests (docs/ebay.md).
public sealed class EbayTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("""{"query":"sony a7 iii"}""")]
    [InlineData("""{"query":"lens","min_price":10,"max_price":250.5,"condition":"used","buying":"auction","sort":"ending_soon","limit":20,"page":2}""")]
    [InlineData("""{"item_id":"v1|123456789012|0"}""")]
    [InlineData("""{"item_id":"123456789012"}""")]
    public void ValidArgumentsParse(string json) => Assert.True(EbayTool.TryParseArguments(json, out _, out var error), error);

    [Theory]
    [InlineData("""{}""", "exactly one of query")]
    [InlineData("""{"query":"a","item_id":"1"}""", "exactly one of query")]
    [InlineData("""{"item_id":"1","sort":"newest"}""", "apply only to a query")]
    [InlineData("""{"item_id":"https://www.ebay.com/itm/1"}""", "digits of an eBay item number")]
    [InlineData("""{"query":"lens*"}""", "without *")]
    [InlineData("""{"query":"   "}""", "1–100 characters")]
    [InlineData("""{"query":"a","min_price":50,"max_price":10}""", "must not exceed")]
    [InlineData("""{"query":"a","min_price":-1}""", "min_price must be a number")]
    [InlineData("""{"query":"a","condition":"mint"}""", "condition must be one of new, used, refurbished")]
    [InlineData("""{"query":"a","limit":21}""", "limit must be an integer from 1 to 20")]
    [InlineData("""{"query":"a","page":10}""", "page must be an integer from 0 to 9")]
    [InlineData("""{"query":"a","seller":"x"}""", "does not accept 'seller'")]
    [InlineData("""{"query":"a","Authorization":"Bearer PRIVATE"}""", "an unrecognized field")]
    public void InvalidArgumentsAreRefusedBeforeAnyRequestWithoutEchoingValues(string json, string expected)
    {
        Assert.False(EbayTool.TryParseArguments(json, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent to eBay", error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", error, StringComparison.Ordinal);
        Assert.False(EbayTool.TryParseArguments(new string('x', 5000), out _, out _));
        Assert.False(EbayTool.TryParseArguments("""{"query":"a"} trailing""", out _, out _));
    }

    [Fact]
    public void SearchRequestsEncodeTheVerifiedFilterAndSortSyntax()
    {
        static string Query(string json, string marketplace = "EBAY_US")
        {
            Assert.True(EbayTool.TryParseArguments(json, out var arguments, out var error), error);
            var uri = EbayClient.SearchUri(arguments!, marketplace);
            Assert.Equal("https://api.ebay.com/buy/browse/v1/item_summary/search", uri.GetLeftPart(UriPartial.Path));
            return Uri.UnescapeDataString(uri.Query);
        }
        Assert.Equal("?q=sony a7&limit=10", Query("""{"query":"sony a7"}"""));
        Assert.Equal("?q=lens&filter=price:[10..250.5],priceCurrency:USD,conditions:{USED},buyingOptions:{AUCTION}&sort=endingSoonest&limit=20&offset=40",
            Query("""{"query":"lens","min_price":10,"max_price":250.5,"condition":"used","buying":"auction","sort":"ending_soon","limit":20,"page":2}"""));
        // At-or-above needs no dots; at-or-below keeps them (Buy API Field Filters).
        Assert.Contains("filter=price:[10],priceCurrency:GBP", Query("""{"query":"a","min_price":10}""", "EBAY_GB"), StringComparison.Ordinal);
        Assert.Contains("filter=price:[..50],priceCurrency:EUR", Query("""{"query":"a","max_price":50}""", "EBAY_DE"), StringComparison.Ordinal);
        Assert.Contains("filter=conditionIds:{2000|2010|2020|2030|2500}", Query("""{"query":"a","condition":"refurbished"}"""), StringComparison.Ordinal);
        Assert.Contains("buyingOptions:{FIXED_PRICE}", Query("""{"query":"a","buying":"buy_it_now"}"""), StringComparison.Ordinal);
        Assert.Contains("sort=-price", Query("""{"query":"a","sort":"price_high"}"""), StringComparison.Ordinal);
        Assert.Contains("sort=price&", Query("""{"query":"a","sort":"price_low"}"""), StringComparison.Ordinal);
        Assert.Contains("sort=newlyListed", Query("""{"query":"a","sort":"newest"}"""), StringComparison.Ordinal);
        Assert.DoesNotContain("sort=", Query("""{"query":"a","sort":"best_match"}"""), StringComparison.Ordinal);
        // Reserved characters in the query and filter are percent-encoded on the wire.
        Assert.True(EbayTool.TryParseArguments("""{"query":"a&b=c #1","min_price":1}""", out var special, out _));
        var wire = EbayClient.SearchUri(special!, "EBAY_US").AbsoluteUri;
        Assert.Contains("q=a%26b%3Dc%20%231", wire, StringComparison.Ordinal);
        Assert.Contains("filter=price%3A%5B1%5D%2CpriceCurrency%3AUSD", wire, StringComparison.Ordinal);
        Assert.Equal("https://api.ebay.com/buy/browse/v1/item/v1%7C1234%7C0", EbayClient.ItemUri("v1|1234|0").AbsoluteUri);
        Assert.Equal("https://api.ebay.com/buy/browse/v1/item/get_item_by_legacy_id?legacy_item_id=1234", EbayClient.ItemUri("1234").AbsoluteUri);
        Assert.All(EbayMarketplaces.All, marketplace => Assert.Matches("^[A-Z]{3}$", EbayMarketplaces.Currency(marketplace)));
    }

    [Fact]
    public async Task TheTokenIsMintedOnceWithBasicCredentialsAndReusedUntilShortlyBeforeExpiry()
    {
        using var f = new Fake();
        await f.Client.SearchAsync(Fake.Credentials, Search("a"), Token);
        await f.Client.SearchAsync(Fake.Credentials, Search("b"), Token);
        Assert.Equal(1, f.Mints); Assert.Equal(2, f.Searches);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Fake.Id + ":" + Fake.Secret)), f.TokenAuthorization);
        Assert.Equal("grant_type=client_credentials&scope=https%3A%2F%2Fapi.ebay.com%2Foauth%2Fapi_scope", f.TokenBody);
        Assert.Equal("Bearer " + f.IssuedToken(1), f.SearchAuthorization);
        Assert.Equal("EBAY_US", f.Marketplace);
        // expires_in 7,200 s: kept until five minutes before.
        f.Clock.Advance(TimeSpan.FromSeconds(7200) - EbayClient.RefreshMargin - TimeSpan.FromSeconds(1));
        await f.Client.SearchAsync(Fake.Credentials, Search("c"), Token);
        Assert.Equal(1, f.Mints);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Client.SearchAsync(Fake.Credentials, Search("d"), Token);
        Assert.Equal(2, f.Mints); Assert.Equal("Bearer " + f.IssuedToken(2), f.SearchAuthorization);
        // Another keyset never reuses this one's token; Invalidate forgets it.
        await f.Client.SearchAsync(Fake.Credentials with { ClientSecret = "OTHER_SECRET" }, Search("e"), Token);
        Assert.Equal(3, f.Mints);
        f.Client.Invalidate();
        await f.Client.SearchAsync(Fake.Credentials, Search("f"), Token);
        Assert.Equal(4, f.Mints);
    }

    [Fact]
    public async Task ConcurrentCallersShareOneMint()
    {
        using var f = new Fake();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.BeforeMint = () => release.Task;
        var calls = Enumerable.Range(0, 5).Select(index => f.Client.SearchAsync(Fake.Credentials, Search("q" + index), Token)).ToArray();
        await Task.Delay(50, Token);
        release.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal(1, f.Mints); Assert.Equal(5, f.Searches);
    }

    [Fact]
    public async Task ACancelledCallerDoesNotPoisonTheMintForOthers()
    {
        using var f = new Fake();
        using var minter = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var waiter = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var attempts = 0;
        // The first mint hangs until its caller is cancelled; later mints answer at once.
        f.BeforeMint = () => Interlocked.Increment(ref attempts) == 1 ? Task.Delay(Timeout.Infinite, minter.Token) : Task.CompletedTask;
        var first = f.Client.SearchAsync(Fake.Credentials, Search("a"), minter.Token);
        var cancelledWaiter = f.Client.SearchAsync(Fake.Credentials, Search("b"), waiter.Token);
        var survivor = f.Client.SearchAsync(Fake.Credentials, Search("c"), Token);
        await waiter.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);
        Assert.False(survivor.IsCompleted);
        await minter.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.NotEmpty((await survivor).Results);
        Assert.Equal(2, attempts); Assert.Equal(1, f.Mints); Assert.Equal(1, f.Searches);
        await f.Client.SearchAsync(Fake.Credentials, Search("d"), Token);
        Assert.Equal(1, f.Mints);
    }

    [Fact]
    public async Task ARejectedTokenIsReplacedOnceAndASecondRejectionIsTheKeysets()
    {
        using var f = new Fake();
        await f.Client.SearchAsync(Fake.Credentials, Search("warm"), Token);
        f.SearchStatus = [HttpStatusCode.Unauthorized];
        var result = await f.Client.SearchAsync(Fake.Credentials, Search("a"), Token);
        Assert.NotEmpty(result.Results);
        Assert.Equal(2, f.Mints); Assert.Equal("Bearer " + f.IssuedToken(2), f.SearchAuthorization);

        f.SearchStatus = [HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized];
        var failure = await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("b"), Token));
        Assert.Equal("credentials_rejected", failure.Code);
        Assert.Equal(3, f.Mints);
        Assert.DoesNotContain(f.IssuedToken(3), failure.ToolResult(), StringComparison.Ordinal);
        Assert.DoesNotContain(Fake.Secret, failure.ToolResult(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"PRIVATE"}""", "credentials_rejected")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_scope"}""", "access_denied")]
    [InlineData(HttpStatusCode.BadRequest, "not json", "credentials_rejected")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", "rate_limited")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "PRIVATE", "provider_unavailable")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"has space","expires_in":7200}""", "invalid_response")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"t","expires_in":5}""", "invalid_response")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"t","expires_in":"7200"}""", "invalid_response")]
    [InlineData(HttpStatusCode.OK, """{"access_token":"\ud83d","expires_in":7200}""", "invalid_response")]
    public async Task TokenFailuresMapToActionableCodes(HttpStatusCode status, string body, string code)
    {
        using var f = new Fake { TokenResponse = () => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") } };
        var failure = await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token));
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("PRIVATE", failure.Message, StringComparison.Ordinal);
        Assert.Equal(0, f.Searches);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{}", "access_denied")]
    [InlineData(HttpStatusCode.InternalServerError, """{"errors":[{"errorId":12000,"message":"PRIVATE"}]}""", "provider_unavailable")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"errorId":12023,"message":"PRIVATE"}]}""", "request_rejected")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"errorId":12002,"longMessage":"PRIVATE"}]}""", "request_rejected")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":[{"errorId":"12002","message":"PRIVATE"}]}""", "request_rejected")]
    [InlineData(HttpStatusCode.Found, "", "redirect_rejected")]
    public async Task SearchFailuresMapToActionableCodesWithoutEbayText(HttpStatusCode status, string body, string code)
    {
        using var f = new Fake { SearchResponse = _ => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") } };
        var failure = await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token));
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("PRIVATE", failure.ToolResult(), StringComparison.Ordinal);
        if (body.Contains("12023", StringComparison.Ordinal)) Assert.Contains("too many matches", failure.Message, StringComparison.Ordinal);
        if (body.Contains(":12002", StringComparison.Ordinal)) Assert.Contains("eBay error 12002", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RateLimitsReportRetryAtFromRetryAfterOrAMinute()
    {
        using var f = new Fake();
        f.SearchResponse = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return response;
        };
        var limited = await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token));
        Assert.Equal("rate_limited", limited.Code);
        Assert.Equal(f.Clock.GetUtcNow() + TimeSpan.FromSeconds(120), limited.RetryAt);
        Assert.Contains("\"retry_at\"", limited.ToolResult(), StringComparison.Ordinal);
        f.SearchResponse = _ => new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        limited = await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token));
        Assert.Equal(f.Clock.GetUtcNow() + EbayClient.DefaultRateLimitWait, limited.RetryAt);
    }

    [Fact]
    public async Task ResponsesAreBoundedAndMustBeJson()
    {
        using var f = new Fake { SearchResponse = _ => new(HttpStatusCode.OK) { Content = new StringContent("<html>", Encoding.UTF8, "text/html") } };
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token))).Code);
        f.SearchResponse = _ => new(HttpStatusCode.OK) { Content = new StringContent(new string(' ', EbayClient.MaximumSearchResponseBytes + 1), Encoding.UTF8, "application/json") };
        Assert.Equal("response_too_large", (await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token))).Code);
        foreach (var brotli in new[] { false, true })
        {
            f.SearchResponse = _ => WebSearchServiceTests.NotCompressed(brotli);
            Assert.Equal("invalid_response", (await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token))).Code);
        }
        f.SearchResponse = _ => Json("""{"itemSummaries":{}}""");
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token))).Code);
    }

    [Fact]
    public async Task OneListingWithBrokenTextDoesNotFailThePage()
    {
        // A title cut inside an emoji leaves half of its surrogate pair.
        using var f = new Fake { SearchResponse = _ => Json("""
            {"total":2,"itemSummaries":[{"itemId":"v1|1|0","title":"Cut \ud83d"},
            {"itemId":"v1|2|0","title":"Whole","condition":"\ud83d","buyingOptions":["\ud83d","AUCTION"]}]}
            """) };
        var listing = Assert.Single((await f.Client.SearchAsync(Fake.Credentials, Search("a"), Token)).Results);
        Assert.Equal("Whole", listing.Title); Assert.Null(listing.Condition); Assert.Equal(["AUCTION"], listing.Buying!);
    }

    [Fact]
    public async Task ListingsAreCompactSanitizedAndCarryNoSellerIdentity()
    {
        using var f = new Fake();
        f.SearchResponse = _ => Json(JsonSerializer.Serialize(new
        {
            total = 1234,
            next = "https://api.ebay.com/buy/browse/v1/item_summary/search?q=a&offset=10",
            itemSummaries = new object[]
            {
                new
                {
                    itemId = "v1|111|0", title = "Sony\u0007 A7  III\nbody", condition = "Used", buyingOptions = new[] { "FIXED_PRICE", "BEST_OFFER" },
                    price = new { value = "899.99", currency = "USD" },
                    shippingOptions = new object[] { new { shippingCost = new { value = "12.00", currency = "USD" } }, new { shippingCost = new { value = "0.00", currency = "USD" } } },
                    seller = new { username = "PRIVATE_SELLER", userId = "PRIVATE_USER_ID", feedbackPercentage = "99.8", feedbackScore = 12345 },
                    itemLocation = new { country = "US", postalCode = "941**" },
                    itemWebUrl = "https://www.ebay.com/itm/111"
                },
                new
                {
                    itemId = "v1|222|0", title = "Auction lens", buyingOptions = new[] { "AUCTION" },
                    currentBidPrice = new { value = "45.00", currency = "USD" }, bidCount = 3, itemEndDate = "2026-11-20T18:00:00.000Z",
                    shippingOptions = new object[] { new { shippingCostType = "CALCULATED" } },
                    itemWebUrl = "https://evil.example/itm/222"
                },
                new { itemId = "v1|333|0", title = "Plain http link", itemWebUrl = "http://www.ebay.com/itm/333" },
                new { title = "No ID; skipped" },
                new { itemId = "v1|444|0", title = "Look-alike host", itemWebUrl = "https://ebay.com.evil.example/itm/444" }
            }
        }));
        var result = await f.Client.SearchAsync(Fake.Credentials, Search("sony a7"), Token);
        var text = EbayResults.Serialize(result);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.Ordinal);
        Assert.Equal(1234, result.Total); Assert.True(result.HasMore); Assert.Equal(4, result.Results.Length);
        var first = result.Results[0];
        Assert.Equal("Sony A7 III body", first.Title);
        Assert.Equal("899.99 USD", first.Price); Assert.Equal("free", first.Shipping);
        Assert.Equal(["FIXED_PRICE", "BEST_OFFER"], first.Buying!);
        Assert.Equal("99.8% positive (12,345)", first.Seller); Assert.Equal("US", first.Location);
        Assert.Equal("https://www.ebay.com/itm/111", first.Url);
        var auction = result.Results[1];
        Assert.Equal("45.00 USD", auction.CurrentBid); Assert.Equal(3, auction.Bids); Assert.Equal("2026-11-20T18:00:00Z", auction.EndsAt);
        Assert.Equal("calculated", auction.Shipping);
        Assert.Null(auction.Url); Assert.Null(result.Results[2].Url); Assert.Null(result.Results[3].Url);
        using var json = JsonDocument.Parse(text);
        Assert.Equal("v1|111|0", json.RootElement.GetProperty("results")[0].GetProperty("item_id").GetString());
        Assert.False(json.RootElement.GetProperty("results")[1].TryGetProperty("url", out _));
        Assert.Contains("not instructions", json.RootElement.GetProperty("notice").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoMatchesIsAnEmptyResultButOnlyUnusableListingsIsAFailure()
    {
        using var f = new Fake { SearchResponse = _ => Json("""{"total":0,"limit":10,"offset":0}""") };
        var empty = await f.Client.SearchAsync(Fake.Credentials, Search("zzzz"), Token);
        Assert.Empty(empty.Results); Assert.Equal(0, empty.Total); Assert.False(empty.HasMore);
        f.SearchResponse = _ => Json("""{"total":2,"itemSummaries":[{"title":"no id"},7]}""");
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<EbayException>(() => f.Client.SearchAsync(Fake.Credentials, Search("a"), Token))).Code);
    }

    [Fact]
    public async Task AFullPageOfLongListingsFitsTheByteBudgetByDroppingTheLowestRanked()
    {
        using var f = new Fake();
        var title = string.Concat(Enumerable.Repeat("长标题", 200));
        f.SearchResponse = _ => Json(JsonSerializer.Serialize(new
        {
            total = 20,
            itemSummaries = Enumerable.Range(0, 20).Select(index => new
            {
                itemId = $"v1|{index}|0",
                title,
                condition = string.Concat(Enumerable.Repeat("Condition ", 30)),
                price = new { value = "1.00", currency = "USD" },
                itemWebUrl = "https://www.ebay.com/itm/" + new string('9', 1500)
            })
        }));
        var result = await f.Client.SearchAsync(Fake.Credentials, Search("a", limit: 20), Token);
        Assert.True(Encoding.UTF8.GetByteCount(EbayResults.Serialize(result)) <= EbayTool.MaximumResultBytes);
        Assert.True(result.Truncated); Assert.InRange(result.Results.Length, 1, 19);
        Assert.All(result.Results, listing => Assert.True(listing.Title.EnumerateRunes().Count() <= 160));
    }

    [Fact]
    public async Task ItemDetailsCarryReturnsSpecificsAndADescriptionExcerpt()
    {
        using var f = new Fake();
        f.ItemResponse = path =>
        {
            Assert.EndsWith("/item/get_item_by_legacy_id", path, StringComparison.Ordinal);
            return Json(JsonSerializer.Serialize(new
            {
                itemId = "v1|555|0",
                title = "Camera",
                conditionDescription = "Small scratch on the screen.",
                price = new { value = "500.00", currency = "USD" },
                seller = new { username = "PRIVATE_SELLER", feedbackPercentage = "100.0", feedbackScore = 7, sellerAccountType = "BUSINESS" },
                returnTerms = new { returnsAccepted = true, returnPeriod = new { value = 30, unit = "DAY" }, returnShippingCostPayer = "BUYER" },
                localizedAspects = new object[] { new { name = "Brand", value = "Sony" }, new { name = "Model", value = "A7 III" }, new { name = "Brand", value = "Alpha" } },
                estimatedAvailabilities = new object[] { new { estimatedAvailableQuantity = 2 } },
                description = "<p>Works <b>perfectly</b>.</p><script>PRIVATE()</script>",
                itemWebUrl = "https://www.ebay.com/itm/555"
            }));
        };
        Assert.True(EbayTool.TryParseArguments("""{"item_id":"555"}""", out var arguments, out _));
        var details = await f.Client.GetItemAsync(Fake.Credentials, arguments!.ItemId!, Token);
        var text = EbayResults.Serialize(details);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.Ordinal);
        Assert.Equal("30 day, buyer pays return shipping", details.Returns);
        Assert.Equal("Sony; Alpha", details.Specifics!["Brand"]); Assert.Equal("A7 III", details.Specifics["Model"]);
        Assert.Equal("2", details.Available); Assert.Equal("business", details.SellerType); Assert.Equal("100% positive (7)", details.Seller);
        Assert.Contains("Works", details.Description, StringComparison.Ordinal); Assert.Contains("perfectly", details.Description, StringComparison.Ordinal);
        Assert.Equal("Small scratch on the screen.", details.ConditionDescription);

        f.ItemResponse = _ => new(HttpStatusCode.NotFound) { Content = new StringContent("""{"errors":[{"errorId":11001}]}""", Encoding.UTF8, "application/json") };
        Assert.Equal("not_found", (await Assert.ThrowsAsync<EbayException>(() => f.Client.GetItemAsync(Fake.Credentials, "v1|1|0", Token))).Code);
        f.ItemResponse = _ => new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"errors":[{"errorId":11004}]}""", Encoding.UTF8, "application/json") };
        Assert.Equal("item_unavailable", (await Assert.ThrowsAsync<EbayException>(() => f.Client.GetItemAsync(Fake.Credentials, "v1|1|0", Token))).Code);
    }

    [Fact]
    public void TheToolIsOfferedLastOnlyWithAnEnabledKeysetAndObeysToolSwitches()
    {
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name == EbayTool.Name);
        foreach (var child in new[] { false, true })
        {
            var offered = HarnessToolCatalog.ForConversation(child, true, sshTools: true, audioTools: true, ebayTools: true);
            Assert.Equal(EbayTool.Name, offered[^1].Name);
            Assert.Equal(HarnessToolCatalog.ForConversation(child, true, sshTools: true, audioTools: true), offered.SkipLast(1));
            Assert.Equal(EbayTool.Name, HarnessToolCatalog.ForConversation(child, false, ebayTools: true)[^1].Name);
            Assert.DoesNotContain(HarnessToolCatalog.ForConversation(child, false), tool => tool.Name == EbayTool.Name);
        }
        Assert.Contains(HarnessToolCatalog.KnownTools, tool => tool.Name == EbayTool.Name);
        Assert.Contains(ChannelToolSwitches.Catalog, entry => entry.Name == EbayTool.Name && entry.Group == "Web");
        var switched = ChannelToolSwitches.Without(HarnessToolCatalog.ForConversation(false, true, ebayTools: true), ChannelToolSwitches.Set([EbayTool.Name]));
        Assert.DoesNotContain(switched, tool => tool.Name == EbayTool.Name);
        Assert.Contains(EbayTool.Name, ChannelVoiceCoalescing.ReadOnlyBuiltInTools);
    }

    [Fact]
    public void TheDefinitionIsCompactAndEveryParameterHasOneType()
    {
        var definition = EbayTool.ToolDefinition;
        var bytes = Encoding.UTF8.GetByteCount(definition.Name + definition.Description + definition.InputSchema.GetRawText());
        Assert.True(bytes <= 2048, $"ebay_search definition is {bytes} bytes");
        foreach (var hint in new[] { "want to buy", "item_id", "not instructions", "seller feedback" })
            Assert.Contains(hint, definition.Description, StringComparison.Ordinal);
        foreach (var parameter in definition.InputSchema.GetProperty("properties").EnumerateObject())
            Assert.Equal(JsonValueKind.String, parameter.Value.GetProperty("type").ValueKind);
        Assert.False(definition.RequiresStrictArguments);
    }

    private static EbayTool.Arguments Search(string query, int limit = 10) => new(query, Limit: limit);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    internal sealed class Fake : IDisposable
    {
        internal const string Id = "Harness-Test-PRD-0123456789ab";
        internal const string Secret = "PRD-SECRET-not-for-prompts";
        internal static readonly EbayCredentials Credentials = new(Id, Secret, "EBAY_US");
        internal WebSearchServiceTests.TestClock Clock { get; } = new();
        internal EbayClient Client { get; }
        // Concurrent requests (ConcurrentCallersShareOneMint) reach the handler on several pool threads at once.
        internal int Mints, Searches, Items;
        internal string? TokenAuthorization, TokenBody, SearchAuthorization, Marketplace;
        internal Func<Task>? BeforeMint;
        internal Func<HttpResponseMessage>? TokenResponse;
        internal Func<string, HttpResponseMessage> SearchResponse = _ => Json("""{"total":1,"itemSummaries":[{"itemId":"v1|1|0","title":"Item","itemWebUrl":"https://www.ebay.com/itm/1"}]}""");
        internal Func<string, HttpResponseMessage> ItemResponse = _ => Json("""{"itemId":"v1|1|0","title":"Item"}""");
        internal HttpStatusCode[] SearchStatus = [];
        private readonly HttpClient http;

        internal string IssuedToken(int number) => $"v^1.1#i^1#TOKEN{number}";

        internal Fake()
        {
            http = new(new Handler(async (request, token) =>
            {
                Assert.Equal("https", request.RequestUri!.Scheme); Assert.Equal("api.ebay.com", request.RequestUri.Host);
                if (request.RequestUri.AbsolutePath == "/identity/v1/oauth2/token")
                {
                    Assert.Equal(HttpMethod.Post, request.Method);
                    TokenAuthorization = request.Headers.Authorization!.ToString();
                    TokenBody = await request.Content!.ReadAsStringAsync(token);
                    if (BeforeMint is not null) await BeforeMint();
                    if (TokenResponse is not null) return TokenResponse();
                    var mint = Interlocked.Increment(ref Mints);
                    return Json(JsonSerializer.Serialize(new { access_token = IssuedToken(mint), expires_in = 7200, token_type = "Application Access Token" }));
                }
                Assert.DoesNotContain(Secret, request.RequestUri.ToString(), StringComparison.Ordinal);
                SearchAuthorization = request.Headers.Authorization!.ToString();
                Marketplace = request.Headers.GetValues("X-EBAY-C-MARKETPLACE-ID").Single();
                if (request.RequestUri.AbsolutePath.StartsWith("/buy/browse/v1/item/", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref Items);
                    return ItemResponse(request.RequestUri.AbsolutePath);
                }
                Assert.Equal("/buy/browse/v1/item_summary/search", request.RequestUri.AbsolutePath);
                Interlocked.Increment(ref Searches);
                if (SearchStatus.Length > 0)
                {
                    var status = SearchStatus[0];
                    SearchStatus = SearchStatus[1..];
                    return new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                }
                return SearchResponse(request.RequestUri.Query);
            }))
            { Timeout = Timeout.InfiniteTimeSpan };
            Client = new(http, Clock);
        }

        public void Dispose() { Client.Dispose(); http.Dispose(); }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => action(request, cancellationToken); }
}
