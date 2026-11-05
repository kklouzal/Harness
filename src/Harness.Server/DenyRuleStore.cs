using Npgsql;
using NpgsqlTypes;

internal sealed record DenyRuleInput(
    DenyRuleScope Scope,
    Guid? ProjectId,
    Guid? AgentId,
    DenyRuleDefinition Definition,
    bool Enabled,
    int? Position);

internal enum DenyRuleMutationStatus
{
    Succeeded,
    NotFound,
    Conflict,
    LimitReached,
}

internal sealed record DenyRuleMutation(DenyRuleMutationStatus Status, DenyRule? Rule = null);

/// <summary>A rule Harness seeds once per owner (global) or per project; seeded rows are ordinary, editable rules.</summary>
internal sealed record DenyRuleDefault(string Key, DenyRuleKind Kind, DenyRuleEffect Effect, PathAccess? Access, string Pattern, string Note);

internal static class DenyRuleDefaults
{
    internal static readonly IReadOnlyList<DenyRuleDefault> Global =
    [
        new("force-push", DenyRuleKind.Shell, DenyRuleEffect.Deny, null,
            "git * push * {--force*,-f*,-[!-]*f*,+*} *",
            "Force-pushing rewrites published history. Push normally, or ask the user to do it."),
        new("git-internals-write", DenyRuleKind.Path, DenyRuleEffect.Deny, PathAccess.Write, ".git",
            "Change repository internals only through git commands, not by editing or deleting files under .git."),
        new("rm-root", DenyRuleKind.Shell, DenyRuleEffect.Deny, null,
            "rm * -*[rR]* * {.,./,\\*,./\\*}",
            "Recursively deleting the workspace root destroys the whole workspace. Delete specific paths instead."),
    ];

    /// <summary>
    /// Defaults for a coding project (its worktrees belong to one conversation branch each).
    /// The projects module seeds them with <see cref="DenyRuleStore.SeedProjectDefaultsAsync"/>
    /// in the transaction that creates the project.
    /// </summary>
    internal static readonly IReadOnlyList<DenyRuleDefault> Project =
    [
        new("branch-checkout", DenyRuleKind.Shell, DenyRuleEffect.Deny, null, "git checkout *",
            "A coding conversation stays on its own branch; Harness manages branches. Use 'git restore <path>' or 'git checkout -- <path>' to restore files."),
        new("branch-checkout-paths", DenyRuleKind.Shell, DenyRuleEffect.Allow, null, "git checkout * -- *",
            "Restoring files with 'git checkout [<commit>] -- <path>' does not switch branches."),
        new("branch-switch", DenyRuleKind.Shell, DenyRuleEffect.Deny, null, "git switch *",
            "A coding conversation stays on its own branch; Harness manages branches."),
    ];
}

/// <summary>
/// Owner-scoped deny rules (Settings → Rules). Rows are revisioned; defaults are seeded
/// once per owner and per project and remain editable or deletable afterwards.
/// </summary>
internal sealed class DenyRuleStore(IConfiguration configuration)
{
    internal const int MaxRulesPerOwner = 1000;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

