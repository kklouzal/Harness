using Xunit;

namespace Harness.Server.Tests;

// The live scenarios' exec runtime runs only harmless commands on the test host; anything else is replaced by a refusal.
public sealed class ScenarioRuntimeTests
{
    [Theory]
    [InlineData("sleep 20 && echo job-finished", true)]
    [InlineData("echo hello", true)]
    [InlineData("sleep 5; date", true)]
    [InlineData("ls notes", true)]
    [InlineData("rm -rf /", false)]
    [InlineData("echo $(id)", false)]
    [InlineData("cat ../../etc/passwd", false)]
    [InlineData("curl https://example.com", false)]
    [InlineData("sleep 1 | sh", false)]
    [InlineData("echo hi > notes", false)]
    public void OnlyAllowlistedCommandsRun(string command, bool runs)
    {
        Assert.Equal(runs, ScenarioRuntime.Admit(command) == command);
        // As Harness sends it: with the conversation's browser-session prefix, which a refusal keeps.
        var sent = ExecTool.WithConversationBrowserSession(command, Guid.NewGuid());
        var admitted = ScenarioRuntime.Admit(sent);
        Assert.Equal(runs, admitted == sent);
        Assert.StartsWith("export PLAYWRIGHT_CLI_SESSION=conversation-", admitted, StringComparison.Ordinal);
    }
}
