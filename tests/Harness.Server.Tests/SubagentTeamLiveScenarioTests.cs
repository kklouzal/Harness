using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Releases 2 and 3 against a live TensorFold model (implementation-r23 O5), opt-in like
/// <see cref="SubagentLiveScenarioTests"/>: siblings that work through the team board, and a member that delegates one
/// level further (maximum depth 2). Each records activations, tokens and failed calls per conversation for
/// review/subagents/followups.md.
/// </summary>
public sealed class SubagentTeamLiveScenarioTests(ITestOutputHelper output)
{
    private const string BoardRequest = """
        Use subagents for this, exactly as follows, and do not do the work yourself.
        1. Create these two subagents with the subagent tool (one create call each, never more):
           - title "Finder", prompt: "Find the largest prime number below 100. Post it on the team board (team board with message: the number only). Then report the number only."
           - title "Checker", prompt: "Wait for your sibling's board post: team wait with timeout 2. Then read the board (team board without message). Check that the posted number is the largest prime below 100, reply to that post on the board (team board with to: #<its number> and message: verified or wrong), and report your verdict only."
           Once both exist, call team wait with for "all".
        2. When both reports have arrived, reply with one line: the number and the verdict.
        """;

    private const string NestingRequest = """
        Use a subagent for this, exactly as follows, and do not do the work yourself.
        1. Create one subagent with the subagent tool, title "Lead", prompt: "Delegate the multiplication to a subagent of your own: create one with the subagent tool, title "Leaf", prompt "Compute 12*13 and reply with the number only." Then team wait with for "all". When its report arrives, add 1 to its number and report the result only."
           Then call team wait with for "all".
        2. When its report arrives, reply with one line: the number it reported.
        """;

    [Fact]
    public Task SiblingsShareAFindingOnTheBoard() => SubagentLiveScenarioTests.RunScenarioAsync(output, BoardRequest, null,
        async (cs, token) =>
        {
            Assert.True(await SubagentLiveScenarioTests.ScalarAsync<long>(cs, "SELECT count(*) FROM team_members", token) >= 2);
            Assert.True(await SubagentLiveScenarioTests.ScalarAsync<long>(cs, "SELECT count(*) FROM team_messages WHERE kind='post'", token) >= 1);
        });

    [Fact]
    public Task AMemberDelegatesOneLevelFurther() => SubagentLiveScenarioTests.RunScenarioAsync(output, NestingRequest, "max_depth=2",
        async (cs, token) =>
            Assert.True(await SubagentLiveScenarioTests.ScalarAsync<long>(cs, "SELECT count(*) FROM team_members WHERE depth=2", token) >= 1));
}
