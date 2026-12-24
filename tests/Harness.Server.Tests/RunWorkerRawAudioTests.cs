using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed class RawAudioPromptMetrics : IProviderPromptMetricsCapability
    {
        internal List<HarnessAudioInput> Audio { get; } = [];
        internal ProviderContextDiagnosticException? Failure { get; init; }
        internal int? InvalidAudioCount { get; init; }
        internal bool RejectMixedInput { get; init; }
        internal bool RejectVideoInput { get; init; }
        internal Func<HarnessAudioInput, bool>? RejectAudioInput { get; init; }
        internal int VisualOnlyCounts { get; private set; }
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            GetOrchestrationMetadataAsync(provider, cancellationToken);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 8192), new(ProviderCompatibilityState.Compatible, null)));
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, CancellationToken cancellationToken) => throw new InvalidOperationException("Selected catalog required.");
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            HarnessToolChoice choice, IReadOnlyList<HarnessToolDefinition> tools, HarnessPromptMeasurementOptions options,
            CancellationToken cancellationToken)
        {
            foreach (var message in messages.Where(message => message.Audio is not null))
            {
                Audio.Add(message.Audio!);
                if (InvalidAudioCount is { } invalid) return Task.FromResult(invalid);
                if (Failure is not null) throw Failure;
                if (RejectAudioInput?.Invoke(message.Audio!) == true)
                    throw new ProviderContextDiagnosticException("The server rejected this sound.") { StatusCode = HttpStatusCode.BadRequest };
                if (RejectMixedInput && messages.Any(item => item.Video is not null))
                    throw new ProviderContextDiagnosticException("The actual model rejected this audio/video combination.") { StatusCode = HttpStatusCode.BadRequest };
            }
            if (RejectVideoInput && messages.Any(message => message.Video is not null))
                throw new ProviderContextDiagnosticException("The actual model rejected visual-only input.") { StatusCode = HttpStatusCode.BadRequest };
            if (messages.Any(message => message.Video is not null) && messages.All(message => message.Audio is null)) VisualOnlyCounts++;
            return Task.FromResult(100);
        }
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => throw new InvalidOperationException("No auxiliary completion in this fixture.");
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerRawAudioCases
    {
        [PostgreSqlTheory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task RejectedCombinationPreservesAdmittedModalitiesOnSameCurrentModel(bool cloakCapture, bool audioOnlyModel)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var (clip, wave) = await RawAudioInputTests.CreateAudioVideoClipAsync(TestContext.Current.CancellationToken);
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "av.mp4"), clip);
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "sound.wav"), wave);
                var prepared = await MediaViewTool.ReadSnapshotAsync("av.mp4", clip, true, true,
                    TestContext.Current.CancellationToken, supportsAudio: true);
                var service = new WorkerCloakTools { Bound = cloakCapture, Execute = (_, _) => Task.FromResult(prepared) };
                var metrics = new RawAudioPromptMetrics { RejectMixedInput = true, RejectVideoInput = audioOnlyModel };
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    if (++step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("av", cloakCapture ? CloakTools.CaptureName : MediaViewTool.Name, cloakCapture
                                ? CaptureArguments().Replace("\"image\"", "\"video\"") : "{\"path\":\"av.mp4\"}")],
                            new(null, null, null), HarnessFinishReason.ToolCalls));
                    var media = Assert.Single(request.Messages, message => message.HasMediaInput);
                    Assert.Equal(audioOnlyModel ? null : prepared.Video, media.Video);
                    Assert.Equal(audioOnlyModel ? prepared.Audio : null, media.Audio);
                    using var receipt = JsonDocument.Parse(media.Content!);
                    Assert.Equal(!audioOnlyModel, receipt.RootElement.GetProperty("model_video_input").GetBoolean());
                    Assert.Equal(audioOnlyModel, receipt.RootElement.GetProperty("model_audio_input").GetBoolean());
                    var admission = receipt.RootElement.GetProperty("media_input_admission");
                    Assert.Equal(audioOnlyModel ? "audio_only_accepted" : "visual_only_accepted", admission.GetProperty("status").GetString());
                    Assert.Equal(400, admission.GetProperty("http_status").GetInt32());
                    Assert.Contains("rejected this audio/video combination", admission.GetProperty("error").GetString());
                    return Task.FromResult(new HarnessTurnResult(null, null, "Visual evidence is usable; raw audio was retained with its rejected-combination receipt.", null,
                        [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsVideoToolResults: true, supportsAudioToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), cloakTools: service);
                Assert.Equal(audioOnlyModel ? 3 : 1, metrics.Audio.Count);
                Assert.Equal(audioOnlyModel ? 0 : 2, metrics.VisualOnlyCounts);
                Assert.Equal(clip, await File.ReadAllBytesAsync(Path.Combine(agentWorkspace, "av.mp4")));
                Assert.Equal(wave, await File.ReadAllBytesAsync(Path.Combine(agentWorkspace, "sound.wav")));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task DeferredRawAudioUsesActualAdmissionAndNextModelStepThenReleasesBytes()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var bytes = WaveAudioValidationTests.Wave(1, 16, 2);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "sound.wav"), bytes);
                var metrics = new RawAudioPromptMetrics();
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    step++;
                    if (step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("sound", MediaViewTool.Name, "{\"path\":\"sound.wav\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    if (step == 2)
                    {
                        var audio = Assert.Single(request.Messages, message => message.Audio is not null).Audio!;
                        Assert.Equal(Convert.ToBase64String(bytes), audio.Data);
                        return Task.FromResult(new HarnessTurnResult(null, null, "Observed the supplied raw sound.", null,
                            [new("files", FileTools.ListName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    Assert.Equal(3, step);
                    Assert.All(request.Messages, message => Assert.Null(message.Audio));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Finished.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsAudioToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                Assert.Equal(2, metrics.Audio.Count);
                Assert.All(metrics.Audio, audio => Assert.Equal(Convert.ToBase64String(bytes), audio.Data));
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_call_id='sound'", connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                var receipt = Assert.IsType<string>(await command.ExecuteScalarAsync());
                Assert.DoesNotContain(Convert.ToBase64String(bytes), receipt);
                using var parsed = JsonDocument.Parse(receipt);
                Assert.Equal("accepted", parsed.RootElement.GetProperty("media_input_admission").GetProperty("status").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A server that does not state its modalities refuses sound with an HTTP error. A model that takes none is named as
        // such and not asked again; one that refused only this file keeps the server's own error.
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AModelThatTakesNoSoundIsNamedOnceAndThenRefusedBeforeReading(bool refusesAllSound)
        {
            var rig = await NodeRigAsync();
            var fixture = rig.Fixture;
            try
            {
                var bytes = WaveAudioValidationTests.Wave(1, 16, 2);
                await File.WriteAllBytesAsync(Path.Combine(rig.Workspaces.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "sound.wav"), bytes);
                var file = Convert.ToBase64String(bytes);
                var metrics = new RawAudioPromptMetrics { RejectAudioInput = audio => refusesAllSound || audio.Data == file };
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    Assert.All(request.Messages, message => Assert.Null(message.Audio));
                    if (++step <= 2)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new($"sound-{step}", MediaViewTool.Name, "{\"path\":\"sound.wav\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    var results = request.Messages.Where(message => message.ToolCallId?.StartsWith("sound-", StringComparison.Ordinal) == true).Select(message => message.Content!).ToArray();
                    Assert.Equal(2, results.Length);
                    if (refusesAllSound)
                    {
                        Assert.All(results, result => Assert.Contains(NodeErrors.ModelLacksModality, result));
                        Assert.Contains("one second of silence", results[0]);
                        Assert.Contains("Nothing was read or sent", results[1]);
                    }
                    else Assert.All(results, result => Assert.Contains("The server rejected this sound.", result));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Finished.", null, [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsAudioToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, rig.Workspaces, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, nodeTools: rig.Service, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                Assert.Equal(3, step);
                // Each time the file, then silence; a model that takes no sound is asked once.
                Assert.Equal(refusesAllSound ? 2 : 4, metrics.Audio.Count);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(400, "rejected", false, false)]
        [InlineData(503, "unavailable", false, false)]
        [InlineData(503, "unavailable", false, true)]
        [InlineData(null, "unavailable", false, false)]
        [InlineData(null, "invalid_response", true, false)]
        public async Task CapturedAudioAdmissionFailurePreservesArtifactAndExactFailureCategory(int? httpStatus, string status, bool invalidCount, bool includeVideo)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var bytes = WaveAudioValidationTests.Wave();
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "captured.wav"), bytes);
                var raw = AudioMediaReader.Read("captured.wav", bytes);
                var service = new WorkerCloakTools
                {
                    Bound = true,
                    Execute = (_, _) => Task.FromResult(raw with
                    {
                        Video = includeVideo ? new("data:video/mp4;base64," + Convert.ToBase64String(MediaViewVideoTests.ClipBytes("mp4"))) : null,
                        Content = JsonSerializer.Serialize(new
                        {
                            captured = true,
                            artifacts = new[] { new { workspace_path = "captured.wav", media_type = "audio/wav" } },
                            model_audio_input = true,
                            audio_status = "Prepared raw sound."
                        })
                    })
                };
                var failure = new ProviderContextDiagnosticException(httpStatus is null
                    ? "Actual model audio admission timed out." : $"Actual model audio admission returned HTTP {httpStatus}.")
                { StatusCode = httpStatus is null ? null : (HttpStatusCode)httpStatus.Value };
                var metrics = new RawAudioPromptMetrics { Failure = invalidCount ? null : failure, InvalidAudioCount = invalidCount ? -1 : null };
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    if (++step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("capture", CloakTools.CaptureName, CaptureArguments().Replace("\"image\"", "\"audio\""))],
                            new(null, null, null), HarnessFinishReason.ToolCalls));
                    Assert.All(request.Messages, message => { Assert.Null(message.Audio); Assert.Null(message.Video); });
                    var output = Assert.Single(request.Messages, message => message.ToolCallId == "capture").Content!;
                    using var receipt = JsonDocument.Parse(output);
                    Assert.True(receipt.RootElement.GetProperty("captured").GetBoolean());
                    Assert.False(receipt.RootElement.GetProperty("model_audio_input").GetBoolean());
                    var admission = receipt.RootElement.GetProperty("media_input_admission");
                    Assert.Equal(status, admission.GetProperty("status").GetString());
                    Assert.Equal(invalidCount ? "Provider returned an invalid prompt-token count." : failure.Message, admission.GetProperty("error").GetString());
                    Assert.Equal("captured.wav", receipt.RootElement.GetProperty("artifacts")[0].GetProperty("workspace_path").GetString());
                    Assert.False(receipt.RootElement.TryGetProperty("transcript", out _));
                    return Task.FromResult(new HarnessTurnResult(null, null, "Raw capture is retained; model admission failed as reported.", null,
                        [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsAudioToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), cloakTools: service);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(agentWorkspace, "captured.wav")));
                Assert.Single(metrics.Audio);
                Assert.Equal(0, metrics.VisualOnlyCounts);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Video whose audio track pushes the pair over the media budget: the video alone is
        // supplied and the receipt says the audio was omitted for the budget (never silently).
        [PostgreSqlFact]
        public async Task VideoIsSuppliedWithAnExplicitNoteWhenItsAudioExceedsTheMediaBudget()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                var bytes = WaveAudioValidationTests.Wave();
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "captured.wav"), bytes);
                var raw = AudioMediaReader.Read("captured.wav", bytes);
                var video = new HarnessVideoInput("data:video/mp4;base64," + Convert.ToBase64String(MediaViewVideoTests.ClipBytes("mp4")));
                var service = new WorkerCloakTools
                {
                    Bound = true,
                    Execute = (_, _) => Task.FromResult(raw with
                    {
                        Video = video,
                        Audio = raw.Audio! with { Data = new string('A', HarnessProviderLimits.MaxMediaInputBytes) },
                        Content = JsonSerializer.Serialize(new
                        {
                            captured = true,
                            artifacts = new[] { new { workspace_path = "captured.wav", media_type = "audio/wav" } },
                            model_audio_input = true,
                            audio_status = "Prepared raw sound."
                        })
                    })
                };
                var metrics = new RawAudioPromptMetrics();
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    if (++step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("capture", CloakTools.CaptureName, CaptureArguments().Replace("\"image\"", "\"video\""))],
                            new(null, null, null), HarnessFinishReason.ToolCalls));
                    var media = Assert.Single(request.Messages, message => message.HasMediaInput);
                    Assert.Equal(video, media.Video);
                    Assert.Null(media.Audio);
                    using var receipt = JsonDocument.Parse(media.Content!);
                    Assert.True(receipt.RootElement.GetProperty("model_video_input").GetBoolean());
                    Assert.False(receipt.RootElement.GetProperty("model_audio_input").GetBoolean());
                    Assert.Contains("Audio was omitted", receipt.RootElement.GetProperty("audio_status").GetString());
                    var admission = receipt.RootElement.GetProperty("media_input_admission");
                    Assert.Equal("audio_omitted_over_budget", admission.GetProperty("status").GetString());
                    Assert.Contains("media budget", admission.GetProperty("note").GetString());
                    return Task.FromResult(new HarnessTurnResult(null, null, "The video was inspected; its audio was omitted for the budget.", null,
                        [], new(null, null, null), HarnessFinishReason.Completed));
                }, supportsVideoToolResults: true, supportsAudioToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100), cloakTools: service);
                Assert.Equal(2, step);
                Assert.Empty(metrics.Audio);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
