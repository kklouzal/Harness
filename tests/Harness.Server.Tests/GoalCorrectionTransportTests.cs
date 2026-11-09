using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

[Collection(InstanceScope.Name)]
public sealed class GoalCorrectionTransportTests
{
    [PostgreSqlTheory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    public async Task ObserverCorrectionsReachFreshHttpRequestsAndApplyOnlyTheCorrectedResponse(string providerType)
    {
        var cs = InstanceScope.ConnectionString!;
        var config = PostgresTestSupport.Configuration(cs, $"goal-wire-{Guid.NewGuid():N}", "Goal wire");
        var owner = await TestDatabase.InitializeAsync(config);
        var token = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var requests = new List<string>();
        var proposals = new List<string>();
        JsonElement counted = default;
        try
        {
            var registry = new ProviderRegistryStore(config);
            var provider = (await registry.GetDefaultChatAsync(owner.Id, token))!;
            await using (var connection = new NpgsqlConnection(cs))
            {
                await connection.OpenAsync(token);
                await using var setup = new NpgsqlCommand("""
                    UPDATE providers SET type=@type,base_url='http://goal-wire.invalid/',model='wire-model',
                        configuration=@configuration::jsonb WHERE id=@provider;
                    UPDATE provider_defaults SET default_goal_ledger_provider_id=@provider WHERE owner_user_id IS NULL;
                    INSERT INTO agents(id,owner_user_id,name,system_prompt) VALUES(@agent,@owner,'Wire','Do the work');
                    INSERT INTO conversations(id,owner_user_id,agent_id,title) VALUES(@conversation,@owner,@agent,'Wire');
                    INSERT INTO runs(id,owner_user_id,conversation_id,status,started_at) VALUES(@run,@owner,@conversation,'running',clock_timestamp());
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        VALUES(gen_random_uuid(),@owner,@conversation,@run,0,'user','Implement the authorized parser change.');
                """, connection);
                setup.Parameters.AddWithValue("configuration", providerType == ProviderTypes.Vllm
                    ? ThinkingTestConfiguration.QualifiedVllm() : ThinkingTestConfiguration.Boolean);
                setup.Parameters.AddWithValue("type", providerType);
                setup.Parameters.AddWithValue("provider", provider.Id);
                setup.Parameters.AddWithValue("owner", owner.Id);
                setup.Parameters.AddWithValue("agent", Guid.NewGuid());
                setup.Parameters.AddWithValue("conversation", conversation);
                setup.Parameters.AddWithValue("run", run);
                await setup.ExecuteNonQueryAsync(token);
            }
            using var handler = new Handler(async request =>
            {
                if (request.RequestUri!.AbsolutePath == "/v1/models")
                    return Json("{\"data\":[{\"id\":\"wire-model\",\"max_model_len\":32768}]}");
                if (request.RequestUri.AbsolutePath == "/props")
                    return Json("{\"default_generation_settings\":{\"n_ctx\":32768},\"chat_template_caps\":{\"supports_tools\":true,\"supports_tool_calls\":true,\"supports_system_role\":true}}");
                if (request.RequestUri.AbsolutePath == "/apply-template")
                {
                    var templateBytes = await request.Content!.ReadAsStringAsync(token);
                    using var rendered = JsonDocument.Parse(templateBytes);
                    var templateRoot = rendered.RootElement;
                    if (templateRoot.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0
                        && tools[0].GetProperty("function").GetProperty("name").GetString() == "submit_goal_delta")
                        counted = templateRoot.Clone();
                    return Json("{\"prompt\":\"rendered\"}");
                }
                var bytes = await request.Content!.ReadAsStringAsync(token);
                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (request.RequestUri.AbsolutePath == "/tokenize")
                {
                    if (providerType == ProviderTypes.Vllm
                        && bytes.Contains("runtime-system-message capability probe", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    if (providerType == ProviderTypes.Vllm
                        && root.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0
                        && tools[0].GetProperty("function").GetProperty("name").GetString() == "submit_goal_delta")
                        counted = root.Clone();
                    return Json(providerType == ProviderTypes.Vllm ? "{\"count\":100}" : "{\"tokens\":[1]}");
                }
                Assert.Equal("/v1/chat/completions", request.RequestUri.AbsolutePath);
                requests.Add(bytes);
                foreach (var field in new[] { "messages", "tools", "chat_template_kwargs" })
                    Assert.True(JsonElement.DeepEquals(counted.GetProperty(field), root.GetProperty(field)), field);
                if (providerType == ProviderTypes.LlamaCpp)
                {
                    foreach (var field in new[] { "tool_choice", "parallel_tool_calls" })
                        Assert.True(JsonElement.DeepEquals(counted.GetProperty(field), root.GetProperty(field)), field);
                }
                else
                {
                    Assert.False(counted.TryGetProperty("tool_choice", out _));
                    Assert.False(counted.TryGetProperty("parallel_tool_calls", out _));
                }
                Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
                Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
                if (providerType == ProviderTypes.LlamaCpp)
                    Assert.True(root.GetProperty("cache_prompt").GetBoolean());
                else
                    Assert.False(root.TryGetProperty("cache_prompt", out _));
                Assert.Equal("submit_goal_delta", root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
                Assert.Single(root.GetProperty("tools").EnumerateArray());
                var schema = root.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters");
                Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
                Assert.Equal(new[] { "decision" }, schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
                Assert.Equal(new[] { "apply", "need_context", "capacity_exceeded" }, schema.GetProperty("properties")
                    .GetProperty("decision").GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
                var messages = root.GetProperty("messages");
                Assert.Equal(2 * requests.Count, messages.GetArrayLength());
                if (requests.Count > 1)
                {
                    var correction = messages[messages.GetArrayLength() - 1];
                    Assert.Equal("tool", correction.GetProperty("role").GetString());
                    var failedCall = messages[messages.GetArrayLength() - 2].GetProperty("tool_calls")[0];
                    Assert.Equal("assistant", messages[messages.GetArrayLength() - 2].GetProperty("role").GetString());
                    Assert.Equal(failedCall.GetProperty("id").GetString(), correction.GetProperty("tool_call_id").GetString());
                    Assert.Equal($"response-{requests.Count - 1}", failedCall.GetProperty("id").GetString());
                    Assert.Equal(proposals[^1], failedCall.GetProperty("function").GetProperty("arguments").GetString());
                    var text = correction.GetProperty("content").GetString()!;
                    using var feedback = JsonDocument.Parse(text);
                    Assert.Equal("error", feedback.RootElement.GetProperty("status").GetString());
                    var previousCount = requests.Count == 2 ? 1200 : 1199;
                    Assert.Contains($"{previousCount} Unicode characters", feedback.RootElement.GetProperty("validationError").GetString());
                    Assert.Equal(previousCount, feedback.RootElement.GetProperty("lengthViolation").GetProperty("actualCharacters").GetInt32());
                    Assert.Equal(600, feedback.RootElement.GetProperty("lengthViolation").GetProperty("rewriteTargetCharacters").GetInt32());
                }
                var proposal = JsonNode.Parse(GoalLedgerTestDelta.FromPrompt(messages[1].GetProperty("content").GetString()!,
                    "Parser work", "Authorized parser change"))!;
                var operations = proposal["operations"]!.AsArray();
                operations.Add(JsonSerializer.SerializeToNode(new
                {
                    op = "add_detail",
                    newRef = "new:progress",
                    goalRef = operations[0]!["newRef"]!.GetValue<string>(),
                    kind = "progress",
                    text = requests.Count < 3 ? new string('x', requests.Count == 1 ? 1200 : 1199) : "Parser implemented; verification pending.",
                    reason = "Record supported progress.",
                    evidenceRefs = new[] { operations[0]!["evidenceRefs"]![0]!.GetValue<string>() }
                }));
                var arguments = proposal.ToJsonString();
                proposals.Add(arguments);
                return Json(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new
                    { role = "assistant", tool_calls = new[] { new { id = $"response-{requests.Count}", type = "function", function = new
                    { name = "submit_goal_delta", arguments } } } } } },
                    usage = new { prompt_tokens = 100, completion_tokens = 10, total_tokens = 110 }
                }));
            });
            var factory = new Factory(handler);
            var discovery = ThinkingTestConfiguration.UnavailableMetadata();
            var context = new OpenAiCompatibleContextService(factory, discovery);
            var transport = new OpenAiChatTransport(factory, discovery);
            var adapters = new ProviderAdapterCatalog([
                new LlamaCppProviderAdapter(context, new(factory), transport, new(factory), new LlamaCppRerankTransport(factory)),
                new VllmProviderAdapter(context, new(factory), transport, new(factory))]);
            using var broadcaster = new AssistantDeltaBroadcaster();
            var observer = new GoalLedgerObserver(new(GoalLedgerRolloutMode.Active, new HashSet<Guid>(), new HashSet<Guid>()), new(config), registry,
                adapters, broadcaster, NullLogger<GoalLedgerObserver>.Instance, new StaticRuntimeSettingsAccessor(16));
            var result = await observer.ObserveAsync(owner.Id, conversation, run, false, token);
            Assert.NotNull(result);
            Assert.Contains("Parser implemented; verification pending.", result.Content);
            Assert.Equal(3, requests.Count);
            Assert.Equal(3, requests.Distinct(StringComparer.Ordinal).Count());
            await using var verifyConnection = new NpgsqlConnection(cs);
            await verifyConnection.OpenAsync(token);
            await using var verify = new NpgsqlCommand("SELECT status,rejected_proposals::text,operations::text FROM conversation_goal_ledger_updates WHERE run_id=@run", verifyConnection);
            verify.Parameters.AddWithValue("run", run);
            await using var reader = await verify.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal("succeeded", reader.GetString(0));
            using var rejections = JsonDocument.Parse(reader.GetString(1));
            Assert.Equal(2, rejections.RootElement.GetArrayLength());
            for (var index = 0; index < 2; index++)
                Assert.Equal(proposals[index], rejections.RootElement[index].GetProperty("proposal").GetString());
            Assert.Contains("Parser implemented; verification pending.", reader.GetString(2));
            Assert.DoesNotContain(new string('x', 1199), reader.GetString(2));
        }
        finally { await PostgresTestSupport.DeleteUsers(cs, owner.Id); }
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
