using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

// Markdown command templates: optional frontmatter, then the prompt body.
// Sources and precedence (highest first): built-ins (never shadowed), the owner's
// global templates (Settings, command_templates), the prompts of MCP servers that are on
// in the conversation (McpPromptCatalog), the execution root's .harness/commands, then
// read-only imports of .opencode/command and .claude/commands. Owner-authored and
// owner-configured definitions outrank files in the agent-writable root, so a repository
// cannot silently replace a command the owner relies on; a root that wants different
// behaviour uses a different name. Every shadowed, invalid or ignored entry is reported
// as a diagnostic. An MCP prompt has an empty Body and its prompt in Mcp.
internal sealed record CommandTemplate(
    string Name,
    string Source,
    string? Path,
    Guid? Id,
    string? Description,
    string? ArgumentHint,
    string? Agent,
    string? Model,
    bool Subagent,
    string Body,
    McpPromptCommand? Mcp = null);

internal sealed record CommandDiagnostic(
    string Source,
    string? Path,
    string? Name,
    string Severity,
    string Message)
{
    internal static CommandDiagnostic Error(string source, string? path, string? name, string message) =>
        new(source, path, name, "error", message);

    internal static CommandDiagnostic Warning(string source, string? path, string? name, string message) =>
        new(source, path, name, "warning", message);
}

