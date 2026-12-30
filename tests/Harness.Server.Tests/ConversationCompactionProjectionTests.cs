using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationCompactionProjectionTests
{
    [Fact]
    public void GroupsWholeOrdinaryTurnsAndRunsInDurableConversationOrder()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ordinaryUser = Message(null, null, "user", "ordinary question", start);
        var ordinaryAssistant = Message(null, null, "assistant", "ordinary answer", start.AddSeconds(1));
        var runId = Guid.NewGuid();
        var runUser = Message(runId, 0, "user", "run question", start.AddSeconds(2));
        var runAssistant = Message(runId, 1, "assistant", "run answer", start.AddSeconds(3));
        var tool = new HarnessDurableToolExecution(
            Guid.NewGuid(), runId, 2, "call-1", "lookup", "{}", "result", false,
            Guid.NewGuid(), runAssistant.Id, start.AddSeconds(4));

        var groups = ConversationCompactionProjection.BuildGroups(
            [ordinaryUser, ordinaryAssistant, runUser, runAssistant], [tool]);

        Assert.Equal(2, groups.Count);
        Assert.Equal(ConversationCompactionProjection.OrdinaryTurnKind, groups[0].Kind);
        Assert.Equal(ordinaryAssistant.Id, groups[0].SourceId);
        Assert.Equal([ordinaryUser.Id, ordinaryAssistant.Id],
            groups[0].Messages.Select(message => message.Id));
        Assert.Empty(groups[0].Tools);
        Assert.Equal(ConversationCompactionProjection.RunKind, groups[1].Kind);
        Assert.Equal(runId, groups[1].SourceId);
        Assert.Equal([runUser.Id, runAssistant.Id],
            groups[1].Messages.Select(message => message.Id));
        Assert.Equal(tool.Id, Assert.Single(groups[1].Tools).Id);
    }

    [Fact]
    public void ProjectionDropsEverythingThroughTheExactCutoffAndSupportsAChainedCutoff()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var firstUser = Message(null, null, "user", "first", start);
        var firstAssistant = Message(null, null, "assistant", "first answer", start.AddSeconds(1));
        var secondRun = Guid.NewGuid();
        var secondUser = Message(secondRun, 0, "user", "second", start.AddSeconds(2));
        var secondAssistant = Message(secondRun, 1, "assistant", "second answer", start.AddSeconds(3));
        var thirdUser = Message(null, null, "user", "third", start.AddSeconds(4));
        var messages = new[]
        {
            firstUser, firstAssistant, secondUser, secondAssistant, thirdUser
        };

        var afterFirst = ConversationCompactionProjection.Apply(messages, [],
            new ActiveConversationCompaction(
                Guid.NewGuid(), ConversationCompactionProjection.OrdinaryTurnKind,
                firstAssistant.Id, "first summary"));
        Assert.Equal([secondUser.Id, secondAssistant.Id, thirdUser.Id],
            afterFirst.Messages.Select(message => message.Id));

        var afterSecond = ConversationCompactionProjection.Apply(messages, [],
            new ActiveConversationCompaction(
                Guid.NewGuid(), ConversationCompactionProjection.RunKind,
                secondRun, "second summary"));
        Assert.Equal(thirdUser.Id, Assert.Single(afterSecond.Messages).Id);
    }

    [Fact]
    public void AContextWindowKeepsTheDayItBeganUntilItsNextCompaction()
    {
        var zone = InstanceTimeZone.Current;
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var question = Message(null, null, "user", "first", start);
        var answer = Message(null, null, "assistant", "first answer", start.AddSeconds(1));
        var later = Message(null, null, "user", "second", start.AddDays(5));
        DateOnly? Day(ActiveConversationCompaction? compaction, params HarnessDurableMessage[] messages) =>
            HarnessTranscript.CreateConversation("policy", compaction, messages, [])[0].ContextDay;

        Assert.Equal(InstanceTimeZone.Day(start, zone), Day(null, question, answer));
        Assert.Equal(InstanceTimeZone.Day(start, zone), Day(null, question, answer, later));
        var compaction = new ActiveConversationCompaction(Guid.NewGuid(), ConversationCompactionProjection.OrdinaryTurnKind, answer.Id,
            "first summary", CompletedAt: start.AddDays(3));
        Assert.Equal(InstanceTimeZone.Day(start.AddDays(3), zone), Day(compaction, question, answer, later));
        Assert.Null(Day(null));
    }

    [Fact]
    public void ProjectionRejectsAStaleOrCorruptCutoff()
    {
        var message = Message(null, null, "user", "present", DateTime.UtcNow);

        Assert.Throws<InvalidOperationException>(() =>
            ConversationCompactionProjection.Apply([message], [],
                new ActiveConversationCompaction(
                    Guid.NewGuid(), ConversationCompactionProjection.RunKind,
                    Guid.NewGuid(), "summary")));
    }

    [Fact]
    public void SplitsOnlySelectedRunIntoAtomicTurnsAndReplaysRepeatedPartialThenWholeCuts()
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var oldUser = Message(null, null, "user", "older task", at.AddSeconds(-1));
        var run = Guid.NewGuid();
        var user = Message(run, 0, "user", "preserve the exact current task", at);
        var first = Message(run, 1, "assistant", "first iteration", at);
        var second = Message(run, 4, "assistant", "second iteration", at);
        var final = Message(run, 6, "assistant", "final output", at);
        // Reverse IDs and input order ensure ordering follows durable sequences.
        var firstTurn = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var secondTurn = Guid.Parse("00000000-0000-0000-0000-000000000001");
        HarnessDurableToolExecution Tool(int sequence, Guid turn, Guid assistant) =>
            new(Guid.NewGuid(), run, sequence, "call-" + sequence, "lookup", "{}",
                "result", false, turn, assistant, at);
        var firstTool = Tool(2, firstTurn, first.Id);
        var sibling = Tool(3, firstTurn, first.Id);
        var secondTool = Tool(5, secondTurn, second.Id);
        HarnessDurableMessage[] messages = [final, second, oldUser, first, user];
        HarnessDurableToolExecution[] tools = [secondTool, sibling, firstTool];

        Assert.Equal(2, ConversationCompactionProjection.BuildGroups(messages, tools).Count);
        var groups = ConversationCompactionProjection.BuildGroups(messages, tools, run);
        Assert.Equal([oldUser.Id, firstTurn, secondTurn, run], groups.Select(group => group.SourceId));
        Assert.Equal([firstTool.Id, sibling.Id], groups[1].Tools.Select(tool => tool.Id));
        Assert.Equal([user.Id, first.Id], groups[1].Messages.Select(message => message.Id));
        foreach (var group in groups)
            Assert.NotEmpty(HarnessTranscript.Create("", group.Messages, group.Tools));

        ActiveConversationCompaction Cut(string kind, Guid source) =>
            new(Guid.NewGuid(), kind, source, "summary");
        var partial = ConversationCompactionProjection.Apply(messages, tools,
            Cut(ConversationCompactionProjection.ProviderTurnKind, firstTurn));
        Assert.Equal([user.Id, second.Id, final.Id], partial.Messages.Select(message => message.Id));
        Assert.Equal(secondTool.Id, Assert.Single(partial.Tools).Id);
        Assert.NotEmpty(HarnessTranscript.Create("", partial.Messages, partial.Tools));
        var remaining = ConversationCompactionProjection.BuildGroups(partial.Messages, partial.Tools, run);
        Assert.Equal([secondTurn, run], remaining.Select(group => group.SourceId));
        var repeated = ConversationCompactionProjection.Apply(messages, tools,
            Cut(ConversationCompactionProjection.ProviderTurnKind, secondTurn));
        Assert.Equal([user.Id, final.Id], repeated.Messages.Select(message => message.Id));
        Assert.Empty(repeated.Tools);
        Assert.NotEmpty(HarnessTranscript.Create("", repeated.Messages, repeated.Tools));
        var whole = ConversationCompactionProjection.Apply(messages, tools,
            Cut(ConversationCompactionProjection.RunKind, run));
        Assert.Empty(whole.Messages);
        Assert.Empty(whole.Tools);
        var wholeAfterPartial = ConversationCompactionProjection.Apply(repeated.Messages, repeated.Tools,
            Cut(ConversationCompactionProjection.RunKind, run));
        Assert.Empty(wholeAfterPartial.Messages);
        Assert.Empty(wholeAfterPartial.Tools);
    }

    [Fact]
    public void PartialCutRetainsUserAnchorWhenNoTailRemainsAndRejectsCrossedTurns()
    {
        var run = Guid.NewGuid();
        var at = DateTime.UtcNow;
        var user = Message(run, 0, "user", "task", at);
        var assistant = Message(run, 1, "assistant", "work", at);
        var turn = Guid.NewGuid();
        var tool = new HarnessDurableToolExecution(Guid.NewGuid(), run, 2, "call", "lookup",
            "{}", "result", false, turn, assistant.Id, at);
        var projected = ConversationCompactionProjection.Apply([user, assistant], [tool],
            new(Guid.NewGuid(), ConversationCompactionProjection.ProviderTurnKind, turn, "summary"));
        Assert.Equal(user, Assert.Single(projected.Messages));
        Assert.Empty(projected.Tools);
        Assert.NotEmpty(HarnessTranscript.Create("", projected.Messages, projected.Tools));
        var crossed = tool with { Id = Guid.NewGuid(), RunSequence = 3, TurnGroupId = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() =>
            ConversationCompactionProjection.BuildGroups([user, assistant], [tool, crossed], run));
        Assert.Throws<InvalidOperationException>(() =>
            ConversationCompactionProjection.Apply([user, assistant], [tool],
                new(Guid.NewGuid(), ConversationCompactionProjection.ProviderTurnKind, Guid.NewGuid(), "summary")));
    }

    private static HarnessDurableMessage Message(
        Guid? runId,
        int? runSequence,
        string role,
        string content,
        DateTime createdAt) =>
        new(Guid.NewGuid(), runId, runSequence, role, content, createdAt);
}
