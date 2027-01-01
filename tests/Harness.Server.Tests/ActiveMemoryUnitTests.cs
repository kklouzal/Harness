using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Active memory's provider-free contracts: text rules, passages, task formats, the gate, notes, frames.</summary>
public sealed class ActiveMemoryUnitTests
{
    private static ActiveMemoryCandidate Candidate(string key, double? cosine, bool lexical, double? rerank = null, string content = "Mochi is a grey cat.",
        bool wiki = true) =>
        new(key, wiki, Guid.NewGuid(), "Mochi", "Page: Mochi", content, new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), cosine, lexical, 0.01)
        { Rerank = rerank };

    [Theory]
    [InlineData("ok", true)]
    [InlineData("Thanks!", true)]
    [InlineData("sounds good", true)]
    [InlineData("what is it?", true)]
    [InlineData("[user: James (james_b)]: thanks", true)]
    [InlineData("What does Mochi eat?", false)]
    [InlineData("When is Neo's birthday", false)]
    [InlineData("[user: james]: when is Neo's vet appointment?", false)]
    public void TrivialMessagesGetNoRetrieval(string message, bool trivial) =>
        Assert.Equal(trivial, ActiveMemoryText.IsTrivial(ActiveMemoryText.Query(message)));

    [Fact]
    public void MemorySearchFallsBackToTheWordsAsWrittenOnlyWhenNoContentWordIsLeft()
    {
        Assert.Equal("will|True", Show(ActiveMemoryText.SearchWords("Will?")));
        Assert.Equal("who is may|True", Show(ActiveMemoryText.SearchWords("Who is May")));
        Assert.Equal("phone number|False", Show(ActiveMemoryText.SearchWords("Will's phone number")));
        Assert.Equal("|False", Show(ActiveMemoryText.SearchWords("! a _")));
        static string Show((IReadOnlyList<string> Words, bool Literal) result) => string.Join(' ', result.Words) + "|" + result.Literal;
    }

    [Fact]
    public void StagesShareOneDeadline()
    {
        var clock = new TensorFoldServerStatsTests.ManualClock();
        var deadline = new ActiveMemoryService.Deadline(clock, clock.GetTimestamp(), ActiveMemoryService.TextBudget);
        Assert.Equal(ActiveMemoryService.EmbeddingBudget, deadline.Left(ActiveMemoryService.EmbeddingBudget));
        Assert.Equal(ActiveMemoryService.TextBudget, deadline.Left(Timeout.InfiniteTimeSpan));
        clock.Advance(TimeSpan.FromMilliseconds(1_800));
        Assert.Equal(TimeSpan.FromMilliseconds(1_200), deadline.Left(ActiveMemoryService.RerankBudget));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.Zero, deadline.Left(ActiveMemoryService.RerankBudget));
        using (var stage = deadline.Stage(ActiveMemoryService.RerankBudget, CancellationToken.None))
            Assert.True(stage.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        var unbounded = ActiveMemoryService.Deadline.Unbounded(clock);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(ActiveMemoryService.EmbeddingBudget, unbounded.Left(ActiveMemoryService.EmbeddingBudget));
        using (var stage = unbounded.Stage(Timeout.InfiniteTimeSpan, CancellationToken.None))
            Assert.False(stage.IsCancellationRequested);
    }

    [Fact]
    public void TheQueryDropsSpeakerPrefixesHeadersAndQuotes()
    {
        var query = ActiveMemoryText.Query("[Reply to a message from James]\n> the old quote\n[user: Ann]: What does Mochi eat?\n\n[User steering follow-up]\nand Neo?");
        Assert.Equal("What does Mochi eat? and Neo?", query);
        Assert.Equal(["mochi", "eat", "neo"], ActiveMemoryText.ContentWords(query));
        Assert.Equal("mochi | eat | neo", ActiveMemoryText.TsQuery(ActiveMemoryText.ContentWords(query)));
        // Only letters and digits reach to_tsquery, so no operator can be injected.
        Assert.Equal("a1 | b | c", ActiveMemoryText.TsQuery(["a1", "b&!c"]));
        Assert.True(ActiveMemoryText.Query(new string('x', 5000)).Length <= ActiveMemoryText.MaximumQueryLength);
    }

    [Fact]
    public void PassagesFollowHeadingsCarryTheirPathAndStayWithinTheTarget()
    {
        var markdown = "# Pets\nIntro line.\n\n## Mochi\nMochi is a grey cat.\n\n### Health\n" + string.Join(" ", Enumerable.Repeat("Mochi takes a daily thyroid pill.", 40))
            + "\n\n## Neo\n- Neo is a dog.\n- Neo was born 2019-04-02.\n\n---\n\n# Unrelated\n";
        var passages = WikiPassages.Split("Pets", markdown);
        Assert.Equal("Page: Pets", passages[0].Header);
        Assert.Equal("Intro line.", passages[0].Content);
        Assert.Equal("Page: Pets › Mochi", passages[1].Header);
        Assert.All(passages.Where(passage => passage.Header == "Page: Pets › Mochi › Health"),
            passage => Assert.InRange(passage.Content.Length, 1, WikiPassages.TargetLength));
        Assert.True(passages.Count(passage => passage.Header == "Page: Pets › Mochi › Health") >= 2);
        var neo = Assert.Single(passages, passage => passage.Header == "Page: Pets › Neo");
        Assert.Contains("born 2019-04-02", neo.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(passages, passage => passage.Header.Contains("Unrelated", StringComparison.Ordinal));
        Assert.Equal(Enumerable.Range(0, passages.Count), passages.Select(passage => passage.Ordinal));
        Assert.Equal(passages, WikiPassages.Split("Pets", markdown));
        // A closing '#' run is markup; a '#' of the title is not.
        Assert.Equal(["Page: Languages › C#", "Page: Languages › F#", "Page: Languages › #general"],
            WikiPassages.Split("Languages", "## C#\nOne.\n\n## F# ##\nTwo.\n\n#general\n---\nThree.\n").Select(passage => passage.Header));
        // A link definition is markup, not text.
        Assert.Equal(["See [the guide][g]."], WikiPassages.Split("Links", "See [the guide][g].\n\n[g]: https://example.test/guide\n").Select(passage => passage.Content));
        // A single unbroken run is cut too.
        Assert.All(WikiPassages.Split("Links", new string('u', 3000)), passage => Assert.True(passage.Content.Length <= WikiPassages.MaximumContentLength));
    }

    private static ProviderConfig Embedding(string configuration = "{}") =>
        new(Guid.NewGuid(), null, "Embeddings", ProviderTypes.LlamaCpp, new Uri("http://embed.test"), "embeddinggemma2",
            TimeSpan.FromSeconds(30), true, 0, 768, configuration);

    [Fact]
    public void EmbeddingGemmaTaskFormatsAreTheDefaultAndConfigurable()
    {
        var provider = Embedding();
        Assert.Equal("task: search result | query: Neo's birthday", EmbeddingTaskFormats.Query(provider, "Neo's birthday"));
        Assert.Equal("title: none | text: hello", EmbeddingTaskFormats.Document(provider, null, "hello"));
        Assert.Equal("title: Pets | text: Neo {title}", EmbeddingTaskFormats.Document(provider, "Pets", "Neo {title}"));
        var custom = Embedding("""{"embeddingQueryFormat":"Q: {text}","embeddingDocumentFormat":"{text}"}""");
        Assert.Equal("Q: x", EmbeddingTaskFormats.Query(custom, "x"));
        Assert.Equal("x", EmbeddingTaskFormats.Document(custom, "Title", "x"));
        Assert.True(EmbeddingTaskFormats.Validate(JsonDocument.Parse("""{"embeddingQueryFormat":""}""").RootElement, out _));
        Assert.False(EmbeddingTaskFormats.Validate(JsonDocument.Parse("""{"embeddingQueryFormat":"no placeholder"}""").RootElement, out var missing));
        Assert.Contains("{text}", missing, StringComparison.Ordinal);
        Assert.False(EmbeddingTaskFormats.Validate(JsonDocument.Parse("""{"embeddingQueryFormat":"{title} {text}"}""").RootElement, out _));
        Assert.False(EmbeddingTaskFormats.Validate(JsonDocument.Parse("""{"embeddingDocumentFormat":"{title}{title}{text}"}""").RootElement, out _));
        // The formats are part of the vector identity and of the threshold profile.
        Assert.NotEqual(Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(provider)), Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(custom with { Id = provider.Id })));
        Assert.NotEqual(ActiveMemoryProfile.Key(provider, null), ActiveMemoryProfile.Key(custom, null));
        Assert.Contains(ActiveMemoryProfile.Key(provider, null), ActiveMemoryProfile.Calibrated.Keys);
        // The built-ins name the deployed models as their providers are configured: embedding model "embeddinggemma2" with
        // blank formats, reranker model "qwen3-reranker" (the servers' aliases). A file of the same model is the same profile.
        var reranker = new ProviderConfig(Guid.NewGuid(), null, "Reranker", ProviderTypes.LlamaCpp, new Uri("http://rerank.test"),
            "qwen3-reranker", TimeSpan.FromSeconds(30), true, 0, ConfigurationJson: """{"useFor":"reranking"}""");
        Assert.Contains(ActiveMemoryProfile.Key(provider, reranker), ActiveMemoryProfile.Calibrated.Keys);
        Assert.Contains(ActiveMemoryProfile.Key(Embedding("""{"embeddingQueryFormat":"","embeddingDocumentFormat":""}"""), reranker),
            ActiveMemoryProfile.Calibrated.Keys);
        var file = provider with { Model = "/models/embeddinggemma2.gguf" };
        Assert.Equal(ActiveMemoryProfile.Key(provider, reranker), ActiveMemoryProfile.Key(file, reranker with { Model = "qwen3-reranker-0.6b" }));
        // Only the thresholds: vectors belong to the name as configured, and other formats are another profile under any name.
        Assert.NotEqual(Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(provider)), Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(file)));
        Assert.DoesNotContain(ActiveMemoryProfile.Key(custom with { Model = "embeddinggemma-2" }, reranker), ActiveMemoryProfile.Calibrated.Keys);
        Assert.DoesNotContain(ActiveMemoryProfile.Key(provider, reranker with { Model = "other-reranker" }), ActiveMemoryProfile.Calibrated.Keys);
    }

    // What vectors are kept under. A changed value here means that every installation embeds everything again.
    [Theory]
    [InlineData("embeddinggemma2", "7409B50EE4B1646BAAB9C6F911A01133C60671CFC7B9AE54A20D46B14176984B")]
    [InlineData("embeddinggemma-2", "BEADE910BBFCE56AA269918B3F71BA2D6C818F3DCF22BD2F5453475313F51264")]
    public void TheVectorsKeepTheirFingerprint(string model, string expected) =>
        Assert.Equal(expected, Convert.ToHexString(EmbeddingIndexProfile.Fingerprint(Embedding() with { Id = new("00000000-0000-0000-0000-000000000001"), Model = model })));

    [Theory]
    [InlineData("embeddinggemma2", "embeddinggemma2")]
    [InlineData("embeddinggemma-2", "embeddinggemma2")]
    [InlineData("EmbeddingGemma-2", "embeddinggemma2")]
    [InlineData("google/embeddinggemma-2", "embeddinggemma2")]
    [InlineData("/models/embeddinggemma2.gguf", "embeddinggemma2")]
    [InlineData(@"C:\models\embeddinggemma-2-BF16.gguf", "embeddinggemma2")]
    [InlineData("embeddinggemma-2:latest", "embeddinggemma2")]
    [InlineData("example/embeddinggemma-2-GGUF:Q8_0", "embeddinggemma2")]
    [InlineData("qwen3-reranker", "qwen3-reranker")]
    [InlineData("qwen3-reranker-0.6b", "qwen3-reranker")]
    [InlineData("Qwen3-Reranker-0.6B", "qwen3-reranker")]
    [InlineData("qwen3-reranker-0.6b-fp16", "qwen3-reranker")]
    [InlineData("Qwen3-Reranker-0.6B-Q8_0.gguf", "qwen3-reranker")]
    [InlineData("/models/qwen3-reranker-0.6b-f16.gguf", "qwen3-reranker")]
    [InlineData("example/Qwen3-Reranker-0.6B-Q8_0-GGUF", "qwen3-reranker")]
    [InlineData("example/Qwen3-Reranker-0.6B-GGUF:Q8_0", "qwen3-reranker")]
    // Another model, another size, 4 bits, a conversion, or a repository that says nothing about its template.
    [InlineData("embeddinggemma", null)]
    [InlineData("embeddinggemma-300m", null)]
    [InlineData("google/embeddinggemma-300m", null)]
    [InlineData("embeddinggemma-2b", null)]
    [InlineData("embeddinggemma-2-Q4_K_M.gguf", null)]
    [InlineData("my-embeddinggemma-2", null)]
    [InlineData("Qwen/Qwen3-Reranker-0.6B", null)]
    [InlineData("/models/Qwen3-Reranker-0.6B", null)]
    [InlineData("gguf/qwen3-reranker", null)]
    [InlineData("qwen3-reranker-4b", null)]
    [InlineData("qwen3-reranker-8b-q8_0.gguf", null)]
    [InlineData("Qwen3-Reranker-0.6B-Q4_K_M.gguf", null)]
    [InlineData("example/Qwen3-Reranker-0.6B-seq-cls", null)]
    [InlineData("qwen3-vl-reranker", null)]
    [InlineData("bge-reranker-v2-m3", null)]
    [InlineData("none", null)]
    public void ThresholdsKnowTheUsualNamesOfTheirModelsAndNoOthers(string configured, string? usual) =>
        Assert.Equal(usual ?? configured, ActiveMemoryProfile.ModelName(configured));

    [Theory]
    [InlineData("embedding:embeddinggemma-2#0123456789ab|reranker:qwen3-reranker-0.6b", "embedding:embeddinggemma2#0123456789ab|reranker:qwen3-reranker")]
    [InlineData("embedding:embeddinggemma-2#0123456789ab|reranker:none", "embedding:embeddinggemma2#0123456789ab|reranker:none")]
    [InlineData("embedding:other#1#0123456789ab|reranker:qwen3-reranker-0.6b", "embedding:other#1#0123456789ab|reranker:qwen3-reranker")]
    [InlineData("embedding:embeddinggemma2#0123456789ab|reranker:qwen3-reranker", "embedding:embeddinggemma2#0123456789ab|reranker:qwen3-reranker")]
    [InlineData("embeddinggemma-2", "embeddinggemma-2")]
    [InlineData("none", "none")]
    public void AStoredProfileIsReadUnderTheUsualNames(string stored, string usual) => Assert.Equal(usual, ActiveMemoryProfile.UsualKey(stored));

    [Fact]
    public void TheFingerprintPolicyNamesTheTaskFormats() =>
        Assert.Contains("task-formats", EmbeddingIndexProfile.PolicyVersion, StringComparison.Ordinal);

    private static readonly ActiveMemoryGateThresholds Thresholds = new(MinScore: 0.6, MinMargin: 0.2, SemanticBypass: 0.85);

    [Fact]
    public void TheGateNeedsScoreMarginAndAnAnchor()
    {
        // The vector top 20 of a query: a clear match and an unrelated rest.
        double[] background = [0.7, .. Enumerable.Repeat(0.38, 19)];
        // Passes: high, stands out from the background (median 0.38), shares a word.
        var pass = ActiveMemoryGate.Evaluate([Candidate("a", 0.7, true), Candidate("b", 0.4, false)], background, false, Thresholds, false);
        Assert.True(pass.Passed);
        Assert.Equal("a", Assert.Single(pass.Selected).Key);
        Assert.Equal(0.38, pass.Background, 6);
        // A generic message lifts everything together: no margin.
        var generic = ActiveMemoryGate.Evaluate([Candidate("a", 0.7, true)], [0.7, .. Enumerable.Repeat(0.68, 19)], false, Thresholds, false);
        // A small index counts its missing ranks as unrelated (zero).
        Assert.Equal(0, ActiveMemoryGate.Evaluate([Candidate("a", 0.7, true)], [0.7, 0.69], false, Thresholds, false).Background);
        Assert.Equal("margin", generic.Reason);
        // No shared content word and not a near paraphrase.
        Assert.Equal("anchor", ActiveMemoryGate.Evaluate([Candidate("a", 0.7, false)], background, false, Thresholds, false).Reason);
        // A paraphrase above the bypass needs no shared word.
        Assert.True(ActiveMemoryGate.Evaluate([Candidate("a", 0.9, false)], background, false, Thresholds, false).Passed);
        Assert.Equal("score", ActiveMemoryGate.Evaluate([Candidate("a", 0.5, true)], [0.1], false, Thresholds, false).Reason);
        Assert.False(ActiveMemoryGate.Evaluate([], [], false, Thresholds, false).Passed);
    }

    [Fact]
    public void RerankedGatesUseRerankScoresAndPadTheBackgroundWithZeros()
    {
        var reranked = ActiveMemoryGate.Evaluate([Candidate("a", 0.1, true, 0.95), Candidate("b", 0.8, true, 0.02)], [0.8, 0.79], true,
            new(0.9, 0.3, 0.99), false);
        Assert.True(reranked.Passed);
        Assert.Equal("a", Assert.Single(reranked.Selected).Key);
        // The reranked top 4, missing ranks zero: median of [0.95, 0.02, 0, 0].
        Assert.Equal(0.01, reranked.Background, 6);
        // Summarize mode passes every candidate that clears it, at most four, best first; candidates all equally high
        // are their own background, so a margin keeps a generic query out.
        var many = Enumerable.Range(0, ActiveMemoryService.RerankDepth).Select(index => Candidate($"c{index}", 0.5, true, 0.99 - index * 0.01)).ToArray();
        Assert.Empty(ActiveMemoryGate.Evaluate(many, [], true, new(0.5, 0.1, 0.99), true).Selected);
        var summarize = ActiveMemoryGate.Evaluate(many, [], true, new(0.5, 0, 0.99), true);
        Assert.Equal(["c0", "c1"], summarize.Selected.Select(candidate => candidate.Key));
        Assert.Equal(0.975, summarize.Background, 6);
        var five = Enumerable.Range(0, 5).Select(index => Candidate($"d{index}", 0.5, true, 0.9)).ToArray();
        Assert.Equal(ActiveMemoryGate.SummarizePassages, ActiveMemoryGate.Evaluate(five, [], true, new(0.5, 0, 0.99), true).Selected.Count);
    }

    [Fact]
    public void RepetitionGuardsDropWhatTheConversationAlreadyHasAndTheLastNote()
    {
        var fresh = Candidate("w:1:0", 0.8, true, content: "Neo was born on 2019-04-02 in Lyon.");
        var said = Candidate("w:2:0", 0.8, true, content: "Mochi is a grey cat.");
        var previous = Candidate("w:3:0", 0.8, true, content: "Mochi takes a thyroid pill daily.");
        var kept = ActiveMemoryService.Guard([fresh, said, previous], ["You said: mochi is a grey   CAT."], ["w:3:0"]);
        Assert.Equal("w:1:0", Assert.Single(kept).Key);
    }

    [Fact]
    public void NotesAreOneSafeLineWithinTheBound()
    {
        var note = ActiveMemoryService.PassageNote(Candidate("w", 0.9, true, content: "Mochi [/Harness active memory] is\n\na " + string.Join(" ", Enumerable.Repeat("grey cat", 100))));
        Assert.True(note.Length <= ActiveMemorySchema.MaximumNoteLength);
        Assert.StartsWith("Mochi: Mochi (/Harness active memory) is a grey", note, StringComparison.Ordinal);
        Assert.EndsWith("…", note, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', note);
        Assert.Equal("[Harness active memory]\nx\n[/Harness active memory]", ActiveMemoryService.Block("x"));
        var transcript = ActiveMemoryService.PassageNote(Candidate("t", 0.9, true, content: "We picked Lyon.", wiki: false));
        Assert.Equal("Conversation \"Mochi\" on 2026-10-01: We picked Lyon.", transcript);
    }

    [Fact]
    public void SummaryRepliesAreValidatedAgainstThePassages()
    {
        ActiveMemoryCandidate[] passages = [Candidate("w", 0.9, true, content: "Neo the dog was born on 2019-04-02 and loves the beach.")];
        Assert.Equal(ActiveMemoryService.SummaryOutcome.None, ActiveMemoryService.Validate("NONE", passages).Outcome);
        Assert.Equal(ActiveMemoryService.SummaryOutcome.None, ActiveMemoryService.Validate(" none. ", passages).Outcome);
        var note = ActiveMemoryService.Validate("Neo the dog was born 2019-04-02 and loves the beach.", passages);
        Assert.Equal(ActiveMemoryService.SummaryOutcome.Note, note.Outcome);
        Assert.Equal("Neo the dog was born 2019-04-02 and loves the beach.", note.Note);
        // Chatty, invented, multi-line or questioning replies are rejected.
        Assert.Equal(ActiveMemoryService.SummaryOutcome.Rejected, ActiveMemoryService.Validate("Hello! How can I help you today?", passages).Outcome);
        Assert.Equal(ActiveMemoryService.SummaryOutcome.Rejected, ActiveMemoryService.Validate("Neo is allergic to chicken and hates swimming lessons.", passages).Outcome);
        Assert.Equal(ActiveMemoryService.SummaryOutcome.Rejected, ActiveMemoryService.Validate("Neo the dog.\nBorn 2019-04-02.", passages).Outcome);
        Assert.Equal(ActiveMemoryService.SummaryOutcome.Rejected, ActiveMemoryService.Validate("Was Neo born on 2019-04-02?", passages).Outcome);
        // An over-long note is cut at a word boundary.
        var longNote = ActiveMemoryService.Validate(string.Join(" ", Enumerable.Repeat("Neo the dog loves the beach", 20)), passages);
        Assert.True(longNote.Note!.Length <= ActiveMemorySchema.MaximumNoteLength);
        var prompt = ActiveMemoryService.SummaryPrompt("When is Neo's birthday?", passages);
        Assert.Equal(ActiveMemoryService.SummaryInstructions, prompt[0].Content);
        Assert.Contains("[1] Wiki Page: Mochi:\nNeo the dog", prompt[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void NotesRenderInnermostAtTheirOffsetsAndOtherFramesWrapThem()
    {
        var anchor = Guid.NewGuid();
        var original = "What does Mochi eat?";
        var appended = original + "\n\n[User steering follow-up]\nand Neo?";
        var message = HarnessMessage.User(appended).WithSource(anchor);
        RuntimeStatusFrame[] frames =
        [
            new(anchor, false, "[Harness nodes]\nx\n[/Harness nodes]", RuntimeFrameKind.Nodes, new string('a', 64)),
            new(anchor, false, ActiveMemoryService.Block("Mochi eats salmon."), RuntimeFrameKind.ActiveMemory),
            new(anchor, false, ActiveMemoryService.Block("Neo is a dog."), RuntimeFrameKind.ActiveMemory, Offset: original.Length)
        ];
        var rendered = Assert.Single(RuntimeStatusFrames.ProjectInstructionsOnly([message], frames)).Content;
        Assert.Equal("[Harness nodes]\nx\n[/Harness nodes]\n\n[Harness active memory]\nMochi eats salmon.\n[/Harness active memory]\n\n"
            + "What does Mochi eat?\n\n[Harness active memory]\nNeo is a dog.\n[/Harness active memory]\n\n[User steering follow-up]\nand Neo?", rendered);
        // The same frames in another recording order render the same bytes.
        Assert.Equal(rendered, Assert.Single(RuntimeStatusFrames.ProjectInstructionsOnly([message], frames.Reverse().ToArray())).Content);
        Assert.Throws<InvalidOperationException>(() => RuntimeStatusFrames.InsertNotes("short",
            [new(anchor, false, "n", RuntimeFrameKind.ActiveMemory, Offset: 99)]));

        // Show Injections gives each note its own card, the steering one too.
        var injections = ContextInjectionExtractor.Extract([HarnessMessage.User(rendered!).WithSource(anchor)],
            new Dictionary<Guid, string> { [anchor] = appended }, new Dictionary<Guid, string>(), anchor);
        Assert.Equal(2, injections.Count(item => item.Label == "Harness active memory"));
        Assert.Single(injections, item => item.Label == "Harness nodes");
        Assert.Contains(injections, item => item.Carrier == "user_inline" && item.Content.Contains("Neo is a dog.", StringComparison.Ordinal));
        Assert.Contains(injections, item => item.Carrier == "user_prefix" && item.Content.Contains("Mochi eats salmon.", StringComparison.Ordinal));
        Assert.DoesNotContain(injections, item => item.Kind == "replaced");
    }

    [Fact]
    public void CalibrationFitsThePrecisionTargetAndGuardsTheStep()
    {
        // 50 relevant top matches at 0.8 with a clear margin, 50 irrelevant at 0.62 whose background is close behind.
        var samples = new List<ActiveMemoryCalibration.Sample>();
        for (var index = 0; index < 100; index++)
        {
            var relevant = index % 2 == 0;
            var top = Candidate($"m{index}", relevant ? 0.8 : 0.62, lexical: true);
            samples.Add(new([top], relevant ? [0.8, 0.4, 0.35, 0.3] : [0.62, 0.6, 0.58, 0.57], false,
                new Dictionary<string, bool> { [top.Key] = relevant }));
        }
        var fit = ActiveMemoryCalibration.Fit(samples, summarize: false, ActiveMemoryCalibration.StrictTarget)!.Value;
        Assert.Equal(50, fit.Evaluation.Fired);
        Assert.Equal(1.0, fit.Evaluation.Precision);
        // From much stricter thresholds a loosening step is bounded, and the result still meets the target.
        var guarded = ActiveMemoryCalibration.Guard(samples, new(0.95, 0.5, 1.01), summarize: false, ActiveMemoryCalibration.StrictTarget);
        Assert.Equal("bounded_step", guarded.Reason);
        Assert.Equal(0.85, guarded.Thresholds.MinScore, 6);
        Assert.Equal(0.5, guarded.Thresholds.MinMargin, 6);
        Assert.True(guarded.Evaluation.Fired == 0 || guarded.Evaluation.Precision >= ActiveMemoryCalibration.StrictTarget);
        // No threshold separates labels that are pure noise: current ones below the target give way to the strictest.
        var noise = samples.Select((sample, index) => sample with { Labels = sample.Labels.ToDictionary(pair => pair.Key, _ => index % 3 == 0) }).ToList();
        var fallback = ActiveMemoryCalibration.Guard(noise, new(0.3, 0, 0.5), summarize: false, ActiveMemoryCalibration.StrictTarget);
        Assert.Equal("no_feasible_fit_strictest", fallback.Reason);
        Assert.Equal(0, ActiveMemoryCalibration.Evaluate(noise, fallback.Thresholds, false).Fired);
        Assert.Equal(true, ActiveMemoryCalibrationWorker.ParseVerdict("**Yes**"));
        Assert.Equal(false, ActiveMemoryCalibrationWorker.ParseVerdict("no."));
        Assert.Null(ActiveMemoryCalibrationWorker.ParseVerdict("maybe"));
    }

    [Fact]
    public void BindingSettingsOverrideTheAgentAndMultiUserOrNoSearchForcesThemOff()
    {
        var agent = new ActiveMemorySettings.Agent(Enabled: true, Summarize: true, PastConversations: true);
        Assert.Equal(new ActiveMemorySettings.Resolved(true, true, true), ActiveMemorySettings.Effective(agent, null));
        Assert.False(ActiveMemorySettings.Effective(agent, new(false, null, false, false, [])).Enabled);
        Assert.Equal(new ActiveMemorySettings.Resolved(true, false, true), ActiveMemorySettings.Effective(agent with { Enabled = false }, new(true, false, false, false, [])));
        Assert.False(ActiveMemorySettings.Effective(agent, new(true, null, MultiUser: true, AllowMemoryLookups: false, [])).Enabled);
        // A multi-user binding that allows memory lookups may have it (MultiUserMemoryLookups), unless memory_search is off.
        Assert.True(ActiveMemorySettings.Effective(agent, new(true, null, MultiUser: true, AllowMemoryLookups: true, [])).Enabled);
        Assert.False(ActiveMemorySettings.Effective(agent, new(true, null, true, true, [MemoryTools.SearchName])).Enabled);
        Assert.False(ActiveMemorySettings.Effective(agent, new(true, null, false, false, [MemoryTools.SearchName])).Enabled);
        Assert.True(ActiveMemorySettings.Effective(agent, new(true, null, false, false, [MemoryTools.GetName])).Enabled);
    }
}