internal sealed record CommandTemplateParse(CommandTemplate? Template, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

internal static partial class CommandTemplateParser
{
    internal const int MaximumBytes = 32 * 1024;
    internal const int MaximumAgentLength = 100;
    internal const int MaximumInterpolations = 8;
    internal const int MaximumInterpolationLength = 2_000;

    private static readonly HashSet<string> HarnessKeys =
        new(["description", "argument-hint", "agent", "model", "subagent"], StringComparer.Ordinal);

    // Frontmatter keys of the imported formats that Harness does not use. They are
    // reported as warnings; the command still loads. OpenCode's subtask is its older
    // spelling of subagent.
    private static readonly HashSet<string> IgnoredOpenCodeKeys = new(["subtask"], StringComparer.Ordinal);
    private static readonly HashSet<string> IgnoredClaudeKeys =
        new(["allowed-tools", "disable-model-invocation"], StringComparer.Ordinal);

    internal static bool IsImported(string source) =>
        source is CommandSources.OpenCode or CommandSources.Claude;

    // Frontmatter is a strict subset of YAML: one `key: value` per line between `---`
    // lines; blank and `#` comment lines are skipped. Values are plain (a trailing
    // ` #` starts a comment), 'single-quoted' ('' is a quote) or "double-quoted"
    // (\" and \\ are the only escapes). Nested, multi-line, flow and anchored YAML
    // values are rejected. Line endings are normalized to LF; a byte-order mark is dropped.
    internal static CommandTemplateParse Parse(string name, string source, string? path, Guid? id, string content)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (!CommandNames.IsValid(name))
            errors.Add("Command names must be 1-32 lowercase letters, digits, '_' or '-', starting with a letter or digit.");
        if (!TextBounds.IsPersistable(content))
            return new(null, [.. errors, "The template contains a NUL character or malformed Unicode."], warnings);
        if (Encoding.UTF8.GetByteCount(content) > MaximumBytes)
            return new(null, [.. errors, $"The template exceeds {MaximumBytes} bytes."], warnings);
        var text = content.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = text.Split('\n');
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var bodyStart = 0;
        if (lines.Length > 0 && lines[0].TrimEnd() == "---")
        {
            var close = Array.FindIndex(lines, 1, line => line.TrimEnd() == "---");
            if (close < 0)
                return new(null, [.. errors, "The frontmatter starts with '---' but has no closing '---' line."], warnings);
            for (var index = 1; index < close; index++)
            {
                var line = lines[index];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
                var match = FieldPattern().Match(line);
                if (!match.Success)
                {
                    errors.Add($"Frontmatter line {index + 1} is not a 'key: value' pair.");
                    continue;
                }
                var key = match.Groups[1].Value;
                if (!TryReadValue(match.Groups[2].Value, out var value, out var valueError))
                {
                    errors.Add($"Frontmatter '{key}': {valueError}");
                    continue;
                }
                if (!fields.TryAdd(key, value))
                    errors.Add($"Frontmatter '{key}' appears more than once.");
            }
            bodyStart = close + 1;
        }
        var body = string.Join('\n', lines.Skip(bodyStart)).Trim();
        if (body.Length == 0) errors.Add("The template body is empty.");
        else if (CommandTemplateText.Validate(body) is { } syntax) errors.Add(syntax);

        foreach (var key in fields.Keys.Where(key => !HarnessKeys.Contains(key)))
        {
            var ignored = source == CommandSources.OpenCode && IgnoredOpenCodeKeys.Contains(key)
                || source == CommandSources.Claude && IgnoredClaudeKeys.Contains(key);
            if (ignored || IsImported(source))
                warnings.Add($"Frontmatter '{key}' is not used by Harness and was ignored.");
            else
                errors.Add($"Frontmatter '{key}' is not supported; use description, argument-hint, agent, model or subagent.");
        }
        var description = Bounded(fields, "description", CommandNames.MaximumDescriptionLength, errors);
        var argumentHint = Bounded(fields, "argument-hint", CommandNames.MaximumDescriptionLength, errors);
        var agent = Bounded(fields, "agent", MaximumAgentLength, errors);
        var model = Bounded(fields, "model", ProviderConfig.MaxModelLength, errors);
        var subagent = false;
        if (fields.TryGetValue("subagent", out var subagentText))
        {
            if (subagentText is "true" or "false") subagent = subagentText == "true";
            else errors.Add("Frontmatter 'subagent' must be true or false.");
        }
        else if (source == CommandSources.OpenCode && fields.TryGetValue("subtask", out var subtask) && subtask == "true")
        {
            subagent = true;
        }
        if (errors.Count > 0) return new(null, errors, warnings);
        return new(new(name, source, path, id, description, argumentHint, agent, model, subagent, body), errors, warnings);
    }

    private static string? Bounded(Dictionary<string, string> fields, string key, int maximum, List<string> errors)
    {
        if (!fields.TryGetValue(key, out var value)) return null;
        if (value.Length == 0 || value.Length > maximum)
        {
            errors.Add($"Frontmatter '{key}' must contain 1 to {maximum} characters.");
            return null;
        }
        return value;
    }

    private static bool TryReadValue(string raw, out string value, out string? error)
    {
        value = string.Empty;
        error = null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('"'))
        {
            var builder = new StringBuilder();
            for (var index = 1; index < trimmed.Length; index++)
            {
                var character = trimmed[index];
                if (character == '"')
                {
                    if (!RestIsComment(trimmed[(index + 1)..])) break;
                    value = builder.ToString();
                    return true;
                }
                if (character == '\\')
                {
                    if (index + 1 < trimmed.Length && trimmed[index + 1] is '"' or '\\')
                    {
                        builder.Append(trimmed[++index]);
                        continue;
                    }
                    error = "only \\\" and \\\\ escapes are supported in double-quoted values.";
                    return false;
                }
                builder.Append(character);
            }
            error = "the double-quoted value is not closed on its line.";
            return false;
        }
        if (trimmed.StartsWith('\''))
        {
            var builder = new StringBuilder();
            for (var index = 1; index < trimmed.Length; index++)
            {
                if (trimmed[index] != '\'')
                {
                    builder.Append(trimmed[index]);
                    continue;
                }
                if (index + 1 < trimmed.Length && trimmed[index + 1] == '\'')
                {
                    builder.Append('\'');
                    index++;
                    continue;
                }
                if (!RestIsComment(trimmed[(index + 1)..])) break;
                value = builder.ToString();
                return true;
            }
            error = "the single-quoted value is not closed on its line.";
            return false;
        }
        var comment = trimmed.IndexOf(" #", StringComparison.Ordinal);
        if (comment >= 0) trimmed = trimmed[..comment].TrimEnd();
        if (trimmed.Length == 0)
        {
            error = "the value is empty.";
            return false;
        }
        if ("[{>|&*!%@`".Contains(trimmed[0]))
        {
            error = "nested, multi-line and special YAML values are not supported; quote the value.";
            return false;
        }
        value = trimmed;
        return true;
    }

    private static bool RestIsComment(string rest)
    {
        var trimmed = rest.Trim();
        return trimmed.Length == 0 || trimmed.StartsWith('#');
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9_-]*)[ \t]*:(?:[ \t]+(.*)|)$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPattern();
}

