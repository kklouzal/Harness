using System.Text;
using Npgsql;

// Tool success, the exact delivered revision, and its qualifying-use receipt are
// one commit. Source correction and privacy deletion cannot slip between them.
internal static class SkillLookupDelivery
{
    internal static async Task<string> CompleteAsync(string connectionString, RunWorker.RunClaim claim,
        Guid agentId, Guid executionId, SkillStore? catalog, IReadOnlyList<StoredSkill> selected,
        CancellationToken cancellationToken, bool searchPerformed = true, IReadOnlyList<HarnessMessage>? currentPrompt = null,
        IReadOnlySet<SkillRevisionIdentity>? knownProcedures = null, string? inputNote = null,
        bool byId = false, int? part = null, long wholeBytes = 0)
    {
        // byId: the model named the one skill, whose part it may also name. wholeBytes: the room for a large skill's whole text.
        if (selected.Count > 3 || selected.Select(skill => skill.Id).Distinct().Count() != selected.Count)
            throw new ArgumentException("Skill lookup delivery requires at most three distinct skills.");
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Keep the conversation alive and participate in the evidence fence,
        // without blocking a source writer's compatible KEY SHARE acquisition.
        // An exclusive conversation lock here would invert source-row -> fence
        // order while this transaction waits for the same source row below.
        await using (var fence = new NpgsqlCommand("""
            SELECT id FROM conversations WHERE id=@conversation AND owner_user_id=@owner AND agent_id=@agent FOR KEY SHARE;
            """, connection, transaction))
        {
            fence.Parameters.AddWithValue("conversation", claim.ConversationId);
            fence.Parameters.AddWithValue("owner", claim.OwnerUserId);
            fence.Parameters.AddWithValue("agent", agentId);
            if (await fence.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Skill delivery conversation no longer exists.");
        }
        SkillMode mode;
        await using (var settings = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner FOR SHARE", connection, transaction))
        {
            settings.Parameters.AddWithValue("owner", claim.OwnerUserId);
            mode = SkillStore.ParseMode(await settings.ExecuteScalarAsync(cancellationToken) as string);
        }
        var delivered = new List<StoredSkill>();
        var attached = new HashSet<Guid>();
        var withdrawn = false;
        if (catalog is not null && (mode == SkillMode.Active || byId))
        {
            // Source writers take their source row before the derived skill row.
            // Match that order; missing historical sources remain allowed after
            // ordinary retention, as long as the reviewed skill is still active.
            var sources = new List<(string Kind, Guid Id)>();
            await using (var evidence = new NpgsqlCommand("""
                SELECT DISTINCT e.kind,e.source_id FROM skill_revision_sources e JOIN skills s ON s.id=e.skill_id
                WHERE s.owner_user_id=@owner AND s.id=ANY(@skills)
                  AND e.revision=s.active_revision ORDER BY e.kind,e.source_id LIMIT 193;
                """, connection, transaction))
            {
                evidence.Parameters.AddWithValue("owner", claim.OwnerUserId);
                evidence.Parameters.AddWithValue("skills", selected.Select(skill => skill.Id).ToArray());
                await using var reader = await evidence.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) sources.Add((reader.GetString(0), reader.GetGuid(1)));
            }
            if (sources.Count > 192) throw new InvalidOperationException("Skill source count exceeded its publication bound.");
            if (sources.Any(source => source.Kind is not ("message" or "tool" or "job")))
                throw new InvalidOperationException("Unknown persisted skill source kind.");
            foreach (var kind in new[] { "message", "tool", "job" })
            {
                var ids = sources.Where(source => source.Kind == kind).Select(source => source.Id).ToArray();
                if (ids.Length == 0) continue;
                var sql = kind switch
                {
                    "message" => "SELECT id FROM messages WHERE id=ANY(@ids) ORDER BY id FOR SHARE",
                    "job" => "SELECT id FROM exec_jobs WHERE id=ANY(@ids) ORDER BY id FOR SHARE",
                    _ => "SELECT id FROM tool_executions WHERE id=ANY(@ids) ORDER BY id FOR SHARE"
                };
                await using var sourceLock = new NpgsqlCommand(sql, connection, transaction);
                sourceLock.Parameters.AddWithValue("ids", ids);
                await using var reader = await sourceLock.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) { }
            }
            foreach (var skill in selected.OrderBy(skill => skill.Id))
            {
                await using var revision = new NpgsqlCommand($"""
                    SELECT r.body,@by_id AND {SkillStore.AttachedInConversationSql}
                    FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision
                    WHERE s.id=@id AND s.owner_user_id=@owner AND s.active_revision=@revision AND r.content_hash=@hash
                      AND (@active AND s.status='active'
                        AND (s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')
                        OR @by_id AND {SkillStore.AttachedInConversationSql}) FOR UPDATE OF s;
                    """, connection, transaction);
                revision.Parameters.AddWithValue("id", skill.Id);
                revision.Parameters.AddWithValue("owner", claim.OwnerUserId);
                revision.Parameters.AddWithValue("revision", skill.Revision);
                revision.Parameters.AddWithValue("hash", skill.ContentHash);
                revision.Parameters.AddWithValue("conversation", claim.ConversationId);
                revision.Parameters.AddWithValue("active", mode == SkillMode.Active);
                revision.Parameters.AddWithValue("by_id", byId);
                await using var reader = await revision.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken) && reader.GetString(0) == skill.Body)
                {
                    delivered.Add(skill);
                    if (reader.GetBoolean(1)) attached.Add(skill.Id);
                }
                else withdrawn = true;
            }
            // Preserve retrieval ranking rather than the order used for row locks.
            delivered = selected.Where(skill => delivered.Any(valid => valid.Id == skill.Id)).ToList();
        }
        var alreadyAvailable = SkillLookupTool.KnownPresent(delivered, currentPrompt);
        if (knownProcedures is not null)
            alreadyAvailable.UnionWith(delivered.Where(skill => knownProcedures.Contains(new(skill.Id, skill.Revision, skill.ContentHash)))
                .Select(skill => skill.Id));
        var disabled = catalog is null || mode != SkillMode.Active && !byId;
        var omitted = false;
        string? partNote = byId && !withdrawn && delivered.Count == 0 && catalog is not null
            ? "No skill with this id can be read here; look for one with a query." : null;
        int? sentPart = null;
        // One large skill is read; among several matches it is only described, for the model to choose.
        var reads = delivered is [{ IsLarge: true }];
        if (delivered is [var only] && (part is not null || reads && !alreadyAvailable.Contains(only.Id)))
        {
            var parts = reads ? SkillForms.Parts(only.Body).Count : 1;
            if (part > parts)
            {
                delivered.Clear();
                (reads, partNote) = (false, $"This skill has {parts} part{(parts == 1 ? "" : "s")}; ask for one of them.");
            }
            else if (reads && (part is not null || Encoding.UTF8.GetByteCount(Serialize()) > wholeBytes))
            {
                sentPart = part ?? 1;
                alreadyAvailable.Remove(only.Id);
                partNote = $"Part {sentPart} of {parts}. " + (sentPart < parts
                    ? $"Next: {SkillForms.ReadCall(only.Id, sentPart + 1)}." : "This is the last one.");
            }
        }
        var content = Serialize();
        while (!reads && Encoding.UTF8.GetByteCount(content) > SkillLookupTool.MaximumResponseBytes && delivered.Count > 0)
        {
            var removable = delivered.FindLastIndex(skill => !alreadyAvailable.Contains(skill.Id));
            if (removable < 0) throw new InvalidOperationException("Skill metadata exceeded the delivery budget.");
            delivered.RemoveAt(removable);
            omitted = true;
            content = Serialize();
        }
        await using (var active = new NpgsqlCommand("""
            SELECT id FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running' FOR SHARE;
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("run", claim.Id);
            active.Parameters.AddWithValue("owner", claim.OwnerUserId);
            active.Parameters.AddWithValue("conversation", claim.ConversationId);
            if (await active.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException("Run was no longer active while delivering skills.");
        }
        await using (var complete = new NpgsqlCommand("""
            UPDATE tool_executions SET status='succeeded',stdout='',stderr='',error=NULL,exit_code=0,
                provider_result_content=@content,completed_at=GREATEST(clock_timestamp(),started_at)
            WHERE id=@id AND run_id=@run AND owner_user_id=@owner AND agent_id=@agent
              AND conversation_id=@conversation AND provider_tool_name='skill_lookup' AND status='running';
            """, connection, transaction))
        {
            complete.Parameters.AddWithValue("id", executionId);
            complete.Parameters.AddWithValue("run", claim.Id);
            complete.Parameters.AddWithValue("owner", claim.OwnerUserId);
            complete.Parameters.AddWithValue("agent", agentId);
            complete.Parameters.AddWithValue("conversation", claim.ConversationId);
            complete.Parameters.AddWithValue("content", content);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Skill lookup was no longer active while saving its result.");
        }
        // An explicit lookup is a new qualifying request even when its complete
        // procedure is already present. The tool receipt prevents double renewal.
        // A large skill among several matches was only described.
        foreach (var skill in delivered.Where(skill => reads || !skill.IsLarge || alreadyAvailable.Contains(skill.Id)))
            if (!await catalog!.RecordUseAsync(connection, transaction, claim.OwnerUserId, agentId, skill.Id,
                    $"lookup:{executionId}:{skill.Id}", cancellationToken, runId: claim.Id, attached: attached.Contains(skill.Id)))
                throw new InvalidOperationException("Skill use eligibility changed before delivery committed.");
        await transaction.CommitAsync(cancellationToken);
        return content;

        string Serialize() => SkillLookupTool.Result(disabled ? "disabled" : delivered.Count > 0 ? "matched"
            : omitted ? "budget_exceeded" : withdrawn || !searchPerformed || part is not null ? "unavailable" : "no_match", delivered, omitted,
            // The empty-query note says a search ran; when none did, it only says how to ask.
            ToolResultNote.Join(disabled || !searchPerformed ? inputNote is null ? null : SkillLookupTool.EmptyQueryNoSearchNote : inputNote,
                partNote ?? (disabled ? "Skill delivery is disabled or in shadow mode; lookups return nothing until the owner turns it on, so do not call again."
                : withdrawn ? "Some selected guidance was withdrawn or changed before delivery."
                    : !searchPerformed ? "No lookup was performed because task context or delivery configuration was unavailable." : null)),
            alreadyAvailable, sentPart, cards: !reads);
    }
}
