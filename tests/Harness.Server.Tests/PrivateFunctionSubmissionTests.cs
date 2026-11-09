using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class PrivateFunctionSubmissionTests
{
    private static readonly HarnessFunctionDefinition Function = new("submit_test", "Submit the bounded test result.",
        JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\",\"properties\":{\"value\":{\"type\":\"string\"}},\"required\":[\"value\"],\"additionalProperties\":false}"));

    [Fact]
    public void RequestExposesOnlyNamedPrivateFunctionAndNoResponseFormat()
    {
        using var document = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("test")], 100, function: Function));
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("response_format", out _));
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal("function", root.GetProperty("tool_choice").GetProperty("type").GetString());
        Assert.Equal(Function.Name, root.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
        var tool = Assert.Single(root.GetProperty("tools").EnumerateArray()).GetProperty("function");
        Assert.Equal(Function.Name, tool.GetProperty("name").GetString());
        Assert.Equal(Function.Description, tool.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(Function.Parameters, tool.GetProperty("parameters")));
        Assert.True(tool.GetProperty("strict").GetBoolean());
    }

    [Fact]
    public void RejectsConflictingOutputContractsBeforeDispatch() =>
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [], 100, jsonSchema: new("test", Function.Parameters), function: Function));

    [Theory]
    [InlineData("tool_calls", "Completed")]
    [InlineData("stop", "Completed")]
    [InlineData("length", "OutputLimit")]
    public void ArgumentsBecomeCompletionContentWithReportedUsage(string finish, string expected)
    {
        using var document = Envelope(Call(), finish);
        var completion = OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function);
        Assert.Equal("{\"value\":\"yes\"}", completion.Content);
        Assert.Equal(expected, completion.FinishReason.ToString());
        Assert.Equal(new HarnessTextUsage(7, 3, 10), completion.Usage);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public void MissingSubmissionPreservesUsageAndDoesNotAcceptProse(string calls)
    {
        using var document = Envelope(calls, "stop");
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal("missing_call", exception.FailureCategory);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), exception.Usage);
    }

    [Fact]
    public void OutputExhaustionBeforeToolCallPreservesFinishAndUsage()
    {
        using var document = Envelope("[]", "length");
        var completion = OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function);
        Assert.Equal(HarnessFinishReason.OutputLimit, completion.FinishReason);
        Assert.Empty(completion.Content);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), completion.Usage);
    }

    [Fact]
    public void PartialArgumentsRetainOutputLimit()
    {
        using var document = Envelope(Call(arguments: "{\"value\":"), "length");
        var completion = OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function);
        Assert.Equal(HarnessFinishReason.OutputLimit, completion.FinishReason);
        Assert.Equal("{\"value\":", completion.Content);
    }

    [Fact]
    public void InvalidSubmissionRetainsOutputExhaustionForCorrectionPolicy()
    {
        using var document = Envelope(Call(name: "wrong_tool"), "length");
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal("unexpected_call", exception.FailureCategory);
        Assert.Equal(HarnessFinishReason.OutputLimit, exception.FinishReason);
    }

    [Theory]
    [InlineData("unexpected_call")]
    [InlineData("multiple_calls")]
    [InlineData("invalid_call")]
    public void RejectsInvalidSubmissionsWithBoundedDiagnosticAndUsage(string category)
    {
        var calls = category switch
        {
            "unexpected_call" => Call(name: "run_shell"),
            "multiple_calls" => "[" + Call()[1..^1] + "," + Call()[1..^1] + "]",
            _ => "[{\"id\":\"call\",\"type\":\"function\",\"function\":{\"name\":\"submit_test\",\"arguments\":{},\"arguments\":\"secret\"}}]"
        };
        using var document = Envelope(calls, "tool_calls");
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal(category, exception.FailureCategory);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), exception.Usage);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("arguments")]
    [InlineData("property")]
    public void MalformedUnicodeIsAContainedSubmissionFailureWithKnownUsage(string field)
    {
        var calls = Call();
        calls = field switch
        {
            "name" => calls.Replace("submit_test", "\\uD800", StringComparison.Ordinal),
            "arguments" => calls.Replace("yes", "\\uD800", StringComparison.Ordinal),
            _ => calls.Replace("arguments", "\\uD800", StringComparison.Ordinal)
        };
        using var document = Envelope(calls, "tool_calls");
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal("invalid_call", exception.FailureCategory);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), exception.Usage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingContractsAreRejectedBeforePromptCounting(bool vllm)
    {
        var factory = new NoHttpFactory();
        OpenAiCompatibleProviderAdapter adapter = vllm
            ? new VllmProviderAdapter(new(factory), new(factory), new(factory), new(factory))
            : new LlamaCppProviderAdapter(new(factory), new(factory), new(factory), new(factory), new LlamaCppRerankTransport(factory));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "test", adapter.ProviderType,
            new Uri("http://invalid.invalid/"), "model", TimeSpan.FromSeconds(5), true, 0);
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.CountPlainPromptTokensAsync(provider, [],
            new(null, new("schema", Function.Parameters), Function), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("choices")]
    [InlineData("index")]
    [InlineData("finish_reason")]
    [InlineData("message")]
    [InlineData("role")]
    [InlineData("content")]
    [InlineData("tool_calls")]
    [InlineData("id")]
    [InlineData("type")]
    [InlineData("function")]
    [InlineData("name")]
    [InlineData("arguments")]
    public void DuplicateEnvelopeMembersFailClosedAndRetainUsage(string property)
    {
        using var original = Envelope(Call(), "tool_calls");
        var json = original.RootElement.GetRawText();
        var key = JsonSerializer.Serialize(property) + ":";
        json = json.Replace(key, key + "null," + key, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Equal("invalid_call", exception.FailureCategory);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), exception.Usage);
    }

    [Theory]
    [InlineData("prompt_tokens")]
    [InlineData("completion_tokens")]
    [InlineData("total_tokens")]
    [InlineData("usage")]
    public void AmbiguousUsageIsNeverReportedAsKnownBilling(string property)
    {
        using var original = Envelope(Call(), "tool_calls");
        var key = JsonSerializer.Serialize(property) + ":";
        var json = original.RootElement.GetRawText().Replace(key, key + "null," + key, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        var exception = Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(document.RootElement, "test", Function));
        Assert.Null(exception.Usage);
    }

    [Theory]
    [InlineData("submit_test")]
    [InlineData("goal_summarize")]
    public void TwoPrivateActionsPreserveSelectedIdentityAndDisallowParallelCalls(string selected)
    {
        var additional = GoalProgressSummary.Function;
        using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [HarnessMessage.User("task")], 100, function: Function, additionalFunction: additional));
        Assert.Equal("required", request.RootElement.GetProperty("tool_choice").GetString());
        Assert.Equal(2, request.RootElement.GetProperty("tools").GetArrayLength());
        Assert.False(request.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
        using var response = Envelope(Call(selected), "tool_calls");
        var result = OpenAiNonStreamingCompletionParser.Parse(response.RootElement, "test", Function, additional);
        Assert.Equal(selected, result.FunctionCall!.Name);
        Assert.Equal("call_1", result.FunctionCall.CallId);
        Assert.Equal(result.Content, result.FunctionCall.ArgumentsJson);
        Assert.Equal(new HarnessTextUsage(7, 3, 10), result.Usage);
        using var parallel = Envelope("[" + Call()[1..^1] + "," + Call(additional.Name)[1..^1] + "]", "tool_calls");
        Assert.Equal("multiple_calls", Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(parallel.RootElement, "test", Function, additional)).FailureCategory);
    }

    [Fact]
    public void PrivateChoiceDoesNotAdmitForegroundToolsOrMixedOutputModes()
    {
        using var wrong = Envelope(Call("exec"), "tool_calls");
        Assert.Equal("unexpected_call", Assert.Throws<ProviderFunctionSubmissionException>(() =>
            OpenAiNonStreamingCompletionParser.Parse(wrong.RootElement, "test", Function, GoalProgressSummary.Function)).FailureCategory);
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [], 100, additionalFunction: GoalProgressSummary.Function));
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [], 100, function: Function, additionalFunction: Function));
        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            "model", [], 100, jsonSchema: new("shape", Function.Parameters), function: Function, additionalFunction: GoalProgressSummary.Function));
    }

    [Fact]
    public void LargeTerminalPrivateArgumentsRetainTheirOwnResponseBound()
    {
        var arguments = "{\"value\":\"" + new string('x', 70_000) + "\"}";
        using var response = Envelope(Call(arguments: arguments), "tool_calls");
        var parsed = OpenAiNonStreamingCompletionParser.Parse(response.RootElement, "test", Function, GoalProgressSummary.Function);
        Assert.Equal(arguments, parsed.Content);
        ProviderResultContract.ValidateTextCompletion(parsed, GoalLedgerSettings.MaxProviderResponseBytes);
        Assert.Throws<ProviderProtocolException>(() => ProviderResultContract.ValidateTextCompletion(
            parsed with { FunctionCall = parsed.FunctionCall! with { ArgumentsJson = "different" } }, GoalLedgerSettings.MaxProviderResponseBytes));
    }

    private sealed class NoHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Unexpected provider access.");
    }

    private static string Call(string name = "submit_test", string arguments = "{\"value\":\"yes\"}") =>
        JsonSerializer.Serialize(new[] { new { id = "call_1", type = "function", function = new { name, arguments } } });

    private static JsonDocument Envelope(string calls, string finish) => JsonDocument.Parse(
        "{\"choices\":[{\"index\":0,\"finish_reason\":" + JsonSerializer.Serialize(finish)
        + ",\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":" + calls
        + "}}],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}");
}
