using Xunit;

namespace Harness.Server.Tests;

public sealed class AssistantDeltaBroadcasterTests
{
    [Fact]
    public void DurableToolSummaryCoalescesWithoutLosingAnUnclassifiedChange()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        using var fast = broadcaster.Subscribe(owner, conversation, trackDurableToolChanges: true)!;
        using var slow = broadcaster.Subscribe(owner, conversation, trackDurableToolChanges: true)!;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        broadcaster.NotifyDurableStateChanged(owner, conversation, first);
        Assert.True(fast.DurableStateChanges.TryRead(out _));
        Assert.Equal([first], Assert.IsType<Guid[]>(fast.TakeChangedTools()));
        broadcaster.NotifyDurableStateChanged(owner, conversation, second);
        Assert.True(slow.DurableStateChanges.TryRead(out _));
        Assert.Equal(2, slow.TakeChangedTools()!.Intersect([first, second]).Count());
        Assert.False(slow.DurableStateChanges.TryRead(out _));

        broadcaster.NotifyDurableStateChanged(owner, conversation);
        broadcaster.NotifyDurableStateChanged(owner, conversation, first);
        Assert.Null(fast.TakeChangedTools());
        Assert.Null(slow.TakeChangedTools());
        Assert.Empty(fast.TakeChangedTools()!);

