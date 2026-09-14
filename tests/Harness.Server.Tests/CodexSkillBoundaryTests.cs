using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SkillOnlyAndCombinedNoticesUseOneExistingSteerAfterTheRealToolReply(bool includeGoals, bool reject)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var skill = SkillBoundaryProjectionTests.Skill();
        var body = (includeGoals ? "[Harness goal update] Keep verification pending.\n\n" : "") + SkillContextSession.Render(skill);
        var calls = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var thread = await process.ReadClientMessageAsync();
            Assert.Equal("thread/start", thread.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, thread, new { thread = new { id = "skills-thread" } });
            using var start = await process.ReadClientMessageAsync();
            Assert.Equal("turn/start", start.RootElement.GetProperty("method").GetString());
            await ReplyAsync(process, start, new { turn = new { id = "skills-turn", status = "inProgress", items = Array.Empty<object>() } });
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await process.WriteServerMessageAsync(new
            {
                id = "tool",
                method = "item/tool/call",
                @params = new { threadId = "skills-thread", turnId = "skills-turn", callId = "read", tool = FileTools.ReadName, arguments = new { path = "note.txt" } }
            });
            using var reply = await process.ReadClientMessageAsync();
            Assert.Equal("tool", reply.RootElement.GetProperty("id").GetString());
            Assert.True(reply.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            using var steer = await process.ReadClientMessageAsync();
            Assert.Equal("turn/steer", steer.RootElement.GetProperty("method").GetString());
            var args = steer.RootElement.GetProperty("params");
            Assert.Equal("skills-turn", args.GetProperty("expectedTurnId").GetString());
            var text = Assert.Single(args.GetProperty("input").EnumerateArray());
            Assert.Equal(body, text.GetProperty("text").GetString());
            Assert.False(args.TryGetProperty("model", out _));
            if (reject)
                await process.WriteServerMessageAsync(new { id = steer.RootElement.GetProperty("id").GetInt64(), error = new { code = -32000, message = "Turn no longer accepts input." } });
            else await ReplyAsync(process, steer, new { turnId = "skills-turn" });
            Assert.Equal(!reject, await settled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new { threadId = "skills-thread", turn = new { id = "skills-turn", status = "completed", items = Array.Empty<object>() } }
            });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var transport = new GoalGuidanceTransport((_, _) => { ready.TrySetResult(); return Task.CompletedTask; }, _ =>
        {
            calls++;
            return Task.FromResult<GoalGuidanceOffer?>(new(body, _ => Task.FromResult(true),
                (accepted, _) => { settled.TrySetResult(accepted); return Task.CompletedTask; }));
        }, _ => throw new InvalidOperationException("No compaction was requested or reported."));
        var result = await runtime.ExecuteOrderedAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
            new CodexAppServerExecution("Task", GoalGuidance: transport),
            (_, _, _) => Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("Actual tool result")], true)),
            TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("completed", result.Status);
        Assert.False(result.ContextCheckpoint);
        Assert.Equal(1, calls);
    }
}
