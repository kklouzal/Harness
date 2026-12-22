using Xunit;

namespace Harness.Server.Tests;

// Incremental speech (docs/channels.md#incremental-speech): cutting a reply into pieces that are safe to synthesize on
// their own, and a running run's reply as the delivery reads it.
public sealed class ChannelVoiceSpeechTests
{
    private static string[] Whole(string text) => [.. ChannelVoiceOutboxWorker.Pieces(text)];

    // The same text fed one character at a time: pieces are released as soon as their end is certain.
    private static string[] Streamed(string text)
    {
        var segmenter = new VoiceSpeechSegmenter();
        var pieces = new List<VoiceSpeechSegmenter.Piece>();
        foreach (var character in text) segmenter.Append(character.ToString(), pieces);
        segmenter.Flush(pieces);
        return [.. pieces.Select(piece => piece.Text)];
    }

    public static TheoryData<string, string[]> Cuts => new()
    {
        // Sentences; the last one is spoken whatever its length.
        { "Mount Everest is the tallest mountain on Earth. It sits in the Himalayas on the border of Nepal. Shall I go on?",
            ["Mount Everest is the tallest mountain on Earth.", "It sits in the Himalayas on the border of Nepal.", "Shall I go on?"] },
        // A tiny fragment is spoken with what follows.
        { "Sure! Here is how photosynthesis works in plants.", ["Sure! Here is how photosynthesis works in plants."] },
        // Abbreviations, initials and a year do not end a sentence by themselves.
        { "Dr. Smith moved to the U.S. in 1999. He works at St. Mary's Hospital now, e.g. on weekends.",
            ["Dr. Smith moved to the U.S. in 1999.", "He works at St. Mary's Hospital now, e.g. on weekends."] },
        // Decimals, a host name and a file name.
        { "Pi is about 3.14159 and e is 2.718. See example.com/docs or open notes.txt for more details today.",
            ["Pi is about 3.14159 and e is 2.718.", "See example.com/docs or open notes.txt for more details today."] },
        // A numbered list: the number is not a sentence, each line is a piece once it is long enough.
        { "Here are the steps:\n1. Open the settings page now.\n2. Choose your voice.",
            ["Here are the steps:\n1. Open the settings page now.", "2. Choose your voice."] },
        // Inline code and a fenced block are never cut inside.
        { "Run this command now: `git commit -m \"fix. it\"` and then push. After that you are done.",
            ["Run this command now: `git commit -m \"fix. it\"` and then push.", "After that you are done."] },
        { "Here is the code you asked for.\n```\nprint('a. b')\nx = 1\n```\nThat is all.",
            ["Here is the code you asked for.", "```\nprint('a. b')\nx = 1\n```", "That is all."] },
        // A quotation that ends mid-sentence, and one that ends its sentence.
        { "\"Stop.\" he said quietly to the others. She answered, \"We really must go now.\" Then they left.",
            ["\"Stop.\" he said quietly to the others.", "She answered, \"We really must go now.\"", "Then they left."] },
        // Lines with nothing to say are dropped; an ellipsis mid-sentence is not an end.
        { "The answer is forty two, as you know.\n\n***\n\n---\n\nWell... maybe that is not quite everything.",
            ["The answer is forty two, as you know.", "Well... maybe that is not quite everything."] },
        { "Is that really true?! Yes, it certainly is true…  And there is more to say about it.",
            ["Is that really true?! Yes, it certainly is true…", "And there is more to say about it."] },
    };

    [Theory]
    [MemberData(nameof(Cuts))]
    public void ReplyTextIsCutAtSentenceEndsThatAreSafeForSpeech(string text, string[] expected)
    {
        Assert.Equal(expected, Whole(text));
        Assert.Equal(expected, Streamed(text));
    }

    // A long code block is cut at a space wherever the limit falls, also between the start of the line that closes it and
    // that line's end: the text after the block is cut into sentences again.
    [Fact]
    public void TextAfterALongCodeBlockIsCutIntoSentencesWhereverTheBlockWasCut()
    {
        for (var length = 280; length <= 330; length++)
        {
            var text = "```\n" + string.Concat(Enumerable.Repeat("call(value); ", 30))[..length] + "\n```\n"
                + "That block is the first example. Here is what it does for you. It calls the function.";
            foreach (var pieces in new[] { Whole(text), Streamed(text) })
                Assert.Equal(["Here is what it does for you.", "It calls the function."], pieces[^2..]);
        }
    }

