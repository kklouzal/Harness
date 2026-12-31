using System.Text.Json.Nodes;

/// <summary>
/// RunWorker's coding hook points (phase2-research §4): lazy worktree creation before the root
/// is prepared, a per-run <see cref="CodingRunSession"/> for tool-group snapshots, the invariant
/// guard and the git tools, and the turn commit at <c>CloseRunResourcesAsync</c>. Coding work
/// never fails a run on git errors; only a missing worktree stops it (nothing may run elsewhere).
/// </summary>
/// <param name="diagnostics">Project-wide diagnostics (docs/language-packs.md#project-wide-diagnostics): turn
/// activity feeds its scheduler, and the run session renders its frame and the tool's project scope.</param>
internal sealed class CodingRunHooks(CodingService service, ILogger<CodingRunHooks> logger, ProjectDiagnosticsService? diagnostics = null)
{
    internal CodingService Service { get; } = service;
    internal ProjectDiagnosticsService? Diagnostics { get; } = diagnostics;

    /// <summary>
    /// Before the root is prepared: a pending worktree is created, and a removed one (merged or
    /// abandoned branch) refuses the turn or command with <see cref="CodingWorktreeUnavailableException.Removed"/>
    /// instead of reaching <see cref="ExecutionRootResolver.Prepare"/> as a missing directory.
    /// </summary>
    internal async Task EnsureWorktreeAsync(Guid ownerUserId, ExecutionRoot root, CancellationToken cancellationToken)
    {
        if (root.Kind != ExecutionRootKind.Worktree) return;
        var branch = await Service.Store.GetBranchAsync(ownerUserId, root.CodingConversationId!.Value, cancellationToken);
        if (branch is null) return;
        await Service.EnsureNotRenamingAsync(branch, cancellationToken);
        if (branch.WorktreeState != "present") await Service.EnsureWorktreeAsync(branch, cancellationToken);
        // Before anything this run captures (snapshots, turn commit), as a project created before the list was current.
        await Service.EnsureRepositoryExcludeAsync(ownerUserId, branch.ProjectId, cancellationToken);
    }

    internal async Task<CodingRunSession?> OpenAsync(RunWorker.RunClaim claim, ExecutionRoot root, CancellationToken cancellationToken)
    {
        if (root.Kind != ExecutionRootKind.Worktree) return null;
        var branch = await Service.Store.GetBranchAsync(claim.OwnerUserId, root.CodingConversationId!.Value, cancellationToken)
                     ?? throw new InvalidOperationException("The coding conversation's branch record is missing; nothing was run.");
        // In-memory and O(1): automatic analyses of this worktree wait while the run works.
        Diagnostics?.Scheduler.TurnStarted(claim.OwnerUserId, claim.Id, branch.ConversationId);
        var worktree = Service.Worktree(branch);
        // An isolated member's run watches its parent's branch for the guard (CodingService.SourceWatch).
        var source = root.Mode == CodingMode.Build ? await Service.WatchSourceAsync(worktree, cancellationToken) : null;
        return new(Service, worktree, claim, root, logger, Diagnostics, source);
    }

    /// <summary>
    /// D1.8: the turn commit of a settled run, then the settlement record that releases a channel
    /// reply waiting to carry the turn's change summary. Never throws (a throw would block the
    /// conversation); without the record the reply is sent after a bounded wait without a summary.
    /// </summary>
    internal async Task CommitTurnAsync(RunWorker.RunClaim claim, CancellationToken cancellationToken)
    {
        if (claim.IsSubagent)
        {
            // A shared child's changes are committed with its parent's turn, which then queues the analysis. An isolated
            // child (its own coding conversation) commits its activation to its own branch and records its unmerged work,
            // which its report, the expiry reminders and its retirement read. Its worktree is not analysed automatically.
            try
            {
                if (await Service.Store.GetBranchAsync(claim.OwnerUserId, claim.ConversationId, cancellationToken) is
                    { IsMember: true, ConversationExists: true, WorktreeState: "present" } member)
                {
                    await Service.CommitTurnAsync(Service.Worktree(member), claim.OwnerUserId, claim.Id, cancellationToken);
                    await Service.RefreshMemberAsync(member, cancellationToken);
                }
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(failure, "Turn commit for subagent run {RunId} could not be attempted", claim.Id);
            }
            Diagnostics?.Scheduler.TurnEnded(claim.Id, changedFiles: false);
            return;
        }
        CodingBranch? branch = null;
        CodingCheckpoint? committed = null;
        try
        {
            branch = await Service.Store.GetBranchAsync(claim.OwnerUserId, claim.ConversationId, cancellationToken);
            if (branch is { ConversationExists: true, WorktreeState: "present" })
            {
                committed = await Service.CommitTurnAsync(Service.Worktree(branch), claim.OwnerUserId, claim.Id, cancellationToken);
                // A new tip (turn commit, milestone, sync or rewind) updates an open pull request.
                await Service.QueueMovedTipAsync(branch, cancellationToken);
            }
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Turn commit for run {RunId} could not be attempted", claim.Id);
        }
        // A turn commit means the turn changed files: the worktree's analysis is queued (debounced).
        Diagnostics?.Scheduler.TurnEnded(claim.Id, committed is not null);
        if (branch is null) return;
        try
        {
            await Service.Store.RecordTurnSettledAsync(claim.OwnerUserId, claim.Id, cancellationToken);
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "The turn settlement of run {RunId} could not be recorded; its channel reply waits for its bound",
                    claim.Id);
        }
    }
}

