using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The projects module as the upstream subsystem's project directory (UpstreamContracts.cs):
/// projects and conversation branches come from the coding store, branch tips from the bare
/// repository through the sandboxed runner. A merged pull request marks the branch merged and
/// schedules reconciliation, which removes its worktree and archives the branch (CodingMaintenance).
/// </summary>
internal sealed class CodingUpstreamDirectory(CodingStore store, GitEngine engine, AssistantDeltaBroadcaster? broadcaster = null)
    : IUpstreamProjectDirectory
{
    public async Task<UpstreamProjectRecord?> FindProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        await store.GetProjectAsync(ownerUserId, projectId, cancellationToken) is { } project
            ? new(project.Id, project.OwnerUserId, project.Name, project.DefaultBranch)
            : null;

    public async Task<Guid?> FindConversationProjectAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        (await store.GetBranchAsync(ownerUserId, conversationId, cancellationToken))?.ProjectId;

    public async Task<UpstreamBranchRecord?> FindConversationBranchAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken, string? knownTip = null)
    {
        var branch = await store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
        if (branch is null) return null;
        var tip = knownTip ?? await engine.ResolveAsync(branch.ProjectRoot, $"refs/heads/{branch.BranchName}", cancellationToken);
        if (tip is null) return null; // Archived after merge or abandonment.
        var summaries = new List<string>();
        await using (var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT label FROM (
                SELECT label, sequence FROM coding_checkpoints
                WHERE conversation_id = @conversation AND kind IN ('turn', 'milestone') AND label IS NOT NULL
                  AND label <> ALL(@branched)
                ORDER BY sequence DESC LIMIT @limit) recent
            ORDER BY sequence;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("limit", UpstreamService.MaximumTurnSummaries);
            // Where a branched conversation started is no change.
            command.Parameters.AddWithValue("branched", CodingService.BranchedLabels);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) summaries.Add(reader.GetString(0));
        }
        return new(branch.ProjectId, branch.ConversationId, branch.BranchName["harness/".Length..], tip, branch.Title, summaries);
    }

    public async Task MarkBranchMergedAsync(Guid ownerUserId, Guid projectId, Guid conversationId, string? mergeCommit,
        CancellationToken cancellationToken)
    {
        await using (var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            UPDATE project_branches SET status = 'merged', merge_commit = COALESCE(@merge, merge_commit),
                status_changed_at = clock_timestamp()
            WHERE conversation_id = @conversation AND project_id = @project AND owner_user_id = @owner AND status <> 'merged';
            UPDATE coding_maintenance SET due_at = LEAST(due_at, clock_timestamp())
            WHERE project_id = @project AND task = 'reconcile';
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.Add(new NpgsqlParameter("merge", NpgsqlDbType.Text)
            {
                Value = GitEngine.IsSha(mergeCommit) ? mergeCommit! : DBNull.Value
            });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        broadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
    }

    public async Task DefaultBranchUpdatedAsync(Guid ownerUserId, Guid projectId, string commit, CancellationToken cancellationToken)
    {
        if (!GitEngine.IsSha(commit)) throw new ArgumentException("The default branch commit must be a full commit ID.", nameof(commit));
        var affected = new List<Guid>();
        await using (var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken))
        {
            var connection = ownerDb.Connection;
            await using (var command = new NpgsqlCommand("""
                UPDATE projects SET main_commit = @commit, updated_at = clock_timestamp()
                WHERE id = @project AND owner_user_id = @owner AND state = 'ready';
                """, connection))
            {
                command.Parameters.AddWithValue("project", projectId);
                command.Parameters.AddWithValue("owner", ownerUserId);
                command.Parameters.AddWithValue("commit", commit);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var conversations = new NpgsqlCommand(
                "SELECT conversation_id FROM coding_conversations WHERE project_id = @project AND owner_user_id = @owner;", connection);
            conversations.Parameters.AddWithValue("project", projectId);
            conversations.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await conversations.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) affected.Add(reader.GetGuid(0));
        }
        // Every branch's behind count changed: the state streams carry the new main commit, which
        // the Projects section follows to re-read its rows.
        foreach (var conversation in affected) broadcaster?.NotifyDurableStateChanged(ownerUserId, conversation);
    }
}