    [Fact]
    public void ALongSentenceIsCutAtAClauseOrASpaceAndNothingIsLost()
    {
        var clause = string.Join(' ', Enumerable.Repeat("alpha beta gamma delta,", 20)) + " and finally the end.";
        var pieces = Whole(clause);
        Assert.True(pieces.Length >= 2);
        Assert.All(pieces, piece => Assert.InRange(piece.Length, VoiceSpeechSegmenter.MinimumPieceCharacters,
            VoiceSpeechSegmenter.MaximumPieceCharacters));
        Assert.All(pieces[..^1], piece => Assert.EndsWith(",", piece, StringComparison.Ordinal));
        Assert.Equal(clause, string.Join(' ', pieces));

        var words = string.Join(' ', Enumerable.Repeat("word", 200));
        pieces = Whole(words);
        Assert.All(pieces, piece => Assert.InRange(piece.Length, 1, VoiceSpeechSegmenter.MaximumPieceCharacters));
        Assert.Equal(words, string.Join(' ', pieces));
        Assert.Equal(pieces, Streamed(words));

        // No space at all, and a surrogate pair on the cut.
        var solid = new string('x', VoiceSpeechSegmenter.MaximumPieceCharacters - 1) + "😀" + new string('y', 50);
        pieces = Whole(solid);
        Assert.Equal(solid, string.Concat(pieces));
        Assert.All(pieces, piece => Assert.False(char.IsHighSurrogate(piece[^1])));
    }

    [Fact]
    public void UnfinishedTextWaitsForItsSentenceEndHoweverLongItTakes()
    {
        // An underrun waits at a sentence end: nothing but the end of a sentence, a line or the reply releases text.
        var segmenter = new VoiceSpeechSegmenter();
        var pieces = new List<VoiceSpeechSegmenter.Piece>();
        segmenter.Append("Sure! Let me explain how the whole thing works, step by step, starting with", pieces);
        Assert.Empty(pieces);
        segmenter.Append(" the first part. Then", pieces);
        Assert.Equal(["Sure! Let me explain how the whole thing works, step by step, starting with the first part."],
            pieces.Select(piece => piece.Text));
    }

    [Fact]
    public void ASegmentGrowsWithThePreviousOnesAudioAndShrinksWithTheSlowestMeasuredSynthesis()
    {
        // 4.9 s of audio, synthesized at 11 ms a character: 0.6 x 4,900 / 11 = 267 characters may follow.
        Assert.Equal(267, ChannelVoiceOutboxWorker.SegmentRoom(4_900, 11));
        // Slower synthesis, smaller segments; longer audio, larger ones, up to paragraph size.
        Assert.Equal(98, ChannelVoiceOutboxWorker.SegmentRoom(4_900, 30));
        Assert.Equal(ChannelVoiceOutboxWorker.MaximumSegmentCharacters, ChannelVoiceOutboxWorker.SegmentRoom(18_000, 11));
        // Before any measurement: the conservative rate.
        Assert.Equal((int)(0.6 * 4_900 / ChannelVoiceOutboxWorker.AssumedSynthesisMsPerCharacter),
            ChannelVoiceOutboxWorker.SegmentRoom(4_900, 0));
    }

    [Fact]
    public void ASegmentsAudioLengthIsReadFromItsWaveHeader()
    {
        var path = Path.GetTempFileName();
        try
        {
            // 24 kHz, 16-bit mono (48,000 bytes a second) with a LIST chunk before the data: 1.5 s.
            static byte[] Chunk(string id, byte[] body) =>
                [.. System.Text.Encoding.ASCII.GetBytes(id), .. BitConverter.GetBytes((uint)body.Length), .. body,
                    .. body.Length % 2 == 1 ? new byte[1] : []];
            byte[] format = [1, 0, 1, 0, .. BitConverter.GetBytes(24_000u), .. BitConverter.GetBytes(48_000u), 2, 0, 16, 0];
            byte[] wave = [.. "WAVE"u8, .. Chunk("fmt ", format), .. Chunk("LIST", [1, 2, 3]), .. Chunk("data", new byte[72_000])];
            File.WriteAllBytes(path, [.. "RIFF"u8, .. BitConverter.GetBytes((uint)wave.Length), .. wave]);
            Assert.Equal(1_500, ChannelVoiceOutboxWorker.WaveDurationMs(path));
            // A streamed WAV whose data size is unknown: the rest of the file is the audio.
            var streamed = File.ReadAllBytes(path);
            BitConverter.GetBytes(uint.MaxValue).CopyTo(streamed, streamed.Length - 72_000 - 4);
            File.WriteAllBytes(path, streamed);
            Assert.Equal(1_500, ChannelVoiceOutboxWorker.WaveDurationMs(path));
            // Not a WAV (another format, or text from a test provider): unknown.
            File.WriteAllText(path, "speech:Hello there.");
            Assert.Null(ChannelVoiceOutboxWorker.WaveDurationMs(path));
        }
        finally { File.Delete(path); }
    }

