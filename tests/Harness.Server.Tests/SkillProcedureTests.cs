using Xunit;

namespace Harness.Server.Tests;

// The shared procedure matcher (SkillProcedure): steps from calls, signatures from a skill and its source calls, and the
// matches that drive just-in-time and error-triggered delivery and the post-run pass.
public sealed class SkillProcedureTests
{
    private static readonly SkillDocument Measure = new("Measure DOM element bounds via playwright_inspect",
        "Read element sizes with getBoundingClientRect.", "You need an element's size or position on the page.",
        [], ["Open the page with playwright_page open.", "Run getBoundingClientRect through playwright_inspect evaluate.",
            "Read the JSON result with getComputedStyle values."],
        ["A missing selector returns null: a TypeError names getBoundingClientRect."], ["Compare the widths."], []);

    private static SkillToolStep Call(string tool, string arguments, string status = "succeeded", string? error = null) =>
        SkillProcedure.Step(tool, arguments, null, status, error);

    private static readonly SkillToolStep[] Sources =
    [
        Call("playwright_page", """{"action":"open","url":"http://localhost:8080/index.html"}"""),
        Call("playwright_inspect", """{"action":"evaluate","code":"document.querySelector('#bar').getBoundingClientRect().width"}"""),
        Call("playwright_inspect", """{"action":"evaluate","code":"getComputedStyle(document.body).width"}""", "execution_failed",
            "TypeError: Cannot read properties of null (reading 'getBoundingClientRect')"),
    ];

    private static SkillTermWeights Weights()
    {
        var weights = new SkillTermWeights();
        foreach (var step in Sources) weights.Add(step);
        for (var index = 0; index < 50; index++) weights.Add(Call("exec", $$"""{"command":"cd /work && python3 build.py --n {{index}}"}"""));
        return weights;
    }

    [Fact]
    public void StepsNameTheirToolActionProgramAndFailure()
    {
        var shell = SkillProcedure.Step("exec", """{"command":"cd /w && sed -n '1,9p' src/app.js | grep -n xpNeed"}""", null, "succeeded");
        Assert.Equal("exec:sed", shell.Core);
        Assert.Contains("p:grep", shell.Features);
        Assert.Contains("x:js", shell.Features);
        Assert.Contains("xpneed", shell.Identifiers);
        Assert.False(shell.Failed);
        var page = SkillProcedure.Step("playwright_page", """{"action":"network"}""", null,
            result: """{"status":"malformed_arguments","error":"network requires state"}""");
        Assert.Equal("playwright_page:network", page.Core);
        Assert.True(page.Failed);
        Assert.Contains("requires", page.ErrorTerms);
        Assert.Equal("file_edit:.ts", SkillProcedure.Step("file_edit", """{"path":"src/game.ts","old_text":"a"}""", null, "succeeded").Core);
        // Skill bookkeeping performs no procedure: neither a lookup nor a request to save one is a step.
        Assert.True(SkillProcedure.IsBookkeeping(SkillLookupTool.Name));
        Assert.True(SkillProcedure.IsBookkeeping(SkillSaveTool.Name));
    }

    [Fact]
    public void SignatureComesFromTheSourceCallsAndTheSkillsOwnWords()
    {
        var signature = SkillProcedure.Derive(Measure, Sources, Weights(), ["playwright_page", "playwright_inspect", "exec"]);
        Assert.Equal(["playwright_page:open", "playwright_inspect:evaluate"], signature.Steps.Select(step => step.Core));
        Assert.Contains(signature.Keywords, term => term.Term == "getboundingclientrect");
        Assert.Contains(signature.Keywords, term => term.Term == "getcomputedstyle");
        Assert.DoesNotContain(signature.Keywords, term => term.Term == "playwright_inspect");
        Assert.Contains(signature.ErrorTerms, term => term.Term == "typeerror");
        // A skill written by the owner has no source calls: the tools its text names, in order, and its code spans.
        var written = SkillProcedure.Derive(Measure with { Procedure = ["Run `getBoundingClientRect()` with playwright_inspect.", "Check with exec."] },
            [], Weights(), ["exec", "playwright_inspect"]);
        Assert.Equal(["playwright_inspect", "exec"], written.Steps.Select(step => step.Core));
        Assert.Contains(written.Keywords, term => term.Term == "getboundingclientrect");
    }

