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
/// abandoned: its worktree is removed and its branch archived as <c>refs/harness/archive/&lt;c&gt;</c>;
/// stray worktree directories are removed.</item>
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
    ILogger<CodingMaintenance> logger, ProjectDiagnosticsScheduler? diagnostics = null)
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

    /// <summary>
    /// Runs one due task; false when none is due. <paramref name="project"/> limits the claim to one
    /// project (tests on a shared database); the worker claims across all projects.
    /// </summary>
    internal async Task<bool> RunOneAsync(CancellationToken cancellationToken, Guid? project = null)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var lease = Guid.NewGuid();
        Guid projectId;
        string task;
        await using (var connection = await Store.OpenAsync(cancellationToken))
        await using (var claim = new NpgsqlCommand("""
            UPDATE coding_maintenance m SET lease_id = @lease, lease_expires_at = @expires, last_started_at = @now,
                attempts = m.attempts + 1
            WHERE (m.project_id, m.task) = (
                SELECT due.project_id, due.task FROM coding_maintenance due JOIN projects p ON p.id = due.project_id
                WHERE p.state = 'ready' AND (due.lease_expires_at IS NULL OR due.lease_expires_at < @now)
                  AND (@project::uuid IS NULL OR due.project_id = @project)
                  AND (due.due_at <= @now OR due.task = 'pack' AND p.snapshots_since_pack >= @pack_after)
                ORDER BY due.due_at, due.project_id, due.task
                LIMIT 1 FOR UPDATE OF due SKIP LOCKED)
            RETURNING m.project_id, m.task;
            """, connection))
        {
            claim.Parameters.AddWithValue("lease", lease);
            claim.Parameters.AddWithValue("now", now);
            claim.Parameters.AddWithValue("expires", now + LeaseDuration);
            claim.Parameters.AddWithValue("pack_after", PackAfterSnapshots);
            claim.Parameters.Add(new NpgsqlParameter("project", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = project ?? (object)DBNull.Value });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return false;
            projectId = reader.GetGuid(0);
            task = reader.GetString(1);
        }
        object? result = null;
        string? error = null;
        try
        {
            // A remote project whose share is offline is not touched; the task waits for it.
            await Engine.RequireProjectTreeAsync(projectId, cancellationToken);
        }
        catch (ProjectStorageOfflineException)
        {
            await DeferAsync(projectId, task, lease, now + FailureRetry, cancellationToken);
            return true;
        }
        try
        {
            result = await RunTaskAsync(projectId, task, now, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            error = TextBounds.BoundDiagnostic(failure.Message, CodingSchema.MaximumDiagnosticMessageLength);
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Coding maintenance {Task} failed for project {ProjectId}; it will be retried", task, projectId);
        }
        await CompleteAsync(projectId, task, lease, now, result, error, cancellationToken);
        return true;
    }

    private async Task DeferAsync(Guid projectId, string task, Guid lease, DateTime due, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE coding_maintenance SET lease_id = NULL, lease_expires_at = NULL, due_at = @due
            WHERE project_id = @project AND task = @task AND lease_id = @lease;
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("task", task);
        command.Parameters.AddWithValue("lease", lease);
        command.Parameters.AddWithValue("due", due);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task CompleteAsync(Guid projectId, string task, Guid lease, DateTime now, object? result, string? error,
        CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE coding_maintenance SET lease_id = NULL, lease_expires_at = NULL, due_at = @due,
                last_completed_at = CASE WHEN @error IS NULL THEN @now ELSE last_completed_at END,
                last_error = @error, attempts = CASE WHEN @error IS NULL THEN 0 ELSE attempts END,
                result = COALESCE(@result::jsonb, result)
            WHERE project_id = @project AND task = @task AND lease_id = @lease
            RETURNING (SELECT owner_user_id FROM projects WHERE id = @project);
            """, connection);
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
        if (await command.ExecuteScalarAsync(cancellationToken) is not Guid owner) return;
        if (error is not null)
            await Store.RecordDiagnosticAsync(owner, projectId, null, null, "maintenance_failed", task,
                $"Project maintenance ({task}) failed and will be retried: {error}", cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(projectId, null, ["maintenance_failed"],
                new[] { "pack", "retention", "reconcile", "reclaim", "measure" }.Where(code => code != task).ToArray(), cancellationToken);
    }

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private async Task<object?> RunTaskAsync(Guid projectId, string task, DateTime now, CancellationToken cancellationToken)
    {
        var agent = await MaintenanceAgentAsync(projectId, cancellationToken);
        var project = ExecRootDescriptor.Project(agent, projectId);
        switch (task)
        {
            case "pack":
                await Engine.PackAsync(project, cancellationToken);
                await ExecuteAsync("UPDATE projects SET snapshots_since_pack = 0 WHERE id = @project;", projectId, cancellationToken);
                return null;
            case "reconcile":
                return new { abandoned = await ReconcileAsync(projectId, project, now, cancellationToken) };
            case "retention":
                return new { retired = await RetainAsync(projectId, project, now, cancellationToken) };
            case "reclaim":
                return new { reclaimed = await ReclaimAsync(projectId, now, cancellationToken) };
            default:
                return await MeasureAsync(projectId, now, cancellationToken);
        }
    }

    internal async Task<int> ReconcileAsync(Guid projectId, ExecRootDescriptor project, DateTime now, CancellationToken cancellationToken)
    {
        await ExecuteAsync("""
            UPDATE project_branches b SET status = 'abandoned', status_changed_at = @now
            WHERE b.project_id = @project AND b.status = 'active'
              AND NOT EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id = b.conversation_id);
            """, projectId, cancellationToken, now);
        var removed = 0;
        foreach (var branch in await Store.ListBranchesAsync(projectId, includeRetired: false, cancellationToken))
        {
            if (branch.Status is not ("abandoned" or "merged") || branch.WorktreeState == "removed") continue;
            // A merged conversation still exists and can still take turns until its worktree is
            // gone. Under the conversation row lock that turn and terminal admission take, the
            // worktree is removed only while nothing works in it (turn, background command,
            // subagent, terminal, or a run whose settlement and turn commit are still pending), so
            // no uncommitted work is deleted under a running turn; a later turn is refused cleanly.
            await using var connection = await Store.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var idle = new NpgsqlCommand($"""
                SELECT 1 FROM conversations WHERE id = @conversation FOR UPDATE;
                SELECT {CodingStore.ActiveWorkSql("@conversation")};
                """, connection, transaction))
            {
                idle.Parameters.AddWithValue("conversation", branch.ConversationId);
                await using var reader = await idle.ExecuteReaderAsync(cancellationToken);
                await reader.NextResultAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (reader.GetBoolean(0) || service.IsSettling(branch.ConversationId)) continue;
            }
            var tip = await Engine.ResolveAsync(project, $"refs/heads/{branch.BranchName}", cancellationToken);
            // The archive ref is written before anything is removed: a failed write leaves the
            // worktree and branch as they were (the task fails and is retried), so the branch's
            // commits never lose their last ref. A retry after a failed branch deletion finds the
            // worktree already gone (idempotent) and archives the same tip again.
            if (tip is not null)
                Require(await Engine.RunAsync(project, ["update-ref", GitEngine.ArchiveRef(branch.ConversationId), tip],
                    token: cancellationToken), "archive the branch");
            // Its analyses stop before the worktree and their scratch go.
            diagnostics?.Forget(branch.ConversationId);
            await Engine.RemoveWorktreeAsync(project, branch.ConversationId, cancellationToken);
            if (tip is not null)
                Require(await Engine.RunAsync(project, ["update-ref", "-d", $"refs/heads/{branch.BranchName}", tip],
                    token: cancellationToken), "delete the archived branch");
            await service.SetWorktreeStateAsync(branch, "removed", null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            RemoveProjectCheckCaches(projectId, branch.ConversationId);
            removed++;
        }
        // Directories under worktrees/ that no branch record owns (an interrupted creation or import).
        // The directories are listed before the branch records are read: a conversation's record
        // commits before its worktree is created, so every listed directory of a conversation
        // created meanwhile is in the owned set and is never removed.
        var worktrees = Path.Combine(service.ProjectPath(projectId), ExecutionRootLayout.WorktreesDirectory);
        if (Directory.Exists(worktrees))
        {
            var entries = Directory.EnumerateDirectories(worktrees).Select(Path.GetFileName).ToArray();
            var owned = (await Store.ListBranchesAsync(projectId, includeRetired: true, cancellationToken))
                .Where(branch => branch.WorktreeState != "removed").Select(branch => branch.ConversationId).ToHashSet();
            foreach (var entry in entries)
            {
                if (!Guid.TryParseExact(entry, "D", out var id) || owned.Contains(id)) continue;
                await Engine.RemoveWorktreeAsync(project, id, cancellationToken);
                using var parent = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath,
                    [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.WorktreesDirectory]);
                parent.DeleteTree(entry!);
                RemoveProjectCheckCaches(projectId, id);
            }
        }
        return removed;
    }

    private static void Require(GitRunResult result, string operation)
    {
        if (result.Status != "succeeded")
            throw new GitOperationException($"git could not {operation} ({result.Status}" +
                $"{(result.ExitCode is { } code ? $", exit {code}" : "")}): " +
                TextBounds.BoundDiagnostic(result.Error ?? System.Text.Encoding.UTF8.GetString(result.Stderr).Trim(), 600));
    }

    // The worktree's persistent project-check scratch (docs/language-packs.md#project-checks) goes with
    // it. A failure (a check still finishing in it) is logged and left to the sidecar, which prunes
    // scratch whose worktree is gone at the project's next check request; it never fails the pass.
    private void RemoveProjectCheckCaches(Guid projectId, Guid conversationId)
    {
        try
        {
            using var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath, ExecutionRootLayout.ProjectSegments(projectId));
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

    internal async Task<int> RetainAsync(Guid projectId, ExecRootDescriptor project, DateTime now, CancellationToken cancellationToken)
    {
        var retired = 0;
        foreach (var branch in await Store.ListBranchesAsync(projectId, includeRetired: false, cancellationToken))
        {
            if (branch.Status is not ("abandoned" or "merged") || branch.WorktreeState != "removed") continue;
            if (await StatusChangedAtAsync(branch.ConversationId, cancellationToken) > now - RetentionAfterAbandon) continue;
            var refs = new List<string>();
            foreach (var prefix in new[] { "snapshots", "checkpoints", "safety" })
                refs.AddRange(await Engine.ListRefsAsync(project, $"refs/harness/{prefix}/{branch.ConversationId:D}/", cancellationToken));
            refs.Add(GitEngine.ArchiveRef(branch.ConversationId));
            await Engine.DeleteRefsAsync(project, refs, cancellationToken);
            await ExecuteAsync("""
                UPDATE coding_checkpoints SET ref_deleted_at = @now WHERE conversation_id = @conversation AND ref_deleted_at IS NULL;
                UPDATE project_branches SET retired_at = @now WHERE conversation_id = @conversation;
                """, projectId, cancellationToken, now, branch.ConversationId);
            retired++;
        }
        return retired;
    }

    internal async Task<int> ReclaimAsync(Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        var reclaimed = 0;
        await using var connection = await Store.OpenAsync(cancellationToken);
        var candidates = new List<Guid>();
        await using (var command = new NpgsqlCommand($"""
            SELECT b.conversation_id FROM project_branches b
            WHERE b.project_id = @project AND b.status = 'active' AND b.worktree_state = 'present'
              AND b.last_activity_at < @cutoff
              AND (b.dependencies_reclaimed_at IS NULL OR b.dependencies_reclaimed_at < b.last_activity_at)
              AND NOT ({CodingStore.ActiveWorkSql("b.conversation_id")})
            ORDER BY b.last_activity_at LIMIT 50;
            """, connection))
        {
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("cutoff", now - IdleBeforeReclaim);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) candidates.Add(reader.GetGuid(0));
        }
        foreach (var conversationId in candidates)
        {
            // As for worktree removal (ReconcileAsync): under the conversation row lock that turn
            // and terminal admission take, the branch is re-checked idle and the ignored
            // directories are cleaned before the lock is released, so a turn admitted after the
            // candidate scan cannot lose node_modules mid-build; it waits for the clean instead.
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var idle = new NpgsqlCommand($"""
                SELECT 1 FROM conversations WHERE id = @conversation FOR UPDATE;
                SELECT EXISTS(SELECT 1 FROM project_branches b
                    WHERE b.conversation_id = @conversation AND b.status = 'active' AND b.worktree_state = 'present'
                      AND b.last_activity_at < @cutoff
                      AND (b.dependencies_reclaimed_at IS NULL OR b.dependencies_reclaimed_at < b.last_activity_at))
                  AND NOT ({CodingStore.ActiveWorkSql("@conversation")});
                """, connection, transaction))
            {
                idle.Parameters.AddWithValue("conversation", conversationId);
                idle.Parameters.AddWithValue("cutoff", now - IdleBeforeReclaim);
                await using var reader = await idle.ExecuteReaderAsync(cancellationToken);
                await reader.NextResultAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (!reader.GetBoolean(0) || service.IsSettling(conversationId)) continue;
            }
            var branch = await Store.GetBranchAsync(conversationId, cancellationToken);
            if (branch is null) continue;
            var directories = await Engine.IgnoredDirectoriesAsync(branch.BuildRoot, RebuildableDirectories, cancellationToken);
            await Engine.CleanIgnoredAsync(branch.BuildRoot, directories, cancellationToken);
            await using (var record = new NpgsqlCommand(
                "UPDATE project_branches SET dependencies_reclaimed_at = @now WHERE conversation_id = @conversation;",
                connection, transaction))
            {
                record.Parameters.AddWithValue("now", now);
                record.Parameters.AddWithValue("conversation", conversationId);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            reclaimed++;
        }
        return reclaimed;
    }

    internal async Task<CodingStorageMeasurement> MeasureAsync(Guid projectId, DateTime now, CancellationToken cancellationToken)
    {
        long history = 0, worktreeBytes = 0, dependencies = 0, caches = 0;
        var truncated = false;
        var count = 0;
        using (var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath,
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
        foreach (var branch in await Store.ListBranchesAsync(projectId, includeRetired: false, cancellationToken))
        {
            if (branch.WorktreeState != "present") continue;
            count++;
            using var worktrees = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath,
                [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.WorktreesDirectory]);
            var usage = worktrees.Measure(branch.ConversationId.ToString("D"), MaximumMeasuredEntries);
            worktreeBytes += usage.AllocatedBytes;
            truncated |= usage.Truncated;
            foreach (var directory in await Engine.IgnoredDirectoriesAsync(branch.BuildRoot, RebuildableDirectories, cancellationToken))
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
        await WarnAsync(projectId, measurement, cancellationToken);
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

    private async Task WarnAsync(Guid projectId, CodingStorageMeasurement measurement, CancellationToken cancellationToken)
    {
        var (owner, quota) = await ProjectQuotaAsync(projectId, cancellationToken);
        var total = measurement.HistoryBytes + measurement.WorktreeBytes + measurement.CacheBytes;
        if (total > quota)
            await Store.RecordDiagnosticAsync(owner, projectId, null, null, "storage_warning", "project_quota",
                $"The project uses {Format(total)}, above its soft quota of {Format(quota)}. Remove finished conversations or raise the quota.",
                cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(projectId, null, ["storage_warning"], ["disk_low"], cancellationToken);
        if (Disk(workspaces.RootPath) is { } disk && disk.Total > 0 && disk.Free < disk.Total * LowDiskFraction)
            await Store.RecordDiagnosticAsync(owner, projectId, null, null, "storage_warning", "disk_low",
                $"The workspace disk has {Format(disk.Free)} free of {Format(disk.Total)}.", cancellationToken);
        else
            await Store.ResolveDiagnosticsAsync(projectId, null, ["storage_warning"], ["project_quota"], cancellationToken);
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
        var stale = new List<(Guid Project, Guid Owner)>();
        await using (var connection = await Store.OpenAsync(cancellationToken))
        await using (var command = new NpgsqlCommand(
                         "SELECT id, owner_user_id FROM projects WHERE state = 'creating' AND created_at < @cutoff LIMIT 20;", connection))
        {
            command.Parameters.AddWithValue("cutoff", timeProvider.GetUtcNow().UtcDateTime - StaleCreation);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) stale.Add((reader.GetGuid(0), reader.GetGuid(1)));
        }
        var discarded = 0;
        foreach (var (project, owner) in stale)
            try
            {
                if (await service.DiscardUnfinishedCreationAsync(owner, project, cancellationToken)) discarded++;
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "Project {ProjectId}, whose creation never finished, could not be removed; it will be retried",
                        project);
            }
        return discarded;
    }

    private async Task<Guid> MaintenanceAgentAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(p.default_agent_id,
                (SELECT b.agent_id FROM project_branches b WHERE b.project_id = p.id ORDER BY b.created_at DESC LIMIT 1), p.id)
            FROM projects p WHERE p.id = @project;
            """, connection);
        command.Parameters.AddWithValue("project", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?
               ?? throw new KeyNotFoundException("Project was not found.");
    }

    private async Task<DateTime> StatusChangedAtAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status_changed_at FROM project_branches WHERE conversation_id = @conversation;", connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<(Guid Owner, long Quota)> ProjectQuotaAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT owner_user_id, soft_quota_bytes FROM projects WHERE id = @project;", connection);
        command.Parameters.AddWithValue("project", projectId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("Project was not found.");
        return (reader.GetGuid(0), reader.GetInt64(1));
    }

    private async Task ExecuteAsync(string sql, Guid projectId, CancellationToken cancellationToken, DateTime? now = null,
        Guid? conversationId = null)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        // Once per start: credential files whose project row is gone.
        try { await coding.RemoveOrphanedStorageCredentialsAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Orphaned project storage credentials could not be removed");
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
