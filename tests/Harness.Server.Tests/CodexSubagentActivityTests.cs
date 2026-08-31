using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexSubagentActivityTests
{
    [Fact]
    public async Task NativeSubagentAndCollaborationItemsTranslateToStableLifecycleEvents()
    {
        var observed = new List<HarnessSubagentActivity>();
        ValueTask Observe(HarnessSubagentActivity activity)
        {
            observed.Add(activity);
            return ValueTask.CompletedTask;
        }

        await CodexAppServerRuntime.PublishSubagentActivityAsync(
            JsonSerializer.SerializeToElement(new
            {
                type = "subAgentActivity",
                id = "item-1",
                agentThreadId = "agent-1",
                agentPath = "root/agent-1",
                kind = "started"
            }), Observe);
        await CodexAppServerRuntime.PublishSubagentActivityAsync(
            JsonSerializer.SerializeToElement(new
            {
                type = "collabAgentToolCall",
                id = "call-1",
                senderThreadId = "root",
                receiverThreadIds = new[] { "agent-1", "agent-2" },
                tool = "wait",
                status = "completed",
                agentsStates = new Dictionary<string, object>
                {
                    ["agent-1"] = new { status = "completed", message = (string?)null },
                    ["agent-2"] = new { status = "running", message = (string?)null }
                }
            }), Observe);
        await CodexAppServerRuntime.PublishSubagentActivityAsync(
            JsonSerializer.SerializeToElement(new
            {
                type = "collabAgentToolCall",
                id = "call-2",
                senderThreadId = "root",
                receiverThreadIds = new[] { "agent-2" },
                tool = "closeAgent",
                status = "completed",
                agentsStates = new Dictionary<string, object>()
            }), Observe);

        Assert.Equal([
            new("agent-1", HarnessSubagentActivityKind.Started),
            new("agent-1", HarnessSubagentActivityKind.Stopped),
            new("agent-2", HarnessSubagentActivityKind.Started),
            new("agent-2", HarnessSubagentActivityKind.Stopped)
        ], observed);
    }

    [Fact]
    public async Task UnknownAgentStateFailsClosedAndNullObserverAvoidsNewProtocolSurface()
    {
        var malformed = JsonSerializer.SerializeToElement(new
        {
            type = "collabAgentToolCall",
            id = "call",
            senderThreadId = "root",
            receiverThreadIds = Array.Empty<string>(),
            tool = "wait",
            status = "completed",
            agentsStates = new Dictionary<string, object>
            {
                ["agent"] = new { status = "invented" }
            }
        });
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(async () =>
            await CodexAppServerRuntime.PublishSubagentActivityAsync(
                malformed, activity => ValueTask.CompletedTask));
        await CodexAppServerRuntime.PublishSubagentActivityAsync(malformed, null);
    }

    [Fact]
    public async Task CollaborationStateCollectionIsBounded()
    {
        var states = Enumerable.Range(0, 65).ToDictionary(
            index => $"agent-{index}",
            _ => (object)new { status = "running" });
        var item = JsonSerializer.SerializeToElement(new
        {
            type = "collabAgentToolCall",
            id = "call",
            senderThreadId = "root",
            receiverThreadIds = Array.Empty<string>(),
            tool = "wait",
            status = "completed",
            agentsStates = states
        });

        await Assert.ThrowsAsync<CodexAppServerProtocolException>(async () =>
            await CodexAppServerRuntime.PublishSubagentActivityAsync(
                item, activity => ValueTask.CompletedTask));
    }
}
