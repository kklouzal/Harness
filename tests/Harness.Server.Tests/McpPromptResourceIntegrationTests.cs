using System.Text.Json;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Server.Tests;

// Prompts, resources and completion through the SDK adapter against in-process reference servers of
// both eras (docs/mcp.md#prompts, #resources).
public sealed class McpPromptResourceIntegrationTests
{
    private static McpServerConfig Config(Uri url) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "ref", url, McpTransports.Auto, McpAuthKinds.None, true, false, false, 10, 120, 32_768, null, 1);

    private static Task<IMcpSession> ConnectAsync(Uri url) =>
        new McpSdkClientFactory(McpHttp.AddressPolicy.Production).ConnectAsync(
            new(Config(url), null, null, () => ValueTask.CompletedTask), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task PromptsAreListedPageByPageAndFetchedWithTheirRolesAndContent(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era, prompts: true);
        server.Prompts = [McpReferenceServer.Prompt("review", ("repo", true), ("focus", false)), McpReferenceServer.Prompt("plain"),
            McpReferenceServer.Prompt("third")];
        var png = GeneratedImageSanitizerTests.CreatePng(false);
        server.GetPrompt = (request, _) => ValueTask.FromResult(new GetPromptResult
        {
            Description = "Review a repository.",
            Messages =
            [
                new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Review " + request.Arguments!["repo"] } },
                new PromptMessage { Role = Role.Assistant, Content = new TextContentBlock { Text = "On it." } },
                new PromptMessage { Role = Role.User, Content = ImageContentBlock.FromBytes(png, "image/png") },
                new PromptMessage { Role = Role.User, Content = new EmbeddedResourceBlock
                    { Resource = new TextResourceContents { Uri = "file:///a.txt", Text = "inline", MimeType = "text/plain" } } }
            ]
        });
        await using var session = await ConnectAsync(server.Url);
        Assert.Equal(new McpServerFeatures(true, false, false), session.Features);

        var first = await session.ListPromptsAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(["review", "plain"], first.Items.Select(prompt => prompt.Name));
        Assert.Equal([new McpPromptArgument("repo", null, "The repo.", true), new McpPromptArgument("focus", null, "The focus.", false)],
            first.Items[0].Arguments);
        var second = await session.ListPromptsAsync(first.NextCursor, TestContext.Current.CancellationToken);
        Assert.Equal(["third"], second.Items.Select(prompt => prompt.Name));
        Assert.Null(second.NextCursor);

        var result = await session.GetPromptAsync("review", new Dictionary<string, string> { ["repo"] = "acme/web" },
            TestContext.Current.CancellationToken);
        Assert.Equal("Review a repository.", result.Description);
        Assert.Equal(["user", "assistant", "user", "user"], result.Messages.Select(message => message.Role));
        Assert.Equal("Review acme/web", result.Messages[0].Content.Text);
        Assert.Equal("image", result.Messages[2].Content.Type);
        Assert.Equal(png, result.Messages[2].Content.Data);
        Assert.Equal(("resource", "inline", "file:///a.txt"), (result.Messages[3].Content.Type, result.Messages[3].Content.Text,
            result.Messages[3].Content.Uri));
        var request = Assert.Single(server.PromptRequests);
        Assert.Equal(("review", "acme/web"), (request.Name, request.Arguments!["repo"].GetString()));
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task ResourcesTemplatesReadsAndCompletionReachTheServer(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era, resources: true, completions: true);
        server.Resources = Enumerable.Range(1, 3).Select(index => new Resource
        {
            Uri = $"file:///doc{index}.md",
            Name = $"doc{index}",
            MimeType = "text/markdown",
            Size = index * 10
        }).ToArray();
        server.ResourceTemplates = [new ResourceTemplate { UriTemplate = "github://{owner}/{repo}", Name = "repo" }];
        server.ReadResource = (uri, _) => ValueTask.FromResult(new ReadResourceResult
        {
            Contents = uri.EndsWith(".bin", StringComparison.Ordinal)
                ? [BlobResourceContents.FromBytes(new byte[] { 1, 2 }, uri, "application/octet-stream")]
                : [new TextResourceContents { Uri = uri, Text = "# " + uri, MimeType = "text/markdown" }]
        });
        await using var session = await ConnectAsync(server.Url);
        Assert.Equal(new McpServerFeatures(false, true, true), session.Features);

        var page = await session.ListResourcesAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal([new McpResource("file:///doc1.md", "doc1", null, null, "text/markdown", 10),
            new McpResource("file:///doc2.md", "doc2", null, null, "text/markdown", 20)], page.Items);
        Assert.Single((await session.ListResourcesAsync(page.NextCursor, TestContext.Current.CancellationToken)).Items);
        Assert.Equal("github://{owner}/{repo}",
            Assert.Single((await session.ListResourceTemplatesAsync(null, TestContext.Current.CancellationToken)).Items).UriTemplate);

        var text = Assert.Single(await session.ReadResourceAsync("file:///doc1.md", TestContext.Current.CancellationToken));
        Assert.Equal(("resource", "# file:///doc1.md", "text/markdown"), (text.Type, text.Text, text.MimeType));
        var blob = Assert.Single(await session.ReadResourceAsync("file:///x.bin", TestContext.Current.CancellationToken));
        Assert.Equal(new byte[] { 1, 2 }, blob.Data);

        var completion = await session.CompleteAsync(new("resource_template", "github://{owner}/{repo}"), "repo", "we",
            new Dictionary<string, string> { ["owner"] = "acme" }, TestContext.Current.CancellationToken);
        Assert.Equal(["we1", "we2", "we3"], completion.Values);
        Assert.Equal((3, false), (completion.Total, completion.HasMore));
        var sent = Assert.Single(server.CompleteRequests);
        Assert.Equal(("repo", "we", "acme"), (sent.Argument.Name, sent.Argument.Value, sent.Context!.Arguments!["owner"]));
        Assert.Equal("github://{owner}/{repo}", Assert.IsType<ResourceTemplateReference>(sent.Ref).Uri);
        await session.CompleteAsync(new("prompt", "review"), "repo", "", null, TestContext.Current.CancellationToken);
        Assert.Equal("review", Assert.IsType<PromptReference>(server.CompleteRequests.Last().Ref).Name);
    }

    [Fact]
    public async Task AServerWithoutPromptsOrResourcesAdvertisesNoFeatures()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025);
        await using var session = await ConnectAsync(server.Url);
        Assert.Equal(McpServerFeatures.None, session.Features);
    }

    [Fact]
    public async Task ListChangesOfPromptsReachTheAdapter()
    {
        await using var server = await McpReferenceServer.StartAsync(McpEra.November2025, prompts: true);
        var changed = 0;
        await using var session = await new McpSdkClientFactory(McpHttp.AddressPolicy.Production).ConnectAsync(
            new(Config(server.Url), null, null, () => { Interlocked.Increment(ref changed); return ValueTask.CompletedTask; }),
            TestContext.Current.CancellationToken);
        await session.ListPromptsAsync(null, TestContext.Current.CancellationToken);
        foreach (var connected in server.Sessions.Distinct())
            await connected.SendNotificationAsync(NotificationMethods.PromptListChangedNotification,
                cancellationToken: TestContext.Current.CancellationToken);
        await TestWait.UntilAsync(() => Volatile.Read(ref changed) > 0);
    }
}
