using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Contracts of coding mode that need no database or git: the git tool parsers and catalogue
// overlay, plan-mode dispatch policy, the coding prompt block and its fingerprint stability, the
// mode notice and frame folding, names and commit messages, and snapshot coalescing.
public sealed class CodingContractTests
{
    private static readonly Guid Conversation = Guid.Parse("11111111-2222-4333-8444-555555555555");

    public static IEnumerable<object[]> Examples() =>
    [
        [GitTools.InspectName, "Review this coding conversation's git state", "{\"action\":\"diff\",\"against\":\"base\",\"paths\":[\"src/app.cs\"],\"stat_only\":true}"],
        [GitTools.CheckpointName, "Mark a milestone", "{\"action\":\"save\",\"message\":\"Parser handles empty input\"}"],
        [GitTools.SyncName, "Bring the current base branch", "{\"action\":\"start\",\"strategy\":\"rebase\"}"]
    ];

    [Theory]
    [MemberData(nameof(Examples))]
    public void EachGitToolLeadsWithItsUseCaseAndItsExampleParses(string name, string trigger, string json)
    {
        var tool = Assert.Single(GitTools.Definitions, definition => definition.Name == name);
        Assert.StartsWith(trigger, tool.Description, StringComparison.Ordinal);
        Assert.True(GitTools.TryParseArguments(name, json, out var arguments, out var error), error);
        Assert.Equal(name != GitTools.InspectName, arguments!.Mutating);
        Assert.False(tool.RequiresStrictArguments);
        foreach (var parameter in tool.InputSchema.GetProperty("properties").EnumerateObject())
            Assert.Equal(JsonValueKind.String, parameter.Value.GetProperty("type").ValueKind);
    }

