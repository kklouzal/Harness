using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Which files a message of a project conversation has: those the turn after it found, or would find now. As the database
/// has it, and equal to an earlier reading when nothing that decides it has changed since.
/// </summary>
/// <param name="Before">The time up to which checkpoints, rewinds and changes count.</param>
/// <param name="Now">Nothing came after the message: the files are those in the worktree, changes by hand included.</param>
/// <param name="Checkpoint">The checkpoint with these files, or the last one before them.</param>
/// <param name="SafetyCommit">A rewind that waits is about to hide the message: the files from before it.</param>
/// <param name="PreviousTip">The git branch before that rewind.</param>
/// <param name="Unfinished">A sync is unfinished; the checkpoint is the last one from before it.</param>
/// <param name="Unrecorded">A checkpoint after this one could not be recorded.</param>
internal sealed record BranchPointFiles(DateTime Before, bool Now, Guid? NextTurn, Guid? Checkpoint, int Newest, Guid? NewestRewind,
    string? SafetyCommit, string? PreviousTip, string Mode, string Worktree, bool Unfinished, DateTime? MovedAt, bool Unrecorded)
{
    internal static async Task<BranchPointFiles> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversation,
        ConversationBranchPoint point, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            WITH following AS (
                SELECT r.id, r.created_at FROM runs r
                WHERE @follows AND r.conversation_id = @conversation AND r.transcript_hidden_by IS NULL AND r.status <> 'queued'
                  AND CASE WHEN @run::uuid IS NULL THEN r.created_at >= @point_at ELSE (r.created_at, r.id) > (@run_at, @run) END
                ORDER BY r.created_at, r.id LIMIT 1
            ), held AS (
                SELECT w.created_at, w.safety_commit, w.previous_tip FROM coding_rewinds w
                WHERE @follows AND w.conversation_id = @conversation AND w.state = 'pending' AND NOT EXISTS(SELECT 1 FROM following)
                  AND (w.target_run_id <> @run OR w.hides_target OR w.visible_through_run_sequence IS NOT NULL)
            ), target AS (
                SELECT COALESCE(following.created_at, CASE WHEN @follows THEN 'infinity' ELSE @run_at END) AS created_at,
                       COALESCE(following.id, CASE WHEN @follows THEN 'ffffffff-ffff-ffff-ffff-ffffffffffff' ELSE @run END) AS id,
                       COALESCE(@until, following.created_at, held.created_at, CASE WHEN @follows THEN 'infinity' ELSE @run_at END) AS before,
                       @through::integer AS through, COALESCE(cc.sync_started_at, 'infinity') AS cap
                FROM coding_conversations cc LEFT JOIN following ON TRUE LEFT JOIN held ON TRUE
                WHERE cc.conversation_id = @conversation
            ), {CodingStore.FilesAtTargetSql}, chosen AS (
                SELECT k.id, k.created_at FROM coding_checkpoints k
                WHERE k.id = COALESCE(@checkpoint, (SELECT id FROM files)) AND k.conversation_id = @conversation
            )
            SELECT target.before, (SELECT id FROM following), chosen.id,
                   COALESCE((SELECT max(sequence) FROM coding_checkpoints WHERE conversation_id = @conversation), 0),
                   (SELECT id FROM coding_rewinds WHERE conversation_id = @conversation AND state <> 'redone' ORDER BY created_at DESC LIMIT 1),
                   (SELECT safety_commit FROM held), (SELECT previous_tip FROM held),
                   CASE WHEN target.created_at = 'infinity' THEN cc.mode ELSE COALESCE((
                       SELECT f.mode FROM coding_frames f JOIN runs r ON r.id = f.run_id
                       WHERE r.conversation_id = @conversation AND r.transcript_hidden_by IS NULL AND (r.created_at, r.id) <= (target.created_at, target.id)
                       ORDER BY r.created_at DESC, r.id DESC LIMIT 1), 'build') END,
                   b.worktree_state, @checkpoint IS NULL AND target.cap < target.before, cc.moved_from_chat_at,
                   EXISTS(SELECT 1 FROM coding_diagnostics d WHERE d.conversation_id = @conversation AND d.kind = 'snapshot_failed'
                       AND d.last_seen_at > chosen.created_at AND d.last_seen_at < target.before)
            FROM target JOIN coding_conversations cc ON cc.conversation_id = @conversation
            JOIN project_branches b ON b.conversation_id = @conversation LEFT JOIN chosen ON TRUE;
            """, connection, transaction);
        // A reply, or a note of the person's without a turn, has the files that the next turn found. Any other point is in a turn.
        var follows = point.CheckpointId is null && (point.RunId is null || point.KeepsRun && point.Part is null);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("follows", follows);
        command.Parameters.AddWithValue("point_at", point.CreatedAt);
        command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)point.RunId ?? DBNull.Value;
        command.Parameters.Add("run_at", NpgsqlDbType.TimestampTz).Value = (object?)point.RunCreatedAt ?? DBNull.Value;
        command.Parameters.Add("until", NpgsqlDbType.TimestampTz).Value = point.CheckpointId is not null || point.Part is not null ? point.AsOf : DBNull.Value;
        command.Parameters.Add("through", NpgsqlDbType.Integer).Value = (object?)point.Part?.AfterSequence ?? DBNull.Value;
        command.Parameters.Add("checkpoint", NpgsqlDbType.Uuid).Value = (object?)point.CheckpointId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("The project conversation has no coding state.");
        var next = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        var safety = reader.IsDBNull(5) ? null : reader.GetString(5);
        return new(reader.GetDateTime(0), follows && next is null && safety is null, next, reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetGuid(4), safety, reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7), reader.GetString(8), reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetDateTime(10), reader.GetBoolean(11));
    }
}

/// <summary>
/// What a branch of a project conversation starts with. <c>Commit</c> is where its git branch begins; <c>Checkpoint</c> the
/// original's checkpoint with (nearly) these files; <c>Changes</c> what they have on top of it. <c>LargeFiles</c> are untracked files
/// that no checkpoint holds and that are copied from the original's worktree. <c>Differs</c>: the files of the point cannot be
/// restored exactly, in one sentence for the person.
/// </summary>
internal sealed record BranchStart(BranchPointFiles Point, Guid ProjectId, Guid AgentId, Guid Id, string Commit, string? Tree,
    CodingCheckpoint? Checkpoint, GitDiffStats Changes, IReadOnlyList<string> LargeFiles, string? Differs);

/// <summary>
/// Branches of project conversations (docs/coding.md "Branch a conversation"): the files of a point, the git commit a branch
/// starts at, and the worktree of the branch with what Harness keeps in it. The history is copied by
/// <see cref="ConversationBranchService"/>, whose transaction holds no git work.
/// </summary>
internal sealed partial class CodingService
{
    internal const string BranchedLabel = "Branched here";
    private const string BranchedInPartLabel = "Branched here, some files differ";
    internal static readonly string[] BranchedLabels = [BranchedLabel, BranchedInPartLabel];
    private const int SettleAttempts = 100;

    internal async Task<BranchStart> PrepareBranchAsync(Guid ownerUserId, Guid conversationId, ConversationBranchPoint point,
        CancellationToken cancellationToken)
    {
        var source = await SourceAsync();
        await engine.RequireProjectTreeAsync(ownerUserId, source.ProjectId, cancellationToken);
        var files = await PointFilesAsync();
        // A turn that has just ended still commits its changes.
        for (var attempt = 1; files.Now && IsSettling(conversationId); attempt++)
        {
            if (attempt > SettleAttempts) RequireSettled(conversationId, "branch");
            await Task.Delay(100, cancellationToken);
            files = await PointFilesAsync();
        }
        if (!files.Now) return await RecordedStartAsync(source, files, unread: false, cancellationToken);
        // The lane: no checkpoint, commit or restore of the original meanwhile.
        using var lease = await gates.EnterAsync(conversationId, cancellationToken);
        (source, files) = (await SourceAsync(), await PointFilesAsync());
        if (!files.Now || files.Unfinished || files.Worktree is not ("present" or "reclaiming"))
            return await RecordedStartAsync(source, files, unread: false, cancellationToken);
        try
        {
            var tree = await engine.CaptureTreeAsync(source.BuildRoot, Worktree(source).ServerPath, cancellationToken);
            var head = await engine.HeadAsync(source.BuildRoot, cancellationToken);
            var checkpoint = await PointCheckpointAsync(source, files, cancellationToken);
            return await StartAsync(source, files, checkpoint, tree.TreeSha, head, null, tree.OmittedFiles, null, cancellationToken);
        }
        catch (Exception failure) when (IsGitFailure(failure))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "The files of conversation {ConversationId} could not be read for a branch", conversationId);
            return await RecordedStartAsync(source, files, unread: true, cancellationToken);
        }

        async Task<CodingBranch> SourceAsync() => await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken)
            ?? throw new KeyNotFoundException("Conversation was not found.");

        async Task<BranchPointFiles> PointFilesAsync()
        {
            await using var ownerDb = await Store.BeginAsync(ownerUserId, cancellationToken);
            return await BranchPointFiles.ReadAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, point, cancellationToken);
        }
    }

    private static bool IsGitFailure(Exception failure) => failure is GitOperationException or OwnerRuntimeUnavailableException or IOException
        || failure is InvalidOperationException and not ProjectStorageOfflineException;

    private async Task<CodingCheckpoint?> PointCheckpointAsync(CodingBranch source, BranchPointFiles files, CancellationToken cancellationToken) =>
        files.Checkpoint is { } id ? await Store.GetCheckpointAsync(source.OwnerUserId, source.ConversationId, id, cancellationToken) : null;

    // The files as a checkpoint, a rewind's safety point or the archive of a removed worktree has them.
    private async Task<BranchStart> RecordedStartAsync(CodingBranch source, BranchPointFiles files, bool unread, CancellationToken cancellationToken)
    {
        var root = source.ProjectRoot;
        var checkpoint = await PointCheckpointAsync(source, files, cancellationToken);
        // Its worktree was never made: it has only the start of its branch.
        if (checkpoint is null && files.Worktree == "pending")
            return new(files, source.ProjectId, source.AgentId, Guid.NewGuid(), source.BaseCommit, null, null, GitDiffStats.Empty, [], null);

        if (files.SafetyCommit is { } safety)
            return await StartAsync(source, files, checkpoint, await engine.TreeOfAsync(root, safety, cancellationToken), files.PreviousTip!, null,
                [], Reason(), cancellationToken);
        if (files is { Now: true, Unfinished: false, Worktree: "removed" or "removing" }
            && await engine.ResolveAsync(root, GitEngine.ArchiveRef(source.ConversationId), cancellationToken) is { } archive)
            return await StartAsync(source, files, checkpoint, await engine.TreeOfAsync(root, archive, cancellationToken),
                (checkpoint is null ? null : await Store.BranchTipAtAsync(source.OwnerUserId, checkpoint, cancellationToken)) ?? source.BaseCommit,
                archive, checkpoint?.OmittedFiles ?? [], Reason(), cancellationToken);
        if (checkpoint is null or { RefDeleted: true })
        {
            // Retention (CodingMaintenance.RetainAsync) ended the whole conversation's.
            var tip = await DefaultBranchTipAsync(source.OwnerUserId, source.ProjectId, source.AgentId, cancellationToken);
            return new(files, source.ProjectId, source.AgentId, Guid.NewGuid(), tip, null, null, GitDiffStats.Empty, [],
                $"The files of this point are no longer kept, so the branch would start with the files that {source.DefaultBranch} has now.");
        }
        var id = Guid.NewGuid();
        var commit = await StartCommitAsync(source, checkpoint, id, cancellationToken);
        var (kept, gone) = LargeFiles(source, checkpoint.OmittedFiles, files.Before);
        return new(files, source.ProjectId, source.AgentId, id, commit, checkpoint.TreeSha, checkpoint, GitDiffStats.Empty, kept,
            Differs(Reason(), gone));

        string? Reason() => unread ? "The files as they are now cannot be read, so the branch would start with those of the last checkpoint"
            : files.Unfinished ? $"This conversation is in the middle of taking over {source.BaseBranch}, so the branch would start with the files from before that"
            : files.MovedAt is { } moved && files.Before < moved
                ? "At this message the chat was not in the project yet, so the branch would start with the project's first files"
            : files.Unrecorded ? "Some changes before this message could not be recorded, so the branch would start with the last files that were" : null;
    }

    private async Task<BranchStart> StartAsync(CodingBranch source, BranchPointFiles files, CodingCheckpoint? checkpoint, string tree, string tip,
        string? head, IReadOnlyList<string> large, string? reason, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var (kept, gone) = LargeFiles(source, large, files.Before);
        var changes = checkpoint is null or { RefDeleted: true } || checkpoint.TreeSha == tree ? GitDiffStats.Empty
            : await engine.DiffStatsAsync(source.ProjectRoot, checkpoint.TreeSha, tree, cancellationToken);
        return new(files, source.ProjectId, source.AgentId, id, await CommitOfFilesAsync(source, tree, tip, head, id, cancellationToken), tree,
            checkpoint, changes, kept, Differs(reason, gone));
    }

    private static string? Differs(string? reason, IReadOnlyList<string> gone)
    {
        if (gone.Count == 0) return reason is null ? null : reason + ".";
        const int named = 3;
        var names = string.Join(", ", gone.Take(named).Select(path => TextBounds.BoundDiagnostic(path, 80)))
            + (gone.Count > named ? $" and {gone.Count - named} more" : "");
        return reason is not null ? $"{reason}, and without large files that no checkpoint holds ({names})."
            : $"{(gone.Count == 1 ? "A large file" : $"{gone.Count} large files")} changed since this message and no checkpoint holds {(gone.Count == 1 ? "it" : "them")}, "
                + $"so the branch would start without {(gone.Count == 1 ? "it" : "them")}: {names}.";
    }

    // Large untracked files are in no checkpoint. One that is still in the worktree and has not changed since is that time's.
    private (IReadOnlyList<string> Kept, IReadOnlyList<string> Gone) LargeFiles(CodingBranch source, IReadOnlyList<string> paths, DateTime before)
    {
        var worktree = Worktree(source).ServerPath;
        var unchanged = paths.ToLookup(path => WorkspaceFileSystem.TryGetRegularFileChange(worktree, path) is { } changed && changed < before);
        return ([.. unchanged[true]], [.. unchanged[false]]);
    }

    /// <summary>
    /// The commit at which a git branch with the checkpoint's files starts: the checkpoint's own, unless it is one inside a turn,
    /// whose commit is a chain of Harness's internal snapshots that belong in no branch.
    /// </summary>
    private async Task<string> StartCommitAsync(CodingBranch source, CodingCheckpoint checkpoint, Guid? startId, CancellationToken cancellationToken) =>
        checkpoint.Kind != CodingCheckpointKind.Snapshot ? checkpoint.CommitSha
            : await CommitOfFilesAsync(source, checkpoint.TreeSha,
                await Store.BranchTipAtAsync(source.OwnerUserId, checkpoint, cancellationToken) ?? source.BaseCommit, null, startId, cancellationToken);

    // The branch's own commit with exactly these files (tip, or a later one the agent made itself), else a new one on tip.
    private async Task<string> CommitOfFilesAsync(CodingBranch source, string tree, string tip, string? head, Guid? startId,
        CancellationToken cancellationToken)
    {
        var root = source.ProjectRoot;
        if (await engine.TreeOfAsync(root, tip, cancellationToken) == tree) return tip;
        head ??= await engine.ResolveAsync(root, $"refs/heads/{source.BranchName}", cancellationToken);
        if (head is not null && head != tip && await engine.FindCommitOfTreeAsync(root, tip, head, tree, cancellationToken) is { } own) return own;
        return await engine.CommitTreeAsync(root, tree, [tip], "Files at the branch point"
            + (startId is { } id ? $"\n\nHarness-Checkpoint: {id:D}" : ""), engine.HarnessIdentity(), cancellationToken);
    }

    /// <summary>In the branch's transaction, before its history: its project rows. False: the project takes no new conversation.</summary>
    internal static async Task<bool> InsertBranchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid sourceConversation, Guid conversation, string title, BranchStart start, CancellationToken cancellationToken)
    {
        if (!await CodingStore.TryInsertCodingRowsAsync(connection, transaction, ownerUserId, start.ProjectId, conversation, start.AgentId, title,
                start.Commit, start.Checkpoint?.Id, cancellationToken)) return false;
        await using var command = new NpgsqlCommand("""
            -- Not the note of a fork without messages: this one has them (CodingOverlay.PendingBranchNoteAsync).
            UPDATE coding_conversations branch SET mode = @mode, fork_noted_at = clock_timestamp(), moved_from_chat_at = original.moved_from_chat_at,
                moved_root = original.moved_root, chat_files_carried_at = original.chat_files_carried_at
            FROM coding_conversations original WHERE branch.conversation_id = @conversation AND original.conversation_id = @source;
            """, connection, transaction);
        command.Parameters.AddWithValue("mode", start.Point.Mode);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("source", sourceConversation);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// In the same transaction, after its history: the branch's first own checkpoint, its start. It belongs to the last turn that
    /// was copied, so an undo of the branch's first turn, or an edit of its first message, comes back here. It has no ref
    /// until the worktree is made, which that ref marks. None when there was no checkpoint to copy: the worktree's creation then
    /// records the branch's base, as for a new conversation.
    /// </summary>
    internal static async Task RecordBranchStartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversation,
        BranchStart start, CancellationToken cancellationToken)
    {
        if (start.Tree is null) return;
        await using var command = new NpgsqlCommand("""
            INSERT INTO coding_checkpoints(id, conversation_id, sequence, kind, run_id, commit_sha, tree_sha, label, files_changed, insertions,
                deletions, omitted_files, noted_at, copied_from_id)
            SELECT @id, @conversation, copied.newest + 1, CASE WHEN last.id IS NULL THEN 'milestone' ELSE 'turn' END, last.id, @commit, @tree, @label,
                @files, @insertions, @deletions, @large::jsonb, clock_timestamp(), @commit_of
            FROM (SELECT max(sequence) AS newest FROM coding_checkpoints WHERE conversation_id = @conversation) copied
            LEFT JOIN LATERAL (SELECT id FROM runs WHERE conversation_id = @conversation ORDER BY created_at DESC, id DESC LIMIT 1) last ON TRUE
            WHERE copied.newest IS NOT NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", start.Id);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("commit", start.Commit);
        command.Parameters.AddWithValue("tree", start.Tree);
        command.Parameters.AddWithValue("label", start.Differs is null ? BranchedLabel : BranchedInPartLabel);
        command.Parameters.AddWithValue("files", start.Changes.FilesChanged);
        command.Parameters.AddWithValue("insertions", start.Changes.Insertions);
        command.Parameters.AddWithValue("deletions", start.Changes.Deletions);
        command.Parameters.AddWithValue("large", JsonSerializer.Serialize(start.LargeFiles));
        // Its commit is another checkpoint's and names that one (Harness-Checkpoint), by which a sync finds it again.
        command.Parameters.Add("commit_of", NpgsqlDbType.Uuid).Value =
            start.Checkpoint is { } state && state.CommitSha == start.Commit ? state.OriginalId : DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Makes the worktree of a new branch while its history can already be read. The branch shows the state (worktree pending,
    /// present, or an error); its first turn waits for it, or tries again.
    /// </summary>
    internal void PrepareWorktree(Guid ownerUserId, Guid conversationId) => _ = Task.Run(async () =>
    {
        try
        {
            if (await Store.GetBranchAsync(ownerUserId, conversationId, CancellationToken.None) is not { WorktreeState: "pending" } branch) return;
            try { await EnsureWorktreeAsync(branch, CancellationToken.None); }
            catch (CodingWorktreeUnavailableException) { } // Recorded with the branch.
            catch (Exception failure) when (failure is ProjectStorageOfflineException or OwnerRuntimeUnavailableException)
            {
                await SetWorktreeStateAsync(branch, "pending", failure.Message, CancellationToken.None);
            }
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(failure, "The worktree of the branched conversation {ConversationId} could not be prepared", conversationId);
        }
    });

    /// <summary>After a restart: the worktrees of new branches that it interrupted.</summary>
    internal async Task ResumePreparationsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var waiting = new List<Guid>();
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT b.conversation_id FROM project_branches b
            WHERE b.owner_user_id = @owner AND b.worktree_state = 'pending' AND b.worktree_error IS NULL AND EXISTS(
                SELECT 1 FROM coding_checkpoints k WHERE k.conversation_id = b.conversation_id AND k.ref_name IS NULL);
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) waiting.Add(reader.GetGuid(0));
        }
        foreach (var conversation in waiting) PrepareWorktree(ownerUserId, conversation);
    }

    // The part of a worktree's creation that only a branch has. Its last step is the ref of the branch's first checkpoint: without
    // it the creation was interrupted and starts again.
    private async Task FinishBranchedWorktreeAsync(CodingBranch branch, CodingCheckpoint start, CancellationToken cancellationToken)
    {
        await KeepCopiedCheckpointsAsync(branch, cancellationToken);
        var original = await BranchedFromAsync(branch, cancellationToken);
        await ProjectFromConversation.CopyBranchFilesAsync(Store, branch, original is null ? null : Worktree(original).ServerPath,
            Worktree(branch).ServerPath, cancellationToken);
        await CopyLargeFilesAsync(branch, original, start.OmittedFiles, cancellationToken);
        var reference = GitEngine.CheckpointRef(branch.ConversationId, start.Id);
        await engine.SetRefAsync(branch.BuildRoot, reference, start.CommitSha, cancellationToken);
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("UPDATE coding_checkpoints SET ref_name = @ref WHERE id = @id;", ownerDb.Connection);
        command.Parameters.AddWithValue("ref", reference);
        command.Parameters.AddWithValue("id", start.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The note for a branch's first own turn, or null.</summary>
    internal async Task<CodingOverlay.BranchNote?> BranchNoteAsync(CodingWorktree worktree, RunWorker.RunClaim claim, string root,
        CancellationToken cancellationToken)
    {
        bool exact;
        await using (var ownerDb = await Store.BeginAsync(claim.OwnerUserId, cancellationToken))
        {
            if (!await ConversationBranchNote.IsDueAsync(ownerDb.Connection, ownerDb.Transaction, claim, cancellationToken)) return null;
            await using var command = new NpgsqlCommand("""
                SELECT label FROM coding_checkpoints WHERE conversation_id = @conversation AND label = ANY(@labels) ORDER BY sequence DESC LIMIT 1;
                """, ownerDb.Connection, ownerDb.Transaction);
            command.Parameters.AddWithValue("conversation", worktree.ConversationId);
            command.Parameters.AddWithValue("labels", BranchedLabels);
            exact = await command.ExecuteScalarAsync(cancellationToken) is BranchedLabel;
        }
        return new(root, worktree.Branch.BranchName, exact, await EarlierPlanAsync(worktree.Branch, cancellationToken));
    }

    /// <summary>
    /// The plan file a branched conversation goes on with until it writes its own: the newest one there is of those it was branched
    /// from, each named by its conversation. Null for a conversation that is no branch, has its own plan or has none.
    /// </summary>
    internal async Task<string?> EarlierPlanAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        var origins = new List<Guid>();
        await using (var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            WITH RECURSIVE origin(id, depth) AS (
                SELECT branched_from_conversation_id, 1 FROM conversations WHERE id = @conversation
                UNION ALL
                SELECT c.branched_from_conversation_id, origin.depth + 1 FROM origin JOIN conversations c ON c.id = origin.id)
            SELECT id FROM origin WHERE id IS NOT NULL ORDER BY depth;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("conversation", branch.ConversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) origins.Add(reader.GetGuid(0));
        }
        if (origins.Count == 0) return null;
        var worktree = Worktree(branch).ServerPath;
        return origins.Prepend(branch.ConversationId).Select(CodingOverlay.PlanPath)
            .FirstOrDefault(path => WorkspaceFileSystem.TryGetRegularFileSize(worktree, path) is not null) is { } plan
            && plan != CodingOverlay.PlanPath(branch.ConversationId) ? plan : null;
    }

    // Null when it was deleted meanwhile.
    private async Task<CodingBranch?> BranchedFromAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT branched_from_conversation_id FROM conversations WHERE id = @conversation;", ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid original
            ? await Store.GetBranchAsync(branch.OwnerUserId, original, cancellationToken) : null;
    }

    // The original may go: its checkpoints' commits stay for the branch, under one ref for all of them.
    private async Task KeepCopiedCheckpointsAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        string[] commits;
        await using (var copied = new NpgsqlCommand("""
            SELECT COALESCE(array_agg(DISTINCT commit_sha), '{}') FROM coding_checkpoints
            WHERE conversation_id = @conversation AND copied_from_id IS NOT NULL AND ref_deleted_at IS NULL;
            """, ownerDb.Connection))
        {
            copied.Parameters.AddWithValue("conversation", branch.ConversationId);
            commits = (string[])(await copied.ExecuteScalarAsync(cancellationToken))!;
        }
        var gone = await engine.KeepCommitsAsync(branch.ProjectRoot, GitEngine.BranchedCheckpointsRef(branch.ConversationId), commits,
            $"Checkpoints from before the branch\n\nHarness-Conversation: {branch.ConversationId:D}", cancellationToken);
        if (gone.Count == 0) return;
        await using var retired = new NpgsqlCommand(
            "UPDATE coding_checkpoints SET ref_deleted_at = clock_timestamp() WHERE conversation_id = @conversation AND commit_sha = ANY(@gone);",
            ownerDb.Connection);
        retired.Parameters.AddWithValue("conversation", branch.ConversationId);
        retired.Parameters.AddWithValue("gone", gone.ToArray());
        await retired.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CopyLargeFilesAsync(CodingBranch branch, CodingBranch? original, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return;
        // The original goes on: what changed there since the branch was made is not the branch's.
        var (unchanged, skipped) = original is null ? ([], paths) : LargeFiles(original, paths, branch.CreatedAt);
        if (unchanged.Count > 0)
            await Task.Run(() => ProjectImport.CopyFiles(Worktree(original!).ServerPath, Worktree(branch).ServerPath, unchanged, cancellationToken),
                cancellationToken);
        if (skipped.Count > 0)
            await DiagnoseAsync(branch, null, "large_files_omitted", "not_copied", TextBounds.BoundDiagnostic(string.Create(CultureInfo.InvariantCulture,
                $"{skipped.Count} large untracked file(s) changed or went while the branch was made and were not copied: {string.Join(", ", skipped.Take(10))}"),
                CodingSchema.MaximumDiagnosticMessageLength));
    }
}
