using System.Text;
using Npgsql;

/// <summary>The project/branch a coding conversation (or a subagent child of one) works in.</summary>
// Member: an isolated subagent's own worktree; its BaseBranch is its parent's branch (docs/design/subagents.md#isolated-worktree-members).
// Lead: the main agent, which works through subagents (CodingLead) unless the user wants none (SubagentNumber); false when its channel
// binding switches the subagent tool off.
// Ledger: that lead keeps a task ledger (TaskLedger).
internal sealed record CodingOverlayContext(string ProjectName, string BaseBranch, Guid CodingConversationId,
    bool Child, IReadOnlyList<LanguagePackNote>? LanguagePacks = null, bool HasUpstream = false, bool Member = false,
    bool Lead = false, bool Ledger = false, ChatOrigin? MovedFrom = null);

/// <summary>
/// Where a conversation worked before it moved into its project (<see cref="ProjectFromConversation"/>): the sandbox path of
/// the agent workspace, and its folder that became the project's root (null: the files kept their relative paths).
/// </summary>
internal sealed record ChatOrigin(string Workspace, string? Root);

/// <summary>An installed language pack that applies to the project, with its toolchain notes.</summary>
internal sealed record LanguagePackNote(string Language, string Notes);

/// <summary>
/// The coding-mode overlay (GAP-REPORT §3.1): one extra system-prompt block for coding
/// conversations, applied by <see cref="EffectiveSystemPrompt"/> at every prompt assembly, so the
/// continuation fingerprint (which hashes the assembled instruction) sees exactly the prompt the
/// model receives. The block names no mode: the mode reaches the model as a runtime frame at a
/// turn's input (D1.5), so switching Plan/Build changes neither the prompt nor the catalogue.
/// </summary>
internal static class CodingOverlay
{
    internal const string BlockOpen = "[Harness coding mode]";
    private const string BlockClose = "[/Harness coding mode]";

    /// <summary>
    /// The single system-prompt derivation: agent prompt, subagent block, voice channel block, multi-user channel
    /// block, coding block, MCP server instructions.
    /// </summary>
    // mcpInstructions is the run's framed MCP server instructions (McpRunCatalog), from its snapshot;
    // multiUserChannel is the run's multi-user channel decision (MultiUserChannel.LoadAsync).
    // delegates: a member whose depth allows it to create members (its member block says so).
    // subagents: the user's number that the context window began with (SubagentNumber.State.InPrompt).
    // chatLedger: an ordinary chat with the task ledger (TaskLedgerStore.FormOf); a lead's own paragraph follows from coding.
    internal static string EffectiveSystemPrompt(string agentPrompt, bool isSubagent, CodingOverlayContext? coding,
        string? mcpInstructions = null, bool multiUserChannel = false, bool delegates = false, bool voiceChannel = false,
        int subagents = SubagentNumber.Automatic, bool chatLedger = false)
    {
        var prompt = isSubagent ? agentPrompt + "\n\n" + SubagentTools.MemberSystemPrompt(delegates) : agentPrompt;
        prompt = voiceChannel ? prompt + "\n\n" + (multiUserChannel ? VoiceChannel.MultiUserPromptBlock : VoiceChannel.PromptBlock) : prompt;
        prompt = multiUserChannel ? prompt + "\n\n" + MultiUserChannel.PromptBlock : prompt;
        prompt = chatLedger && coding is null && !isSubagent ? prompt + "\n\n" + TaskLedgerTexts.ChatPrompt : prompt;
        prompt = coding is not null ? prompt + "\n\n" + Block(coding, subagents, multiUserChannel)
            : SubagentNumber.Sentence(subagents) is { } number ? prompt + "\n\n" + number : prompt;
        return mcpInstructions is null ? prompt : prompt + "\n\n" + mcpInstructions;
    }

    internal const int MaximumLanguageNotesCharacters = 6_000;

