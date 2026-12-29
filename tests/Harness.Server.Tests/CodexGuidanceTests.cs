using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LiveNoticeUsesSteerAfterTheToolReceiptAndNeverCreatesAnotherTurn(bool reject, bool asyncMessage)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            Assert.Equal("thread/start", thread.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, thread, new { thread = new { id = "notice-thread" } });
            using var turn = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, turn, new { turn = new { id = "notice-turn", status = "inProgress", items = Array.Empty<object>() } });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Labelled final_answer by native, but sent by a tool while the turn goes on.
            if (asyncMessage)
                foreach (var method in new[] { "item/started", "item/completed" })
                    await process.WriteServerMessageAsync(new
                    {
                        method,
                        @params = new
                        { threadId = "notice-thread", turnId = "notice-turn", item = new { id = "async", type = "agentMessage", phase = "final_answer", delivery = "async", text = "Still working." } }
                    });
            await process.WriteServerMessageAsync(new
            {
                id = "tool",
                method = "item/tool/call",
                @params = new
                { threadId = "notice-thread", turnId = "notice-turn", callId = "call", tool = "exec", arguments = new { command = "true" } }
            });
            using var result = await process.ReadClientMessageAsync();
            Assert.Equal("tool", result.RootElement.GetProperty("id").GetString());
            Assert.True(result.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            using var advice = await process.ReadClientMessageAsync();
            Assert.Equal("turn/steer", advice.RootElement.GetProperty("method").GetString());
            var parameters = advice.RootElement.GetProperty("params");
            Assert.Equal("notice-thread", parameters.GetProperty("threadId").GetString());
            Assert.Equal("notice-turn", parameters.GetProperty("expectedTurnId").GetString());
            Assert.Contains("[Harness runtime notice]", parameters.GetRawText());
            Assert.False(parameters.TryGetProperty("model", out _));
            if (reject)
                await process.WriteServerMessageAsync(new { id = advice.RootElement.GetProperty("id").GetInt64(), error = new { code = -32000, message = "Input is no longer accepted." } });
            else await ReplyAsync(process, advice, new { turnId = "notice-turn" });
            Assert.Equal(!reject, await settled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "notice-thread", turn = new { id = "notice-turn", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var guidance = new GuidanceTransport((thread, _) =>
        {
            Assert.Equal("notice-thread", thread); started.TrySetResult(); return Task.CompletedTask;
        }, _ =>
        {
            prepared++;
            return Task.FromResult<GuidanceOffer?>(new("[Harness runtime notice] Verify before deployment.",
                _ => Task.FromResult(true), (accepted, _) => { settled.TrySetResult(accepted); return Task.CompletedTask; }));
        }, _ => throw new InvalidOperationException("No compaction was reported."));
        var result = await runtime.ExecuteOrderedAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("task", Guidance: guidance),
            (_, _, _) => Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("real tool result")], true)),
            TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("completed", result.Status);
        Assert.False(result.ContextCheckpoint);
        Assert.Equal(1, prepared);
    }

    [Fact]
    public async Task NativeFinalAnswerNeverTriggersAnotherGuidanceInput()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            await ReplyAsync(process, thread, new { thread = new { id = "final-thread" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "final-turn", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new
                { threadId = "final-thread", turnId = "final-turn", item = new { id = "answer", type = "agentMessage", phase = "final_answer", text = "Finished the requested work." } }
            });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new
                { threadId = "final-thread", turn = new { id = "final-turn", status = "completed", items = Array.Empty<object>() } }
            });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var result = await runtime.ExecuteOrderedAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("task", OutputCompletedCallback: (_, _) => { ready.TrySetResult(); return Task.CompletedTask; },
                Guidance: new((_, _) => Task.CompletedTask, _ => { prepared++; return Task.FromResult<GuidanceOffer?>(null); }, _ => Task.CompletedTask)),
            timeout: TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("completed", result.Status);
        Assert.Equal(0, prepared);
    }

    [Fact]
    public async Task NativeContextCompactionInvalidatesRetentionBeforeReconciliationInput()
    {
        var compacted = false;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync(); await ReplyAsync(process, thread, new { thread = new { id = "compact-thread" } });
            using var turn = await process.ReadClientMessageAsync(); await ReplyAsync(process, turn, new { turn = new { id = "compact-turn", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new { method = "item/started", @params = new { threadId = "compact-thread", turnId = "compact-turn", item = new { id = "compact", type = "contextCompaction" } } });
            await process.WriteServerMessageAsync(new { method = "item/completed", @params = new { threadId = "compact-thread", turnId = "compact-turn", item = new { id = "compact", type = "contextCompaction" } } });
            using var advice = await process.ReadClientMessageAsync();
            Assert.Equal("turn/steer", advice.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, advice, new { turnId = "compact-turn" });
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new { method = "turn/completed", @params = new { threadId = "compact-thread", turn = new { id = "compact-turn", status = "completed", items = Array.Empty<object>() } } });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var transport = new GuidanceTransport((_, _) => Task.CompletedTask, _ =>
        {
            Assert.True(compacted);
            return Task.FromResult<GuidanceOffer?>(new("[Harness runtime notice] Current established state.", _ => Task.FromResult(true),
                (accepted, _) => { Assert.True(accepted); settled.TrySetResult(); return Task.CompletedTask; }));
        }, _ => { compacted = true; return Task.CompletedTask; });
        var result = await runtime.ExecuteOrderedAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("task", Guidance: transport), timeout: TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(compacted);
        Assert.False(result.ContextCheckpoint); // provider event is not a fabricated Harness rebuild
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundaryOrUserInputWinningBeforeTransmissionPreventsOptionalNativeWrite(bool humanInput)
    {
        var factory = InitializedFactory(async process =>
        {
            using var unexpected = await process.ReadClientMessageAsync();
            Assert.Fail("No additive write is allowed after user input or the boundary wins: " + unexpected.RootElement.GetRawText());
        });
        await using var connection = await new CodexAppServerClient(factory).ConnectAsync(CodexAppServerLaunchOptions.Default, ClientInfo, TimeSpan.FromSeconds(5));
        using var gate = new SemaphoreSlim(1, 1);
        var safe = true;
        var steering = new GuidanceTestSteering();
        bool? settled = null;
        var transport = new GuidanceTransport((_, _) => Task.CompletedTask, _ => Task.FromResult<GuidanceOffer?>(
            new("optional state", _ => { if (humanInput) steering.Pending = true; else safe = false; return Task.FromResult(true); },
                (accepted, _) => { settled = accepted; return Task.CompletedTask; })), _ => Task.CompletedTask);
        var repeatAllowed = await CodexAppServerRuntime.DeliverGuidanceAsync(connection, "thread", "turn", transport,
            steering, gate, TestContext.Current.CancellationToken, () => safe);
        Assert.False(repeatAllowed);
        Assert.False(settled);
        Assert.Equal(1, gate.CurrentCount);
    }

    private sealed class GuidanceTestSteering : IRunSteeringSource
    {
        internal bool Pending;
        public bool HasPendingInput => Pending;
        public async IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }
}
