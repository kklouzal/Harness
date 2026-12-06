using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(-32600, "", false, true)]
    [InlineData(-32600, "-other", false, false)]
    [InlineData(-32603, "", false, false)]
    [InlineData(-32600, "", true, false)]
    public async Task OnlyAnExactRejectionOfTheRequestedResumeAdmitsCanonicalRebuild(
        int code, string suffix, bool rejectTurnStart, bool recoverable)
    {
        const string threadId = "019b0000-0000-7000-8000-000000000000";
        Task RejectAsync(FakeProcess process, JsonDocument request) =>
            process.WriteServerMessageAsync(new
            {
                id = request.RootElement.GetProperty("id").GetInt64(),
                error = new { code, message = $"no rollout found for thread id {threadId}{suffix}" }
            });
        var factory = RuntimeFactory(async process =>
        {
            using var resume = await process.ReadClientMessageAsync();
            Assert.Equal("thread/resume", resume.RootElement.GetProperty("method").GetString());
            var parameters = resume.RootElement.GetProperty("params");
            Assert.Equal(threadId, parameters.GetProperty("threadId").GetString());
            Assert.True(parameters.GetProperty("excludeTurns").GetBoolean());
            if (rejectTurnStart)
            {
                await ReplyAsync(process, resume, new
                {
                    thread = new { id = threadId },
                    model = "fixture-model",
                    cwd = "/workspace"
                });
                using var turn = await process.ReadClientMessageAsync();
                Assert.Equal("turn/start", turn.RootElement.GetProperty("method").GetString());
                await RejectAsync(process, turn);
            }
            else await RejectAsync(process, resume);
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var failure = await Record.ExceptionAsync(() => runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default,
            ClientInfo, new CodexAppServerExecution("Continue", ThreadId: threadId, Model: "fixture-model", ReasoningEffort: "low"),
            cancellationToken: TestContext.Current.CancellationToken));
        if (recoverable) Assert.IsType<CodexContinuationMissingException>(failure);
        else Assert.IsType<CodexAppServerRemoteException>(failure);
    }
}
