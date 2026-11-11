using System.Text;
using Npgsql;
using NpgsqlTypes;

/// <summary>A parked branch: an isolated subagent retired with unmerged work, its branch kept for the user (Coding inspector).</summary>
internal sealed record CodingParkedBranch(Guid ConversationId, string Handle, string? Title, string BranchName, DateTime ParkedAt,
    SubagentWorktrees.Unmerged? Unmerged);

/// <summary>The outcome of a user's merge of a parked branch: merged (with the commit) or nothing to merge.</summary>
internal sealed record CodingParkedMerge(string Status, string? Commit, GitDiffStats Stats);

/// <summary>A merge whose conflicts the user cannot resolve here; nothing was changed.</summary>
internal sealed class CodingMergeConflictException(IReadOnlyList<string> conflicts, string handle) : CodingConflictException(
    $"Merging {handle} conflicts with this conversation's branch in {conflicts.Count} {(conflicts.Count == 1 ? "file" : "files")}; nothing was changed. " +
    $"Ask the agent to merge it (git_sync start source: {handle}) and resolve the conflicts.")
{
    internal IReadOnlyList<string> Conflicts { get; } = conflicts;
}

/// <summary>
/// Isolated subagent branches (docs/design/subagents.md#isolated-worktree-members): the fork of a member's branch from its
/// parent's worktree, the squash merge into the parent (git_sync start source, continue, abort), the member's unmerged work,
/// and the parked branches the user inspects, merges or deletes. Git work holds no database lock; the source conversation's
/// git lane is taken before a member's.
/// </summary>
internal sealed partial class CodingService
{
    /// <summary>Where an isolated member's branch starts: a snapshot of the source worktree (tracked and untracked files).</summary>
    internal sealed record SubagentFork(Guid ProjectId, Guid SourceConversationId, string SourceBranch, string Commit);

    // A member's branch as its parent sees it.
    private sealed record MemberBranch(CodingBranch Branch, string Handle, string? SquashedCommit, bool Running);

    /// <summary>
    /// Snapshots <paramref name="worktree"/> (a tool-group checkpoint of the parent's run; the branch does not move) for an
    /// isolated member to start from. Refused while a sync is in progress there.
    /// </summary>
    internal async Task<SubagentFork> ForkForSubagentAsync(CodingWorktree worktree, Guid ownerUserId, Guid runId, int? runSequence,
        CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(ownerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        if (branch.SyncOperation is not null)
            throw new CodingConflictException($"A {branch.SyncOperation} by git_sync is in progress here; continue or abort it before creating an isolated subagent.");
        var checkpoint = await SnapshotLockedAsync(worktree, ownerUserId, runId, runSequence, cancellationToken)
                         ?? await Store.LatestCheckpointAsync(ownerUserId, worktree.ConversationId, cancellationToken)
                         ?? throw new InvalidOperationException("This conversation has no checkpoint to fork an isolated subagent from.");
        return new(branch.ProjectId, branch.ConversationId, branch.BranchName, checkpoint.CommitSha);
    }

    // ---- Member state ----

    private async Task<MemberBranch> ResolveMemberAsync(Guid ownerUserId, Guid parentConversationId, Guid sourceConversationId,
        string handle, CancellationToken cancellationToken)
    {
        Guid memberConversation;
        string? squashed;
        string status;
        bool running;
        Guid? source;
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT m.conversation_id,b.squashed_commit,b.status,b.source_conversation_id,
                EXISTS(SELECT 1 FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.member_id=m.id
                    AND (r.status IN ('queued','running') OR t.settled_at IS NULL))
            FROM team_members m JOIN project_branches b ON b.conversation_id=m.conversation_id AND b.owner_user_id=m.owner_user_id
            WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@parent AND m.handle=@handle;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("parent", parentConversationId);
            command.Parameters.AddWithValue("handle", handle);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new KeyNotFoundException($"{handle} is not an isolated subagent of this conversation (only isolation worktree members have a branch).");
            memberConversation = reader.GetGuid(0);
            squashed = reader.IsDBNull(1) ? null : reader.GetString(1);
            status = reader.GetString(2);
            source = reader.IsDBNull(3) ? null : reader.GetGuid(3);
            running = reader.GetBoolean(4);
        }
        if (status is "abandoned" or "merged")
            throw new CodingConflictException($"{handle}'s branch no longer exists (it was merged, empty or discarded at retirement).");
        if (source != sourceConversationId)
            throw new CodingConflictException($"{handle}'s branch merges into another conversation's branch, not this one.");
        var branch = await Store.GetBranchAsync(ownerUserId, memberConversation, cancellationToken)
                     ?? throw new KeyNotFoundException($"{handle}'s branch record is missing.");
        return new(branch, handle, squashed, running);
    }

