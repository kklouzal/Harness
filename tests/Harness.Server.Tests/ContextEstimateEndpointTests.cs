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
    public async Task ContextResetPreservesTranscriptAndStartsTheNextPromptFresh()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString, $"context-reset-{Guid.NewGuid():N}", "Owner",
                "http://provider.invalid/prefix/", "/models/gemma.gguf"));
        var handler = CountingHandler.Available();
        try
        {
            await using var factory = new ContextFactory(connectionString, owner, handler);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            await Post(client, conversation.Id, "Old question");
            await Post(client, conversation.Id, "Old answer follow-up");

            using var reset = await client.PostAsync(
                $"/api/conversations/{conversation.Id}/context-reset", null);
            reset.EnsureSuccessStatusCode();
            using var resetBody = JsonDocument.Parse(await reset.Content.ReadAsStringAsync());
            Assert.Equal("cleared", resetBody.RootElement.GetProperty("status").GetString());

            using var messages = await client.GetAsync($"/api/conversations/{conversation.Id}/messages");
            messages.EnsureSuccessStatusCode();
            Assert.Equal(2, (await messages.Content.ReadFromJsonAsync<MessageResponse[]>())!.Length);

            using var estimate = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = "New question" });
            estimate.EnsureSuccessStatusCode();
            Assert.Contains(handler.AppliedMessages, applied => applied.SequenceEqual(new[]
            {
                ("system", HarnessTranscript.WithCompactionAwareness("Answer carefully.\n\n" + TaskLedgerTexts.ChatPrompt)),
                ("user", "New question")
            }));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CodexEstimateReturnsBoundedUnavailableInsteadOfUnsupportedProviderFailure()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString, $"context-codex-{Guid.NewGuid():N}", "Owner"));
        var handler = CountingHandler.Available();
        try
        {
            await using var factory = new ContextFactory(connectionString, owner, handler);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var providerResponse = await client.PostAsJsonAsync("/api/providers", new
            {
                name = "Codex subscription",
                type = ProviderTypes.Codex,
                baseUrl = (string?)null,
                model = "gpt-codex",
                requestTimeoutSeconds = 30,
                enabled = true,
                displayOrder = 1
            });
            providerResponse.EnsureSuccessStatusCode();
            using var providerBody = JsonDocument.Parse(
                await providerResponse.Content.ReadAsStringAsync());
            var providerId = providerBody.RootElement.GetProperty("id").GetGuid();
            using var switchResponse = await client.PutAsync(
                $"/api/conversations/{conversation.Id}/provider/{providerId}", null);
            switchResponse.EnsureSuccessStatusCode();

            using var response = await client.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = "Candidate" });
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("unavailable", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(nameof(UnsupportedProviderTypeException), text, StringComparison.Ordinal);
            Assert.Empty(handler.Requests);
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Estimate_IsOwnershipCheckedOrderedExactAndReturnsCandidateDelta()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(
                connectionString,
                $"context-owner-{Guid.NewGuid():N}",
                "Owner",
                "http://provider.invalid/prefix/",
                "/models/gemma.gguf"));
        var other = await TestDatabase.InitializeAsync(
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

            // Discovery is a separate cached operation; assertions below count only
            // the actual metadata and exact prompt measurements.
            var provider = await ownerFactory.Services.GetRequiredService<IProviderRegistryReader>()
                .GetDefaultChatAsync(owner.Id, CancellationToken.None);
            await ownerFactory.Services.GetRequiredService<ThinkingControlDiscovery>()
                .ResolveAsync(provider!, CancellationToken.None);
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
            AssertEstimateCalls(handler.Requests[currentOnlyStart..], readsMetadata: true, exactCounts: 1);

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
            // The metadata and the stored context's count are a moment old: only the draft needs a call.
            AssertEstimateCalls(handler.Requests[candidateStart..], readsMetadata: false, exactCounts: 1);
            Assert.Contains(handler.AppliedMessages, messages => messages.SequenceEqual(new[]
            {
                ("system", HarnessTranscript.WithCompactionAwareness("Exact system\n\n" + TaskLedgerTexts.ChatPrompt)),
                ("user", "First"),
                ("user", "Second")
            }));
            Assert.Contains(handler.AppliedMessages, messages => messages.SequenceEqual(new[]
            {
                ("system", HarnessTranscript.WithCompactionAwareness("Exact system\n\n" + TaskLedgerTexts.ChatPrompt)),
                ("user", "First"),
                ("user", "Second"),
                ("user", "Candidate")
            }));
            Assert.All(handler.TokenizeBodies, body => Assert.True(body.AddSpecial));

            await InsertCompletedToolExecution(
                connectionString, owner.Id, conversation.Id, "First");
            var toolAwareStart = handler.AppliedPayloads.Count;
            using var toolAwareResponse = await ownerClient.PostAsJsonAsync(
                $"/api/conversations/{conversation.Id}/context-estimate",
                new { candidateMessage = "Candidate" });
            toolAwareResponse.EnsureSuccessStatusCode();

            var toolAwarePayloads = handler.AppliedPayloads[toolAwareStart..];
            Assert.Equal(2, toolAwarePayloads.Count);
            using var currentPayload = JsonDocument.Parse(toolAwarePayloads[0]);
            var toolAwareMessages = currentPayload.RootElement.GetProperty("messages")
                .EnumerateArray().ToArray();
            Assert.Equal(
                ["system", "user", "assistant", "tool", "user"],
                toolAwareMessages.Select(message => message.GetProperty("role").GetString()));
            var call = Assert.Single(toolAwareMessages[2].GetProperty("tool_calls").EnumerateArray());
            Assert.Equal("estimate_call", call.GetProperty("id").GetString());
            Assert.Equal("exec", call.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("estimate_call", toolAwareMessages[3].GetProperty("tool_call_id").GetString());
            Assert.Equal("tool output", toolAwareMessages[3].GetProperty("content").GetString());
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id, other.Id);
        }
    }

    private static void AssertEstimateCalls(
        IReadOnlyList<(HttpMethod Method, string Path)> requests,
        bool readsMetadata,
        int exactCounts)
    {
        var metadata = readsMetadata ? 2 : 0;
        Assert.Equal(metadata + (exactCounts * 2), requests.Count);
        Assert.Equal(
            readsMetadata ? ["/prefix/props", "/prefix/v1/models"] : [],
            requests.Take(metadata).Select(x => x.Path).Order());
        Assert.All(requests.Take(metadata), request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.Equal(
            Enumerable.Range(0, exactCounts)
                .SelectMany(_ => new[] { "/prefix/apply-template", "/prefix/tokenize" }),
            requests.Skip(metadata).Select(x => x.Path));
        Assert.All(requests.Skip(metadata), request => Assert.Equal(HttpMethod.Post, request.Method));
    }

    [PostgreSqlFact]
    public async Task Estimate_ValidatesCandidate_AndReturnsBounded503WhenCountingUnavailable()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(
            PostgresTestSupport.Configuration(connectionString, $"context-errors-{Guid.NewGuid():N}", "Owner",
                "http://provider.invalid/prefix/", "/models/gemma.gguf"));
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
            Assert.Contains("apply-template", text, StringComparison.Ordinal);
            Assert.Contains("HTTP 500", text, StringComparison.Ordinal);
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

    private static async Task InsertCompletedToolExecution(
        string connectionString,
        Guid ownerUserId,
        Guid conversationId,
        string userContent)
    {
        const string sql = """
            WITH inserted_run AS (
                INSERT INTO runs (
                    id, owner_user_id, conversation_id, status,
                    started_at, completed_at)
                VALUES (
                    @run_id, @owner_user_id, @conversation_id, 'succeeded',
                    clock_timestamp(), clock_timestamp())
                RETURNING id, owner_user_id, conversation_id
            ),
            linked_message AS (
                UPDATE messages m
                SET run_id = r.id, run_sequence = 0
                FROM inserted_run r
                WHERE m.owner_user_id = r.owner_user_id
                  AND m.conversation_id = r.conversation_id
                  AND m.role = 'user'
                  AND m.content = @content
                  AND m.run_id IS NULL
                RETURNING m.owner_user_id, m.conversation_id, m.run_id
            )
            INSERT INTO tool_executions (
                id, owner_user_id, agent_id, conversation_id, run_id,
                sequence, run_sequence, provider_call_id, provider_turn_id,
                provider_tool_name, provider_arguments_json, provider_result_content,
                command, status, stdout, stderr, exit_code,
                requested_at, started_at, completed_at)
            SELECT gen_random_uuid(), m.owner_user_id, c.agent_id, m.conversation_id, m.run_id,
                   1, 1, 'estimate_call', gen_random_uuid(),
                   'exec', '{"command":"pwd"}', 'tool output',
                   'pwd', 'succeeded', 'tool output', '', 0,
                   clock_timestamp(), clock_timestamp(), clock_timestamp()
            FROM linked_message m
            INNER JOIN conversations c
                ON c.id = m.conversation_id AND c.owner_user_id = m.owner_user_id
            """;
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("content", userContent);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed class ContextFactory(
        string connectionString,
        CurrentUser user,
        CountingHandler handler) : HarnessWebApplicationFactory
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
                services.RemoveAll<CurrentIdentity>();
                services.AddSingleton(new CurrentIdentity(user));
                services.AddHttpClient(OpenAiCompatibleContextService.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        }
    }

    private sealed class CountingHandler(bool countingAvailable) : HttpMessageHandler
    {
        private readonly object _gate = new();
        internal List<(HttpMethod Method, string Path)> Requests { get; } = [];
        internal List<(string Role, string Content)[]> AppliedMessages { get; } = [];
        internal List<string> AppliedPayloads { get; } = [];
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
                    return Json("{\"data\":[{\"id\":\"/models/gemma.gguf\",\"n_ctx\":100,\"n_ctx_train\":999}]}");
                case "/prefix/apply-template":
                    if (!countingAvailable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("sensitive provider error")
                        };
                    }
                    var applyBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                    lock (_gate) AppliedPayloads.Add(applyBody);
                    using (var document = JsonDocument.Parse(applyBody))
                    {
                        var messages = document.RootElement.GetProperty("messages").EnumerateArray()
                            .Where(item => item.GetProperty("content").ValueKind == JsonValueKind.String)
                            .Select(item => (
                                item.GetProperty("role").GetString()!,
                                item.GetProperty("content").GetString()!))
                            .ToArray();
                        lock (_gate) AppliedMessages.Add(messages);
                        var marker = messages.LastOrDefault().Item2 == "Candidate"
                            ? "inclusive"
                            : "current";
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
