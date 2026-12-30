using System.Security.Cryptography;
using System.Text;
using Npgsql;

/// <summary>
/// The admission-time list of nodes (specification 17.1): a runtime frame at the run's durable input,
/// like the coding notice, so it reaches native providers too and the catalog and system prompt stay
/// untouched. It is recorded only when the list changed since this context window last saw it. It is a
/// hint from run admission: a call's result is the authority.
/// </summary>
internal static class NodeFrames
{
    internal const string BlockOpen = "[Harness nodes]";
    internal const string BlockClose = "[/Harness nodes]";
    private const int MaximumNodes = 32;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS node_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            state_key text NOT NULL CHECK(char_length(state_key)=64),
            content text NOT NULL CHECK(char_length(content) BETWEEN 1 AND 8192),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS node_frames_anchor_idx ON node_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS node_frames_run_idx ON node_frames(run_id);
        """;

    internal sealed record NodeLine(string Label, bool Online, bool AgentStopped, bool Updating, string? Platform,
        IReadOnlyList<string> Shells, bool DesktopReady, DateTimeOffset? LastSeen, IReadOnlyList<string>? ApprovedFolders = null);

    private const int MaximumFolders = 8;
    private const int MaximumFolderLength = 200;
    // The block stays within its 8,192-character column whatever the devices report: past the first bound a node's
    // folders are only counted, and past the second so are the nodes left, which leaves room for the closing text.
    private const int FolderBudget = 6_000;
    private const int NodeBudget = 7_000;

    /// <summary>The frame text, or null when this conversation has no node tools to describe.</summary>
    internal static string? Content(bool hasNodeTools, string? defaultLabel, bool defaultRemoved, string scope,
        IReadOnlyList<NodeLine> nodes, bool modelSeesImages, bool modelSeesVideo)
    {
        if (!hasNodeTools) return null;
        var builder = new StringBuilder(BlockOpen).Append('\n');
        if (NodeScopes.InProject(scope)) AppendProject(builder, defaultLabel, defaultRemoved, scope);
        else
        {
            builder.Append(defaultLabel is null ? "Tools run on harness by default." : $"Tools run on {defaultLabel} by default.");
            var isFixed = scope == NodeScopes.Fixed;
            builder.Append(!defaultRemoved ? "\n"
                : isFixed ? " That device was removed, so its tools fail until the owner changes the selection in the web UI. Nothing runs anywhere else.\n"
                : " That device was removed, so a call without node fails until the owner changes the selection in the web UI.\n");
            builder.Append(isFixed
                ? "This conversation is fixed to that node, set in the web UI: tools cannot be sent anywhere else, and node_copy moves files only between it and harness.\n"
                : "Pass node to run a call somewhere else. Nothing falls back between nodes: if you choose another node because the default is unavailable, tell the user.\n");
        }
        if (nodes.Count > 0) builder.Append("Nodes when this run started:\n");
        var listed = 0;
        foreach (var node in nodes.Take(MaximumNodes))
        {
            var line = new StringBuilder("- ").Append(node.Label);
            line.Append(node.AgentStopped ? ": stopped by its user; do not try another route to it"
                : node.Updating ? ": installing an update"
                : node.Online ? ": online" : ": offline");
            // Reported by the device, and this block is Harness's own voice.
            if (CompanionDeviceManagement.SafeWord(node.Platform, 32) is { } platform) line.Append(", ").Append(platform);
            var shells = node.Shells.Select(shell => CompanionDeviceManagement.SafeWord(shell, 32)).OfType<string>().Take(8).ToArray();
            if (shells.Length > 0) line.Append(", shells ").Append(string.Join("/", shells));
            if (node.Online) line.Append(node.DesktopReady ? ", desktop ready" : ", no desktop");
            if (node.ApprovedFolders is { } folders)
            {
                var shown = folders.Where(SafePath).Take(MaximumFolders).ToArray();
                var text = $"; approved folders: {(shown.Length == 0 ? "none" : string.Join(", ", shown))}{(folders.Count > shown.Length ? $" (+{folders.Count - shown.Length} more)" : "")}";
                line.Append(builder.Length + line.Length + text.Length <= FolderBudget ? text : $"; {folders.Count} approved folders");
            }
            if (builder.Length + line.Length > NodeBudget) break;
            builder.Append(line).Append('\n');
            listed++;
        }
        if (nodes.Count > listed) builder.Append($"- and {nodes.Count - listed} more\n");
        builder.Append("A device runs commands with its user's full authority: no sandbox, and no shell or path deny rules. ")
            .Append("Before a device call deletes outside that device's approved folders, writes to a protected or system path, or runs a ")
            .Append("catastrophic command (disks, boot, elevation, power, critical paths), Harness asks the user and runs nothing until they ")
            .Append("approve; runs nobody attends are refused instead. This is a guardrail against accidents, not a sandbox: other ways of ")
            .Append("deleting (programs, scripts, mv, git clean) are not checked. ");
        builder.Append("This conversation's agent and its subagents take turns at a device's desktop: a call waits while another of them uses it. ");
        if (!modelSeesImages)
            builder.Append("This model cannot see images: desktop_view only saves captures, so do not act on a screen you cannot see. ");
        else if (!modelSeesVideo)
            builder.Append("This model cannot see video: desktop_record recordings are saved but not shown to you. ");
        builder.Append("This list is from run start. Devices come and go: a call's result is the authority, and a refusal's available_nodes is live.\n");
        return builder.Append(BlockClose).ToString();
    }

    // A coding conversation: what runs where without node, what the user's chosen device is for, and how files get there.
    private static void AppendProject(StringBuilder builder, string? device, bool removed, string scope)
    {
        builder.Append("This is a coding conversation: its worktree, git and checkpoints are on harness, and commands and file tools run there unless you pass node.\n");
        builder.Append(device is null ? "The user chose no device. To use one, pass its name as node, to the desktop tools too.\n"
            : removed ? $"The user chose {device}, but it was removed from Harness: desktop tools without node fail until the user chooses another device in the web UI.\n"
            : $"The user chose {device} for everything that is not the project's own files: its screen, mouse and keyboard, the files on it, and running or " +
                $"testing there. The desktop tools use it without node; for a command or a file there, pass node {device}.\n");
        builder.Append(scope == NodeScopes.ProjectFixed
            ? "Only that device and harness can be used here, set in the channel binding.\n"
            : "Nothing falls back between nodes: if you use another device because the chosen one is unavailable, tell the user.\n");
        builder.Append("A device does not see the worktree. node_copy moves one file; for several, pack them with tar, copy the archive and unpack it there in a " +
            "folder of its own. What changes on a device is in the project only after you bring it back.\n");
    }

    // A folder is shown only as it is, so one the block could not carry verbatim (control or format characters, a
    // block delimiter, or a very long path) is counted instead.
    private static bool SafePath(string path) =>
        path.Length <= MaximumFolderLength && !path.Contains("Harness nodes]", StringComparison.OrdinalIgnoreCase)
        && !path.Any(character => char.IsControl(character) || char.GetUnicodeCategory(character)
            is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator);

    internal static string StateKey(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    internal static Task<bool> RecordAsync(string connectionString, RunWorker.RunClaim claim, Guid scopeId, string windowKey,
        Guid anchorMessageId, string stateKey, string content, CancellationToken cancellationToken) =>
        RecordFrameAsync("node_frames", connectionString, claim, scopeId, windowKey, anchorMessageId, stateKey, content, cancellationToken);

    /// <summary>
    /// One frame row (node_frames, ssh_frames or subagent_number_frames, which share a shape): recorded at the run's durable input
    /// under execution authority, retiring the scope's frames of other windows.
    /// </summary>
    internal static async Task<bool> RecordFrameAsync(string table, string connectionString, RunWorker.RunClaim claim, Guid scopeId,
        string windowKey, Guid anchorMessageId, string stateKey, string content, CancellationToken cancellationToken)
    {
        if (table is not ("node_frames" or "ssh_frames" or "subagent_number_frames")) throw new ArgumentOutOfRangeException(nameof(table));
        await using var scope = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH authority AS MATERIALIZED (
                SELECT run.id FROM runs run
                WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                  AND run.execution_scope_id=@scope AND {RunWorker.ExecutionAuthoritySql}
            ), anchor AS MATERIALIZED (
                SELECT m.id FROM messages m JOIN authority ON authority.id=m.run_id
                WHERE m.id=@anchor AND m.run_sequence=0 AND m.role='user' AND m.execution_scope_id=@scope
            ), retired AS (
                DELETE FROM {table} f USING anchor WHERE f.scope_id=@scope AND f.window_key<>@window
            ), recorded AS (
                INSERT INTO {table}(scope_id,window_key,anchor_message_id,run_id,state_key,content)
                SELECT @scope,@window,anchor.id,@run,@key,@content FROM anchor
                ON CONFLICT (scope_id,window_key,anchor_message_id) DO UPDATE
                    SET state_key=EXCLUDED.state_key,content=EXCLUDED.content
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
        command.Parameters.AddWithValue("key", stateKey);
        command.Parameters.AddWithValue("content", content);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("Node frame recording returned no result.");
        if (reader.GetBoolean(0) && !reader.GetBoolean(1))
            throw new InvalidOperationException("Inventory frame anchor was not the run's durable input.");
        return reader.GetBoolean(1);
    }
}
