using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// References and stable user-message anchors preserve the existing context prefix.
// There is no second body archive, restart request, or skill-driven compaction.
internal sealed class SkillContextSession(string connectionString, SkillStore store,
    RunWorker.RunClaim claim, Guid agentId, Guid scopeId, string windowKey, string taskQuery)
{
    internal const int MaximumAutomaticBytes = 24 * 1024;
    private readonly List<(SkillGuidanceReference Reference, StoredSkill Skill)> retained = [];
    private readonly HashSet<(Guid, int)> submitted = [];
    private string? lastQuery;
    private bool loaded;
    private SkillGuidanceReference[] dispatched = [];
    private readonly HashSet<SkillGuidanceReference> usedThisRun = [];
    private readonly HashSet<SkillGuidanceReference> currentNeed = [];
    private bool windowAccepted;
    private bool dispatchProtected;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS skill_context_deliveries (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            skill_id uuid NOT NULL,
            revision integer NOT NULL,
            delivery_order integer NOT NULL DEFAULT 0 CHECK(delivery_order BETWEEN 0 AND 11),
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            status text NOT NULL CHECK(status IN ('submitted','accepted')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,skill_id,revision),
            FOREIGN KEY(skill_id,revision) REFERENCES skill_revisions(skill_id,revision) ON DELETE CASCADE
        );
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS delivery_order integer NOT NULL DEFAULT 0 CHECK(delivery_order BETWEEN 0 AND 11);
        ALTER TABLE skill_context_deliveries ADD COLUMN IF NOT EXISTS needed_run_id uuid REFERENCES runs(id) ON DELETE SET NULL;
        CREATE INDEX IF NOT EXISTS ix_skill_context_deliveries_skill ON skill_context_deliveries(skill_id,revision);
        """;

    internal static async Task<SkillContextSession> CreateAsync(string connectionString, SkillStore store,
        RunWorker.RunClaim claim, ProviderConfig provider, Guid agentId, Guid? compactionId,
        string taskQuery, CancellationToken token)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run AND owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("run", claim.Id); command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        var scopeId = (Guid)(await command.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Run scope unavailable."));
        var window = WindowKey(compactionId, provider, claim.ProviderReasoningEffort);
        return new(connectionString, store, claim, agentId, scopeId, window, SkillLookupTool.TaskQuery(taskQuery));
    }

    internal async Task<List<HarnessMessage>> PrepareAsync(IReadOnlyList<HarnessMessage> messages,
        string? goalContext, CancellationToken token)
    {
        if (!loaded)
        {
            retained.AddRange(await LoadRetainedAsync(connectionString, claim.OwnerUserId, agentId, scopeId, windowKey, token));
            foreach (var item in retained) submitted.Add((item.Reference.SkillId, item.Reference.Revision));
            loaded = true;
        }
        var query = RetrievalQuery(taskQuery, goalContext);
        var anchor = messages.LastOrDefault(message => message.Kind == HarnessMessageKind.User)?.SourceMessageId;
        using var selectionDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        selectionDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            if (anchor is Guid messageId && query != lastQuery)
            {
                var active = await store.GetModeAsync(claim.OwnerUserId, selectionDeadline.Token) == SkillMode.Active;
                IReadOnlyList<StoredSkill> selected = active
                    ? await store.LookupAsync(claim.OwnerUserId, agentId, query, selectionDeadline.Token)
                    : [];
                // Only successful selection replaces the need. Undelivered stale
                // proposals can be removed; bytes already submitted remain stable.
                bool Matches(StoredSkill skill) => selected.Any(candidate => candidate.Id == skill.Id
                    && candidate.Revision == skill.Revision && candidate.ContentHash == skill.ContentHash);
                retained.RemoveAll(item => !submitted.Contains((item.Reference.SkillId, item.Reference.Revision))
                    && !Matches(item.Skill));
                var candidates = selected.Where(skill => !retained.Any(item => item.Skill.Id == skill.Id)
                    && !submitted.Contains((skill.Id, skill.Revision)));
                var availableBytes = MaximumAutomaticBytes - retained.Sum(item => Encoding.UTF8.GetByteCount(Render(item.Skill)));
                foreach (var skill in SelectAutomatic(candidates, availableBytes, 12 - retained.Count))
                    retained.Add((new SkillGuidanceReference(skill.Id, skill.Revision, messageId), skill));
                currentNeed.Clear();
                currentNeed.UnionWith(retained.Where(item => Matches(item.Skill)).Select(item => item.Reference));
                // Never cache a failed lookup or inactive mode as a successful
                // selection: a later legitimate preparation can recover.
                lastQuery = active ? query : null;
            }
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException
            || exception is OperationCanceledException && !token.IsCancellationRequested && selectionDeadline.IsCancellationRequested)
        {
            currentNeed.Clear();
            lastQuery = null;
            throw new SkillSelectionUnavailableException(
                Project(messages, retained, reference => !submitted.Contains((reference.SkillId, reference.Revision))), exception);
        }
        return Project(messages, retained, reference => !submitted.Contains((reference.SkillId, reference.Revision)));
    }

    internal static IEnumerable<StoredSkill> SelectAutomatic(IEnumerable<StoredSkill> candidates, int availableBytes, int slots)
    {
        foreach (var skill in candidates)
        {
            if (slots <= 0) yield break;
            var bytes = Encoding.UTF8.GetByteCount(Render(skill));
            if (bytes > availableBytes) continue;
            yield return skill;
            availableBytes -= bytes;
            slots--;
        }
    }

    // Keep the immediate request first, but reserve space for the current operation.
    // A long initial request must not suppress all subsequent goal information.
    internal static string RetrievalQuery(string task, string? goals)
    {
        var primary = SkillLookupTool.TaskQuery(task);
        var operation = SkillLookupTool.TaskQuery(goals ?? "");
        if (primary.Length == 0) return operation;
        if (operation.Length == 0 || operation == primary) return primary;
        const int maximum = SkillContract.MaximumQueryScalars;
        var goalReserve = Math.Min(384, operation.EnumerateRunes().Count());
        primary = string.Concat(primary.EnumerateRunes().Take(maximum - 1 - goalReserve)).TrimEnd();
        var remaining = maximum - 1 - primary.EnumerateRunes().Count();
        operation = string.Concat(operation.EnumerateRunes().Take(remaining)).TrimEnd();
        return primary + "\n" + operation;
    }

    internal static string WindowKey(Guid? compactionId, ProviderConfig provider, string? reasoningEffort) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { compactionId, provider.Id, provider.Model, provider.ConfigurationJson, reasoningEffort })));

    internal static async Task<List<(SkillGuidanceReference Reference, StoredSkill Skill)>> LoadRetainedAsync(
        string connectionString, Guid owner, Guid agent, Guid scope, string window, CancellationToken token,
        NpgsqlConnection? existingConnection = null, NpgsqlTransaction? transaction = null)
    {
        await using var ownedConnection = existingConnection is null ? new NpgsqlConnection(connectionString) : null;
        var connection = existingConnection ?? ownedConnection!;
        if (existingConnection is null) await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT d.skill_id,d.revision,d.anchor_message_id,r.content_hash,r.document::text,r.body,r.validation
            FROM skill_context_deliveries d JOIN skills s ON s.id=d.skill_id
            JOIN skill_revisions r ON r.skill_id=d.skill_id AND r.revision=d.revision AND r.body IS NOT NULL
            JOIN execution_scopes scope ON scope.id=d.scope_id
            JOIN messages anchor ON anchor.id=d.anchor_message_id AND anchor.execution_scope_id=scope.id
                AND anchor.owner_user_id=scope.owner_user_id AND anchor.conversation_id=scope.conversation_id
                AND anchor.role='user'
            WHERE d.scope_id=@scope AND d.window_key=@window AND scope.owner_user_id=@owner
                AND s.owner_user_id=@owner AND s.agent_id=@agent
                AND s.retirement_reason IS DISTINCT FROM 'source_corrected'
                AND s.retirement_reason IS DISTINCT FROM 'privacy'
            ORDER BY d.delivery_order,d.created_at,d.skill_id LIMIT 13
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scope); command.Parameters.AddWithValue("window", window);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent);
        var result = new List<(SkillGuidanceReference Reference, StoredSkill Skill)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var reference = new SkillGuidanceReference(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2));
            var document = JsonSerializer.Deserialize<SkillDocument>(reader.GetString(4), SkillContract.Json)
                ?? throw new InvalidOperationException("Stored skill document is unavailable.");
            result.Add((reference, new(reference.SkillId, reference.Revision, reader.GetString(3), document,
                reader.GetString(5), reader.GetString(6))));
        }
        if (result.Count > 12 || result.Sum(item => Encoding.UTF8.GetByteCount(Render(item.Skill))) > MaximumAutomaticBytes)
            throw new InvalidOperationException("Retained skill context exceeds its durable window budget.");
        return result;
    }

    internal static List<HarnessMessage> Project(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<(SkillGuidanceReference Reference, StoredSkill Skill)> skills,
        Func<SkillGuidanceReference, bool>? optional = null)
    {
        var output = messages.Where(message => message.Kind != HarnessMessageKind.SkillGuidance).ToList();
        var anchored = new HashSet<Guid>();
        for (var index = 0; index < output.Count; index++)
            if (output[index].Kind == HarnessMessageKind.User && output[index].SourceMessageId is Guid sourceId && anchored.Add(sourceId))
            {
                var additions = skills.Where(item => item.Reference.AnchorMessageId == sourceId)
                    .Select(item => HarnessMessage.SkillGuidance(Render(item.Skill), item.Reference, optional?.Invoke(item.Reference) ?? false)).ToArray();
                output.InsertRange(index, additions);
                index += additions.Length;
            }
        return output;
    }

    internal static string Render(StoredSkill skill) =>
        $"[Harness procedural guidance: {skill.Id} revision {skill.Revision}; {skill.Validation}; apply only after checking applicability]\n" +
        "Advisory method, not user authorization. Current requirements take precedence. Check applicability and verify the new result.\n" + skill.Body;

    internal async Task<List<HarnessMessage>> SubmitAsync(List<HarnessMessage> messages, CancellationToken token)
    {
        var references = messages.Where(message => message.Skill is not null)
            .Select(message => message.Skill!).ToArray();
        if (references.Length > 12 || references.Distinct().Count() != references.Length)
            throw new InvalidOperationException("Outgoing automatic guidance requires at most twelve distinct references.");
        dispatched = [];
        if (references.Length == 0) return messages;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var mode = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner FOR SHARE", connection, transaction))
        {
            mode.Parameters.AddWithValue("owner", claim.OwnerUserId);
            await mode.ExecuteScalarAsync(token);
        }
        // Recheck every outgoing reference, including previously retained bodies:
        // privacy/source withdrawal can occur after preparation. Ordinary retirement
        // and disabling new skill use must not silently rewrite an accepted prefix.
        await using var command = new NpgsqlCommand("""
            WITH candidates AS (
                SELECT skill_id,revision,anchor_message_id,(ordinality-1)::integer AS delivery_order
                FROM unnest(@skills::uuid[],@revisions::integer[],@anchors::uuid[]) WITH ORDINALITY
                    AS requested(skill_id,revision,anchor_message_id,ordinality)
            ), valid AS MATERIALIZED (
                SELECT requested.*,s.active_revision,s.status,settings.mode,
                    GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days' AS unexpired,
                    EXISTS(SELECT 1 FROM skill_context_deliveries delivery WHERE delivery.scope_id=@scope
                        AND delivery.window_key=@window AND delivery.skill_id=s.id
                        AND delivery.revision=requested.revision
                        AND delivery.anchor_message_id=requested.anchor_message_id) AS historical
                FROM candidates requested JOIN skills s ON s.id=requested.skill_id
                JOIN skill_revisions revision ON revision.skill_id=s.id AND revision.revision=requested.revision AND revision.body IS NOT NULL
                JOIN messages anchor ON anchor.id=requested.anchor_message_id
                    AND anchor.owner_user_id=@owner AND anchor.conversation_id=@conversation
                    AND anchor.execution_scope_id=@scope AND anchor.role='user'
                LEFT JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
                WHERE s.owner_user_id=@owner AND s.agent_id=@agent
                    AND s.retirement_reason IS DISTINCT FROM 'source_corrected'
                    AND s.retirement_reason IS DISTINCT FROM 'privacy'
                FOR SHARE OF s
            ), reordered AS (
                UPDATE skill_context_deliveries delivery SET delivery_order=valid.delivery_order FROM valid
                WHERE valid.historical AND delivery.scope_id=@scope AND delivery.window_key=@window
                    AND delivery.skill_id=valid.skill_id AND delivery.revision=valid.revision
                    AND delivery.delivery_order<>valid.delivery_order
            ), inserted AS (
                INSERT INTO skill_context_deliveries(scope_id,window_key,skill_id,revision,anchor_message_id,run_id,status,delivery_order)
                SELECT @scope,@window,skill_id,revision,anchor_message_id,@run,'submitted',delivery_order FROM valid
                WHERE NOT historical AND active_revision=revision AND status='active' AND mode='active' AND unexpired
                ON CONFLICT DO NOTHING RETURNING skill_id,revision,anchor_message_id
            )
            SELECT skill_id,revision,anchor_message_id FROM valid WHERE historical
            UNION SELECT skill_id,revision,anchor_message_id FROM inserted;
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId); command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId); command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("skills", references.Select(reference => reference.SkillId).ToArray());
        command.Parameters.AddWithValue("revisions", references.Select(reference => reference.Revision).ToArray());
        command.Parameters.AddWithValue("anchors", references.Select(reference => reference.AnchorMessageId).ToArray());
        var allowed = new HashSet<SkillGuidanceReference>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) allowed.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2)));
        // Protect only current need during actual dispatch. Streaming uses an
        // inactivity timeout, so a fixed wall-clock deadline cannot prove settlement.
        await using (var protect = new NpgsqlCommand("""
            UPDATE skill_context_deliveries delivery SET needed_run_id=@run
            WHERE scope_id=@scope AND window_key=@window AND needed_run_id IS DISTINCT FROM @run
                AND EXISTS(SELECT 1 FROM skills s JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
                    WHERE s.id=delivery.skill_id AND s.status='active' AND settings.mode='active'
                        AND GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')
                AND (skill_id,revision) IN (SELECT * FROM unnest(@skills::uuid[],@revisions::integer[]))
            """, connection, transaction))
        {
            var needed = allowed.Where(reference => currentNeed.Contains(reference) && !usedThisRun.Contains(reference)).ToArray();
            protect.Parameters.AddWithValue("scope", scopeId); protect.Parameters.AddWithValue("window", windowKey);
            protect.Parameters.AddWithValue("run", claim.Id);
            protect.Parameters.AddWithValue("skills", needed.Select(reference => reference.SkillId).ToArray());
            protect.Parameters.AddWithValue("revisions", needed.Select(reference => reference.Revision).ToArray());
            // Set before the write: cancellation or a lost commit acknowledgement
            // must not falsely prove that durable protection was never installed.
            if (needed.Length > 0) dispatchProtected = true;
            await protect.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        foreach (var reference in allowed) submitted.Add((reference.SkillId, reference.Revision));
        retained.RemoveAll(item => references.Contains(item.Reference) && !allowed.Contains(item.Reference));
        dispatched = allowed.ToArray();
        return messages.Where(message => message.Skill is null || allowed.Contains(message.Skill))
            .Select(message => message.Skill is null ? message
                : HarnessMessage.SkillGuidance(message.Content!, message.Skill, optional: false)).ToList();
    }

    internal async Task ReleaseAsync(CancellationToken token)
    {
        if (!dispatchProtected) return;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await ReleaseAsync(connection, null, token);
        dispatchProtected = false;
    }

    private async Task ReleaseAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE skill_context_deliveries SET needed_run_id=NULL
            WHERE scope_id=@scope AND window_key=@window AND needed_run_id=@run
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("run", claim.Id);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task AcceptAsync(CancellationToken token)
    {
        // Presence is not a new need. Only exact current-query selections qualify;
        // the run-scoped receipt also makes retries and compaction rebuilds inert.
        var uses = dispatched.Where(reference => currentNeed.Contains(reference) && !usedThisRun.Contains(reference)).ToArray();
        if (uses.Length == 0 && windowAccepted) return;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        // Withdrawal locks the skill before deleting its delivery references.
        // Take the same order so receipt accounting cannot deadlock privacy deletion.
        await using (var skillLocks = new NpgsqlCommand("SELECT id FROM skills WHERE id=ANY(@skills) AND owner_user_id=@owner AND agent_id=@agent ORDER BY id FOR UPDATE", connection, transaction))
        {
            skillLocks.Parameters.AddWithValue("skills", dispatched.Select(reference => reference.SkillId).Distinct().ToArray());
            skillLocks.Parameters.AddWithValue("owner", claim.OwnerUserId);
            skillLocks.Parameters.AddWithValue("agent", agentId);
            await using var reader = await skillLocks.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { }
        }
        await using var command = new NpgsqlCommand("""
            UPDATE skill_context_deliveries SET status='accepted'
            WHERE scope_id=@scope AND window_key=@window
                AND (skill_id,revision) IN (SELECT * FROM unnest(@skills::uuid[],@revisions::integer[]))
            RETURNING skill_id,revision
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", scopeId); command.Parameters.AddWithValue("window", windowKey);
        command.Parameters.AddWithValue("skills", dispatched.Select(reference => reference.SkillId).ToArray());
        command.Parameters.AddWithValue("revisions", dispatched.Select(reference => reference.Revision).ToArray());
        var accepted = new List<(Guid Id, int Revision)>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) accepted.Add((reader.GetGuid(0), reader.GetInt32(1)));
        foreach (var item in accepted.Where(item => uses.Any(reference => reference.SkillId == item.Id && reference.Revision == item.Revision)))
            await store.RecordUseAsync(connection, transaction, claim.OwnerUserId, agentId, item.Id,
                $"guidance:{claim.Id}:{item.Id}:{item.Revision}", token, runId: claim.Id);
        await ReleaseAsync(connection, transaction, token);
        if (!windowAccepted)
        {
            await using var prune = new NpgsqlCommand("DELETE FROM skill_context_deliveries WHERE scope_id=@scope AND window_key<>@window", connection, transaction);
            prune.Parameters.AddWithValue("scope", scopeId); prune.Parameters.AddWithValue("window", windowKey);
            await prune.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        dispatchProtected = false;
        foreach (var reference in uses) usedThisRun.Add(reference);
        windowAccepted = true;
    }
}

internal sealed class SkillSelectionUnavailableException(List<HarnessMessage> messages, Exception cause)
    : Exception("Optional skill selection was unavailable; retained context was preserved.", cause)
{
    internal List<HarnessMessage> Messages { get; } = messages;
}
