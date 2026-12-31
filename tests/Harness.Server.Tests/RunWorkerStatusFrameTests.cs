using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    private const string StatusMarker = "[Harness context status]";

    private static DelegateTurnExecutor StatusRunExecutor(List<HarnessTurnRequest> observed) =>
        new((_, request, _) =>
        {
            // The worker keeps appending to its live list; observe each request as sent.
            observed.Add(request with { Messages = request.Messages.ToArray() });
            return Task.FromResult(observed.Count % 2 == 1
                ? new HarnessTurnResult(null, null, null, null,
                    [new HarnessToolCall($"status-tool-{observed.Count}", ExecTool.Name, "{}")],
                    new HarnessTurnUsage(120, 2, null), HarnessFinishReason.ToolCalls)
                : new HarnessTurnResult(null, null, $"Answer {observed.Count}", null, [],
                    new HarnessTurnUsage(130, 2, null), HarnessFinishReason.Completed));
        }, ProviderTypes.LlamaCpp);

    private static async Task<Guid> InsertQueuedRunAsync(Fixture fixture, string input)
    {
        var run = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO runs (id,owner_user_id,conversation_id,status)
            VALUES (@run,@owner,@conversation,'queued');
            INSERT INTO messages (id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
            VALUES (gen_random_uuid(),@owner,@conversation,@run,0,'user',@input);
            """, connection);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("owner", fixture.UserId);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        command.Parameters.AddWithValue("input", input);
        await command.ExecuteNonQueryAsync();
        return run;
    }

    private static async Task<List<(Guid RunId, string Window, bool SystemRole)>> ReadStatusFramesAsync(Fixture fixture)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT f.run_id, f.window_key, f.system_role FROM runtime_status_frames f
            JOIN runs r ON r.id=f.run_id WHERE r.conversation_id=@conversation ORDER BY f.created_at
            """, connection);
        command.Parameters.AddWithValue("conversation", fixture.ConversationId);
        var frames = new List<(Guid, string, bool)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) frames.Add((reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2)));
        return frames;
    }

    private static int StatusCount(IReadOnlyList<HarnessMessage> messages) =>
        messages.Count(message => message.Content?.Contains(StatusMarker, StringComparison.Ordinal) == true);

    // Compares the OpenAI-compatible wire form, the representation a provider caches.
    private static void AssertWirePrefix(IReadOnlyList<HarnessMessage> previous, IReadOnlyList<HarnessMessage> next)
    {
        var before = OpenAiChatMessageTranslator.Translate(previous).Select(item => JsonSerializer.Serialize(item)).ToArray();
        var after = OpenAiChatMessageTranslator.Translate(next).Select(item => JsonSerializer.Serialize(item)).ToArray();
        Assert.True(after.Length > before.Length);
        Assert.Equal(before, after.Take(before.Length));
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerStatusFrameCases
    {
        [PostgreSqlTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RuntimeStatusFramesKeepTheNextRunAnExactExtensionOfThePreviousRequest(bool systemRole)
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = StatusRunExecutor(observed);
                var metrics = new RuntimeStatusPromptMetrics();
                var capability = new RuntimeStatusCapability(systemRole);
                var status = new RuntimeContextStatusService();
                var workspace = Workspace(fixture);
                var firstClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderReasoningEffort = "high" };
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, firstClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    runtimeContextStatusService: status, providerRuntimeSystemMessage: capability);
                var nextRun = await InsertQueuedRunAsync(fixture, "Third user");
                var secondClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))! with { ProviderReasoningEffort = "high" };
                Assert.Equal(nextRun, secondClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, secondClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics,
                    providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                    runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                    runtimeContextStatusService: status, providerRuntimeSystemMessage: capability);

                Assert.Equal(4, observed.Count);
                // Within each run and across the run boundary, every request extends
                // the previous wire request, so a byte-prefix cache can reuse it.
                for (var index = 1; index < observed.Count; index++)
                    AssertWirePrefix(observed[index - 1].Messages, observed[index].Messages);
                Assert.Equal(1, StatusCount(observed[1].Messages));
                Assert.Equal(2, StatusCount(observed[2].Messages));
                var statuses = observed[2].Messages.Where(message => message.Content?.Contains(StatusMarker, StringComparison.Ordinal) == true).ToArray();
                Assert.Equal(systemRole ? HarnessMessageKind.RuntimeInstruction : HarnessMessageKind.User, statuses[0].Kind);
                if (!systemRole)
                {
                    Assert.EndsWith("\n\nSecond user", statuses[0].Content, StringComparison.Ordinal);
                    Assert.EndsWith("\n\nThird user", statuses[1].Content, StringComparison.Ordinal);
                }
                else
                {
                    Assert.All(statuses, frame => Assert.True(frame.RuntimeStatusFrame));
                    var messages = observed[2].Messages.ToList();
                    Assert.Equal("Second user", messages[messages.IndexOf(statuses[0]) + 1].Content);
                    Assert.Equal("Third user", messages[messages.IndexOf(statuses[1]) + 1].Content);
                }
                Assert.Equal(1, capability.CallCount);

                var frames = await ReadStatusFramesAsync(fixture);
                Assert.Equal(new[] { fixture.RunId, nextRun }, frames.Select(frame => frame.RunId));
                Assert.All(frames, frame => Assert.Equal(systemRole, frame.SystemRole));
                Assert.Single(frames.Select(frame => frame.Window).Distinct());
                var state = await ReadState(fixture.ConnectionString, nextRun, fixture.ConversationId);
                Assert.DoesNotContain(state.Messages, message => message.Contains(StatusMarker, StringComparison.Ordinal));
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task AnotherReasoningEffortKeepsTheStatusFramesAndAnotherModelBeginsItsOwn()
        {
            var fixture = await CreateFixture();
            try
            {
                var observed = new List<HarnessTurnRequest>();
                var executor = StatusRunExecutor(observed);
                var metrics = new RuntimeStatusPromptMetrics();
                var capability = new RuntimeStatusCapability(true);
                var status = new RuntimeContextStatusService();
                var workspace = Workspace(fixture);
                async Task RunAsync(string model, string? effort)
                {
                    await ExecuteAsync(fixture.ConnectionString, $"""
                        UPDATE runs SET provider_model='{model}',provider_reasoning_effort=NULLIF('{effort}',''),
                            provider_configuration='{ThinkingTestConfiguration.Boolean}'::jsonb
                        WHERE conversation_id=@id AND status='queued'
                        """, fixture.ConversationId);
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, (await RunWorker.ClaimAsync(fixture.ConnectionString))!,
                        providerTurnExecutor: executor, providerPromptMetrics: metrics,
                        providerCapabilities: ProviderCapabilities.DeferredToolExecution,
                        runtimeSettingsAccessor: new StaticRuntimeSettingsAccessor(50),
                        runtimeContextStatusService: status, providerRuntimeSystemMessage: capability);
                }

                await RunAsync("test-model", "high");
                var secondRun = await InsertQueuedRunAsync(fixture, "Third user");
                await RunAsync("test-model", null);
                // The effort is no text of a message, so the prompt goes on from the one before it.
                AssertWirePrefix(observed[1].Messages, observed[2].Messages);
                var frames = await ReadStatusFramesAsync(fixture);
                Assert.Equal([fixture.RunId, secondRun], frames.Select(frame => frame.RunId));
                var window = Assert.Single(frames.Select(frame => frame.Window).Distinct());

                // Another model has read none of it: it begins with its own block, and the first model's stay for a day.
                var thirdRun = await InsertQueuedRunAsync(fixture, "Fourth user");
                await RunAsync("other-model", null);
                Assert.StartsWith("[Harness context status]\nSnapshot: ",
                    Assert.Single(observed[^1].Messages, message => message.Kind == HarnessMessageKind.RuntimeInstruction).Content, StringComparison.Ordinal);
                frames = await ReadStatusFramesAsync(fixture);
                Assert.Equal([fixture.RunId, secondRun, thirdRun], frames.Select(frame => frame.RunId));
                Assert.NotEqual(window, frames[^1].Window);
                await ExecuteAsync(fixture.ConnectionString, """
                    UPDATE runtime_status_frames SET created_at=created_at-interval '25 hours'
                    WHERE scope_id IN (SELECT id FROM execution_scopes WHERE conversation_id=@id)
                    """, fixture.ConversationId);
                await InsertQueuedRunAsync(fixture, "Fifth user");
                await RunAsync("other-model", null);
                Assert.DoesNotContain(await ReadStatusFramesAsync(fixture), frame => frame.Window == window);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task StatusFrameRecordingRequiresRunAuthorityAndTheRunsDurableInput()
        {
            var fixture = await CreateFixture();
            try
            {
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Guid scope, input, earlier;
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand("""
                        SELECT r.execution_scope_id,
                            (SELECT id FROM messages WHERE run_id=r.id AND run_sequence=0),
                            (SELECT id FROM messages WHERE conversation_id=r.conversation_id AND run_id IS NULL AND role='user')
                        FROM runs r WHERE r.id=@run;
                        """, connection);
                    command.Parameters.AddWithValue("run", claim.Id);
                    await using var reader = await command.ExecuteReaderAsync();
                    Assert.True(await reader.ReadAsync());
                    (scope, input, earlier) = (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
                }

                await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeStatusFrames.RecordAsync(
                    fixture.ConnectionString, claim, scope, "window", earlier, true, "status", CancellationToken.None));
                await Assert.ThrowsAsync<InvalidOperationException>(() => RuntimeStatusFrames.RecordAsync(
                    fixture.ConnectionString, claim, scope, "window", input, true,
                    new string('x', RuntimeStatusFrames.MaximumContentLength + 1), CancellationToken.None));
                Assert.True(await RuntimeStatusFrames.RecordAsync(
                    fixture.ConnectionString, claim, scope, "window", input, true, "first", CancellationToken.None));
                // A repeated admission in the same window stores what is being sent.
                Assert.True(await RuntimeStatusFrames.RecordAsync(
                    fixture.ConnectionString, claim, scope, "window", input, false, "second", CancellationToken.None));
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync();
                    var frame = Assert.Single(await RuntimeStatusFrames.LoadAsync(connection, null, scope, "window", CancellationToken.None));
                    Assert.Equal(new RuntimeStatusFrame(input, false, "second", RunId: claim.Id), frame);
                    await using var cancel = new NpgsqlCommand("UPDATE runs SET status='cancelled', completed_at=clock_timestamp() WHERE id=@run", connection);
                    cancel.Parameters.AddWithValue("run", claim.Id);
                    await cancel.ExecuteNonQueryAsync();
                }
                Assert.False(await RuntimeStatusFrames.RecordAsync(
                    fixture.ConnectionString, claim, scope, "other-window", input, true, "late", CancellationToken.None));
                var retained = Assert.Single(await ReadStatusFramesAsync(fixture));
                Assert.Equal("window", retained.Window);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }
    }
}
