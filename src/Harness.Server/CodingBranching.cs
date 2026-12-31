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
/// <param name="Newest">Of the files as they are now: the last checkpoint there is.</param>
/// <param name="SafetyCommit">A rewind that waits is about to hide the message: the files from before it.</param>
/// <param name="PreviousTip">The git branch before that rewind.</param>
/// <param name="Unfinished">A sync is unfinished; the checkpoint is the last one from before it.</param>
/// <param name="Unrecorded">A checkpoint after this one could not be recorded.</param>
/// <param name="SyncedCommit">The person had gone back to the checkpoint after a sync: the commit with its files on the synced branch.</param>
internal sealed record BranchPointFiles(DateTime Before, bool Now, Guid? NextTurn, Guid? Checkpoint, string? SyncedCommit, int Newest, Guid? NewestRewind,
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
                  AND (@run IS NULL OR w.target_run_id <> @run OR w.hides_target OR w.visible_through_run_sequence IS NOT NULL)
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
            ), told AS (
                SELECT array_agg(f.window_key) AS windows FROM runtime_status_frames f JOIN target ON f.run_id = target.id
            )
            SELECT target.before, (SELECT id FROM following), chosen.id, (SELECT synced_commit FROM files WHERE @checkpoint IS NULL),
                   CASE WHEN target.before = 'infinity' THEN COALESCE((SELECT max(sequence) FROM coding_checkpoints WHERE conversation_id = @conversation), 0) ELSE 0 END,
                   (SELECT id FROM coding_rewinds WHERE conversation_id = @conversation AND state <> 'redone' ORDER BY created_at DESC LIMIT 1),
                   (SELECT safety_commit FROM held), (SELECT previous_tip FROM held),
                   -- A mode that has changed since. Its only change: the other one (a branch's copied turns are older than its first mode).
                   -- Else the last notice in the context window of that turn, where no notice means Build (CodingOverlay.FrameContent).
                   -- The notices go with their window; then nobody knows, and Plan changes no file.
                   CASE WHEN target.created_at = 'infinity' OR cc.mode_changed_at IS NULL OR cc.mode_changed_at < target.before THEN cc.mode
                       WHEN cc.mode_revision = 2 AND c.branched_from_message_id IS NULL THEN CASE cc.mode WHEN 'plan' THEN 'build' ELSE 'plan' END
                       ELSE COALESCE((
                           SELECT f.mode FROM coding_frames f JOIN runs r ON r.id = f.run_id
                           WHERE r.conversation_id = @conversation AND r.transcript_hidden_by IS NULL AND (r.created_at, r.id) <= (target.created_at, target.id)
                             AND (told.windows IS NULL OR f.window_key = ANY(told.windows))
                           ORDER BY r.created_at DESC, r.id DESC LIMIT 1), CASE WHEN told.windows IS NULL THEN 'plan' ELSE 'build' END) END,
                   b.worktree_state, @checkpoint IS NULL AND target.cap < target.before, cc.moved_from_chat_at,
                   -- One row stands for a failure and its repetitions until a checkpoint succeeds.
                   EXISTS(SELECT 1 FROM coding_diagnostics d WHERE d.conversation_id = @conversation AND d.kind = 'snapshot_failed'
                       AND d.last_seen_at > chosen.created_at AND d.created_at < target.before AND (d.resolved_at IS NULL OR d.resolved_at > target.before))
            FROM target JOIN coding_conversations cc ON cc.conversation_id = @conversation JOIN conversations c ON c.id = @conversation
            JOIN project_branches b ON b.conversation_id = @conversation CROSS JOIN told LEFT JOIN chosen ON TRUE;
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
        var safety = reader.IsDBNull(6) ? null : reader.GetString(6);
        return new(reader.GetDateTime(0), follows && next is null && safety is null, next, reader.IsDBNull(2) ? null : reader.GetGuid(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetGuid(5), safety,
            reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetBoolean(10),
            reader.IsDBNull(11) ? null : reader.GetDateTime(11), reader.GetBoolean(12));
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
        // The files of a new branch may still be on their way here. If they cannot be made, its checkpoints are what there is.
        if (source.WorktreeState == "pending")
            try { await EnsureWorktreeAsync(source, cancellationToken); }
            catch (CodingWorktreeUnavailableException) { }
        var files = await PointFilesAsync();
        // A turn that has just ended still commits its changes.
        for (var attempt = 1; files.Now && IsSettling(conversationId); attempt++)
        {
            if (attempt > SettleAttempts) RequireSettled(conversationId, "branch");
            await Task.Delay(100, cancellationToken);
            files = await PointFilesAsync();
        }
        // The lane: no checkpoint, commit or restore of the original meanwhile.
        using var lease = await gates.EnterAsync(conversationId, cancellationToken);
        (source, files) = (await SourceAsync(), await PointFilesAsync());
        if (!files.Now || files.Unfinished || files.Worktree is not ("present" or "reclaiming"))
            return await RecordedStartAsync(source, files, unread: false, cancellationToken);
        try
        {
            var tree = await engine.CaptureTreeAsync(source.BuildRoot, Worktree(source).ServerPath, cancellationToken);
            var id = Guid.NewGuid();
            var commit = await CommitOfFilesAsync(source, tree.TreeSha, await engine.HeadAsync(source.BuildRoot, cancellationToken), null, id, cancellationToken);
            return await StartAsync(source, files, await PointCheckpointAsync(source, files, cancellationToken), id, commit, tree.TreeSha,
                LargeFilesOf(source, tree.OmittedFiles, [], files.Before), null, cancellationToken);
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

        var id = Guid.NewGuid();
        string commit;
        if (files.SafetyCommit is { } safety)
            commit = await CommitOfFilesAsync(source, await engine.TreeOfAsync(root, safety, cancellationToken), files.PreviousTip!, null, id, cancellationToken);
        else if (files is { Now: true, Unfinished: false, Worktree: "removed" or "removing" }
            && await engine.ResolveAsync(root, GitEngine.ArchiveRef(source.ConversationId), cancellationToken) is { } archive)
            commit = archive;
        else if (checkpoint is null or { RefDeleted: true })
        {
            // Retention (CodingMaintenance.RetainAsync) ended the whole conversation's.
            var tip = await DefaultBranchTipAsync(source.OwnerUserId, source.ProjectId, source.AgentId, cancellationToken);
            return new(files, source.ProjectId, source.AgentId, id, tip, null, null, GitDiffStats.Empty, [],
                $"The files of this point are no longer kept, so the branch would start with the files that {source.DefaultBranch} has now.");
        }
        else commit = files.SyncedCommit ?? await StartCommitAsync(source, checkpoint, id, cancellationToken);
        return await StartAsync(source, files, checkpoint, id, commit, await engine.TreeOfAsync(root, commit, cancellationToken),
            LargeFilesOf(source, checkpoint?.OmittedFiles ?? [], await LargeFilesNowAsync(source, files, cancellationToken), files.Before), Reason(),
            cancellationToken);

        string? Reason() => unread ? "The files as they are now cannot be read, so the branch would start with those of the last checkpoint"
            : files.Unfinished ? $"This conversation is in the middle of taking over {source.BaseBranch}, so the branch would start with the files from before that"
            : files.MovedAt is { } moved && files.Before < moved
                ? "At this message the chat was not in the project yet, so the branch would start with the project's first files"
            : files.Unrecorded ? "Some changes before this message could not be recorded, so the branch would start with the last files that were" : null;
    }

    private async Task<BranchStart> StartAsync(CodingBranch source, BranchPointFiles files, CodingCheckpoint? checkpoint, Guid id, string commit,
        string tree, LargeFiles large, string? reason, CancellationToken cancellationToken)
    {
        var changes = checkpoint is null or { RefDeleted: true } || checkpoint.TreeSha == tree ? GitDiffStats.Empty
            : await engine.DiffStatsAsync(source.ProjectRoot, checkpoint.TreeSha, tree, cancellationToken);
        // Those that have files here: the ones without are empty for every conversation.
        var repositories = (await engine.RepositoriesInAsync(source.ProjectRoot, tree, cancellationToken))
            .Where(folder => WorkspaceFileSystem.HasEntries(Worktree(source).ServerPath, folder)).ToList();
        return new(files, source.ProjectId, source.AgentId, id, commit, tree, checkpoint, changes, large.Kept, Differs(reason, large, repositories));
    }

    private static string? Differs(string? reason, LargeFiles large, IReadOnlyList<string> repositories)
    {
        var sentences = new List<string>();
        if (large.Changed.Count == 0)
        {
            if (reason is not null) sentences.Add(reason + ".");
        }
        else if (reason is not null) sentences.Add($"{reason}, and without large files that no checkpoint holds ({Named(large.Changed)}).");
        else
            sentences.Add($"{(large.Changed.Count == 1 ? "A large file" : $"{large.Changed.Count} large files")} changed since this message and no checkpoint holds "
                + $"{(large.Changed.Count == 1 ? "it" : "them")}, so the branch would start without {(large.Changed.Count == 1 ? "it" : "them")}: {Named(large.Changed)}.");
        if (large.Excess.Count > 0)
            sentences.Add($"Large files that no checkpoint holds are copied up to {ProjectImport.MaximumBytes >> 30} GiB together, so the branch would start without {Named(large.Excess)}.");
        if (repositories.Count > 0)
            sentences.Add("Git does not keep the files of a repository inside this one, so in the branch "
                + $"{(repositories.Count == 1 ? "this folder" : "these folders")} would be empty: {Named(repositories)}.");
        return sentences.Count == 0 ? null : string.Join(" ", sentences);

        static string Named(IReadOnlyList<string> paths)
        {
            const int named = 3;
            return string.Join(", ", paths.Take(named).Select(path => TextBounds.BoundDiagnostic(path, 80)))
                + (paths.Count > named ? $" and {paths.Count - named} more" : "");
        }
    }

    /// <summary>Large untracked files, which are in no checkpoint: those that the branch gets, those of the point that are no longer as
    /// they were, and those that are too much to copy.</summary>
    private sealed record LargeFiles(IReadOnlyList<string> Kept, IReadOnlyList<string> Changed, IReadOnlyList<string> Excess);

    // One that is still in the worktree and has not changed since is that time's, whether the checkpoint names it or not: a turn that
    // changed nothing else recorded none, and a checkpoint names only so many.
    private LargeFiles LargeFilesOf(CodingBranch source, IReadOnlyList<string> named, IReadOnlyList<string> found, DateTime before)
    {
        var worktree = Worktree(source).ServerPath;
        var unchanged = named.Union(found, StringComparer.Ordinal).Where(path => IsUnchanged(worktree, path, before)).ToHashSet(StringComparer.Ordinal);
        var (kept, excess, total) = (new List<string>(), new List<string>(), 0L);
        foreach (var (path, size) in unchanged.Select(path => (path, WorkspaceFileSystem.TryGetRegularFileSize(worktree, path) ?? 0)).OrderBy(file => file.Item2))
        {
            total += size;
            (total > ProjectImport.MaximumBytes ? excess : kept).Add(path);
        }
        return new(kept, [.. named.Where(path => !unchanged.Contains(path))], excess);
    }

    private static bool IsUnchanged(string worktree, string path, DateTime before) =>
        WorkspaceFileSystem.TryGetRegularFileChange(worktree, path) is { } changed && changed < before;

    private async Task<IReadOnlyList<string>> LargeFilesNowAsync(CodingBranch source, BranchPointFiles files, CancellationToken cancellationToken)
    {
        if (files.Worktree is not ("present" or "reclaiming")) return [];
        try { return (await engine.LargeFilesAsync(source.BuildRoot, Worktree(source).ServerPath, cancellationToken)).Paths; }
        catch (Exception failure) when (IsGitFailure(failure)) { return []; } // The checkpoint's own list is left.
    }

    /// <summary>
    /// The commit at which a git branch with the checkpoint's files starts: the checkpoint's own, unless it is one inside a turn,
    /// whose commit is a chain of Harness's internal snapshots that belong in no branch.
    /// </summary>
    private async Task<string> StartCommitAsync(CodingBranch source, CodingCheckpoint checkpoint, Guid? startId, CancellationToken cancellationToken) =>
        checkpoint.Kind != CodingCheckpointKind.Snapshot ? checkpoint.CommitSha
            : await CommitOfFilesAsync(source, checkpoint.TreeSha, await Store.BranchTipAtAsync(source.OwnerUserId, checkpoint, cancellationToken) ?? source.BaseCommit,
                checkpoint.CreatedAt, startId, cancellationToken);

    // The branch's own commit with exactly these files: tip, or one that the agent made itself since then, up to madeBy. Else a new one on tip.
    private async Task<string> CommitOfFilesAsync(CodingBranch source, string tree, string tip, DateTime? madeBy, Guid? startId,
        CancellationToken cancellationToken)
    {
        var root = source.ProjectRoot;
        if (await engine.TreeOfAsync(root, tip, cancellationToken) == tree) return tip;
        if (madeBy is { } time && await engine.ResolveAsync(root, $"refs/heads/{source.BranchName}", cancellationToken) is { } head
            && await engine.FindCommitOfTreeAsync(root, tip, head, tree, time, cancellationToken) is { } own) return own;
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
            -- Not the note of a fork without messages: this one has them (BranchNoteAsync).
            UPDATE coding_conversations branch SET mode = @mode, mode_changed_at = clock_timestamp(), fork_noted_at = clock_timestamp(),
                moved_from_chat_at = original.moved_from_chat_at, moved_root = original.moved_root, chat_files_carried_at = original.chat_files_carried_at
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
        foreach (var branch in await WaitingBranchesAsync(ownerUserId, cancellationToken))
            if (branch.WorktreeError is null) PrepareWorktree(ownerUserId, branch.ConversationId);
    }

    /// <summary>Before git collects garbage: a branch whose worktree could not be made yet has no refs, and the original's may go.</summary>
    internal async Task KeepWaitingBranchesAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        foreach (var branch in await WaitingBranchesAsync(ownerUserId, cancellationToken))
            if (branch.ProjectId == projectId) await KeepCopiedCheckpointsAsync(branch, cancellationToken);
    }

    private async Task<IReadOnlyList<CodingBranch>> WaitingBranchesAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        var waiting = new List<Guid>();
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            SELECT b.conversation_id FROM project_branches b JOIN conversations c ON c.id = b.conversation_id
            WHERE b.owner_user_id = @owner AND b.worktree_state = 'pending' AND c.branched_from_message_id IS NOT NULL;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) waiting.Add(reader.GetGuid(0));
        }
        var branches = new List<CodingBranch>();
        foreach (var conversation in waiting)
            if (await Store.GetBranchAsync(ownerUserId, conversation, cancellationToken) is { } branch) branches.Add(branch);
        return branches;
    }

    // The part of a worktree's creation that only a branch has. Its last step is the ref of the branch's first checkpoint: without
    // it the creation was interrupted and starts again.
    private async Task FinishBranchedWorktreeAsync(CodingBranch branch, CodingCheckpoint start, CancellationToken cancellationToken)
    {
        await KeepCopiedCheckpointsAsync(branch, cancellationToken);
        var original = await BranchedFromAsync(branch, cancellationToken);
        await ProjectFromConversation.CopyBranchFilesAsync(Store, branch, original is null ? null : Worktree(original).ServerPath,
            Worktree(branch).ServerPath, cancellationToken);
        var copied = await CopyLargeFilesAsync(branch, original, start.OmittedFiles, cancellationToken);
        var reference = GitEngine.CheckpointRef(branch.ConversationId, start.Id);
        await engine.SetRefAsync(branch.BuildRoot, reference, start.CommitSha, cancellationToken);
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE coding_checkpoints SET ref_name = @ref, label = CASE WHEN @copied THEN label ELSE @in_part END WHERE id = @id;", ownerDb.Connection);
        command.Parameters.AddWithValue("ref", reference);
        command.Parameters.AddWithValue("copied", copied);
        command.Parameters.AddWithValue("in_part", BranchedInPartLabel);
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

    // What b, a row of project_branches, was branched from, also when that was deleted since: its branch and checkpoints keep their
    // rows. Null for a fork without messages.
    private const string OriginSql = """
        (SELECT CASE WHEN c.id IS NULL OR c.branched_from_message_id IS NOT NULL THEN COALESCE(c.branched_from_conversation_id, k.conversation_id) END
         FROM (VALUES (b.conversation_id, b.forked_from_checkpoint_id)) own(conversation_id, checkpoint_id)
         LEFT JOIN conversations c ON c.id = own.conversation_id LEFT JOIN coding_checkpoints k ON k.id = own.checkpoint_id)
        """;

    /// <summary>
    /// The plan file a branched conversation goes on with until it writes its own: the newest one there is of those it was branched
    /// from, each named by its conversation. Null for a conversation that is no branch, has its own plan or has none.
    /// </summary>
    internal async Task<string?> EarlierPlanAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        var origins = new List<Guid>();
        await using (var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand($"""
            WITH RECURSIVE origin(id, depth) AS (
                SELECT {OriginSql}, 1 FROM project_branches b WHERE b.conversation_id = @conversation
                UNION ALL
                SELECT {OriginSql}, origin.depth + 1 FROM origin JOIN project_branches b ON b.conversation_id = origin.id)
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

    private async Task<CodingBranch?> BranchedFromAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {OriginSql} FROM project_branches b WHERE b.conversation_id = @conversation;", ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", branch.ConversationId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid original
            ? await Store.GetBranchAsync(branch.OwnerUserId, original, cancellationToken) : null;
    }

    // The original may go: its checkpoints' commits stay for the branch, under one ref for all of them. So does the start, which has no
    // other until the worktree is made.
    private async Task KeepCopiedCheckpointsAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(branch.OwnerUserId, cancellationToken);
        string[] commits;
        await using (var copied = new NpgsqlCommand("""
            SELECT COALESCE(array_agg(DISTINCT commit_sha), '{}') FROM coding_checkpoints
            WHERE conversation_id = @conversation AND (copied_from_id IS NOT NULL OR ref_name IS NULL) AND ref_deleted_at IS NULL;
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

    // False when some could not be copied: the branch works without them, and its start says so.
    private async Task<bool> CopyLargeFilesAsync(CodingBranch branch, CodingBranch? original, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var skipped = await Task.Run(() => paths.Where(path => original is null || !Copy(Worktree(original).ServerPath, path)).ToList(), cancellationToken);
        if (skipped.Count == 0) return true;
        await DiagnoseAsync(branch, null, "large_files_omitted", "not_copied", TextBounds.BoundDiagnostic(string.Create(CultureInfo.InvariantCulture,
            $"{skipped.Count} large untracked file(s) changed, went or could not be read while the branch was made and were not copied: {string.Join(", ", skipped.Take(10))}"),
            CodingSchema.MaximumDiagnosticMessageLength));
        return false;

        bool Copy(string source, string path)
        {
            var worktree = Worktree(branch).ServerPath;
            if (Path.Exists(Path.Combine(worktree, path))) return true; // The commit the branch starts at has something of this name.
            // The original goes on: what changed there since the branch was made, or while it is copied, is not the branch's.
            if (!IsUnchanged(source, path, branch.CreatedAt)) return false;
            try
            {
                ProjectImport.CopyFiles(source, worktree, [path], cancellationToken);
                if (IsUnchanged(source, path, branch.CreatedAt)) return true;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ProjectImport.ImportException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "A large file was not copied to the branched conversation {ConversationId}", branch.ConversationId);
            }
            WorkspaceFileSystem.TryDeleteFileAndEmptyParent(path, worktree);
            return false;
        }
    }
}
