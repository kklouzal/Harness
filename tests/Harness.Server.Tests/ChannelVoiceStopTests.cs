using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceStopTests
{
    private static readonly string[] Default = ChannelVoiceStopWord.DefaultPhrases;

    // The owner's case: "Claudia, cancel." with the binding's word "cancel"; "stop" is then no longer a command.
    [Theory]
    [InlineData("Claudia, cancel.")]
    [InlineData("Claudia cancel it")]
    [InlineData("Hey Claudia, cancel cancel")]
    [InlineData("Claudia, please cancel.")]
    [InlineData("Cancel, Claudia.")]
    [InlineData("Please cancel, Claudia")]
    public void ABindingsOwnWordReplacesStop(string transcript)
    {
        string[] phrases = ["cancel"];
        Assert.True(ChannelVoiceStopWord.MayBeCommand(transcript, phrases));
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, "Claudia", phrases));
        Assert.False(ChannelVoiceStopWord.IsCommand("Claudia, stop.", "Claudia", phrases));
        Assert.False(ChannelVoiceStopWord.MayBeCommand("Claudia, stop.", phrases));
    }

    [Theory]
    [InlineData("Claudia, cancel.")]
    [InlineData("Claudia, stop.")]
    [InlineData("Claudia, be quiet.")]
    [InlineData("Hey Claudia, please be quiet")]
    [InlineData("Be quiet, Claudia")]
    [InlineData("Please be quiet Claudia now")]
    [InlineData("Claudia, please stop")]
    [InlineData("Claudia please stop now")]
    public void AnyEntryOfTheListIsACommand(string transcript)
    {
        string[] phrases = ["cancel", "stop", "be quiet", "please stop now"];
        Assert.True(ChannelVoiceStopWord.MayBeCommand(transcript, phrases));
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, "Claudia", phrases));
    }

    // Several words match only exactly: no repetition and no trailing object.
    [Theory]
    [InlineData("Claudia, be quiet please.")]
    [InlineData("Claudia, be quiet it")]
    [InlineData("Claudia, be be quiet")]
    [InlineData("Claudia, be quiet be quiet")]
    [InlineData("Claudia, be.")]
    [InlineData("Claudia, quiet.")]
    [InlineData("Claudia, can you be quiet?")]
    [InlineData("Be quiet.")]
    [InlineData("I said be quiet to Claudia")]
    [InlineData("Claudia, cancel the timer")]
    [InlineData("Claudia, stop.")]
    public void AMultiWordPhraseMatchesOnlyExactly(string transcript) =>
        Assert.False(ChannelVoiceStopWord.IsCommand(transcript, "Claudia", ["be quiet", "cancel"]));

    // A one-word entry also takes one trailing object word, so an everyday verb stops on ordinary speech ("keep playing");
    // the form says so, and the choice is the Administrator's. A phrase of several words takes none.
    [Theory]
    [InlineData("Nova, keep playing", true)]
    [InlineData("Nova, keep it", true)]
    [InlineData("Nova keep talking", true)]
    [InlineData("Nova, keep that.", true)]
    [InlineData("Nova keep now", true)]
    [InlineData("Keep playing, Nova", true)]
    [InlineData("Nova, keep going", false)]
    [InlineData("Nova, keep playing it", false)]
    [InlineData("Nova, keep it going", false)]
    [InlineData("Nova, keep on going", true)]
    [InlineData("Nova, keep on going playing", false)]
    public void AOneWordEntryTakesOneTrailingObjectWord(string transcript, bool command) =>
        Assert.Equal(command, ChannelVoiceStopWord.IsCommand(transcript, "Nova", ["keep", "keep on going"]));

    [Fact]
    public void AListIsNormalizedDeduplicatedAndKeptInOrder()
    {
        Assert.Equal(["be quiet", "cancel", "stop"],
            ChannelVoiceStopWord.NormalizePhrases(["  Be   QUIET ", "Cancel", "be quiet", "STOP"])!);
        Assert.Equal(["don't", "zoë"], ChannelVoiceStopWord.NormalizePhrases(["Don’t", "Zoe\u0308"])!);
        Assert.True(ChannelVoiceStopWord.IsCommand("Nova, don't.", "Nova", ChannelVoiceStopWord.NormalizePhrases(["Don’t"])!));
        // The default list is stored as null.
        Assert.Null(ChannelVoiceStopWord.NormalizePhrases(["Stop", "stop"]));
        Assert.Equal(["stop", "cancel"], ChannelVoiceStopWord.NormalizePhrases(["stop", "cancel"])!);
    }

    [Theory]
    [InlineData(new string[0], "A voice binding needs at least one stop word.")]
    [InlineData(new[] { "stop", "" }, "Stop word 2 is empty.")]
    [InlineData(new[] { "   " }, "Stop word 1 is empty.")]
    [InlineData(new[] { "'" }, "Stop word 1 is empty.")]
    [InlineData(new[] { "stop!" }, "Stop word 1 may contain only letters, digits, apostrophes and spaces.")]
    [InlineData(new[] { "stop-now" }, "Stop word 1 may contain only letters, digits, apostrophes and spaces.")]
    [InlineData(new[] { "one two three four five" }, "Stop word 1 must be at most 4 words.")]
    [InlineData(new[] { "abcdefghij abcdefghij abcdefghij abcdefghij" }, "Stop word 1 must be at most 40 characters.")]
    [InlineData(new[] { "please" }, "Stop word 1 needs a word other than hey, ok, okay, please, it, that, now, talking and playing.")]
    [InlineData(new[] { "cancel", "hey now" }, "Stop word 2 needs a word other than hey, ok, okay, please, it, that, now, talking and playing.")]
    public void InvalidListsAreRefusedWithTheEntryNumber(string[] entries, string message) =>
        Assert.Equal(message, Assert.Throws<ChannelManagementValidationException>(
            () => ChannelVoiceStopWord.NormalizePhrases(entries)).Message);

    [Fact]
    public void ListLengthAndAgentNameAreBounded()
    {
        Assert.Equal("At most 16 stop words can be set.", Assert.Throws<ChannelManagementValidationException>(
            () => ChannelVoiceStopWord.NormalizePhrases(Enumerable.Range(0, 17).Select(index => $"word{index}").ToArray())).Message);
        Assert.Equal(16, ChannelVoiceStopWord.NormalizePhrases(Enumerable.Range(0, 16).Select(index => $"word{index}").ToArray())!.Length);
        Assert.Equal(40, ChannelVoiceStopWord.NormalizePhrases(["abcdefghi abcdefghi abcdefghi abcdefghij"])![0].Length);
        Assert.Equal(2, ChannelVoiceStopWord.EntryNamingAgent(["cancel", "Claudia stop", "claudia"], "Claudia"));
        Assert.Equal(1, ChannelVoiceStopWord.EntryNamingAgent(["claudia voice"], "Claudia Voice"));
        Assert.Null(ChannelVoiceStopWord.EntryNamingAgent(["claudia"], "Claudia Voice"));
        Assert.Null(ChannelVoiceStopWord.EntryNamingAgent(["claudias stop"], "Claudia"));
        Assert.Equal("Stop word 2 must not contain the agent’s name.", ChannelVoiceStopWord.AgentNameError(2));
    }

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
        Assert.True(ChannelVoiceStopWord.MayBeCommand(transcript, Default));
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, "Nova", Default));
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
        Assert.False(ChannelVoiceStopWord.IsCommand(transcript, "Nova", Default));

    [Fact]
    public void MultiWordAndAccentedNamesMatchAsWholeWords()
    {
        Assert.True(ChannelVoiceStopWord.IsCommand("Claudia Voice, stop.", "Claudia Voice", Default));
        Assert.False(ChannelVoiceStopWord.IsCommand("Claudia, stop.", "Claudia Voice", Default));
        Assert.True(ChannelVoiceStopWord.IsCommand("Zoë stop", "zoë", Default));
        Assert.False(ChannelVoiceStopWord.MayBeCommand("Nova, what's up?", Default));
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
