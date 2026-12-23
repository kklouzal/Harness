using System.Diagnostics;
using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RawAudioInputTests
{
    [Fact]
    public async Task SavedWaveSuppliesOriginalBytesWithoutTranscriptionOrDurableAudio()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-audio-view-");
        try
        {
            var bytes = WaveAudioValidationTests.Wave(3, 32, 2);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "music.wav"), bytes);
            var result = await MediaViewTool.ReadAsync("music.wav", workspace.FullName, false, false,
                TestContext.Current.CancellationToken, supportsAudio: true);
            Assert.True(result.Success);
            Assert.Equal(Convert.ToBase64String(bytes), result.Audio!.Data);
            Assert.Equal("wav", result.Audio.Format);
            Assert.Equal(bytes, result.MediaPreview!.Content);
            Assert.Null(result.Image);
            Assert.Null(result.Video);
            Assert.DoesNotContain(result.Audio.Data, JsonSerializer.Serialize(result));
            Assert.Contains("no speech transcription", result.Content);
            await Assert.ThrowsAsync<InvalidOperationException>(() => MediaViewTool.ReadAsync("music.wav",
                workspace.FullName, true, true, TestContext.Current.CancellationToken));
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "invalid.wav"), bytes[..^1]);
            await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("invalid.wav", workspace.FullName,
                false, false, TestContext.Current.CancellationToken, supportsAudio: true));
        }
        finally { workspace.Delete(true); }
    }

    [Theory]
    [InlineData(6, 8)]
    [InlineData(0x1234, 0)]
    public void NewRawInputRejectsOpaqueCodecWithoutNarrowingSpeechStreaming(ushort codec, ushort bits)
    {
        var bytes = WaveAudioValidationTests.Wave(codec, bits);
        var speechValidation = new WaveAudioValidation();
        speechValidation.Consume(bytes);
        speechValidation.Complete();
        Assert.False(speechValidation.IsUncompressed);
        var error = Assert.Throws<IOException>(() => AudioMediaReader.Read("compressed.wav", bytes));
        Assert.Contains("codec boundary", error.Message);
        Assert.Contains("Prepare", error.Message);
    }

    [Fact]
    public void MixedVideoAudioGenerationAndExactCounterUseIdenticalActualContent()
    {
        var audio = new HarnessAudioInput(Convert.ToBase64String(WaveAudioValidationTests.Wave()));
        HarnessMessage[] messages =
        [
            HarnessMessage.User("Describe the music and action."),
            HarnessMessage.Assistant(null, [new("av", CloakTools.CaptureName, "{}")]),
            HarnessMessage.ToolResult("av", "captured media receipt", video: new("data:video/mp4;base64,AAAA"), audio: audio)
        ];
        using var generation = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("actual-model", messages, true, 64));
        using var counting = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("actual-model", messages, "auto"));
        Assert.True(JsonElement.DeepEquals(generation.RootElement.GetProperty("messages"), counting.RootElement.GetProperty("messages")));
        var supplement = generation.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content");
        Assert.Single(supplement.EnumerateArray(), part => part.GetProperty("type").GetString() == "video_url");
        var raw = Assert.Single(supplement.EnumerateArray(), part => part.GetProperty("type").GetString() == "input_audio").GetProperty("input_audio");
        Assert.Equal(audio.Data, raw.GetProperty("data").GetString());
        Assert.Equal("wav", raw.GetProperty("format").GetString());
        Assert.DoesNotContain(audio.Data, JsonSerializer.Serialize(messages));
        Assert.DoesNotContain("transcript", supplement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PendingAudioSurvivesContextProjectionAndReleasesAfterOneStep()
    {
        var audio = new HarnessAudioInput(Convert.ToBase64String(WaveAudioValidationTests.Wave()));
        var original = new List<HarnessMessage>
        {
            HarnessMessage.User("Listen."), HarnessMessage.Assistant(null, [new("sound", MediaViewTool.Name, "{}")]),
            HarnessMessage.ToolResult("sound", "audio receipt", audio: audio).WithSource(Guid.NewGuid())
        };
        Assert.Same(audio, original[2].WithContent("same evidence").Audio);
        Assert.Equal(2, HarnessReasoningReplay.LastUserBoundary(original));
        var projected = original.Select(message => message.HasMediaInput
            ? HarnessMessage.ToolResult(message.ToolCallId!, message.Content!).WithSource(message.SourceMessageId!.Value) : message).ToList();
        MediaViewTool.PreservePendingMedia(original, projected);
        Assert.Same(audio, projected[2].Audio);
        MediaViewTool.ReleaseMedia(projected);
        Assert.All(projected, message => Assert.Null(message.Audio));
        Assert.Equal(original[2].SourceMessageId, projected[2].SourceMessageId);
        Assert.Equal("audio receipt", projected[2].Content);
        Assert.DoesNotContain(audio.Data, JsonSerializer.Serialize(projected));
    }

    [Fact]
    public void CombinedMediaBudgetIsAtomicAndIncludesAudio()
    {
        var budget = new MediaViewBudget();
        Assert.Throws<MediaViewBudgetExceededException>(() => budget.Reserve(new HarnessToolResult("receipt", true,
            Video: new(new string('A', 14 * 1024 * 1024)), Audio: new(new string('A', 15 * 1024 * 1024)))));
        var reservation = budget.Reserve(new HarnessToolResult("receipt", true,
            Audio: new(new string('A', HarnessProviderLimits.MaxMediaInputBytes))));
        Assert.Throws<MediaViewBudgetExceededException>(() => budget.Reserve(new HarnessToolResult("receipt", true, Audio: new("A"))));
        budget.Release(reservation);
        budget.Reserve(new HarnessToolResult("receipt", true, Audio: new("AAAA")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public async Task NativeAudioFactsPrecludeUnsupportedModelsWhileUnknownModelsRequireActualAdmission(bool? declared, bool potential)
    {
        var provider = TensorFoldContextServiceTests.Provider() with { Type = ProviderTypes.Vllm };
        var executor = new OpenAiHttpProviderTurnExecutor(provider.Type, new NoGeneration(),
            supportsAudioToolResults: true,
            resolveProfile: (_, _) => Task.FromResult(ProviderThinkingProfile.Unknown with { SupportsAudio = declared }));
        Assert.Equal(potential, (await executor.GetModelSupportAsync(provider, TestContext.Current.CancellationToken)).Audio);
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { capabilities = new { audio = declared } }));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.Vllm, metadata.RootElement);
        Assert.Equal(declared, profile.SupportsAudio);
        if (declared == false)
        {
            HarnessMessage[] messages = [HarnessMessage.User("Listen"),
                HarnessMessage.Assistant(null, [new("a", MediaViewTool.Name, "{}")]),
                HarnessMessage.ToolResult("a", "receipt", audio: new("AAAA"))];
            Assert.Throws<ProviderUnavailableException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                provider.Model, messages, false, 1, thinkingProfile: profile));
        }
    }

    [Fact]
    public void NativeCodexCannotSilentlyDropRawAudio()
    {
        var result = new HarnessToolResult("receipt", true, Audio: new("AAAA"));
        Assert.Throws<ProviderProtocolException>(() => CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromResult(result));
        Assert.Throws<UnsupportedProviderCapabilityException>(() => CodexMessageTranslator.Translate(
            [HarnessMessage.User("Listen"), HarnessMessage.Assistant(null, [new("a", MediaViewTool.Name, "{}")]),
                HarnessMessage.ToolResult("a", "receipt", audio: result.Audio)], false));
    }

    [Theory]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.TensorFold)]
    public async Task ActualHttpCountersCarryRawWaveAndPreserveProviderRejection(string type)
    {
        var audio = new HarnessAudioInput(Convert.ToBase64String(WaveAudioValidationTests.Wave()));
        HarnessMessage[] messages = [HarnessMessage.User("Analyze sound"),
            HarnessMessage.Assistant(null, [new("a", MediaViewTool.Name, "{\"path\":\"sound.wav\"}")]),
            HarnessMessage.ToolResult("a", "audio receipt", audio: audio)];
        var reject = false;
        var factory = new TensorFoldTestHttpClientFactory(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/prefix/version")
                return TensorFoldTestHttpClientFactory.Json("{\"version\":\"0.31.0\"}");
            Assert.Equal(type == ProviderTypes.Vllm ? "/prefix/tokenize" : "/prefix/v1/tokenize", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var raw = body.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content")
                .EnumerateArray().Single(part => part.GetProperty("type").GetString() == "input_audio").GetProperty("input_audio");
            Assert.Equal(audio.Data, raw.GetProperty("data").GetString());
            Assert.Equal("wav", raw.GetProperty("format").GetString());
            return reject ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                : type == ProviderTypes.TensorFold ? TensorFoldTestHttpClientFactory.TokenCount(123)
                : TensorFoldTestHttpClientFactory.Json("{\"count\":123}");
        });
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        var provider = TensorFoldContextServiceTests.Provider("http://provider.invalid/prefix/") with { Type = type };
        var shared = new OpenAiCompatibleContextService(factory, discovery);
        Task<int> Count() => type == ProviderTypes.Vllm
            ? shared.CountVllmPromptTokensAsync(provider, messages, "auto", TestContext.Current.CancellationToken)
            : new TensorFoldContextService(shared, discovery).CountPromptTokensAsync(provider, messages,
                HarnessToolChoice.Auto, HarnessToolCatalog.All, TestContext.Current.CancellationToken);
        Assert.Equal(123, await Count());
        reject = true;
        var failure = await Assert.ThrowsAsync<ProviderContextDiagnosticException>(Count);
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.DoesNotContain(factory.Requests, request => request.Path.EndsWith("chat/completions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AudioVideoClipPreservesVideoAndSuppliesDecodedAudioWhenBothAreSupported()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-av-view-");
        try
        {
            var (original, wave) = await CreateAudioVideoClipAsync(TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "av.mp4"), original);
            var result = await MediaViewTool.ReadAsync("av.mp4", workspace.FullName, true, true,
                TestContext.Current.CancellationToken, supportsAudio: true);
            Assert.Equal("data:video/mp4;base64," + Convert.ToBase64String(original), result.Video!.DataUrl);
            var decoded = Convert.FromBase64String(result.Audio!.Data);
            var validation = new WaveAudioValidation();
            validation.Consume(decoded);
            validation.Complete();
            Assert.True(decoded.AsSpan(decoded.Length - (wave.Length - 44)).SequenceEqual(wave.AsSpan(44)));
            var audioOnly = await MediaViewTool.ReadAsync("av.mp4", workspace.FullName, false, false,
                TestContext.Current.CancellationToken, supportsAudio: true);
            Assert.Null(audioOnly.Video);
            Assert.NotNull(audioOnly.Audio);
            Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(workspace.FullName, "av.mp4")));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task AmbiguousAudioTracksDoNotSuppressUsableVideoOrSelectAMix()
    {
        var (clip, _) = await CreateAudioVideoClipAsync(TestContext.Current.CancellationToken, audioTracks: 2);
        var result = await MediaViewTool.ReadSnapshotAsync("languages.mp4", clip, false, true,
            TestContext.Current.CancellationToken, supportsAudio: true);
        Assert.Equal("data:video/mp4;base64," + Convert.ToBase64String(clip), result.Video!.DataUrl);
        Assert.Null(result.Audio);
        using var receipt = JsonDocument.Parse(result.Content);
        Assert.Equal("ambiguous_audio_tracks", receipt.RootElement.GetProperty("audio_preparation").GetProperty("status").GetString());
        Assert.Contains("No track was silently selected or mixed", receipt.RootElement.GetProperty("audio_preparation").GetProperty("remedy").GetString());
        Assert.True(receipt.RootElement.GetProperty("model_video_input").GetBoolean());
        await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadSnapshotAsync("languages.mp4", clip, false, false,
            TestContext.Current.CancellationToken, supportsAudio: true));
    }

    internal static async Task<(byte[] Clip, byte[] Wave)> CreateAudioVideoClipAsync(CancellationToken token, int audioTracks = 1)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-av-fixture-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "video.mp4"), MediaViewVideoTests.ClipBytes("mp4"));
            // Match the video's full one-second lifetime: a two-frame WAV can
            // end muxing before the copied H.264 reorder queue emits a packet.
            var wave = new byte[44 + 24_000 * 4];
            WaveAudioValidationTests.Wave(1, 16, 2).AsSpan(0, 44).CopyTo(wave);
            BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), (uint)wave.Length - 8);
            BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), (uint)wave.Length - 44);
            ReadOnlySpan<byte> stereoFrames = [0xe8, 0x03, 0x18, 0xfc, 0xd0, 0x07, 0x30, 0xf8];
            for (var offset = 44; offset < wave.Length; offset += stereoFrames.Length)
                stereoFrames.CopyTo(wave.AsSpan(offset));
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "sound.wav"), wave);
            var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var argument in new[] { "-v", "error", "-nostdin", "-i", Path.Combine(workspace.FullName, "video.mp4"),
                "-i", Path.Combine(workspace.FullName, "sound.wav"), "-map", "0:v:0" }) start.ArgumentList.Add(argument);
            for (var track = 0; track < audioTracks; track++)
            {
                start.ArgumentList.Add("-map");
                start.ArgumentList.Add("1:a:0");
            }
            foreach (var argument in new[] { "-c:v", "copy", "-c:a", "flac", "-strict", "experimental", "-shortest", Path.Combine(workspace.FullName, "av.mp4") })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            using var cancellation = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* The owned fixture process already exited. */ }
            });
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(CancellationToken.None);
            token.ThrowIfCancellationRequested();
            Assert.True(process.ExitCode == 0, await errors);
            var original = await File.ReadAllBytesAsync(Path.Combine(workspace.FullName, "av.mp4"));
            return (original, wave);
        }
        finally { workspace.Delete(true); }
    }

    private sealed class NoGeneration : IOpenAiCompatibleToolChat
    {
        public Task<HarnessTurnResult> CompleteChatAsync(ProviderConfig provider, HarnessTurnRequest request,
            CancellationToken cancellationToken) => throw new InvalidOperationException("Capability inspection must not generate.");
    }
}