internal sealed class CommandTemplateStore(IConfiguration configuration)
{
    internal const int MaximumTemplates = 200;

    // Instance configuration (spec 9.1): available to every authorized conversation, and running under the requesting
    // owner's scope. The creator is attribution only, so removing that account leaves the template in place.
    internal static readonly string SchemaSql = $$"""
        CREATE TABLE IF NOT EXISTS command_templates (
            id uuid PRIMARY KEY,
            created_by_user_id uuid,
            name text NOT NULL CHECK (name ~ '^[a-z0-9][a-z0-9_-]{0,31}$'),
            content text NOT NULL CHECK (octet_length(content) BETWEEN 1 AND {{CommandTemplateParser.MaximumBytes}}),
            revision integer NOT NULL DEFAULT 1 CHECK (revision >= 1),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT command_templates_name_key UNIQUE (name),
            CHECK (updated_at >= created_at)
        );
        """;

    /// <summary>Converts per-owner templates to the instance list, refusing when two accounts gave one name different content.</summary>
    internal static async Task MigrateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using (var schema = new NpgsqlCommand(SchemaSql, connection, transaction))
            await schema.ExecuteNonQueryAsync(cancellationToken);
        await using (var legacy = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='command_templates'::regclass AND attname='owner_user_id' AND NOT attisdropped)
            """, connection, transaction))
            if (await legacy.ExecuteScalarAsync(cancellationToken) is not true) return;
        var conflicts = new List<string>();
        await using (var conflict = new NpgsqlCommand("""
            SELECT 'Command template "' || name || '" has different content for ' || count(DISTINCT owner_user_id) || ' accounts ('
                || string_agg(DISTINCT owner_user_id::text, ', ') || ')'
            FROM command_templates GROUP BY name HAVING count(DISTINCT content) > 1 ORDER BY name
            """, connection, transaction))
        await using (var reader = await conflict.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) conflicts.Add(reader.GetString(0));
        if (conflicts.Count > 0) throw new InstanceScopeConflictException(conflicts);
        await using var convert = new NpgsqlCommand("""
            ALTER TABLE command_templates ADD COLUMN IF NOT EXISTS created_by_user_id uuid;
            UPDATE command_templates SET created_by_user_id=owner_user_id;
            DELETE FROM command_templates t USING command_templates kept
            WHERE t.name=kept.name AND (kept.created_at, kept.id) < (t.created_at, t.id);
            ALTER TABLE command_templates DROP COLUMN owner_user_id;
            ALTER TABLE command_templates ADD CONSTRAINT command_templates_name_key UNIQUE (name);
            """, connection, transaction);
        await convert.ExecuteNonQueryAsync(cancellationToken);
    }

    internal sealed record StoredTemplate(
        Guid Id, string Name, string Content, int Revision, DateTime CreatedAt, DateTime UpdatedAt);

    internal enum WriteStatus { Written, NotFound, Stale, Conflict, Limit }

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<IReadOnlyList<StoredTemplate>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id, name, content, revision, created_at, updated_at
            FROM command_templates ORDER BY name;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var templates = new List<StoredTemplate>();
        while (await reader.ReadAsync(cancellationToken)) templates.Add(Read(reader));
        return templates;
    }

    internal async Task<(WriteStatus Status, StoredTemplate? Template)> CreateAsync(
        Guid creatorUserId, string name, string content, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockInstanceAsync(connection, transaction, cancellationToken);
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM command_templates", connection, transaction))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaximumTemplates)
                return (WriteStatus.Limit, null);
        }
        await using var insert = new NpgsqlCommand("""
            INSERT INTO command_templates (id, created_by_user_id, name, content)
            VALUES (@id, @creator, @name, @content)
            ON CONFLICT (name) DO NOTHING
            RETURNING id, name, content, revision, created_at, updated_at;
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("creator", creatorUserId);
        insert.Parameters.AddWithValue("name", name);
        insert.Parameters.AddWithValue("content", content);
        StoredTemplate? created = null;
        await using (var reader = await insert.ExecuteReaderAsync(cancellationToken))
            if (await reader.ReadAsync(cancellationToken)) created = Read(reader);
        if (created is null) return (WriteStatus.Conflict, null);
        await transaction.CommitAsync(cancellationToken);
        return (WriteStatus.Written, created);
    }

    internal async Task<(WriteStatus Status, StoredTemplate? Template)> UpdateAsync(
        Guid id, string name, string content, int expectedRevision,
        CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockInstanceAsync(connection, transaction, cancellationToken);
        var revision = await LockRevisionAsync(connection, transaction, id, cancellationToken);
        if (revision is null) return (WriteStatus.NotFound, null);
        if (revision != expectedRevision) return (WriteStatus.Stale, null);
        await using (var conflict = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM command_templates WHERE name=@name AND id<>@id)",
            connection, transaction))
        {
            conflict.Parameters.AddWithValue("name", name);
            conflict.Parameters.AddWithValue("id", id);
            if ((bool)(await conflict.ExecuteScalarAsync(cancellationToken))!) return (WriteStatus.Conflict, null);
        }
        await using var update = new NpgsqlCommand("""
            UPDATE command_templates
            SET name=@name, content=@content, revision=revision + 1, updated_at=clock_timestamp()
            WHERE id=@id
            RETURNING id, name, content, revision, created_at, updated_at;
            """, connection, transaction);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("name", name);
        update.Parameters.AddWithValue("content", content);
        StoredTemplate updated;
        await using (var reader = await update.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            updated = Read(reader);
        }
        await transaction.CommitAsync(cancellationToken);
        return (WriteStatus.Written, updated);
    }

    internal async Task<WriteStatus> DeleteAsync(
        Guid id, int expectedRevision, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var revision = await LockRevisionAsync(connection, transaction, id, cancellationToken);
        if (revision is null) return WriteStatus.NotFound;
        if (revision != expectedRevision) return WriteStatus.Stale;
        await using var delete = new NpgsqlCommand(
            "DELETE FROM command_templates WHERE id=@id", connection, transaction);
        delete.Parameters.AddWithValue("id", id);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return WriteStatus.Written;
    }

    private static async Task<int?> LockRevisionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT revision FROM command_templates WHERE id=@id FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(cancellationToken) as int?;
    }

    // Creation counts and name changes are serialized for the instance.
    private static async Task LockInstanceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM harness_instance WHERE singleton FOR UPDATE", connection, transaction);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static StoredTemplate Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
        reader.GetDateTime(4), reader.GetDateTime(5));
}