    [Theory]
    [InlineData(GitTools.InspectName, "{\"action\":\"status\",\"paths\":[\"a\"]}", "does not accept paths")]
    [InlineData(GitTools.InspectName, "{\"action\":\"diff\",\"against\":\"checkpoint\"}", "needs checkpoint_id")]
    [InlineData(GitTools.InspectName, "{\"action\":\"diff\",\"checkpoint_id\":\"11111111-2222-4333-8444-555555555555\"}", "needs against=checkpoint")]
    [InlineData(GitTools.InspectName, "{\"action\":\"show\"}", "exactly one of checkpoint_id or commit")]
    [InlineData(GitTools.InspectName, "{\"action\":\"show\",\"commit\":\"xyz1234\"}", "hexadecimal")]
    [InlineData(GitTools.InspectName, "{\"action\":\"history\",\"limit\":0}", "limit must be")]
    [InlineData(GitTools.InspectName, "{\"action\":\"diff\",\"max_bytes\":10}", "max_bytes must be")]
    [InlineData(GitTools.InspectName, "{\"action\":\"show\",\"commit\":\"abcdef1\",\"max_output_tokens\":255}", "max_output_tokens must be a whole number from 256 to 32768, about 4 bytes each")]
    [InlineData(GitTools.InspectName, "{\"action\":\"history\",\"max_output_tokens\":500}", "does not accept max_output_tokens")]
    [InlineData(GitTools.InspectName, "{\"action\":\"log\"}", "action must be one of")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"save\"}", "needs message")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"save\",\"message\":\"two\\nlines\"}", "one line")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"restore\"}", "needs checkpoint_id")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"restore\",\"checkpoint_id\":\"nope\"}", "UUID")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"restore\",\"paths\":[]}", "1 to 50")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"save\",\"message\":\"m\",\"paths\":[\"a\"]}", "does not accept paths")]
    [InlineData(GitTools.SyncName, "{\"action\":\"continue\",\"strategy\":\"merge\"}", "does not accept strategy")]
    [InlineData(GitTools.SyncName, "{\"action\":\"start\",\"strategy\":\"squash\"}", "rebase or merge")]
    [InlineData(GitTools.SyncName, "{\"action\":\"start\",\"force\":true}", "unsupported property 'force'")]
    [InlineData(GitTools.SyncName, "[]", "JSON object")]
    [InlineData(GitTools.SyncName, "{\"action\":\"\\ud800\"}", "valid Unicode")]
    [InlineData(GitTools.CheckpointName, "{\"action\":\"restore\",\"paths\":[\"\\ud800\"]}", "valid Unicode")]
    [InlineData(GitTools.InspectName, "{\"\\ud800\":1}", "valid Unicode")]
    public void GitToolParsersRefuseInvalidCombinationsWithActionableErrors(string name, string json, string expected)
    {
        Assert.False(GitTools.TryParseArguments(name, json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void GitToolDefaultsAreExplicitInTheParsedArguments()
    {
        Assert.True(GitTools.TryParseArguments(GitTools.InspectName, "{\"action\":\"diff\"}", out var diff, out _));
        Assert.Equal(("base", GitTools.DefaultMaxBytes, false), (diff!.Against, diff.MaxBytes, diff.StatOnly));
        Assert.True(GitTools.TryParseArguments(GitTools.SyncName, "{\"action\":\"start\"}", out var sync, out _));
        Assert.Equal("rebase", sync!.Strategy);
        Assert.True(GitTools.TryParseArguments(GitTools.CheckpointName, "{\"action\":\"restore\",\"paths\":[\"a.txt\"]}", out var restore, out _));
        Assert.Null(restore!.CheckpointId);
        Assert.True(GitTools.TryParseArguments(GitTools.InspectName, "{\"action\":\"show\",\"commit\":\"ABCDEF1\"}", out var show, out _));
        Assert.Equal("abcdef1", show!.Commit);
        // In tokens instead: more than the default when the call says so, and the smaller of both.
        Assert.True(GitTools.TryParseArguments(GitTools.InspectName, "{\"action\":\"diff\",\"max_output_tokens\":10000}", out diff, out _));
        Assert.Equal(40_000, diff!.MaxBytes);
        Assert.True(GitTools.TryParseArguments(GitTools.InspectName, "{\"action\":\"diff\",\"max_output_tokens\":10000,\"max_bytes\":2000}", out diff, out _));
        Assert.Equal(2_000, diff!.MaxBytes);
    }

    [Fact]
    public void TheCodingOverlayAddsGitToolsAfterTheBaseCatalogueAndChildrenOnlyInspect()
    {
        // A coding root delegates: its subagent and git tools take subagent handles (isolated worktrees, release 4).
        Assert.Equal(HarnessToolCatalog.CodingRootTools.Concat(GitTools.DelegatorDefinitions), HarnessToolCatalog.ForConversation(false, false, coding: true));
        Assert.Equal(HarnessToolCatalog.ChildTools.Append(GitTools.InspectDefinition), HarnessToolCatalog.ForConversation(true, false, coding: true));
        Assert.Equal(HarnessToolCatalog.CodingRootTools.Concat(GitTools.DelegatorDefinitions).Concat(CloakTools.Definitions),
            HarnessToolCatalog.ForConversation(false, true, coding: true));
        Assert.Equal(HarnessToolCatalog.ChildTools.Append(GitTools.InspectDefinition).Concat(CloakTools.Definitions),
            HarnessToolCatalog.ForConversation(true, true, coding: true));
        Assert.Same(HarnessToolCatalog.All, HarnessToolCatalog.ForConversation(false, false));
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => GitTools.IsKnown(tool.Name));
        Assert.All(GitTools.DelegatorDefinitions, tool => Assert.Contains(tool, HarnessToolCatalog.KnownTools));
        // Coding fingerprints differ from ordinary ones and are stable for the same inputs.
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "p", ProviderTypes.TensorFold, null, "m", TimeSpan.FromSeconds(30), true, 0);
        var coding = HarnessToolCatalog.ForConversation(false, false, coding: true);
        Assert.Equal(HarnessToolCatalog.ContinuationFingerprint(provider, "s", "prompt", coding),
            HarnessToolCatalog.ContinuationFingerprint(provider, "s", "prompt", HarnessToolCatalog.ForConversation(false, false, coding: true)));
        Assert.NotEqual(HarnessToolCatalog.ContinuationFingerprint(provider, "s", "prompt", coding),
            HarnessToolCatalog.ContinuationFingerprint(provider, "s", "prompt"));
    }

    [Fact]
    public void HttpChatAndCountingAdvertiseTheIdenticalCodingCatalogue()
    {
        var tools = HarnessToolCatalog.ForConversation(false, false, coding: true);
        HarnessMessage[] messages = [HarnessMessage.User("Inspect the branch.")];
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 128, tools: tools));
        using var llama = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: tools));
        using var vllm = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", tools));
        var wire = chat.RootElement.GetProperty("tools");
        Assert.Equal(tools.Count, wire.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(wire, llama.RootElement.GetProperty("tools")));
        Assert.True(JsonElement.DeepEquals(wire, vllm.RootElement.GetProperty("tools")));
        using var tensorFold = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 128,
            tools: tools, providerType: ProviderTypes.TensorFold));
        foreach (var tool in tensorFold.RootElement.GetProperty("tools").EnumerateArray()
                     .Where(tool => GitTools.IsKnown(tool.GetProperty("function").GetProperty("name").GetString()!)))
            Assert.False(tool.GetProperty("function").GetProperty("strict").GetBoolean());
    }

    private static ToolPolicyDecision Plan(string tool, params string[] paths) => Plan(false, tool, paths);

    private static ToolPolicyDecision Plan(bool member, string tool, params string[] paths) => PlanModeToolPolicy.Evaluate(
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), $"/srv/projects/{Guid.NewGuid():D}/worktrees/{Conversation:D}", Guid.NewGuid(),
            CodingMode.Plan, Member: member),
        new(tool, null, paths.Select(path => new ToolPathAccess(path, PathAccess.Write)).ToArray()));

    [Fact]
    public void PlanModeRefusesMutatingToolsExceptThePlanDirectoryAndNamesHowToProceed()
    {
        var refused = Plan(FileTools.EditName, "src/app.cs").Refusal!;
        Assert.Equal(PlanModeToolPolicy.PolicyName, refused.Policy);
        Assert.Contains(CodingOverlay.PlanPath(Conversation), refused.Error);
        Assert.Contains("ask_user", refused.Error);
        using (var receipt = JsonDocument.Parse(refused.Content))
        {
            Assert.Equal("refused", receipt.RootElement.GetProperty("status").GetString());
            Assert.Equal("plan", receipt.RootElement.GetProperty("mode").GetString());
        }
        Assert.NotNull(Plan(FileTools.CreateName, ".harness/plans/../../src/x.cs").Refusal);
        Assert.NotNull(Plan(FileTools.CreateName, ".harness/plans").Refusal);
        Assert.NotNull(Plan(GitTools.CheckpointName).Refusal);
        Assert.NotNull(Plan(GitTools.SyncName).Refusal);
        Assert.Null(Plan(FileTools.CreateName, CodingOverlay.PlanPath(Conversation)).Refusal);
        Assert.Null(Plan(FileTools.EditName, "./.harness/plans/notes.md").Refusal);
        Assert.Null(Plan(GitTools.InspectName).Refusal);
        Assert.Null(Plan(ExecTool.Name).Refusal); // The plan sandbox descriptor confines commands.
        Assert.Null(PlanModeToolPolicy.Evaluate(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "/srv/agent"),
            new(FileTools.EditName, null, [new("src/app.cs", PathAccess.ReadWrite)])).Refusal);
    }

    [Fact]
    public void TheCodingPromptBlockIsDeterministicModeFreeAndStatesTheWorkingContract()
    {
        var coding = new CodingOverlayContext("Parser", "main", Conversation, Child: false);
        var prompt = CodingOverlay.EffectiveSystemPrompt("Agent prompt.", false, coding);
        Assert.Equal(prompt, CodingOverlay.EffectiveSystemPrompt("Agent prompt.", false, coding with { }));
        Assert.StartsWith("Agent prompt.\n\n" + CodingOverlay.BlockOpen, prompt);
        foreach (var expected in new[] { "Project: Parser", "based on main", GitTools.InspectName,
                     GitTools.CheckpointName, GitTools.SyncName, "pull requests", "Plan mode", "files they save are copied here under .playwright-cli/" })
            Assert.Contains(expected, prompt);
        Assert.DoesNotContain("currently", prompt);
        var child = CodingOverlay.EffectiveSystemPrompt("Agent prompt.", true, coding with { Child = true });
        Assert.Contains(SubagentTools.SystemPrompt, child);
        Assert.DoesNotContain(GitTools.SyncName, child);
        // A shared member works in its parent's worktree and keeps the branch rule; the pull-request route (the user's /pr) is
        // not its concern, as for an isolated member, so its block is the same with and without an upstream.
        var shared = CodingOverlay.Block(coding with { Child = true });
        Assert.Contains("Your workspace root is your parent's git worktree, on a branch of its own based on main.", shared);
        Assert.Contains("do not switch branches, rewrite or merge into main, or leave a rebase or merge in progress.", shared);
        Assert.DoesNotContain("pull request", shared);
        Assert.DoesNotContain("this conversation's own", shared);
        Assert.Equal(shared, CodingOverlay.Block(coding with { Child = true, HasUpstream = true }));
        // Installed packs' notes are part of the stable block, bounded, in the loader's order.
        var packs = coding with { LanguagePacks = [new("Python", "Use uv run."), new("C#", ""), new("Huge", new string('n', CodingOverlay.MaximumLanguageNotesCharacters))] };
        var withPacks = CodingOverlay.Block(packs);
        Assert.Equal(withPacks, CodingOverlay.Block(packs with { }));
        Assert.Contains("- Python: Use uv run.\n- C#.\n", withPacks);
        Assert.DoesNotContain("- Huge", withPacks);
        Assert.EndsWith("[/Harness coding mode]", withPacks);
        Assert.DoesNotContain("Language packs here", CodingOverlay.Block(coding));
        // The pull-request route is stated as it is: /pr with a GitHub upstream, none without.
        Assert.Contains("no GitHub upstream", CodingOverlay.Block(coding));
        var upstream = CodingOverlay.Block(coding with { HasUpstream = true });
        Assert.Contains("opens or updates with /pr", upstream);
        Assert.DoesNotContain("no GitHub upstream", upstream);
        Assert.Equal("Agent prompt.", CodingOverlay.EffectiveSystemPrompt("Agent prompt.", false, null));
        Assert.Equal("Agent prompt.\n\n" + SubagentTools.SystemPrompt, CodingOverlay.EffectiveSystemPrompt("Agent prompt.", true, null));
    }

    // Every variant of the coding block byte for byte: it is part of every coding agent's cached prefix and token count on every
    // call, so any change to it is deliberate and re-measured.
    [Fact]
    public void TheCodingBlockTextsArePinned()
    {
        const string open = "[Harness coding mode]\n";
        const string tail = "Plan and Build modes: you are in Build mode unless a Harness coding notice at a turn's input says Plan mode.\n" +
            "The Playwright tools run in the agent workspace; files they save are copied here under .playwright-cli/ (worktree_path in their result).\n[/Harness coding mode]";
        var root = new CodingOverlayContext("Parser", "main", Conversation, Child: false);
        const string rootHead = open + "Project: Parser. Your workspace root is this conversation's own git worktree, on a branch of its own " +
            "based on main.\nHarness records a checkpoint after each tool group that changes files and commits your work to this branch at the " +
            "end of every turn. git_inspect shows status, diffs and history; git_checkpoint saves a named milestone or restores files; git_sync " +
            "brings main into this branch.\nStay on this branch: do not switch branches, rewrite main, or leave a rebase or merge in progress " +
            "outside git_sync. Changes reach main only through ";
        Assert.Equal(rootHead + "pull requests, which this local project does not have (it has no GitHub upstream); never merge into it " +
            "yourself.\n" + tail, CodingOverlay.Block(root));
        Assert.Equal(rootHead + "a GitHub pull request from this branch, which the user opens or updates with /pr; never merge into it " +
            "yourself.\n" + tail, CodingOverlay.Block(root with { HasUpstream = true }));
        // A conversation that moved in from a chat, whose earlier messages name the agent workspace.
        string Moved(string? folder) => CodingOverlay.Block(root with { MovedFrom = new("/workspaces/a", folder) });
        const string movedTail = ". Work on these copies, not on absolute paths from earlier messages. A file those messages name may not have been " +
            "copied; if you need it, ask the user for it.\n";
        const string moved = "This conversation began as a chat in the agent workspace /workspaces/a and moved into this project with a copy of its files";
        Assert.Equal(CodingOverlay.Block(root).Replace(tail, moved + ", at the same relative paths" + movedTail + tail, StringComparison.Ordinal), Moved(null));
        Assert.Equal(CodingOverlay.Block(root).Replace(tail, moved + ": the content of the workspace's projects/site/ is this worktree's root" + movedTail + tail,
            StringComparison.Ordinal), Moved("projects/site"));
        // The lead's role joins the main agent's block (which CodingOverlay.LoadAsync decides).
        Assert.Equal(CodingOverlay.Block(root).Replace(tail, CodingLead.Role(ledger: false).ReplaceLineEndings("\n") + tail, StringComparison.Ordinal),
            CodingOverlay.Block(root with { Lead = true }));
        Assert.EndsWith("to investigate for it.\n", CodingLead.Role(ledger: false));
        Assert.Equal(open + "Project: Parser. Your workspace root is your parent's git worktree, on a branch of its own based on main.\n" +
            "Use git_inspect to see status, diffs and history; your parent owns checkpoints and syncing.\nStay on this branch: do not switch " +
            "branches, rewrite or merge into main, or leave a rebase or merge in progress.\n" + tail, CodingOverlay.Block(root with { Child = true }));
        var isolated = new CodingOverlayContext("Parser", "harness/fix-1234abcd", Conversation, false, Member: true);
        Assert.Equal(open + "Project: Parser. Your workspace root is this conversation's own git worktree, on a branch of its " +
            "own based on harness/fix-1234abcd.\nUnlike other subagents you do not share your parent's workspace: " +
            "this worktree started as a snapshot of your parent's (its uncommitted files included), and your parent cannot see your changes " +
            "until it merges this branch. Harness records a checkpoint after each tool group that changes files and commits your work to this " +
            "branch when each activation ends. git_inspect shows status, diffs and history; git_checkpoint saves a named milestone or restores " +
            "files; git_sync brings harness/fix-1234abcd (your parent's current branch) into this branch, so you can resolve conflicts here " +
            "before your parent merges.\nStay on this branch: do not switch branches, change harness/fix-1234abcd or other branches, or leave a " +
            "rebase or merge in progress outside git_sync. Your parent reviews and merges this branch; never merge into its branch yourself. " +
            "Say in your report what is ready to merge.\n" + tail, CodingOverlay.Block(isolated));
        Assert.Equal(CodingOverlay.Block(isolated), CodingOverlay.Block(isolated with { HasUpstream = true }));
    }

    // A subagent member has no ask_user: its Plan-mode notice and refusals send it to its parent. The root's texts are
    // pinned byte for byte (its cached context and token count stay as they were).
    [Fact]
    public void PlanModeSendsAMemberToItsParentAndKeepsTheRootsText()
    {
        const string RootSentence = "When the plan is ready, call ask_user with intent request_build_mode to ask the user to switch to " +
            "Build mode (they get a Switch to Build control; the Plan/Build toggle and /build also switch).\n[/Harness coding notice]";
        Assert.EndsWith("exec runs with the worktree read-only (only .harness/plans, .home and .tmp are writable). " + RootSentence,
            CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [])!);
        var member = CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [], member: true)!;
        // One that can reach a device is told what Plan mode allows there; for the others the text is as it was.
        Assert.EndsWith(RootSentence.Replace("[/Harness", "On a device, file_read, file_list, file_search, desktop_view and desktop_record work, and " +
            "node_copy from it into .harness/plans/; commands, file changes, and mouse and keyboard input there are refused.\n[/Harness", StringComparison.Ordinal),
            CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [], devices: true)!);
        Assert.Null(CodingOverlay.FrameContent(CodingMode.Plan, "plan", Conversation, [], devices: true));
        Assert.DoesNotContain("ask_user", member, StringComparison.Ordinal);
        Assert.EndsWith("writable). When the plan is ready, tell your parent (team send to: parent, or your report); only the user " +
            "switches to Build mode.\n[/Harness coding notice]", member);
        // A shared member works in its parent's worktree: the plan file is its parent's and it has git_inspect only.
        Assert.Equal("[Harness coding notice: Plan mode]\nThis conversation is in Plan mode: investigate and plan, but do not change the " +
            $"project. file_edit and file_create work only under .harness/plans/; {CodingOverlay.PlanPath(Conversation)} is your parent's " +
            "plan (change it only if your task says so). exec runs with the worktree read-only (only .harness/plans, .home and .tmp are " +
            "writable). Put your findings in your report or tell your parent (team send to: parent); only the user switches to Build " +
            "mode.\n[/Harness coding notice]",
            CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [], member: true, shared: true));
        Assert.Equal("git_checkpoint was not run: this conversation is in Plan mode, which does not change the branch or files. Ask the user " +
            "to switch to Build mode first (ask_user with intent request_build_mode); git_inspect still works.", Plan(GitTools.CheckpointName).Refusal!.Error);
        foreach (var refusal in new[] { Plan(true, GitTools.SyncName), Plan(true, FileTools.EditName, "src/app.cs") })
        {
            Assert.DoesNotContain("ask_user", refusal.Refusal!.Error, StringComparison.Ordinal);
            Assert.Contains("ask your parent (team send to: parent) to have the user switch to Build mode", refusal.Refusal.Error,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ModeNoticesAreDueOnlyOnChangeAndRewindNotesOnce()
    {
        Assert.Null(CodingOverlay.FrameContent(CodingMode.Build, null, Conversation, []));
        Assert.Null(CodingOverlay.FrameContent(CodingMode.Plan, "plan", Conversation, []));
        var plan = CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [])!;
        Assert.StartsWith("[Harness coding notice: Plan mode]", plan);
        Assert.Contains(CodingOverlay.PlanPath(Conversation), plan);
        Assert.StartsWith("[Harness coding notice: Build mode]", CodingOverlay.FrameContent(CodingMode.Build, "plan", Conversation, []));
        // The root is told about its git tools; a member, which may have git_inspect only, is told about no tool it may lack.
        Assert.Contains("use git_checkpoint and git_sync", CodingOverlay.FrameContent(CodingMode.Build, "plan", Conversation, []));
        var memberBuild = CodingOverlay.FrameContent(CodingMode.Build, "plan", Conversation, [], null, true)!;
        Assert.Contains("you may change files and run commands with write access. A plan", memberBuild);
        Assert.DoesNotContain("git_", memberBuild);
        var note = CodingOverlay.FrameContent(CodingMode.Build, "build", Conversation,
            [new(Guid.NewGuid(), 4, "turn", new DateTime(2026, 10, 26, 12, 0, 0, DateTimeKind.Utc), 3)])!;
        Assert.StartsWith("[Harness coding notice]\nThe user restored this conversation's files to checkpoint 4 (turn, 2026-10-26 12:00:00Z): 3 file(s)", note);
    }

    [Fact]
    public void ABranchedConversationIsToldItsOwnWorktreeAndWhereThePlanIs()
    {
        const string Rest = "Absolute paths, branch names and running processes in earlier messages are the original's; use the same relative paths " +
            "here. Files that git ignores (installed dependencies, build output, local settings) were not copied.";
        string? Note(bool exact, string? plan) => CodingOverlay.FrameContent(CodingMode.Build, "build", Conversation, [],
            branched: new("/workspaces/projects/p/worktrees/w", "harness/parser-1", exact, plan));
        Assert.Equal("[Harness coding notice]\nThis branched conversation has a git worktree of its own, /workspaces/projects/p/worktrees/w, on branch " +
            $"harness/parser-1, with the files as they were at this point. {Rest}\n[/Harness coding notice]", Note(true, null));
        Assert.Contains($"harness/parser-1. Not all files are as they were at this point: read them again before relying on what earlier messages say " +
            $"about them. {Rest} The plan so far is at .harness/plans/p.md.\n", Note(false, ".harness/plans/p.md"));
    }

    [Fact]
    public void TheUsersOwnSyncAndMilestoneAreNotedInOrderWithWhatMoved()
    {
        var at = new DateTime(2026, 11, 11, 9, 0, 0, DateTimeKind.Utc);
        var note = CodingOverlay.FrameContent(CodingMode.Build, "build", Conversation,
            [new(Guid.NewGuid(), 6, "turn", at.AddMinutes(10), 2)], checkpoints:
            [
                new(Guid.NewGuid(), 7, "milestone", "Before the refactor", "0123456789abcdef0123456789abcdef01234567", at.AddMinutes(20), 3),
                new(Guid.NewGuid(), 5, "sync", "Synced with main", "89abcdef0123456789abcdef0123456789abcdef", at, 0)
            ])!;
        Assert.Equal("[Harness coding notice]\n" +
            "The user synced this branch outside a turn (checkpoint 5, Synced with main, 2026-11-11 09:00:00Z): it was rebased onto its " +
            "base branch, so files changed underneath the earlier messages and this branch's own commits have new IDs. Re-read files " +
            "before relying on what earlier messages say about them.\n" +
            "The user restored this conversation's files to checkpoint 6 (turn, 2026-11-11 09:10:00Z): 2 file(s) changed underneath the " +
            "earlier messages. Re-read files before relying on what earlier messages say about them.\n" +
            "The user saved a milestone outside a turn (checkpoint 7, \"Before the refactor\", commit 0123456789ab, 2026-11-11 09:20:00Z): " +
            "the 3 file(s) that were uncommitted are committed on this branch. No file content changed.\n" +
            "[/Harness coding notice]", note);
        // Nothing the user did, nothing said.
        Assert.Null(CodingOverlay.FrameContent(CodingMode.Build, "build", Conversation, [], checkpoints: []));
    }

    [Fact]
    public void AForkNoteNamesItsSourceConversationAndCheckpointAndJoinsAModeNotice()
    {
        var commit = new string('a', 40);
        var fork = CodingOverlay.FrameContent(CodingMode.Build, null, Conversation, [],
            new("Fix the \"parser\"", 3, "turn", "Coder: Parse numbers", commit))!;
        Assert.Equal("[Harness coding notice]\nThis conversation was forked from the conversation \"Fix the \"parser\"\" at its " +
            "checkpoint 3 (turn: Coder: Parse numbers, commit aaaaaaaaaaaa). This branch and its files start from that checkpoint, " +
            "but that conversation's messages are not part of this transcript; use git_inspect (history, diff) to see what the " +
            "branch already contains.\n[/Harness coding notice]", fork);
        var deleted = CodingOverlay.FrameContent(CodingMode.Plan, null, Conversation, [], new(null, 1, "base", null, commit))!;
        Assert.StartsWith("[Harness coding notice: Plan mode]", deleted);
        Assert.Contains("forked from a conversation that no longer exists at its checkpoint 1 (base, commit aaaaaaaaaaaa)", deleted);
        var long_ = CodingOverlay.FrameContent(CodingMode.Build, null, Conversation, [], new(new string('t', 5000), 2, "snapshot", null, commit))!;
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(long_) <= CodingSchema.MaximumFrameContentBytes);
    }

    [Fact]
    public void InstructionAndCodingFramesAtOneAnchorReloadInTheOrderTheyWereSent()
    {
        var anchor = Guid.NewGuid();
        var user = HarnessMessage.User("Do the task").WithSource(anchor);
        RuntimeStatusFrame instructions = new(anchor, false, "[instructions]", RuntimeFrameKind.ProjectInstructions, "sha");
        RuntimeStatusFrame coding = new(anchor, false, "[plan notice]", RuntimeFrameKind.Coding, "plan");
        // Live: each frame is applied when recorded, the later one outside the earlier.
        var live = RuntimeStatusFrames.ProjectInstructionsOnly(RuntimeStatusFrames.ProjectInstructionsOnly([user], [instructions]), [coding]);
        var reloaded = RuntimeStatusFrames.ProjectInstructionsOnly([user], [instructions, coding]);
        Assert.Equal("[plan notice]\n\n[instructions]\n\nDo the task", live[0].Content);
        Assert.Equal(live[0].Content, reloaded[0].Content);
    }

    [Fact]
    public void BranchNamesAreValidUniqueRefNamesAndDefaultBranchesAreValidated()
    {
        Assert.Equal("harness/fix-the-parser-11111111", CodingSchema.BranchName("Fix  the PARSER!", Conversation));
        Assert.Equal("harness/creme-brulee-11111111", CodingSchema.BranchName("Crème brûlée", Conversation));
        Assert.Equal("harness/conversation-11111111", CodingSchema.BranchName("!!!", Conversation));
        Assert.Matches("^harness/[a-z0-9][a-z0-9-]{0,62}$", CodingSchema.BranchName(new string('x', 300), Conversation));
        // A separator at the 40-character cut leaves no hyphen before the conversation suffix.
        Assert.Equal($"harness/{new string('x', 39)}-11111111", CodingSchema.BranchName(new string('x', 39) + " yz", Conversation));
        Assert.True(CodingSchema.IsValidDefaultBranch("main"));
        Assert.True(CodingSchema.IsValidDefaultBranch("release-1.2"));
        Assert.True(CodingSchema.IsValidDefaultBranch("harness-main"));
        // "harness" cannot exist beside the conversation branches harness/<slug> (git stores a branch as a file).
        foreach (var invalid in new[] { "", "-main", "a..b", "x.lock", "HEAD", "feature/x", "a b", "harness", "Harness" })
            Assert.False(CodingSchema.IsValidDefaultBranch(invalid));
    }

    [Fact]
    public void TurnCommitMessagesAreDeterministic()
    {
        var run = Guid.NewGuid();
        var checkpoint = Guid.NewGuid();
        var message = CodingService.TurnCommitMessage("Ada", "\n  Add the parser\nand tests", new(2, 30, 4), run, Conversation, checkpoint, 1);
        Assert.Equal($"Ada: Add the parser\n\n2 file(s) changed, 30 insertion(s), 4 deletion(s).\n1 untracked file(s) above 5 MiB were left out.\n" +
                     $"\nHarness-Run: {run:D}\nHarness-Conversation: {Conversation:D}\nHarness-Checkpoint: {checkpoint:D}\n", message);
        var subject = CodingService.TurnCommitMessage("Ada", new string('w', 200), GitDiffStats.Empty, run, Conversation, checkpoint, 0).Split('\n')[0];
        Assert.Equal(72, subject.Length);
        Assert.Equal("Turn changes", CodingService.FirstLine("   \n"));
    }

    [Fact]
    public void ImportSourcePathsAreRelativeWithoutDotSegments()
    {
        Assert.Equal(".", ProjectImport.NormalizeSourcePath(null));
        Assert.Equal(".", ProjectImport.NormalizeSourcePath(" / "));
        Assert.Equal("src/app", ProjectImport.NormalizeSourcePath("/src/app/"));
        foreach (var invalid in new[] { "../x", "a/../b", "a//b", "a/./b", "a\u0001b" })
            Assert.Null(ProjectImport.NormalizeSourcePath(invalid));
    }

    [Fact]
    public async Task SnapshotRequestsQueuedBehindACaptureAreCoveredByTheNextCapture()
    {
        var gates = new CodingConversationGates();
        var conversation = Guid.NewGuid();
        var first = await gates.EnterAsync(conversation, TestContext.Current.CancellationToken);
        Assert.False(first.Covered(out _));
        var waiting = gates.EnterAsync(conversation, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        // The holder's capture started before the waiter's request: it does not cover it.
        first.Captured(first.CurrentRequest - 1, null);
        first.Dispose();
        using (var second = await waiting)
        {
            Assert.False(second.Covered(out _));
            var queued = gates.EnterAsync(conversation, TestContext.Current.CancellationToken);
            second.Captured(second.CurrentRequest, null); // Started after the queued request was made.
            second.Dispose();
            using var third = await queued;
            Assert.True(third.Covered(out _));
        }
    }
}
