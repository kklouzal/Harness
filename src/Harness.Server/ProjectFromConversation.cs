using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// A coding project from one conversation of a chat agent (docs/coding.md "From one conversation"). The agent's
/// conversations share one workspace, so the user confirms which of its files belong to the conversation
/// (<see cref="SourcesAsync"/> proposes them from its tool calls); those are copied into the project's first commit and
/// the workspace keeps its own. The conversation itself moves: it keeps its ID and transcript and becomes the project's
/// first coding conversation (<see cref="MoveAsync"/>, in the transaction that makes the project ready, so there is never
/// a project without it or a half-moved conversation). Its attachments and command logs, which Harness finds through the
/// conversation's root, follow into the worktree when that is created (<see cref="CarryFilesAsync"/>).
/// </summary>
internal static partial class ProjectFromConversation
{
    /// <summary>
    /// Schema 61. When a chat moved into its project; the workspace folder that became the project's root (null: the files
    /// kept their relative paths); and when the attachments and logs it had in the agent workspace were in its worktree.
    /// </summary>
    internal const string SchemaSql = """
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS moved_from_chat_at timestamptz;
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS moved_root text;
        ALTER TABLE coding_conversations ADD COLUMN IF NOT EXISTS chat_files_carried_at timestamptz;
        """;

    // How much of the history is read for the proposal, newest first: a conversation beyond it is long, and its files
    // are named again and again.
    private const int MaximumExecutions = 20_000;
    internal const int MaximumEntries = 400;

    internal sealed record Conversation(Guid Id, Guid AgentId, string Title, Guid? LatestRunId);

    /// <summary>
    /// One file or folder of the agent workspace. <c>ChangedFiles</c>: files under it that this conversation (or a subagent
    /// of it) changed with its file tools; <c>Mentioned</c>: its commands or file reads name it; <c>OtherConversations</c>:
    /// how many other chats of the agent (each with its subagents) changed files under it; <c>Suggested</c>: proposed for the
    /// project.
    /// </summary>
    internal sealed record Source(string Path, string Kind, int ChangedFiles, bool Mentioned, int OtherConversations, bool Suggested);

    /// <summary><c>Refusal</c>: why the conversation cannot move now, or null. <c>Truncated</c>: entries were left out.</summary>
    internal sealed record Sources(Guid ConversationId, Guid AgentId, string Title, string? Refusal, IReadOnlyList<Source> Entries, bool Truncated);

    // Admission ------------------------------------------------------------------------------------

