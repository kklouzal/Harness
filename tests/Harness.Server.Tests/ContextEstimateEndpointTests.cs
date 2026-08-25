using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ContextEstimateEndpointTests
{
    [PostgreSqlFact]
    public async Task Estimate_IsOwnershipCheckedOrderedExactAndReturnsCandidateDelta()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString,
                $"context-owner-{Guid.NewGuid():N}",
                "Owner",
                "http://provider.invalid/prefix/",
                "/models/gemma.gguf"));
        var other = await DatabaseInitializer.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString,
                $"context-other-{Guid.NewGuid():N}",
                "Other",
                "http://provider.invalid/prefix/",
                "/models/gemma.gguf"));
        var handler = CountingHandler.Available();
        try
        {
            await using var ownerFactory = new ContextFactory(connectionString, owner, handler);
            await using var otherFactory = new ContextFactory(connectionString, other, handler);
            using var ownerClient = ownerFactory.CreateClient();
            using var otherClient = otherFactory.CreateClient();
            using var agentResponse = await ownerClient.PostAsJsonAsync("/api/agents", new
            {
                name = "Counter",
                systemPrompt = "Exact system"
            });
            var agent = (await agentResponse.Content.ReadFromJsonAsync<AgentResponse>())!;
            using var conversationResponse = await ownerClient.PostAsJsonAsync(
                $"/api/agents/{agent.Id}/conversations",
                new { title = "Count me" });
            var conversation = (await conversationResponse.Content.ReadFromJsonAsync<ConversationResponse>())!;
            await Post(ownerClient, conversation.Id, "First");
            await Post(ownerClient, conversation.Id, "Second");

            var callsBeforeHidden = handler.Requests.Count;
            using var hidden = await otherClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = "Hidden" });
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.Equal(callsBeforeHidden, handler.Requests.Count);

            var currentOnlyStart = handler.Requests.Count;
            using var currentOnlyResponse = await ownerClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = (string?)null });
            var currentOnly = await currentOnlyResponse.Content.ReadFromJsonAsync<EstimateResponse>();

            Assert.Equal(HttpStatusCode.OK, currentOnlyResponse.StatusCode);
            Assert.NotNull(currentOnly);
            Assert.Equal(14, currentOnly.PromptTokens);
            Assert.Equal(14, currentOnly.CurrentPromptTokens);
            Assert.Equal(0, currentOnly.CandidateMessageTokens);
            AssertEstimateCalls(handler.Requests[currentOnlyStart..], exactCounts: 1);

            var candidateStart = handler.Requests.Count;
            using var response = await ownerClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = "Candidate" });
            var estimate = await response.Content.ReadFromJsonAsync<EstimateResponse>();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotNull(estimate);
            Assert.Equal(100, estimate.ContextMaximum);
            Assert.Equal(14, estimate.CurrentPromptTokens);
            Assert.Equal(19, estimate.PromptTokens);
            Assert.Equal(5, estimate.CandidateMessageTokens);
            Assert.Equal(81, estimate.AvailableTokens);
            AssertEstimateCalls(handler.Requests[candidateStart..], exactCounts: 2);
            Assert.Contains(handler.AppliedMessages, messages => messages.SequenceEqual(new[]
            {
                ("system", "Exact system"),
                ("user", "First"),
                ("user", "Second")
            }));
            Assert.Contains(handler.AppliedMessages, messages => messages.SequenceEqual(new[]
            {
                ("system", "Exact system"),
                ("user", "First"),
                ("user", "Second"),
                ("user", "Candidate")
            }));
            Assert.All(handler.TokenizeBodies, body => Assert.True(body.AddSpecial));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private static void AssertEstimateCalls(
        IReadOnlyList<(HttpMethod Method, string Path)> requests,
        int exactCounts)
    {
        Assert.Equal(2 + (exactCounts * 2), requests.Count);
        Assert.Equal(
            ["/prefix/props", "/prefix/v1/models"],
            requests.Take(2).Select(x => x.Path).Order());
        Assert.All(requests.Take(2), request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal(
            Enumerable.Range(0, exactCounts)
                .SelectMany(_ => new[] { "/prefix/apply-template", "/prefix/tokenize" }),
            requests.Skip(2).Select(x => x.Path));
        Assert.All(requests.Skip(2), request => Assert.Equal(HttpMethod.Post, request.Method));
    }

    [PostgreSqlFact]
    public async Task Estimate_ValidatesCandidate_AndReturnsBounded503WhenCountingUnavailable()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await DatabaseInitializer.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"context-errors-{Guid.NewGuid():N}", "Owner"));
        var handler = CountingHandler.UnavailableCounting();
        try
        {
            await using var factory = new ContextFactory(connectionString, owner, handler);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);

            foreach (var invalid in new string?[] { "", "   ", new string('x', 20_001) })
            {
                using var response = await client.PostAsJsonAsync(
                    $"/api/conversations/{conversation.Id}/context-estimate",
                    new { candidateMessage = invalid });
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }

            using var currentOnly = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = (string?)null });
            var text = await currentOnly.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, currentOnly.StatusCode);
            Assert.Contains("unavailable", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("provider.invalid", text, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive", text, StringComparison.Ordinal);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    private static async Task Post(HttpClient client, Guid conversationId, string content)
    {
        using var response = await client.PostAsJsonAsync(
            $"/api/conversations/{conversationId}/messages",
            new { content });
        response.EnsureSuccessStatusCode();
    }

    private sealed class ContextFactory(
        string connectionString,
        CurrentUser user,
        CountingHandler handler) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = connectionString,
                    ["LlamaCpp:BaseUrl"] = "http://provider.invalid/prefix/",
                    ["LlamaCpp:Model"] = "/models/gemma.gguf",
                    ["LlamaCpp:RequestTimeoutSeconds"] = "120"
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<ICodexStartupAdmission>();
                services.AddSingleton<ICodexStartupAdmission, TestCodexStartupAdmission>();
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(user));
                services.AddHttpClient("llama.cpp").ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class CountingHandler(bool countingAvailable) : HttpMessageHandler
    {
        private readonly object _gate = new();
        internal List<(HttpMethod Method, string Path)> Requests { get; } = [];
        internal List<(string Role, string Content)[]> AppliedMessages { get; } = [];
        internal List<(string Content, bool AddSpecial)> TokenizeBodies { get; } = [];

        internal static CountingHandler Available() => new(true);
        internal static CountingHandler UnavailableCounting() => new(false);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_gate) Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/prefix/props":
                    return Json("{\"default_generation_settings\":{\"n_ctx\":100}}");
                case "/prefix/v1/models":
                    return Json("{\"data\":[{\"id\":\"/models/gemma.gguf\",\"n_ctx\":100,\"n_ctx_train\":999}]}" );
                case "/prefix/apply-template":
                    if (!countingAvailable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("sensitive provider error")
                        };
                    }
                    using (var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var messages = document.RootElement.GetProperty("messages").EnumerateArray()
                            .Select(item => (
                                item.GetProperty("role").GetString()!,
                                item.GetProperty("content").GetString()!))
                            .ToArray();
                        lock (_gate) AppliedMessages.Add(messages);
                        var marker = messages.Length switch
                        {
                            3 => "current",
                            4 => "inclusive",
                            _ => "other"
                        };
                        return Json($"{{\"prompt\":\"{marker}\"}}");
                    }
                case "/prefix/tokenize":
                    using (var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var content = document.RootElement.GetProperty("content").GetString()!;
                        var addSpecial = document.RootElement.GetProperty("add_special").GetBoolean();
                        lock (_gate) TokenizeBodies.Add((content, addSpecial));
                        var count = content switch { "current" => 14, "inclusive" => 19, _ => 2 };
                        return Json(JsonSerializer.Serialize(new { tokens = Enumerable.Range(0, count) }));
                    }
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private sealed record EstimateResponse(
        int ContextMaximum,
        int PromptTokens,
        int CurrentPromptTokens,
        int CandidateMessageTokens,
        int AvailableTokens);
}