    /// <summary>
    /// The member's work as a tree and its branch tip: its worktree captured through the private index while it has one
    /// (uncommitted changes included), else its branch tip.
    /// </summary>
    private async Task<(string Tree, string Tip, ExecRootDescriptor Root)> MemberStateAsync(CodingBranch member, ExecRootDescriptor fallback,
        CancellationToken cancellationToken)
    {
        if (member.WorktreeState == "present")
        {
            using var lease = await gates.EnterAsync(member.ConversationId, cancellationToken);
            var worktree = Worktree(member);
            var captured = await engine.CaptureTreeAsync(worktree.Root, worktree.ServerPath, cancellationToken);
            return (captured.TreeSha, await engine.HeadAsync(worktree.Root, cancellationToken), worktree.Root);
        }
        var tip = await engine.ResolveAsync(fallback, $"refs/heads/{member.BranchName}^{{commit}}", cancellationToken)
                  ?? throw new GitOperationException($"The branch {member.BranchName} is missing.");
        return (await engine.TreeOfAsync(fallback, tip, cancellationToken), tip, fallback);
    }

    /// <summary>
    /// The member's work not contained in its source branch (plan section 6: unmerged), or null: nothing changed since its
    /// last merged state, or merging it into the source branch would change nothing.
    /// </summary>
    private async Task<SubagentWorktrees.Unmerged?> UnmergedAsync(ExecRootDescriptor root, CodingBranch member, string? squashed,
        string tree, string tip, CancellationToken cancellationToken)
    {
        var mergeBase = squashed ?? member.BaseCommit;
        var baseTree = await engine.TreeOfAsync(root, mergeBase, cancellationToken);
        if (baseTree == tree) return null;
        if (await engine.ResolveAsync(root, $"refs/heads/{member.BaseBranch}^{{commit}}", cancellationToken) is not { } sourceTip)
        {
            // The source branch is gone (its conversation's branch was merged and deleted): nothing holds this work, so all of
            // it since the last merge is unmerged. Branch maintenance then parks it for the user instead of failing on it.
            var all = await engine.DiffStatsAsync(root, baseTree, tree, cancellationToken);
            return new(await engine.CountCommitsAsync(root, tip, [mergeBase], cancellationToken), all.FilesChanged, all.Insertions, all.Deletions);
        }
        var probe = await engine.CommitTreeAsync(root, tree, [mergeBase, tip], "Harness unmerged-work probe", engine.HarnessIdentity(),
            cancellationToken);
        // What the merge would change in the source branch: not the member's whole diff, which also holds what it brought in
        // from the source (git_sync) or what the source already has.
        var (merged, clean) = await engine.MergePreviewAsync(root, mergeBase, sourceTip, probe, cancellationToken);
        var sourceTree = await engine.TreeOfAsync(root, sourceTip, cancellationToken);
        if (clean && merged == sourceTree) return null;
        var stats = await engine.DiffStatsAsync(root, sourceTree, merged, cancellationToken);
        var commits = await engine.CountCommitsAsync(root, tip, [mergeBase, sourceTip], cancellationToken);
        return new(commits, stats.FilesChanged, stats.Insertions, stats.Deletions);
    }

    private async Task RecordUnmergedAsync(Guid ownerUserId, Guid memberConversationId, SubagentWorktrees.Unmerged? unmerged,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE project_branches SET unmerged=@unmerged::jsonb
            WHERE conversation_id=@member AND owner_user_id=@owner AND source_conversation_id IS NOT NULL
            RETURNING (SELECT parent_conversation_id FROM team_members WHERE conversation_id=@member);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("member", memberConversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("unmerged", NpgsqlDbType.Text) { Value = (object?)unmerged?.Json() ?? DBNull.Value });
        if (await command.ExecuteScalarAsync(cancellationToken) is Guid parent) Notify(ownerUserId, parent);
    }

