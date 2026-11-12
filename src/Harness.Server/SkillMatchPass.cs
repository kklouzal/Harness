using System.Text.Json;
using Npgsql;

/// <summary>
/// The post-run match pass (design section 3; docs/goals-and-skills.md "Outcomes and the post-run pass"): one
/// deterministic pass in the existing storage sweep over runs finished since the owner's cursor. The procedure matcher
/// (<see cref="SkillProcedure"/>) compares each run's tool calls with every Active and Learning skill and records, in
/// <see cref="SkillOutcomeStore"/>: the triage of each delivered skill's use (clean, learnable → usage review, ignored),
/// missed opportunities of Active skills (with their cause; vocabulary misses add aliases), recurrences of Learning
/// skills, and the performed procedures that measure benefit. Then it promotes Learning skills with a confirmed
/// recurrence and demotes unhelpful Active ones. No model call; reads only records that already exist.
/// </summary>
internal sealed class SkillMatchPass(string connectionString, SkillOutcomeStore outcomes, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    internal SkillMatchPass(IConfiguration configuration, SkillOutcomeStore outcomes) : this(configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing."), outcomes)
    { }

    internal const int RunsPerPass = 200;
    internal const int WeightCalls = 5000;
    // Helpfulness demotion (design section 6): after this many evaluated uses, a skill ignored in at least
    // IgnoredShare of them, or corrected after use in CorrectedUses and at least half, goes back to Learning.
    internal const int DemotionUses = 5;
    internal const double IgnoredShare = 0.8;
    internal const int CorrectedUses = 3;
    // Near-duplicate report: two skills whose signatures share this much (steps and keywords, Jaccard).
    internal const double DuplicateSimilarity = 0.6;

    private readonly OwnerRotation _rotation = new();

    internal async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var owner in _rotation.Order(await AccountDirectory.AllOwnersAsync(connectionString, cancellationToken)))
        {
            _rotation.Served(owner);
            changed += await RunOwnerAsync(owner, cancellationToken);
        }
        return changed;
    }

    private sealed record Catalog(Guid Id, int Revision, string Status, string Origin, SkillDocument Document, SkillSignature Signature,
        string[] Aliases, string? Verdict, DateTimeOffset Created, Guid[] SourceRuns);

    private sealed record RunRecord(Guid Id, Guid Conversation, DateTimeOffset Completed, string Task, string? NextUser,
        List<SkillToolStep> Steps, List<SkillWindowSignal> Signals, HashSet<Guid> LookedUp);

    internal async Task<int> RunOwnerAsync(Guid owner, CancellationToken cancellationToken)
    {
        var mode = await ModeAsync(owner, cancellationToken);
        if (mode == SkillMode.Disabled) return 0;
        var changed = await DeriveSignaturesAsync(owner, cancellationToken);
        var catalog = await CatalogAsync(owner, cancellationToken);
        var (cursorAt, cursorRun) = await CursorAsync(owner, cancellationToken);
        var runs = await RunsAsync(owner, cursorAt, cursorRun, cancellationToken);
        var library = catalog.Select(skill => SkillAliases.Words(SkillProcedure.DocumentText(skill.Document))).ToArray();
        foreach (var run in runs)
        {
            changed += await EvaluateAsync(owner, mode, run, catalog, library, cancellationToken);
            await AdvanceAsync(owner, run.Completed, run.Id, cancellationToken);
        }
        if (mode == SkillMode.Active) changed += await LifecycleAsync(owner, catalog, cancellationToken);
        return changed;
    }

    private async Task<int> EvaluateAsync(Guid owner, SkillMode mode, RunRecord run, IReadOnlyList<Catalog> catalog,
        IReadOnlyList<HashSet<string>> library, CancellationToken cancellationToken)
    {
        var uses = await UsesAsync(owner, run.Id, cancellationToken);
        var window = SkillWindow.ForRun(run.Id, run.Conversation, run.Completed);
        var taskWords = SkillAliases.Words(run.Task);
        var changed = 0;
        foreach (var skill in catalog)
        {
            var match = SkillProcedure.Match(skill.Signature, run.Steps);
            var confirmed = SkillProcedure.ConfirmedMatch(skill.Signature, match);
            if (uses.TryGetValue(skill.Id, out var use) || run.LookedUp.Contains(skill.Id))
            {
                var toolIndex = use.Id == Guid.Empty ? 0 : Math.Min(use.ToolIndex, run.Steps.Count);
                if (use.Id == Guid.Empty)
                {
                    // An explicit lookup the agent made is a use too (trigger lookup), triaged like a delivery.
                    if (await outcomes.RecordUsageAsync(owner, new SkillUsage(skill.Id, skill.Revision, SkillTrigger.Lookup, window, 0), cancellationToken)
                        is not Guid recorded) continue;
                    use = (recorded, 0, skill.Revision);
                }
                var after = SkillProcedure.Match(skill.Signature, run.Steps, toolIndex);
                var followed = after.Score >= SkillProcedure.Candidate || run.LookedUp.Contains(skill.Id) && after.Score > 0;
                var later = run.Steps.Skip(toolIndex).ToArray();
                var errors = later.Count(step => step.Failed);
                var pitfall = later.Any(step => SkillProcedure.ErrorMatches(skill.Signature, step));
                var corrected = run.NextUser is { } next && SkillSignals.MethodInstruction(
                    [new SkillWindowSignal("tool", "exec", "succeeded", ""), new SkillWindowSignal("message", "user", null, next)]);
                var spanFailures = followed && after.Start >= 0 && run.Steps.Skip(after.Start).Take(after.End - after.Start + 1).Any(step => step.Failed);
                var triage = !followed ? SkillUseTriage.Ignored
                    : corrected || pitfall || spanFailures ? SkillUseTriage.Learnable : SkillUseTriage.Clean;
                var reason = corrected ? "correction after use" : pitfall ? "pitfall hit after delivery" : "failed step while following";
                changed += await TriageAsync(owner, use.Id, triage, followed, corrected, pitfall, later.Length, errors, reason, cancellationToken);
                if (followed)
                    await outcomes.RecordProcedureAsync(owner, skill.Id, use.Revision, window, after.Score, true,
                        after.End - after.Start + 1, run.Steps.Skip(after.Start).Take(after.End - after.Start + 1).Count(step => step.Failed), cancellationToken);
                // Delivered after the procedure had already begun: a timing miss.
                if (confirmed && match.Start >= 0 && toolIndex > match.Start && skill.Status == "active")
                    changed += await outcomes.RecordMissedOpportunityAsync(owner, skill.Id, skill.Revision, window, SkillMissCause.Timing,
                        "hindsight", match.Score, cancellationToken) ? 1 : 0;
                continue;
            }
            // The runs a skill was learned from, and runs before it existed, are its history, not misses or recurrences.
            if (match.Score < SkillProcedure.Candidate || skill.SourceRuns.Contains(run.Id) || run.Completed <= skill.Created) continue;
            if (skill.Status == "shadow")
            {
                if (skill.Origin == "learned" && await outcomes.RecordRecurrenceAsync(owner, skill.Id, window, "hindsight", match.Score,
                    cancellationToken: cancellationToken, pending: !confirmed)) changed++;
                continue;
            }
            if (!confirmed) continue;
            var span = run.Steps.Skip(match.Start).Take(match.End - match.Start + 1).ToArray();
            await outcomes.RecordProcedureAsync(owner, skill.Id, skill.Revision, window, match.Score, false, span.Length,
                span.Count(step => step.Failed), cancellationToken);
            var cause = mode != SkillMode.Active ? SkillMissCause.Mode : Cause(taskWords, skill);
            if (await outcomes.RecordMissedOpportunityAsync(owner, skill.Id, skill.Revision, window, cause, "hindsight", match.Score, cancellationToken))
            {
                changed++;
                if (cause == SkillMissCause.Vocabulary && skill.Origin == "learned")
                    changed += await outcomes.AddAliasesAsync(owner, skill.Id, SkillAliases.Terms(run.Task, skill.Document, skill.Aliases, library),
                        "hindsight", cancellationToken);
            }
        }
        return changed;
    }

    // Why an Active skill whose procedure the run performed was not delivered: the task named none of its key words
    // (vocabulary), it named enough that lexical retrieval could have chosen it but three others ranked first (cap), or it
    // was selectable and still not delivered (not selected: admission, presence or an unavailable selection).
    private static SkillMissCause Cause(HashSet<string> task, Catalog skill)
    {
        var key = SkillAliases.Words(string.Join('\n', new[] { skill.Document.Title, skill.Document.UseWhen, skill.Document.Summary }.Concat(skill.Aliases)));
        var shared = key.Count(task.Contains);
        var title = SkillAliases.Words(skill.Document.Title).Count(task.Contains);
        if (shared < 2 && title == 0) return SkillMissCause.Vocabulary;
        return shared >= 3 || title >= 2 ? SkillMissCause.NotSelected : SkillMissCause.Cap;
    }

    private async Task<int> TriageAsync(Guid owner, Guid useId, SkillUseTriage triage, bool followed, bool corrected, bool pitfall,
        int toolCalls, int errors, string reason, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE skill_uses SET triage=@triage,followed=@followed,corrected=@corrected,pitfall_hit=@pitfall,
                tool_calls=@tool_calls,errors=@errors,evaluated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND evaluated_at IS NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", useId); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("triage", SkillOutcomeStore.TriageName(triage));
        command.Parameters.AddWithValue("followed", followed); command.Parameters.AddWithValue("corrected", corrected);
        command.Parameters.AddWithValue("pitfall", pitfall); command.Parameters.AddWithValue("tool_calls", toolCalls);
        command.Parameters.AddWithValue("errors", errors);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) return 0;
        if (triage == SkillUseTriage.Learnable) await outcomes.EnqueueUsageReviewAsync(owner, useId, reason, cancellationToken);
        return 1;
    }

    private async Task<SkillMode> ModeAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        return SkillStore.ParseMode(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    // A step from a stored call, with the same bounded projection everywhere the matcher reads the database.
    internal const string StepColumnsSql = """
        t.provider_tool_name,left(t.provider_arguments_json,8192),left(t.command,8192),t.status,t.error,right(t.stderr,1500),left(t.provider_result_content,1500)
        """;

    private static SkillToolStep ReadStep(NpgsqlDataReader reader, int offset) => SkillProcedure.Step(
        reader.IsDBNull(offset) ? "unknown" : reader.GetString(offset), reader.IsDBNull(offset + 1) ? null : reader.GetString(offset + 1),
        reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2), reader.GetString(offset + 3),
        reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4), reader.GetString(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6));

    /// <summary>
    /// Derives the signature of every current Active or Learning revision that has none of this version, weighting by the
    /// owner's latest <see cref="WeightCalls"/> calls. Revisions keep their signature until the derivation version changes.
    /// </summary>
    internal async Task<int> DeriveSignaturesAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var missing = new List<(Guid Skill, int Revision, SkillDocument Document)>();
        await using (var command = new NpgsqlCommand("""
            SELECT s.id,r.revision,r.document::text FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision AND r.body IS NOT NULL
            WHERE s.owner_user_id=@owner AND s.status IN ('active','shadow')
              AND NOT EXISTS(SELECT 1 FROM skill_signatures g WHERE g.skill_id=r.skill_id AND g.revision=r.revision AND g.version=@version)
            ORDER BY s.id LIMIT 200;
            """, connection))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("version", SkillProcedure.Version);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                missing.Add((reader.GetGuid(0), reader.GetInt32(1), JsonSerializer.Deserialize<SkillDocument>(reader.GetString(2), SkillContract.Json)!));
        }
        if (missing.Count == 0) return 0;
        var weights = new SkillTermWeights();
        var tools = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand($"""
            SELECT {StepColumnsSql} FROM tool_executions t
            WHERE t.owner_user_id=@owner AND t.completed_at IS NOT NULL AND t.provider_tool_name IS NOT NULL
            ORDER BY t.completed_at DESC LIMIT @limit;
            """, connection))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("limit", WeightCalls);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) { var step = ReadStep(reader, 0); weights.Add(step); tools.Add(step.Tool); }
        }
        var derived = 0;
        foreach (var (skill, revision, document) in missing)
        {
            var sources = new List<SkillToolStep>();
            await using (var command = new NpgsqlCommand($"""
                SELECT {StepColumnsSql} FROM skill_revision_sources src JOIN tool_executions t ON t.id=src.source_id AND src.kind='tool'
                WHERE src.skill_id=@skill AND src.revision=@revision AND t.owner_user_id=@owner
                ORDER BY t.completed_at,t.run_sequence,t.id;
                """, connection))
            {
                command.Parameters.AddWithValue("skill", skill); command.Parameters.AddWithValue("revision", revision);
                command.Parameters.AddWithValue("owner", owner);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) sources.Add(ReadStep(reader, 0));
            }
            var signature = SkillProcedure.Derive(document, sources, weights, tools);
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO skill_signatures(skill_id,revision,owner_user_id,version,signature) VALUES(@skill,@revision,@owner,@version,@signature::jsonb)
                ON CONFLICT(skill_id,revision) DO UPDATE SET version=EXCLUDED.version,signature=EXCLUDED.signature,derived_at=clock_timestamp();
                """, connection);
            upsert.Parameters.AddWithValue("skill", skill); upsert.Parameters.AddWithValue("revision", revision);
            upsert.Parameters.AddWithValue("owner", owner); upsert.Parameters.AddWithValue("version", SkillProcedure.Version);
            upsert.Parameters.AddWithValue("signature", SkillOutcomeStore.Serialize(signature));
            derived += await upsert.ExecuteNonQueryAsync(cancellationToken);
        }
        return derived;
    }

    private async Task<IReadOnlyList<Catalog>> CatalogAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT s.id,r.revision,s.status,s.origin,r.document::text,g.signature::text,
                COALESCE((SELECT array_agg(a.term ORDER BY a.added_at,a.term) FROM skill_aliases a WHERE a.skill_id=s.id),'{}'),s.owner_verdict,
                (SELECT min(created_at) FROM skill_revisions WHERE skill_id=s.id),
                COALESCE((SELECT array_agg(DISTINCT t.run_id) FROM skill_revision_sources src JOIN tool_executions t ON t.id=src.source_id
                    AND src.kind='tool' WHERE src.skill_id=s.id),'{}')
            FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision AND r.body IS NOT NULL
            JOIN skill_signatures g ON g.skill_id=r.skill_id AND g.revision=r.revision AND g.version=@version
            WHERE s.owner_user_id=@owner AND s.status IN ('active','shadow') ORDER BY s.id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("version", SkillProcedure.Version);
        var result = new List<Catalog>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (SkillOutcomeStore.Deserialize(reader.GetString(5)) is { Empty: false } signature)
                result.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                    JsonSerializer.Deserialize<SkillDocument>(reader.GetString(4), SkillContract.Json)!, signature,
                    reader.GetFieldValue<string[]>(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.GetFieldValue<DateTimeOffset>(8), reader.GetFieldValue<Guid[]>(9)));
        return result;
    }

    private async Task<(DateTimeOffset? At, Guid? Run)> CursorAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_curator_state(owner_user_id,hindsight_cursor_at) VALUES(@owner,@now) ON CONFLICT(owner_user_id) DO NOTHING;
            SELECT hindsight_cursor_at,hindsight_cursor_run FROM skill_curator_state WHERE owner_user_id=@owner;
            """, ownerDb.Connection);
        // A first pass starts now: history before the feature is not re-read (the replay measured it offline).
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("now", _clock.GetUtcNow());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (null, null);
        return (reader.IsDBNull(0) ? null : reader.GetFieldValue<DateTimeOffset>(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    private async Task AdvanceAsync(Guid owner, DateTimeOffset at, Guid run, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE skill_curator_state SET hindsight_cursor_at=@at,hindsight_cursor_run=@run WHERE owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("at", at); command.Parameters.AddWithValue("run", run);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Finished runs after the cursor (completion time, then id), oldest first, outside excluded channel conversations.
    private async Task<List<RunRecord>> RunsAsync(Guid owner, DateTimeOffset? cursorAt, Guid? cursorRun, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var runs = new List<RunRecord>();
        await using (var command = new NpgsqlCommand("""
            SELECT r.id,r.conversation_id,r.completed_at,
                COALESCE((SELECT string_agg(left(m.content,2000),E'\n' ORDER BY m.run_sequence,m.id) FROM messages m
                    WHERE m.run_id=r.id AND m.role='user'),''),
                (SELECT left(m.content,2000) FROM messages m JOIN runs nr ON nr.id=m.run_id
                    WHERE m.conversation_id=r.conversation_id AND m.role='user' AND nr.created_at>r.created_at
                    ORDER BY nr.created_at,m.run_sequence LIMIT 1)
            FROM runs r
            WHERE r.owner_user_id=@owner AND r.status NOT IN ('queued','running') AND r.completed_at IS NOT NULL
              AND (r.completed_at,r.id) > (COALESCE(@at,'-infinity'::timestamptz),COALESCE(@run,'00000000-0000-0000-0000-000000000000'::uuid))
              AND r.completed_at < clock_timestamp() - interval '5 minutes'
              AND NOT harness_skill_learning_excluded(r.owner_user_id,r.conversation_id)
            ORDER BY r.completed_at,r.id LIMIT @limit;
            """, connection))
        {
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("at", NpgsqlTypes.NpgsqlDbType.TimestampTz, (object?)cursorAt ?? DBNull.Value);
            command.Parameters.AddWithValue("run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)cursorRun ?? DBNull.Value);
            command.Parameters.AddWithValue("limit", RunsPerPass);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                runs.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), [], [], []));
        }
        if (runs.Count == 0) return runs;
        var byId = runs.ToDictionary(run => run.Id);
        await using (var command = new NpgsqlCommand($"""
            SELECT t.run_id,{StepColumnsSql} FROM tool_executions t
            WHERE t.run_id=ANY(@runs) AND t.owner_user_id=@owner AND t.completed_at IS NOT NULL
            ORDER BY t.run_id,t.run_sequence,t.sequence;
            """, connection))
        {
            command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("runs", byId.Keys.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var run = byId[reader.GetGuid(0)];
                var name = reader.IsDBNull(1) ? "unknown" : reader.GetString(1);
                if (name == SkillLookupTool.Name && !reader.IsDBNull(7)) run.LookedUp.UnionWith(LookedUp(reader.GetString(7)));
                var step = ReadStep(reader, 1);
                if (!SkillProcedure.IsBookkeeping(step.Tool)) run.Steps.Add(step);
            }
        }
        return runs;
    }

    // Skills a skill_lookup result supplied in full.
    private static IEnumerable<Guid> LookedUp(string result)
    {
        var found = new List<Guid>();
        try
        {
            using var document = JsonDocument.Parse(result, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array)
                foreach (var item in skills.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.TryGetGuid(out var skill)
                        && item.TryGetProperty("delivery", out var delivery) && delivery.ValueKind == JsonValueKind.String
                        && delivery.GetString() is "full" or "already_available")
                        found.Add(skill);
        }
        catch (JsonException) { }
        return found;
    }

    private async Task<Dictionary<Guid, (Guid Id, int ToolIndex, int Revision)>> UsesAsync(Guid owner, Guid run, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT skill_id,id,tool_index,revision FROM skill_uses WHERE owner_user_id=@owner AND run_id=@run AND evaluated_at IS NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("run", run);
        var result = new Dictionary<Guid, (Guid, int, int)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetGuid(0)] = (reader.GetGuid(1), reader.GetInt32(2), reader.GetInt32(3));
        return result;
    }

    /// <summary>
    /// Promotion, demotion and the near-duplicate report, in the same sweep. A Learning learned skill with a confirmed
    /// recurrence becomes Active. An Active learned skill the owner has not kept that was ignored or repeatedly corrected
    /// after enough uses goes back to Learning (its record keeps counting; a recurrence promotes it again). Two current
    /// skills with near-identical signatures are reported once as a merge candidate for the evaluation to confirm.
    /// </summary>
    private async Task<int> LifecycleAsync(Guid owner, IReadOnlyList<Catalog> catalog, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        var changed = 0;
        await using (var promote = new NpgsqlCommand("""
            UPDATE skills s SET status='active',activated_at=clock_timestamp()
            WHERE s.owner_user_id=@owner AND s.status='shadow' AND s.origin='learned' AND s.retirement_reason IS NULL
              AND s.owner_verdict IS DISTINCT FROM 'not_helpful'
              AND EXISTS(SELECT 1 FROM skill_observations o WHERE o.skill_id=s.id AND o.kind='recurrence' AND o.confirmation<>'pending'
                  AND o.observed_at>=COALESCE((SELECT max(e.at) FROM skill_curator_events e WHERE e.skill_id=s.id AND e.action='demoted'),'-infinity'))
            RETURNING s.id;
            """, connection, transaction))
        {
            promote.Parameters.AddWithValue("owner", owner);
            var promoted = new List<Guid>();
            await using (var reader = await promote.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) promoted.Add(reader.GetGuid(0));
            foreach (var skill in promoted)
                await SkillOutcomeStore.EventAsync(connection, transaction, owner, skill, "promoted", "Its procedure recurred in an independent run.", cancellationToken);
            changed += promoted.Count;
        }
        await using (var demote = new NpgsqlCommand("""
            WITH since AS (SELECT s.id,COALESCE((SELECT max(e.at) FROM skill_curator_events e WHERE e.skill_id=s.id AND e.action IN ('promoted','demoted')),
                    s.activated_at) AS at FROM skills s
                WHERE s.owner_user_id=@owner AND s.status='active' AND s.origin='learned' AND s.owner_verdict IS DISTINCT FROM 'keep'),
            counts AS (SELECT u.skill_id,count(*) AS uses,count(*) FILTER(WHERE u.triage='ignored') AS ignored,
                    count(*) FILTER(WHERE u.corrected) AS corrected
                FROM skill_uses u JOIN since ON since.id=u.skill_id
                WHERE u.evaluated_at IS NOT NULL AND u.delivered_at>=since.at AND u.trigger<>'attached' GROUP BY u.skill_id)
            UPDATE skills s SET status='shadow',activated_at=clock_timestamp() FROM counts c
            WHERE s.id=c.skill_id AND c.uses>=@uses AND (c.ignored>=@ignored*c.uses OR c.corrected>=@corrected AND 2*c.corrected>=c.uses)
              AND NOT EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                  WHERE d.skill_id=s.id AND r.status='running' AND r.execution_scope_id=d.scope_id)
            RETURNING s.id,c.uses,c.ignored,c.corrected;
            """, connection, transaction))
        {
            demote.Parameters.AddWithValue("owner", owner); demote.Parameters.AddWithValue("uses", DemotionUses);
            demote.Parameters.AddWithValue("ignored", IgnoredShare); demote.Parameters.AddWithValue("corrected", CorrectedUses);
            var demoted = new List<(Guid, long, long, long)>();
            await using (var reader = await demote.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) demoted.Add((reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
            foreach (var (skill, uses, ignored, corrected) in demoted)
                await SkillOutcomeStore.EventAsync(connection, transaction, owner, skill, "demoted",
                    $"Back to Learning: of {uses} uses, {ignored} ignored and {corrected} corrected.", cancellationToken);
            changed += demoted.Count;
        }
        foreach (var (first, second) in Duplicates(catalog.Where(skill => skill.Origin == "learned").ToArray()))
        {
            await using var reported = new NpgsqlCommand("""
                SELECT 1 FROM skill_curator_events WHERE owner_user_id=@owner AND skill_id=@first AND action='duplicate' AND reason LIKE '%' || @second::text || '%'
                """, connection, transaction);
            reported.Parameters.AddWithValue("owner", owner); reported.Parameters.AddWithValue("first", first); reported.Parameters.AddWithValue("second", second);
            if (await reported.ExecuteScalarAsync(cancellationToken) is not null) continue;
            await SkillOutcomeStore.EventAsync(connection, transaction, owner, first, "duplicate", $"Near-duplicate of {second:D}; merge awaits confirmation.", cancellationToken);
            changed++;
        }
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    internal static IEnumerable<(Guid First, Guid Second)> Duplicates(IReadOnlyList<(Guid Id, SkillSignature Signature)> skills)
    {
        for (var i = 0; i < skills.Count; i++)
            for (var j = i + 1; j < skills.Count; j++)
                if (Similarity(skills[i].Signature, skills[j].Signature) >= DuplicateSimilarity)
                    yield return skills[i].Id.CompareTo(skills[j].Id) < 0 ? (skills[i].Id, skills[j].Id) : (skills[j].Id, skills[i].Id);
    }

    private static IEnumerable<(Guid First, Guid Second)> Duplicates(Catalog[] skills) =>
        Duplicates(skills.Select(skill => (skill.Id, skill.Signature)).ToArray());

    internal static double Similarity(SkillSignature first, SkillSignature second)
    {
        var a = first.Steps.Select(step => "c:" + step.Core).Concat(first.Keywords.Select(term => term.Term)).ToHashSet(StringComparer.Ordinal);
        var b = second.Steps.Select(step => "c:" + step.Core).Concat(second.Keywords.Select(term => term.Term)).ToHashSet(StringComparer.Ordinal);
        return a.Count + b.Count == 0 ? 0 : (double)a.Intersect(b).Count() / a.Union(b).Count();
    }
}
