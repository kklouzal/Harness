using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Releases 2 and 3 (and schema 15's member job notices) against a live model, opt-in like
/// <see cref="SubagentLiveScenarioTests"/>: siblings that work through the team board, and a member that delegates one
/// level further (maximum depth 2). Each records activations, tokens and failed calls per conversation.
/// </summary>
public sealed class SubagentTeamLiveScenarioTests(ITestOutputHelper output)
{
    private const string BoardRequest = """
        Use subagents for this, exactly as follows, and do not do the work yourself.
        1. Create these two subagents with the subagent tool (one create call each, never more):
           - title "Finder", prompt: "Find the largest prime number below 100. Post it on the team board (team board with message: the number only). Then report the number only."
           - title "Checker", prompt: "Wait for your sibling's board post: team wait with timeout 2. Then read the board (team board without message). Check that the posted number is the largest prime below 100, reply to that post on the board (team board with to: #<its number> and message: verified or wrong), and report your verdict only."
           Once both exist, call subagent wait with for "all".
        2. When both reports have arrived, reply with one line: the number and the verdict.
        """;

    // Neither prompt names the other subagent's handle: they must know it from their status or the board.
    private const string DirectRequest = """
        Use subagents for this, exactly as follows, and do not do the work yourself.
        1. Create these two subagents with the subagent tool (one create call each, never more):
           - title "Checker", prompt: "Your sibling, the Finder, sends you a number: run team wait with timeout 2 until its message arrives. Then report whether that number is the largest prime below 100."
           - title "Finder", prompt: "Find the largest prime number below 100 and send it directly to your sibling, the Checker, with the team tool. Then report the number only."
           Once both exist, call subagent wait with for "all".
        2. When both reports have arrived, reply with one line: the number and the verdict.
        """;

    private const string NestingRequest = """
        Use a subagent for this, exactly as follows, and do not do the work yourself.
        1. Create one subagent with the subagent tool, title "Lead", prompt: "Delegate the multiplication to a subagent of your own: create one with the subagent tool, title "Leaf", prompt "Compute 12*13 and reply with the number only." Then team wait with for "all". When its report arrives, add 1 to its number and report the result only."
           Then call subagent wait with for "all".
        2. When its report arrives, reply with one line: the number it reported.
        """;

    // Schema 15: a member's background job's completion wakes the member, not its parent.
    private const string BackgroundJobRequest = """
        Use a subagent for this, exactly as follows, and do not do the work yourself.
        1. Create one subagent with the subagent tool, title "Waiter", prompt: "Start this command as a background job with the exec tool (background: true): sleep 20 && echo job-finished. Then end your turn with one short sentence; do not wait for it, poll it or run anything else. When its completion notice arrives, report the job's output only."
           Then call subagent wait with for "all".
        2. When its report arrives, reply with one line: what it reported.
        """;

    [Fact]
    public Task AMembersBackgroundJobWakesTheMemberNotItsParent() => SubagentLiveScenarioTests.RunScenarioAsync(output, BackgroundJobRequest,
        null, async (cs, token) =>
        {
            // The job ran in the member's conversation, its notice went there (never to the root), and it woke the member.
            Assert.Equal(1L, await SubagentLiveScenarioTests.ScalarAsync<long>(cs, """
                SELECT count(*) FROM exec_jobs j JOIN team_members m ON m.conversation_id=j.conversation_id WHERE j.status='succeeded'
                """, token));
            Assert.Equal(0L, await SubagentLiveScenarioTests.ScalarAsync<long>(cs, """
                SELECT count(*) FROM conversation_wakes w WHERE w.kind='exec_job'
                  AND NOT EXISTS(SELECT 1 FROM team_members m WHERE m.conversation_id=w.conversation_id)
                """, token));
            Assert.True(await SubagentLiveScenarioTests.ScalarAsync<long>(cs, """
                SELECT count(*) FROM conversation_wakes w JOIN team_members m ON m.conversation_id=w.conversation_id
                WHERE w.kind='exec_job' AND w.delivered_at IS NOT NULL
                """, token) >= 1);
        });

    [Fact]
    public Task ASiblingIsReachedWithoutBeingToldItsHandle() => SubagentLiveScenarioTests.RunScenarioAsync(output, DirectRequest, null,
        async (cs, token) => Assert.True(await SubagentLiveScenarioTests.ScalarAsync<long>(cs, """
            SELECT count(*) FROM team_messages message JOIN team_message_deliveries d ON d.message_id=message.id
            JOIN team_members sender ON sender.conversation_id=message.sender_conversation_id
            JOIN team_members recipient ON recipient.conversation_id=d.recipient_conversation_id
            WHERE message.kind='message' AND sender.title='Finder' AND recipient.title='Checker' AND message.body LIKE '%97%'
            """, token) >= 1));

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