    internal static string Block(CodingOverlayContext coding, int subagents = SubagentNumber.Automatic, bool multiUserChannel = false)
    {
        var builder = new StringBuilder(BlockOpen).Append('\n');
        // Not the branch's name, which git_inspect status gives: everything after it would be read again by a conversation branched
        // from this one (ConversationBranchService), and by every new conversation of the project.
        builder.Append($"Project: {coding.ProjectName}. Your workspace root is ")
            .Append(coding.Child ? "your parent's" : "this conversation's own").Append(" git worktree, on a branch of its own based on ")
            .Append(coding.BaseBranch).Append(".\n");
        if (coding.Member)
        {
            // Overrides the subagent block's shared-workspace note, which is constant for every member (prompt caching).
            builder.Append("Unlike other subagents you do not share your parent's workspace: this worktree started as a snapshot of ")
                .Append("your parent's (its uncommitted files included), and your parent cannot see your changes until it merges ")
                .Append("this branch. Harness records a checkpoint after each tool group that changes files and commits your work ")
                .Append("to this branch when each activation ends. git_inspect shows status, diffs and history; git_checkpoint saves ")
                .Append("a named milestone or restores files; git_sync brings ").Append(coding.BaseBranch).Append(" (your parent's ")
                .Append("current branch) into this branch, so you can resolve conflicts here before your parent merges.\n");
            builder.Append("Stay on this branch: do not switch branches, change ").Append(coding.BaseBranch)
                .Append(" or other branches, or leave a rebase or merge in progress outside git_sync. Your parent reviews and merges ")
                .Append("this branch; never merge into its branch yourself. Say in your report what is ready to merge.\n");
        }
        else if (coding.Child)
            // A shared member: how changes reach the base branch (pull requests, the user's /pr) is the root's and the user's
            // concern, as for an isolated member; the member keeps the rule.
            builder.Append("Use git_inspect to see status, diffs and history; your parent owns checkpoints and syncing.\n")
                .Append("Stay on this branch: do not switch branches, rewrite or merge into ").Append(coding.BaseBranch)
                .Append(", or leave a rebase or merge in progress.\n");
        else
            builder.Append("Harness records a checkpoint after each tool group that changes files and commits your work to this branch ")
                .Append("at the end of every turn. git_inspect shows status, diffs and history; git_checkpoint saves a named milestone ")
                .Append("or restores files; git_sync brings ").Append(coding.BaseBranch).Append(" into this branch.\n")
                .Append("Stay on this branch: do not switch branches, rewrite ").Append(coding.BaseBranch)
                .Append(", or leave a rebase or merge in progress outside git_sync. Changes reach ")
                .Append(coding.BaseBranch)
                .Append(coding.HasUpstream
                    ? " only through a GitHub pull request from this branch, which the user opens or updates with /pr; never merge into it yourself.\n"
                    : " only through pull requests, which this local project does not have (it has no GitHub upstream); never merge into it yourself.\n");
        if (coding.Lead) builder.Append(subagents == 0 ? SubagentNumber.Sentence(0) + "\n" : CodingLead.Role(coding.Ledger, subagents));
        // Without subagents too: the tool is there. A channel for several people keeps the prompt it had.
        if (coding.Ledger && !multiUserChannel) builder.Append(TaskLedgerTexts.LeadPrompt);
        // Standing, not a notice at one turn's input: the earlier messages, or a summary of them, stay in the context.
        if (coding.MovedFrom is { } chat)
            builder.Append("This conversation began as a chat in the agent workspace ").Append(chat.Workspace)
                .Append(" and moved into this project with a copy of its files")
                .Append(chat.Root is null ? ", at the same relative paths" : $": the content of the workspace's {chat.Root}/ is this worktree's root")
                .Append(". Work on these copies, not on absolute paths from earlier messages. A file those messages name may not have been ")
                .Append("copied; if you need it, ask the user for it.\n");
        builder.Append("Plan and Build modes: you are in Build mode unless a Harness coding notice at a turn's input says Plan mode.\n");
        builder.Append("The Playwright tools run in the agent workspace; files they save are copied here under .playwright-cli/ (worktree_path in their result).\n");
        // Toolchain notes live here, not in a frame: they are standing instructions that change only
        // when a pack is installed or removed (or the project's pack selection changes), so the
        // prompt, and the continuation fingerprint, stay stable between those owner actions.
        if (coding.LanguagePacks is { Count: > 0 } packs)
        {
            builder.Append("Language packs here (file_edit/file_create report diagnostics; diagnostics and code_navigate query the language servers):\n");
            var budget = MaximumLanguageNotesCharacters;
            foreach (var pack in packs)
            {
                var line = pack.Notes.Length == 0 ? $"- {pack.Language}.\n" : $"- {pack.Language}: {pack.Notes}\n";
                if (line.Length > budget) break;
                budget -= line.Length;
                builder.Append(line);
            }
        }
        return builder.Append(BlockClose).ToString();
    }

