using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using Xunit;
using static Harness.Server.Tests.McpTestServices;

namespace Harness.Server.Tests;

// The SDK adapter against in-process reference servers of each era (docs/mcp.md#connections).
public sealed class McpClientIntegrationTests
{
    private static JsonElement Arguments(object value) => JsonSerializer.SerializeToElement(value);

    [Theory]
    [InlineData(McpEra.July2026, "2026-07-28")]
    [InlineData(McpEra.November2025, "2025-11-25")]
    [InlineData(McpEra.LegacySse, null)]
    public async Task ConnectsListsEveryPageAndCallsInEachEra(McpEra era, string? expectedVersion)
    {
        await using var server = await McpReferenceServer.StartAsync(era, instructions: "Use search before fetch.");
        server.Tools = Enumerable.Range(1, 5).Select(index => McpReferenceServer.Tool($"tool_{index}")).ToArray();
        await using var session = await ConnectAsync(ReferenceConfig(server.Url));

        if (expectedVersion is not null) Assert.Equal(expectedVersion, session.ProtocolVersion);
        else Assert.NotEqual("2026-07-28", session.ProtocolVersion); // HTTP+SSE always uses the initialize handshake.
        Assert.Equal($"reference-{era}", session.ServerInfo!.Value.GetProperty("name").GetString());
        Assert.Equal("Use search before fetch.", session.Instructions);
        var tools = await session.ListToolsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["tool_1", "tool_2", "tool_3", "tool_4", "tool_5"], tools.Select(tool => tool.Name));
        Assert.Equal("object", tools[0].InputSchema.GetProperty("type").GetString());

