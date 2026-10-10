using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ContextToolsTests
{
    [Fact]
    public void DefinitionsExposeOnlyTheTwoMinimalInputs()
    {
        Assert.Equal(ContextTools.StatusName, ContextTools.StatusToolDefinition.Name);
        Assert.Equal(ContextTools.CompactName, ContextTools.CompactToolDefinition.Name);
        Assert.True(ContextTools.IsKnown(ContextTools.StatusName));
        Assert.True(ContextTools.IsKnown(ContextTools.CompactName));
        Assert.False(ContextTools.IsKnown("context_reset"));
        Assert.Contains("not a deadline", ContextTools.StatusToolDefinition.Description);
        Assert.Contains("Deferred", ContextTools.CompactToolDefinition.Description);
    }

    [Fact]
    public void StatusAcceptsOnlyAnEmptyObject()
    {
        Assert.True(ContextTools.TryParseStatusArguments("{}", out var error), error);
        Assert.True(ContextTools.TryParseStatusArguments(" { } ", out error), error);
        Assert.False(ContextTools.TryParseStatusArguments("{\"hint\":\"x\"}", out error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("0")]
    [InlineData("\"text\"")]
    [InlineData("")]
    [InlineData("{]")]
    [InlineData("{/*comment*/}")]
    [InlineData("{\"hint\":\"x\",}")]
    [InlineData("{\"\\uD800\":\"x\"}")]
    public void BothToolsRejectNonObjectOrMalformedJson(string json)
    {
        Assert.False(ContextTools.TryParseStatusArguments(json, out var statusError));
        Assert.NotNull(statusError);
        Assert.False(ContextTools.TryParseCompactArguments(json, out var args, out var compactError));
        Assert.Null(args);
        Assert.NotNull(compactError);
    }

    [Fact]
    public void CompactAllowsOmittedHintOrTrimsAPreservationHint()
    {
        Assert.True(ContextTools.TryParseCompactArguments("{}", out var omitted, out var error), error);
        Assert.Null(omitted!.Hint);
        Assert.True(ContextTools.TryParseCompactArguments(
            "{\"hint\":\"  Preserve exact migration ID.  \"}", out var args, out error), error);
        Assert.Equal("Preserve exact migration ID.", args!.Hint);
    }

    // Production calls sent an empty hint four times and were rejected. A blank hint
    // carries no preservation priority, which is exactly the omitted-hint request.
    [Theory]
    [InlineData("{\"hint\":null}")]
    [InlineData("{\"hint\":\"\"}")]
    [InlineData("{\"hint\":\" \\n\\t\"}")]
    public void CompactTreatsABlankHintAsOmittedAndReportsIt(string json)
    {
        Assert.True(ContextTools.TryParseCompactArguments(json, out var args, out var error), error);
        Assert.Null(args!.Hint);
        Assert.Contains("omit hint", args.Note, StringComparison.Ordinal);
        Assert.True(ContextTools.TryParseCompactArguments("{}", out args, out _));
        Assert.Null(args!.Note);
    }

    [Theory]
    [InlineData("{\"hint\":true}")]
    [InlineData("{\"hint\":1}")]
    [InlineData("{\"hint\":[]}")]
    [InlineData("{\"hint\":{}}")]
    [InlineData("{\"hint\":\"a\",\"hint\":\"b\"}")]
    [InlineData("{\"hint\":\"a\",\"h\\u0069nt\":\"b\"}")]
    [InlineData("{\"force\":true}")]
    [InlineData("{\"Hint\":\"a\"}")]
    [InlineData("{\"hint\":\"\\uD800\"}")]
    public void CompactRejectsInvalidHintsAndProperties(string json)
    {
        Assert.False(ContextTools.TryParseCompactArguments(json, out var args, out var error));
        Assert.Null(args);
        Assert.NotNull(error);
    }

    [Fact]
    public void HintBoundsApplyAfterJsonDecodingWithoutSilentTruncation()
    {
        var maximum = new string('a', ContextTools.MaxHintCharacters);
        Assert.True(ContextTools.TryParseCompactArguments(
            JsonSerializer.Serialize(new { hint = maximum }), out var args, out var error), error);
        Assert.Equal(maximum, args!.Hint);
        Assert.True(ContextTools.TryParseCompactArguments(
            "{\"hint\":\"" + string.Concat(Enumerable.Repeat("\\u0061", ContextTools.MaxHintCharacters)) + "\"}",
            out args, out error), error);
        Assert.Equal(maximum, args!.Hint);
        Assert.False(ContextTools.TryParseCompactArguments(
            JsonSerializer.Serialize(new { hint = maximum + "a" }), out args, out error));
        Assert.Null(args);
        Assert.Contains("1024", error);
        Assert.False(ContextTools.TryParseCompactArguments(
            new string(' ', 20_000) + "{}", out _, out _));
        Assert.False(ContextTools.TryParseStatusArguments(
            new string(' ', 20_000) + "{}", out _));
    }

    [Fact]
    public void HintBoundsCountUnicodeScalarsIncludingEscapedSurrogatePairs()
    {
        var maximum = string.Concat(Enumerable.Repeat("\U0001F680", ContextTools.MaxHintCharacters));
        Assert.True(ContextTools.TryParseCompactArguments(
            JsonSerializer.Serialize(new { hint = maximum }), out var args, out var error), error);
        Assert.Equal(maximum, args!.Hint);
        ProviderCompactionService.ValidateCompactionHint(maximum);
        Assert.False(ContextTools.TryParseCompactArguments(
            JsonSerializer.Serialize(new { hint = maximum + "a" }), out _, out _));
        Assert.Throws<ArgumentException>(() => ProviderCompactionService.ValidateCompactionHint(maximum + "a"));
    }

    [Fact]
    public void TokenStatusReportsAdmittedSnapshotRatherThanCumulativeOrLiveUsage()
    {
        var run = Guid.NewGuid();
        var measuredAt = DateTimeOffset.Parse("2026-09-05T00:00:00Z");
        var measurement = new ContextRequestMeasurement(3, measuredAt, 700, 1_001, "tokens", 100, true);
        var service = new ContextStatusService(new(70));
        var result = service.Create(run, null, [Message(run)], [], measurement);

        Assert.Equal("last_admitted_request", result.MeasurementScope);
        Assert.Same(measurement, result.Measurement);
        Assert.Equal(1_001, result.ModelCapacityTokens);
        Assert.Equal(701, result.AutomaticTriggerUsage);
        Assert.Equal(100, result.ReservedResponseHeadroomTokens);
        Assert.Equal(0, result.OlderHistoryCandidateGroups);
        Assert.Contains("no_older_history_candidates", result.CompactionAvailability);
        Assert.False(result.ActiveRunProtected);
        Assert.Contains("not the context limit or a deadline", result.Guidance);
        Assert.Contains("tool definitions and injected metadata", result.Guidance);
        Assert.Contains("cached tokens still occupy context", result.Guidance);
        Assert.Contains("between completed model/tool iterations", result.Guidance);
        Assert.Contains("current task, pending tools, latest iteration and recent suffix", result.Guidance);
        using var json = JsonDocument.Parse(ContextTools.SerializeStatus(result));
        Assert.Equal(700, json.RootElement.GetProperty("measurement").GetProperty("prompt_usage").GetInt64());
        Assert.False(json.RootElement.TryGetProperty("live_usage", out _));
    }

    [Fact]
    public void NativeBytePressureNeverBecomesFictionalModelTokens()
    {
        var run = Guid.NewGuid();
        var service = new ContextStatusService(new(70));
        var result = service.Create(run, null, [Message(run)], [],
            new(1, DateTimeOffset.UtcNow, 600, 1_000, "utf8_bytes", null, true), true);

        Assert.Null(result.ModelCapacityTokens);
        Assert.Null(result.ReservedResponseHeadroomTokens);
        Assert.Null(result.AutomaticTriggerUsage);
        Assert.Equal("utf8_bytes", result.Measurement!.UsageUnit);
        Assert.Contains("not model token occupancy", result.Guidance);
        var unknown = service.Create(run, null, [Message(run)], [], null, true);
        Assert.Null(unknown.Measurement);
        Assert.Null(unknown.AutomaticTriggerUsage);
        Assert.Null(unknown.ModelCapacityTokens);
        Assert.Equal("unavailable", unknown.MeasurementScope);
    }

    [Fact]
    public void NativeProviderOccupancyRetainsItsReportedScopeAndUnits()
    {
        var run = Guid.NewGuid();
        var measurement = new ContextRequestMeasurement(4, DateTimeOffset.UtcNow,
            800, 1_000, "tokens", null, false, IsProviderReported: true);
        var result = new ContextStatusService(new(70)).Create(run, null,
            [Message(run)], [], measurement, nativeContinuation: true);
        Assert.Same(measurement, result.Measurement);
        Assert.Equal("last_provider_report", result.MeasurementScope);
        Assert.Equal(1_000, result.ModelCapacityTokens);
        Assert.Null(result.AutomaticTriggerUsage);
        Assert.Null(result.ReservedResponseHeadroomTokens);
        Assert.Contains("latest provider report when available", result.Guidance);
        Assert.Contains("native provider owns automatic compaction", result.Guidance);
        Assert.Contains("for status only", result.Guidance);
        Assert.Contains("does not interrupt arbitrary native callbacks", result.Guidance);
        Assert.Contains("not model token occupancy", result.Guidance);
    }

    [Fact]
    public void CompletedActiveIterationsBecomeCandidatesWithoutCountingTheLatestBatch()
    {
        var run = Guid.NewGuid();
        var first = Tool(run, false);
        var second = Tool(run, false) with { RunSequence = 2 };
        var sibling = Tool(run, false) with { RunSequence = 3, TurnGroupId = second.TurnGroupId };
        var service = new ContextStatusService(new());
        var result = service.Create(run, null, [Message(run)], [first, second, sibling], null);
        Assert.Equal(1, result.OlderHistoryCandidateGroups);
        Assert.False(result.ActiveRunProtected);
        Assert.Equal(ConversationCompactionProjection.ProviderTurnKind, result.RetainedHistoryBeginsAt!.Kind);
        Assert.Equal(first.TurnGroupId, result.RetainedHistoryBeginsAt.SourceId);
        Assert.Contains("require planning", result.CompactionAvailability);
        var latestOnly = service.Create(run, null, [Message(run)], [second, sibling], null);
        Assert.Equal(0, latestOnly.OlderHistoryCandidateGroups);
        Assert.Contains("latest iteration remain protected", latestOnly.CompactionAvailability);
    }

    [Fact]
    public void HistoryBoundaryAndToolSummariesAreIndependentOfTheTrigger()
    {
        var oldRun = Guid.NewGuid();
        var activeRun = Guid.NewGuid();
        var cutoff = Guid.NewGuid();
        var receipt = new ConversationCompactionReceipt(8_000, 3_000, 10_000, 1_000, "tokens");
        var compaction = new ActiveConversationCompaction(Guid.NewGuid(), "run", cutoff, "archive", "recent", receipt);
        var old = Message(oldRun) with { CreatedAt = DateTime.UnixEpoch };
        var active = Message(activeRun) with { CreatedAt = DateTime.UnixEpoch.AddMinutes(1) };
        var tools = new[] { Tool(oldRun, true), Tool(oldRun, false), Tool(activeRun, true) };
        var result = new ContextStatusService(new()).Create(
            activeRun, compaction, [old, active], tools, null);

        Assert.Equal(compaction.Id, result.WholeConversationSummary!.CompactionId);
        Assert.Equal(cutoff, result.WholeConversationSummary.SummarizedThrough.SourceId);
        Assert.Same(receipt, result.WholeConversationSummary.Receipt);
        Assert.Contains("excluding_receipt_text", result.WholeConversationSummary.ReceiptMeasurementScope);
        Assert.Equal(oldRun, result.RetainedHistoryBeginsAt!.SourceId);
        Assert.Equal(2, result.SummarizedRetainedToolExchanges);
        Assert.Equal(1, result.OlderHistoryCandidateGroups);
        Assert.Contains("require planning", result.CompactionAvailability);
        Assert.Contains("not necessarily all verbatim", result.Guidance);
    }

    [Fact]
    public void EmptyHistoryHasNoInventedBoundary()
    {
        var result = new ContextStatusService(new()).Create(Guid.NewGuid(), null, [], [], null);
        Assert.Null(result.RetainedHistoryBeginsAt);
        Assert.Null(result.WholeConversationSummary);
        Assert.Equal(0, result.OlderHistoryCandidateGroups);
    }

    [Fact]
    public void StatusIdentifiesTheEffectiveModelWithoutExposingConfiguration()
    {
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Coding provider", ProviderTypes.Codex,
            null, "selected-model", TimeSpan.FromSeconds(30), true, 0,
            ConfigurationJson: "{\"private_setting\":\"not-for-context\"}");
        var result = new ContextStatusService(new()).Create(Guid.NewGuid(), null, [], [], null,
            nativeContinuation: true, provider: provider);
        Assert.Equal(provider.Name, result.ProviderName);
        Assert.Equal(provider.Type, result.ProviderType);
        Assert.Equal(provider.Model, result.Model);
        Assert.DoesNotContain("not-for-context", ContextTools.SerializeStatus(result));
    }

    [Fact]
    public void TriggerArithmeticMatchesPlannerAndDoesNotOverflow()
    {
        var service = new ContextStatusService(new(70));
        for (var maximum = 1; maximum <= 300; maximum++)
        {
            var result = service.Create(Guid.NewGuid(), null, [], [],
                new(0, DateTimeOffset.UtcNow, 0, maximum, "tokens", null, true));
            Assert.Equal(ConversationCompactionPlanner.TriggerTokens(maximum, 70), result.AutomaticTriggerUsage);
        }
        var huge = new ContextStatusService(new(100)).Create(Guid.NewGuid(), null, [], [],
            new(0, DateTimeOffset.UtcNow, 0, long.MaxValue, "utf8_bytes", null, true));
        Assert.Equal(long.MaxValue, huge.AutomaticTriggerUsage);
    }

    [Theory]
    [InlineData(-1, 10, "tokens", 0)]
    [InlineData(0, 0, "tokens", 0)]
    [InlineData(0, 10, "characters", 0)]
    [InlineData(0, 10, "tokens", -1)]
    public void InvalidMeasurementsCannotBecomeAuthoritativeStatus(long usage, long maximum, string unit, int reserve)
    {
        Assert.ThrowsAny<ArgumentException>(() => new ContextStatusService(new()).Create(
            Guid.NewGuid(), null, [], [], new(1, DateTimeOffset.UtcNow, usage, maximum, unit, reserve, true)));
    }

    private static HarnessDurableMessage Message(Guid run) =>
        new(Guid.NewGuid(), run, 0, "user", "request", DateTime.UnixEpoch);

    private static HarnessDurableToolExecution Tool(Guid run, bool summary) =>
        new(Guid.NewGuid(), run, 1, Guid.NewGuid().ToString("D"), "read_file", "{}", "result", summary,
            Guid.NewGuid(), null, DateTime.UnixEpoch);
}