    /// <summary>
    /// After an isolated member's activation committed its turn: records its unmerged work, which its report, the expiry
    /// reminders and its retirement read. Never throws except for cancellation (a failure keeps the previous record).
    /// </summary>
    internal async Task RefreshMemberAsync(CodingBranch member, CancellationToken cancellationToken)
    {
        try
        {
            var squashed = await SquashedCommitAsync(member.OwnerUserId, member.ConversationId, cancellationToken);
            var (tree, tip, root) = await MemberStateAsync(member, member.ProjectRoot, cancellationToken);
            await RecordUnmergedAsync(member.OwnerUserId, member.ConversationId,
                await UnmergedAsync(root, member, squashed, tree, tip, cancellationToken), cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Unmerged work of subagent conversation {ConversationId} could not be recorded", member.ConversationId);
        }
    }

    /// <summary>
    /// After an isolated member's git_sync brought its source branch in (or found it already contained): the member's merged
    /// state advances to the source commit it now contains, the graph merge base of its branch and the source branch. A later
    /// merge into the source (its three-way base), the review diff and the unmerged record then start from there, so what the
    /// sync brought in, and the conflicts the member resolved against it, are not merged a second time. Only ever forward:
    /// never to a commit the recorded state (its fork, or its last merge) already contains. The caller holds the member's lane.
    /// </summary>
    internal async Task RecordSyncedSourceAsync(CodingWorktree worktree, CodingBranch member, CancellationToken cancellationToken)
    {
        if (member.SourceConversationId is null) return;
        var root = worktree.Root;
        if (await engine.ResolveAsync(root, $"refs/heads/{member.BaseBranch}^{{commit}}", cancellationToken) is not { } sourceTip
            || await engine.MergeBaseAsync(root, "HEAD", sourceTip, cancellationToken) is not { } integrated)
            return;
        var squashed = await SquashedCommitAsync(member.OwnerUserId, member.ConversationId, cancellationToken);
        var recorded = squashed ?? member.BaseCommit;
        if (integrated == recorded || await engine.IsAncestorAsync(root, integrated, recorded, cancellationToken)) return;
        // Compare-and-set on the state read, and never while the parent merges from the member (SyncAsync refuses a sync then;
        // a merge records its own state when it completes): a merge that completed meanwhile keeps its state. A merge cannot
        // start while the member runs, and a sync runs only in the member's run.
        await using (var ownerDb = await Store.ScopeAsync(member.OwnerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand($"""
            UPDATE project_branches b SET squashed_commit=@integrated
            WHERE b.conversation_id=@member AND b.owner_user_id=@owner AND b.squashed_commit IS NOT DISTINCT FROM @squashed
              AND NOT {SubagentWorktrees.MergingSql("b")};
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("integrated", integrated);
            command.Parameters.AddWithValue("member", member.ConversationId);
            command.Parameters.AddWithValue("owner", member.OwnerUserId);
            command.Parameters.Add(new NpgsqlParameter("squashed", NpgsqlDbType.Text) { Value = (object?)squashed ?? DBNull.Value });
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return;
        }
        // Then the ref that keeps the recorded state reachable whatever the source branch does later (a rewind, a deletion). The
        // previous state is released only once the row no longer names it; until the ref moves, the source branch holds this one.
        await engine.SetRefAsync(root, SubagentWorktrees.SquashRef(member.ConversationId), integrated, cancellationToken);
    }

    // A merge from this member (a parent's git_sync source, in conflicts) is in progress.
    private async Task<bool> IsBeingMergedAsync(CodingBranch member, CancellationToken cancellationToken)
    {
        if (member.SourceConversationId is null) return false;
        await using var ownerDb = await Store.ScopeAsync(member.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM project_branches b WHERE b.conversation_id=@member AND b.owner_user_id=@owner
                AND {SubagentWorktrees.MergingSql("b")});
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("member", member.ConversationId);
        command.Parameters.AddWithValue("owner", member.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private async Task<string?> SquashedCommitAsync(Guid ownerUserId, Guid memberConversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT squashed_commit FROM project_branches WHERE conversation_id=@member AND owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("member", memberConversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // ---- Review: git_inspect diff ref ----

    /// <summary>The member's work since its last merged state (what a merge would bring), as git_inspect diff ref reports it.</summary>
    internal async Task<(CodingWorktreeDiff Diff, string From, string Branch)> MemberDiffAsync(CodingWorktree worktree,
        Guid parentConversationId, string handle, IReadOnlyList<string>? paths, bool statOnly, int maximumBytes,
        CancellationToken cancellationToken)
    {
        var member = await ResolveMemberAsync(worktree.Branch.OwnerUserId, parentConversationId, worktree.ConversationId, handle,
            cancellationToken);
        var (tree, _, root) = await MemberStateAsync(member.Branch, worktree.Root, cancellationToken);
        var from = member.SquashedCommit ?? member.Branch.BaseCommit;
        return (await TreeDiffAsync(root, from, tree, paths, statOnly, maximumBytes, cancellationToken), from, member.Branch.BranchName);
    }

    private async Task<CodingWorktreeDiff> TreeDiffAsync(ExecRootDescriptor root, string from, string tree, IReadOnlyList<string>? paths,
        bool statOnly, int maximumBytes, CancellationToken cancellationToken)
    {
        var fromTree = await engine.TreeOfAsync(root, from, cancellationToken);
        var stats = await engine.DiffStatsAsync(root, fromTree, tree, cancellationToken);
        var (text, truncated) = await engine.DiffAsync(root, fromTree, tree, paths, statOnly, maximumBytes, cancellationToken);
        return new(stats, text, truncated, []);
    }

    // ---- Merge: git_sync start source, continue, abort ----

    /// <summary>
    /// git_sync start with source: squash-merges the member's work since its last merge into <paramref name="worktree"/>
    /// (plan section 6). Needs a clean worktree on its branch, no sync in progress and a member that is not running.
    /// Conflicts stay for continue/abort, as in any sync; a clean merge is committed at once as a sync checkpoint.
    /// </summary>
    internal async Task<GitSyncOutcome> SquashAsync(CodingWorktree worktree, Guid parentConversationId, string handle, Guid runId,
        int? runSequence, string agentName, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        var root = worktree.Root;
        if (branch.SyncOperation is not null)
            throw new CodingConflictException($"A {branch.SyncOperation} is already in progress; use continue or abort.");
        if (await engine.CurrentBranchAsync(root, cancellationToken) != $"refs/heads/{branch.BranchName}")
            throw new CodingConflictException($"The worktree is not on {branch.BranchName}; run `git switch {branch.BranchName}` first.");
        var current = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        if (current.TreeSha != await engine.TreeOfAsync(root, await engine.HeadAsync(root, cancellationToken), cancellationToken))
            throw new CodingConflictException(
                "There are uncommitted changes. Save them first with git_checkpoint action=save (and a message), then merge.");
        var member = await ResolveMemberAsync(branch.OwnerUserId, parentConversationId, worktree.ConversationId, handle, cancellationToken);
        if (member.Running)
            throw new CodingConflictException($"{handle} is running; only a subagent that is not running can be merged. Wait for its report (team wait) or cancel it.");
        if (member.Branch.SyncOperation is { } memberSync)
            throw new CodingConflictException(MidSyncRefusal(handle, memberSync));
        await ClaimSquashAsync(branch, member.Branch.ConversationId, handle, cancellationToken);
        try
        {
            var (tree, tip, _) = await MemberStateAsync(member.Branch, root, cancellationToken);
            var mergeBase = member.SquashedCommit ?? member.Branch.BaseCommit;
            if (tree == await engine.TreeOfAsync(root, mergeBase, cancellationToken))
            {
                await ClearSquashAsync(branch, cancellationToken);
                return new("up_to_date", [], $"{handle} has nothing new since its last merge.");
            }
            // Its first parent is the member's last merged state (the three-way base, so only new work comes), its second the
            // member's tip (so later commit counts exclude what this merge brought).
            var squash = await engine.CommitTreeAsync(root, tree, [mergeBase, tip],
                $"Squash of subagent {handle} ({member.Branch.BranchName})", engine.HarnessIdentity(), cancellationToken);
            await SetSquashCommitAsync(branch, squash, cancellationToken);
            var outcome = await engine.ApplySquashAsync(root, squash, engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
            if (outcome.Status == "conflicts")
            {
                Notify(branch.OwnerUserId, branch.ConversationId);
                return outcome with { Message = $"Merging {handle}: " + outcome.Message };
            }
            return await CompleteSquashAsync(worktree, branch, runId, runSequence, agentName, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await engine.AbortSquashAsync(root, CancellationToken.None);
            await ClearSquashAsync(branch, CancellationToken.None);
            throw;
        }
    }

    // Under the source conversation's row: the squash is claimed with its member while no other merge from that member is in
    // progress and the member is not running (an activation queued, running or unsettled).
    // A member stopped in its own git_sync (conflicts, between its runs) holds a half-rebased or half-merged worktree: merging
    // that would commit its conflict markers. It finishes or aborts its sync first; the parent asks it with team send.
    private static string MidSyncRefusal(string handle, string operation) =>
        $"{handle} is in the middle of its own git_sync ({operation} with conflicts), so its work cannot be merged now. Ask it with " +
        $"team send to finish it (git_sync continue) or abort it (git_sync abort), wait for its report, then merge.";

    private async Task ClaimSquashAsync(CodingBranch branch, Guid memberConversationId, string handle, CancellationToken cancellationToken)
    {
        // Under the member's team lock (taken before any row, SubagentStore.LockTeamAsync): the retirement sweep and the
        // scheduler's admission decide under it too, so the member is neither retired nor started between check and claim.
        await using var ownerDb = await Store.BeginAsync(branch.OwnerUserId, cancellationToken);
        await using (var team = new NpgsqlCommand("SELECT team_conversation_id FROM team_members WHERE conversation_id=@member",
            ownerDb.Connection, ownerDb.Transaction))
        {
            team.Parameters.AddWithValue("member", memberConversationId);
            if (await team.ExecuteScalarAsync(cancellationToken) is Guid teamId)
                await SubagentStore.LockTeamAsync(ownerDb.Connection, ownerDb.Transaction, teamId, cancellationToken);
        }
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations cc SET sync_operation='squash',sync_started_at=clock_timestamp(),sync_source_conversation_id=@member
            WHERE cc.conversation_id=@conversation AND cc.owner_user_id=@owner AND cc.sync_operation IS NULL
              AND NOT EXISTS(SELECT 1 FROM coding_conversations other WHERE other.sync_source_conversation_id=@member)
              AND NOT EXISTS(SELECT 1 FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.child_conversation_id=@member
                  AND (r.status IN ('queued','running') OR t.settled_at IS NULL))
            RETURNING (SELECT sync_operation FROM coding_conversations member_sync WHERE member_sync.conversation_id=@member);
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        command.Parameters.AddWithValue("owner", branch.OwnerUserId);
        command.Parameters.AddWithValue("member", memberConversationId);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new CodingConflictException("The subagent started running, or another merge from it or a sync here is in progress; retry when it ends.");
            // Rechecked with the claim: a member's sync state changes only in its runs, which the claim excludes from here on.
            if (!reader.IsDBNull(0)) throw new CodingConflictException(MidSyncRefusal(handle, reader.GetString(0)));
        }
        await ownerDb.CommitAsync(cancellationToken);
    }

    private async Task SetSquashCommitAsync(CodingBranch branch, string squash, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE coding_conversations SET sync_source_commit=@squash WHERE conversation_id=@conversation AND sync_operation='squash'",
            ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        command.Parameters.AddWithValue("squash", squash);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ClearSquashAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET sync_operation=NULL,sync_started_at=NULL,sync_source_conversation_id=NULL,sync_source_commit=NULL
            WHERE conversation_id=@conversation AND sync_operation='squash';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        Notify(branch.OwnerUserId, branch.ConversationId);
    }

    private async Task<(Guid Member, string? Squash)> SquashStateAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT sync_source_conversation_id,sync_source_commit FROM coding_conversations WHERE conversation_id=@conversation AND sync_operation='squash'",
            ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new CodingConflictException("No merge from a subagent is in progress.");
        return (reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>git_sync continue or abort while a squash merge is in progress (the caller holds the lane).</summary>
    private async Task<GitSyncOutcome> ContinueOrAbortSquashAsync(CodingWorktree worktree, CodingBranch branch, string action, Guid runId,
        int? runSequence, string agentName, CancellationToken cancellationToken)
    {
        if (action != "continue")
        {
            await engine.AbortSquashAsync(worktree.Root, cancellationToken);
            await ClearSquashAsync(branch, cancellationToken);
            return new("aborted", [], "The merge was aborted; the branch and files are as they were before start.");
        }
        if (await engine.StageResolvedAsync(worktree.Root, cancellationToken) is { } unresolved) return unresolved;
        return await CompleteSquashAsync(worktree, branch, runId, runSequence, agentName, cancellationToken);
    }

    // The applied (and resolved) squash becomes one commit on the branch, recorded as a sync checkpoint; the member's merged
    // state moves to the squash and its unmerged work is recorded again (a parked branch fully merged is retired).
    private async Task<GitSyncOutcome> CompleteSquashAsync(CodingWorktree worktree, CodingBranch branch, Guid runId, int? runSequence,
        string agentName, CancellationToken cancellationToken)
    {
        var root = worktree.Root;
        var (memberConversation, squash) = await SquashStateAsync(branch, cancellationToken);
        var member = await Store.GetBranchAsync(branch.OwnerUserId, memberConversation, cancellationToken)
                     ?? throw new KeyNotFoundException("The merged subagent's branch record is missing.");
        var handle = member.BranchName[(member.BranchName.LastIndexOf('/') + 1)..];
        var tree = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        var tip = await engine.HeadAsync(root, cancellationToken);
        var tipTree = await engine.TreeOfAsync(root, tip, cancellationToken);
        var stats = GitDiffStats.Empty;
        if (tree.TreeSha != tipTree)
        {
            stats = await engine.DiffStatsAsync(root, tipTree, tree.TreeSha, cancellationToken);
            var id = Guid.NewGuid();
            var commit = await engine.CommitTreeAsync(root, tree.TreeSha, [tip],
                $"Merge subagent {handle} ({member.BranchName})\n\n{stats.FilesChanged} file(s) changed, {stats.Insertions} insertion(s), " +
                $"{stats.Deletions} deletion(s).\n\nHarness-Run: {runId:D}\nHarness-Conversation: {branch.ConversationId:D}\n" +
                $"Harness-Checkpoint: {id:D}\nHarness-Subagent: {memberConversation:D}",
                engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
            await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", commit, tip, cancellationToken);
            await engine.ResetIndexAsync(root, cancellationToken);
            var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
            await engine.CreateRefAsync(root, reference, commit, cancellationToken);
            await Store.InsertCheckpointAsync(branch.OwnerUserId, new(id, branch.ConversationId, CodingCheckpointKind.Sync, runId, runSequence,
                reference, commit, tree.TreeSha, TextBounds.BoundDiagnostic($"Merged subagent {handle}", CodingSchema.MaximumCheckpointLabelLength),
                stats.FilesChanged, stats.Insertions, stats.Deletions, []), cancellationToken);
        }
        else await engine.ResetIndexAsync(root, cancellationToken); // Clears the cherry-pick's leftovers; nothing to commit.
        await RecordMergedAsync(root, member, squash, cancellationToken);
        await ClearSquashAsync(branch, cancellationToken);
        return new("completed", [], stats.FilesChanged == 0
            ? $"{branch.BranchName} already contained {handle}'s work; nothing was committed."
            : $"Merged {handle} into {branch.BranchName}: {stats.FilesChanged} file(s), +{stats.Insertions} -{stats.Deletions}. " +
              $"A later merge of {handle} brings only its new changes.");
    }

    // The member's merged state becomes the squash (kept by its ref), and its unmerged work is recorded again: the member may
    // have changed since the merge read it. A parked branch with nothing left unmerged is retired (archived, then deleted).
    private async Task RecordMergedAsync(ExecRootDescriptor root, CodingBranch member, string? squash, CancellationToken cancellationToken)
    {
        if (squash is null) return;
        await engine.SetRefAsync(root, SubagentWorktrees.SquashRef(member.ConversationId), squash, cancellationToken);
        await using (var ownerDb = await Store.ScopeAsync(member.OwnerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            UPDATE project_branches SET squashed_commit=@squash,reminded_at=NULL WHERE conversation_id=@member AND owner_user_id=@owner;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("squash", squash);
            command.Parameters.AddWithValue("member", member.ConversationId);
            command.Parameters.AddWithValue("owner", member.OwnerUserId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        var (tree, tip, memberRoot) = await MemberStateAsync(member, root, cancellationToken);
        var unmerged = await UnmergedAsync(memberRoot, member, squash, tree, tip, cancellationToken);
        await RecordUnmergedAsync(member.OwnerUserId, member.ConversationId, unmerged, cancellationToken);
        if (unmerged is null && member.Status == "parked") await RetireParkedAsync(member, cancellationToken);
    }

    // A parked branch whose work is merged or discarded: abandoned, so branch maintenance archives and deletes it now.
    private async Task RetireParkedAsync(CodingBranch member, CancellationToken cancellationToken, bool discard = false)
    {
        await using var ownerDb = await Store.ScopeAsync(member.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE project_branches SET status='abandoned',status_changed_at=clock_timestamp(),
                discarded_at=CASE WHEN @discard THEN clock_timestamp() ELSE discarded_at END
            WHERE conversation_id=@member AND owner_user_id=@owner AND status='parked';
            UPDATE coding_maintenance SET due_at=LEAST(due_at,clock_timestamp()) WHERE project_id=@project AND task='reconcile';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("member", member.ConversationId);
        command.Parameters.AddWithValue("owner", member.OwnerUserId);
        command.Parameters.AddWithValue("project", member.ProjectId);
        command.Parameters.AddWithValue("discard", discard);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (member.SourceConversationId is { } source) Notify(member.OwnerUserId, source);
    }

    // ---- Parked branches (Coding inspector) ----

    internal async Task<IReadOnlyList<CodingParkedBranch>> ParkedBranchesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT b.conversation_id,b.branch_name,m.title,b.status_changed_at,b.unmerged::text FROM project_branches b
            LEFT JOIN team_members m ON m.conversation_id=b.conversation_id
            WHERE b.source_conversation_id=@conversation AND b.status='parked'
            ORDER BY b.status_changed_at DESC,b.conversation_id LIMIT 64;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        var parked = new List<CodingParkedBranch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);
            parked.Add(new(reader.GetGuid(0), name[(name.LastIndexOf('/') + 1)..], reader.IsDBNull(2) ? null : reader.GetString(2), name,
                reader.GetDateTime(3), SubagentWorktrees.Unmerged.Parse(reader.IsDBNull(4) ? null : reader.GetString(4))));
        }
        return parked;
    }

    private async Task<CodingBranch> RequireParkedAsync(Guid ownerUserId, Guid conversationId, Guid memberConversationId,
        CancellationToken cancellationToken)
    {
        var member = await Store.GetBranchAsync(ownerUserId, memberConversationId, cancellationToken);
        if (member is not { Status: "parked" } || member.SourceConversationId != conversationId)
            throw new KeyNotFoundException("No parked branch of this conversation has that id.");
        return member;
    }

    /// <summary>A parked branch's work since its last merge into this conversation, for the inspector.</summary>
    internal async Task<(CodingWorktreeDiff Diff, string From, CodingBranch Member)> ParkedDiffAsync(Guid ownerUserId, Guid conversationId,
        Guid memberConversationId, int maximumBytes, CancellationToken cancellationToken)
    {
        var member = await RequireParkedAsync(ownerUserId, conversationId, memberConversationId, cancellationToken);
        var root = member.ProjectRoot;
        var (tree, _, stateRoot) = await MemberStateAsync(member, root, cancellationToken);
        var from = await SquashedCommitAsync(ownerUserId, member.ConversationId, cancellationToken) ?? member.BaseCommit;
        return (await TreeDiffAsync(stateRoot, from, tree, null, false, maximumBytes, cancellationToken), from, member);
    }

    /// <summary>
    /// The user's merge of a parked branch into its conversation (Coding inspector): refused while the conversation works
    /// (checked and claimed under its row lock, as a rewind) or has uncommitted changes; a conflicting merge is undone and
    /// refused (the agent resolves conflicts with git_sync). A clean merge is one commit on the conversation's branch.
    /// </summary>
    internal async Task<CodingParkedMerge> MergeParkedAsync(Guid ownerUserId, Guid conversationId, Guid memberConversationId,
        CancellationToken cancellationToken)
    {
        var member = await RequireParkedAsync(ownerUserId, conversationId, memberConversationId, cancellationToken);
        var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        Guid claim;
        await using (var ownerDb = await Store.BeginAsync(ownerUserId, cancellationToken))
        {
            await CodingStore.LockIdleConversationAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, conversationId,
                "merge a parked branch", cancellationToken);
            RequireSettled(conversationId, "merge a parked branch");
            claim = await CodingStore.ClaimGitOperationAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, conversationId, cancellationToken);
            await ownerDb.CommitAsync(cancellationToken);
        }
        try
        {
            using var lease = await gates.EnterAsync(conversationId, cancellationToken);
            branch = await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken) ?? branch;
            var worktree = Worktree(branch);
            var root = worktree.Root;
            var handle = member.BranchName[(member.BranchName.LastIndexOf('/') + 1)..];
            if (branch.SyncOperation is not null)
                throw new CodingConflictException($"A {branch.SyncOperation} by git_sync is in progress in this conversation; the agent must finish it first.");
            if (await engine.CurrentBranchAsync(root, cancellationToken) != $"refs/heads/{branch.BranchName}")
                throw new CodingConflictException($"The worktree is not on {branch.BranchName}.");
            var current = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
            var head = await engine.HeadAsync(root, cancellationToken);
            if (current.TreeSha != await engine.TreeOfAsync(root, head, cancellationToken))
                throw new CodingConflictException("The conversation has uncommitted changes (they are committed when its turn ends); merge after that.");
            var squashed = await SquashedCommitAsync(ownerUserId, member.ConversationId, cancellationToken);
            var (tree, tip, _) = await MemberStateAsync(member, root, cancellationToken);
            var mergeBase = squashed ?? member.BaseCommit;
            if (tree == await engine.TreeOfAsync(root, mergeBase, cancellationToken))
            {
                await RetireParkedAsync(member, cancellationToken);
                return new("up_to_date", null, GitDiffStats.Empty);
            }
            var squash = await engine.CommitTreeAsync(root, tree, [mergeBase, tip],
                $"Squash of subagent {handle} ({member.BranchName})", engine.HarnessIdentity(), cancellationToken);
            var outcome = await engine.ApplySquashAsync(root, squash, engine.HarnessIdentity(), cancellationToken);
            if (outcome.Status == "conflicts")
            {
                await engine.AbortSquashAsync(root, CancellationToken.None);
                throw new CodingMergeConflictException(outcome.Conflicts, handle);
            }
            string? commit = null;
            var stats = GitDiffStats.Empty;
            try
            {
                var merged = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
                var headTree = await engine.TreeOfAsync(root, head, cancellationToken);
                if (merged.TreeSha != headTree)
                {
                    stats = await engine.DiffStatsAsync(root, headTree, merged.TreeSha, cancellationToken);
                    commit = await engine.CommitTreeAsync(root, merged.TreeSha, [head],
                        $"Merge parked subagent branch {handle}\n\n{stats.FilesChanged} file(s) changed, {stats.Insertions} insertion(s), " +
                        $"{stats.Deletions} deletion(s); merged by the user.\n\nHarness-Conversation: {conversationId:D}\nHarness-Subagent: {member.ConversationId:D}",
                        engine.HarnessIdentity(), cancellationToken);
                    await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", commit, head, cancellationToken);
                }
                await engine.ResetIndexAsync(root, cancellationToken);
            }
            catch (Exception) when (commit is null)
            {
                await engine.AbortSquashAsync(root, CancellationToken.None);
                throw;
            }
            await RecordMergedAsync(root, member, squash, cancellationToken);
            Notify(ownerUserId, conversationId);
            return new(commit is null ? "up_to_date" : "merged", commit, stats);
        }
        finally
        {
            await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim);
        }
    }

    /// <summary>The user deletes a parked branch: branch maintenance archives it (30 days, as any abandoned branch) and deletes it.</summary>
    internal async Task DeleteParkedAsync(Guid ownerUserId, Guid conversationId, Guid memberConversationId, CancellationToken cancellationToken)
    {
        var member = await RequireParkedAsync(ownerUserId, conversationId, memberConversationId, cancellationToken);
        await RetireParkedAsync(member, cancellationToken, discard: true);
    }

    // ---- Branch maintenance (CodingMaintenance.ReconcileAsync) ----

    /// <summary>
    /// Before a retired member's worktree is removed: an abandoned branch that was not discarded is checked once more and
    /// parked instead when it still holds unmerged work (retirement read a record; this reads git). Returns the status to
    /// apply (parked or abandoned). A parked branch's uncommitted worktree content is committed to it first, so removing the
    /// directory loses nothing. The caller holds the member's git lane and its worktree claim.
    /// </summary>
    internal async Task<string> SettleMemberWorktreeAsync(CodingBranch member, bool discarded, CancellationToken cancellationToken)
    {
        if (member.WorktreeState is "removed" or "pending" || (member.Status == "abandoned" && discarded)) return member.Status;
        var worktree = Worktree(member);
        var root = worktree.Root;
        var captured = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        var tip = await engine.HeadAsync(root, cancellationToken);
        var status = member.Status;
        if (status == "abandoned")
        {
            var unmerged = await UnmergedAsync(root, member, await SquashedCommitAsync(member.OwnerUserId, member.ConversationId,
                cancellationToken), captured.TreeSha, tip, cancellationToken);
            if (unmerged is null) return status;
            status = "parked";
            await ParkAsync(member, unmerged, cancellationToken);
        }
        if (captured.TreeSha != await engine.TreeOfAsync(root, tip, cancellationToken)
            && await engine.CurrentBranchAsync(root, cancellationToken) == $"refs/heads/{member.BranchName}")
        {
            var commit = await engine.CommitTreeAsync(root, captured.TreeSha, [tip],
                "Harness: uncommitted work at the subagent's retirement\n\nHarness-Conversation: " + member.ConversationId.ToString("D"),
                engine.HarnessIdentity(), cancellationToken);
            await engine.MoveRefAsync(root, $"refs/heads/{member.BranchName}", commit, tip, cancellationToken);
        }
        return status;
    }

    // An abandoned (not discarded) member branch that still holds unmerged work is parked, and its parent told once.
    private async Task ParkAsync(CodingBranch member, SubagentWorktrees.Unmerged unmerged, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.BeginAsync(member.OwnerUserId, cancellationToken);
        Guid? memberId = null, parent = null;
        // The team lock before any row (SubagentStore.LockTeamAsync): the notice inserts key-share the team's runs.
        await using (var team = new NpgsqlCommand("SELECT team_conversation_id FROM team_members WHERE conversation_id=@member",
            ownerDb.Connection, ownerDb.Transaction))
        {
            team.Parameters.AddWithValue("member", member.ConversationId);
            if (await team.ExecuteScalarAsync(cancellationToken) is Guid teamId)
                await SubagentStore.LockTeamAsync(ownerDb.Connection, ownerDb.Transaction, teamId, cancellationToken);
        }
        await using (var command = new NpgsqlCommand("""
            UPDATE project_branches SET status='parked',unmerged=@unmerged::jsonb,status_changed_at=clock_timestamp()
            WHERE conversation_id=@member AND owner_user_id=@owner AND status='abandoned';
            SELECT id,parent_conversation_id FROM team_members WHERE conversation_id=@member;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("member", member.ConversationId);
            command.Parameters.AddWithValue("owner", member.OwnerUserId);
            command.Parameters.AddWithValue("unmerged", unmerged.Json());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken)) { }
            if (await reader.ReadAsync(cancellationToken)) (memberId, parent) = (reader.GetGuid(0), reader.GetGuid(1));
        }
        var handle = member.BranchName[(member.BranchName.LastIndexOf('/') + 1)..];
        if (memberId is { } id && parent is { } recipient)
            await SubagentWorktrees.NotifyAsync(ownerDb.Connection, ownerDb.Transaction, member.OwnerUserId, recipient, [id], wake: false,
                $"[Harness worktree notice] {handle} retired, but its worktree still held unmerged work ({unmerged.Describe()}). Its branch " +
                $"{member.BranchName} is parked for the user (Coding inspector: inspect, merge or delete). You can still merge it with " +
                $"git_sync start source: {handle}.", cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        if (member.SourceConversationId is { } source) Notify(member.OwnerUserId, source);
    }

    /// <summary>Whether a member branch was discarded by its parent or the user (deleted without a final check).</summary>
    internal async Task<bool> DiscardedAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT discarded_at IS NOT NULL FROM project_branches WHERE conversation_id=@conversation AND owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