        for (var index = 0; index <= AssistantDeltaBroadcaster.SubscriberCapacity; index++)
            broadcaster.NotifyDurableStateChanged(owner, conversation, Guid.NewGuid());
        Assert.Null(fast.TakeChangedTools());
        Assert.Null(slow.TakeChangedTools());
    }

    [Fact]
    public void ReadVersionCoversTheChangesNotifiedBeforeIt()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        long Number(string version) => long.Parse(version.Split('.')[1]);
        bool Covers(string read) => Number(read) >= Number(broadcaster.LastChange(owner, conversation));

        var early = broadcaster.ReadVersion();
        Assert.True(Covers(early));
        broadcaster.NotifyDurableStateChanged(owner, conversation);
        Assert.False(Covers(early));
        var read = broadcaster.ReadVersion();
        Assert.True(Covers(read));
        // Another conversation's change, or the same ID under another owner, leaves the read whole.
        broadcaster.NotifyDurableStateChanged(owner, Guid.NewGuid());
        broadcaster.NotifyDurableStateChanged(Guid.NewGuid(), conversation, Guid.NewGuid());
        Assert.True(Covers(read));
        broadcaster.NotifyDurableStateChanged(owner, conversation, Guid.NewGuid());
        Assert.False(Covers(read));

        // Beyond the bound, a conversation that is no longer remembered counts as changed.
        read = broadcaster.ReadVersion();
        for (var index = 0; index < AssistantDeltaBroadcaster.MaxRememberedChanges; index++)
            broadcaster.NotifyDurableStateChanged(owner, Guid.NewGuid());
        Assert.False(Covers(read));
        Assert.True(Covers(broadcaster.ReadVersion()));

        using var restarted = new AssistantDeltaBroadcaster();
        Assert.NotEqual(read.Split('.')[0], restarted.ReadVersion().Split('.')[0]);
    }

    [Fact]
    public async Task StartingRunCannotBeOrphanedByConcurrentIdleRemoval()
    {
        using var removalReached = new ManualResetEventSlim();
        using var allowRemoval = new ManualResetEventSlim();
        using var broadcaster = new AssistantDeltaBroadcaster(() =>
        {
            removalReached.Set();
            allowRemoval.Wait(TimeSpan.FromSeconds(5));
        });
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        var subscription = broadcaster.Subscribe(owner, conversation)!;

        var removal = Task.Run(subscription.Dispose);
        Assert.True(removalReached.Wait(TimeSpan.FromSeconds(5)));
        var start = Task.Run(() => broadcaster.Start(owner, conversation, run));
        Assert.False(start.IsCompleted);
        allowRemoval.Set();
        await removal;
        Assert.True(await start);

        using var replay = broadcaster.Subscribe(owner, conversation)!;
        var reset = await replay.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(run, reset.RunId);
        Assert.True(reset.Reset);
    }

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
        Assert.Equal(
            string.Concat(Enumerable.Range(0, AssistantDeltaBroadcaster.SubscriberCapacity + 1)) + "after-drop",
            reset.Text);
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
        });
        Assert.Equal([false, true], resets.Select(reset => reset.Reasoning));
        Assert.Equal(
            droppedReasoning ? "answer-after-drop" : string.Concat(
                Enumerable.Range(0, AssistantDeltaBroadcaster.SubscriberCapacity + 1)
                    .Select(index => $"a{index}")),
            resets[0].Text);
        Assert.Equal(
            "reasoning-started" + (droppedReasoning
                ? string.Concat(Enumerable.Range(0, AssistantDeltaBroadcaster.SubscriberCapacity + 1)
                    .Select(index => $"r{index}"))
                : "reasoning-after-drop"),
            resets[1].Text);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    // The reset that clears a turn's reasoning waits in the queue a slow subscriber then overflows with the next turn's
    // reply. Without it the browser kept the old reasoning beside the new reply, and the event stream, which counts both
    // resets of the turn boundary, sent no saved state until the next turn.
    [Fact]
    public async Task ADropAfterATurnWithReasoningStillClearsThatReasoning()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        broadcaster.PublishReasoning(owner, conversation, run, "first turn's reasoning");
        broadcaster.ResetProviderTurn(owner, conversation, run, kept: true);

        for (var index = 0; index <= AssistantDeltaBroadcaster.SubscriberCapacity; index++)
            broadcaster.Publish(owner, conversation, run, "x");

        var reply = await subscription.Reader.ReadAsync();
        Assert.True(subscription.Reader.TryRead(out var reasoning));
        Assert.Equal((true, false), (reply.Reset, reply.Reasoning));
        Assert.Equal((true, true, 0L, ""), (reasoning.Reset, reasoning.Reasoning, reasoning.Sequence, reasoning.Text));
        Assert.True(subscription.ProviderProgress.TryRead(out var progress));
        Assert.Equal(2, progress.PrecedingDeltaResetCount);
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
        Assert.Equal(
            string.Concat(Enumerable.Range(0, AssistantDeltaBroadcaster.SubscriberCapacity + 1)),
            completion.Text);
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
    public void BoundsSubscribers()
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
        foreach (var subscription in subscriptions) subscription!.Dispose();
    }

    // The partial of a run resumed after a provider outage can hold the whole reply so far. It used to be refused as one
    // oversized delta, which failed the run instead of resuming it.
    [Fact]
    public async Task ATextOverTheDeltaLimitArrivesAsTheSnapshot()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        var reasoning = new string('r', AssistantDeltaBroadcaster.MaxDeltaBytes + 1);
        var reply = new string('x', AssistantDeltaBroadcaster.MaxDeltaBytes + 1);

        broadcaster.PublishReasoning(owner, conversation, run, reasoning);
        broadcaster.Publish(owner, conversation, run, reply);
        broadcaster.Publish(owner, conversation, run, "!");

        var shownReply = await subscription.Reader.ReadAsync();
        var shownReasoning = await subscription.Reader.ReadAsync();
        var next = await subscription.Reader.ReadAsync();
        Assert.Equal((true, false, 1L), (shownReply.Reset, shownReply.Reasoning, shownReply.Sequence));
        Assert.Equal(reply, shownReply.Text);
        Assert.Equal((true, true, 1L), (shownReasoning.Reset, shownReasoning.Reasoning, shownReasoning.Sequence));
        Assert.Equal(reasoning, shownReasoning.Text);
        Assert.Equal((false, false, 2L, "!"), (next.Reset, next.Reasoning, next.Sequence, next.Text));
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

    [Fact]
    public async Task ToolCallStartsAreImmediateDeduplicatedAndReplayedWithinProviderTurn()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        var call = new HarnessToolCallStart("call-live", "exec");
        broadcaster.PublishToolCallStarted(owner, conversation, run, call);
        broadcaster.PublishToolCallStarted(owner, conversation, run, call);
        var started = await subscription.ToolCalls.ReadAsync();
        Assert.Equal((conversation, run, 1L, "call-live", "exec"),
            (started.ConversationId, started.RunId, started.Sequence,
                started.ProviderCallId, started.Name));
        Assert.False(subscription.ToolCalls.TryRead(out _));

        using var replay = broadcaster.Subscribe(owner, conversation)!;
        await replay.Reader.ReadAsync();
        Assert.Equal(started, await replay.ToolCalls.ReadAsync());
        broadcaster.AcknowledgeToolCallStarted(owner, conversation, run, call.CallId);
        using var afterAcceptance = broadcaster.Subscribe(owner, conversation)!;
        await afterAcceptance.Reader.ReadAsync();
        Assert.False(afterAcceptance.ToolCalls.TryRead(out _));

        broadcaster.ResetProviderTurn(owner, conversation, run);
        Assert.False(subscription.ToolCalls.TryRead(out _));
        broadcaster.PublishToolCallStarted(owner, conversation, run, call);
        Assert.Equal(1, (await subscription.ToolCalls.ReadAsync()).Sequence);
    }

    [Fact]
    public async Task ReconnectReplaysActiveToolStartsInProviderOrder()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        broadcaster.PublishToolCallStarted(
            owner, conversation, run, new HarnessToolCallStart("call-1", "file_read"));
        broadcaster.PublishToolCallStarted(
            owner, conversation, run, new HarnessToolCallStart("call-2", "exec"));

        using var replay = broadcaster.Subscribe(owner, conversation)!;
        await replay.Reader.ReadAsync();
        var first = await replay.ToolCalls.ReadAsync();
        var second = await replay.ToolCalls.ReadAsync();
        Assert.Equal((1L, "call-1"), (first.Sequence, first.ProviderCallId));
        Assert.Equal((2L, "call-2"), (second.Sequence, second.ProviderCallId));
    }

    [Fact]
    public async Task ReconnectReplaysBothAccumulatedStreamsAndThenAppendsWithoutDuplication()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        broadcaster.PublishReasoning(owner, conversation, run, "first thought");
        broadcaster.PublishReasoning(owner, conversation, run, " + second thought");
        broadcaster.Publish(owner, conversation, run, "first answer");
        broadcaster.Publish(owner, conversation, run, " + second answer");

        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        var answerReplay = await subscription.Reader.ReadAsync();
        var reasoningReplay = await subscription.Reader.ReadAsync();
        Assert.Equal((2L, "first answer + second answer", false),
            (answerReplay.Sequence, answerReplay.Text, answerReplay.Reasoning));
        Assert.True(answerReplay.Reset);
        Assert.Equal((2L, "first thought + second thought", true),
            (reasoningReplay.Sequence, reasoningReplay.Text, reasoningReplay.Reasoning));
        Assert.True(reasoningReplay.Reset);

        broadcaster.PublishReasoning(owner, conversation, run, " + later thought");
        broadcaster.Publish(owner, conversation, run, " + later answer");
        var laterReasoning = await subscription.Reader.ReadAsync();
        var laterAnswer = await subscription.Reader.ReadAsync();
        Assert.Equal((3L, " + later thought"), (laterReasoning.Sequence, laterReasoning.Text));
        Assert.Equal((3L, " + later answer"), (laterAnswer.Sequence, laterAnswer.Text));
    }

    [Fact]
    public async Task ProviderTurnResetClearsEphemeralTextWithoutCompletingSubscription()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        broadcaster.PublishReasoning(owner, conversation, run, "stale thought");
        broadcaster.Publish(owner, conversation, run, "stale answer");
        await subscription.Reader.ReadAsync();
        await subscription.Reader.ReadAsync();
        await subscription.Reader.ReadAsync();

        broadcaster.ResetProviderTurn(owner, conversation, run);
        var answerReset = await subscription.Reader.ReadAsync();
        var reasoningReset = await subscription.Reader.ReadAsync();
        Assert.Equal((0L, (string?)null, false, true, false),
            (answerReset.Sequence, answerReset.Text, answerReset.Reasoning, answerReset.Reset, answerReset.Complete));
        Assert.Equal((0L, (string?)null, true, true, false),
            (reasoningReset.Sequence, reasoningReset.Text, reasoningReset.Reasoning, reasoningReset.Reset, reasoningReset.Complete));

        broadcaster.Publish(owner, conversation, run, "fresh answer");
        var fresh = await subscription.Reader.ReadAsync();
        Assert.Equal((1L, "fresh answer", false, false),
            (fresh.Sequence, fresh.Text, fresh.Reset, fresh.Complete));

        using var replay = broadcaster.Subscribe(owner, conversation)!;
        var replayReset = await replay.Reader.ReadAsync();
        Assert.Equal((1L, "fresh answer", false, true),
            (replayReset.Sequence, replayReset.Text, replayReset.Reasoning, replayReset.Reset));
        Assert.False(replay.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ProviderProgressReplaysLatestValueAndIsClearedAtProviderTurnBoundary()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        using var subscription = broadcaster.Subscribe(owner, conversation)!;
        await subscription.Reader.ReadAsync();

        broadcaster.PublishProviderProgress(owner, conversation, run, new(
            HarnessProviderProgressPhase.InputProcessing, 12, 4, 6, 10));
        broadcaster.PublishProviderProgress(owner, conversation, run, new(
            HarnessProviderProgressPhase.InputProcessing, 12, 4, 12, 20));

        var latest = await subscription.ProviderProgress.ReadAsync();
        Assert.Equal((2L, 12L, 20D),
            (latest.Sequence, latest.Progress!.ProcessedInputTokens,
                latest.Progress.ElapsedMilliseconds));
        Assert.False(latest.Reset);
        Assert.False(subscription.ProviderProgress.TryRead(out _));

        using var replay = broadcaster.Subscribe(owner, conversation)!;
        await replay.Reader.ReadAsync();
        Assert.Equal(latest, await replay.ProviderProgress.ReadAsync());

        var pendingReset = subscription.ProviderProgress.ReadAsync().AsTask();
        broadcaster.ResetProviderTurn(owner, conversation, run);
        using var afterReset = broadcaster.Subscribe(owner, conversation)!;
        await afterReset.Reader.ReadAsync();
        Assert.False(afterReset.ProviderProgress.TryRead(out _));

        broadcaster.PublishProviderProgress(owner, conversation, run, new(
            HarnessProviderProgressPhase.InputProcessing, 20, 5, 10, 30));
        var reset = await pendingReset;
        Assert.True(reset.Reset);
        Assert.Null(reset.Progress);
        Assert.Equal(0, reset.Sequence);
        var postReset = await subscription.ProviderProgress.ReadAsync();
        Assert.False(postReset.Reset);
        Assert.Equal(postReset, await afterReset.ProviderProgress.ReadAsync());
        broadcaster.Complete(owner, conversation, run);
        var completionReset = await subscription.ProviderProgress.ReadAsync();
        Assert.True(completionReset.Reset);
        Assert.Null(completionReset.Progress);
        Assert.Equal(2, completionReset.Sequence);
        using var afterCompletion = broadcaster.Subscribe(owner, conversation)!;
        Assert.False(afterCompletion.ProviderProgress.TryRead(out _));
    }

    [Fact]
    public void ReplaySnapshotIsBoundedByParserContentLimits()
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        PublishChunks(false, RunWorker.MaxAssistantContentBytes);
        PublishChunks(true, RunWorker.MaxReasoningContentBytes);

        Assert.Throws<InvalidOperationException>(() =>
            broadcaster.Publish(owner, conversation, run, "overflow"));
        Assert.Throws<InvalidOperationException>(() =>
            broadcaster.PublishReasoning(owner, conversation, run, "overflow"));

        void PublishChunks(bool reasoning, int bytes)
        {
            while (bytes > 0)
            {
                var length = Math.Min(AssistantDeltaBroadcaster.MaxDeltaBytes, bytes);
                if (reasoning) broadcaster.PublishReasoning(owner, conversation, run, new string('r', length));
                else broadcaster.Publish(owner, conversation, run, new string('x', length));
                bytes -= length;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplaySnapshotLimitCountsUtf8Bytes(bool reasoning)
    {
        using var broadcaster = new AssistantDeltaBroadcaster();
        var owner = Guid.NewGuid(); var conversation = Guid.NewGuid(); var run = Guid.NewGuid();
        broadcaster.Start(owner, conversation, run);
        var maxBytes = reasoning ? RunWorker.MaxReasoningContentBytes : RunWorker.MaxAssistantContentBytes;

        for (var remaining = maxBytes - 2; remaining > 0;)
        {
            var length = Math.Min(AssistantDeltaBroadcaster.MaxDeltaBytes, remaining);
            if (reasoning) broadcaster.PublishReasoning(owner, conversation, run, new string('x', length));
            else broadcaster.Publish(owner, conversation, run, new string('x', length));
            remaining -= length;
        }
        if (reasoning) broadcaster.PublishReasoning(owner, conversation, run, "¢");
        else broadcaster.Publish(owner, conversation, run, "¢");

        Assert.Throws<InvalidOperationException>(() =>
        {
            if (reasoning) broadcaster.PublishReasoning(owner, conversation, run, "x");
            else broadcaster.Publish(owner, conversation, run, "x");
        });
    }
}
