using System.Text.Json;
using Npgsql;

internal sealed record CodingStorageMeasurement(
    long HistoryBytes, long WorktreeBytes, long DependencyBytes, long CacheBytes, int Worktrees, bool Truncated,
    DateTime MeasuredAt);

/// <summary>
/// Per-project repository maintenance (GAP-REPORT §4.6/§4.7) as lease rows in
/// <c>coding_maintenance</c> (one row per project and task, claimed with SKIP LOCKED):
/// <list type="bullet">
/// <item><c>pack</c>: <c>git gc --prune=2.weeks.ago</c> daily, or early after many snapshots.</item>
/// <item><c>reconcile</c>: a branch whose conversation is gone (deleted, or its agent deleted) is
/// abandoned: its worktree is removed and its branch archived as <c>refs/harness/archive/&lt;c&gt;</c>, with
/// the worktree's uncommitted files; stray worktree directories are removed.</item>
/// <item><c>retention</c>: 30 days after abandonment, the branch's snapshot, checkpoint, safety and
/// archive refs are deleted (the next pack prunes the objects).</item>
/// <item><c>reclaim</c>: in a worktree idle for 14 days, ignored content of rebuildable dependency
/// and build directories is deleted; tracked files, the branch and history stay.</item>
/// <item><c>measure</c>: storage per project, with soft-quota and whole-disk warnings.</item>
/// </list>
/// All git runs under the project or build descriptor with Harness argv; cutoffs use the
/// injected clock.
/// </summary>
internal sealed class CodingMaintenance(CodingService service, WorkspaceSettings workspaces, TimeProvider timeProvider,
    IOwnerRuntimes owners, ILogger<CodingMaintenance> logger, ProjectDiagnosticsScheduler? diagnostics = null)
{
    internal static readonly TimeSpan RetentionAfterAbandon = TimeSpan.FromDays(30);
    internal static readonly TimeSpan IdleBeforeReclaim = TimeSpan.FromDays(14);
    internal static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan FailureRetry = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan StaleCreation = TimeSpan.FromHours(1);
    internal const int PackAfterSnapshots = 200;
    internal const long MaximumMeasuredEntries = 2_000_000;
    internal const double LowDiskFraction = 0.10;

    /// <summary>Rebuildable dependency/build directory names; only their ignored content is deleted.</summary>
    internal static readonly IReadOnlySet<string> RebuildableDirectories =
        new HashSet<string>(["node_modules", ".venv", "bin", "obj", "build", "target", "dist", "__pycache__"], StringComparer.Ordinal);

    internal static TimeSpan Interval(string task) => task switch
    {
        "reconcile" => TimeSpan.FromHours(1),
        "measure" => TimeSpan.FromHours(6),
        _ => TimeSpan.FromDays(1)
    };

    private CodingStore Store => service.Store;
    private GitEngine Engine => service.Engine;
    private readonly OwnerRotation _rotation = new();

    private sealed record TaskClaim(Guid Owner, Guid Project, string Task);

    /// <summary>
    /// Runs one due task; false when none is due. <paramref name="project"/> limits the claim to one
    /// project (tests on a shared database); the worker claims across active owners in rotation.
    /// Every task works through git in the owner's environment, which maintenance never starts, so an
    /// owner whose environment is stopped is not claimed for at all: its due tasks wait, untouched
    /// (no tree walk, no worktree claim, no deferral), until the environment runs again.
    /// </summary>
    internal async Task<bool> RunOneAsync(CancellationToken cancellationToken, Guid? project = null)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lease = Guid.NewGuid();
        if (await _rotation.ClaimFirstAsync<TaskClaim>(Store.ConnectionString,
                (owner, token) => owners.TryRunning(owner) is null ? Task.FromResult<TaskClaim?>(null) : ClaimTaskAsync(owner, lease, now, project, token),
                cancellationToken) is not { } claim)
            return false;
        var (ownerUserId, projectId, task) = claim;
        object? result = null;
        string? error = null;
        try
        {
            // A remote project whose share is offline is not touched; the task waits for it.
            await Engine.RequireProjectTreeAsync(ownerUserId, projectId, cancellationToken);
        }
        catch (ProjectStorageOfflineException)
        {
            await DeferAsync(ownerUserId, projectId, task, lease, now + FailureRetry, cancellationToken);
            return true;
        }
        try
        {
            result = await RunTaskAsync(ownerUserId, projectId, task, now, cancellationToken);
        }
        catch (OwnerRuntimeUnavailableException failure) when (failure.Code == OwnerRuntimeUnavailableException.Stopped)
        {
            await DeferAsync(ownerUserId, projectId, task, lease, now + FailureRetry, cancellationToken);
            return true;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            error = TextBounds.BoundDiagnostic(failure.Message, CodingSchema.MaximumDiagnosticMessageLength);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Coding maintenance {Task} failed for project {ProjectId}; it will be retried", task, projectId);
        }
        await CompleteAsync(ownerUserId, projectId, task, lease, now, result, error, cancellationToken);
        return true;
    }

    private async Task<TaskClaim?> ClaimTaskAsync(Guid ownerUserId, Guid lease, DateTime now, Guid? project, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var claim = new NpgsqlCommand("""
            UPDATE coding_maintenance m SET lease_id = @lease, lease_expires_at = @expires
            WHERE (m.project_id, m.task) = (
                SELECT due.project_id, due.task FROM coding_maintenance due JOIN projects p ON p.id = due.project_id
                WHERE p.owner_user_id = @owner AND p.state = 'ready' AND p.deletion_claimed_at IS NULL
                  AND p.renaming_default_branch IS NULL
                  AND (due.lease_expires_at IS NULL OR due.lease_expires_at < @now)
                  AND (@project::uuid IS NULL OR due.project_id = @project)
                  AND (due.due_at <= @now OR due.task = 'pack' AND p.snapshots_since_pack >= @pack_after)
                ORDER BY due.due_at, due.project_id, due.task
                LIMIT 1 FOR UPDATE OF due SKIP LOCKED)
            RETURNING m.project_id, m.task;
            """, ownerDb.Connection);
        claim.Parameters.AddWithValue("owner", ownerUserId);
        claim.Parameters.AddWithValue("lease", lease);
        claim.Parameters.AddWithValue("now", now);
        claim.Parameters.AddWithValue("expires", now + LeaseDuration);
        claim.Parameters.AddWithValue("pack_after", PackAfterSnapshots);
        claim.Parameters.Add(new NpgsqlParameter("project", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = project ?? (object)DBNull.Value });
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new(ownerUserId, reader.GetGuid(0), reader.GetString(1)) : null;
    }

    private async Task DeferAsync(Guid ownerUserId, Guid projectId, string task, Guid lease, DateTime due, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE coding_maintenance SET lease_id = NULL, lease_expires_at = NULL, due_at = @due
            WHERE project_id = @project AND task = @task AND lease_id = @lease;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("task", task);
        command.Parameters.AddWithValue("lease", lease);
        command.Parameters.AddWithValue("due", due);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CompleteAsync(Guid ownerUserId, Guid projectId, string task, Guid lease, DateTime now, object? result, string? error,
        CancellationToken cancellationToken)
    {
        bool completed;
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            UPDATE coding_maintenance SET lease_id = NULL, lease_expires_at = NULL, due_at = @due,
                last_completed_at = CASE WHEN @error IS NULL THEN @now ELSE last_completed_at END,
                last_error = @error,
                result = COALESCE(@result::jsonb, result)
            WHERE project_id = @project AND task = @task AND lease_id = @lease;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("task", task);
            command.Parameters.AddWithValue("lease", lease);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("due", now + (error is null ? Interval(task) : FailureRetry));
            command.Parameters.Add(new NpgsqlParameter("error", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("result", NpgsqlTypes.NpgsqlDbType.Text)
            {
                Value = result is null ? DBNull.Value : JsonSerializer.Serialize(result, JsonOptions)
            });
            completed = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        }
        if (!completed) return;
        if (error is not null)
            await Store.RecordDiagnosticAsync(ownerUserId, projectId, null, null, "maintenance_failed", task,
                $"Project maintenance ({task}) failed and will be retried: {error}", cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(ownerUserId, projectId, null, ["maintenance_failed"],
                new[] { "pack", "retention", "reconcile", "reclaim", "measure" }.Where(code => code != task).ToArray(), cancellationToken);
    }

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private async Task<object?> RunTaskAsync(Guid ownerUserId, Guid projectId, string task, DateTime now, CancellationToken cancellationToken)
    {
        var agent = await MaintenanceAgentAsync(ownerUserId, projectId, cancellationToken);
        // Maintenance runs while the owner's environment does and never starts it; a stopped owner's tasks wait.
        var project = ExecRootDescriptor.Project(ownerUserId, agent, projectId).IfRunning();
        switch (task)
        {
            case "pack":
                await service.KeepWaitingBranchesAsync(ownerUserId, projectId, cancellationToken);
                await Engine.PackAsync(project, cancellationToken);
                await ExecuteAsync(ownerUserId, "UPDATE projects SET snapshots_since_pack = 0 WHERE id = @project AND owner_user_id = @owner;", projectId, cancellationToken);
                return null;
            case "reconcile":
                return new { abandoned = await ReconcileAsync(ownerUserId, projectId, project, now, cancellationToken) };
            case "retention":
                return new { retired = await RetainAsync(ownerUserId, projectId, project, now, cancellationToken) };
            case "reclaim":
                return new { reclaimed = await ReclaimAsync(ownerUserId, projectId, now, cancellationToken) };
            default:
                return await MeasureAsync(ownerUserId, projectId, now, cancellationToken);
        }
    }

    internal async Task<int> ReconcileAsync(Guid ownerUserId, Guid projectId, ExecRootDescriptor project, DateTime now, CancellationToken cancellationToken)
    {
        // A parked subagent branch (docs/design/subagents.md#isolated-worktree-members) belongs to the conversation it was to be
        // merged into, and is abandoned with it.
        await ExecuteAsync(ownerUserId, """
            UPDATE project_branches b SET status = 'abandoned', status_changed_at = @now
            WHERE b.project_id = @project AND b.owner_user_id = @owner
              AND ((b.status = 'active' AND NOT EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id = b.conversation_id))
                OR (b.status = 'parked' AND NOT EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id = b.source_conversation_id)));
            """, projectId, cancellationToken, now);
        var removed = 0;
        // Each branch is contained: one that cannot be settled now (an unreadable file in its worktree, say) is retried by the
        // failed task's next pass and holds up neither the others nor the directories below.
        var failures = new List<string>();
        foreach (var branch in await Store.ListBranchesAsync(ownerUserId, projectId, includeRetired: false, cancellationToken))
        {
            // A retired isolated subagent's worktree goes too; its branch stays while parked (unmerged work for the user).
            if (branch.Status is not ("abandoned" or "merged" or "parked")) continue;
            try
            {
                if (await RemoveBranchAsync(ownerUserId, project, branch, cancellationToken)) removed++;
            }
            catch (Exception failure) when (failure is GitOperationException or IOException or UnauthorizedAccessException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "The worktree or branch of conversation {ConversationId} could not be removed; it will be retried",
                        branch.ConversationId);
                failures.Add($"{branch.BranchName}: {failure.Message}");
            }
        }
        // Directories under worktrees/ that no branch record owns (an interrupted creation or import).
        // The directories are listed before the branch records are read: a conversation's record
        // commits before its worktree is created, so every listed directory of a conversation
        // created meanwhile is in the owned set and is never removed.
        var worktrees = Path.Combine(service.ProjectPath(ownerUserId, projectId), ExecutionRootLayout.WorktreesDirectory);
        if (Directory.Exists(worktrees))
        {
            var entries = Directory.EnumerateDirectories(worktrees).Select(Path.GetFileName).ToArray();
            var owned = (await Store.ListBranchesAsync(ownerUserId, projectId, includeRetired: true, cancellationToken))
                .Where(branch => branch.WorktreeState != "removed").Select(branch => branch.ConversationId).ToHashSet();
            foreach (var entry in entries)
            {
                if (!Guid.TryParseExact(entry, "D", out var id) || owned.Contains(id)) continue;
                await Engine.RemoveWorktreeAsync(project, id, cancellationToken);
                using var parent = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                    [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.WorktreesDirectory]);
                parent.DeleteTree(entry!);
                RemoveProjectCheckCaches(ownerUserId, projectId, id);
            }
        }
        if (failures.Count > 0)
            throw new GitOperationException($"{failures.Count} branch(es) could not be removed. {string.Join(" ", failures)}");
        return removed;
    }

    // Removes the worktree and, unless parked, the branch of one abandoned, merged or parked branch, after archiving what they
    // hold; true when a worktree was removed.
    private async Task<bool> RemoveBranchAsync(Guid ownerUserId, ExecRootDescriptor project, CodingBranch branch, CancellationToken cancellationToken)
    {
        if (branch.WorktreeState == "removed")
        {
            // A parked branch the user merged or deleted lost its worktree when it was parked: only the branch goes now.
            if (branch.IsMember && branch.Status == "abandoned") await ArchiveAndDeleteBranchAsync(project, branch, cancellationToken);
            return false;
        }
        // A merged conversation still exists and can still take turns until its worktree is
        // gone. Under the conversation row lock that turn and terminal admission take, the
        // worktree is claimed for removal only while nothing works in it (turn, background
        // command, subagent, terminal, or a run whose settlement and turn commit are still
        // pending). A later turn is refused cleanly by the claim, so no uncommitted work is
        // deleted under a running turn; the git work below holds no database lock. The conversation's git
        // lane is held as for reclaim, so a worktree creation already under way (EnsureWorktreeAsync) finishes
        // first and one starting later sees the claim, and neither writes its state over the removal's.
        using var lane = await service.EnterGitLaneAsync(branch.ConversationId, cancellationToken);
        if (!await Store.ClaimWorktreeAsync(ownerUserId, branch.ConversationId, "removing", "TRUE", _ => { },
                () => service.IsSettling(branch.ConversationId), cancellationToken))
            return false;
        var archive = GitEngine.ArchiveRef(branch.ConversationId);
        // A removal that failed or was interrupted once it had begun: it archived everything first, and what is left of the
        // worktree now may be only part of it.
        var begun = branch.WorktreeState == "removing" && await Engine.ResolveAsync(project, archive, cancellationToken) is not null;
        var status = branch.Status;
        try
        {
            // The archive ref is written before anything is removed: a failed read or write leaves the worktree and branch as
            // they were (the task fails and is retried), so neither the branch's commits nor uncommitted files lose their last ref.
            if (!begun)
            {
                (status, var kept) = await service.SettleWorktreeAsync(branch,
                    await service.DiscardedAsync(ownerUserId, branch.ConversationId, cancellationToken), cancellationToken);
                if (kept is not null) await ArchiveAsync(project, archive, kept, cancellationToken);
            }
        }
        catch when (branch.WorktreeState != "removing")
        {
            // Nothing was removed, so the conversation keeps its worktree until the retry.
            await service.SetWorktreeStateAsync(branch, branch.WorktreeState, branch.WorktreeError, CancellationToken.None);
            throw;
        }
        // Its analyses stop before the worktree and their scratch go.
        diagnostics?.Forget(branch.ConversationId);
        await Engine.RemoveWorktreeAsync(project, branch.ConversationId, cancellationToken);
        if (status != "parked") await ArchiveAndDeleteBranchAsync(project, branch, cancellationToken);
        await service.SetWorktreeStateAsync(branch, "removed", null, cancellationToken);
        RemoveProjectCheckCaches(branch.OwnerUserId, branch.ProjectId, branch.ConversationId);
        return true;
    }

    // The branch tip is archived (refs/harness/archive/<conversation>), unless the archive already holds it with the worktree's
    // uncommitted work on top, before the branch is deleted; idempotent.
    private async Task ArchiveAndDeleteBranchAsync(ExecRootDescriptor project, CodingBranch branch, CancellationToken cancellationToken)
    {
        if (await Engine.ResolveAsync(project, $"refs/heads/{branch.BranchName}^{{commit}}", cancellationToken) is not { } tip) return;
        var archive = GitEngine.ArchiveRef(branch.ConversationId);
        if (await Engine.ResolveAsync(project, archive, cancellationToken) is not { } kept
            || !await Engine.IsAncestorAsync(project, tip, kept, cancellationToken))
            await ArchiveAsync(project, archive, tip, cancellationToken);
        Require(await Engine.RunAsync(project, ["update-ref", "-d", $"refs/heads/{branch.BranchName}", tip], token: cancellationToken),
            "delete the archived branch");
    }

    private async Task ArchiveAsync(ExecRootDescriptor project, string archive, string commit, CancellationToken cancellationToken) =>
        Require(await Engine.RunAsync(project, ["update-ref", archive, commit], token: cancellationToken), "archive the branch");

    private static void Require(GitRunResult result, string operation)
    {
        if (result.Status != "succeeded")
            throw new GitOperationException($"git could not {operation} ({result.Status}" +
                $"{(result.ExitCode is { } code ? $", exit {code}" : "")}): " +
                TextBounds.BoundDiagnostic(result.Error ?? System.Text.Encoding.UTF8.GetString(result.Stderr).Trim(), 600));
    }

    // The worktree's persistent project-check scratch (docs/language-packs.md#project-checks) goes with
    // it. A failure (a check still finishing in it) is logged and left to the execution container, which prunes
    // scratch whose worktree is gone at the project's next check request; it never fails the pass.
    private void RemoveProjectCheckCaches(Guid ownerUserId, Guid projectId, Guid conversationId)
    {
        try
        {
            using var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId), ExecutionRootLayout.ProjectSegments(projectId));
            if (project.Inspect(ExecutionRootLayout.CachesDirectory).Kind != WorkspaceFileSystem.EntryKind.Directory) return;
            using var caches = project.OpenExistingDirectory(ExecutionRootLayout.CachesDirectory);
            if (caches.Inspect(LanguageProjectCheckRunner.CacheDirectory).Kind != WorkspaceFileSystem.EntryKind.Directory) return;
            using var checks = caches.OpenExistingDirectory(LanguageProjectCheckRunner.CacheDirectory);
            checks.DeleteTree(conversationId.ToString("D"));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "The project-check scratch of worktree {ConversationId} in project {ProjectId} could not be removed",
                    conversationId, projectId);
        }
    }

    internal async Task<int> RetainAsync(Guid ownerUserId, Guid projectId, ExecRootDescriptor project, DateTime now, CancellationToken cancellationToken)
    {
        var retired = 0;
        foreach (var branch in await Store.ListBranchesAsync(ownerUserId, projectId, includeRetired: false, cancellationToken))
        {
            if (branch.Status is not ("abandoned" or "merged") || branch.WorktreeState != "removed") continue;
            if (await StatusChangedAtAsync(ownerUserId, branch.ConversationId, cancellationToken) > now - RetentionAfterAbandon) continue;
            var refs = new List<string>();
            foreach (var prefix in new[] { "snapshots", "checkpoints", "safety" })
                refs.AddRange(await Engine.ListRefsAsync(project, $"refs/harness/{prefix}/{branch.ConversationId:D}/", cancellationToken));
            refs.Add(GitEngine.ArchiveRef(branch.ConversationId));
            refs.Add(SubagentWorktrees.SquashRef(branch.ConversationId));
            await Engine.DeleteRefsAsync(project, refs, cancellationToken);
            await ExecuteAsync(ownerUserId, """
                UPDATE coding_checkpoints SET ref_deleted_at = @now WHERE conversation_id = @conversation AND ref_deleted_at IS NULL;
                UPDATE project_branches SET retired_at = @now WHERE conversation_id = @conversation AND owner_user_id = @owner;
                """, projectId, cancellationToken, now, branch.ConversationId);
            retired++;
        }
        return retired;
    }

    internal async Task<int> ReclaimAsync(Guid ownerUserId, Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        var reclaimed = 0;
        var candidates = new List<Guid>();
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand($"""
            SELECT b.conversation_id FROM project_branches b
            WHERE b.project_id = @project AND b.owner_user_id = @owner AND b.status = 'active' AND b.worktree_state = 'present'
              AND b.last_activity_at < @cutoff
              AND (b.dependencies_reclaimed_at IS NULL OR b.dependencies_reclaimed_at < b.last_activity_at)
              AND NOT ({CodingStore.ActiveWorkSql("b.conversation_id")})
            ORDER BY b.last_activity_at LIMIT 50;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("cutoff", now - IdleBeforeReclaim);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) candidates.Add(reader.GetGuid(0));
        }
        foreach (var conversationId in candidates)
        {
            // As for worktree removal (ReconcileAsync): under the conversation row lock that turn
            // and terminal admission take, the branch is re-checked idle and claimed. A turn admitted
            // after the claim waits on this conversation's git lane in EnsureWorktreeAsync until the
            // clean settles, so it cannot lose node_modules mid-build; no database lock is held.
            using var lane = await service.EnterGitLaneAsync(conversationId, cancellationToken);
            if (!await Store.ClaimWorktreeAsync(ownerUserId, conversationId, "reclaiming", """
                    EXISTS(SELECT 1 FROM project_branches b
                        WHERE b.conversation_id = @conversation AND b.status = 'active' AND b.worktree_state = 'present'
                          AND b.last_activity_at < @cutoff
                          AND (b.dependencies_reclaimed_at IS NULL OR b.dependencies_reclaimed_at < b.last_activity_at))
                    """, idle => idle.Parameters.AddWithValue("cutoff", now - IdleBeforeReclaim),
                    () => service.IsSettling(conversationId), cancellationToken))
                continue;
            DateTime? settled = null;
            try
            {
                var branch = await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
                if (branch is null) continue;
                var directories = await Engine.IgnoredDirectoriesAsync(branch.BuildRoot.IfRunning(), RebuildableDirectories, cancellationToken);
                await Engine.CleanIgnoredAsync(branch.BuildRoot.IfRunning(), directories, cancellationToken);
                settled = now;
                reclaimed++;
            }
            finally
            {
                await Store.SettleReclaimAsync(ownerUserId, conversationId, settled, CancellationToken.None);
            }
        }
        return reclaimed;
    }

    internal async Task<CodingStorageMeasurement> MeasureAsync(Guid ownerUserId, Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        long history = 0, worktreeBytes = 0, dependencies = 0, caches = 0;
        var truncated = false;
        var count = 0;
        using (var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                   ExecutionRootLayout.ProjectSegments(projectId)))
        {
            var repository = project.Measure(ExecutionRootLayout.RepositoryDirectory, MaximumMeasuredEntries);
            history = repository.AllocatedBytes;
            truncated |= repository.Truncated;
            if (project.Inspect(ExecutionRootLayout.CachesDirectory).Kind == WorkspaceFileSystem.EntryKind.Directory)
            {
                var cache = project.Measure(ExecutionRootLayout.CachesDirectory, MaximumMeasuredEntries);
                caches = cache.AllocatedBytes;
                truncated |= cache.Truncated;
            }
        }
        foreach (var branch in await Store.ListBranchesAsync(ownerUserId, projectId, includeRetired: false, cancellationToken))
        {
            if (branch.WorktreeState != "present") continue;
            count++;
            using var worktrees = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.WorktreesDirectory]);
            var usage = worktrees.Measure(branch.ConversationId.ToString("D"), MaximumMeasuredEntries);
            worktreeBytes += usage.AllocatedBytes;
            truncated |= usage.Truncated;
            foreach (var directory in await Engine.IgnoredDirectoriesAsync(branch.BuildRoot.IfRunning(), RebuildableDirectories, cancellationToken))
            {
                var segments = directory.Split('/');
                var handle = worktrees.OpenExistingDirectory(branch.ConversationId.ToString("D"));
                try
                {
                    foreach (var segment in segments[..^1])
                    {
                        var next = handle.OpenExistingDirectory(segment);
                        handle.Dispose();
                        handle = next;
                    }
                    var deps = handle.Measure(segments[^1], MaximumMeasuredEntries);
                    dependencies += deps.AllocatedBytes;
                    truncated |= deps.Truncated;
                }
                catch (IOException) { } // Changed while measuring; the next pass measures it.
                finally { handle.Dispose(); }
            }
        }
        var measurement = new CodingStorageMeasurement(history, worktreeBytes, dependencies, caches, count, truncated, now);
        await WarnAsync(ownerUserId, projectId, measurement, cancellationToken);
        return measurement;
    }

    internal static (long Total, long Free)? Disk(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private async Task WarnAsync(Guid owner, Guid projectId, CodingStorageMeasurement measurement, CancellationToken cancellationToken)
    {
        var quota = await ProjectQuotaAsync(owner, projectId, cancellationToken);
        var total = measurement.HistoryBytes + measurement.WorktreeBytes + measurement.CacheBytes;
        if (total > quota)
            await Store.RecordDiagnosticAsync(owner, projectId, null, null, "storage_warning", "project_quota",
                $"The project uses {Format(total)}, above its soft quota of {Format(quota)}. Remove finished conversations or raise the quota.",
                cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(owner, projectId, null, ["storage_warning"], ["disk_low"], cancellationToken);
        if (Disk(workspaces.ManagedRootPath) is { } disk && disk.Total > 0 && disk.Free < disk.Total * LowDiskFraction)
            await Store.RecordDiagnosticAsync(owner, projectId, null, null, "storage_warning", "disk_low",
                $"The workspace disk has {Format(disk.Free)} free of {Format(disk.Total)}.", cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(owner, projectId, null, ["storage_warning"], ["project_quota"], cancellationToken);
    }

    internal static string Format(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} GiB"
        : $"{bytes / (double)(1L << 20):0.0} MiB";

    /// <summary>
    /// Removes projects whose creation never finished (server restart mid-setup, or a failed setup
    /// whose cleanup could not finish), with what the creation put on a remote share
    /// (<see cref="CodingService.DiscardUnfinishedCreationAsync"/>). Each project is contained: one
    /// that cannot be removed now (its share is unreachable or does not unmount) is logged and
    /// retried on the next pass, and never blocks the others or the maintenance tasks. Returns
    /// the number removed.
    /// </summary>
    internal async Task<int> DiscardStaleCreationsAsync(CancellationToken cancellationToken)
    {
        var discarded = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(Store.ConnectionString, cancellationToken))
        {
            var stale = new List<(Guid Project, string? Renaming, bool Deleting)>();
            var cutoff = timeProvider.GetUtcNow().UtcDateTime - StaleCreation;
            await using (var ownerDb = await Store.ScopeAsync(owner, cancellationToken))
            await using (var command = new NpgsqlCommand("""
                SELECT id, renaming_default_branch, deletion_claimed_at IS NOT NULL FROM projects WHERE owner_user_id = @owner
                  AND ((state = 'creating' AND created_at < @cutoff) OR deletion_claimed_at < @cutoff
                       OR renaming_default_branch IS NOT NULL) LIMIT 20;
                """, ownerDb.Connection))
            {
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("cutoff", cutoff);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    stale.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2)));
            }
            foreach (var (project, renaming, deleting) in stale)
                try
                {
                    if (renaming is not null)
                    {
                        // Tried every pass, so it neither starts nor keeps the owner's Pod; the next turn or conversation settles it too.
                        if (owners.TryRunning(owner) is not null)
                            await service.FinishInterruptedRenameAsync(owner, project, cancellationToken, passive: true);
                    }
                    else if (deleting ? await service.DeleteProjectAsync(owner, project, cancellationToken)
                             : await service.DiscardUnfinishedCreationAsync(owner, project, cancellationToken)) discarded++;
                }
                catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(failure, "Project {ProjectId}, whose creation, deletion or rename never finished, could not be settled; it will be retried",
                            project);
                }
        }
        return discarded;
    }

    private async Task<Guid> MaintenanceAgentAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(p.default_agent_id,
                (SELECT b.agent_id FROM project_branches b WHERE b.project_id = p.id ORDER BY b.created_at DESC LIMIT 1), p.id)
            FROM projects p WHERE p.id = @project AND p.owner_user_id = @owner;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?
               ?? throw new KeyNotFoundException("Project was not found.");
    }

    private async Task<DateTime> StatusChangedAtAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status_changed_at FROM project_branches WHERE conversation_id = @conversation AND owner_user_id = @owner;", ownerDb.Connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<long> ProjectQuotaAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT soft_quota_bytes FROM projects WHERE id = @project AND owner_user_id = @owner;", ownerDb.Connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as long?
               ?? throw new KeyNotFoundException("Project was not found.");
    }

    private async Task ExecuteAsync(Guid ownerUserId, string sql, Guid projectId, CancellationToken cancellationToken, DateTime? now = null,
        Guid? conversationId = null)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("project", projectId);
        if (now is { } value) command.Parameters.AddWithValue("now", value);
        if (conversationId is { } conversation) command.Parameters.AddWithValue("conversation", conversation);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Hosted loop over <see cref="CodingMaintenance"/> (StorageGovernanceWorker pattern).</summary>
internal sealed class CodingMaintenanceWorker(CodingMaintenance maintenance, CodingService coding,
    DatabaseInitializationReadiness readiness, ILogger<CodingMaintenanceWorker> logger) : BackgroundService
{
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailureInterval = TimeSpan.FromMinutes(5);

    // Once per start, before the host starts the server (hosted services start first): the marks a crash left
    // (git claims, worktrees mid-clean) are released before any request of this lifetime can claim, so a claim a
    // request makes is never released under it; then credential files and local project directories whose project row is
    // gone (no request can be deleting a project yet).
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await readiness.WaitAsync(cancellationToken);
            foreach (var owner in await AccountDirectory.AllOwnersAsync(coding.Store.ConnectionString, cancellationToken))
                await coding.Store.ReleaseInterruptedClaimsAsync(owner, cancellationToken);
            await coding.RemoveOrphanedStorageCredentialsAsync(cancellationToken);
            if (await coding.RemoveOrphanedProjectDirectoriesAsync(cancellationToken) is > 0 and var removed && logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Removed {Count} project directories whose projects were deleted", removed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Orphaned project storage credentials or directories, or interrupted coding claims, could not be settled");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var owner in await AccountDirectory.AllOwnersAsync(coding.Store.ConnectionString, stoppingToken))
                await coding.ResumePreparationsAsync(owner, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Interrupted preparations of branched conversations could not be resumed");
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = IdleInterval;
            try
            {
                await maintenance.DiscardStaleCreationsAsync(stoppingToken);
                for (var ran = 0; ran < 20 && await maintenance.RunOneAsync(stoppingToken); ran++) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                delay = FailureInterval;
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Coding maintenance pass failed; it will be retried");
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}
