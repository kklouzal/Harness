using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

// Canonical entities are independent of the bounded snapshots used by observers/UI.
internal static class PersistentGoalStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS goal_ledgers (
            scope_id uuid PRIMARY KEY REFERENCES execution_scopes(id) ON DELETE CASCADE,
            semantic_revision bigint NOT NULL DEFAULT 0,
            progress_revision bigint NOT NULL DEFAULT 0,
            next_alias bigint NOT NULL DEFAULT 1,
            focus_goal_id uuid,
            focus text NOT NULL DEFAULT 'No current actionable goal.',
            observation_cursor jsonb,
            accepted_epoch bigint NOT NULL DEFAULT 0,
            dirty_generation bigint NOT NULL DEFAULT 1,
            observed_generation bigint NOT NULL DEFAULT 0,
            failed_generation bigint NOT NULL DEFAULT -1,
            initialized boolean NOT NULL DEFAULT FALSE,
            CHECK(semantic_revision>=0 AND progress_revision>=0 AND next_alias>0)
        );
        ALTER TABLE goal_ledgers ADD COLUMN IF NOT EXISTS initialized boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE goal_ledgers ADD COLUMN IF NOT EXISTS failed_generation bigint NOT NULL DEFAULT -1;
        CREATE TABLE IF NOT EXISTS goal_nodes (
            scope_id uuid NOT NULL REFERENCES goal_ledgers(scope_id) ON DELETE CASCADE,
            id uuid NOT NULL,
            alias bigint NOT NULL CHECK(alias>0),
            payload jsonb NOT NULL CHECK(jsonb_typeof(payload)='object' AND octet_length(payload::text)<=262144),
            state text GENERATED ALWAYS AS (payload->>'state') STORED,
            parent_id uuid GENERATED ALWAYS AS ((payload->>'parentId')::uuid) STORED,
            PRIMARY KEY(scope_id,id), UNIQUE(scope_id,alias),
            FOREIGN KEY(scope_id,parent_id) REFERENCES goal_nodes(scope_id,id) DEFERRABLE INITIALLY DEFERRED,
            CHECK(state IN ('active','paused','satisfied','cancelled')),
            CHECK((payload->>'id')::uuid=id AND (payload->>'alias')::bigint=alias)
        );
        CREATE INDEX IF NOT EXISTS goal_nodes_payload_lookup ON goal_nodes USING gin(payload jsonb_path_ops);
        CREATE INDEX IF NOT EXISTS goal_nodes_id_idx ON goal_nodes(id,scope_id);
        CREATE INDEX IF NOT EXISTS goal_nodes_outcome_idx ON goal_nodes(scope_id,(payload->>'outcome'),parent_id);
        CREATE INDEX IF NOT EXISTS goal_nodes_scope_state ON goal_nodes(scope_id,state,alias);
        CREATE INDEX IF NOT EXISTS goal_nodes_scope_parent ON goal_nodes(scope_id,parent_id,alias);
        CREATE TABLE IF NOT EXISTS goal_history (
            scope_id uuid NOT NULL,
            goal_id uuid NOT NULL,
            revision bigint NOT NULL,
            observation_id uuid,
            payload jsonb NOT NULL,
            changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,goal_id,revision),
            FOREIGN KEY(scope_id,goal_id) REFERENCES goal_nodes(scope_id,id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS goal_ledgers_dirty_idx ON goal_ledgers(scope_id)
            WHERE dirty_generation>observed_generation AND dirty_generation>failed_generation;
        CREATE OR REPLACE FUNCTION harness_mark_goal_evidence_dirty() RETURNS trigger LANGUAGE plpgsql AS $dirty$
        DECLARE target_scope uuid;
        BEGIN
            IF TG_TABLE_NAME='messages' THEN
                IF TG_OP='UPDATE' AND NEW.content IS NOT DISTINCT FROM OLD.content THEN RETURN NEW; END IF;
                target_scope=NEW.execution_scope_id;
            ELSE
                IF NEW.provider_tool_name='skill_lookup' THEN RETURN NEW; END IF;
                IF TG_OP='UPDATE' AND NEW IS NOT DISTINCT FROM OLD THEN RETURN NEW; END IF;
                SELECT execution_scope_id INTO target_scope FROM runs WHERE id=NEW.run_id;
            END IF;
            INSERT INTO goal_ledgers(scope_id) VALUES(target_scope)
            ON CONFLICT(scope_id) DO UPDATE SET dirty_generation=goal_ledgers.dirty_generation+1;
            RETURN NEW;
        END $dirty$;
        DROP TRIGGER IF EXISTS harness_goal_message_dirty ON messages;
        CREATE TRIGGER harness_goal_message_dirty AFTER INSERT OR UPDATE OF content ON messages
            FOR EACH ROW WHEN(NEW.role IN ('user','assistant')) EXECUTE FUNCTION harness_mark_goal_evidence_dirty();
        DROP TRIGGER IF EXISTS harness_goal_tool_dirty ON tool_executions;
        CREATE TRIGGER harness_goal_tool_dirty AFTER INSERT OR UPDATE OF completed_at ON tool_executions
            FOR EACH ROW WHEN(NEW.completed_at IS NOT NULL) EXECUTE FUNCTION harness_mark_goal_evidence_dirty();
        CREATE OR REPLACE FUNCTION harness_retry_goal_configuration() RETURNS trigger LANGUAGE plpgsql AS $retry$
        BEGIN
            IF TG_TABLE_NAME='providers' THEN
                UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
                FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                    AND scope.owner_user_id=NEW.owner_user_id
                    AND (ledger.dirty_generation>ledger.observed_generation
                        OR ledger.failed_generation>=ledger.observed_generation)
                    AND (EXISTS (SELECT 1 FROM provider_defaults defaults
                            WHERE defaults.owner_user_id=NEW.owner_user_id
                              AND (defaults.default_goal_ledger_provider_id=NEW.id
                                OR defaults.default_compaction_provider_id=NEW.id))
                        OR EXISTS (SELECT 1 FROM conversations conversation
                            WHERE conversation.id=scope.conversation_id
                              AND conversation.owner_user_id=NEW.owner_user_id
                              AND conversation.provider_id=NEW.id));
                RETURN NEW;
            END IF;
            UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
            FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                AND scope.owner_user_id=NEW.owner_user_id
                AND (ledger.dirty_generation>ledger.observed_generation
                    OR ledger.failed_generation>=ledger.observed_generation);
            RETURN NEW;
        END $retry$;
        DROP TRIGGER IF EXISTS harness_goal_default_retry ON provider_defaults;
        CREATE TRIGGER harness_goal_default_retry AFTER UPDATE OF default_goal_ledger_provider_id,
            default_compaction_provider_id ON provider_defaults
            FOR EACH ROW WHEN((OLD.default_goal_ledger_provider_id,OLD.default_compaction_provider_id)
                IS DISTINCT FROM (NEW.default_goal_ledger_provider_id,NEW.default_compaction_provider_id))
            EXECUTE FUNCTION harness_retry_goal_configuration();
        DROP TRIGGER IF EXISTS harness_goal_provider_retry ON providers;
        CREATE TRIGGER harness_goal_provider_retry AFTER UPDATE OF type,base_url,model,request_timeout_seconds,enabled,configuration ON providers
            FOR EACH ROW WHEN((OLD.type,OLD.base_url,OLD.model,OLD.request_timeout_seconds,OLD.enabled,OLD.configuration)
                IS DISTINCT FROM (NEW.type,NEW.base_url,NEW.model,NEW.request_timeout_seconds,NEW.enabled,NEW.configuration))
            EXECUTE FUNCTION harness_retry_goal_configuration();
        CREATE OR REPLACE FUNCTION harness_retry_goal_conversation_configuration() RETURNS trigger LANGUAGE plpgsql AS $retry$
        BEGIN
            UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
            FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                AND scope.owner_user_id=NEW.owner_user_id AND scope.conversation_id=NEW.id
                AND (ledger.dirty_generation>ledger.observed_generation
                    OR ledger.failed_generation>=ledger.observed_generation);
            RETURN NEW;
        END $retry$;
        DROP TRIGGER IF EXISTS harness_goal_conversation_retry ON conversations;
        CREATE TRIGGER harness_goal_conversation_retry AFTER UPDATE OF provider_id,selected_model,reasoning_effort ON conversations
            FOR EACH ROW WHEN((OLD.provider_id,OLD.selected_model,OLD.reasoning_effort)
                IS DISTINCT FROM (NEW.provider_id,NEW.selected_model,NEW.reasoning_effort))
            EXECUTE FUNCTION harness_retry_goal_conversation_configuration();
        CREATE OR REPLACE FUNCTION harness_retry_goal_runtime_configuration() RETURNS trigger LANGUAGE plpgsql AS $retry$
        BEGIN
            UPDATE goal_ledgers SET dirty_generation=dirty_generation+1
            WHERE dirty_generation>observed_generation OR failed_generation>=observed_generation;
            RETURN NEW;
        END $retry$;
        DROP TRIGGER IF EXISTS harness_goal_runtime_retry ON runtime_settings;
        CREATE TRIGGER harness_goal_runtime_retry AFTER UPDATE OF goal_ledger_mode,goal_ledger_enable_thinking,
            goal_ledger_prompt_caching,goal_ledger_max_tokens,compaction_enable_thinking,
            compaction_prompt_caching,reserved_completion_tokens ON runtime_settings
            FOR EACH ROW WHEN((OLD.goal_ledger_mode,OLD.goal_ledger_enable_thinking,
                OLD.goal_ledger_prompt_caching,OLD.goal_ledger_max_tokens,OLD.compaction_enable_thinking,
                OLD.compaction_prompt_caching,OLD.reserved_completion_tokens)
                IS DISTINCT FROM (NEW.goal_ledger_mode,NEW.goal_ledger_enable_thinking,
                NEW.goal_ledger_prompt_caching,NEW.goal_ledger_max_tokens,NEW.compaction_enable_thinking,
                NEW.compaction_prompt_caching,NEW.reserved_completion_tokens))
            EXECUTE FUNCTION harness_retry_goal_runtime_configuration();
        """;

    // Startup imports local state before endpoints become ready. Batches bound
    // retained scope metadata; no observation/provider work runs in this migration.
    internal static async Task MigrateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        // A held generation is correct only for the model-facing contract that
        // rejected it. Prompt/schema upgrades must make that same durable evidence
        // eligible again without requiring an unrelated user message.
        await using (var release = new NpgsqlCommand("""
            UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
            WHERE ledger.dirty_generation>ledger.observed_generation
              AND ledger.failed_generation>=ledger.dirty_generation
              AND EXISTS (
                SELECT 1 FROM conversation_goal_ledger_updates latest
                WHERE latest.id=(
                    SELECT candidate.id FROM conversation_goal_ledger_updates candidate
                    WHERE candidate.execution_scope_id=ledger.scope_id
                    ORDER BY candidate.revision DESC LIMIT 1)
                  AND latest.status='failed'
                  AND (latest.prompt_version<@prompt OR latest.schema_version<@schema));
            """, connection, transaction))
        {
            release.Parameters.AddWithValue("prompt", GoalLedgerObserver.PromptVersion);
            release.Parameters.AddWithValue("schema", GoalLedgerObserver.SchemaVersion);
            await release.ExecuteNonQueryAsync(token);
        }
        var after = Guid.Empty;
        while (true)
        {
            var scopes = new List<(Guid Scope, Guid Owner, Guid Conversation)>();
            await using (var query = new NpgsqlCommand("""
                SELECT scope.id,scope.owner_user_id,scope.conversation_id
                FROM execution_scopes scope
                LEFT JOIN goal_ledgers ledger ON ledger.scope_id=scope.id
                WHERE scope.id>@after AND scope.kind IN ('ordinary','isolated')
                    AND NOT COALESCE(ledger.initialized,FALSE)
                    AND EXISTS(SELECT 1 FROM messages m WHERE m.execution_scope_id=scope.id
                        AND m.owner_user_id=scope.owner_user_id AND m.conversation_id=scope.conversation_id
                        AND m.role='user')
                ORDER BY scope.id LIMIT 64;
                """, connection, transaction))
            {
                query.Parameters.AddWithValue("after", after);
                await using var reader = await query.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    scopes.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            }
            if (scopes.Count == 0) return;
            foreach (var scope in scopes)
            {
                await using var gate = new NpgsqlCommand("""
                    SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE;
                    """, connection, transaction);
                gate.Parameters.AddWithValue("conversation", scope.Conversation);
                gate.Parameters.AddWithValue("owner", scope.Owner);
                if (await gate.ExecuteScalarAsync(token) is null) continue;
                // Read the epoch after acquiring the same evidence gate used by
                // foreground observation, including any writer we waited for.
                await using var current = new NpgsqlCommand(
                    "SELECT evidence_epoch FROM execution_scopes WHERE id=@scope", connection, transaction);
                current.Parameters.AddWithValue("scope", scope.Scope);
                if (await current.ExecuteScalarAsync(token) is not long epoch) continue;
                var legacy = await ReadLegacyAsync(connection, transaction, scope.Owner, scope.Conversation,
                    scope.Scope, epoch, token);
                await InitializeAsync(connection, transaction, scope.Scope, legacy.Ledger, epoch, token, legacy.Cursor);
            }
            after = scopes[^1].Scope;
        }
    }

    // A legacy snapshot preserves goals, but proves coverage only while its
    // source hash and evidence epoch still match. Suffix-only snapshots have no
    // cursor and must replay; importing never fabricates accepted evidence.
    // A rewind deletes the ledger: a snapshot completed after the earliest hidden run or
    // run-less message of its scope could have observed hidden evidence (a scope observation
    // has no run, and a run's observation window can reach the next turn), so it is never
    // imported. Hidden rows are a suffix of the scope; older snapshots stay importable.
    internal static async Task<(long Revision, GoalLedger? Ledger, GoalLedgerCursor? Cursor)> ReadLegacyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        Guid scope, long epoch, CancellationToken token)
    {
        await using var query = new NpgsqlCommand($"""
            SELECT gl.revision,gl.ledger::text,gl.observation_cursor::text,
                (gl.evidence_version=@epoch AND gl.source_content_sha256=sha256(convert_to(m.content,'UTF8'))) IS TRUE
            FROM conversation_goal_ledger_updates gl
            JOIN messages m ON m.id=gl.source_message_id AND m.owner_user_id=gl.owner_user_id
                AND m.conversation_id=gl.conversation_id AND m.execution_scope_id=gl.execution_scope_id
            JOIN execution_scopes s ON s.id=gl.execution_scope_id
            WHERE gl.owner_user_id=@owner AND gl.conversation_id=@conversation
              AND gl.status='succeeded' AND gl.execution_scope_id=@scope
              AND s.context_reset_at IS NULL
              AND {TranscriptVisibility.MessageSql("m")}
              AND COALESCE(gl.completed_at,'infinity') < COALESCE((SELECT min(hidden.created_at) FROM (
                  SELECT rewound.created_at FROM runs rewound WHERE rewound.execution_scope_id=@scope
                    AND (rewound.transcript_hidden_by IS NOT NULL OR rewound.visible_through_sequence IS NOT NULL)
                  UNION ALL
                  SELECT rewound.created_at FROM messages rewound WHERE rewound.execution_scope_id=@scope
                    AND rewound.transcript_hidden_by IS NOT NULL) hidden), 'infinity')
            ORDER BY gl.revision DESC LIMIT 1;
            """, connection, transaction);
        query.Parameters.AddWithValue("owner", owner);
        query.Parameters.AddWithValue("conversation", conversation);
        query.Parameters.AddWithValue("scope", scope);
        query.Parameters.AddWithValue("epoch", epoch);
        await using var reader = await query.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (0, null, null);
        return (reader.GetInt64(0), GoalLedgerContract.ParseStored(reader.GetString(1)),
            reader.GetBoolean(3) && !reader.IsDBNull(2)
                ? JsonSerializer.Deserialize<GoalLedgerCursor>(reader.GetString(2)) : null);
    }

    internal static async Task InitializeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid scope, GoalLedger? legacy, long epoch, CancellationToken token, GoalLedgerCursor? importedCursor = null)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO goal_ledgers(scope_id,accepted_epoch) VALUES(@scope,@epoch)
            ON CONFLICT DO NOTHING;
            UPDATE goal_ledgers SET initialized=TRUE,failed_generation=-1
            WHERE scope_id=@scope AND NOT initialized RETURNING scope_id;
            """, connection, transaction);
        insert.Parameters.AddWithValue("scope", scope);
        insert.Parameters.AddWithValue("epoch", epoch);
        if (await insert.ExecuteScalarAsync(token) is null || legacy is null) return;
        long alias = 1;
        var nodes = new List<PersistentGoal>();
        foreach (var old in legacy.Goals)
        {
            var goalAlias = alias++;
            var details = old.Details.Select(detail => new PersistentGoalDetail(Guid.NewGuid(), alias++,
                detail.Kind, detail.Text, null, false, 1)
            { SupportPending = true }).ToArray();
            nodes.Add(new(Guid.NewGuid(), goalAlias, null, old.Outcome, old.State, 1, details, [])
            { Origin = "imported", SupportPending = true });
        }
        var state = new PersistentGoalState(nodes.Count > 0 ? 1 : 0, alias,
            nodes.FirstOrDefault(goal => goal.State == "active")?.Id, legacy.Focus, nodes);
        await SaveNodesAsync(connection, transaction, scope, [], state.Goals, null, token);
        await using var update = new NpgsqlCommand("""
            UPDATE goal_ledgers SET semantic_revision=@revision,next_alias=@next,
                focus=@focus,focus_goal_id=@primary,observation_cursor=@cursor::jsonb,
                accepted_epoch=@epoch WHERE scope_id=@scope;
            """, connection, transaction);
        AddState(update, scope, state);
        update.Parameters.AddWithValue("cursor", JsonSerializer.Serialize(importedCursor));
        update.Parameters.AddWithValue("epoch", epoch);
        await update.ExecuteNonQueryAsync(token);
    }

    internal static async Task<(PersistentGoalState State, long Progress, GoalLedgerCursor? Cursor, long Epoch, long Generation, long ObservedGeneration)>
        LoadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid scope,
            CancellationToken token, IReadOnlyList<string>? extraRefs = null, string? query = null)
    {
        const int maximum = PersistentGoalProjection.MaximumGoals;
        var requested = (extraRefs ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length > PersistentGoalProjection.MaximumGoals + 96 || query?.EnumerateRunes().Count() > 1024)
            throw new GoalLedgerUnavailableException("Goal context request exceeds its bound. Request fewer specific references.") { ContextRequestRejected = true };
        var aliases = new List<long>();
        var lookupPayloads = new List<string>();
        foreach (var reference in requested)
        {
            if (reference.Length > 1 && long.TryParse(reference.AsSpan(1),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var alias) && alias > 0)
            {
                if (reference[0] == 'g') { aliases.Add(alias); continue; }
                if (reference[0] == 'd')
                {
                    lookupPayloads.Add(JsonSerializer.Serialize(new { details = new[] { new { alias } } }));
                    continue;
                }
            }
            lookupPayloads.Add(JsonSerializer.Serialize(new { evidenceRefs = new[] { reference } }));
            lookupPayloads.Add(JsonSerializer.Serialize(new { intentEvidenceRefs = new[] { reference } }));
            lookupPayloads.Add(JsonSerializer.Serialize(new { details = new[] { new { evidenceRefs = new[] { reference } } } }));
        }
        long revision, next, progress, epoch, generation, observedGeneration;
        Guid? primary;
        string focus;
        GoalLedgerCursor? cursor;
        var nodes = new Dictionary<Guid, PersistentGoal>();
        var entityCount = 0;
        async Task ReadNodesAsync(NpgsqlDataReader reader)
        {
            while (await reader.ReadAsync(token))
            {
                if (nodes.Count >= maximum)
                    throw new GoalLedgerUnavailableException("The current goal branch exceeds the bounded observer view; canonical history remains saved. Narrow the context request.") { ContextRequestRejected = requested.Length > 0 || query is not null };
                var node = JsonSerializer.Deserialize<PersistentGoal>(reader.GetString(0), Json)
                    ?? throw new InvalidOperationException("Invalid stored goal.");
                entityCount += 1 + node.Details.Count + node.ConstraintRefs.Count;
                if (entityCount > PersistentGoalLedgerContract.MaximumEntities)
                    throw new GoalLedgerUnavailableException("The current goal details exceed the bounded observer view. Request fewer specific details.") { ContextRequestRejected = requested.Length > 0 || query is not null };
                nodes.Add(node.Id, node);
            }
        }
        await using (var command = new NpgsqlCommand("""
            SELECT semantic_revision,next_alias,focus_goal_id,focus,progress_revision,
                observation_cursor::text,accepted_epoch,dirty_generation,observed_generation
            FROM goal_ledgers WHERE scope_id=@scope;
            WITH selected AS (
                (SELECT id FROM goal_nodes WHERE scope_id=@scope AND state IN ('active','paused')
                    ORDER BY alias LIMIT @limit)
                UNION
                (SELECT id FROM goal_nodes WHERE scope_id=@scope AND state IN ('satisfied','cancelled')
                    ORDER BY alias DESC LIMIT 8)
                UNION
                (SELECT id FROM goal_nodes WHERE scope_id=@scope
                    AND (alias=ANY(@aliases) OR payload @> ANY(@lookups::jsonb[]))
                    ORDER BY alias LIMIT @limit)
                UNION
                (SELECT id FROM goal_nodes WHERE scope_id=@scope AND @query<>''
                    AND strpos(lower(payload->>'outcome'),lower(@query))>0
                    ORDER BY alias LIMIT 33)
                UNION
                SELECT focus_goal_id FROM goal_ledgers WHERE scope_id=@scope AND focus_goal_id IS NOT NULL
            )
            SELECT node.payload::text FROM goal_nodes node JOIN selected ON selected.id=node.id
            WHERE node.scope_id=@scope ORDER BY node.alias LIMIT @limit;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("scope", scope);
            command.Parameters.AddWithValue("limit", maximum + 1);
            command.Parameters.AddWithValue("aliases", aliases.ToArray());
            command.Parameters.AddWithValue("lookups", lookupPayloads.ToArray());
            command.Parameters.AddWithValue("query", query ?? "");
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Goal scope unavailable.");
            revision = reader.GetInt64(0); next = reader.GetInt64(1);
            primary = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            focus = reader.GetString(3); progress = reader.GetInt64(4);
            cursor = reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<GoalLedgerCursor>(reader.GetString(5));
            epoch = reader.GetInt64(6); generation = reader.GetInt64(7); observedGeneration = reader.GetInt64(8);
            await reader.NextResultAsync(token);
            await ReadNodesAsync(reader);
        }
        // Expand only referenced identities. Each round is bounded before retaining
        // rows, and the visited set bounds total traversal independently of depth.
        while (true)
        {
            var knownDetails = nodes.Values.SelectMany(g => g.Details).Select(d => d.Id).ToHashSet();
            var requiredGoals = nodes.Values.Select(g => g.ParentId)
                .Concat(nodes.Values.SelectMany(g => g.Details).Where(d => !d.Retracted).Select(d => d.RelatedGoalId))
                .Where(id => id is not null && !nodes.ContainsKey(id.Value)).Select(id => id!.Value).Distinct().ToArray();
            var requiredDetails = nodes.Values.SelectMany(g => g.ConstraintRefs).Where(id => !knownDetails.Contains(id)).Distinct().ToArray();
            if (requiredGoals.Length == 0 && requiredDetails.Length == 0) break;
            var detailLookups = requiredDetails.Select(id => JsonSerializer.Serialize(new { details = new[] { new { id } } })).ToArray();
            await using var command = new NpgsqlCommand("""
                SELECT payload::text FROM goal_nodes
                WHERE scope_id=@scope AND NOT(id=ANY(@loaded))
                  AND (id=ANY(@goals) OR payload @> ANY(@details::jsonb[]))
                ORDER BY alias LIMIT @limit;
                """, connection, transaction);
            command.Parameters.AddWithValue("scope", scope);
            command.Parameters.AddWithValue("loaded", nodes.Keys.ToArray());
            command.Parameters.AddWithValue("goals", requiredGoals);
            command.Parameters.AddWithValue("details", detailLookups);
            command.Parameters.AddWithValue("limit", maximum - nodes.Count + 1);
            var before = nodes.Count;
            await using var reader = await command.ExecuteReaderAsync(token);
            await ReadNodesAsync(reader);
            if (nodes.Count == before)
                throw new GoalLedgerUnavailableException("Stored goal relationships reference unavailable context.");
        }
        var loadedAliases = nodes.Values.Select(g => "g" + g.Alias.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Concat(nodes.Values.SelectMany(g => g.Details).Select(d => "d" + d.Alias.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToHashSet(StringComparer.Ordinal);
        if (requested.Any(reference => reference.Length > 1 && reference[0] is 'g' or 'd'
            && long.TryParse(reference.AsSpan(1), out _) && !loadedAliases.Contains(reference)))
            throw new GoalLedgerUnavailableException("Requested goal or detail does not exist in this scope. Use supplied aliases or proceed without that context; do not invent evidence.") { ContextRequestRejected = true };
        if (primary is Guid selected && !nodes.ContainsKey(selected))
            throw new GoalLedgerUnavailableException("The primary goal is unavailable.");
        await using var complete = new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT 1 FROM goal_nodes WHERE scope_id=@scope AND NOT(id=ANY(@loaded)));
            """, connection, transaction);
        complete.Parameters.AddWithValue("scope", scope);
        complete.Parameters.AddWithValue("loaded", nodes.Keys.ToArray());
        var allLoaded = await complete.ExecuteScalarAsync(token) is true;
        return (new(revision, next, primary, focus, nodes.Values.OrderBy(g => g.ParentId).ThenBy(g => g.Alias).ToArray()) { Complete = allLoaded },
            progress, cursor, epoch, generation, observedGeneration);
    }

    internal static async Task SaveNodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid scope, IReadOnlyList<PersistentGoal> previous, IReadOnlyList<PersistentGoal> current,
        Guid? observation, CancellationToken token)
    {
        var old = previous.ToDictionary(goal => goal.Id);
        foreach (var goal in current)
        {
            if (old.TryGetValue(goal.Id, out var before) && goal == before) continue;
            var payload = JsonSerializer.Serialize(goal, Json);
            if (before is not null && payload == JsonSerializer.Serialize(before, Json)) continue;
            await using var command = new NpgsqlCommand("""
                INSERT INTO goal_nodes(scope_id,id,alias,payload) VALUES(@scope,@id,@alias,@payload::jsonb)
                ON CONFLICT(scope_id,id) DO UPDATE SET payload=EXCLUDED.payload;
                INSERT INTO goal_history(scope_id,goal_id,revision,observation_id,payload)
                VALUES(@scope,@id,@revision,@observation,@payload::jsonb) ON CONFLICT DO NOTHING;
                """, connection, transaction);
            command.Parameters.AddWithValue("scope", scope);
            command.Parameters.AddWithValue("id", goal.Id);
            command.Parameters.AddWithValue("alias", goal.Alias);
            command.Parameters.AddWithValue("revision", goal.Revision);
            command.Parameters.AddWithValue("payload", payload);
            command.Parameters.Add("observation", NpgsqlDbType.Uuid).Value = (object?)observation ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(token);
        }
    }

    internal static void AddState(NpgsqlCommand command, Guid scope, PersistentGoalState state)
    {
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("revision", state.Revision);
        command.Parameters.AddWithValue("next", state.NextAlias);
        command.Parameters.AddWithValue("focus", state.Focus);
        command.Parameters.Add("primary", NpgsqlDbType.Uuid).Value = (object?)state.FocusGoalId ?? DBNull.Value;
    }

    internal static object PromptView(PersistentGoalState state)
    {
        var visible = state.DetailVisibility();
        return new
        {
            primaryGoalRef = state.Goals.FirstOrDefault(goal => goal.Id == state.FocusGoalId) is { } primary ? $"g{primary.Alias}" : null,
            focus = state.Focus,
            complete = state.Complete,
            goals = state.Goals.Select(goal => new
            {
                goalRef = $"g{goal.Alias}",
                parentRef = state.Goals.FirstOrDefault(parent => parent.Id == goal.ParentId) is { } parent ? $"g{parent.Alias}" : null,
                goal.Outcome,
                goal.State,
                goal.Origin,
                goal.SupportPending,
                // Consolidation retires progress into history, and a closed goal is an
                // outcome record; do not keep paying to show that text on every call.
                // need_context restores either for this observation only.
                details = goal.Details.Where(detail => visible(goal, detail)).Select(detail => new
                {
                    detailRef = $"d{detail.Alias}",
                    detail.Kind,
                    detail.Text,
                    detail.Retracted,
                    detail.SupportPending,
                    relatedGoalRef = state.Goals.FirstOrDefault(node => node.Id == detail.RelatedGoalId) is { } related ? $"g{related.Alias}" : null
                }),
                constraintRefs = PersistentGoalState.IsClosed(goal.State) ? [] : goal.ConstraintRefs.Select(id => state.Goals.SelectMany(node => node.Details)
                    .FirstOrDefault(detail => detail.Id == id)).Where(detail => detail is not null).Select(detail => $"d{detail!.Alias}")
            })
        };
    }
}
