using System.Data;
using System.Data.Common;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DurableTranscriptRowTests
{
    private static readonly DateTime Created = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessageReaderKeepsIdentitySequenceAndContent(bool linked)
    {
        var id = Guid.NewGuid(); var run = Guid.NewGuid();
        WithRow([id, linked ? run : null, linked ? 4 : null, "assistant", "Exact content 😀\n", Created,
            linked ? "Exact analysis 🧠\n" : null, null, linked ? "[[2, 6, 13, false]]" : null], reader =>
        {
            var message = HarnessDurableMessage.Read(reader);
            Assert.Equal(id, message.Id);
            Assert.Equal(linked ? run : null, message.RunId);
            Assert.Equal(linked ? 4 : null, message.RunSequence);
            Assert.Equal("assistant", message.Role);
            Assert.Equal("Exact content 😀\n", message.Content);
            Assert.Equal(Created, message.CreatedAt);
            Assert.Equal(linked ? "Exact analysis 🧠\n" : null, message.ReasoningContent);
            Assert.Equal(linked ? [new DeliveredInput(2, 6, 13)] : [], message.Delivered);
        });
    }

    [Fact]
    public void MessageReaderKeepsLightweightReasoningReferenceWithoutMaterializingText()
    {
        var reference = Guid.NewGuid();
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 2, "assistant", "answer", Created, null,
            System.Text.Json.JsonSerializer.Serialize(new { id = reference, utf8_bytes = 123 }), null], reader =>
        {
            var message = HarnessDurableMessage.Read(reader);
            Assert.Null(message.ReasoningContent);
            Assert.Equal(new HarnessReasoningReference(reference, 123), message.ReasoningSource);
        });
    }

    [Fact]
    public void ToolReaderUsesRawArgumentsAndResultsWhenThereIsNoPairSummary()
    {
        var id = Guid.NewGuid(); var run = Guid.NewGuid(); var turn = Guid.NewGuid();
        WithRow([id, run, 7, "call", "exec", "{\"command\":\"printf test\"}", "test", null,
            turn, null, Created, Created.AddSeconds(1), null, null, null, "Tool analysis 🧠", null], reader =>
        {
            var tool = HarnessDurableToolExecution.Read(reader, null);
            Assert.Equal(id, tool.Id);
            Assert.Equal(run, tool.RunId);
            Assert.Equal(turn, tool.TurnGroupId);
            Assert.Equal(7, tool.RunSequence);
            Assert.Equal("call", tool.CallId);
            Assert.Equal("exec", tool.ToolName);
            Assert.Equal("{\"command\":\"printf test\"}", tool.ArgumentsJson);
            Assert.Equal("test", tool.ResultContent);
            Assert.False(tool.IsSummary);
            Assert.Null(tool.AssistantMessageId);
            Assert.Equal(Created, tool.CreatedAt);
            Assert.Equal("Tool analysis 🧠", tool.ReasoningContent);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"old\":true}")]
    public void PairSummaryReplacesArgumentsAndDoesNotRequireRetiredRawPayload(string? rawArguments)
    {
        var assistant = Guid.NewGuid();
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 7, "call", "exec", rawArguments, null, "Preserved summary",
            Guid.NewGuid(), assistant, Created, null, null, null, null, null, null], reader =>
        {
            var tool = HarnessDurableToolExecution.Read(reader, Created);
            Assert.Equal(HarnessTranscript.SummaryDerivedArguments(), tool.ArgumentsJson);
            Assert.Equal("Preserved summary", tool.ResultContent);
            Assert.Equal(assistant, tool.AssistantMessageId);
            Assert.True(tool.IsSummary);
        });
    }

    [Theory]
    [InlineData(false, null, false, false)]
    [InlineData(true, null, false, false)]
    [InlineData(false, -1, true, true)]
    [InlineData(false, 0, true, true)]
    [InlineData(false, 1, true, false)]
    [InlineData(true, -1, true, true)]
    [InlineData(true, 0, true, true)]
    [InlineData(true, 1, true, false)]
    [InlineData(true, 0, false, false)]
    public void SkillReceiptRuleMatchesOnlyAnEstablishedCompactionBoundary(
        bool summary, int? completionOffset, bool compacted, bool expectReceipt)
    {
        var raw = "{\"status\":\"matched\",\"skills\":[],\"truncated\":false,\"note\":null}";
        var body = summary ? "Preserved procedure summary" : raw;
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 7, "call", SkillLookupTool.Name,
            summary ? null : "{}", summary ? null : raw, summary ? body : null,
            Guid.NewGuid(), null, Created,
            completionOffset is int offset ? Created.AddTicks(offset) : null, null, null, null, null, null], reader =>
        {
            var tool = HarnessDurableToolExecution.Read(reader, compacted ? Created : null);
            Assert.Equal(expectReceipt ? SkillLookupTool.SummaryReceipt(body) : body, tool.ResultContent);
            Assert.Equal(summary, tool.IsSummary);
            Assert.Equal(summary ? HarnessTranscript.SummaryDerivedArguments() : "{}", tool.ArgumentsJson);
        });
    }

    [Fact]
    public void CompactionBoundaryDoesNotTurnAnOrdinaryToolIntoASkillReceipt()
    {
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 7, "call", "file_read", "{}", "Exact task data", null,
            Guid.NewGuid(), null, Created, Created.AddSeconds(-1), null, null, null, null, null], reader =>
            Assert.Equal("Exact task data", HarnessDurableToolExecution.Read(reader, Created).ResultContent));
    }

    [Fact]
    public void CorrectedRowsReplayTheReceivedCallWithTheNotedResult()
    {
        const string note = "Harness corrected this call before running it. Next time send: tool name 'exec' (not 'Exec').";
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 7, "call", "exec", "{\"command\":\"true\",\"timeout_seconds\":5}",
            "{\"exit_code\":0}", null, Guid.NewGuid(), null, Created, Created,
            "Exec", "{\"command\":\"true\",\"timeout_seconds\":\"5\"}", note, null, null], reader =>
        {
            var tool = HarnessDurableToolExecution.Read(reader, null);
            Assert.Equal(("exec", "Exec", "Exec"), (tool.ToolName, tool.ReceivedToolName, tool.ReplayToolName));
            Assert.Equal("{\"command\":\"true\",\"timeout_seconds\":\"5\"}", tool.ArgumentsJson);
            Assert.Equal(ToolCallNormalizer.WithNote("{\"exit_code\":0}", note), tool.ResultContent);
            var call = tool.ReplayCall(tool.ArgumentsJson);
            Assert.Equal(("Exec", "exec"), (call.Name, call.ToolName));
        });
        // After pair summarization the summary replaces both the arguments and the noted result,
        // while the replayed name stays the provider's spelling.
        WithRow([Guid.NewGuid(), Guid.NewGuid(), 7, "call", SkillLookupTool.Name, null, null, "Summary",
            Guid.NewGuid(), null, Created, Created, "Skill-Lookup", null, null, null, null], reader =>
        {
            var tool = HarnessDurableToolExecution.Read(reader, Created);
            Assert.Equal(SkillLookupTool.SummaryReceipt("Summary"), tool.ResultContent);
            Assert.Equal(HarnessTranscript.SummaryDerivedArguments(), tool.ArgumentsJson);
            Assert.Equal("Skill-Lookup", tool.ReplayToolName);
        });
    }

    private static void WithRow(object?[] values, Action<DbDataReader> inspect)
    {
        Assert.True(values.Length is 9 or 17);
        using var table = new DataTable();
        for (var index = 0; index < values.Length; index++) table.Columns.Add($"c{index}", typeof(object));
        table.Rows.Add(values.Select(value => value ?? DBNull.Value).ToArray());
        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        inspect(reader);
        Assert.False(reader.Read());
    }
}
