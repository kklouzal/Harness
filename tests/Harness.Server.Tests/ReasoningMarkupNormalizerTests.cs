using Xunit;

namespace Harness.Server.Tests;

// Shapes observed from a Gemma 4 fine-tune through TensorFold (placeholder text
// only), plus clean output that must stay byte-for-byte unchanged.
public sealed class ReasoningMarkupNormalizerTests
{
    // (content, provider reasoning, expected content, expected reasoning,
    // whether the live deltas equal the final text)
    public static TheoryData<string, string?, string, string?, bool> Shapes => new()
    {
        // A1: a garbled channel name, then the reply.
        { "<|channel>s\nthought\nREASONING<channel|>REPLY", null, "REPLY", "thought\nREASONING", true },
        // A1: a name line with spaces is not a name; the whole body is reasoning.
        { "<|channel>237 tokens\n<thought>\nREASONING<channel|>REPLY", null, "REPLY", "237 tokens\n<thought>\nREASONING", true },
        // A1: the well-formed channel arriving in content.
        { "<|channel>thought\nREASONING<channel|>\n\nREPLY", null, "REPLY", "REASONING", true },
        // A1 beside provider reasoning: appended after a blank line.
        { "<|channel>thought\nMORE<channel|>REPLY", "PROVIDER", "REPLY", "PROVIDER\n\nMORE", true },
        // A1 in the middle of a reply.
        { "Intro. <|channel>thought\nREASONING<channel|> Outro.", null, "Intro.  Outro.", "REASONING", true },
        // A1: an empty channel is dropped and the content is empty.
        { "<|channel>:\n<channel|>", null, "", null, true },
        { "<|channel>thought<channel|>REPLY", null, "REPLY", null, true },
        // A2: an unclosed channel without a name keeps its text as the reply (it
        // streamed live as reasoning, so only the content deltas match).
        { "<|channel>\nREPLY", null, "REPLY", null, false },
        { "Before <|channel>thought\nREPLY <turn|>", null, "Before REPLY ", null, false },
        // A2: an unfinished name line is not a name.
        { "<|channel>REPLY", null, "REPLY", null, false },
        // A3: stray control tokens.
        { "<|think|>\nREPLY<turn|>", null, "REPLY", null, true },
        { "REPLY<channel|> tail<|turn>", null, "REPLY tail", null, true },
        // A3 to a fixed point: a removal that joins a token removes that token too.
        { "A <|tu<turn|>rn> B", null, "A  B", null, true },
        // Leading blank lines after a removal go; the first line keeps its indent.
        { "<|channel>thought\nR<channel|>\n\n    indented", null, "    indented", "R", true },
        // A4: a literal Qwen close when the provider already sent reasoning.
        { "REASONING-LIKE TEXT\n</think>\n\nREPLY", "PROVIDER", "REPLY", "PROVIDER\n\nREASONING-LIKE TEXT", false },
        { "  </think>  \nREPLY", "PROVIDER", "REPLY", "PROVIDER", false },
        // A4 after A1 recovered reasoning from a channel.
        { "<|channel>thought\nR1<channel|>R2\n</think>\nREPLY", null, "REPLY", "R1\n\nR2", false },
        // Surrogate pairs survive every rule.
        { "<|channel>thought\nR\U0001F600<channel|>REPLY\U0001F600", null, "REPLY\U0001F600", "R\U0001F600", true },
    };

    // Text that must come back unchanged (provider reasoning present, so A4 is armed).
    public static TheoryData<string> Clean => new()
    {
        "Plain reply with <b>html</b>, a < b, x |> y, <| alone and a final <",
        "Qwen closes its reasoning with </think> before it replies.",
        "```\n<|channel>thought\nX<channel|>\n</think>\n<turn|>\n```\nAfter the fence.",
        "  ~~~ text\n<|think|>\n</think>\n  ~~~\n",
        "````md\n```\n<|turn>\n```\n<turn|>\n````",
        "Inline `<|channel>` and `<channel|>` are the markers; `<turn|>` ends a turn.",
        "<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
        "<tool_call>{\"name\":\"exec\",\"arguments\":{\"command\":\"ls\"}}</tool_call>",
        "Gemma tool tokens stay: <|tool_call>call:exec{}<tool_call|> <|\"|>",
        "Partial at the end <|channe",
        "First\n</think>\nSecond\n</think>\nThird",
        "<think>\nA\n</think>\nB",
        "",
    };

    private sealed record Streamed(ReasoningMarkupNormalizer.Result Result, string LiveContent, string LiveReasoning);