/// <summary>One run's coding context: its worktree, fixed mode and git-tool execution.</summary>
internal sealed class CodingRunSession(CodingService service, CodingWorktree worktree, RunWorker.RunClaim claim, ExecutionRoot root,
    ILogger logger, ProjectDiagnosticsService? diagnostics = null, CodingService.SourceWatch? source = null)
{
    private string? _agentName;

    internal CodingWorktree Worktree { get; } = worktree;
    internal CodingMode Mode => root.Mode;

    /// <summary>D1.7 snapshot after a completed tool group (or native callback) that could change files.</summary>
    internal async Task CompleteGroupAsync(int? runSequence, CancellationToken cancellationToken)
    {
        try
        {
            await service.SnapshotAsync(Worktree, claim.OwnerUserId, claim.Id, runSequence, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Snapshot for run {RunId} failed", claim.Id);
        }
    }

    /// <summary>
    /// The invariant guard after a call that can move git state (exec, exec_interactive, git
    /// tools): violations are added to that call's result and recorded for the UI.
    /// </summary>
    internal const string InvariantViolationsMarker = "\n[Harness coding invariant violations] ";

    internal async Task<string> AppendGuardAsync(string content, CancellationToken cancellationToken)
    {
        var violations = await service.GuardAsync(Worktree, claim.Id, cancellationToken, source);
        if (violations.Count == 0) return content;
        var report = new JsonArray(violations.Select(violation => (JsonNode)new JsonObject
        {
            ["code"] = violation.Code,
            ["message"] = violation.Message
        }).ToArray());
        if (JsonNode.Parse(content) is JsonObject result)
        {
            result["coding_invariant_violations"] = report;
            return result.ToJsonString(ModelInputJson.Options);
        }
        return content + InvariantViolationsMarker + report.ToJsonString(ModelInputJson.Options);
    }

    /// <summary>
    /// The coding notice due at this run's input (mode change, files-only rewind notes, the user's own syncs and
    /// milestones and, for the conversation's own turns, the not yet delivered fork note or a branch's first note), or null.
    /// </summary>
    internal async Task<(string Content, IReadOnlyList<Guid> Rewinds, bool ForkNoted, IReadOnlyList<Guid> Checkpoints)?> FrameAsync(string? lastNoticedMode,
        CancellationToken cancellationToken)
    {
        var rewinds = await CodingOverlay.PendingRewindNotesAsync(service.Store.ConnectionString, claim.OwnerUserId, Worktree.ConversationId,
            cancellationToken);
        var checkpoints = await CodingOverlay.PendingUserCheckpointNotesAsync(service.Store.ConnectionString, claim.OwnerUserId,
            Worktree.ConversationId, cancellationToken);
        var own = !claim.IsSubagent && claim.ConversationId == Worktree.ConversationId;
        var fork = own
            ? await CodingOverlay.PendingForkNoteAsync(service.Store.ConnectionString, claim.OwnerUserId, Worktree.ConversationId, cancellationToken)
            : null;
        var branched = own ? await service.BranchNoteAsync(Worktree, claim, root.ExecPath, cancellationToken) : null;
        var devices = false;
        if (Mode == CodingMode.Plan)
            await using (var ownerDb = await OwnerDb.ScopeAsync(service.Store.ConnectionString, claim.OwnerUserId, cancellationToken))
                devices = await NodeSelectionStore.HasNodeToolsAsync(ownerDb.Connection, ownerDb.Transaction, claim.OwnerUserId, claim.DefaultNodeId,
                    claim.NodeScope, cancellationToken);
        var content = CodingOverlay.FrameContent(Mode, lastNoticedMode, Worktree.ConversationId, rewinds, fork, claim.IsSubagent, checkpoints,
            shared: claim.IsSubagent && claim.ConversationId != Worktree.ConversationId, devices: devices, branched: branched);
        return content is null ? null
            : (content, rewinds.Select(rewind => rewind.Id).ToArray(), fork is not null, checkpoints.Select(point => point.Id).ToArray());
    }

    /// <summary>
    /// The project-diagnostics frame due at this run's input (the coding conversation's own turns
    /// only; a subagent child works inside its parent's turn), or null.
    /// </summary>
    internal Task<ProjectDiagnosticsService.FrameDue?> DiagnosticsFrameAsync(string? lastNoticedKey, CancellationToken cancellationToken) =>
        diagnostics is null || claim.IsSubagent || claim.ConversationId != Worktree.ConversationId
            ? Task.FromResult<ProjectDiagnosticsService.FrameDue?>(null)
            : diagnostics.FrameAsync(claim.OwnerUserId, Worktree.ConversationId, lastNoticedKey, cancellationToken);

    /// <summary>The <c>diagnostics</c> tool with project scope (subagent children read their parent's worktree cache).</summary>
    internal Task<(string Content, bool Success)> ProjectDiagnosticsToolAsync(LanguageTools.DiagnosticsArguments arguments,
        CancellationToken cancellationToken) =>
        diagnostics is null
            ? Task.FromResult((ModelInputJson.Serialize(new
            {
                status = LanguageStatus.Unavailable,
                scope = "project",
                error = "Project diagnostics are unavailable in this runtime."
            }), false))
            : diagnostics.ToolAsync(root.Descriptor, root.ServerPath, arguments, cancellationToken);

    private async Task<string> AgentNameAsync(CancellationToken cancellationToken) =>
        _agentName ??= await service.AgentNameAsync(claim.OwnerUserId, Worktree.Branch.AgentId, cancellationToken);

    /// <summary>
    /// subagent create with isolation worktree: the snapshot of this run's worktree the member's branch starts at
    /// (docs/design/subagents.md#isolated-worktree-members). Refused in Plan mode (there is nothing to edit).
    /// </summary>
    internal async Task<CodingService.SubagentFork> ForkForSubagentAsync(Guid executionId, CancellationToken cancellationToken)
    {
        if (Worktree.ConversationId != claim.ConversationId)
            throw new InvalidOperationException("isolation worktree needs a worktree of your own; you share your parent's. Create a shared subagent. Nothing was created.");
        if (Mode == CodingMode.Plan)
            throw new InvalidOperationException("isolation worktree is refused in Plan mode (nothing may be edited); create a shared subagent, or switch to Build first. Nothing was created.");
        try
        {
            return await service.ForkForSubagentAsync(Worktree, claim.OwnerUserId, claim.Id,
                await service.Store.ToolRunSequenceAsync(claim.OwnerUserId, executionId, cancellationToken), cancellationToken);
        }
        catch (Exception failure) when (failure is GitOperationException or CodingConflictException or ProjectStorageOfflineException)
        {
            throw new InvalidOperationException("The isolated subagent's branch could not be forked; nothing was created. " + failure.Message, failure);
        }
    }

    /// <summary>Runs one git tool call; returns the model-facing JSON result and success.</summary>
    internal async Task<(string Content, bool Success)> ExecuteToolAsync(GitTools.Arguments arguments, Guid executionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var runSequence = arguments.Mutating ? await service.Store.ToolRunSequenceAsync(claim.OwnerUserId, executionId, cancellationToken) : null;
            var content = arguments.Tool switch
            {
                GitTools.InspectName => await InspectAsync(arguments, cancellationToken),
                GitTools.CheckpointName => await CheckpointAsync(arguments, runSequence, cancellationToken),
                _ => await SyncAsync(arguments, runSequence, cancellationToken)
            };
            if (arguments.Mutating) content = await AppendGuardAsync(content, cancellationToken);
            return (content, true);
        }
        catch (Exception failure) when (failure is GitOperationException or CodingConflictException or ArgumentException
                                            or KeyNotFoundException or ProjectStorageOfflineException)
        {
            return (ModelInputJson.Serialize(new { action = arguments.Action, error = failure.Message }), false);
        }
    }

    private async Task<string> InspectAsync(GitTools.Arguments arguments, CancellationToken cancellationToken)
    {
        var engine = service.Engine;
        var root = Worktree.Root;
        var branch = await service.Store.GetBranchAsync(claim.OwnerUserId, Worktree.ConversationId, cancellationToken) ?? Worktree.Branch;
        switch (arguments.Action)
        {
            case "status":
                {
                    var head = await engine.CurrentBranchAsync(root, cancellationToken);
                    var (ahead, behind) = await engine.AheadBehindAsync(root, $"refs/heads/{branch.BaseBranch}", cancellationToken);
                    var (entries, truncated) = await engine.StatusAsync(root, 200, cancellationToken);
                    var conflicts = branch.SyncOperation is null ? [] : await engine.ConflictedPathsAsync(root, cancellationToken);
                    var violations = await service.GuardAsync(Worktree, claim.Id, cancellationToken, source);
                    var latest = await service.Store.LatestCheckpointAsync(claim.OwnerUserId, branch.ConversationId, cancellationToken);
                    return ModelInputJson.Serialize(new
                    {
                        action = "status",
                        branch = branch.BranchName,
                        head = head is null ? "detached" : head["refs/heads/".Length..],
                        @base = branch.BaseBranch,
                        ahead,
                        behind,
                        mode = CodingModes.Name(Mode),
                        changed = entries.Select(entry => new { status = entry.Status, path = entry.Path }),
                        changed_truncated = truncated,
                        sync = branch.SyncOperation is null ? null : new { operation = branch.SyncOperation, conflicts },
                        latest_checkpoint = latest is null ? null : Summary(latest),
                        invariant_violations = violations.Count == 0 ? null : violations.Select(violation => new { violation.Code, violation.Message })
                    });
                }
            case "diff" when arguments.Ref is { } handle && handle != SubagentTools.ParentAddress:
                {
                    // An isolated subagent's work since its last merge here: what git_sync start source would bring.
                    var (memberDiff, memberFrom, memberBranch) = await service.MemberDiffAsync(Worktree, claim.ConversationId, handle,
                        RelativePaths(arguments.Paths), arguments.StatOnly, arguments.MaxBytes, cancellationToken);
                    return ModelInputJson.Serialize(new
                    {
                        action = "diff",
                        @ref = handle,
                        branch = memberBranch,
                        from = memberFrom,
                        files_changed = memberDiff.Stats.FilesChanged,
                        insertions = memberDiff.Stats.Insertions,
                        deletions = memberDiff.Stats.Deletions,
                        diff = memberDiff.Text,
                        truncated = memberDiff.Truncated
                    });
                }
            case "diff":
                {
                    var from = arguments.Against switch
                    {
                        "head" => await engine.HeadAsync(root, cancellationToken),
                        "checkpoint" => (await service.Store.GetCheckpointAsync(claim.OwnerUserId, branch.ConversationId, arguments.CheckpointId!.Value,
                                             cancellationToken) ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation."))
                            .CommitSha,
                        _ => await service.MergeBaseAsync(Worktree, cancellationToken)
                    };
                    var diff = await service.WorktreeDiffAsync(Worktree, from, RelativePaths(arguments.Paths), arguments.StatOnly,
                        arguments.MaxBytes, cancellationToken);
                    return ModelInputJson.Serialize(new
                    {
                        action = "diff",
                        against = arguments.Against,
                        from,
                        files_changed = diff.Stats.FilesChanged,
                        insertions = diff.Stats.Insertions,
                        deletions = diff.Stats.Deletions,
                        diff = diff.Text,
                        truncated = diff.Truncated,
                        omitted_untracked_files = diff.OmittedFiles.Count == 0 ? null : diff.OmittedFiles.Take(20)
                    });
                }
            case "history":
                {
                    var page = await service.Store.ListCheckpointsAsync(claim.OwnerUserId, branch.ConversationId, arguments.Limit + 1, null, cancellationToken);
                    return ModelInputJson.Serialize(new
                    {
                        action = "history",
                        checkpoints = page.Take(arguments.Limit).Select(Summary),
                        more = page.Count > arguments.Limit
                    });
                }
            default:
                {
                    string commit;
                    Guid? checkpointId = null;
                    if (arguments.CheckpointId is { } id)
                    {
                        var checkpoint = await service.Store.GetCheckpointAsync(claim.OwnerUserId, branch.ConversationId, id, cancellationToken)
                                         ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.");
                        commit = checkpoint.CommitSha;
                        checkpointId = id;
                    }
                    else
                        commit = await engine.ResolveAsync(root, arguments.Commit! + "^{commit}", cancellationToken)
                                 ?? throw new KeyNotFoundException($"Commit {arguments.Commit} was not found (or is ambiguous).");
                    var (text, cut) = await engine.ShowAsync(root, commit, arguments.StatOnly, arguments.MaxBytes, cancellationToken);
                    return ModelInputJson.Serialize(new { action = "show", checkpoint_id = checkpointId, commit, text, truncated = cut });
                }
        }
    }

    private async Task<string> CheckpointAsync(GitTools.Arguments arguments, int? runSequence, CancellationToken cancellationToken)
    {
        if (arguments.Action == "save")
        {
            var saved = await service.SaveMilestoneAsync(Worktree, claim.Id, runSequence, arguments.Message!,
                await AgentNameAsync(cancellationToken), cancellationToken);
            return saved is null
                ? ModelInputJson.Serialize(new { action = "save", status = "no_changes", note = CodingService.NothingToSave })
                : ModelInputJson.Serialize(new { action = "save", status = "saved", checkpoint = Summary(saved) });
        }
        CodingCheckpoint? checkpoint = null;
        if (arguments.CheckpointId is { } id)
            checkpoint = await service.Store.GetCheckpointAsync(claim.OwnerUserId, Worktree.ConversationId, id, cancellationToken)
                         ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.");
        var outcome = await service.RestoreAsync(Worktree, checkpoint, arguments.Paths, "files", "agent", cancellationToken);
        return ModelInputJson.Serialize(new
        {
            action = "restore",
            status = "restored",
            from = checkpoint is null ? "head" : (object)Summary(outcome.Checkpoint),
            restored_files = outcome.RestoredPaths,
            branch_reset_to = outcome.ResetTo,
            safety_ref = outcome.Rewind.SafetyRef + "/files",
            note = "Files that differed were restored; untracked large or ignored files were not touched."
        });
    }

    private async Task<string> SyncAsync(GitTools.Arguments arguments, int? runSequence, CancellationToken cancellationToken)
    {
        // source: an isolated subagent's handle (squash merge into this branch), or parent for an isolated subagent's own
        // source branch, which is also its base (plain git_sync).
        if (arguments.Source == SubagentTools.ParentAddress && !Worktree.Branch.IsMember)
            throw new ArgumentException("source parent is for an isolated subagent's own branch; this conversation has no parent branch. Name a subagent handle.");
        var outcome = arguments.Source is { } handle && handle != SubagentTools.ParentAddress
            ? arguments.Strategy == "merge"
                ? throw new ArgumentException("A merge from a subagent is always a squash; omit strategy.")
                : await service.SquashAsync(Worktree, claim.ConversationId, handle, claim.Id, runSequence,
                    await AgentNameAsync(cancellationToken), cancellationToken)
            : await service.SyncAsync(Worktree, arguments.Action, arguments.Strategy, claim.Id, runSequence,
                await AgentNameAsync(cancellationToken), cancellationToken);
        return ModelInputJson.Serialize(new
        {
            action = arguments.Action,
            status = outcome.Status,
            conflicts = outcome.Conflicts.Count == 0 ? null : outcome.Conflicts.Take(200),
            message = outcome.Message
        });
    }

    private IReadOnlyList<string>? RelativePaths(IReadOnlyList<string>? paths) => paths?.Select(path =>
        GitTools.RelativePath(path, Worktree.ServerPath)
        ?? throw new ArgumentException($"Path '{TextBounds.BoundDiagnostic(path, 200)}' is outside the worktree.")).ToArray();

    internal static object Summary(CodingCheckpoint checkpoint) => new
    {
        id = checkpoint.Id,
        sequence = checkpoint.Sequence,
        kind = CodingCheckpoint.KindName(checkpoint.Kind),
        label = checkpoint.Label,
        commit = checkpoint.CommitSha,
        run_id = checkpoint.RunId,
        created_at = checkpoint.CreatedAt,
        files_changed = checkpoint.FilesChanged,
        insertions = checkpoint.Insertions,
        deletions = checkpoint.Deletions,
        omitted_files = checkpoint.OmittedFiles.Count == 0 ? null : checkpoint.OmittedFiles,
        available = !checkpoint.RefDeleted
    };
}
