using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Release 4 of subagent teams (docs/design/subagents.md#isolated-worktree-members): the tool arguments and the catalogue
// variants, which are fixed per conversation and leave every agent without a coding worktree byte for byte as it was.
public sealed class SubagentWorktreeToolTests
{
    private static SubagentTools.Arguments Parse(string name, string json)
    {
        Assert.True(SubagentTools.TryParseArguments(name, json, out var arguments, out var error), error);
        return arguments!;
    }

    private static GitTools.Arguments ParseGit(string name, string json)
    {
        Assert.True(GitTools.TryParseArguments(name, json, out var arguments, out var error), error);
        return arguments!;
    }

    [Fact]
    public void CreateTakesIsolationAndRetireTakesDiscardUnmerged()
    {
        Assert.Equal("worktree", Parse("subagent", """{"action":"create","title":"T","prompt":"P","isolation":"worktree"}""").Isolation);
        Assert.Null(Parse("subagent", """{"action":"create","title":"T","prompt":"P","isolation":"shared"}""").Isolation);
        Assert.Null(Parse("subagent", """{"action":"create","title":"T","prompt":"P"}""").Isolation);
        Assert.True(Parse("subagent", """{"action":"retire","handles":"a-1","discard_unmerged":true}""").DiscardUnmerged);
        Assert.False(Parse("subagent", """{"action":"retire","handles":"a-1"}""").DiscardUnmerged);
        foreach (var json in new[]
                 {
                     """{"action":"create","title":"T","prompt":"P","isolation":"fork"}""",
                     """{"action":"retire","handles":"a-1","discard_unmerged":"yes"}""",
                     """{"action":"status","discard_unmerged":true}""",
                     """{"action":"cancel","handles":"a-1","isolation":"worktree"}""",
                 })
            Assert.False(SubagentTools.TryParseArguments("subagent", json, out _, out _), json);
        // A destructive retire is never inferred from a missing action.
        Assert.False(SubagentTools.TryParseArguments("subagent", """{"handles":"a-1","discard_unmerged":true}""", out _, out _));
    }

    [Fact]
    public void GitToolsTakeASubagentHandleAsRefOrSource()
    {
        Assert.Equal("parser-fix-2", ParseGit("git_inspect", """{"action":"diff","ref":"@Parser-Fix-2"}""").Ref);
        var diff = ParseGit("git_inspect", """{"action":"diff","ref":"parser-fix-2","stat_only":true}""");
        Assert.Null(diff.Against);
        Assert.Equal("parser-fix-2", ParseGit("git_sync", """{"action":"start","source":"parser-fix-2"}""").Source);
        Assert.Equal("parent", ParseGit("git_sync", """{"action":"start","source":"parent"}""").Source);
        foreach (var (tool, json) in new[]
                 {
                     ("git_inspect", """{"action":"diff","ref":"parser-fix-2","against":"head"}"""),
                     ("git_inspect", """{"action":"status","ref":"parser-fix-2"}"""),
                     ("git_inspect", """{"action":"diff","ref":"not a handle"}"""),
                     ("git_sync", """{"action":"continue","source":"parser-fix-2"}"""),
                     ("git_sync", """{"action":"start","source":"main"}"""),
                 })
            Assert.False(GitTools.TryParseArguments(tool, json, out _, out _), json);
    }

    private static IReadOnlyList<string> Properties(IReadOnlyList<HarnessToolDefinition> tools, string name) =>
        [.. tools.Single(tool => tool.Name == name).InputSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)];

    [Fact]
    public void OnlyCodingCataloguesChangeAndEachConversationKeepsOneVariant()
    {
        // Agents without a coding worktree: exactly the release-1 lists, so their per-call tokens are unchanged.
        Assert.Same(HarnessToolCatalog.All, HarnessToolCatalog.ForConversation(false, false));
        Assert.Same(HarnessToolCatalog.ChildTools, HarnessToolCatalog.ForConversation(true, false));
        Assert.DoesNotContain("isolation", Properties(HarnessToolCatalog.All, "subagent"));
        Assert.Equal(JsonSerializer.Serialize(HarnessToolCatalog.All.Select(tool => tool.InputSchema)),
            JsonSerializer.Serialize(HarnessToolCatalog.ForConversation(false, false, languageTools: true).Take(HarnessToolCatalog.All.Count)
                .Select(tool => tool.InputSchema)));
        // A coding root (it delegates): subagent takes isolation and discard_unmerged, git_inspect ref and git_sync source.
        var root = HarnessToolCatalog.ForConversation(false, false, coding: true);
        Assert.Contains("isolation", Properties(root, "subagent"));
        Assert.Contains("discard_unmerged", Properties(root, "subagent"));
        Assert.Contains("ref", Properties(root, "git_inspect"));
        Assert.Contains("source", Properties(root, "git_sync"));
        Assert.Equal(HarnessToolCatalog.All.Select(tool => tool.Name), root.Take(HarnessToolCatalog.All.Count).Select(tool => tool.Name));
        // An isolated member owns its branch: all three git tools, without the delegator's handles; a shared one inspects only.
        var isolated = HarnessToolCatalog.ForConversation(true, false, coding: true, ownWorktree: true);
        Assert.Equal(["git_inspect", "git_checkpoint", "git_sync"], isolated.Where(tool => GitTools.IsKnown(tool.Name)).Select(tool => tool.Name));
        Assert.DoesNotContain("source", Properties(isolated, "git_sync"));
        Assert.DoesNotContain(isolated, tool => tool.Name == SubagentTools.SubagentName);
        var shared = HarnessToolCatalog.ForConversation(true, false, coding: true);
        Assert.Equal(["git_inspect"], shared.Where(tool => GitTools.IsKnown(tool.Name)).Select(tool => tool.Name));
        Assert.DoesNotContain("ref", Properties(shared, "git_inspect"));
        // With nesting: a delegating isolated member owns its branch and forks and merges like a root; a delegating member that
        // shares its parent's worktree keeps the plain subagent and inspects only.
        var delegatingIsolated = HarnessToolCatalog.ForConversation(true, false, coding: true, delegates: true, ownWorktree: true);
        Assert.Contains("isolation", Properties(delegatingIsolated, "subagent"));
        Assert.Contains("source", Properties(delegatingIsolated, "git_sync"));
        var delegatingShared = HarnessToolCatalog.ForConversation(true, false, coding: true, delegates: true);
        Assert.DoesNotContain("isolation", Properties(delegatingShared, "subagent"));
        Assert.Equal(["git_inspect"], delegatingShared.Where(tool => GitTools.IsKnown(tool.Name)).Select(tool => tool.Name));
        Assert.Same(HarnessToolCatalog.DelegatingChildTools, HarnessToolCatalog.ForConversation(true, false, delegates: true));
        // Schema admission knows each tool once, as its widest variant.
        Assert.Equal(HarnessToolCatalog.KnownTools.Count, HarnessToolCatalog.KnownTools.Select(tool => tool.Name).Distinct().Count());
        Assert.Contains("isolation", Properties(HarnessToolCatalog.KnownTools, "subagent"));
        Assert.Contains("source", Properties(HarnessToolCatalog.KnownTools, "git_sync"));
    }

    [Theory]
    [InlineData("harness/fix-login-1234abcd", "parser-2", "harness/sub/fix-login-1234abcd/parser-2")]
    [InlineData("harness/sub/fix-login-1234abcd/lead-1", "parser-2", "harness/sub/fix-login-1234abcd/parser-2")]
    public void MemberBranchesAreNamedByTheTeamRootAndTheHandle(string source, string handle, string expected) =>
        Assert.Equal(expected, SubagentWorktrees.MemberBranchName(source, handle));

    [Fact]
    public void TheFileBrowserAcceptsTheLongestMemberBranchName()
    {
        var root = CodingSchema.BranchName("Investigate the intermittent failures of the nightly import", Guid.NewGuid());
        var handle = new string('a', SubagentSchema.MaximumHandleCharacters - 2) + "-1";
        Assert.True(CodingEndpoints.IsConversationBranch(SubagentWorktrees.MemberBranchName(root, handle)));
        Assert.False(CodingEndpoints.IsConversationBranch("harness/a..b"));
        Assert.False(CodingEndpoints.IsConversationBranch("other/branch"));
    }

    [Fact]
    public void RemindersComeAtHalfThreeQuartersAndElevenTwelfthsOfTheSettingAndAMissedMarkIsSkipped()
    {
        var activity = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        var hour = TimeSpan.FromMinutes(60);
        Assert.Equal(activity.AddMinutes(30), SubagentWorktrees.NextMark(activity, null, hour, activity.AddMinutes(5)));
        Assert.Equal(activity.AddMinutes(30), SubagentWorktrees.NextMark(activity, null, hour, activity.AddMinutes(31)));
        Assert.Equal(activity.AddMinutes(45), SubagentWorktrees.NextMark(activity, activity.AddMinutes(30), hour, activity.AddMinutes(31)));
        // At 50 minutes with nothing sent, the 45-minute mark is due, not the missed 30-minute one.
        Assert.Equal(activity.AddMinutes(45), SubagentWorktrees.NextMark(activity, null, hour, activity.AddMinutes(50)));
        Assert.Equal(activity.AddMinutes(55), SubagentWorktrees.NextMark(activity, activity.AddMinutes(45), hour, activity.AddMinutes(50)));
        Assert.Null(SubagentWorktrees.NextMark(activity, activity.AddMinutes(55), hour, activity.AddMinutes(59)));
        // Proportional for another setting: a day's marks at 12, 18 and 22 hours.
        Assert.Equal(activity.AddHours(22), SubagentWorktrees.NextMark(activity, activity.AddHours(18), TimeSpan.FromDays(1), activity.AddHours(19)));
    }

    [Fact]
    public void TheIsolatedMemberBlockOverridesTheSharedWorkspaceNote()
    {
        var block = CodingOverlay.Block(new("Project", "harness/sub/lead-1234abcd/fix-2", "harness/lead-1234abcd", Guid.NewGuid(), false,
            Member: true));
        Assert.Contains("do not share your parent's workspace", block, StringComparison.Ordinal);
        Assert.Contains("git_sync brings harness/lead-1234abcd (your parent's current branch) into this branch", block, StringComparison.Ordinal);
        Assert.DoesNotContain("pull request", block, StringComparison.Ordinal);
        Assert.Contains("You share its workspace", SubagentTools.SystemPrompt, StringComparison.Ordinal); // Constant for all members.
    }
}