        var result = await session.CallToolAsync("tool_3", Arguments(new { text = "hello" }), null, null, TestContext.Current.CancellationToken);
        Assert.False(result.IsError);
        Assert.Equal("""{"text":"hello"}""", Assert.Single(result.Content).Text);
        Assert.Equal("tool_3", Assert.Single(server.CalledTools));
    }

    // A Node server that cuts text inside an emoji escapes half of a surrogate pair, which System.Text.Json refuses.
    [Fact]
    public async Task TextCutInsideASurrogatePairReadsAsAReplacementCharacter()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025, configure: McpReferenceServer.Answering("tools/call", """
            "result":{"content":[{"type":"text","text":"cut \ud83d"},{"type":"text","text":"whole \ud83d\ude00"}]}
            """));
        server.Tools = [McpReferenceServer.Tool("echo")];
        await using var session = await ConnectAsync(ReferenceConfig(server.Url));
        var result = await session.CallToolAsync("echo", Arguments(new { text = "x" }), null, null, TestContext.Current.CancellationToken);
        Assert.Equal(["cut \ufffd", "whole \ud83d\ude00"], result.Content.Select(item => item.Text));
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task ResultContentIsMappedWithoutTheSdkTypes(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools = [McpReferenceServer.Tool("everything")];
        var png = GeneratedImageSanitizerTests.CreatePng(false);
        server.Call = (_, _, _) => ValueTask.FromResult(new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "first" },
                ImageContentBlock.FromBytes(png, "image/png"),
                AudioContentBlock.FromBytes(new byte[] { 1, 2, 3 }, "audio/wav"),
                new EmbeddedResourceBlock { Resource = new TextResourceContents { Uri = "file:///notes.txt", Text = "embedded", MimeType = "text/plain" } },
                new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(new byte[] { 9, 8 }, "file:///blob.bin", "application/octet-stream") },
                new ResourceLinkBlock { Uri = "https://example.test/doc", Name = "doc", MimeType = "text/html" }
            ],
            StructuredContent = JsonSerializer.SerializeToElement(new { count = 2 }),
            IsError = true
        });
        await using var session = await ConnectAsync(ReferenceConfig(server.Url));
        var result = await session.CallToolAsync("everything", Arguments(new { text = "x" }), null, null, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(2, result.StructuredContent!.Value.GetProperty("count").GetInt32());
        Assert.Equal(["text", "image", "audio", "resource", "resource", "resource_link"], result.Content.Select(item => item.Type));
        Assert.Equal(png, result.Content[1].Data);
        Assert.Equal("image/png", result.Content[1].MimeType);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Content[2].Data);
        Assert.Equal(("embedded", "file:///notes.txt"), (result.Content[3].Text, result.Content[3].Uri));
        Assert.Equal(new byte[] { 9, 8 }, result.Content[4].Data);
        Assert.Equal(("https://example.test/doc", "doc"), (result.Content[5].Uri, result.Content[5].Name));
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task ProgressIsReportedAndCancellationReachesTheServer(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools = [McpReferenceServer.Tool("slow")];
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Call = async (request, context, token) =>
        {
            if (request.ProgressToken is { } progressToken)
                await context.Server.NotifyProgressAsync(progressToken, new() { Progress = 1, Total = 2, Message = "halfway" },
                    cancellationToken: token);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return new CallToolResult();
        };
        await using var session = await ConnectAsync(ReferenceConfig(server.Url));
        var reports = new List<McpProgress>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var call = session.CallToolAsync("slow", Arguments(new { text = "x" }), new SynchronousProgress(reports.Add), null, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await TestWait.UntilAsync(() => reports.Count > 0);
        Assert.Equal(new McpProgress(1, 2, "halfway"), reports[0]);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        // 2026-07-28 closes the request's stream; legacy sessions send notifications/cancelled.
        if (era == McpEra.November2025) await TestWait.UntilAsync(() => server.Methods.Contains("notifications/cancelled"));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LegacyListChangeNotificationsReachTheAdapter()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025);
        server.Tools = [McpReferenceServer.Tool("one")];
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await ConnectAsync(ReferenceConfig(server.Url), changed: () =>
        {
            changed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        await session.ListToolsAsync(TestContext.Current.CancellationToken);
        await server.NotifyToolsChangedAsync();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task July2026ListChangeNotificationsReachTheAdapterOverTheListenStream()
    {
        // A 2026-07-28 server that announces tools.listChanged: a session with a handler holds one
        // subscriptions/listen stream and receives the notification on it; one without (an owner's) opens none.
        await using var server = await McpReferenceServer.StartAsync(McpEra.July2026, listen: true);
        server.Tools = [McpReferenceServer.Tool("one")];
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listening = await ConnectAsync(ReferenceConfig(server.Url), changed: () =>
        {
            changed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        Assert.Equal("2026-07-28", listening.ProtocolVersion);
        await TestWait.UntilAsync(() => !server.Listeners.IsEmpty);
        // An owner's session: no list-change handler (McpConnectRequest.ListsChanged null).
        await using (var owner = await new McpSdkClientFactory(McpHttp.AddressPolicy.Production).ConnectAsync(
                         new(ReferenceConfig(server.Url), null, null, null), TestContext.Current.CancellationToken))
            await owner.ListToolsAsync(TestContext.Current.CancellationToken);
        await server.NotifyListenersAsync();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(server.Methods, method => method == RequestMethods.SubscriptionsListen);
        Assert.Single(server.Listeners);
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task ListedToolsKeepTheSdksHeaderMirroringAndItsAnnotationValidation(McpEra era)
    {
        // Harness reads tools/list pages itself (bounded); the SDK still learns each tool, so a call
        // mirrors x-mcp-header arguments, and a tool with an invalid annotation is left out as the
        // SDK's own listing leaves it out.
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools =
        [
            McpReferenceServer.Tool("regional", """{"type":"object","properties":{"region":{"type":"string","x-mcp-header":"Region"}}}"""),
            McpReferenceServer.Tool("broken", """{"type":"object","properties":{"region":{"type":"string","x-mcp-header":""}}}"""),
            McpReferenceServer.Tool("plain"),
        ];
        await using var session = await ConnectAsync(ReferenceConfig(server.Url));
        Assert.Equal(["regional", "plain"], (await session.ListToolsAsync(TestContext.Current.CancellationToken)).Select(tool => tool.Name));
        await session.CallToolAsync("regional", Arguments(new { region = "eu-west" }), null, null, TestContext.Current.CancellationToken);
        Assert.Contains(server.RequestHeaders, headers => headers.TryGetValue("Mcp-Param-Region", out var value) && value.ToString() == "eu-west");
    }

    [Fact]
    public async Task StaticHeadersAndTheBearerTokenAreSentAsHeadersOnly()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025);
        server.Tools = [McpReferenceServer.Tool("one")];
        var credential = new McpStaticCredential(new Dictionary<string, string> { ["X-Api-Key"] = "key-1234567" }, "secret-token-abc");
        await using (var session = await ConnectAsync(ReferenceConfig(server.Url, auth: McpAuthKinds.Bearer), credential))
            await session.ListToolsAsync(TestContext.Current.CancellationToken);
        Assert.All(server.RequestHeaders.Where(headers => headers.ContainsKey("Mcp-Session-Id") || headers.ContainsKey("Content-Type")),
            headers =>
            {
                Assert.Equal("Bearer secret-token-abc", headers.Authorization.ToString());
                Assert.Equal("key-1234567", headers["X-Api-Key"].ToString());
            });
        Assert.DoesNotContain(server.RequestHeaders, headers => headers.Values.Any(value => value.ToString().Contains("secret-token-abc"))
            && !headers.Authorization.ToString().Contains("secret-token-abc"));
        Assert.DoesNotContain("secret-token-abc", credential.ToString());
        Assert.Equal("refused [redacted] and [redacted]", McpConnectionManager.Describe(ReferenceConfig(server.Url, auth: McpAuthKinds.Bearer),
            new HttpRequestException("refused secret-token-abc and key-1234567"), credential.Secrets().ToArray()));
    }

    [Fact]
    public async Task PrivateDestinationsAreRefusedWithoutTheAllowance()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025);
        // https is checked at connect, before any TLS handshake: loopback is not public.
        var https = new UriBuilder(server.Url) { Scheme = "https" }.Uri;
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ReferenceConfig(https, allowPrivate: false)));
        Assert.Equal(GuardedConnectionFailure.BlockedDestination, GuardedConnectionException.Find(refused)!.Failure);
        Assert.Contains("Allow private network address", McpConnectionManager.Describe(ReferenceConfig(https, allowPrivate: false), refused, []));
        // Plain http reaches only private addresses, and only with the allowance.
        refused = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ReferenceConfig(server.Url, allowPrivate: false)));
        Assert.Equal(GuardedConnectionFailure.BlockedDestination, GuardedConnectionException.Find(refused)!.Failure);
        await using var allowed = await ConnectAsync(ReferenceConfig(server.Url));
        Assert.Equal("2025-11-25", allowed.ProtocolVersion);
        Assert.False(WebFetchAddressPolicy.IsPrivateNetwork(IPAddress.Parse("169.254.169.254")));
        Assert.False(WebFetchAddressPolicy.IsPrivateNetwork(IPAddress.Parse("fe80::1")));
        Assert.True(WebFetchAddressPolicy.IsPrivateNetwork(IPAddress.Parse("192.168.1.10")));
        Assert.True(WebFetchAddressPolicy.IsPrivateNetwork(IPAddress.Parse("::ffff:10.1.2.3")));
        Assert.True(WebFetchAddressPolicy.IsPrivateNetwork(IPAddress.Parse("fd00::5")));
    }

    [Fact]
    public async Task CrossOriginRedirectsAreRefusedAndSameOriginHopsAreReconnectedThroughTheGuard()
    {
        await using var target = await McpReferenceServer.StartAsync(McpEra.November2025);
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025, configure: app =>
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/elsewhere")
                {
                    context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                    context.Response.Headers.Location = target.Url.AbsoluteUri;
                    return;
                }
                if (context.Request.Path == "/moved")
                {
                    // Close the connection so the next hop must connect (and resolve) again.
                    context.Response.Headers.Connection = "close";
                    context.Response.StatusCode = StatusCodes.Status308PermanentRedirect;
                    context.Response.Headers.Location = "/mcp";
                    return;
                }
                await next(context);
            }), address: IPAddress.Any);
        server.Tools = [McpReferenceServer.Tool("one")];
        var crossOrigin = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(ReferenceConfig(new Uri(server.BaseAddress, "elsewhere"))));
        Assert.Contains("another origin", McpConnectionManager.Describe(ReferenceConfig(server.Url), crossOrigin, []));
        Assert.Empty(target.RequestHeaders);

        // The same-origin hop is followed through a new guarded connection.
        await using (var followed = await ConnectAsync(ReferenceConfig(new Uri(server.BaseAddress, "moved"))))
            Assert.Single(await followed.ListToolsAsync(TestContext.Current.CancellationToken));

        // A name that rebinds to a refused address after the first connection: the hop is refused.
        var port = server.BaseAddress.Port;
        var answers = 0;
        var rebinding = new McpHttp.AddressPolicy(_ => false,
            address => address.Equals(IPAddress.Loopback),
            (_, _) => Task.FromResult(new[] { Interlocked.Increment(ref answers) == 1 ? IPAddress.Loopback : IPAddress.Parse("127.0.0.2") }));
        var rebound = await Assert.ThrowsAnyAsync<Exception>(() =>
            ConnectAsync(ReferenceConfig(new Uri($"http://rebind.test:{port}/moved")), policy: rebinding));
        Assert.Equal(GuardedConnectionFailure.BlockedDestination, GuardedConnectionException.Find(rebound)!.Failure);
        Assert.True(answers >= 2);
    }

    private sealed class SynchronousProgress(Action<McpProgress> report) : IProgress<McpProgress>
    {
        public void Report(McpProgress value) => report(value);
    }
}

internal static class TestWait
{
    internal static async Task UntilAsync(Func<Task<bool>> condition, int timeoutMilliseconds = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!await condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("The condition was not reached.");
            await Task.Delay(50);
        }
    }

    internal static async Task UntilAsync(Func<bool> condition, int timeoutMilliseconds = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("The condition was not reached.");
            await Task.Delay(20);
        }
    }
}
