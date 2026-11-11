using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// The user's project instructions: a directory's AGENTS.md, or its CLAUDE.md when
// no AGENTS.md entry exists; for a subagent member, that directory's SUBAGENTS.md
// first. The root directory's file is a frame at a run's durable
// input (RuntimeStatusFrames: same anchor, window and retirement), recorded at most
// once per context window and replayed unchanged; a later run whose file now reads
// differently records a full-content update instead of rewriting earlier context.
// Files in subdirectories are appended to the first successful file-tool result
// that touches a path below them, and again only once that result no longer
// renders verbatim (pair summary, compaction) or the file reads differently. The root is a parameter: the
// run's execution root (the agent workspace, or a coding conversation's worktree). Reads use the file tools'
// confinement (openat2 beneath the root, no symlinks, regular files only).
internal static class ProjectInstructions
{
    internal const string PrimaryFileName = "AGENTS.md";
    internal const string FallbackFileName = "CLAUDE.md";
    // A subagent member's file: where a directory has one, members receive it in place of that directory's AGENTS.md
    // (or CLAUDE.md), with the same bound and delivery; without one they receive what the parent does.
    internal const string SubagentFileName = "SUBAGENTS.md";
    // File text delivered per file, and nested text appended per tool result. Large
    // enough for a substantial engineering policy (about 8-11k tokens at the measured
    // 3-4 bytes per token); a longer file is cut with its omitted byte count.
    internal const int MaximumContentBytes = 32 * 1024;
    // The bounded text plus its fixed header, truncation and closing lines.
    internal const int MaximumFrameBytes = MaximumContentBytes + 2048;
    internal const string ResultProperty = "project_instructions";
    private const string Close = "[/Harness project instructions]";
    private const string Authority =
        "These are the user's project instructions for this workspace; follow them for work here. " +
        "The agent's system prompt and Harness rules take precedence where they conflict. " +
        "Harness delivers this file once per context and sends an update when it changes.";
    private const string NestedNoteRest =
        " files in directories above this path, " +
        "delivered once per context. Each applies to work under its applies_to directory and refines the " +
        "workspace root's project instructions; the agent's system prompt and Harness rules take precedence " +
        "where they conflict. omitted_bytes counts text beyond the delivered bound; file_read reads it.";
    internal const string NestedNote = "The user's project instructions from AGENTS.md (or CLAUDE.md)" + NestedNoteRest;
    internal const string MemberNestedNote = "The user's project instructions from SUBAGENTS.md (or else AGENTS.md or CLAUDE.md)" + NestedNoteRest;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS project_instruction_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            source_sha256 text NOT NULL CHECK(source_sha256 ~ '^[0-9a-f]{64}$'),
            content text NOT NULL CHECK(octet_length(content) BETWEEN 1 AND {{MaximumFrameBytes}}),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS ix_project_instruction_frames_anchor ON project_instruction_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS ix_project_instruction_frames_run ON project_instruction_frames(run_id);
        CREATE TABLE IF NOT EXISTS project_instruction_deliveries (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            directory text NOT NULL CHECK(char_length(directory) BETWEEN 1 AND {{FileTools.MaxPathLength}}),
            tool_execution_id uuid NOT NULL REFERENCES tool_executions(id) ON DELETE CASCADE,
            source_sha256 text NOT NULL CHECK(source_sha256 ~ '^[0-9a-f]{64}$'),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,directory)
        );
        CREATE INDEX IF NOT EXISTS ix_project_instruction_deliveries_tool ON project_instruction_deliveries(tool_execution_id);
        """;

    // A nested delivery is in context while its result renders verbatim: a loaded
    // result that compaction and pair summaries left intact (@verbatim), one this run
    // completed after loading its context, or a sibling still executing. Only
    // succeeded results carry instructions; a failed persistence never does.
    private const string LiveDeliverySql = """
        EXISTS(SELECT 1 FROM tool_executions live WHERE live.id=d.tool_execution_id
            AND (live.status='succeeded' AND (live.id=ANY(@verbatim)
                    OR live.run_id=@run AND NOT live.id=ANY(@loaded))
                OR live.status IN ('pending','running') AND live.run_id=@run))
        """;

    // One directory's instruction file as it reads now. Exactly one of Content and
    // Problem is set; OmittedBytes counts file bytes beyond the delivered text.
    // SizeBytes (the whole file, byte-order mark included) and ModifiedAt describe a file that was read, for the agent
    // editor's view (AgentInstructionFiles); neither is delivered nor part of the change key.
    internal sealed record Source(string Path, string? Content, long OmittedBytes, string? Problem)
    {
        internal long SizeBytes { get; init; }
        internal DateTimeOffset? ModifiedAt { get; init; }
    }

    internal sealed record RootFrame(string Content, string SourceSha256);

    // member: a subagent member's read, which takes the directory's SUBAGENTS.md first.
    // modifiedTime: also report when the file was last written (one more stat; runs do not ask).
    internal static async Task<Source?> ReadAsync(string root, string directory, CancellationToken cancellationToken, bool member = false,
        bool modifiedTime = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        foreach (var name in member ? MemberFileNames : RootFileNames)
        {
            var path = directory == "." ? name : Path.Join(directory, name);
            try
            {
                await using var stream = WorkspaceFileSystem.OpenFileForRead(path, root);
                var source = await ReadOpenAsync(path, stream, cancellationToken);
                return modifiedTime && source.Problem is null
                    ? source with { ModifiedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle)) }
                    : source;
            }
            catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { }
            catch (IOException exception) when (WorkspaceFileSystem.IsSymbolicLinkRefusal(exception))
            {
                return new(path, null, 0, "it is a symbolic link; project instructions are read only from regular files inside the workspace");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new(path, null, 0, "it could not be read safely (" + TextBounds.BoundDiagnostic(exception.Message, 200) + ")");
            }
        }
        return null;
    }

    private static readonly string[] RootFileNames = [PrimaryFileName, FallbackFileName];
    private static readonly string[] MemberFileNames = [SubagentFileName, PrimaryFileName, FallbackFileName];

    private static async Task<Source> ReadOpenAsync(string path, FileStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaximumContentBytes];
        var length = 0;
        int read;
        while (length < buffer.Length
               && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
            length += read;
        var size = Math.Max(stream.Length, length);
        var start = buffer.AsSpan(0, length).StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]) ? 3 : 0;
        var end = size > length ? start + CompleteUtf8Prefix(buffer.AsSpan(start, length - start)) : length;
        string content;
        try
        {
            content = StrictUtf8.GetString(buffer, start, end - start);
        }
        catch (DecoderFallbackException)
        {
            return new(path, null, 0, "it is not valid UTF-8 text");
        }
        return TextBounds.IsPersistable(content)
            ? new(path, content, size - end, null) { SizeBytes = size }
            : new(path, null, 0, "it contains a NUL character");
    }

    // Drops only an incomplete final code point of a cut prefix; invalid bytes stay
    // for the strict decoder to reject.
    private static int CompleteUtf8Prefix(ReadOnlySpan<byte> bytes)
    {
        var lead = bytes.Length;
        while (lead > 0 && bytes.Length - lead < 3 && (bytes[lead - 1] & 0xc0) == 0x80) lead--;
        if (lead == 0) return bytes.Length;
        var value = bytes[lead - 1];
        var required = (value & 0xe0) == 0xc0 ? 2 : (value & 0xf0) == 0xe0 ? 3 : (value & 0xf8) == 0xf0 ? 4 : 1;
        return required > 1 && bytes.Length - lead + 1 < required ? lead - 1 : bytes.Length;
    }

    // Change key: what would be delivered (bounded text, omitted count, problem or
    // absence), not bytes beyond the bound that the model never receives.
    internal static string StateSha256(Source? source) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(source is null
            ? new { path = (string?)null, content = (string?)null, omitted = 0L, problem = (string?)"absent" }
            : new { path = (string?)source.Path, content = source.Content, omitted = source.OmittedBytes, problem = source.Problem })));

    // Null when nothing is due: no file and nothing delivered in this window, or the
    // last frame in this window already carries this state.
    internal static RootFrame? NextRootFrame(string? deliveredSha256, Source? current)
    {
        var state = StateSha256(current);
        if (deliveredSha256 == state || deliveredSha256 is null && current is null) return null;
        var content = RenderRoot(current, update: deliveredSha256 is not null);
        if (Encoding.UTF8.GetByteCount(content) > MaximumFrameBytes)
            throw new InvalidOperationException("Project instructions exceeded their persisted frame bound.");
        return new(content, state);
    }

    // A member's frame differs from the root's only in the source line of a delivered SUBAGENTS.md: without one, a
    // member's frame is the root's, byte for byte.
    private static string RenderRoot(Source? source, bool update)
    {
        if (source is null)
            return "[Harness project instructions updated]\n" +
                   $"No {PrimaryFileName} or {FallbackFileName} exists at the workspace root any more; " +
                   "the project instructions delivered earlier in this context no longer apply.\n" + Close;
        if (source.Problem is not null)
            return "[Harness project instructions unavailable]\n" +
                   $"{source.Path} at the workspace root was not delivered: {source.Problem}." +
                   (update ? " The project instructions delivered earlier in this context are no longer current." : "") +
                   " Harness reads it again at the next run; tell the user if it needs fixing.\n" + Close;
        var builder = new StringBuilder(update
            ? $"[Harness project instructions updated]\n{source.Path} at the workspace root changed since it was " +
              "delivered earlier in this context; this content replaces those project instructions in full.\n"
            : $"[Harness project instructions]\nSource: {source.Path} at the workspace root" +
              (source.Path == SubagentFileName ? $" (the project's instructions for subagents, in place of {PrimaryFileName}).\n"
                  : source.Path == FallbackFileName ? $" (no {PrimaryFileName} exists).\n" : ".\n"));
        builder.Append(Authority).Append("\n\n");
        AppendContent(builder, source);
        return builder.Append(Close).ToString();
    }

    private static void AppendContent(StringBuilder builder, Source source)
    {
        var content = source.Content!;
        builder.Append(content.Length == 0 ? "(The file is empty.)" : content);
        if (builder[^1] != '\n') builder.Append('\n');
        if (source.OmittedBytes > 0)
            builder.Append($"[Harness omitted the remaining {source.OmittedBytes} bytes of {source.Path}; " +
                           "read it with file_read when they matter.]\n");
    }

    // Recording precedes the request that carries the frame, so every later rebuild
    // renders what was sent. Frames of other windows can no longer render and are
    // retired. False means the run lost execution authority; nothing is then sent.
    internal static async Task<bool> RecordFrameAsync(string connectionString, RunWorker.RunClaim claim,
        Guid scopeId, string windowKey, Guid anchorMessageId, RootFrame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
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
                DELETE FROM project_instruction_frames f USING anchor
                WHERE f.scope_id=@scope AND f.window_key<>@window
            ), recorded AS (
                INSERT INTO project_instruction_frames(scope_id,window_key,anchor_message_id,run_id,source_sha256,content)
                SELECT @scope,@window,anchor.id,@run,@sha,@content FROM anchor
                ON CONFLICT (scope_id,window_key,anchor_message_id) DO UPDATE
                    SET source_sha256=EXCLUDED.source_sha256,content=EXCLUDED.content
                RETURNING 1
            )
            SELECT EXISTS(SELECT 1 FROM authority),EXISTS(SELECT 1 FROM recorded);
            """, connection);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("scope", scopeId);
        command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("anchor", anchorMessageId);
        command.Parameters.AddWithValue("sha", frame.SourceSha256);
        command.Parameters.AddWithValue("content", frame.Content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Project instruction recording returned no result.");
        if (reader.GetBoolean(0) && !reader.GetBoolean(1))
            throw new InvalidOperationException("Project instruction anchor was not the run's durable input.");
        return reader.GetBoolean(1);
    }

    // Directories between the touched path and the root, nearest first, root
    // excluded. Lexical only: the file tool already resolved the path confined.
    internal static IReadOnlyList<string> NestedDirectories(string root, string touchedPath, bool touchedIsDirectory)
    {
        var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(Path.Combine(rootPath, touchedPath));
        if (!full.StartsWith(rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return [];
        var relative = Path.GetRelativePath(rootPath, full);
        var current = touchedIsDirectory ? relative : Path.GetDirectoryName(relative) ?? "";
        var directories = new List<string>();
        for (; current is not ("" or "."); current = Path.GetDirectoryName(current) ?? "")
            directories.Add(current);
        return directories;
    }

    // Third-party and generated trees are not the user's project: an AGENTS.md
    // inside node_modules, .git, any gitignored directory (for example a vendored
    // package) or another repository (a submodule or nested checkout: a directory with
    // its own .git entry) must not be delivered as the user's instructions. Directories
    // are nearest first; once a directory is excluded, everything below it is too.
    internal static readonly string[] ExcludedDirectoryNames = [".git", "node_modules"];

    // An unreadable or oversized .gitignore (or one beyond the walk's aggregate budget)
    // adds no rules; the walk still applies the fixed exclusions.
    internal static IReadOnlyList<string> ProjectOwnedDirectories(string root,
        IReadOnlyList<string> nearestFirst, CancellationToken cancellationToken)
    {
        var owned = new List<string>(nearestFirst.Count);
        var rules = new List<GitIgnoreRules>();
        // The same aggregate .gitignore budget as one file-tool scan.
        long remaining = FileTools.MaxIgnoreBytes;
        if (GitIgnoreRules.TryLoad(root, ".", remaining, out var rootBytes) is { } rootRules) rules.Add(rootRules);
        remaining -= rootBytes;
        for (var index = nearestFirst.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = nearestFirst[index].Replace(Path.DirectorySeparatorChar, '/');
            var name = directory[(directory.LastIndexOf('/') + 1)..];
            if (ExcludedDirectoryNames.Contains(name, StringComparer.Ordinal) || IsIgnored(rules, directory)
                || IsOtherRepository(root, directory)) break;
            owned.Insert(0, nearestFirst[index]);
            if (GitIgnoreRules.TryLoad(root, directory, remaining, out var nestedBytes) is { } nested) rules.Add(nested);
            remaining -= nestedBytes;
        }
        return owned;
    }

    // A .git file or directory (never followed) marks a submodule or nested repository. A
    // directory whose entries cannot be checked is not treated as the user's either.
    private static bool IsOtherRepository(string root, string directory)
    {
        try
        {
            using var parent = WorkspaceFileSystem.OpenParent(root, $"{directory}/.git", createParents: false);
            return parent.EntryExists();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // Deepest .gitignore that decides wins, as in the file tools' search.
    private static bool IsIgnored(List<GitIgnoreRules> shallowestFirst, string directory)
    {
        for (var index = shallowestFirst.Count - 1; index >= 0; index--)
            if (shallowestFirst[index].Decide(directory, isDirectory: true) is { } ignored) return ignored;
        return false;
    }

    // Appends nested instructions that are not in the current context to a
    // successful file-tool JSON result. renderedTools is the run's loaded context
    // (after compaction projection). Files beyond the per-result bound wait for a
    // later touch. hiddenPath (read deny rules) withholds instruction files the agent may not read.
    internal static async Task<string> AppendNestedAsync(string connectionString, RunWorker.RunClaim claim,
        Guid scopeId, IReadOnlyList<HarnessDurableToolExecution> renderedTools, Guid toolExecutionId,
        string root, string touchedPath, bool touchedIsDirectory, string content, CancellationToken cancellationToken,
        Func<string, bool>? hiddenPath = null)
    {
        var directories = NestedDirectories(root, touchedPath, touchedIsDirectory);
        if (directories.Count == 0) return content;
        directories = ProjectOwnedDirectories(root, directories, cancellationToken);
        if (directories.Count == 0) return content;
        var touched = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(Path.Combine(root, touchedPath)));
        var candidates = new List<(string Directory, Source Source, string Sha256)>();
        foreach (var directory in directories)
            if (await ReadAsync(root, directory, cancellationToken, claim.IsSubagent) is { } source && source.Path != touched
                && hiddenPath?.Invoke(source.Path.Replace(Path.DirectorySeparatorChar, '/')) != true)
                candidates.Add((directory, source, StateSha256(source)));
        if (candidates.Count == 0) return content;

        var loaded = renderedTools.Select(tool => tool.Id).ToArray();
        var verbatim = renderedTools.Where(tool => !tool.IsSummary).Select(tool => tool.Id).ToArray();
        void AddLiveness(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue("run", claim.Id);
            command.Parameters.AddWithValue("loaded", loaded);
            command.Parameters.AddWithValue("verbatim", verbatim);
        }
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var delivered = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var query = new NpgsqlCommand($"""
            SELECT d.directory,d.source_sha256 FROM project_instruction_deliveries d
            WHERE d.scope_id=@scope AND d.directory=ANY(@directories) AND {LiveDeliverySql};
            """, connection))
        {
            AddLiveness(query);
            query.Parameters.AddWithValue("scope", scopeId);
            query.Parameters.AddWithValue("directories", candidates.Select(candidate => candidate.Directory).ToArray());
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) delivered[reader.GetString(0)] = reader.GetString(1);
        }
        var budget = MaximumContentBytes;
        var due = new List<(string Directory, Source Source, string Sha256)>();
        foreach (var candidate in candidates)
        {
            if (delivered.TryGetValue(candidate.Directory, out var sha) && sha == candidate.Sha256) continue;
            var bytes = Encoding.UTF8.GetByteCount(candidate.Source.Content ?? "");
            if (bytes > budget) break;
            budget -= bytes;
            due.Add(candidate);
        }
        if (due.Count == 0) return content;

        // Claiming is atomic per directory, so concurrent results deliver a file once.
        await using var claimCommand = new NpgsqlCommand($"""
            WITH authority AS MATERIALIZED (
                SELECT run.id FROM runs run
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), tool AS MATERIALIZED (
                SELECT te.id FROM tool_executions te JOIN authority ON authority.id=te.run_id
                WHERE te.id=@tool AND te.status='running'
            ), claimed AS (
                INSERT INTO project_instruction_deliveries AS d(scope_id,directory,tool_execution_id,source_sha256)
                SELECT @scope,due.directory,tool.id,due.sha FROM tool
                CROSS JOIN unnest(@directories::text[],@hashes::text[]) AS due(directory,sha)
                ON CONFLICT (scope_id,directory) DO UPDATE
                    SET tool_execution_id=EXCLUDED.tool_execution_id,source_sha256=EXCLUDED.source_sha256,
                        created_at=clock_timestamp()
                    WHERE d.source_sha256<>EXCLUDED.source_sha256 OR NOT {LiveDeliverySql}
                RETURNING d.directory
            )
            SELECT directory FROM claimed;
            """, connection);
        AddLiveness(claimCommand);
        claimCommand.Parameters.AddWithValue("owner", claim.OwnerUserId);
        claimCommand.Parameters.AddWithValue("conversation", claim.ConversationId);
        claimCommand.Parameters.AddWithValue("scope", scopeId);
        claimCommand.Parameters.AddWithValue("tool", toolExecutionId);
        claimCommand.Parameters.AddWithValue("directories", due.Select(item => item.Directory).ToArray());
        claimCommand.Parameters.AddWithValue("hashes", due.Select(item => item.Sha256).ToArray());
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        await using (var reader = await claimCommand.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) claimed.Add(reader.GetString(0));
        // Lost run authority claims nothing; the result's own persistence then fails.
        if (claimed.Count == 0) return content;

        var files = new JsonArray();
        foreach (var (directory, source, _) in due.Where(item => claimed.Contains(item.Directory)))
        {
            var entry = new JsonObject
            {
                ["path"] = source.Path,
                ["applies_to"] = directory + "/"
            };
            if (delivered.ContainsKey(directory)) entry["changed"] = true;
            if (source.Problem is not null) entry["error"] = $"{source.Path} was not delivered: {source.Problem}.";
            else
            {
                entry["content"] = source.Content;
                if (source.OmittedBytes > 0) entry["omitted_bytes"] = source.OmittedBytes;
            }
            files.Add(entry);
        }
        var result = JsonNode.Parse(content) as JsonObject
            ?? throw new InvalidOperationException("Project instructions require a JSON object tool result.");
        // The member's note only when it names a delivered SUBAGENTS.md, so a member's result otherwise reads as the root's.
        var subagentFile = due.Any(item => claimed.Contains(item.Directory) && Path.GetFileName(item.Source.Path) == SubagentFileName);
        result[ResultProperty] = new JsonObject { ["note"] = subagentFile ? MemberNestedNote : NestedNote, ["files"] = files };
        return result.ToJsonString(ModelInputJson.Options);
    }
}
