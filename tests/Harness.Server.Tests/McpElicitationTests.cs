using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Harness.Server.Tests;

// Elicitation (docs/mcp.md#elicitation): the flat form model and its answer validation, and the
// adapter delivering a server's request for input to the calling tool's elicitor in every era
// (2026-07-28 input requests of the call, legacy elicitation/create server requests).
public sealed class McpElicitationTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void FormsAreNormalizedFromFlatPrimitiveSchemas()
    {
        var fields = McpElicitationForm.Parse(Json("""
            {"type":"object","required":["email","count"],"properties":{
              "email":{"type":"string","title":"Email","format":"email","minLength":3,"maxLength":80,"default":"a@b.test"},
              "count":{"type":"integer","minimum":1,"maximum":5,"default":2},
              "ratio":{"type":"number","minimum":0.5},
              "agree":{"type":"boolean","default":true},
              "color":{"type":"string","enum":["red","blue"],"default":"blue"},
              "size":{"type":"string","oneOf":[{"const":"s","title":"Small"},{"const":"l","title":"Large"}]},
              "legacy":{"type":"string","enum":["x","y"],"enumNames":["Ex","Why"]},
              "tags":{"type":"array","items":{"type":"string","enum":["a","b","c"]},"minItems":1,"maxItems":2,"default":["a"]},
              "titled":{"type":"array","items":{"anyOf":[{"const":"p","title":"Pear"}]}}
            }}
            """), out var error);
        Assert.Null(error);
        Assert.Equal(["email", "count", "ratio", "agree", "color", "size", "legacy", "tags", "titled"], fields.Select(field => field.Name));
        var email = fields[0];
        Assert.Equal(("string", "email", 3, 80, true, "Email"), (email.Type, email.Format, email.MinLength, email.MaxLength, email.Required, email.Title));
        Assert.Equal("a@b.test", email.Default!.GetValue<string>());
        Assert.Equal(("integer", 1d, 5d, 2d), (fields[1].Type, fields[1].Minimum, fields[1].Maximum, fields[1].Default!.GetValue<double>()));
        Assert.Equal(("number", false), (fields[2].Type, fields[2].Required));
        Assert.True(fields[3].Default!.GetValue<bool>());
        Assert.Equal(("enum", "blue"), (fields[4].Type, fields[4].Default!.GetValue<string>()));
        Assert.Equal([("s", "Small"), ("l", "Large")], fields[5].Options!.Select(option => (option.Value, option.Title)));
        Assert.Equal([("x", "Ex"), ("y", "Why")], fields[6].Options!.Select(option => (option.Value, option.Title)));
        Assert.Equal(("multi_enum", 1, 2), (fields[7].Type, fields[7].MinItems, fields[7].MaxItems));
        Assert.Equal("[\"a\"]", fields[7].Default!.ToJsonString());
        Assert.Equal("Pear", Assert.Single(fields[8].Options!).Title);

        // The stored form reads back as the same fields (the API and the answer use it).
        var stored = McpElicitationForm.FromJson(JsonDocument.Parse(McpElicitationForm.ToJson(fields).ToJsonString()).RootElement);
        Assert.Equal(McpElicitationForm.ToJson(fields).ToJsonString(), McpElicitationForm.ToJson(stored).ToJsonString());
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"nested":{"type":"object","properties":{}}}}""", "primitive")]
    [InlineData("""{"type":"object","properties":{"list":{"type":"array","items":{"type":"object"}}}}""", "choices")]
    [InlineData("""{"type":"object","properties":{"when":{"type":"string","format":"time"}}}""", "format")]
    [InlineData("""{"type":"object","properties":{"c":{"type":"string","enum":["a"],"default":"z"}}}""", "default")]
    [InlineData("""{"type":"object","properties":{"n":{"type":"integer","minimum":5,"maximum":1}}}""", "minimum")]
    [InlineData("""{"type":"object","properties":{}}""", "no fields")]
    [InlineData("""{"type":"object","required":["ghost"],"properties":{"a":{"type":"boolean"}}}""", "required")]
    [InlineData("""{"type":"object","properties":{"c":{"type":"string","enum":["a","a"]}}}""", "distinct")]
    public void FormsThatAreNotFlatPrimitivesAreRefused(string schema, string reason)
    {
        Assert.Empty(McpElicitationForm.Parse(Json(schema), out var error));
        Assert.Contains(reason, error);
    }

    [Fact]
    public void FormsAreBounded()
    {
        var properties = string.Join(",", Enumerable.Range(0, McpElicitationForm.MaxFields + 1).Select(index => $"\"f{index}\":{{\"type\":\"boolean\"}}"));
        Assert.Empty(McpElicitationForm.Parse(Json("{\"type\":\"object\",\"properties\":{" + properties + "}}"), out var error));
        Assert.Contains("more than 32", error);
    }

    [Fact]
    public void AnswersAreValidatedAgainstTheirFields()
    {
        var fields = McpElicitationForm.Parse(Json("""
            {"type":"object","required":["email"],"properties":{
              "email":{"type":"string","format":"email","maxLength":40},
              "count":{"type":"integer","minimum":1,"maximum":5},
              "day":{"type":"string","format":"date"},
              "at":{"type":"string","format":"date-time"},
              "site":{"type":"string","format":"uri"},
              "agree":{"type":"boolean"},
              "color":{"type":"string","enum":["red","blue"]},
              "tags":{"type":"array","items":{"type":"string","enum":["a","b","c"]},"maxItems":2}
            }}
            """), out _);
        string? Problem(string content)
        {
            var result = McpElicitationForm.Validate(fields, Json(content), out var field, out var error);
            return result is null ? $"{field}: {error}" : null;
        }
        Assert.Null(Problem("""{"email":"me@x.test","count":3,"day":"2026-10-27","at":"2026-10-27T10:00:00Z","site":"https://x.test/a","agree":false,"color":"red","tags":["a","c"]}"""));
        Assert.StartsWith("content.email: ", Problem("{}"));
        Assert.StartsWith("content: ", Problem("""{"email":"me@x.test","extra":1}"""));
        Assert.StartsWith("content.email: ", Problem("""{"email":"not-an-address"}"""));
        Assert.StartsWith("content.count: ", Problem("""{"email":"me@x.test","count":2.5}"""));
        Assert.StartsWith("content.count: ", Problem("""{"email":"me@x.test","count":9}"""));
        Assert.StartsWith("content.count: ", Problem("""{"email":"me@x.test","count":"3"}"""));
        Assert.StartsWith("content.day: ", Problem("""{"email":"me@x.test","day":"27/10/2026"}"""));
        Assert.StartsWith("content.at: ", Problem("""{"email":"me@x.test","at":"2026-10-27T10:00:00"}"""));
        Assert.StartsWith("content.site: ", Problem("""{"email":"me@x.test","site":"relative/path"}"""));
        Assert.StartsWith("content.agree: ", Problem("""{"email":"me@x.test","agree":"yes"}"""));
        Assert.StartsWith("content.color: ", Problem("""{"email":"me@x.test","color":"green"}"""));
        Assert.StartsWith("content.tags: ", Problem("""{"email":"me@x.test","tags":["a","a"]}"""));
        Assert.StartsWith("content.tags: ", Problem("""{"email":"me@x.test","tags":["a","b","c"]}"""));
        Assert.StartsWith("content.email: ", Problem($$"""{"email":"{{new string('a', 41)}}@x.test"}"""));
        // Optional fields may be omitted or null; the answer keeps only provided values.
        var answer = McpElicitationForm.Validate(fields, Json("""{"email":"me@x.test","count":null}"""), out _, out _)!;
        Assert.Equal(["email"], answer.Keys);
    }

    // --- The adapter in each era --------------------------------------------------------------

    private sealed class Answering(Func<McpElicitationRequest, McpElicitationResponse> answer) : IMcpElicitor
    {
        internal ConcurrentQueue<McpElicitationRequest> Requests { get; } = new();

        public Task<McpElicitationResponse> ElicitAsync(McpElicitationRequest request, CancellationToken token)
        {
            Requests.Enqueue(request);
            return Task.FromResult(answer(request));
        }
    }

    private static readonly ElicitRequestParams Form = new()
    {
        Message = "Which branch?",
        RequestedSchema = new()
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                ["branch"] = new ElicitRequestParams.StringSchema { Title = "Branch" },
                ["force"] = new ElicitRequestParams.BooleanSchema()
            },
            Required = ["branch"]
        }
    };

    private static readonly ElicitRequestParams Url = new()
    {
        Mode = "url",
        Message = "Authorize the repository app.",
        Url = "https://github.example/authorize?app=1",
        ElicitationId = "consent-1"
    };

    // The server asks in its era's way and answers with what it received.
    internal static Func<CallToolRequestParams, RequestContext<CallToolRequestParams>, CancellationToken, ValueTask<CallToolResult>> Eliciting(
        McpEra era, ElicitRequestParams ask, Func<Task>? before = null) => async (request, context, token) =>
    {
        if (before is not null) await before();
        ElicitResult result;
        if (era == McpEra.July2026)
        {
            if (request.InputResponses is not { } responses || !responses.TryGetValue("ask", out var response))
                throw new InputRequiredException(new Dictionary<string, InputRequest> { ["ask"] = InputRequest.ForElicitation(ask) }, "round-1");
            result = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo)!;
        }
        else result = await context.Server.ElicitAsync(ask, token);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { action = result.Action, content = result.Content }) }]
        };
    };

    private static async Task<IMcpSession> ConnectAsync(McpReferenceServer server) =>
        await new McpSdkClientFactory(McpHttp.AddressPolicy.Production).ConnectAsync(
            new(new McpServerConfig(Guid.NewGuid(), Guid.NewGuid(), "ref", server.Url, McpTransports.Auto, McpAuthKinds.None, true, false,
                false, 10, 120, 32_768, null, 1), null, null, () => ValueTask.CompletedTask), TestContext.Current.CancellationToken);

    private static async Task<JsonElement> CallAsync(IMcpSession session, IMcpElicitor? elicitor) =>
        Json((await session.CallToolAsync("ask", JsonSerializer.SerializeToElement(new { text = "x" }), null, elicitor,
            TestContext.Current.CancellationToken)).Content.Single().Text!);

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    [InlineData(McpEra.LegacySse)]
    public async Task FormRequestsReachTheCallsElicitorAndItsAnswerReachesTheServer(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools = [McpReferenceServer.Tool("ask")];
        server.Call = Eliciting(era, Form);
        await using var session = await ConnectAsync(server);
        var elicitor = new Answering(_ => new("accept", new Dictionary<string, JsonElement>
        {
            ["branch"] = JsonSerializer.SerializeToElement("main"),
            ["force"] = JsonSerializer.SerializeToElement(true)
        }));
        var received = await CallAsync(session, elicitor);
        Assert.Equal("accept", received.GetProperty("action").GetString());
        Assert.Equal(("main", true), (received.GetProperty("content").GetProperty("branch").GetString(),
            received.GetProperty("content").GetProperty("force").GetBoolean()));
        var request = Assert.Single(elicitor.Requests);
        Assert.Equal(("form", "Which branch?", null), (request.Mode, request.Message, request.Url));
        var fields = McpElicitationForm.Parse(request.RequestedSchema!.Value, out var error);
        Assert.Null(error);
        Assert.Equal([("branch", "string", true), ("force", "boolean", false)], fields.Select(field => (field.Name, field.Type, field.Required)));
    }

    [Theory]
    [InlineData(McpEra.July2026)]
    [InlineData(McpEra.November2025)]
    public async Task UrlRequestsAreConsentOnlyAndDeclinesAndMissingElicitorsDecline(McpEra era)
    {
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools = [McpReferenceServer.Tool("ask")];
        server.Call = Eliciting(era, Url);
        await using var session = await ConnectAsync(server);
        var consenting = new Answering(_ => new("accept"));
        var received = await CallAsync(session, consenting);
        Assert.Equal("accept", received.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, received.GetProperty("content").ValueKind);
        var request = Assert.Single(consenting.Requests);
        Assert.Equal(("url", "https://github.example/authorize?app=1", null), (request.Mode, request.Url, request.RequestedSchema));

        Assert.Equal("decline", (await CallAsync(session, new Answering(_ => McpElicitationResponse.Decline))).GetProperty("action").GetString());
        Assert.Equal("cancel", (await CallAsync(session, new Answering(_ => McpElicitationResponse.Cancel))).GetProperty("action").GetString());
        // A call without an elicitor (none in flight) declines: nothing reaches a user.
        Assert.Equal("decline", (await CallAsync(session, null)).GetProperty("action").GetString());
    }

    [Theory]
    [InlineData(McpEra.July2026, true)]
    [InlineData(McpEra.November2025, false)]
    public async Task ConcurrentCallsAreAttributedExactlyOrNotAtAll(McpEra era, bool attributed)
    {
        await using var server = await McpReferenceServer.StartAsync(era);
        server.Tools = [McpReferenceServer.Tool("ask")];
        // Both calls are in flight before either asks.
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Call = Eliciting(era, Form, async () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        await using var session = await ConnectAsync(server);
        var first = new Answering(_ => new("accept", new Dictionary<string, JsonElement> { ["branch"] = JsonSerializer.SerializeToElement("one") }));
        var second = new Answering(_ => new("accept", new Dictionary<string, JsonElement> { ["branch"] = JsonSerializer.SerializeToElement("two") }));
        var results = await Task.WhenAll(CallAsync(session, first), CallAsync(session, second));
        if (attributed)
        {
            // 2026-07-28 resolves each call's input requests inside that call.
            Assert.Equal(("one", "two"), (results[0].GetProperty("content").GetProperty("branch").GetString(),
                results[1].GetProperty("content").GetProperty("branch").GetString()));
            Assert.Single(first.Requests);
            Assert.Single(second.Requests);
        }
        else
        {
            // A legacy request names no call. Neither call can finish before its own request is
            // answered, so the first request handled sees both in flight and is declined; a later
            // one handled after the other call finished belongs to the only call left.
            Assert.Contains(results, result => result.GetProperty("action").GetString() == "decline");
            var answers = new[] { (results[0], first, "one"), (results[1], second, "two") };
            foreach (var (result, elicitor, branch) in answers.Where(answer => answer.Item1.GetProperty("action").GetString() == "accept"))
            {
                Assert.Equal(branch, result.GetProperty("content").GetProperty("branch").GetString());
                Assert.Single(elicitor.Requests);
            }
            Assert.True(first.Requests.Count + second.Requests.Count <= 1);
        }
    }
}
