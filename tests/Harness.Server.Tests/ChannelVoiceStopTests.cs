using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceStopTests
{
    [Theory]
    [InlineData("Nova, stop.")]
    [InlineData("nova stop")]
    [InlineData("NOVA! STOP!")]
    [InlineData("Nova, stop it.")]
    [InlineData("Nova stop stop")]
    [InlineData("Nova, stop talking.")]
    [InlineData("Hey Nova, stop.")]
    [InlineData("Okay Nova stop please")]
    [InlineData("Stop, Nova.")]
    [InlineData("Please stop it, Nova")]
    [InlineData("Stop Nova now")]
    [InlineData("…Nova — stop!")]
    [InlineData("Nova, please stop.")]
    [InlineData("Nova okay stop it")]
    public void TheAgentsNameWithTheStopPhraseIsACommand(string transcript)
    {
        Assert.True(ChannelVoiceStopWord.MayBeCommand(transcript));
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, "Nova"));
    }

    [Theory]
    [InlineData("Don't stop the music, Nova.")]
    [InlineData("Nova, can you stop the timer?")]
    [InlineData("Nova, stop the music and play jazz")]
    [InlineData("Stop.")]
    [InlineData("Nova")]
    [InlineData("Nova, don't stop")]
    [InlineData("Novak stop")]
    [InlineData("Nova stopped")]
    [InlineData("Nova, stop it now please")]
    [InlineData("I told Nova to stop")]
    [InlineData("stop stop stop stop Nova")]
    [InlineData("Nova, please please stop")]
    [InlineData("Nova, please don't stop")]
    public void ASentenceThatOnlyContainsStopIsNot(string transcript) =>
        Assert.False(ChannelVoiceStopWord.IsCommand(transcript, "Nova"));

    [Fact]
    public void MultiWordAndAccentedNamesMatchAsWholeWords()
    {
        Assert.True(ChannelVoiceStopWord.IsCommand("Claudia Voice, stop.", "Claudia Voice"));
        Assert.False(ChannelVoiceStopWord.IsCommand("Claudia, stop.", "Claudia Voice"));
        Assert.True(ChannelVoiceStopWord.IsCommand("Zoë stop", "zoë"));
        Assert.False(ChannelVoiceStopWord.MayBeCommand("Nova, what's up?"));
    }

    // A stop cancels the delivery at once and completes when the bridge has stopped the audio, not before.
    [Fact]
    public async Task AStopCompletesWhenTheBridgeHasStoppedTheAudio()
    {
        var account = Guid.NewGuid();
        var bridge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stops = new ChannelVoicePlaybackStops((_, _) => bridge.Task);
        var delivery = stops.Begin(account);
        var stopping = stops.StopAsync(account, default);
        Assert.True(delivery.IsCancellationRequested);
        Assert.False(stopping.IsCompleted);
        bridge.SetResult();
        Assert.True(await stopping);
        stops.End(account, delivery);
    }

    [Fact]
    public async Task StoppingEndsTheActiveDeliveryBeforeTheBridgeIsAskedAndAnIdleAccountStillStopsAudio()
    {
        var account = Guid.NewGuid();
        var order = new List<string>();
        CancellationTokenSource? delivery = null;
        var stops = new ChannelVoicePlaybackStops((id, _) =>
        {
            Assert.Equal(account, id);
            order.Add(delivery!.IsCancellationRequested ? "bridge after delivery" : "bridge first");
            return Task.CompletedTask;
        });
        delivery = stops.Begin(account);
        // A stop is immediate: it waits on nothing but the bridge. With a bridge that has already answered, the stop
        // has completed by the time the call returns (no delay, timer, lock wait or I/O of its own).
        var stopping = stops.StopAsync(account, default);
        Assert.True(stopping.IsCompletedSuccessfully);
        Assert.True(await stopping);
        Assert.Equal(["bridge after delivery"], order);
        stops.End(account, delivery);
        // No reply in progress: music or a clip may still be playing, so the bridge is asked anyway.
        delivery = new CancellationTokenSource();
        Assert.False(await stops.StopAsync(account, default));
        Assert.Equal(2, order.Count);
        // An ended delivery is never cancelled by a later stop, and a newer delivery keeps its own token.
        var first = stops.Begin(account);
        var second = stops.Begin(account);
        stops.End(account, first);
        Assert.True(await stops.StopAsync(account, default));
        Assert.True(second.IsCancellationRequested);
        stops.End(account, second);
    }
}
