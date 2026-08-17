using Xunit;

namespace Harness.Server.Tests;

public sealed class AssistantDeltaBroadcasterTests
{
    [Fact]
    public async Task IsolatesOwnershipAndConversationAndSequencesInOrder()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        Assert.True(broadcaster.Start(owner, conversation, run));
        using var subscription = broadcaster.Subscribe(owner, conversation);
        Assert.NotNull(subscription);
        using var otherOwner = broadcaster.Subscribe(Guid.NewGuid(), conversation);
        using var otherConversation = broadcaster.Subscribe(owner, Guid.NewGuid());
        broadcaster.Publish(owner, conversation, run, "private");
        Assert.False(otherOwner!.Reader.TryRead(out _));
        Assert.False(otherConversation!.Reader.TryRead(out _));

        var initialReset = await subscription!.Reader.ReadAsync();
        Assert.True(initialReset.Reset);
        Assert.Equal(0, initialReset.Sequence);
        broadcaster.Publish(owner, conversation, run, "one");
        broadcaster.Publish(owner, conversation, run, "two");
        var first = await subscription.Reader.ReadAsync();
        var second = await subscription.Reader.ReadAsync();
        Assert.Equal((1L, "private"), (first.Sequence, first.Text));
        Assert.Equal((2L, "one"), (second.Sequence, second.Text));
        var third = await subscription.Reader.ReadAsync();
        Assert.Equal((3L, "two"), (third.Sequence, third.Text));
        Assert.All([first, second, third], item =>
        {
            Assert.Equal(conversation, item.ConversationId);
            Assert.Equal(run, item.RunId);
        });
    }

    [Fact]
    public async Task SlowSubscriberIsBoundedAndReceivesDeterministicReset()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        for (var index = 0; index < AssistantDeltaBroadcaster.SubscriberCapacity + 1; index++)
            broadcaster.Publish(owner, conversation, run, index.ToString());
        broadcaster.Publish(owner, conversation, run, "after-drop");

        var reset = await subscription.Reader.ReadAsync();
        Assert.True(reset.Reset);
        Assert.Null(reset.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossKindDropRecoveryResetsBothPartialStreams(bool droppedReasoning)
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        broadcaster.PublishReasoning(owner, conversation, run, "reasoning-started");
        Assert.True((await subscription.Reader.ReadAsync()).Reset);
        await subscription.Reader.ReadAsync();

        for (var index = 0; index < AssistantDeltaBroadcaster.SubscriberCapacity + 1; index++)
        {
            if (droppedReasoning) broadcaster.PublishReasoning(owner, conversation, run, $"r{index}");
            else broadcaster.Publish(owner, conversation, run, $"a{index}");
        }
        if (droppedReasoning) broadcaster.Publish(owner, conversation, run, "answer-after-drop");
        else broadcaster.PublishReasoning(owner, conversation, run, "reasoning-after-drop");

        var resets = new[]
        {
            await subscription.Reader.ReadAsync(),
            await subscription.Reader.ReadAsync()
        };
        Assert.All(resets, reset =>
        {
            Assert.True(reset.Reset);
            Assert.False(reset.Complete);
            Assert.Null(reset.Text);
        });
        Assert.Equal([false, true], resets.Select(reset => reset.Reasoning));
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task FullSlowSubscriberStillReceivesCompletionReset()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        for (var index = 0; index < AssistantDeltaBroadcaster.SubscriberCapacity + 1; index++)
            broadcaster.Publish(owner, conversation, run, index.ToString());
        broadcaster.Complete(owner, conversation, run);

        var completion = await subscription.Reader.ReadAsync();
        Assert.True(completion.Reset);
        Assert.True(completion.Complete);
        Assert.Equal(AssistantDeltaBroadcaster.SubscriberCapacity + 2, completion.Sequence);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CompletionCleansRunAndClosesSubscribers()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        broadcaster.Complete(owner, conversation, run);
        var completion = await subscription.Reader.ReadAsync();
        Assert.True(completion.Reset);
        Assert.True(completion.Complete);
        using var secondSubscription = broadcaster.Subscribe(owner, conversation);
        Assert.NotNull(secondSubscription);
        Assert.True(broadcaster.Start(owner, conversation, run));
        var restarted = await secondSubscription!.Reader.ReadAsync();
        Assert.True(restarted.Reset);
        Assert.False(restarted.Complete);
    }

    [Fact]
    public void BoundsSubscribersAndPerDeltaBytes()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        var subscriptions = Enumerable.Range(0, AssistantDeltaBroadcaster.MaxSubscribersPerConversation)
            .Select(_ => broadcaster.Subscribe(owner, conversation)).ToArray();
        Assert.All(subscriptions, Assert.NotNull);
        Assert.Null(broadcaster.Subscribe(owner, conversation));
        Assert.Throws<InvalidOperationException>(() => broadcaster.Publish(
            owner, conversation, run, new string('x', AssistantDeltaBroadcaster.MaxDeltaBytes + 1)));
        foreach (var subscription in subscriptions) subscription!.Dispose();
    }

    [Fact]
    public async Task ReasoningHasAnIndependentResetAndSequence()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        broadcaster.PublishReasoning(owner, conversation, run, "thought");
        broadcaster.Publish(owner, conversation, run, "answer");

        var reasoningReset = await subscription.Reader.ReadAsync();
        var reasoning = await subscription.Reader.ReadAsync();
        var answer = await subscription.Reader.ReadAsync();
        Assert.True(reasoningReset.Reset && reasoningReset.Reasoning);
        Assert.Equal((1L, true, "thought"), (reasoning.Sequence, reasoning.Reasoning, reasoning.Text));
        Assert.Equal((1L, false, "answer"), (answer.Sequence, answer.Reasoning, answer.Text));
    }
}