    private static ReasoningMarkupNormalizer Create(int maxReasoningBytes = HarnessProviderLimits.MaxReasoningContentBytes) =>
        new(maxReasoningBytes, () => new InvalidOperationException("reasoning limit"));

    private static Streamed Stream(IEnumerable<string> chunks, string? providerReasoning)
    {
        var normalizer = Create();
        var emissions = new List<ReasoningMarkupNormalizer.Emission>();
        if (providerReasoning is not null) normalizer.AppendReasoning(providerReasoning, emissions);
        foreach (var chunk in chunks) normalizer.AppendContent(chunk, emissions);
        var result = normalizer.Complete(emissions);
        return new(result,
            string.Concat(emissions.Where(item => !item.Reasoning).Select(item => item.Text)),
            string.Concat(emissions.Where(item => item.Reasoning).Select(item => item.Text)));
    }

    private static IEnumerable<int> SplitPoints(string text) =>
        Enumerable.Range(1, Math.Max(0, text.Length - 1)).Where(index => !char.IsLowSurrogate(text[index]));

    private static IEnumerable<string[]> Splits(string text)
    {
        yield return [text];
        yield return text.Select((_, index) => index)
            .Where(index => !char.IsLowSurrogate(text[index]))
            .Select(index => text.Substring(index, char.IsHighSurrogate(text[index]) ? 2 : 1)).ToArray();
        var points = SplitPoints(text).ToArray();
        foreach (var first in points)
        {
            yield return [text[..first], text[first..]];
            foreach (var second in points.Where(point => point > first))
                yield return [text[..first], text[first..second], text[second..]];
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void NormalizesObservedShapes(string content, string? providerReasoning, string expectedContent,
        string? expectedReasoning, bool liveMatchesFinal)
    {
        var streamed = Stream([content], providerReasoning);
        Assert.Equal(new ReasoningMarkupNormalizer.Result(expectedContent, expectedReasoning), streamed.Result);
        Assert.DoesNotContain("<|channel>", streamed.LiveContent, StringComparison.Ordinal);
        Assert.DoesNotContain("<channel|>", streamed.LiveContent, StringComparison.Ordinal);
        if (liveMatchesFinal)
        {
            Assert.Equal(expectedContent, streamed.LiveContent);
            Assert.Equal(expectedReasoning ?? "", streamed.LiveReasoning);
        }
        // Whole-text normalization (non-streaming replies) agrees with streaming.
        var whole = ReasoningMarkupNormalizer.Normalize(content, providerReasoning is not null);
        Assert.Equal(expectedContent, whole.Content);
        if (providerReasoning is null) Assert.Equal(expectedReasoning, whole.Reasoning);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EveryChunkBoundaryGivesTheSameResult(string content, string? providerReasoning, string expectedContent,
        string? expectedReasoning, bool liveMatchesFinal)
    {
        var expected = new ReasoningMarkupNormalizer.Result(expectedContent, expectedReasoning);
        var whole = Stream([content], providerReasoning);
        foreach (var chunks in Splits(content))
        {
            var streamed = Stream(chunks, providerReasoning);
            Assert.Equal(expected, streamed.Result);
            Assert.Equal(whole.LiveContent, streamed.LiveContent);
            Assert.Equal(whole.LiveReasoning, streamed.LiveReasoning);
            if (liveMatchesFinal) Assert.Equal(expectedContent, streamed.LiveContent);
        }
    }

    [Theory]
    [MemberData(nameof(Clean))]
    public void CleanOutputIsUnchangedAtEveryChunkBoundary(string content)
    {
        var whole = ReasoningMarkupNormalizer.Normalize(content, reasoningPresent: true);
        Assert.Equal(content, whole.Content);
        Assert.Null(whole.Reasoning);
        Assert.Equal(content, ReasoningMarkupNormalizer.ForReplay(content));
        foreach (var chunks in Splits(content))
        {
            var streamed = Stream(chunks, "PROVIDER");
            Assert.Equal(new ReasoningMarkupNormalizer.Result(content, "PROVIDER"), streamed.Result);
            Assert.Equal(content, streamed.LiveContent);
            Assert.Equal("PROVIDER", streamed.LiveReasoning);
        }
    }

    [Fact]
    public void TextWithoutMarkupIsReturnedAsTheSameInstance()
    {
        var text = "An ordinary reply, with <html> but no control tokens.";
        Assert.Same(text, ReasoningMarkupNormalizer.Normalize(text, true).Content);
        Assert.Same(text, ReasoningMarkupNormalizer.ForReplay(text));
    }

    [Fact]
    public void ThinkEndRecoveryRequiresReasoning()
    {
        const string content = "REASONING-LIKE TEXT\n</think>\n\nREPLY";
        // A non-thinking response that carried no reasoning is left as written.
        Assert.Equal(new ReasoningMarkupNormalizer.Result(content, null), Stream([content], null).Result);
        Assert.Equal(new ReasoningMarkupNormalizer.Result(content, null), ReasoningMarkupNormalizer.Normalize(content, false));
        // Replay applies the structural signature alone.
        Assert.Equal("REPLY", ReasoningMarkupNormalizer.ForReplay(content));
        // An inline mention is never a standalone line.
        const string inline = "The tag </think> ends reasoning.\nREPLY";
        Assert.Equal(inline, Stream([inline], "PROVIDER").Result.Content);
        Assert.Equal(inline, ReasoningMarkupNormalizer.ForReplay(inline));
        // A close with nothing after it leaves an empty reply.
        Assert.Equal(new ReasoningMarkupNormalizer.Result("", "PROVIDER\n\nTEXT"), Stream(["TEXT\n</think>\n"], "PROVIDER").Result);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void NormalizationIsIdempotent(string content, string? providerReasoning, string expectedContent,
        string? expectedReasoning, bool liveMatchesFinal)
    {
        _ = (expectedContent, expectedReasoning, liveMatchesFinal);
        AssertIdempotent(content, providerReasoning is not null);
    }

    [Fact]
    public void RandomFragmentCombinationsAreIdempotentAndChunkIndependent()
    {
        string[] fragments =
        [
            "<|channel>", "<channel|>", "<|turn>", "<turn|>", "<|think|>", "<|chan", "nel>", "<chan", "nel|>",
            "<|tu", "rn>", "<", "|", ">", "`", "```\n", "~~~\n", "\n", "</think>\n", "</think>", "<think>",
            "thought\n", "TEXT", " ", "  ", "\U0001F600", ":", "<tool_call>"
        ];
        var random = new Random(20261027);
        for (var sample = 0; sample < 4000; sample++)
        {
            var count = random.Next(1, 14);
            var text = string.Concat(Enumerable.Range(0, count).Select(_ => fragments[random.Next(fragments.Length)]));
            AssertIdempotent(text, false);
            AssertIdempotent(text, true);
            var reasoning = random.Next(2) == 0 ? null : "PROVIDER";
            var whole = Stream([text], reasoning);
            // Whole-text normalization, which skips the state machine for text
            // without a token, agrees with the streamed state machine.
            var normalized = ReasoningMarkupNormalizer.Normalize(text, reasoning is not null);
            Assert.Equal(whole.Result.Content, normalized.Content);
            if (reasoning is null) Assert.Equal(whole.Result.Reasoning, normalized.Reasoning);
            var points = SplitPoints(text).ToArray();
            var chunks = new List<string>();
            var start = 0;
            foreach (var point in points.Where(_ => random.Next(3) == 0))
            {
                chunks.Add(text[start..point]);
                start = point;
            }
            chunks.Add(text[start..]);
            var split = Stream(chunks, reasoning);
            Assert.Equal(whole.Result, split.Result);
            Assert.Equal(whole.LiveContent, split.LiveContent);
            Assert.Equal(whole.LiveReasoning, split.LiveReasoning);
        }
    }

    private static void AssertIdempotent(string content, bool reasoningPresent)
    {
        var once = ReasoningMarkupNormalizer.Normalize(content, reasoningPresent);
        var twice = ReasoningMarkupNormalizer.Normalize(once.Content, reasoningPresent);
        Assert.Equal(once.Content, twice.Content);
        Assert.Null(twice.Reasoning);
        var replay = ReasoningMarkupNormalizer.ForReplay(content);
        Assert.Equal(replay, ReasoningMarkupNormalizer.ForReplay(replay));
    }

    [Fact]
    public void InterruptedStreamKeepsAnOpenChannelAsReasoning()
    {
        var normalizer = Create();
        var emissions = new List<ReasoningMarkupNormalizer.Emission>();
        normalizer.AppendContent("Lead <|channel>thought\nREASONING <chan", emissions);
        Assert.Equal([new(false, "Lead "), new(true, "REASONING ")], emissions);
        Assert.Equal(new ReasoningMarkupNormalizer.Result("Lead ", "REASONING "), normalizer.Interrupted());
        // The result is fixed once taken.
        Assert.Equal(new ReasoningMarkupNormalizer.Result("Lead ", "REASONING "), normalizer.Complete(emissions));

        var partialName = Create();
        partialName.AppendContent("<|channel>thou", null);
        Assert.Equal(new ReasoningMarkupNormalizer.Result("", null), partialName.Interrupted());

        var heldToken = Create();
        heldToken.AppendContent("REPLY <|cha", null);
        Assert.Equal(new ReasoningMarkupNormalizer.Result("REPLY <|cha", null), heldToken.Interrupted());
    }

    [Fact]
    public void HoldsBackOnlyWhatCouldStillBeAMarker()
    {
        var normalizer = Create();
        var emissions = new List<ReasoningMarkupNormalizer.Emission>();
        normalizer.AppendContent("Hello <", emissions);
        Assert.Equal([new(false, "Hello ")], emissions);
        emissions.Clear();
        normalizer.AppendContent("b> world", emissions);
        Assert.Equal([new(false, "<b> world")], emissions);
        emissions.Clear();
        normalizer.AppendContent("<|channel>thought\nR", emissions);
        Assert.Equal([new(true, "R")], emissions);
        emissions.Clear();
        normalizer.AppendContent("<channel|>Done<", emissions);
        Assert.Equal([new(false, "Done")], emissions);
        emissions.Clear();
        Assert.Equal(new ReasoningMarkupNormalizer.Result("Hello <b> worldDone<", "R"), normalizer.Complete(emissions));
        Assert.Equal([new(false, "<")], emissions);
    }

    [Fact]
    public void RecoveredReasoningCountsAgainstTheReasoningLimit()
    {
        var normalizer = Create(maxReasoningBytes: 8);
        normalizer.AppendReasoning("1234", null);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            normalizer.AppendContent("<|channel>thought\nABCDEFGH<channel|>REPLY", null));
        Assert.Equal("reasoning limit", failure.Message);
        // Nothing beyond the limit is kept: "1234" + "\n\n" + "AB".
        Assert.Equal(new ReasoningMarkupNormalizer.Result("", "1234\n\nAB"), normalizer.Interrupted());

        var provider = Create(maxReasoningBytes: 4);
        Assert.Throws<InvalidOperationException>(() => provider.AppendReasoning("12345", null));
        Assert.Equal(new ReasoningMarkupNormalizer.Result("", null), provider.Interrupted());
    }

    [Fact]
    public void ProviderReasoningLosesStrayControlTokensEvenSplitAcrossDeltas()
    {
        static (ReasoningMarkupNormalizer.Result Result, string Streamed) Run(params string[] deltas)
        {
            var normalizer = new ReasoningMarkupNormalizer(1024, () => new InvalidOperationException("limit"));
            var emissions = new List<ReasoningMarkupNormalizer.Emission>();
            foreach (var delta in deltas) normalizer.AppendReasoning(delta, emissions);
            normalizer.AppendContent("Skipped.", emissions);
            var result = normalizer.Complete(emissions);
            return (result, string.Concat(emissions.Where(emission => emission.Reasoning).Select(emission => emission.Text)));
        }
        // A second opener inside a thought channel (gemma4 fine-tune, thinking off).
        var stray = Run("<|channel> emm\n");
        Assert.Equal(new ReasoningMarkupNormalizer.Result("Skipped.", " emm\n"), stray.Result);
        Assert.Equal(" emm\n", stray.Streamed);
        // A token split across deltas never streams; a partial that never completes is literal.
        Assert.Equal(("ab", "ab"), (Run("a<|chan", "nel>b").Result.Reasoning, Run("a<|chan", "nel>b").Streamed));
        Assert.Equal("a<|cha", Run("a<|cha").Result.Reasoning);
        // Removal to a fixed point, and reasoning that is only whitespace afterwards is none.
        Assert.Equal("x", Run("<|ch<|channel>annel>x").Result.Reasoning);
        Assert.Null(Run("<|channel>\n", "<channel|> ").Result.Reasoning);
        // Clean reasoning is unchanged.
        Assert.Equal("Let me think about <b>this</b>.", Run("Let me think about <b>", "this</b>.").Result.Reasoning);
    }

    [Fact]
    public void ProviderReasoningThatWasOnlyATokenStillCountsForTheThinkEndRule()
    {
        // A4 keys on the provider having sent reasoning; A5 removing all of it must not turn A4 off.
        var normalizer = new ReasoningMarkupNormalizer(1024, () => new InvalidOperationException("limit"));
        normalizer.AppendReasoning("<|channel>", null);
        normalizer.AppendContent("Thinking aloud\n</think>\nThe reply.", null);
        Assert.Equal(new ReasoningMarkupNormalizer.Result("The reply.", "Thinking aloud"), normalizer.Complete(null));
    }
}