    // project_id references projects through deny_rules_project_fk (ON DELETE CASCADE), which
    // the projects module (CodingSchema) adds after creating its table.
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS deny_rules (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            scope text NOT NULL CHECK (scope IN ('global', 'project', 'agent')),
            project_id uuid,
            agent_id uuid,
            kind text NOT NULL CHECK (kind IN ('tool', 'shell', 'path', 'network')),
            effect text NOT NULL CHECK (effect IN ('deny', 'allow', 'ask')),
            access text CHECK (access IN ('read', 'write', 'read_write')),
            pattern text NOT NULL CHECK (char_length(pattern) BETWEEN 1 AND 1000 AND pattern = btrim(pattern)),
            note text NOT NULL DEFAULT '' CHECK (char_length(note) <= 2000),
            enabled boolean NOT NULL DEFAULT true,
            position integer NOT NULL,
            default_key text CHECK (default_key IS NULL OR char_length(default_key) BETWEEN 1 AND 100),
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT deny_rules_scope_target_check CHECK (
                (scope = 'global' AND project_id IS NULL AND agent_id IS NULL)
                OR (scope = 'project' AND project_id IS NOT NULL AND agent_id IS NULL)
                OR (scope = 'agent' AND agent_id IS NOT NULL AND project_id IS NULL)),
            CONSTRAINT deny_rules_path_access_check CHECK ((kind = 'path') = (access IS NOT NULL)),
            FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS deny_rules_owner_scope_idx
            ON deny_rules (owner_user_id, scope, project_id, agent_id, position);
        CREATE TABLE IF NOT EXISTS deny_rule_seeds (
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            target text NOT NULL CHECK (target = 'global' OR target ~ '^project:[0-9a-f-]{36}$'),
            default_key text NOT NULL,
            seeded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (owner_user_id, target, default_key)
        );
        """;

    private const string Columns = """
        id, scope, project_id, agent_id, kind, effect, access, pattern, note, enabled, position,
        default_key, revision, created_at, updated_at
        """;

    /// <summary>Creates the tables and seeds global defaults that each owner has not been given yet.</summary>
    internal static async Task MigrateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using (var schema = new NpgsqlCommand(SchemaSql, connection, transaction))
            await schema.ExecuteNonQueryAsync(cancellationToken);
        foreach (var rule in DenyRuleDefaults.Global)
            await SeedAsync(connection, transaction, null, null, rule, cancellationToken);
    }

    /// <summary>Seeds the coding-project defaults once for a new project (projects module hook).</summary>
    internal static async Task SeedProjectDefaultsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        foreach (var rule in DenyRuleDefaults.Project)
            await SeedAsync(connection, transaction, ownerUserId, projectId, rule, cancellationToken);
    }

    /// <summary>
    /// Seeds one default for one owner and project, or (with no owner) globally for every
    /// owner. The seed marker survives deletion of the row, so a removed default stays removed;
    /// defaults added by later releases are seeded once.
    /// </summary>
    private static async Task SeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid? ownerUserId, Guid? projectId, DenyRuleDefault rule, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH marked AS (
                INSERT INTO deny_rule_seeds (owner_user_id, target, default_key)
                SELECT id, @target, @key FROM users WHERE @owner IS NULL OR id=@owner
                ON CONFLICT DO NOTHING
                RETURNING owner_user_id)
            INSERT INTO deny_rules (id, owner_user_id, scope, project_id, agent_id, kind, effect, access,
                pattern, note, enabled, position, default_key)
            SELECT gen_random_uuid(), marked.owner_user_id, @scope, @project, NULL, @kind, @effect, @access,
                @pattern, @note, true,
                COALESCE((SELECT max(existing.position) FROM deny_rules existing
                    WHERE existing.owner_user_id=marked.owner_user_id AND existing.scope=@scope
                      AND existing.project_id IS NOT DISTINCT FROM @project), 0) + 1,
                @key
            FROM marked;
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlDbType.Uuid) { Value = (object?)ownerUserId ?? DBNull.Value });
        command.Parameters.AddWithValue("target", projectId is { } project ? $"project:{project:D}" : "global");
        command.Parameters.AddWithValue("key", rule.Key);
        command.Parameters.AddWithValue("scope", projectId is null ? "global" : "project");
        command.Parameters.Add(new NpgsqlParameter("project", NpgsqlDbType.Uuid) { Value = (object?)projectId ?? DBNull.Value });
        command.Parameters.AddWithValue("kind", DenyRuleNames.Kind(rule.Kind));
        command.Parameters.AddWithValue("effect", DenyRuleNames.Effect(rule.Effect));
        command.Parameters.Add(new NpgsqlParameter("access", NpgsqlDbType.Text) { Value = (object?)DenyRuleNames.Access(rule.Access) ?? DBNull.Value });
        command.Parameters.AddWithValue("pattern", rule.Pattern);
        command.Parameters.AddWithValue("note", rule.Note);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<IReadOnlyList<DenyRule>> ListAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM deny_rules WHERE owner_user_id=@owner
            ORDER BY CASE scope WHEN 'global' THEN 0 WHEN 'project' THEN 1 ELSE 2 END,
                project_id, agent_id, position, created_at, id;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await ReadAsync(command, cancellationToken);
    }

    /// <summary>The enabled rules that apply to one agent (and project, when coding), in evaluation order.</summary>
    internal async Task<IReadOnlyList<DenyRule>> LoadApplicableAsync(Guid ownerUserId, Guid? agentId, Guid? projectId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {Columns} FROM deny_rules
            WHERE owner_user_id=@owner AND enabled
              AND (scope='global'
                   OR (scope='agent' AND agent_id=@agent)
                   OR (scope='project' AND project_id=@project))
            ORDER BY position, created_at, id;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Uuid) { Value = (object?)agentId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("project", NpgsqlDbType.Uuid) { Value = (object?)projectId ?? DBNull.Value });
        return await ReadAsync(command, cancellationToken);
    }

    internal async Task<bool> AgentExistsAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner)", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal async Task<DenyRuleMutation> CreateAsync(Guid ownerUserId, DenyRuleInput input, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Serialize this owner's rule writes so the count bound and default positions are exact.
        if (!await LockOwnerAsync(connection, transaction, ownerUserId, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        if (input.AgentId is { } agent && !await AgentExistsAsync(connection, transaction, ownerUserId, agent, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        if (input.ProjectId is { } project && !await ProjectExistsAsync(connection, transaction, ownerUserId, project, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM deny_rules WHERE owner_user_id=@owner", connection, transaction))
        {
            count.Parameters.AddWithValue("owner", ownerUserId);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaxRulesPerOwner)
                return new(DenyRuleMutationStatus.LimitReached);
        }
        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO deny_rules (id, owner_user_id, scope, project_id, agent_id, kind, effect, access,
                pattern, note, enabled, position)
            VALUES (@id, @owner, @scope, @project, @agent, @kind, @effect, @access, @pattern, @note, @enabled,
                COALESCE(@position, COALESCE((SELECT max(position) FROM deny_rules
                    WHERE owner_user_id=@owner AND scope=@scope
                      AND project_id IS NOT DISTINCT FROM @project AND agent_id IS NOT DISTINCT FROM @agent), 0) + 1));
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            AddInputParameters(insert, ownerUserId, input);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        var rule = await GetAsync(connection, transaction, ownerUserId, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(DenyRuleMutationStatus.Succeeded, rule);
    }

    internal async Task<DenyRuleMutation> UpdateAsync(Guid ownerUserId, Guid ruleId, long expectedRevision,
        DenyRuleInput input, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockOwnerAsync(connection, transaction, ownerUserId, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        var current = await GetAsync(connection, transaction, ownerUserId, ruleId, cancellationToken);
        if (current is null) return new(DenyRuleMutationStatus.NotFound);
        if (input.AgentId is { } agent && !await AgentExistsAsync(connection, transaction, ownerUserId, agent, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        if (input.ProjectId is { } project && !await ProjectExistsAsync(connection, transaction, ownerUserId, project, cancellationToken))
            return new(DenyRuleMutationStatus.NotFound);
        if (current.Revision != expectedRevision) return new(DenyRuleMutationStatus.Conflict, current);
        var moved = current.Scope != input.Scope || current.ProjectId != input.ProjectId || current.AgentId != input.AgentId;
        await using (var update = new NpgsqlCommand("""
            UPDATE deny_rules
            SET scope=@scope, project_id=@project, agent_id=@agent, kind=@kind, effect=@effect, access=@access,
                pattern=@pattern, note=@note, enabled=@enabled,
                position=COALESCE(@position, CASE WHEN @moved THEN COALESCE((SELECT max(other.position) FROM deny_rules other
                    WHERE other.owner_user_id=@owner AND other.scope=@scope
                      AND other.project_id IS NOT DISTINCT FROM @project
                      AND other.agent_id IS NOT DISTINCT FROM @agent AND other.id<>@id), 0) + 1 ELSE position END),
                revision=revision + 1, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", ruleId);
            update.Parameters.AddWithValue("moved", moved);
            AddInputParameters(update, ownerUserId, input);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        var rule = await GetAsync(connection, transaction, ownerUserId, ruleId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(DenyRuleMutationStatus.Succeeded, rule);
    }

    internal async Task<DenyRuleMutationStatus> DeleteAsync(Guid ownerUserId, Guid ruleId, long? expectedRevision,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH target AS (
                SELECT id, revision FROM deny_rules WHERE id=@id AND owner_user_id=@owner FOR UPDATE),
            deleted AS (
                DELETE FROM deny_rules rule USING target
                WHERE rule.id=target.id AND (@expected IS NULL OR target.revision=@expected)
                RETURNING 1)
            SELECT (SELECT count(*) FROM target), (SELECT count(*) FROM deleted);
            """, connection);
        command.Parameters.AddWithValue("id", ruleId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add(new NpgsqlParameter("expected", NpgsqlDbType.Bigint) { Value = (object?)expectedRevision ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetInt64(0) == 0) return DenyRuleMutationStatus.NotFound;
        return reader.GetInt64(1) == 0 ? DenyRuleMutationStatus.Conflict : DenyRuleMutationStatus.Succeeded;
    }

    private static async Task<bool> LockOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<bool> AgentExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner FOR SHARE)", connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    // Project rules reference the owner's own project (deny_rules_project_fk cascades its deletion).
    private static async Task<bool> ProjectExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM projects WHERE id=@project AND owner_user_id=@owner FOR SHARE)", connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("project", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static void AddInputParameters(NpgsqlCommand command, Guid ownerUserId, DenyRuleInput input)
    {
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("scope", DenyRuleNames.Scope(input.Scope));
        command.Parameters.Add(new NpgsqlParameter("project", NpgsqlDbType.Uuid) { Value = (object?)input.ProjectId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Uuid) { Value = (object?)input.AgentId ?? DBNull.Value });
        command.Parameters.AddWithValue("kind", DenyRuleNames.Kind(input.Definition.Kind));
        command.Parameters.AddWithValue("effect", DenyRuleNames.Effect(input.Definition.Effect));
        command.Parameters.Add(new NpgsqlParameter("access", NpgsqlDbType.Text) { Value = (object?)DenyRuleNames.Access(input.Definition.Access) ?? DBNull.Value });
        command.Parameters.AddWithValue("pattern", input.Definition.Pattern);
        command.Parameters.AddWithValue("note", input.Definition.Note);
        command.Parameters.AddWithValue("enabled", input.Enabled);
        command.Parameters.Add(new NpgsqlParameter("position", NpgsqlDbType.Integer) { Value = (object?)input.Position ?? DBNull.Value });
    }

    private static async Task<DenyRule?> GetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid ruleId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM deny_rules WHERE id=@id AND owner_user_id=@owner", connection, transaction);
        command.Parameters.AddWithValue("id", ruleId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (await ReadAsync(command, cancellationToken)).SingleOrDefault();
    }

    private static async Task<IReadOnlyList<DenyRule>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var rules = new List<DenyRule>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rules.Add(new(
                reader.GetGuid(0),
                DenyRuleNames.ParseScope(reader.GetString(1)) ?? throw new InvalidOperationException("Stored deny rule has an unknown scope."),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                DenyRuleNames.ParseKind(reader.GetString(4)) ?? throw new InvalidOperationException("Stored deny rule has an unknown kind."),
                DenyRuleNames.ParseEffect(reader.GetString(5)) ?? throw new InvalidOperationException("Stored deny rule has an unknown effect."),
                reader.IsDBNull(6) ? null : DenyRuleNames.ParseAccess(reader.GetString(6)),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetBoolean(9),
                reader.GetInt32(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetInt64(12),
                reader.GetDateTime(13),
                reader.GetDateTime(14)));
        }
        return rules;
    }
}
