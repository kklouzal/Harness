using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerCompletedOutputCases
    {
        [PostgreSqlFact]
        public async Task CompletedOutputIsDurableDuringNativeTurnAndNotDuplicatedByToolOrFinalResult()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    Assert.NotNull(request.OutputCompletedCallback);
                    await request.OutputCompletedCallback([
                        new(true, "Analysis before first bubble"), new(false, "Checking the workspace.")], token);
                    var live = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                    Assert.Equal("running", live.Status);
                    Assert.Single(live.Messages, value => value == "Checking the workspace.");
                    var tool = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("completed-output-tool", ExecTool.Name, "{\"command\":\"true\"}"), []), token);
                    Assert.True(tool.Success);
                    await request.OutputCompletedCallback([new(false, "Workspace check complete.")], token);
                    return new HarnessTurnResult("completed-output-thread", "completed-output-turn",
                        "Checking the workspace.\nWorkspace check complete.", "Analysis before first bubble", [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, []);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, null, claim,
                    providerTurnExecutor: executor, execRuntime: runtime,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Single(state.Messages, value => value == "Checking the workspace.");
                Assert.Single(state.Messages, value => value == "Workspace check complete.");
                Assert.DoesNotContain("Checking the workspace.\nWorkspace check complete.", state.Messages);
                Assert.Equal(1, runtime.CallCount);
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    SELECT run_sequence,kind FROM (
                        SELECT run_sequence,'assistant' AS kind FROM messages WHERE run_id=@run AND role='assistant'
                        UNION ALL SELECT run_sequence,'reasoning' FROM reasoning_messages WHERE run_id=@run
                        UNION ALL SELECT run_sequence,'tool' FROM tool_executions WHERE run_id=@run
                    ) transcript ORDER BY run_sequence;
                    """, connection);
                command.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await command.ExecuteReaderAsync();
                string[] expected = ["reasoning", "assistant", "tool", "assistant"];
                for (var index = 0; index < expected.Length; index++)
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal(index + 1, reader.GetInt32(0));
                    Assert.Equal(expected[index], reader.GetString(1));
                }
                Assert.False(await reader.ReadAsync());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CompletedOutputPersistenceFailureDoesNotReplayAggregatedProviderPartial()
        {
            var fixture = await CreateFixture();
            var trigger = $"completed_output_failure_{Guid.NewGuid():N}";
            await using var setup = new NpgsqlConnection(fixture.ConnectionString);
            await setup.OpenAsync();
            try
            {
                await ConfigureCodexProvider(fixture);
                await using (var install = new NpgsqlCommand($"""
                    CREATE FUNCTION pg_temp.{trigger}() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN RAISE EXCEPTION 'injected completed output failure'; END $$;
                    CREATE TRIGGER {trigger} BEFORE INSERT ON messages
                    FOR EACH ROW WHEN (NEW.run_id = '{fixture.RunId:D}'::uuid AND NEW.role='assistant')
                    EXECUTE FUNCTION pg_temp.{trigger}();
                    """, setup))
                    await install.ExecuteNonQueryAsync();
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                        request.OutputCompletedCallback!([new(false, "Unacknowledged bubble")], token));
                    // Remove the injected fault before the provider reports its partial
                    // buffer: a blind fallback would now incorrectly save that buffer.
                    await using var remove = new NpgsqlCommand($"DROP TRIGGER {trigger} ON messages", setup);
                    await remove.ExecuteNonQueryAsync();
                    throw new CodexAppServerPartialFailureException(failure,
                        new HarnessPartialTurn("Unacknowledged bubble", null));
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await Assert.ThrowsAsync<CodexAppServerPartialFailureException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.DoesNotContain("Unacknowledged bubble", state.Messages);
            }
            finally
            {
                await using var remove = new NpgsqlCommand($"DROP TRIGGER IF EXISTS {trigger} ON messages", setup);
                await remove.ExecuteNonQueryAsync();
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompletedOutputAfterTerminalToolCannotReplaceCoreQuestion()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    await request.OutputCompletedCallback!([new(false, "A decision is needed.")], token);
                    var result = await request.OrderedToolCallback!(new HarnessToolInvocation(
                        new HarnessToolCall("completed-output-question", AskUserTool.Name,
                            """{"prompt":"Choose a lane.","choices":[{"label":"Canary"},{"label":"Stable"}]}"""), []), token);
                    Assert.True(result.Success);
                    await request.OutputCompletedCallback!([new(false, "Provider tail must not replace the question.")], token);
                    return new HarnessTurnResult("question-thread", "question-turn",
                        "Provider tail must not replace the question.", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, []);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Single(state.Messages, value => value == "A decision is needed.");
                Assert.DoesNotContain("Provider tail must not replace the question.", state.Messages);
                Assert.Equal("Choose a lane.\n\n1. Canary\n2. Stable\n\nAnswer with one number, or in your own words.", state.Messages[^1]);
                Assert.NotNull(await ReadPendingQuestionId(fixture.ConnectionString, fixture.ConversationId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CompletedOutputStillInFlightIsDrainedBeforeProviderTurnFinishes()
        {
            var fixture = await CreateFixture();
            var providerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? callback = null;
            Task? execution = null;
            await using var blocker = new NpgsqlConnection(fixture.ConnectionString);
            await blocker.OpenAsync();
            NpgsqlTransaction? runLock = null;
            try
            {
                await ConfigureCodexProvider(fixture);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                var executor = new DelegateTurnExecutor(async (_, request, token) =>
                {
                    // From here on: the run itself is written once more right before its turn (NativeThreads.BeginAsync).
                    runLock = await blocker.BeginTransactionAsync(token);
                    await using (var command = new NpgsqlCommand("SELECT 1 FROM runs WHERE id=@run FOR UPDATE", blocker, runLock))
                    {
                        command.Parameters.AddWithValue("run", fixture.RunId);
                        await command.ExecuteScalarAsync(token);
                    }
                    callback = request.OutputCompletedCallback!([new(false, "Drained output")], token);
                    Assert.False(callback.IsCompleted);
                    providerReturned.TrySetResult();
                    return new HarnessTurnResult("drain-thread", "drain-turn", "Drained output", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, []);
                });
                execution = ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution);
                await providerReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(callback!.IsCompleted);
                Assert.False(execution.IsCompleted);
                await runLock!.RollbackAsync();
                await execution.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(callback.IsCompletedSuccessfully);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                Assert.Single(state.Messages, value => value == "Drained output");
            }
            finally
            {
                if (runLock is not null) await runLock.DisposeAsync();
                if (execution is not null) await execution.WaitAsync(TimeSpan.FromSeconds(10));
                await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId);
            }
        }

        [PostgreSqlFact]
        public async Task CompletedOutputCancellationCannotBeIgnoredAndLateCallbacksAreRejected()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                Func<IReadOnlyList<HarnessOutputItem>, CancellationToken, Task>? callback = null;
                var executor = new DelegateTurnExecutor(async (_, request, _) =>
                {
                    callback = request.OutputCompletedCallback!;
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        callback([new(false, "Cancelled output")], new CancellationToken(true)));
                    return new HarnessTurnResult("cancel-output-thread", "cancel-output-turn", "Ignored cancellation", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, []);
                });
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, Workspace(fixture), null, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution));
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    callback!([new(false, "Late output")], CancellationToken.None));
                Assert.Contains("no longer accepts", error.Message);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.DoesNotContain("Cancelled output", state.Messages);
                Assert.DoesNotContain("Late output", state.Messages);
                Assert.DoesNotContain("Ignored cancellation", state.Messages);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
