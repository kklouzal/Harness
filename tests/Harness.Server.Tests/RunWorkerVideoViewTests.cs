using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>
    /// These put a fake ffprobe first on PATH, which any media read running meanwhile in another class would run too,
    /// so they run with the other process-environment tests, alone.
    /// </summary>
    [Collection("Process environment tests")]
    public sealed class MediaCleanup
    {
        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task VideoPreparationAndSnapshotCleanupFailureRemainInDurableAndProviderReceipts(bool inline)
        {
            var fixture = await CreateFixture();
            MediaCleanupProbe? probe = null;
            try
            {
                probe = new MediaCleanupProbe(cancel: false);
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var source = Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "cleanup.mp4");
                var bytes = MediaViewVideoTests.ClipBytes("mp4");
                await File.WriteAllBytesAsync(source, bytes);
                string? suppliedReceipt = null;
                var steps = 0;
                var metrics = new MediaFailureReceiptMetrics();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    steps++;
                    if (inline)
                    {
                        var result = await request.OrderedToolCallback!(new(new("cleanup-view", MediaViewTool.Name,
                            "{\"path\":\"cleanup.mp4\"}"), []), token);
                        Assert.False(result.Success);
                        Assert.Null(result.Image);
                        Assert.Null(result.Video);
                        Assert.Null(result.Audio);
                        suppliedReceipt = result.Content;
                    }
                    else if (steps == 1)
                        return new(null, null, null, null,
                            [new("cleanup-view", MediaViewTool.Name, "{\"path\":\"cleanup.mp4\"}")],
                            new(null, null, null), HarnessFinishReason.ToolCalls);
                    else
                    {
                        Assert.Equal(2, steps);
                        suppliedReceipt = Assert.Single(request.Messages,
                            message => message.Kind == HarnessMessageKind.ToolResult).Content;
                        Assert.All(request.Messages, message => Assert.False(message.HasMediaInput));
                    }
                    return new(inline ? "cleanup-thread" : null, inline ? "cleanup-turn" : null,
                        "The video could not be prepared; cleanup also failed.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                }, supportsVideoToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: inline
                        ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                        : ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: inline ? null : metrics,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));

                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("execution_failed", tool.Status);
                Assert.Null(tool.ExitCode);
                Assert.Equal(suppliedReceipt, tool.ProviderResultContent);
                Assert.Contains("Media preparation failed", tool.Error, StringComparison.Ordinal);
                Assert.Contains("Snapshot cleanup also failed", tool.Error, StringComparison.Ordinal);
                Assert.InRange(tool.Error!.Length, 1, ExecTool.MaxErrorLength);
                using var receipt = JsonDocument.Parse(suppliedReceipt!);
                Assert.Equal(tool.Error, receipt.RootElement.GetProperty("error").GetString());
                Assert.DoesNotContain(MediaCleanupProbe.ForeignDiagnostic, suppliedReceipt!, StringComparison.Ordinal);
                Assert.DoesNotContain("base64", suppliedReceipt!, StringComparison.Ordinal);
                Assert.DoesNotContain(probe.SnapshotPath!, suppliedReceipt!, StringComparison.Ordinal);
                Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
                if (!inline) Assert.Contains(suppliedReceipt!, metrics.CountedReceipts);
            }
            finally
            {
                try { probe?.Dispose(); }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }

        [PostgreSqlTheory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task VideoCancellationPreservesCleanupFailureAndUsesWarningWhenReceiptIsAlreadyTerminal(
            bool terminal, bool warningFails)
        {
            var fixture = await CreateFixture();
            MediaCleanupProbe? probe = null;
            using var cancellation = new CancellationTokenSource();
            var logger = new MediaCleanupWarningLogger(warningFails);
            Task? execution = null;
            OperationCanceledException? callbackCancellation = null;
            try
            {
                probe = new MediaCleanupProbe(cancel: true);
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "cancel-cleanup.mp4"),
                    MediaViewVideoTests.ClipBytes("mp4"));
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    try
                    {
                        await request.OrderedToolCallback!(new(new("cancel-cleanup", MediaViewTool.Name,
                            "{\"path\":\"cancel-cleanup.mp4\"}"), []), token);
                    }
                    catch (OperationCanceledException failure) { callbackCancellation = failure; throw; }
                    throw new InvalidOperationException("The cancelled media call must not report success.");
                }, supportsVideoToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                execution = ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    cancellationToken: cancellation.Token, logger: logger);
                await WaitForFileAsync(probe.MarkerPath);
                if (terminal)
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    Assert.NotNull(await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                        claim.OwnerUserId, claim.Id, CancellationToken.None));
                    await transaction.CommitAsync();
                }
                await cancellation.CancelAsync();
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    execution.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Same(callbackCancellation, failure);
                Assert.True(failure.CancellationToken.IsCancellationRequested);
                Assert.IsAssignableFrom<IOException>(failure.Data["VideoSnapshotCleanupFailure"]);
                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("execution_failed", tool.Status);
                if (terminal)
                {
                    Assert.Equal("Run was cancelled while this tool was executing.", tool.Error);
                    Assert.Contains(logger.Messages, message => message.Contains("snapshot cleanup failed", StringComparison.Ordinal));
                    if (warningFails) Assert.IsType<IOException>(failure.Data["MediaSnapshotWarningFailure"]);
                }
                else
                {
                    Assert.StartsWith("Tool execution was cancelled.", tool.Error);
                    Assert.Contains("Snapshot cleanup also failed", tool.Error, StringComparison.Ordinal);
                    using var receipt = JsonDocument.Parse(tool.ProviderResultContent!);
                    Assert.Equal(tool.Error, receipt.RootElement.GetProperty("error").GetString());
                }
                Assert.All(logger.Messages, message =>
                {
                    Assert.DoesNotContain(MediaCleanupProbe.ForeignDiagnostic, message, StringComparison.Ordinal);
                    Assert.DoesNotContain(probe.SnapshotPath!, message, StringComparison.Ordinal);
                });
            }
            finally
            {
                try
                {
                    await cancellation.CancelAsync();
                    if (execution is not null)
                    {
                        try { await execution; }
                        catch (OperationCanceledException) { /* Join before fixture/environment retirement. */ }
                    }
                }
                finally
                {
                    try { probe?.Dispose(); }
                    finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
                }
            }
        }

        private sealed class MediaFailureReceiptMetrics : IProviderPromptMetricsCapability
        {
            internal List<string> CountedReceipts { get; } = [];
            public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken token) =>
                Task.FromResult(new ProviderMetadata(new(ProviderContextState.Available, 10_000),
                    new(ProviderCompatibilityState.Compatible, null)));
            public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken token) =>
                GetMetadataAsync(provider, token);
            public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
                HarnessToolChoice choice, CancellationToken token)
            {
                CountedReceipts.AddRange(messages.Where(message => message.Kind == HarnessMessageKind.ToolResult)
                    .Select(message => message.Content!));
                Assert.All(messages, message => Assert.False(message.HasMediaInput));
                return Task.FromResult(100);
            }
            public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
                CancellationToken token) => throw new InvalidOperationException("No summary is required for this failure fixture.");
        }

        private sealed class MediaCleanupWarningLogger(bool warningFails) : ILogger<RunWorker>
        {
            internal List<string> Messages { get; } = [];
            public bool IsEnabled(LogLevel level) => true;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                Messages.Add(formatter(state, exception));
                if (warningFails && level == LogLevel.Warning) throw new IOException("Synthetic diagnostic sink unavailable.");
            }
        }

        private sealed class MediaCleanupProbe : IDisposable
        {
            internal const string ForeignDiagnostic = "FOREIGN_DECODER_STDERR_credentials_must_not_escape";
            private const string MarkerEnvironment = "HARNESS_MEDIA_CLEANUP_MARKER";
            private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("harness-media-cleanup-probe-");
            private readonly string? priorPath = Environment.GetEnvironmentVariable("PATH");
            private readonly string? priorMarker = Environment.GetEnvironmentVariable(MarkerEnvironment);
            internal string MarkerPath => Path.Combine(directory.FullName, "snapshot-path");
            internal string? SnapshotPath => File.Exists(MarkerPath) ? File.ReadAllText(MarkerPath) : null;

            internal MediaCleanupProbe(bool cancel)
            {
                try
                {
                    if (!OperatingSystem.IsLinux())
                        throw new PlatformNotSupportedException("The native media-cleanup fixture requires the supported Linux host.");
                    var path = Path.Combine(directory.FullName, "ffprobe");
                    File.WriteAllText(path, "#!/bin/sh\nset -eu\nsnapshot=''\nfor argument in \"$@\"; do snapshot=\"$argument\"; done\n"
                        + "directory=${snapshot%/*}\n/bin/mv \"$directory\" \"$directory-held\"\n: > \"$directory\"\n"
                        + "printf '%s' \"$directory\" > \"$HARNESS_MEDIA_CLEANUP_MARKER.tmp\"\n"
                        + "/bin/mv \"$HARNESS_MEDIA_CLEANUP_MARKER.tmp\" \"$HARNESS_MEDIA_CLEANUP_MARKER\"\n"
                        + "printf '%s\\n' '" + ForeignDiagnostic + "' >&2\n"
                        + (cancel ? "exec /bin/sleep 30\n" : "exit 1\n"));
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    Environment.SetEnvironmentVariable("PATH", directory.FullName + Path.PathSeparator + priorPath);
                    Environment.SetEnvironmentVariable(MarkerEnvironment, MarkerPath);
                }
                catch (Exception primary)
                {
                    try { Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException("Media fixture setup and cleanup failed.", primary, cleanup); }
                    throw;
                }
            }

            public void Dispose()
            {
                Environment.SetEnvironmentVariable("PATH", priorPath);
                Environment.SetEnvironmentVariable(MarkerEnvironment, priorMarker);
                if (SnapshotPath is { } snapshot)
                {
                    Assert.StartsWith(Path.Combine(Path.GetTempPath(), "harness-video-view-"), snapshot);
                    File.Delete(snapshot);
                    if (Directory.Exists(snapshot + "-held")) Directory.Delete(snapshot + "-held", recursive: true);
                }
                directory.Delete(recursive: true);
            }
        }
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerVideoViewCases
    {
        [PostgreSqlFact]
        public async Task DeferredVideoViewSuppliesNextStepOnlyAndDoesNotPersistVideoBytes()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                await File.WriteAllBytesAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "fixture.mp4"),
                    MediaViewVideoTests.ClipBytes("mp4"));
                var step = 0;
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    step++;
                    if (step == 1)
                        return Task.FromResult(new HarnessTurnResult(null, null, null, null,
                            [new("view", MediaViewTool.Name, "{\"path\":\"fixture.mp4\"}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    if (step == 2)
                    {
                        Assert.Single(request.Messages, message => message.Video is not null);
                        Assert.Equal("user", JsonSerializer.SerializeToElement(OpenAiChatMessageTranslator.Translate(request.Messages)).EnumerateArray().Last().GetProperty("role").GetString());
                        return Task.FromResult(new HarnessTurnResult(null, null, "Visual observations.", null,
                            [new("files", FileTools.ListName, "{}")], new(null, null, null), HarnessFinishReason.ToolCalls));
                    }
                    Assert.Equal(3, step);
                    Assert.All(request.Messages, message => Assert.Null(message.Video));
                    Assert.Contains(request.Messages, message => message.Content == "Visual observations.");
                    return Task.FromResult(new HarnessTurnResult(null, null, "Finished inspecting.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed));
                }, supportsVideoToolResults: true);
                var metrics = new RuntimeStatusPromptMetrics();
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    providerPromptMetrics: metrics, runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(100));
                Assert.Equal(3, step);
                Assert.Equal(1, metrics.VideoCountCalls);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                Assert.DoesNotContain("base64", Assert.IsType<string>(await command.ExecuteScalarAsync()));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task VideoViewUnsupportedExecutorFailsBeforeReadingFile()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("unsupported-view", MediaViewTool.Name,
                        "{\"path\":\"does-not-exist.mp4\"}"), []), token);
                    Assert.False(result.Success);
                    Assert.Null(result.Video);
                    Assert.Contains("No media was read or sent", result.Content);
                    return new HarnessTurnResult("video-thread", "video-turn", "Video viewing unavailable.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task VideoViewDeliversNativeBytesButPersistsOnlyReceipt()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var agentWorkspace = workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId);
                await File.WriteAllBytesAsync(Path.Combine(agentWorkspace, "view-test.mp4"), MediaViewVideoTests.ClipBytes("mp4"));
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var result = await request.OrderedToolCallback!(new(new("view-test", MediaViewTool.Name,
                        "{\"path\":\"view-test.mp4\"}"), []), token);
                    Assert.True(result.Success);
                    Assert.StartsWith("data:video/mp4;base64,", result.Video!.DataUrl);
                    Assert.DoesNotContain("base64", result.Content);
                    return new HarnessTurnResult("video-thread", "video-turn", "Visual observations recorded.", null, [],
                        new(null, null, null), HarnessFinishReason.Completed);
                }, supportsVideoToolResults: true);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT provider_result_content FROM tool_executions WHERE run_id=@run AND provider_tool_name='media_view'", connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                var receipt = Assert.IsType<string>(await command.ExecuteScalarAsync());
                Assert.DoesNotContain("base64", receipt);
                using var document = JsonDocument.Parse(receipt);
                Assert.Equal("view-test.mp4", document.RootElement.GetProperty("workspace_path").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
