using Xunit;

namespace Harness.Server.Tests;

// Plan section 6: members of a Plan-mode parent are Plan mode. An isolated member has a coding row (and mode) of its own;
// its execution root takes the effective mode from its parent chain whenever it is resolved (plan-audit-fixes.md, finding 6).
public sealed partial class SubagentStoreTests
{
    [PostgreSqlFact]
    public async Task AnIsolatedMemberFollowsItsParentIntoPlanModeAndBack()
    {
        await WithWorktrees(async (f, rig) =>
        {
            var (member, _) = await rig.CreateIsolated();
            await f.Complete(member, "Done.");
            await f.Execute("UPDATE runs SET status='succeeded',completed_at=clock_timestamp() WHERE id=@run");
            async Task<CodingMode> MemberMode() => (await rig.Service.Store.FindCodingConversationAsync(f.Parent.OwnerUserId, member.Conversation,
                f.Token))!.Mode;
            Assert.Equal(CodingMode.Build, await MemberMode());
            Assert.Equal(CodingMode.Plan, (await rig.Service.Store.SetModeAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, CodingMode.Plan,
                null, allowRunningJobs: false, f.Token)).Mode);
            Assert.Equal(CodingMode.Plan, await MemberMode());
            Assert.Equal("build", await f.Scalar("SELECT mode FROM coding_conversations WHERE conversation_id=@c", ("c", member.Conversation)));
            await rig.Service.Store.SetModeAsync(f.Parent.OwnerUserId, f.Parent.ConversationId, CodingMode.Build, null, false, f.Token);
            Assert.Equal(CodingMode.Build, await MemberMode());
        });
    }
}
