using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class TranscriptRewindRunWorkerCases
    {
        // After a files-and-conversation rewind the next run sends the visible transcript only;
        // a native provider starts a fresh thread with that whole transcript (the hidden turn
        // lived only in the cleared native thread).
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RewindNextRunSendsOnlyTheVisibleTranscript(bool native)
        {
            var fixture = await CreateFixture();
            try
            {
                if (native) await ConfigureCodexProvider(fixture);
                var requests = new List<HarnessTurnRequest>();
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    requests.Add(request with { Messages = request.Messages.ToArray() });
                    return Task.FromResult(new HarnessTurnResult(
                        native ? request.ContinuationId ?? $"thread-native-{requests.Count}" : null,
                        native ? $"turn-native-{requests.Count}" : null,
                        $"Answer {requests.Count}", null, [], new HarnessTurnUsage(5, 2, null), HarnessFinishReason.Completed));
                }, native ? ProviderTypes.Codex : ProviderTypes.LlamaCpp);
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("The run used the legacy HTTP transport.")));
                async Task RunNextAsync()
                {
                    var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                        providerTurnExecutor: executor,
                        providerPromptMetrics: native ? null : new RuntimeStatusPromptMetrics(),
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                        providerCapabilities: native
                            ? ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution
                            : ProviderCapabilities.DeferredToolExecution);
                }

                await RunNextAsync();
                await InsertQueuedRunAsync(fixture, "HIDDEN follow up");
                await RunNextAsync();
                if (native) Assert.Equal("thread-native-1", requests[1].ContinuationId);

                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync();
                    await TranscriptVisibility.ApplyAsync(connection, transaction, fixture.UserId, fixture.ConversationId,
                        new(Guid.NewGuid(), fixture.RunId, null), CancellationToken.None);
                    await transaction.CommitAsync();
                }
                await InsertQueuedRunAsync(fixture, "After the rewind");
                await RunNextAsync();

                var resumed = requests[^1];
                Assert.Null(resumed.ContinuationId);
                var text = string.Join('\n', resumed.Messages.Select(message => message.Content));
                foreach (var visible in new[] { "First user", "Earlier assistant", "Second user", "Answer 1", "After the rewind" })
                    Assert.Contains(visible, text, StringComparison.Ordinal);
                Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);
                Assert.DoesNotContain("Answer 2", text, StringComparison.Ordinal);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