internal sealed record CommandExecutionRoot(ExecutionRoot Root)
{
    internal Guid AgentId => Root.AgentId;
    internal string ServerPath => Root.ServerPath;
}

// The one place a command's execution root is derived: the conversation's resolved
// execution root (agent workspace, or the coding worktree). The resolver is created
// on first use, so command paths that never reach a root (control commands) do not
// depend on workspace configuration. A coding conversation's pending worktree (one
// created by a channel binding, or whose creation failed) is created first, exactly as
// before a run, so its templates are the branch's own files.
internal sealed class CommandExecutionRoots(Lazy<ExecutionRootResolver> roots, Lazy<CodingRunHooks>? coding = null)
{
    internal async Task<CommandExecutionRoot> ResolveAsync(CommandRoute route, CancellationToken cancellationToken)
    {
        var resolver = roots.Value;
        var root = await resolver.ResolveAsync(route.OwnerUserId, route.AgentId, route.ConversationId, cancellationToken);
        if (coding is not null) await coding.Value.EnsureWorktreeAsync(route.OwnerUserId, root, cancellationToken);
        return new(resolver.Prepare(root));
    }
}

internal sealed class CommandTemplateSet(
    IReadOnlyList<CommandTemplate> templates,
    IReadOnlyList<CommandDiagnostic> diagnostics,
    CommandTemplateExpander expander,
    McpPromptCatalog? mcpPrompts = null)
{
    internal IReadOnlyList<CommandTemplate> Templates { get; } = templates;
    internal IReadOnlyList<CommandDiagnostic> Diagnostics { get; } = diagnostics;

    internal CommandDefinition Definition(CommandTemplate template) => new(
        template.Name,
        template.Description ?? (template.Path is null ? "Global command template" : $"Template from {template.Path}"),
        CommandKind.Turn,
        template.Mcp is null
            ? (invocation, cancellationToken) => expander.ExpandAsync(template, invocation, cancellationToken)
            : (invocation, cancellationToken) => mcpPrompts!.ExpandAsync(template, invocation, cancellationToken),
        template.ArgumentHint is null ? null : new("arguments", template.Mcp is null ? "Template arguments" : "Prompt arguments",
            template.ArgumentHint),
        Template: template);
}

