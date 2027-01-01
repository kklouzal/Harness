using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class RunWorkerPostgreSqlTests
{
    // Without the task ledger's lines, which an agent without a status gets before each message of the user.
    private static string? Said(string? text)
    {
        const string end = "[/Harness task ledger]\n\n";
        return text?.StartsWith(TaskLedgerStore.NoticeHeader, StringComparison.Ordinal) == true ? text[(text.IndexOf(end, StringComparison.Ordinal) + end.Length)..] : text;
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerNativeThreadCases
    {
        private sealed class NativeStop(HarnessPartialTurn partial, CancellationToken token)
            : OperationCanceledException("stopped", token), IHarnessProviderStreamFailure
        {
            public HarnessPartialTurn PartialTurn => partial;
        }

        private sealed class ModelFailure(HarnessPartialTurn partial) : ProviderUnavailableException("The model failed."), IHarnessProviderStreamFailure
        {
            public HarnessPartialTurn PartialTurn => partial;
        }

        private static HarnessTurnResult Answer(string text, int turn, string thread = "thread") => new(thread, $"turn-{turn}", text, null, [],
            new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed, [new HarnessOutputItem(false, text)]);

        private static readonly ProviderCapabilities Native = ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution;

        // A native thread that holds all of a run that ended early is used again: the next turn sends only the new message. One
        // that may lack something, or hold more, is left, and a new one gets the whole conversation.
        [PostgreSqlTheory]
        [InlineData("stopped", true)]
        [InlineData("stopped-in-tool", true)]
        [InlineData("usage-limit", true)]
        [InlineData("stopped-unconfirmed", false)]
        [InlineData("stopped-with-a-lost-result", false)]
        [InlineData("stopped-and-cleared", false)]
        [InlineData("failed", false)]
        public async Task TheNextTurnGoesOnInAThreadThatHoldsAllOfTheRun(string ending, bool goesOn)
        {
            var token = TestContext.Current.CancellationToken;
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var requests = new List<HarnessTurnRequest>();
                var workspace = Workspace(fixture);
                var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var executions = 0;
                var runtime = new RecordingExecRuntime(workspace)
                {
                    ExecutionOverride = async execution =>
                    {
                        if (++executions == 2)
                        {
                            working.TrySetResult();
                            await Task.Delay(Timeout.InfiniteTimeSpan, execution);
                        }
                        return await ExecTool.ExecuteAsync("printf done", workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId),
                            TimeSpan.FromSeconds(10), execution, Guid.NewGuid());
                    }
                };
                var executor = new DelegateTurnExecutor(async (_, request, cancelled) =>
                {
                    requests.Add(request);
                    if (requests.Count > 1) return Answer("Done.", requests.Count);
                    Task<HarnessToolResult> Call(string id) => request.OrderedToolCallback!(new(new HarnessToolCall(id, ExecTool.Name, "{\"command\":\"printf done\"}"), []), cancelled);
                    await Call("call-1");
                    var kept = new NativeKeptTurn("thread", "turn-1", ending == "stopped-with-a-lost-result" ? 0 : 1);
                    if (ending == "usage-limit") throw new NativeRateLimitException("The limit is reached.", null, new(null, null, kept));
                    if (ending == "failed") throw new ModelFailure(new("Half of a reply", null));
                    if (ending == "stopped-in-tool")
                    {
                        var open = Call("call-2");
                        await working.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                        await StopAsync(fixture, fixture.RunId, stop);
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
                        throw new NativeStop(new(null, null, kept), cancelled);
                    }
                    await StopAsync(fixture, fixture.RunId, stop);
                    if (ending == "stopped-and-cleared")
                        await ExecuteAsync(fixture.ConnectionString,
                            "UPDATE execution_scopes SET evidence_epoch=evidence_epoch+1 WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@id) AND @value=1;", fixture.RunId, 1);
                    throw new NativeStop(new("Half of a reply", null, ending == "stopped-unconfirmed" ? null : kept), cancelled);
                });
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request.")));
                async Task RunAsync(CancellationToken cancelled) => await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    (await RunWorker.ClaimAsync(fixture.ConnectionString))!, providerTurnExecutor: executor, providerCapabilities: Native,
                    execRuntime: runtime, cancellationToken: cancelled);

                var failure = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(stop.Token));
                if (ending is "usage-limit" or "failed")
                    await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId, RunWorker.FailureText(failure), token);
                await QueueToolReplayContinuationAsync(fixture);
                await RunAsync(token);

                Assert.Equal(2, requests.Count);
                Assert.Null(requests[0].ContinuationId);
                Assert.Equal(goesOn ? "thread" : null, requests[1].ContinuationId);
                var sent = requests[1].Messages.Where(message => message.Kind != HarnessMessageKind.Instruction).ToArray();
                if (goesOn) Assert.Equal("Continue after failed tool correction.", Said(Assert.Single(sent).Content));
                else
                {
                    Assert.Contains(sent, message => message.Kind == HarnessMessageKind.ToolResult && message.ToolCallId == "call-1");
                    Assert.Contains(sent, message => message.Kind == HarnessMessageKind.Assistant && message.Content == "Half of a reply");
                }
                // What the person read before the Stop is in the conversation either way.
                if (ending is "stopped" or "stopped-unconfirmed" or "failed")
                    Assert.Equal("Half of a reply", (await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId))[^1].Content);
                Assert.Equal("thread", await ScalarAsync<string>(fixture.ConnectionString,
                    "SELECT provider_continuation_id FROM execution_scopes WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@id);", fixture.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // What reached the conversation beside the thread goes in with the next turn: before, the model never saw it.
        [PostgreSqlTheory]
        [InlineData("notice")]
        [InlineData("cancelled-before-its-turn")]
        [InlineData("another-reply")]
        public async Task AMessageThatNeverReachedTheThreadGoesInWithTheNextTurn(string between)
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var requests = new List<HarnessTurnRequest>();
                var executor = new DelegateTurnExecutor((_, request, _) =>
                {
                    requests.Add(request);
                    return Task.FromResult(Answer("Done.", requests.Count, request.ContinuationId ?? $"thread-{requests.Count}"));
                });
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request.")));
                async Task RunAsync() => await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                    (await RunWorker.ClaimAsync(fixture.ConnectionString))!, providerTurnExecutor: executor, providerCapabilities: Native);

                await RunAsync();
                var beside = Guid.NewGuid();
                await ExecuteAsync(fixture.ConnectionString, """
                    INSERT INTO runs(id,owner_user_id,conversation_id,status) SELECT @value,owner_user_id,conversation_id,'queued' FROM runs WHERE id=@id;
                    INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                    SELECT gen_random_uuid(),owner_user_id,conversation_id,@value,0,'user','Said in between.' FROM runs WHERE id=@id;
                    """, fixture.RunId, beside);
                if (between == "cancelled-before-its-turn")
                {
                    using var stop = new CancellationTokenSource();
                    await StopAsync(fixture, beside, stop);
                }
                else
                    await ExecuteAsync(fixture.ConnectionString, """
                        INSERT INTO messages(id,owner_user_id,conversation_id,run_id,run_sequence,role,content)
                        SELECT gen_random_uuid(),owner_user_id,conversation_id,id,1,'assistant','Answered elsewhere.' FROM runs WHERE id=@id AND @value;
                        UPDATE runs SET status='succeeded',started_at=clock_timestamp(),completed_at=clock_timestamp() WHERE id=@id;
                        """, beside, between == "another-reply");
                for (var turn = 0; turn < 2; turn++)
                {
                    await QueueToolReplayContinuationAsync(fixture);
                    await RunAsync();
                }

                string?[] Sent(int request) => [.. requests[request].Messages.Where(message => message.Kind == HarnessMessageKind.User).Select(message => Said(message.Content))];
                // A reply that the thread did not write needs a new thread; user messages do not.
                Assert.Equal(between == "another-reply" ? null : "thread-1", requests[1].ContinuationId);
                if (between == "another-reply")
                    Assert.Contains(requests[1].Messages, message => message.Content == "Answered elsewhere.");
                else Assert.Equal(["Said in between.", "Continue after failed tool correction."], Sent(1));
                // Once only.
                Assert.Equal(between == "another-reply" ? "thread-2" : "thread-1", requests[2].ContinuationId);
                Assert.Equal(["Continue after failed tool correction."], Sent(2));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Codex and Claude Code turns go on after bad calls too, and calls with a repeated ID run under their own.
        [PostgreSqlFact]
        public async Task ANativeTurnGoesOnAfterBadCalls()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var results = new List<HarnessToolResult>();
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var executor = new DelegateTurnExecutor(async (_, request, cancelled) =>
                {
                    var step = 0;
                    async Task Call(HarnessToolCall call) =>
                        results.Add(await request.OrderedToolCallback!(new(call, [], $"step-{++step}"), cancelled));
                    await Call(new("a", ExecTool.Name, "{\"command\":5}"));
                    await Call(new("b", "Bash", "{}") { Refusal = "Error: No such tool available: Bash" });
                    await Call(new("a", ExecTool.Name, "{\"command\":5}"));
                    await Call(new("a", ExecTool.Name, "{\"command\":\"printf real\"}"));
                    return Answer("Done.", 1);
                });
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Unexpected remote request.")));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, (await RunWorker.ClaimAsync(fixture.ConnectionString))!,
                    providerTurnExecutor: executor, providerCapabilities: Native, execRuntime: runtime);

                Assert.Equal([false, false, false, true], results.Select(result => result.Success));
                Assert.DoesNotContain("has arguments like", results[0].Content, StringComparison.Ordinal);
                Assert.Contains("has arguments like", results[2].Content, StringComparison.Ordinal);
                Assert.Equal(1, runtime.CallCount);
                var tools = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(4, tools.Select(tool => tool.ProviderCallId).Distinct().Count());
                // The record says what the model was told, in the provider's words.
                Assert.Contains("Error: No such tool available: Bash", tools[1].Error, StringComparison.Ordinal);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