    private static List<string?> Drain(ChannelVoiceLiveReply reply)
    {
        var items = new List<string?>();
        while (reply.TryTake(out var item)) items.Add(item.Text);
        return items;
    }

    private static ChannelVoiceLiveReply Reply() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void ARunningReplyReleasesPiecesAsTheyEndAndAsksForItsDeliveryOnce()
    {
        var reply = Reply();
        // A turn that only called a tool has nothing to say: no delivery yet.
        Assert.False(reply.EndTurn(kept: true));
        Assert.False(reply.Append("Let me check the weather for you."));
        Assert.Null(reply.FirstText);
        // The next character confirms the sentence end.
        Assert.True(reply.Append(" One mo"));
        Assert.Equal("Let me check the weather for you.", reply.FirstText);
        Assert.False(reply.Append("ment please."));
        // A kept turn (its tool calls follow): the tail is spoken, then the clips of those calls.
        reply.ToolCall("call-1");
        Assert.False(reply.EndTurn(kept: true));
        Assert.True(reply.TryPeek(out var first) && first.Calls is null);
        Assert.Equal(["Let me check the weather for you.", "One moment please.", null], Drain(reply));
        Assert.False(reply.Append("It is sunny in Berlin today. Enjoy"));
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["It is sunny in Berlin today.", "Enjoy"], Drain(reply));
    }

    [Fact]
    public void ARepeatedAttemptIsNotSpokenTwice()
    {
        // The same text again (a resumed run shows its partial again), then its continuation.
        var reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndStream();
        reply.Resumed();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.Append("ge city on the Seine.");
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris.", "It is a large city on the Seine."], Drain(reply));

        // A regenerated turn that differs after the spoken sentence: speech resumes at the piece boundary.
        reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndTurn(kept: false);
        reply.Append("The capital of France is Paris. Its population ");
        reply.EndTurn(kept: false);
        reply.Append("The capital of France is Paris. Its population is two million.");
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris.", "Its population is two million."], Drain(reply));

        // One that differs inside the spoken sentence says its own sentence; what was said stays said.
        reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndTurn(kept: false);
        reply.Append("The capital of Germany is Berlin. It is large.");
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris.", "The capital of Germany is Berlin.", "It is large."], Drain(reply));

        // A discarded attempt that is never repeated leaves its unspoken tail unsaid when the run fails.
        reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndStream();
        reply.DropTail();
        reply.Add("Harness could not complete that request.");
        Assert.Equal(["The capital of France is Paris.", "Harness could not complete that request."], Drain(reply));
    }

    [Theory]
    [InlineData("<tool_call>{\"name\": \"web_search\", \"arguments\": {\"query\": \"weather\"}}</tool_call>", null)]
    [InlineData("I will look that up for you now. <tool_call>{\"name\": \"web_search\"}</tool_call>", "I will look that up for you now.")]
    public void ADiscardedAttemptIsNotSpokenWhenTheNextOneOnlyCallsATool(string discarded, string? spoken)
    {
        // A tool call written as text is corrected, and the next attempt makes the real call without writing anything.
        var reply = Reply();
        reply.Append(discarded);
        reply.EndTurn(kept: false);
        reply.ToolCall("call-1");
        reply.EndTurn(kept: true);
        Assert.Equal(spoken is null ? [null] : [spoken, null], Drain(reply));
        reply.Append("It is sunny in Berlin right now. Enjoy the day");
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["It is sunny in Berlin right now.", "Enjoy the day"], Drain(reply));
    }

    [Fact]
    public void OnlyWhatTheLastAttemptWroteIsTheReply()
    {
        // The kept attempt repeated the start of the discarded one and ended there.
        var reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndTurn(kept: false);
        reply.Append("The capital of France is Paris. It is");
        reply.EndTurn(kept: true);
        Assert.Equal(["The capital of France is Paris.", "It is"], Drain(reply));

        // The same when the run ends with that attempt; its stream is ended twice (a run's end and its recovery).
        reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndTurn(kept: false);
        reply.Append("The capital of France is Paris. It is");
        reply.EndStream();
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris.", "It is"], Drain(reply));

        // A discarded attempt that nothing followed is not the reply either.
        reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndTurn(kept: false);
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris."], Drain(reply));
    }

    [Fact]
    public void AnAttemptIsComparedFromItsFirstVisibleCharacter()
    {
        // The first attempt's leading line break came in a delta of its own; the resumed run shows its partial again in one.
        var reply = Reply();
        Assert.False(reply.Append("\n"));
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndStream();
        reply.Resumed();
        reply.Append("\nThe capital of France is Paris. It is a lar");
        reply.Append("ge city on the Seine.");
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["The capital of France is Paris.", "It is a large city on the Seine."], Drain(reply));
    }

    [Fact]
    public void NothingTheStreamDeliversAfterTheRunsEndWasReadIsSpoken()
    {
        // A cancellation is durable, and the stream ended, before the run's worker has stopped its provider call.
        var reply = Reply();
        reply.Append("The capital of France is Paris. It is a lar");
        reply.EndStream();
        reply.DropTail();
        reply.Append("ge city on the Seine. And it has many museums.");
        reply.ToolCall("call-1");
        Assert.False(reply.EndTurn(kept: true));
        Assert.Equal(["The capital of France is Paris."], Drain(reply));
    }

    [Fact]
    public void ATurnThatStartsLikeMarkupIsSpokenOnlyIfTheRunKeepsIt()
    {
        var reply = Reply();
        Assert.False(reply.Append("<tool_call>{\"name\": \"web_search\", \"arguments\": {\"query\": \"weather. Today in Berlin\"}}"));
        Assert.False(reply.Append("</tool_call> "));
        // Rejected as a tool call written as text: nothing of it is spoken, and the corrected turn is.
        Assert.False(reply.EndTurn(kept: false));
        Assert.Empty(Drain(reply));
        Assert.True(reply.Append("It is sunny in Berlin right now. Enjoy the day"));
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["It is sunny in Berlin right now.", "Enjoy the day"], Drain(reply));

        // The same kind of start that turns out to be the reply is spoken when the turn is settled.
        reply = Reply();
        Assert.False(reply.Append("{\"a\": 1} is the JSON you asked for. Anything else?"));
        Assert.Empty(Drain(reply));
        reply.EndStream();
        reply.Finish();
        Assert.Equal(["{\"a\": 1} is the JSON you asked for.", "Anything else?"], Drain(reply));
    }

    [Fact]
    public async Task TheVoiceSideHearsARunsReplyTextNotItsReasoningAndKeepsNothingOfRunsThatNeverSpeak()
    {
        using var stream = new AssistantDeltaBroadcaster();
        using var wake = new ChannelVoiceOutboxWakeSignal();
        var replies = new ChannelVoiceLiveReplies(wake, stream);
        var (owner, conversation, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Assert.True(stream.Start(owner, conversation, run));
        stream.PublishReasoning(owner, conversation, run, "The user wants the weather. I should answer briefly. Then stop.");
        Assert.Empty(replies.TakeBeginRequests());
        stream.Publish(owner, conversation, run, "It is sunny in Berlin right now. Enjoy");
        // The first complete piece wakes the voice outbox worker, which decides whether the run is a voice turn.
        Assert.True(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        var request = Assert.Single(replies.TakeBeginRequests());
        Assert.Equal("It is sunny in Berlin right now.", request.FirstText);
        Assert.Empty(replies.BegunRuns());
        Assert.Null(replies.Find(run));
        request.MarkBegun();
        Assert.Equal([run], replies.BegunRuns());
        Assert.Same(request, replies.Find(run));
        // Not a voice turn, or its delivery is over: nothing more of the run is kept.
        replies.Drop(request);
        Assert.Empty(replies.BegunRuns());
        stream.Publish(owner, conversation, run, " the day. There is more to come here.");
        stream.Complete(owner, conversation, run);
        Assert.Empty(replies.TakeBeginRequests());
        Assert.False(request.TryTake(out _));

        // A run that ends before a piece is complete is left to the terminal projection.
        var other = Guid.NewGuid();
        Assert.True(stream.Start(owner, conversation, other));
        stream.Publish(owner, conversation, other, "Yes.");
        stream.Complete(owner, conversation, other);
        Assert.Empty(replies.TakeBeginRequests());
        Assert.False(await wake.WaitAsync(TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public void ARunningReplySharesTheSpokenLimitAndEndsAtTheShorteningNotice()
    {
        var reply = Reply();
        var sentence = "This sentence is exactly fifty characters long ok. ";
        for (var index = 0; index < 120; index++) reply.Append(sentence);
        reply.EndStream();
        reply.Finish();
        var items = Drain(reply);
        Assert.Equal("The response was shortened for voice. The full response is available in the Harness transcript.", items[^1]);
        Assert.InRange(items.Sum(item => item!.Length), 3_000, ChannelVoiceOutboxWorker.MaxSpokenResponseCharacters);
        Assert.All(items[..^1], item => Assert.Equal(sentence.Trim(), item));
    }
}