    /// <summary>
    /// The overlay context of a conversation: itself when it codes in a project, or else the nearest
    /// coding conversation up its subagent parent chain (the worktree owner whose worktree a shared
    /// member works in, as <see cref="ExecutionRootResolver"/> resolves it). Null for ordinary conversations.
    /// </summary>
    // runId: the run whose prompt it is (its tool switches decide Lead), as for the run's tool catalogue; null: the latest run's.
    internal static async Task<CodingOverlayContext?> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid conversationId, Guid? runId, CancellationToken cancellationToken)
    {
        CodingOverlayContext? context;
        Guid project, owner;
        await using (var command = new NpgsqlCommand($"""
            WITH RECURSIVE {CodingStore.ParentChainSql("@conversation")}
            SELECT p.name, COALESCE(source.branch_name, p.default_branch), b.conversation_id, b.conversation_id <> @conversation,
                   p.id, EXISTS (SELECT 1 FROM project_upstreams u WHERE u.project_id = p.id), b.source_conversation_id IS NOT NULL,
                   b.owner_user_id, cc.moved_from_chat_at IS NOT NULL AND (b.conversation_id = @conversation OR EXISTS (
                       SELECT 1 FROM conversations self
                       WHERE self.id = @conversation AND (self.created_at IS NULL OR self.created_at < cc.moved_from_chat_at))),
                   cc.moved_root, b.agent_id
            FROM parent_chain chain
            JOIN project_branches b ON b.conversation_id = chain.conversation_id
            JOIN projects p ON p.id = b.project_id
            LEFT JOIN project_branches source ON source.conversation_id = b.source_conversation_id
            JOIN coding_conversations cc ON cc.conversation_id = b.conversation_id
            ORDER BY chain.depth
            LIMIT 1;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            context = new(reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.GetBoolean(3),
                HasUpstream: reader.GetBoolean(5), Member: reader.GetBoolean(6) && !reader.GetBoolean(3),
                // A member's transcript is its own: one created before the move worked in the agent workspace too. So did the
                // history of a branch of the moved conversation, which is created after the move.
                MovedFrom: !reader.GetBoolean(8) ? null
                    : new(ExecutionRootLayout.ExecPath(ExecutionRootLayout.AgentRelativePath(reader.GetGuid(10))),
                        reader.IsDBNull(9) ? null : reader.GetString(9)));
            (project, owner) = (reader.GetGuid(4), reader.GetGuid(7));
        }
        if (context is { Child: false, Member: false })
        {
            var (lead, ledger) = await CodingLead.ReadAsync(connection, transaction, owner, conversationId, runId, cancellationToken);
            context = context with { Lead = lead, Ledger = ledger };
        }
        // Installed packs the project's selection admits (all of them when it has none).
        await using var packs = new NpgsqlCommand("""
            SELECT i.active_language, i.active_notes FROM language_pack_installations i JOIN projects p ON p.id = @project
            WHERE i.active_version IS NOT NULL AND (p.language_packs IS NULL OR i.pack_id = ANY(p.language_packs))
            ORDER BY i.pack_id;
            """, connection, transaction);
        packs.Parameters.AddWithValue("project", project);
        var notes = new List<LanguagePackNote>();
        await using (var reader = await packs.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) notes.Add(new(reader.GetString(0), reader.GetString(1)));
        return notes.Count == 0 ? context : context with { LanguagePacks = notes };
    }

    // Mode frames ----------------------------------------------------------------------------------

    internal const string PlanDirectory = ".harness/plans";

    internal static string PlanPath(Guid codingConversationId) => $"{PlanDirectory}/{codingConversationId:D}.md";

    internal sealed record FileRewindNote(Guid Id, int Sequence, string Kind, DateTime CreatedAt, int RestoredPaths);

    /// <summary>
    /// A checkpoint the user made outside any run, not yet noted: their own "Sync with base" (kind sync, label
    /// "Synced with BASE") or "Save milestone" (kind milestone, the label they typed, the files it committed).
    /// </summary>
    internal sealed record UserCheckpointNote(Guid Id, int Sequence, string Kind, string? Label, string CommitSha, DateTime CreatedAt,
        int FilesChanged);

    /// <summary>Where a forked conversation's branch started: the source conversation and its checkpoint.</summary>
    internal sealed record ForkNote(string? SourceTitle, int Sequence, string Kind, string? Label, string CommitSha);

    /// <summary>A branched conversation's own worktree, at its first own turn: the history it goes on from names the original's.</summary>
    /// <param name="Root">The worktree as commands see it.</param>
    /// <param name="Exact">The files are those of the branch point; otherwise the person went on without some.</param>
    /// <param name="Plan">The plan file that the original's plan is in.</param>
    internal sealed record BranchNote(string Root, string Branch, bool Exact, string? Plan);

    /// <summary>
    /// The coding notice due at a turn's input, or null: a mode notice when the mode differs from
    /// the last notice in this context window (no notice means Build), so Plan mode is announced
    /// again after every compaction; a note for each files-only user rewind and each sync or milestone the user made
    /// outside a turn that is not yet noted (oldest first: a sync moves files and commit IDs underneath the earlier
    /// messages, a milestone commits what was uncommitted and moves no file); and, once,
    /// where a forked conversation started (its files come from another conversation's checkpoint
    /// while its transcript starts empty), or that a branched one has a worktree of its own (<see cref="BranchNote"/>). A subagent
    /// member (member) has no ask_user: its Plan-mode notice tells it to
    /// report the plan to its parent, the user's liaison; the root's text is unchanged. A shared member (shared: it works
    /// in its parent's worktree) is told the plan file is its parent's and is not told of git tools it lacks. With
    /// <paramref name="devices"/>, a run that can reach a device is told what Plan mode allows there.
    /// </summary>
    internal static string? FrameContent(CodingMode mode, string? lastNoticedMode, Guid codingConversationId,
        IReadOnlyList<FileRewindNote> rewinds, ForkNote? fork = null, bool member = false,
        IReadOnlyList<UserCheckpointNote>? checkpoints = null, bool shared = false, bool devices = false, BranchNote? branched = null)
    {
        checkpoints ??= [];
        var current = CodingModes.Name(mode);
        var modeDue = current != (lastNoticedMode ?? "build");
        if (!modeDue && rewinds.Count == 0 && checkpoints.Count == 0 && fork is null && branched is null) return null;
        var builder = new StringBuilder();
        if (modeDue && mode == CodingMode.Plan)
        {
            builder.Append("[Harness coding notice: Plan mode]\n")
                .Append("This conversation is in Plan mode: investigate and plan, but do not change the project. ")
                .Append("file_edit and file_create work only under ").Append(PlanDirectory).Append('/');
            // A shared member works in its parent's worktree: the plan file there is its parent's, and it has git_inspect
            // only. An isolated member has its own worktree, plan file and git tools, as the root does.
            if (shared)
                builder.Append("; ").Append(PlanPath(codingConversationId)).Append(" is your parent's plan (change it only if your ")
                    .Append("task says so). exec runs with the worktree read-only (only .harness/plans, .home and .tmp are writable). ")
                    .Append("Put your findings in your report or tell your parent (team send to: parent); only the user switches to ")
                    .Append("Build mode.\n");
            else
                builder.Append("; write the plan to ").Append(PlanPath(codingConversationId))
                    .Append(". git_checkpoint and git_sync are refused. exec runs with the worktree ")
                    .Append("read-only (only .harness/plans, .home and .tmp are writable). ")
                    .Append(member
                        ? "When the plan is ready, tell your parent (team send to: parent, or your report); only the user switches to Build mode.\n"
                        : "When the plan is ready, call ask_user with intent request_build_mode to ask the user to switch to Build mode (they " +
                            "get a Switch to Build control; the Plan/Build toggle and /build also switch).\n");
            if (devices)
                builder.Append("On a device, ").Append(PlanModeToolPolicy.OnDevice)
                    .Append("; commands, file changes, and mouse and keyboard input there are refused.\n");
        }
        else if (modeDue)
            builder.Append("[Harness coding notice: Build mode]\n")
                // A member sharing its parent's worktree has git_inspect only; the notice names no tool it may lack.
                .Append("This conversation is now in Build mode: you may change files")
                .Append(member ? " and run commands with write access" : ", run commands with write access and use git_checkpoint and git_sync")
                .Append(". A plan written in Plan mode is at ").Append(PlanPath(codingConversationId))
                .Append(".\n");
        if (fork is not null)
        {
            if (builder.Length == 0) builder.Append("[Harness coding notice]\n");
            builder.Append("This conversation was forked from ")
                .Append(fork.SourceTitle is null ? "a conversation that no longer exists"
                    : $"the conversation \"{TextBounds.BoundDiagnostic(fork.SourceTitle, MaximumForkTitleLength)}\"")
                .Append(" at its checkpoint ").Append(fork.Sequence).Append(" (").Append(fork.Kind)
                .Append(fork.Label is null ? "" : ": " + fork.Label).Append(", commit ").Append(fork.CommitSha[..12])
                .Append("). This branch and its files start from that checkpoint, but that conversation's messages are not part of ")
                .Append("this transcript; use git_inspect (history, diff) to see what the branch already contains.\n");
        }
        if (branched is not null)
        {
            if (builder.Length == 0) builder.Append("[Harness coding notice]\n");
            builder.Append("This branched conversation has a git worktree of its own, ").Append(branched.Root).Append(", on branch ")
                .Append(branched.Branch).Append(branched.Exact
                    ? ", with the files as they were at this point. "
                    : ". Not all files are as they were at this point: read them again before relying on what earlier messages say about them. ")
                .Append("Absolute paths, branch names and running processes in earlier messages are the original's; use the same relative paths here. ")
                .Append("Files that git ignores (installed dependencies, build output, local settings) were not copied.")
                .Append(branched.Plan is null ? "" : $" The plan so far is at {branched.Plan}.").Append('\n');
        }
        static string At(DateTime time) => time.ToString("u", System.Globalization.CultureInfo.InvariantCulture);
        var events = rewinds.Select(rewind => (rewind.CreatedAt,
                Text: $"The user restored this conversation's files to checkpoint {rewind.Sequence} ({rewind.Kind}, {At(rewind.CreatedAt)}): " +
                    $"{rewind.RestoredPaths} file(s) changed underneath the earlier messages. Re-read files " +
                    "before relying on what earlier messages say about them.\n"))
            .Concat(checkpoints.Select(point => (point.CreatedAt, Text: point.Kind == "sync"
                // The label of a sync is "Synced with BASE" (CodingService.SyncAsync).
                ? $"The user synced this branch outside a turn (checkpoint {point.Sequence}, {point.Label ?? "sync"}, {At(point.CreatedAt)}): it was " +
                    "rebased onto its base branch, so files changed underneath the earlier messages and this branch's own commits have " +
                    "new IDs. Re-read files before relying on what earlier messages say about them.\n"
                : $"The user saved a milestone outside a turn (checkpoint {point.Sequence}" +
                    (point.Label is null ? "" : $", \"{point.Label}\"") + $", commit {point.CommitSha[..12]}, {At(point.CreatedAt)}): " +
                    $"the {point.FilesChanged} file(s) that were uncommitted are committed on this branch. No file content changed.\n")))
            .OrderBy(note => note.CreatedAt);
        foreach (var note in events)
        {
            if (builder.Length == 0) builder.Append("[Harness coding notice]\n");
            builder.Append(note.Text);
        }
        builder.Append("[/Harness coding notice]");
        var content = builder.ToString();
        return Encoding.UTF8.GetByteCount(content) <= CodingSchema.MaximumFrameContentBytes
            ? content
            : throw new InvalidOperationException("Coding notice exceeded its persisted frame bound.");
    }

    private const int MaximumForkTitleLength = 200;

    /// <summary>The fork note of a forked coding conversation that has not been delivered yet, or null.</summary>
    internal static async Task<ForkNote?> PendingForkNoteAsync(string connectionString, Guid ownerUserId, Guid codingConversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT source.title, k.sequence, k.kind, k.label, k.commit_sha
            FROM coding_conversations cc
            JOIN project_branches b ON b.conversation_id = cc.conversation_id
            JOIN coding_checkpoints k ON k.id = b.forked_from_checkpoint_id
            LEFT JOIN conversations source ON source.id = k.conversation_id AND source.owner_user_id = b.owner_user_id
            WHERE cc.conversation_id = @conversation AND cc.owner_user_id = @owner AND cc.fork_noted_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("conversation", codingConversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4))
            : null;
    }

    internal static async Task<IReadOnlyList<FileRewindNote>> PendingRewindNotesAsync(string connectionString, Guid ownerUserId,
        Guid codingConversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT w.id, k.sequence, k.kind, w.created_at, w.restored_paths
            FROM coding_rewinds w JOIN coding_checkpoints k ON k.id = w.checkpoint_id
            WHERE w.conversation_id = @conversation AND w.scope = 'files' AND w.origin = 'user' AND w.noted_at IS NULL
              AND w.state IN ('restored', 'superseded')
            ORDER BY w.created_at LIMIT 5;
            """, connection);
        command.Parameters.AddWithValue("conversation", codingConversationId);
        var notes = new List<FileRewindNote>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            notes.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetDateTime(3), reader.GetInt32(4)));
        return notes;
    }

    internal static async Task<IReadOnlyList<UserCheckpointNote>> PendingUserCheckpointNotesAsync(string connectionString, Guid ownerUserId,
        Guid codingConversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT k.id, k.sequence, k.kind, k.label, k.commit_sha, k.created_at, k.files_changed
            FROM coding_checkpoints k
            WHERE k.conversation_id = @conversation AND k.run_id IS NULL AND k.kind IN ('sync', 'milestone') AND k.noted_at IS NULL
            ORDER BY k.sequence LIMIT 5;
            """, connection);
        command.Parameters.AddWithValue("conversation", codingConversationId);
        var notes = new List<UserCheckpointNote>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            notes.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetDateTime(5), reader.GetInt32(6)));
        return notes;
    }

    /// <summary>
    /// Records the notice at the run's durable input and marks its rewind and user-checkpoint notes (and the fork note,
    /// when <paramref name="forkNoted"/>) delivered, in one statement under the run's execution
    /// authority. False when the run lost authority (nothing is then sent).
    /// </summary>
    internal static async Task<bool> RecordFrameAsync(string connectionString, RunWorker.RunClaim claim, Guid scopeId,
        string windowKey, Guid anchorMessageId, CodingMode mode, string content, IReadOnlyList<Guid> notedRewinds,
        bool forkNoted, CancellationToken cancellationToken, IReadOnlyList<Guid>? notedCheckpoints = null)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH authority AS MATERIALIZED (
                SELECT run.id FROM runs run
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), anchor AS MATERIALIZED (
                SELECT m.id FROM messages m JOIN authority ON authority.id=m.run_id
                WHERE m.id=@anchor AND m.run_sequence=0 AND m.role='user' AND m.execution_scope_id=@scope
            ), retired AS (
                DELETE FROM coding_frames f USING anchor WHERE {RuntimeStatusFrames.RetiredSql}
            ), recorded AS (
                INSERT INTO coding_frames(scope_id,window_key,anchor_message_id,run_id,mode,content)
                SELECT @scope,@window,anchor.id,@run,@mode,@content FROM anchor
                ON CONFLICT (scope_id,window_key,anchor_message_id) DO UPDATE
                    SET mode=EXCLUDED.mode,content=EXCLUDED.content
                RETURNING 1
            ), noted AS (
                UPDATE coding_rewinds SET noted_at=clock_timestamp()
                WHERE id=ANY(@rewinds) AND noted_at IS NULL AND EXISTS(SELECT 1 FROM recorded)
            ), checkpoints_noted AS (
                UPDATE coding_checkpoints SET noted_at=clock_timestamp()
                WHERE id=ANY(@checkpoints) AND noted_at IS NULL AND EXISTS(SELECT 1 FROM recorded)
            ), fork_noted AS (
                UPDATE coding_conversations SET fork_noted_at=clock_timestamp()
                WHERE conversation_id=@conversation AND @fork AND fork_noted_at IS NULL AND EXISTS(SELECT 1 FROM recorded)
            )
            SELECT EXISTS(SELECT 1 FROM authority),EXISTS(SELECT 1 FROM recorded);
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("anchor", anchorMessageId);
        command.Parameters.AddWithValue("mode", CodingModes.Name(mode));
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("rewinds", notedRewinds.ToArray());
        command.Parameters.AddWithValue("checkpoints", (notedCheckpoints ?? []).ToArray());
        command.Parameters.AddWithValue("fork", forkNoted);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Coding notice recording returned no result.");
        if (reader.GetBoolean(0) && !reader.GetBoolean(1))
            throw new InvalidOperationException("Coding notice anchor was not the run's durable input.");
        return reader.GetBoolean(1);
    }
}

/// <summary>
/// Plan mode at tool dispatch (D1.5), one policy of the dispatch chain: the catalogue stays
/// identical and mutating tools return a refused receipt naming the mode and how to proceed.
/// <c>file_edit</c>/<c>file_create</c> stay usable for the plan directory. <c>exec</c>,
/// <c>exec_interactive</c> and background jobs are not refused: they run under the plan sandbox
/// descriptor (read-only worktree). A device has no such sandbox, so there only the tools that read and nothing else
/// run (<see cref="ReadsOnDevice"/>); a shell command on one cannot be held to reading. The subject's mode is the run's
/// root mode, which cannot change while the run is active.
/// </summary>
internal sealed class PlanModeToolPolicy : IToolCallPolicy
{
    internal const string PolicyName = "plan_mode";

    // An allow-list: a new device tool is refused until it is named here.
    private static readonly IReadOnlySet<string> ReadsOnDevice = new HashSet<string>(StringComparer.Ordinal)
    {
        FileTools.ReadName, FileTools.ListName, FileTools.SearchName, NodeTools.DesktopViewName, NodeTools.DesktopRecordName
    };

    /// <summary>What Plan mode allows on a device, for the notice and the refusals.</summary>
    internal const string OnDevice = "file_read, file_list, file_search, desktop_view and desktop_record work, and node_copy from it into " +
        CodingOverlay.PlanDirectory + "/";

    public string Name => PolicyName;

    public ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken) => ValueTask.FromResult(Evaluate(subject, operation));

    internal static ToolPolicyDecision Evaluate(ToolPolicySubject subject, ToolPolicyOperation operation)
    {
        if (subject.Mode != CodingMode.Plan) return ToolPolicyDecision.Allowed;
        // A device call names its device; exec_status, exec_cancel and exec_history do not and keep working.
        if (operation.Device is not null || NodeTools.DeviceOnly.Contains(operation.ToolName))
        {
            if (ReadsOnDevice.Contains(operation.ToolName)) return ToolPolicyDecision.Allowed;
            // A copy's Harness side is its only path here, so one onto a device or between two devices has none it writes.
            if (operation.ToolName == NodeTools.CopyName && operation.Paths.Count > 0
                && operation.Paths.All(path => path.Access != PathAccess.Read && IsPlanPath(path.Path, subject.WorkspaceRoot)))
                return ToolPolicyDecision.Allowed;
            var why = operation.ToolName switch
            {
                ExecTool.Name or ExecInteractiveTool.Name => ", and a shell command on a device cannot be held to reading only",
                NodeTools.CopyName => $", which changes nothing on a device, and in the worktree only what is under {CodingOverlay.PlanDirectory}/",
                _ => ", which changes nothing on a device"
            };
            var refused = $"{operation.ToolName} was not run: this conversation is in Plan mode{why}. On a device, {OnDevice}. " +
                $"Continue planning with those, or {AskForBuild(subject)}.";
            return new(new(PolicyName, refused, ModelInputJson.Serialize(new { status = "refused", error = refused, policy = PolicyName, mode = "plan" })));
        }
        if (operation.RemoteEffect)
        {
            var refused = $"{operation.ToolName} was not run: this conversation is in Plan mode, which does not run commands on other systems. " +
                $"ssh action list still works. Continue planning, or {AskForBuild(subject)}.";
            return new(new(PolicyName, refused, ModelInputJson.Serialize(new { status = "refused", error = refused, policy = PolicyName, mode = "plan" })));
        }
        var plan = CodingOverlay.PlanPath(PlanConversation(subject.WorkspaceRoot));
        // A remote tool's effects are unknown unless its owner marked it read-only in Settings.
        if (operation.Mcp is { ReadOnly: false } mcp)
        {
            var refusal = $"{operation.ToolName} was not run: this conversation is in Plan mode, which allows only MCP tools marked read-only, " +
                $"and '{mcp.ToolName}' on MCP server '{mcp.ServerName}' is not. Continue planning with read-only tools, or " +
                $"{AskForBuild(subject)} or to mark the tool read-only in Settings → MCP servers.";
            return new(new(PolicyName, refusal, ModelInputJson.Serialize(new { status = "refused", error = refusal, policy = PolicyName, mode = "plan" })));
        }
        string? error = operation.ToolName switch
        {
            FileTools.EditName or FileTools.CreateName
                when operation.Paths.Count > 0 && operation.Paths.All(path => IsPlanPath(path.Path, subject.WorkspaceRoot)) => null,
            FileTools.EditName or FileTools.CreateName =>
                $"{operation.ToolName} was not run: this conversation is in Plan mode, where files change only under {CodingOverlay.PlanDirectory}/. " +
                $"Write the plan to {plan}, then {AskForBuild(subject)} to make this change.",
            GitTools.CheckpointName or GitTools.SyncName =>
                $"{operation.ToolName} was not run: this conversation is in Plan mode, which does not change the branch or files. " +
                (subject.Member ? "Ask your parent (team send to: parent) to have the user switch to Build mode first"
                    : "Ask the user to switch to Build mode first (ask_user with intent request_build_mode)") + "; git_inspect still works.",
            _ => null
        };
        return error is null
            ? ToolPolicyDecision.Allowed
            : new(new(PolicyName, error, ModelInputJson.Serialize(new { status = "refused", error, policy = PolicyName, mode = "plan" })));
    }

    // How the refused agent gets Build mode: the root asks the user; a member, which has no ask_user, asks its parent.
    private static string AskForBuild(ToolPolicySubject subject) => subject.Member
        ? "ask your parent (team send to: parent) to have the user switch to Build mode"
        : "ask the user to switch to Build mode (ask_user with intent request_build_mode)";

    // The worktree directory is named by its coding conversation (a subagent child shares it).
    private static Guid PlanConversation(string root) =>
        Guid.TryParseExact(Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), "D", out var id) ? id : Guid.Empty;

    // Lexical: the file tools apply their own confinement (no links, beneath the root) when writing.
    internal static bool IsPlanPath(string path, string root)
    {
        var relative = GitTools.RelativePath(path, root);
        if (relative is null) return false;
        var segments = relative.Split('/');
        return segments.Length >= 3 && segments[0] == ".harness" && segments[1] == "plans";
    }
}
