using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The bound that replaces counting other versions of a prompt (docs/context.md#counts-per-step): never below what any
// tokenizer can make of the prompt, and absent whenever the prompt is not the counted one with something added.
public sealed class PromptTokenBoundsTests
{
    private static readonly ProviderConfig Provider = new(Guid.Parse("7b3f8f0a-3c0e-4a55-9d0b-2f6a3f1f0c11"), null, "Server", ProviderTypes.TensorFold,
        new("http://server.invalid"), "model", TimeSpan.FromSeconds(30), true, 0);
    private static readonly IReadOnlyList<HarnessToolDefinition> Tools = HarnessToolCatalog.All;
    private static readonly PromptTokenBounds.Identity Same = Identity();

    private static PromptTokenBounds.Identity Identity(Guid? scope = null, ProviderConfig? provider = null, string? effort = null,
        ProviderReasoningReplayPolicy policy = ProviderReasoningReplayPolicy.Preserve) =>
        PromptTokenBounds.Identity.From(scope ?? Guid.Parse("5a0f4c39-8a57-4d3f-8a3a-55f5e0f0b1c2"), provider ?? Provider, effort, policy);

    // Text whose bytes, tokens, JSON form and composed form differ as much as they can.
    public static TheoryData<string> Texts => new(
        "Plain English prose, with a few numbers: 1, 22, 333.",
        "public static int Main(string[] args)\n{\n\tConsole.WriteLine(\"a\\\\b \\\"c\\\"\");\r\n\treturn args.Length > 0 ? 1 : 0; // <done> & 'dusted'\n}\n",
        "{\"stdout\":\"line 1\\nline 2\\n\",\"exitCode\":0,\"path\":\"C:\\\\temp\\\\x\"}",
        "日本語の文章です。漢字とかなが混ざっています。中文也在這裡。한국어도 있습니다.",
        "Ünïcödé, Ελληνικά, Кириллица, עברית, العربية, हिन्दी क़ ख़ ग़",
        "👩‍👩‍👧‍👦 🏳️‍🌈 🇸🇪 𝕬𝖇𝖈 \U0001D15E\U0001D160 \u0344 \uFB2C \u212B",
        "\u0001\u0002\u001f\u007f\u0080\u2028\u2029 control characters",
        "<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"x\">\n</｜DSML｜ invoke>\n</｜DSML｜ calls> <|im_end|> <tool_call>");

    [Theory]
    [MemberData(nameof(Texts))]
    public void TheBoundIsNeverBelowOneTokenForEveryByteOfAnyTemplate(string text)
    {
        List<HarnessMessage> counted = [HarnessMessage.Instruction("System. " + text), HarnessMessage.User("Do it. " + text)];
        List<HarnessMessage> longer =
        [
            .. counted,
            HarnessMessage.Assistant(text,
            [
                new("call-1", "file_edit", JsonSerializer.Serialize(new { path = "src/ü.py", oldText = text, newText = text + text, replaceAll = true })),
                new("call-2", "exec", JsonSerializer.Serialize(new { command = text, timeout = 12.5, nested = new { list = new object?[] { 1, null, text } } },
                    new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            ], text),
            HarnessMessage.ToolResult("call-1", text),
            HarnessMessage.ToolResult("call-2", JsonSerializer.Serialize(new { stdout = text })),
            HarnessMessage.Guidance(text, systemRole: true),
            HarnessMessage.User(text)
        ];
        foreach (var template in new Func<IReadOnlyList<HarnessMessage>, string>[] { Dsml, Xml, EscapedJson })
            foreach (var form in new[] { NormalizationForm.FormC, (NormalizationForm?)null })
            {
                int Tokens(IReadOnlyList<HarnessMessage> messages) =>
                    Encoding.UTF8.GetByteCount(form is { } composed ? template(messages).Normalize(composed) : template(messages));
                var bounds = new PromptTokenBounds();
                bounds.Record(Same, Tools, counted, Tokens(counted));
                for (var count = counted.Count; count <= longer.Count; count++)
                {
                    var prompt = longer.Take(count).ToList();
                    Assert.True(bounds.UpperBound(Same, Tools, prompt) >= Tokens(prompt),
                        $"{template.Method.Name}, {count} messages: bound {bounds.UpperBound(Same, Tools, prompt)}, worst case {Tokens(prompt)}");
                }
            }
    }

    // For ordinary text the bound is its byte length and little more, so that it can show that there is room.
    [Fact]
    public void ForCodeTheBoundIsCloseToTheBytesAdded()
    {
        var code = string.Concat(Enumerable.Repeat("    if (value is null) return Array.Empty<string>();\n", 200));
        List<HarnessMessage> counted = [HarnessMessage.User("Read it.")];
        var bounds = new PromptTokenBounds();
        bounds.Record(Same, Tools, counted, 1_000);
        List<HarnessMessage> longer = [.. counted, HarnessMessage.Assistant(null, [new("c", "file_read", "{\"path\":\"a.cs\"}")]), HarnessMessage.ToolResult("c", code)];
        Assert.InRange(bounds.UpperBound(Same, Tools, longer)!.Value - 1_000, code.Length, code.Length + 1_000);
        Assert.InRange(bounds.Estimate(Same, Tools, longer)!.Value - 1_000, code.Length / 4, code.Length / 2);
    }

    // A conversation is loaded without the skill guidance that its counted prompt had, and gets it back later.
    [Fact]
    public void AConversationAsItIsLoadedCountsWhatIsMissingAsStillThere()
    {
        var clock = new ManualClock();
        var bounds = new PromptTokenBounds(clock);
        List<HarnessMessage> loaded = [HarnessMessage.Instruction("System."), HarnessMessage.User("One."),
            HarnessMessage.Assistant(null, [new("a", "exec", "{}")], "Because."), HarnessMessage.ToolResult("a", "Same."), HarnessMessage.User("Again.")];
        Assert.Null(bounds.UpperBoundAsLoaded(Same, Tools, loaded));
        bounds.Record(Same, Tools, [loaded[0], loaded[1], HarnessMessage.Guidance("A skill."), .. loaded[2..]], 100);
        Assert.Null(bounds.UpperBound(Same, Tools, loaded));

        var most = Assert.NotNull(bounds.UpperBoundAsLoaded(Same, Tools, loaded));
        Assert.InRange(most, 100, 100 + PromptTokenBounds.PromptMargin);
        Assert.Equal(most, bounds.UpperBoundAsLoaded(Same, Tools, [.. loaded.Select(message => message.WithoutReasoning())]));
        // Added is what the counted prompt did not have, however often it repeats what it had.
        foreach (var added in new[] { HarnessMessage.User("Three."), loaded[^1] })
            Assert.Equal(most + PromptTokenBounds.RenderedBytes(added), bounds.UpperBoundAsLoaded(Same, Tools, [.. loaded, added]));
        Assert.True(bounds.UpperBoundAsLoaded(Same, Tools, 
            [.. loaded[..2], HarnessMessage.Assistant(null, [new("a", "exec", "{}")], "Because. And more."), .. loaded[3..]]) > most);

        Assert.Null(bounds.UpperBoundAsLoaded(Same, Tools.Skip(1).ToArray(), loaded));
        Assert.Null(bounds.UpperBoundAsLoaded(Identity(effort: "high"), Tools, loaded));
        clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Null(bounds.UpperBoundAsLoaded(Same, Tools, loaded));
    }

    [Fact]
    public void OnlyTheCountedPromptWithSomethingAddedHasABound()
    {
        var clock = new ManualClock();
        var bounds = new PromptTokenBounds(clock);
        List<HarnessMessage> counted = [HarnessMessage.Instruction("System."), HarnessMessage.User("One."), HarnessMessage.Assistant("Two.", reasoningContent: "Because.")];
        List<HarnessMessage> longer = [.. counted, HarnessMessage.User("Three.")];
        Assert.Null(bounds.UpperBound(Same, Tools, longer));
        bounds.Record(Same, Tools, counted, 100);

        Assert.Equal(100, bounds.Counted(Same, Tools, counted));
        Assert.Null(bounds.Counted(Same, Tools, longer));
        // Without its reasoning it is another prompt, with fewer tokens.
        Assert.Null(bounds.Counted(Same, Tools, [.. counted.Select(message => message.WithoutReasoning())]));
        var most = Assert.NotNull(bounds.UpperBound(Same, Tools, longer));
        // The same prompt rebuilt from the database, with its reasoning left out, or a like tool list: no change.
        Assert.Equal(most, bounds.UpperBound(Same, Tools.ToArray(), [.. counted.Select(message => message.WithSource(Guid.NewGuid()).WithoutReasoning()), longer[^1]]));

        // A run's status goes before its input, which may be counted already.
        Assert.Equal(most, bounds.UpperBound(Same, Tools, [counted[0], longer[^1], .. counted[1..]]));

        Assert.Null(bounds.UpperBound(Same, Tools, counted[..2]));
        Assert.Null(bounds.UpperBound(Same, Tools, [counted[0], HarnessMessage.User("Other."), .. longer[2..]]));
        Assert.Null(bounds.UpperBound(Same, Tools, [counted[1], counted[0], .. longer[2..]]));
        Assert.Null(bounds.UpperBound(Same, Tools.Skip(1).ToArray(), longer));
        Assert.Null(bounds.UpperBound(Identity(scope: Guid.NewGuid()), Tools, longer));
        Assert.Null(bounds.UpperBound(Identity(effort: "high"), Tools, longer));
        Assert.Null(bounds.UpperBound(Identity(provider: Provider with { Model = "other" }), Tools, longer));
        Assert.Null(bounds.UpperBound(Identity(provider: Provider with { ConfigurationJson = "{\"thinkingKeyword\":\"x\"}" }), Tools, longer));
        Assert.Null(bounds.UpperBound(Same, Tools, [.. longer, HarnessMessage.Assistant(null, [new("m", "media_view", "{}")]),
            HarnessMessage.ToolResult("m", "seen", new HarnessImageInput("data:image/png;base64,AAAA"))]));

        // A count made beside the run never takes the run's place: the run may send that prompt with a note on its last result.
        bounds.Record(Same, Tools, longer, 104, beside: true);
        Assert.Equal(104, bounds.Counted(Same, Tools, longer));
        Assert.Equal(100, bounds.Counted(Same, Tools, counted));
        List<HarnessMessage> noted = [.. counted, HarnessMessage.User("Three, with a note.")];
        Assert.InRange(bounds.UpperBound(Same, Tools, noted)!.Value, 101, 320);

        clock.Advance(ProviderMetadataCache.Lifetime);
        Assert.Null(bounds.Counted(Same, Tools, counted));
        Assert.Equal(104 + PromptTokenBounds.PromptMargin, bounds.UpperBound(Same, Tools, longer));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(bounds.UpperBound(Same, Tools, longer));
    }

    // The provider's report stands for a count only after it was the count, and only where the bound leaves the reply its allowance.
    [Fact]
    public void AReportStandsForACountOnceItWasTheSame()
    {
        var bounds = new PromptTokenBounds();
        List<HarnessMessage> counted = [HarnessMessage.Instruction("System."), HarnessMessage.User("One.")];
        List<HarnessMessage> longer = [.. counted, HarnessMessage.Assistant("Two."), HarnessMessage.User(new string('x', 4_000))];
        Assert.Null(bounds.Reported(Same, Tools, counted, 100));
        bounds.Record(Same, Tools, counted, 100);
        Assert.Null(bounds.Uncounted(Same, Tools, longer, 100_000, 1_000));
        Assert.Null(bounds.Reported(Same, Tools, counted, 100));

        var (most, about) = Assert.NotNull(bounds.Uncounted(Same, Tools, longer, 100_000, 1_000));
        Assert.Equal(bounds.UpperBound(Same, Tools, longer), most);
        Assert.InRange(about, 1_300, 1_700);
        // Another conversation, other settings, or a window in which the bound would take more than a tenth of the reply's room.
        Assert.Null(bounds.Uncounted(Identity(scope: Guid.NewGuid()), Tools, longer, 100_000, 1_000));
        Assert.Null(bounds.Uncounted(Identity(effort: "high"), Tools, longer, 100_000, 1_000));
        Assert.Null(bounds.Uncounted(Same, Tools, longer, 1_100 + 10 * (most - 100) - 10, 1_000));
        Assert.NotNull(bounds.Uncounted(Same, Tools, longer, 1_100 + 10 * (most - 100), 1_000));

        Assert.Equal(1_100, bounds.Reported(Same, Tools, longer, 1_100));
        Assert.Equal(1_100, bounds.Counted(Same, Tools, longer));
        List<HarnessMessage> longest = [.. longer, HarnessMessage.User("Three.")];
        Assert.NotNull(bounds.Uncounted(Same, Tools, longest, 100_000, 1_000));
        // More than one token for every byte, or no report: from here only a count tells, and the last one still bounds.
        Assert.Null(bounds.Reported(Same, Tools, longest, 5_000));
        Assert.Null(bounds.Uncounted(Same, Tools, longest, 100_000, 1_000));
        Assert.NotNull(bounds.UpperBound(Same, Tools, longest));
        Assert.Null(bounds.Reported(Same, Tools, longest, 1_110));
    }

    // A server that cuts the prompt without a word, or reports only what it had not cached, reports less than was counted before.
    [Fact]
    public void AReportOfLessThanWasCountedBeforeIsNoCount()
    {
        List<HarnessMessage> counted = [HarnessMessage.Instruction("System."), HarnessMessage.User("One."),
            HarnessMessage.Assistant("Two.", reasoningContent: new string('r', 3_000))];
        List<HarnessMessage> longer = [.. counted, HarnessMessage.User("Three.")];
        PromptTokenBounds Trusted()
        {
            var bounds = new PromptTokenBounds();
            bounds.Record(Same, Tools, counted, 10_000);
            Assert.Null(bounds.Reported(Same, Tools, counted, 10_000));
            Assert.NotNull(bounds.Uncounted(Same, Tools, longer, 100_000, 1_000));
            return bounds;
        }
        foreach (var report in new[] { 5, 4_096, 9_900 })
        {
            var bounds = Trusted();
            Assert.Null(bounds.Reported(Same, Tools, longer, report));
            Assert.Null(bounds.Uncounted(Same, Tools, longer, 100_000, 1_000));
            Assert.InRange(bounds.UpperBound(Same, Tools, longer)!.Value, 10_000, 10_400);
        }
        Assert.Equal(10_004, Trusted().Reported(Same, Tools, longer, 10_004));
        // Reasoning that left the prompt took its tokens with it.
        List<HarnessMessage> without = [.. longer.Select(message => message.WithoutReasoning())];
        Assert.Equal(9_100, Trusted().Reported(Same, Tools, without, 9_100));
        Assert.Null(Trusted().Reported(Same, Tools, without, 6_500));
    }

    [Fact]
    public async Task MetadataIsReadAgainAfterAFailureAChangedSettingAModelChangeOrItsLifetime()
    {
        var clock = new ManualClock();
        var cache = new ProviderMetadataCache(clock);
        var reads = 0;
        async Task<int> ReadAsync(ProviderConfig provider) => (await cache.GetAsync(provider, (_, _) => Task.FromResult(new ProviderMetadata(
            new(ProviderContextState.Available, 1_000 * ++reads), new(ProviderCompatibilityState.Compatible, null))), CancellationToken.None))
            .Capability.ContextMaximum!.Value;

        Assert.Equal(1_000, await ReadAsync(Provider));
        Assert.Equal(1_000, await ReadAsync(Provider with { Name = "Renamed" }));
        Assert.Equal(2_000, await ReadAsync(Provider with { Model = "other" }));
        Assert.Equal(3_000, await ReadAsync(Provider with { ConfigurationJson = "{\"mediaMaxBytes\":1}" }));
        Assert.Equal(4_000, await ReadAsync(Provider with { BaseUrl = new("http://other.invalid") }));
        Assert.Equal(1_000, await ReadAsync(Provider));
        cache.Forget(Provider);
        Assert.Equal(5_000, await ReadAsync(Provider));
        cache.Observed(Provider, 5_000);
        Assert.Equal(5_000, await ReadAsync(Provider));
        cache.Observed(Provider, 8_192); // The server came back with another window.
        Assert.Equal(6_000, await ReadAsync(Provider));
        clock.Advance(ProviderMetadataCache.Lifetime);
        Assert.Equal(7_000, await ReadAsync(Provider));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    // DeepSeek: tags of its own around every call and argument, strings as they are, other values as JSON.
    private static string Dsml(IReadOnlyList<HarnessMessage> messages) => Render(messages, content => $"<tool_result>{content}</tool_result>", calls =>
        "\n\n<｜DSML｜ calls>\n" + string.Concat(calls.Select(call => $"<｜DSML｜ invoke name=\"{call.Name}\">\n"
            + string.Concat(Arguments(call).Select(argument => $"<｜DSML｜ parameter name=\"{argument.Name}\" string=\"{(argument.Value.ValueKind == JsonValueKind.String ? "true" : "false")}\">"
                + (argument.Value.ValueKind == JsonValueKind.String ? argument.Value.GetString() : Spaced(argument.Value)) + "</｜DSML｜ parameter>\n"))
            + "</｜DSML｜ invoke>\n")) + "</｜DSML｜ calls>");

    // Qwen: one element for each argument.
    private static string Xml(IReadOnlyList<HarnessMessage> messages) => Render(messages, content => $"\n<tool_response>\n{content}\n</tool_response>", calls =>
        string.Concat(calls.Select(call => $"\n<tool_call>\n<function={call.Name}>\n" + string.Concat(Arguments(call).Select(argument =>
            $"<parameter={argument.Name}>\n{(argument.Value.ValueKind == JsonValueKind.String ? argument.Value.GetString() : Spaced(argument.Value))}\n</parameter>\n"))
            + "</function>\n</tool_call>")));

    // A template that writes everything as JSON with \u escapes, and the arguments, already JSON, as a JSON string.
    private static string EscapedJson(IReadOnlyList<HarnessMessage> messages) => Render(messages, Escaped, calls =>
        string.Concat(calls.Select(call => $"<|call|>{{\"id\": {Escaped(call.CallId)}, \"name\": {Escaped(call.Name)}, \"arguments\": {Escaped(call.ArgumentsJson)}}}<|end|>")));

    private static string Render(IReadOnlyList<HarnessMessage> messages, Func<string, string> result, Func<IReadOnlyList<HarnessToolCall>, string> calls)
    {
        var text = new StringBuilder("<｜begin▁of▁sentence｜>");
        foreach (var message in messages)
            text.Append(CultureInfo.InvariantCulture, $"<|im_start|>{(message.Kind == HarnessMessageKind.ToolResult ? "tool" : "assistant")}\n")
                .Append(message.ReasoningContent is { } reasoning ? $"<think>\n{reasoning}\n</think>\n\n" : "")
                .Append(message.Kind == HarnessMessageKind.ToolResult ? result(message.Content!) : message.Content)
                .Append(message.ToolCalls.Count == 0 ? "" : calls(message.ToolCalls)).Append("<|im_end|>\n");
        return text.Append("<|im_start|>assistant\n<think>\n").ToString();
    }

    private static IEnumerable<JsonProperty> Arguments(HarnessToolCall call) => JsonDocument.Parse(call.ArgumentsJson).RootElement.EnumerateObject();

    // Python's json.dumps: a space after each separator, and with ensure_ascii every other character as \uXXXX.
    private static string Spaced(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(", ", value.EnumerateObject().Select(property => Escaped(property.Name) + ": " + Spaced(property.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(", ", value.EnumerateArray().Select(Spaced)) + "]",
        JsonValueKind.String => Escaped(value.GetString()!),
        _ => value.GetRawText()
    };

    private static string Escaped(string text) => "\"" + string.Concat(text.Select(unit => unit switch
    {
        '"' => "\\\"",
        '\\' => "\\\\",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\b' => "\\b",
        '\f' => "\\f",
        >= ' ' and <= '~' => unit.ToString(),
        _ => $"\\u{(int)unit:x4}"
    })) + "\"";
}