    [Fact]
    public void MatchFindsTheProcedureAmongUnrelatedWorkAndNotInOtherWork()
    {
        var signature = SkillProcedure.Derive(Measure, Sources, Weights(), ["playwright_page", "playwright_inspect"]);
        var unrelated = Enumerable.Range(0, 40).Select(index => Call("exec", $$"""{"command":"python3 build.py {{index}}"}""")).ToList();
        var performed = unrelated.Take(20).Concat(Sources.Take(2)).Concat(unrelated.Skip(20)).ToList();
        var match = SkillProcedure.Match(signature, performed);
        Assert.True(match.Score >= SkillProcedure.Confirmed, $"score {match.Score}");
        Assert.Equal(20, match.Start);
        Assert.True(SkillProcedure.Match(signature, unrelated).Score < SkillProcedure.Candidate);
        // The same tools doing something else: steps match, the procedure's words do not.
        var other = new[] { Call("playwright_page", """{"action":"open","url":"http://x"}"""), Call("playwright_inspect", """{"action":"evaluate","code":"document.title"}""") };
        Assert.True(SkillProcedure.Match(signature, other).Score < SkillProcedure.Confirmed);
        // A thin signature (fewer than MinimumConfirmedTerms steps and keywords) never confirms by itself.
        Assert.False(SkillProcedure.ConfirmedMatch(signature with { Keywords = signature.Keywords.Take(1).ToArray() }, match with { Score = 1 }));
        Assert.Equal(SkillProcedureMatch.None, SkillProcedure.Match(new SkillSignature(1, [], [], []), performed));
    }

    [Fact]
    public void JustInTimeFiresWhenThePrefixStartsAndNotOnceTheProcedureIsDone()
    {
        var weights = Weights();
        var three = new SkillSignature(1, [new("playwright_page:open", 2), new("playwright_inspect:evaluate", 2), new("exec:python3", 1)],
            [new("getboundingclientrect", 3)], []);
        var started = new List<SkillToolStep> { Call("exec", """{"command":"ls"}"""), Sources[0], Sources[1] };
        Assert.True(SkillProcedure.PrefixStarted(three, started));
        Assert.False(SkillProcedure.PrefixStarted(three, started.Take(2).ToList()), "one step of three is not a prefix");
        started.Add(Call("exec", """{"command":"python3 check.py"}"""));
        Assert.False(SkillProcedure.PrefixStarted(three, started), "a completed procedure needs no delivery");
        var withoutWords = new List<SkillToolStep> { Call("playwright_page", """{"action":"open","url":"http://x"}"""), Call("playwright_inspect", """{"action":"evaluate","code":"1"}""") };
        Assert.False(SkillProcedure.PrefixStarted(three, withoutWords), "the window must name one of its keywords");
        var wordOnOtherCall = new List<SkillToolStep>(withoutWords) { Call("exec", """{"command":"grep -rn getBoundingClientRect src"}""") };
        Assert.False(SkillProcedure.PrefixStarted(three, wordOnOtherCall), "the keyword must be named by a call performing a step");
        GC.KeepAlive(weights);
    }

    [Fact]
    public void RecentScoresOnlyTheLatestWindowOfCalls()
    {
        var three = new SkillSignature(1, [new("playwright_page:open", 1), new("playwright_inspect:evaluate", 1), new("exec:python3", 1)],
            [new("getboundingclientrect", 1)], []);
        var unrelated = Enumerable.Range(0, 20).Select(index => Call("exec", $$"""{"command":"ls {{index}}"}""")).ToList();
        Assert.Equal(0.75, SkillProcedure.Recent(three, [.. unrelated, Sources[0], Sources[1]]), 3);
        // Performed long ago, outside the latest window (nine calls for three steps): no longer the current work.
        Assert.Equal(0, SkillProcedure.Recent(three, [Sources[0], Sources[1], .. unrelated]));
        Assert.Equal(0, SkillProcedure.Recent(three, []));
    }