    /// <summary>The conversation and why it cannot move now (null when it can); null when it is not the owner's.</summary>
    private static async Task<(Conversation Conversation, string? Refusal)?> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT c.agent_id, c.title,
                (SELECT r.id FROM runs r WHERE r.conversation_id = c.id ORDER BY r.created_at DESC, r.id DESC LIMIT 1),
                EXISTS(SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id = c.id),
                EXISTS(SELECT 1 FROM team_members m WHERE m.conversation_id = c.id),
                EXISTS(SELECT 1 FROM cron_jobs j WHERE j.conversation_id = c.id),
                EXISTS(SELECT 1 FROM channel_bindings b WHERE b.conversation_id = c.id)
                    OR EXISTS(SELECT 1 FROM channel_binding_subconversations sc WHERE sc.conversation_id = c.id),
                EXISTS(SELECT 1 FROM esphome_voice_devices d WHERE d.conversation_id = c.id),
                ({CodingStore.ActiveWorkSql("c.id")})
            FROM conversations c WHERE c.id = @conversation AND c.owner_user_id = @owner;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var refusal = reader.GetBoolean(3) ? "This conversation already belongs to a coding project."
            : reader.GetBoolean(4) ? "A subagent's conversation moves with the conversation that created it. Choose that one."
            : reader.GetBoolean(5) ? "This conversation belongs to a scheduled job, which runs in the agent workspace. It cannot move to a project."
            : reader.GetBoolean(6) ? "A channel is connected to this conversation. Start a new conversation in the channel (/new) or remove the channel binding first."
            // A satellite only ever talks to an ordinary private chat (EsphomeVoiceStore).
            : reader.GetBoolean(7) ? "A voice satellite talks to this conversation. Choose another conversation for it under Devices → Voice first."
            : reader.GetBoolean(8) ? "This conversation is still working: it has an active or queued turn, a running background command or an unsettled subagent. Stop them (/stop all) or wait, then try again."
            : null;
        return (new(conversationId, reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)), refusal);
    }

    /// <summary>The conversation when it can move now; otherwise throws the reason, before anything is created.</summary>
    internal static async Task<Conversation> RequireMovableAsync(CodingStore store, Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken);
        var (conversation, refusal) = await ReadAsync(ownerDb.Connection, null, ownerUserId, conversationId, cancellationToken)
            ?? throw new KeyNotFoundException("The conversation was not found.");
        return refusal is null ? conversation : throw new CodingConflictException(refusal);
    }

    /// <summary>
    /// Makes the conversation a coding conversation of the project the transaction has just made ready. Under the locks of
    /// its deletion (channel bindings, then its row, which a turn's admission takes) everything
    /// <see cref="RequireMovableAsync"/> judged is judged again, and a turn since then refuses the move: the files were
    /// copied while it may have changed them. <paramref name="root"/>: the workspace folder whose content became the
    /// project's root, or null when the files kept their relative paths.
    /// </summary>
    internal static async Task MoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId, Guid projectId,
        Conversation conversation, string? root, CancellationToken cancellationToken)
    {
        await using (var locks = new NpgsqlCommand("""
            SELECT 1 FROM channel_bindings b WHERE b.owner_user_id = @owner AND (b.conversation_id = @conversation
                OR EXISTS(SELECT 1 FROM channel_binding_subconversations sc WHERE sc.binding_id = b.id AND sc.conversation_id = @conversation))
            FOR UPDATE OF b;
            SELECT 1 FROM conversations WHERE id = @conversation AND owner_user_id = @owner FOR UPDATE;
            """, connection, transaction))
        {
            locks.Parameters.AddWithValue("owner", ownerUserId);
            locks.Parameters.AddWithValue("conversation", conversation.Id);
            await locks.ExecuteNonQueryAsync(cancellationToken);
        }
        var (current, refusal) = await ReadAsync(connection, transaction, ownerUserId, conversation.Id, cancellationToken)
            ?? throw new KeyNotFoundException("The conversation was deleted while its files were copied; no project was created.");
        if (refusal is not null) throw new CodingConflictException(refusal);
        if (current.AgentId != conversation.AgentId || current.LatestRunId != conversation.LatestRunId)
            throw new CodingConflictException("The conversation had a new turn while its files were copied, so no project was created. Try again.");
        if (!await CodingStore.TryInsertCodingRowsAsync(connection, transaction, ownerUserId, projectId, conversation.Id,
                conversation.AgentId, current.Title, null, null, cancellationToken))
            throw new InvalidOperationException("The new project is not ready for its conversation.");
        await using var command = new NpgsqlCommand("""
            UPDATE coding_conversations SET moved_from_chat_at = clock_timestamp(), moved_root = @root WHERE conversation_id = @conversation;
            -- Open pages list a conversation by its mode, which no column of its own row tells (ConversationDirectory).
            SELECT pg_notify('harness_conversation_directory', json_build_object(
                'owner', @owner, 'agent', @agent, 'conversation', @conversation, 'change', 'changed')::text);
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.Add(new NpgsqlParameter("root", NpgsqlDbType.Text) { Value = (object?)root ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Which files belong to it ----------------------------------------------------------------------

    /// <summary>
    /// The files and folders at the root of the agent workspace, those the conversation worked on proposed. A folder where
    /// all of this conversation's changes lie in one subfolder beside another conversation's (<c>projects/site</c>) is
    /// listed twice: the subfolder, proposed, and the folder itself.
    /// </summary>
    internal static async Task<Sources?> SourcesAsync(CodingStore store, WorkspaceSettings workspaces, Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await store.ScopeAsync(ownerUserId, cancellationToken);
        if (await ReadAsync(ownerDb.Connection, null, ownerUserId, conversationId, cancellationToken) is not var (conversation, refusal))
            return null;
        WorkspaceFileSystem.DirectoryHandle workspace;
        try
        {
            workspace = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                [ExecutionRootLayout.AgentRelativePath(conversation.AgentId)]);
        }
        // An agent that never ran a tool has no workspace: there is nothing to choose, and the conversation can still move.
        catch (IOException failure) when (WorkspaceFileSystem.IsMissingPath(failure))
        {
            return new(conversation.Id, conversation.AgentId, conversation.Title, refusal, [], false);
        }
        using (workspace)
        {
            // A name the request's path rules would change (a space at its end, a backslash) could be listed but never chosen.
            var names = workspace.EnumerateEntryNames().Where(name => !ProjectImport.IsRuntimeRootEntry(name) && ProjectImport.NormalizeSourcePath(name) == name)
                .ToDictionary(name => name, name => workspace.Inspect(name).Kind, StringComparer.Ordinal);
            var evidence = await EvidenceAsync(ownerDb.Connection, ownerUserId, conversation, names.Keys.ToHashSet(StringComparer.Ordinal),
                cancellationToken);
            var entries = Propose(names, evidence, path => IsDirectory(workspace, path));
            return new(conversation.Id, conversation.AgentId, conversation.Title, refusal,
                entries.Take(MaximumEntries).ToArray(), entries.Count > MaximumEntries);
        }
    }

    /// <summary>What the tool calls say: paths this conversation changed, root entries it named, and paths others changed.</summary>
    internal sealed record Evidence(IReadOnlySet<string> Changed, IReadOnlySet<string> Mentioned, IReadOnlyList<(Guid Conversation, string Path)> Others);

    internal static IReadOnlyList<Source> Propose(IReadOnlyDictionary<string, WorkspaceFileSystem.EntryKind> names, Evidence evidence,
        Func<string, bool> isDirectory)
    {
        // By root entry, so each entry looks only at the paths below it: a root can hold as many entries as the calls name paths.
        var changedBelow = evidence.Changed.ToLookup(RootEntry, StringComparer.Ordinal);
        var othersBelow = evidence.Others.ToLookup(other => RootEntry(other.Path), StringComparer.Ordinal);
        var entries = new List<Source>();
        foreach (var (name, kind) in names)
        {
            var directory = kind == WorkspaceFileSystem.EntryKind.Directory;
            if (!directory && kind is not (WorkspaceFileSystem.EntryKind.RegularFile or WorkspaceFileSystem.EntryKind.SymbolicLink)) continue;
            var path = name;
            while (directory && OnlySubfolder(path) is { } child && othersBelow[name].Any(other => Under(other.Path, path) && !Under(other.Path, child))
                   && isDirectory(child))
                path = child;
            entries.Add(Entry(path, directory, evidence.Mentioned.Contains(name)));
            if (path != name) entries.Add(Entry(name, true, false) with { ChangedFiles = 0, Suggested = false });
        }
        return entries.OrderByDescending(entry => entry.Suggested).ThenBy(entry => entry.Kind == "file")
            .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Path, StringComparer.Ordinal).ToArray();

        // The one subfolder of path that holds every file this conversation changed under it, or null.
        string? OnlySubfolder(string path)
        {
            string? only = null;
            foreach (var changed in changedBelow[RootEntry(path)].Where(changed => Under(changed, path)))
            {
                var end = changed.IndexOf('/', Math.Min(path.Length + 1, changed.Length));
                if (end < 0 || only is not null && changed[..end] != only) return null;
                only = changed[..end];
            }
            return only;
        }

        Source Entry(string path, bool directory, bool mentioned)
        {
            var changed = changedBelow[RootEntry(path)].Count(file => Under(file, path));
            var others = othersBelow[RootEntry(path)].Where(other => Under(other.Path, path)).Select(other => other.Conversation).Distinct().Count();
            // Looking into what another conversation makes is no sign that it belongs here; changing it is. Nor is naming the
            // root's .gitignore, which Harness writes into every agent workspace (OwnerWorkspace.EnsureAgentWorkspace): in a
            // project it would keep the project's own .harness/ out of git.
            return new(path, directory ? "directory" : "file", changed, mentioned, others,
                changed > 0 || mentioned && others == 0 && path != ".gitignore");
        }
    }

    private static string RootEntry(string path) => path.IndexOf('/') is > 0 and var end ? path[..end] : path;

    private static bool Under(string path, string folder) =>
        path.StartsWith(folder, StringComparison.Ordinal) && (path.Length == folder.Length || path[folder.Length] == '/');

    private static bool IsDirectory(WorkspaceFileSystem.DirectoryHandle workspace, string path)
    {
        var (current, owned) = (workspace, new List<WorkspaceFileSystem.DirectoryHandle>());
        try
        {
            foreach (var segment in path.Split('/')) owned.Add(current = current.OpenExistingDirectory(segment));
            return true;
        }
        catch (IOException) { return false; }
        finally { foreach (var handle in owned) handle.Dispose(); }
    }

    private static async Task<Evidence> EvidenceAsync(NpgsqlConnection connection, Guid ownerUserId, Conversation conversation,
        IReadOnlySet<string> names, CancellationToken cancellationToken)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var mentioned = new HashSet<string>(StringComparer.Ordinal);
        var others = new List<(Guid, string)>();
        var root = ExecutionRootLayout.ExecPath(ExecutionRootLayout.AgentRelativePath(conversation.AgentId));
        // A subagent's calls count as its team's root conversation's. Calls made in a project's worktree name paths of that
        // worktree, not of this workspace; those a chat made here before it moved into its project still count.
        // A call that ran on a device, which its node argument or else its run names (NodeResolver), worked on that device's files.
        // Only the path argument leaves the database: file_create's arguments hold the whole file. Quotes inside a JSON
        // string are escaped, so the patterns match a key, never file content.
        await using var command = new NpgsqlCommand("""
            WITH calls AS NOT MATERIALIZED (
                SELECT COALESCE(m.team_conversation_id, t.conversation_id) AS conversation, t.provider_tool_name AS tool, t.command,
                    t.provider_arguments_json AS arguments, t.started_at
                FROM tool_executions t JOIN runs r ON r.id = t.run_id LEFT JOIN team_members m ON m.conversation_id = t.conversation_id
                WHERE t.owner_user_id = @owner AND t.agent_id = @agent AND t.status = 'succeeded'
                  AND t.provider_tool_name IN ('exec', 'file_edit', 'file_create', 'file_read', 'file_search', 'file_list', 'media_view', 'attach_file')
                  AND COALESCE(lower(substring(t.provider_arguments_json from '"node"\s*:\s*"([^"]*)"')),
                      CASE WHEN r.default_node_id IS NULL THEN 'harness' END) = 'harness'
                  AND NOT EXISTS(SELECT 1 FROM coding_conversations cc
                      WHERE cc.conversation_id = COALESCE(m.team_conversation_id, t.conversation_id)
                        AND (cc.moved_from_chat_at IS NULL OR t.started_at >= cc.moved_from_chat_at))
            )
            (SELECT conversation, tool IN ('file_edit', 'file_create'), CASE WHEN tool = 'exec' THEN command END,
                    CASE WHEN tool <> 'exec' THEN substring(arguments from '"path"\s*:\s*("(?:[^"\\]|\\.)*")') END
                FROM calls WHERE conversation = @conversation
                ORDER BY started_at DESC NULLS LAST LIMIT @limit)
            UNION ALL
            (SELECT conversation, TRUE, NULL, substring(arguments from '"path"\s*:\s*("(?:[^"\\]|\\.)*")')
                FROM calls WHERE conversation <> @conversation AND tool IN ('file_edit', 'file_create')
                ORDER BY started_at DESC NULLS LAST LIMIT @limit);
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", conversation.AgentId);
        command.Parameters.AddWithValue("conversation", conversation.Id);
        command.Parameters.AddWithValue("limit", MaximumExecutions);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(2))
            {
                mentioned.UnionWith(CommandEntries(reader.GetString(2), root, names));
                continue;
            }
            if (reader.IsDBNull(3) || WorkspacePath(JsonText(reader.GetString(3)), root) is not { } path) continue;
            if (reader.GetGuid(0) is var caller && caller != conversation.Id) others.Add((caller, path));
            else if (reader.GetBoolean(1)) changed.Add(path);
            else if (RootEntry(path) is var name && names.Contains(name)) mentioned.Add(name);
        }
        return new(changed, mentioned, others);
    }

    private static string? JsonText(string literal)
    {
        try { return JsonSerializer.Deserialize<string>(literal); }
        catch (JsonException) { return null; }
    }

    // A tool path as a workspace-relative one: relative to the workspace, or the sandbox's absolute form of it.
    private static string? WorkspacePath(string? path, string root)
    {
        if (path is null) return null;
        path = path.Trim();
        if (path.StartsWith('/'))
        {
            if (!path.StartsWith(root + "/", StringComparison.Ordinal)) return null;
            path = path[(root.Length + 1)..];
        }
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return ProjectImport.NormalizeSourcePath(path) is { } normalized and not "." ? normalized : null;
    }

    /// <summary>
    /// The workspace's root entries a shell command names: whole words that are such a path, relative to the directory the
    /// command first changes to (every command starts at the workspace root). A name inside a longer word does not count.
    /// </summary>
    internal static IReadOnlySet<string> CommandEntries(string command, string root, IReadOnlySet<string> names)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var atRoot = true;
        if (LeadingDirectory().Match(command) is { Success: true } change)
        {
            var directory = change.Groups[1].Value.Trim('"', '\'').TrimEnd('/');
            if (directory != root && directory != ".")
            {
                atRoot = false;
                Add(directory);
            }
        }
        foreach (var word in Words().EnumerateMatches(command))
        {
            var text = command.AsSpan(word.Index, word.Length);
            if (atRoot || text.StartsWith(root, StringComparison.Ordinal)) Add(text.ToString());
        }
        return found;

        void Add(string path)
        {
            if (WorkspacePath(path, root) is { } inside && RootEntry(inside) is var name && names.Contains(name)) found.Add(name);
        }
    }

    [GeneratedRegex("""^\s*cd\s+("[^"]*"|'[^']*'|[^\s;&|]+)""")]
    private static partial Regex LeadingDirectory();

    [GeneratedRegex("""[^\s"'`$;&|<>(){}\[\]=,:*?\\]+""")]
    private static partial Regex Words();

    // Attachments and logs ---------------------------------------------------------------------------

    private const string JobsDirectory = ".harness/exec-jobs";

    // Each holds one directory per tool call, named by its execution ID.
    private static readonly string[] OutputDirectories =
        [".harness/exec-output", McpToolExecutor.OutputDirectory, MediaStorage.DeviceOutputs];

    /// <summary>
    /// Brings what Harness keeps for the conversation (and the subagents that work in its worktree) from the agent
    /// workspace into its new worktree: attachments, background command logs and saved command, MCP and device outputs,
    /// which the transcript names and Harness looks up under the conversation's root. Part of the worktree's creation, so a
    /// failure leaves the worktree pending and the next attempt repeats what is missing. Nothing for a conversation that did
    /// not move. What a branch or its original (docs/context.md "Branch") also names is copied, and the workspace keeps its own.
    /// </summary>
    internal static async Task CarryFilesAsync(CodingStore store, WorkspaceSettings workspaces, CodingBranch branch, string worktree,
        CancellationToken cancellationToken)
    {
        var owner = branch.OwnerUserId;
        // A subagent has its creator's agent, so all of it lies in one workspace.
        var agentRoot = Path.Combine(workspaces.OwnerRoot(owner), ExecutionRootLayout.AgentRelativePath(branch.AgentId));
        var members = new List<Guid>();
        var attachments = new List<(Guid Id, string Path)>();
        await using (var ownerDb = await store.ScopeAsync(owner, cancellationToken))
        {
            await using (var command = new NpgsqlCommand($"""
                WITH RECURSIVE {CodingStore.SubtreeSql("@conversation")}
                SELECT c.id FROM conversations c
                WHERE (c.id = @conversation OR c.id IN (SELECT conversation_id FROM subtree WHERE shared))
                  AND EXISTS(SELECT 1 FROM coding_conversations WHERE conversation_id = @conversation
                      AND moved_from_chat_at IS NOT NULL AND chat_files_carried_at IS NULL);
                """, ownerDb.Connection))
            {
                command.Parameters.AddWithValue("conversation", branch.ConversationId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) members.Add(reader.GetGuid(0));
            }
            if (members.Count == 0) return;
            await using (var command = new NpgsqlCommand("""
                SELECT id, workspace_relative_path FROM message_attachments
                WHERE conversation_id = ANY(@conversations) AND workspace_relative_path NOT LIKE '.harness/%' ORDER BY id;
                """, ownerDb.Connection))
            {
                command.Parameters.AddWithValue("conversations", members.ToArray());
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) attachments.Add((reader.GetGuid(0), reader.GetString(1)));
            }
        }

        foreach (var (id, path) in attachments) await CarryAttachmentAsync(id, path);
        foreach (var (conversation, shared) in await JobOwnersAsync())
            CarryTree(agentRoot, worktree, $"{JobsDirectory}/{conversation:D}", !shared, cancellationToken);
        foreach (var directory in OutputDirectories)
            foreach (var (execution, shared) in await SavedOutputsAsync(store, owner, agentRoot, directory, members, cancellationToken))
                CarryTree(agentRoot, worktree, $"{directory}/{execution:N}", !shared, cancellationToken);
        await using (var ownerDb = await store.ScopeAsync(owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand(
                "UPDATE coding_conversations SET chat_files_carried_at = clock_timestamp() WHERE conversation_id = @conversation;", ownerDb.Connection);
            command.Parameters.AddWithValue("conversation", branch.ConversationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // The database holds the bytes. The old copy goes once the row durably names the new one.
        async Task CarryAttachmentAsync(Guid id, string path)
        {
            var target = ".harness/" + path;
            await using var ownerDb = await store.BeginAsync(owner, cancellationToken);
            byte[] content;
            await using (var read = new NpgsqlCommand($"SELECT {AttachmentSql.Content} FROM message_attachments a WHERE a.id = @id;",
                ownerDb.Connection, ownerDb.Transaction))
            {
                read.Parameters.AddWithValue("id", id);
                if (await read.ExecuteScalarAsync(cancellationToken) is not byte[] bytes) return; // Deleted meanwhile.
                content = bytes;
            }
            // An interrupted attempt's copy, which no row names.
            WorkspaceFileSystem.TryDeleteFileAndEmptyParent(target, worktree);
            using var copy = await WorkspaceFileSystem.CreateNewFileAsync(target, worktree, content, cancellationToken);
            await using var update = new NpgsqlCommand(
                "UPDATE message_attachments SET workspace_relative_path = @target WHERE id = @id AND workspace_relative_path = @path;",
                ownerDb.Connection, ownerDb.Transaction);
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("path", path);
            update.Parameters.AddWithValue("target", target);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return; // Deleted meanwhile: the copy goes too.
            await using var others = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM message_attachments WHERE agent_id = @agent AND workspace_relative_path = @path);",
                ownerDb.Connection, ownerDb.Transaction);
            others.Parameters.AddWithValue("agent", branch.AgentId);
            others.Parameters.AddWithValue("path", path);
            var shared = (bool)(await others.ExecuteScalarAsync(cancellationToken))!;
            // Kept from here on: a commit whose answer is lost may have named the copy, and one that did not leaves it to the
            // next attempt.
            copy.Commit();
            await ownerDb.CommitAsync(cancellationToken);
            if (!shared) WorkspaceFileSystem.TryDeleteFileAndEmptyParent(path, agentRoot);
        }

        // The conversations whose command logs these transcripts name: their own, and those a branch was made from.
        async Task<IReadOnlyList<(Guid Conversation, bool Shared)>> JobOwnersAsync()
        {
            await using var ownerDb = await store.ScopeAsync(owner, cancellationToken);
            await using var command = new NpgsqlCommand("""
                WITH RECURSIVE origin(id, own) AS (
                    SELECT id, TRUE FROM conversations WHERE id = ANY(@conversations)
                    UNION
                    SELECT c.branched_from_conversation_id, FALSE FROM origin JOIN conversations c ON c.id = origin.id
                    WHERE c.branched_from_conversation_id IS NOT NULL)
                SELECT id, NOT own OR EXISTS(SELECT 1 FROM conversations b WHERE b.branched_from_conversation_id = origin.id) FROM origin;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("conversations", members.ToArray());
            var named = new List<(Guid, bool)>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) named.Add((reader.GetGuid(0), reader.GetBoolean(1)));
            return named;
        }

    }

    /// <summary>
    /// The same for a branch of a project conversation, from the original's worktree (null: it is gone), which keeps its own:
    /// what the copied messages name is at the same relative paths in the branch's worktree. What is missing there is skipped.
    /// </summary>
    internal static async Task CopyBranchFilesAsync(CodingStore store, CodingBranch branch, string? original, string worktree,
        CancellationToken cancellationToken)
    {
        var owner = branch.OwnerUserId;
        await using (var ownerDb = await store.ScopeAsync(owner, cancellationToken))
        {
            var attachments = new List<(Guid Id, string Path)>();
            await using (var command = new NpgsqlCommand("""
                SELECT DISTINCT ON (workspace_relative_path) id, workspace_relative_path FROM message_attachments
                WHERE conversation_id = @conversation AND workspace_relative_path LIKE '.harness/%' ORDER BY workspace_relative_path, id;
                """, ownerDb.Connection))
            {
                command.Parameters.AddWithValue("conversation", branch.ConversationId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) attachments.Add((reader.GetGuid(0), reader.GetString(1)));
            }
            foreach (var (id, path) in attachments)
            {
                if (WorkspaceFileSystem.TryGetRegularFileSize(worktree, path) is not null) continue;
                await using var read = new NpgsqlCommand($"SELECT {AttachmentSql.Content} FROM message_attachments a WHERE a.id = @id;", ownerDb.Connection);
                read.Parameters.AddWithValue("id", id);
                if (await read.ExecuteScalarAsync(cancellationToken) is not byte[] content) continue;
                using var file = await WorkspaceFileSystem.CreateNewFileAsync(path, worktree, content, cancellationToken);
                file.Commit();
            }
        }
        if (original is null) return;
        foreach (var directory in OutputDirectories)
            foreach (var (execution, _) in await SavedOutputsAsync(store, owner, original, directory, [branch.ConversationId], cancellationToken))
                CarryTree(original, worktree, $"{directory}/{execution:N}", move: false, cancellationToken);
        var logs = new List<string>();
        await using (var ownerDb = await store.ScopeAsync(owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand("""
                SELECT job.conversation_id, job.id FROM tool_executions copy JOIN exec_jobs job ON job.tool_execution_id = copy.copied_from_id
                WHERE copy.conversation_id = @conversation AND job.completed_at IS NOT NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("conversation", branch.ConversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) logs.Add(ExecJobStore.JobOutputDirectory(reader.GetGuid(0), reader.GetGuid(1)));
        }
        foreach (var path in logs) CarryTree(original, worktree, path, move: false, cancellationToken);
    }

    // The tool calls of these conversations, or the ones they are copies of, that have an output in the root's directory. Shared:
    // another conversation names it too.
    private static async Task<IReadOnlyList<(Guid Execution, bool Shared)>> SavedOutputsAsync(CodingStore store, Guid owner, string root,
        string directory, IReadOnlyList<Guid> conversations, CancellationToken cancellationToken)
    {
        var saved = new List<Guid>();
        try
        {
            using var outputs = WorkspaceFileSystem.OpenExistingDirectoryChain(root, directory.Split('/'));
            foreach (var name in outputs.EnumerateEntryNames())
                if (Guid.TryParseExact(name, "N", out var id)) saved.Add(id);
        }
        catch (IOException failure) when (WorkspaceFileSystem.IsMissingPath(failure)) { return []; }
        await using var ownerDb = await store.ScopeAsync(owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT named.id, bool_or(NOT named.member) FROM (
                SELECT id, conversation_id = ANY(@conversations) AS member FROM tool_executions WHERE id = ANY(@saved)
                UNION ALL
                SELECT copied_from_id, conversation_id = ANY(@conversations) FROM tool_executions WHERE copied_from_id = ANY(@saved)) named
            GROUP BY named.id HAVING bool_or(named.member);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("saved", saved.ToArray());
        command.Parameters.AddWithValue("conversations", conversations.ToArray());
        var owned = new List<(Guid, bool)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) owned.Add((reader.GetGuid(0), reader.GetBoolean(1)));
        return owned;
    }

    // Move: renamed when both roots are on one mount. A project on a share gets a copy, and the workspace keeps its own.
    private static void CarryTree(string from, string to, string path, bool move, CancellationToken cancellationToken)
    {
        using var source = WorkspaceFileSystem.OpenParentIfExists(from, path);
        if (source is null || source.Inspect(source.FileName).Kind != WorkspaceFileSystem.EntryKind.Directory) return;
        using var target = WorkspaceFileSystem.OpenParent(to, path, createParents: true);
        target.DeleteTree(target.FileName); // An interrupted copy; the source is still whole.
        if (move)
            try
            {
                source.TryMoveTo(target);
                return;
            }
            catch (IOException failure) when (WorkspaceFileSystem.IsCrossMountPublication(failure)) { }
        ProjectImport.CopyTree(source, target, source.FileName, cancellationToken);
    }
}