internal sealed class CommandTemplateCatalog(
    CommandTemplateStore store,
    CommandExecutionRoots roots,
    CommandTemplateExpander expander,
    McpPromptCatalog? mcpPrompts = null)
{
    internal const int MaximumDirectoryEntries = 100;

    internal static readonly IReadOnlyList<(string Source, string Directory)> FileSources =
    [
        (CommandSources.Workspace, ".harness/commands"),
        (CommandSources.OpenCode, ".opencode/command"),
        (CommandSources.Claude, ".claude/commands"),
    ];

    internal async Task<CommandDefinition?> FindAsync(
        CommandRoute route, CommandRegistry registry, string name, CancellationToken cancellationToken)
    {
        var set = await LoadAsync(route, registry, cancellationToken);
        return set.Templates.FirstOrDefault(template => template.Name == name) is { } found
            ? set.Definition(found) : null;
    }

    internal async Task<CommandTemplateSet> LoadAsync(
        CommandRoute route, CommandRegistry registry, CancellationToken cancellationToken)
    {
        var diagnostics = new List<CommandDiagnostic>();
        var effective = new Dictionary<string, CommandTemplate>(StringComparer.Ordinal);

        void Offer(CommandTemplateParse parsed, string source, string? path, string name)
        {
            foreach (var warning in parsed.Warnings)
                diagnostics.Add(CommandDiagnostic.Warning(source, path, name, warning));
            if (parsed.Template is not { } template)
            {
                foreach (var error in parsed.Errors)
                    diagnostics.Add(CommandDiagnostic.Error(source, path, name, error));
                return;
            }
            if (registry.IsReserved(template.Name))
                diagnostics.Add(CommandDiagnostic.Warning(source, path, name,
                    $"Shadowed by the built-in /{template.Name}; built-in commands cannot be replaced."));
            else if (effective.TryGetValue(template.Name, out var winner))
                diagnostics.Add(CommandDiagnostic.Warning(source, path, name,
                    $"Shadowed by /{template.Name} from {winner.Path ?? (winner.Mcp is { } mcp
                        ? $"MCP server '{mcp.ServerName}'" : "the global templates")}."));
            else
                effective.Add(template.Name, template);
        }

        foreach (var stored in await store.ListAsync(cancellationToken))
            Offer(CommandTemplateParser.Parse(stored.Name, CommandSources.Global, null, stored.Id, stored.Content),
                CommandSources.Global, null, stored.Name);

        if (mcpPrompts is not null)
        {
            var (prompts, problems) = await mcpPrompts.LoadAsync(route, cancellationToken);
            diagnostics.AddRange(problems);
            foreach (var prompt in prompts)
                Offer(new(prompt, [], []), CommandSources.Mcp, null, prompt.Name);
        }

        var root = await roots.ResolveAsync(route, cancellationToken);
        foreach (var (source, directory) in FileSources)
            foreach (var file in ReadDirectory(root.ServerPath, source, directory, diagnostics, cancellationToken))
                Offer(CommandTemplateParser.Parse(file.Name, source, file.Path, null, file.Content),
                    source, file.Path, file.Name);

        return new(effective.Values.OrderBy(template => template.Name, StringComparer.Ordinal).ToArray(),
            diagnostics, expander, mcpPrompts);
    }

    internal sealed record TemplateFile(string Name, string Path, string Content);

    // Reads <root>/<directory>/*.md with the file tools' confinement: beneath the root,
    // no symbolic links, regular files only. A missing directory is not a diagnostic.
    internal static List<TemplateFile> ReadDirectory(
        string root, string source, string directory, List<CommandDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var files = new List<TemplateFile>();
        // The first MaximumDirectoryEntries names (ordinal) are kept while enumerating, in a
        // max-heap of that size: memory stays bounded however large the directory is, and the
        // choice does not depend on the file system's enumeration order.
        var kept = new PriorityQueue<(string Name, FileAttributes Attributes), string>(
            MaximumDirectoryEntries + 1, Comparer<string>.Create((left, right) => string.CompareOrdinal(right, left)));
        var total = 0;
        try
        {
            using var descriptor = WorkspaceFileSystem.OpenDirectory(root, directory);
            foreach (var entry in new DirectoryInfo($"/proc/self/fd/{descriptor.DangerousGetHandle().ToInt32()}")
                         .EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                total++;
                if (kept.Count < MaximumDirectoryEntries) kept.Enqueue((entry.Name, entry.Attributes), entry.Name);
                else if (string.CompareOrdinal(entry.Name, kept.Peek().Name) < 0)
                    kept.EnqueueDequeue((entry.Name, entry.Attributes), entry.Name);
            }
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { return files; }
        catch (IOException exception) when (WorkspaceFileSystem.IsSymbolicLinkRefusal(exception))
        {
            diagnostics.Add(CommandDiagnostic.Error(source, directory, null,
                "The directory or one of its parents is a symbolic link; command templates are read only from real directories inside the workspace."));
            return files;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(CommandDiagnostic.Error(source, directory, null,
                "The directory could not be read safely (" + TextBounds.BoundDiagnostic(exception.Message, 200) + ")."));
            return files;
        }
        if (total > MaximumDirectoryEntries)
            diagnostics.Add(CommandDiagnostic.Warning(source, directory, null,
                $"Only the first {MaximumDirectoryEntries} of {total} entries (by name) were read."));
        var entries = new (string Name, FileAttributes Attributes)[kept.Count];
        for (var index = entries.Length - 1; index >= 0; index--) entries[index] = kept.Dequeue();
        foreach (var (entryName, attributes) in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = $"{directory}/{entryName}";
            var name = entryName.EndsWith(".md", StringComparison.Ordinal) ? entryName[..^3] : null;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                diagnostics.Add(CommandDiagnostic.Error(source, path, name,
                    "Symbolic links are not read; command templates must be regular files."));
                continue;
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                diagnostics.Add(CommandDiagnostic.Warning(source, path, null,
                    "Subdirectories are not scanned; place templates directly in the commands directory."));
                continue;
            }
            if (name is null)
            {
                diagnostics.Add(CommandDiagnostic.Warning(source, path, null,
                    "Ignored: only files ending in .md define commands."));
                continue;
            }
            try
            {
                using var stream = WorkspaceFileSystem.OpenFileForRead(path, root);
                var buffer = new byte[CommandTemplateParser.MaximumBytes + 1];
                var length = 0;
                int read;
                while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
                    length += read;
                if (length > CommandTemplateParser.MaximumBytes)
                {
                    diagnostics.Add(CommandDiagnostic.Error(source, path, name,
                        $"The template exceeds {CommandTemplateParser.MaximumBytes} bytes."));
                    continue;
                }
                string content;
                try { content = new UTF8Encoding(false, true).GetString(buffer, 0, length); }
                catch (DecoderFallbackException)
                {
                    diagnostics.Add(CommandDiagnostic.Error(source, path, name, "The template is not valid UTF-8 text."));
                    continue;
                }
                files.Add(new(name, path, content));
            }
            catch (IOException exception) when (WorkspaceFileSystem.IsSymbolicLinkRefusal(exception))
            {
                diagnostics.Add(CommandDiagnostic.Error(source, path, name,
                    "Symbolic links are not read; command templates must be regular files."));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add(CommandDiagnostic.Error(source, path, name,
                    "The template could not be read safely (" + TextBounds.BoundDiagnostic(exception.Message, 200) + ")."));
            }
        }
        return files;
    }
}