    [Fact]
    public void RunStepsReuseParsedCallsWhileTheSameMessagesRemain()
    {
        var call = new HarnessToolCall("a", "exec", """{"command":"ls"}""");
        var result = HarnessMessage.ToolResult("a", """{"status":"succeeded"}""");
        var messages = new List<HarnessMessage> { HarnessMessage.User("list"), HarnessMessage.Assistant(null, [call]), result };
        var cache = new List<SkillContextSession.RunStep>();
        var first = SkillContextSession.RunSteps(messages, cache);
        var second = SkillContextSession.RunSteps([.. messages, HarnessMessage.Assistant(null, [new HarnessToolCall("b", "exec", """{"command":"node a.js"}""")]),
            HarnessMessage.ToolResult("b", """{"status":"failed"}""")], cache);
        Assert.Same(first[0], second[0]);
        Assert.Equal(["exec:ls", "exec:node"], second.Select(step => step.Core));
        // A rewritten transcript (another result object at the same position) is parsed again, and the cache follows it.
        var rewritten = SkillContextSession.RunSteps([HarnessMessage.User("list"), HarnessMessage.Assistant(null, [call]),
            HarnessMessage.ToolResult("a", """{"status":"failed"}""")], cache);
        Assert.True(rewritten[0].Failed);
        Assert.Single(cache);
    }

    [Fact]
    public void ErrorTriggerNeedsTheSkillsErrorWordsOnAToolItUses()
    {
        var signature = SkillProcedure.Derive(Measure, Sources, Weights(), ["playwright_page", "playwright_inspect"]);
        Assert.True(SkillProcedure.ErrorMatches(signature, Sources[2]));
        Assert.False(SkillProcedure.ErrorMatches(signature, Sources[1]), "a call that succeeded");
        Assert.False(SkillProcedure.ErrorMatches(signature, Call("exec", """{"command":"node a.js"}""", "failed",
            "TypeError: Cannot read properties of null (reading 'getBoundingClientRect')")), "a tool the procedure does not use");
        Assert.False(SkillProcedure.ErrorMatches(signature, Call("playwright_inspect", """{"action":"evaluate","code":"x"}""", "execution_failed", "timeout")));
    }

    [Fact]
    public void RunStepsReadTheCurrentRunsCompletedCallsOnly()
    {
        var messages = new List<HarnessMessage>
        {
            HarnessMessage.User("earlier"),
            HarnessMessage.Assistant(null, [new HarnessToolCall("a", "exec", """{"command":"ls"}""")]),
            HarnessMessage.ToolResult("a", """{"status":"succeeded"}"""),
            HarnessMessage.User("measure the bar"),
            HarnessMessage.Assistant(null, [new HarnessToolCall("b", "playwright_page", """{"action":"open","url":"http://x"}"""),
                new HarnessToolCall("c", SkillLookupTool.Name, "{}"), new HarnessToolCall("d", "exec", """{"command":"node fail.js"}""")]),
            HarnessMessage.ToolResult("b", """{"status":"succeeded"}"""),
            HarnessMessage.ToolResult("c", """{"status":"ok","skills":[]}"""),
            HarnessMessage.ToolResult("d", """{"status":"failed","exit_code":1}"""),
        };
        var steps = SkillContextSession.RunSteps(messages);
        Assert.Equal(["playwright_page:open", "exec:node"], steps.Select(step => step.Core));
        Assert.True(steps[1].Failed);
    }

    [Fact]
    public void DuplicatesAreSignaturesThatMostlyCoincide()
    {
        var first = new SkillSignature(1, [new("playwright_inspect:evaluate", 1)], [new("getboundingclientrect", 1), new("width", 1)], []);
        var near = new SkillSignature(1, [new("playwright_inspect:evaluate", 1)], [new("getboundingclientrect", 1), new("height", 1)], []);
        var other = new SkillSignature(1, [new("exec:python3", 1)], [new("heredoc", 1)], []);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var pairs = SkillMatchPass.Duplicates([(a, first), (b, near), (c, other)]).ToArray();
        Assert.Equal(0.5, SkillMatchPass.Similarity(first, near));
        Assert.Empty(pairs);
        Assert.Single(SkillMatchPass.Duplicates([(a, first), (b, first with { ErrorTerms = [] })]));
    }
}
