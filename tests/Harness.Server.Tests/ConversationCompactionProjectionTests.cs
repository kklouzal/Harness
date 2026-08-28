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
    public void ProjectionRejectsAStaleOrCorruptCutoff()
    {
        var message = Message(null, null, "user", "present", DateTime.UtcNow);

        Assert.Throws<InvalidOperationException>(() =>
            ConversationCompactionProjection.Apply([message], [],
                new ActiveConversationCompaction(
                    Guid.NewGuid(), ConversationCompactionProjection.RunKind,
                    Guid.NewGuid(), "summary")));
    }

    private static HarnessDurableMessage Message(
        Guid? runId,
        int? runSequence,
        string role,
        string content,
        DateTime createdAt) =>
        new(Guid.NewGuid(), runId, runSequence, role, content, createdAt);
}
