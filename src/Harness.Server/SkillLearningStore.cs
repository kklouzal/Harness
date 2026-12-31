using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

// One cursor per immutable scope and one frozen packet per bounded source window.
// Only source identities are retained: every stage reloads original evidence.
internal sealed class SkillLearningStore(IConfiguration configuration, SkillStore catalog)
{
    internal const string EvidenceWindowReason = "evidence_window_bytes";
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS skill_learning_scopes(
            scope_id uuid PRIMARY KEY REFERENCES execution_scopes(id) ON DELETE CASCADE,
            after_at timestamptz NOT NULL,
            after_kind integer NOT NULL DEFAULT -1,
            after_id uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
            last_checked_at timestamptz NOT NULL DEFAULT '-infinity',
            unresolved jsonb NOT NULL DEFAULT '[]', open_sources jsonb NOT NULL DEFAULT '[]',
            -- Null means history never requested; infinity means requested/completed.
            -- Finite/-infinity values are the pending historical cursor.
            history_after_at timestamptz, history_after_kind integer NOT NULL DEFAULT -1,
            history_after_id uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
            -- Immutable enrollment boundary: historical sources are before this instant.
            history_before timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS skill_learning_jobs(
            id uuid PRIMARY KEY,
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            evidence_epoch bigint NOT NULL,
            mode text NOT NULL CHECK(mode IN ('shadow','active')),
            published_count integer NOT NULL DEFAULT 0,
            publication_disposition text,
            stage text NOT NULL CHECK(stage IN ('discovery','distill','review','publish','done','failed','stale')),
            state jsonb NOT NULL CHECK(octet_length(state::text)<=65536),
            attempts integer NOT NULL DEFAULT 0 CHECK(attempts BETWEEN 0 AND 3),
            available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            failure_category text,
            UNIQUE(scope_id,id));
        CREATE UNIQUE INDEX IF NOT EXISTS skill_learning_one_pending_scope
            ON skill_learning_jobs(scope_id) WHERE stage IN ('discovery','distill','review','publish');
        CREATE INDEX IF NOT EXISTS skill_learning_ready ON skill_learning_jobs(available_at,id)
            WHERE stage IN ('discovery','distill','review','publish');
        CREATE TABLE IF NOT EXISTS skill_learning_calls(
            id uuid PRIMARY KEY,
            job_id uuid NOT NULL REFERENCES skill_learning_jobs(id) ON DELETE CASCADE,
            stage text NOT NULL,
            provider_id uuid NOT NULL,
            status text NOT NULL CHECK(status IN ('started','completed','failed','unknown','deferred')),
            prompt_tokens integer,
            completion_tokens integer,
            total_tokens integer,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            CHECK(prompt_tokens IS NULL OR prompt_tokens>=0),
            CHECK(completion_tokens IS NULL OR completion_tokens>=0),
            CHECK(total_tokens IS NULL OR total_tokens>=0));
        CREATE INDEX IF NOT EXISTS skill_learning_calls_started_provider_idx
            ON skill_learning_calls(provider_id) WHERE status='started';
        CREATE INDEX IF NOT EXISTS skill_learning_messages_cursor ON messages
            (execution_scope_id,(COALESCE(goal_ledger_changed_at,created_at)),id);
        CREATE INDEX IF NOT EXISTS skill_learning_user_setup ON messages
            (execution_scope_id,(COALESCE(goal_ledger_changed_at,created_at)),id) WHERE role='user';
        CREATE INDEX IF NOT EXISTS skill_learning_tools_cursor ON tool_executions
            (run_id,(COALESCE(goal_ledger_changed_at,completed_at)),id) WHERE completed_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS skill_learning_pending_groups ON tool_executions(run_id,provider_turn_id)
            WHERE status IN ('pending','running');
        CREATE INDEX IF NOT EXISTS skill_learning_group_receipts ON tool_executions(run_id,provider_turn_id)
            WHERE completed_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS skill_learning_source_refs ON skill_learning_jobs USING gin((state->'Sources'));
        CREATE INDEX IF NOT EXISTS skill_learning_open_source_refs ON skill_learning_scopes USING gin(open_sources);
        -- Measured: the job FK cascade of the terminal purge,
        -- the purge and changed-packet scans of every selection pass, and the scope rotation.
        CREATE INDEX IF NOT EXISTS skill_learning_calls_job_idx ON skill_learning_calls(job_id);
        CREATE INDEX IF NOT EXISTS skill_learning_jobs_terminal_idx ON skill_learning_jobs(updated_at,id)
            WHERE stage IN ('done','failed','stale');
        CREATE INDEX IF NOT EXISTS skill_learning_jobs_source_changed_idx ON skill_learning_jobs(updated_at,id)
            WHERE stage='stale' AND failure_category='source_changed';
        -- Windows Dreaming marked and not yet started, which every selection pass looks for (PromoteFlaggedWindowsAsync),
        -- oldest first per scope; without it the pass reads every finished window the retention keeps.
        CREATE INDEX IF NOT EXISTS skill_learning_jobs_dream_queued_idx ON skill_learning_jobs(scope_id,created_at,id)
            WHERE stage='done' AND state->>'Flag' LIKE 'queued:%';
        CREATE INDEX IF NOT EXISTS skill_learning_scopes_checked_idx ON skill_learning_scopes(last_checked_at,scope_id);
        -- Schema 73: SECURITY DEFINER, and the owner of the changed row named in both updates. Under the serving role's
        -- row-level policies neither GIN index can be used, for jsonb's @> is not leakproof: every changed row then read
        -- every packet of the owner.
        CREATE OR REPLACE FUNCTION invalidate_skill_learning_source() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $$
        DECLARE changed jsonb := jsonb_build_array(jsonb_build_object('Kind',CASE TG_TABLE_NAME WHEN 'messages' THEN 'message' WHEN 'exec_jobs' THEN 'job' ELSE 'tool' END,'Id',OLD.id));
        BEGIN
            IF TG_OP='UPDATE' THEN
                IF TG_TABLE_NAME='messages' THEN
                    IF NEW.content IS NOT DISTINCT FROM OLD.content THEN RETURN NEW; END IF;
                ELSIF TG_TABLE_NAME='exec_jobs' THEN
                    IF NEW.learning_evidence IS NOT DISTINCT FROM OLD.learning_evidence THEN RETURN NEW; END IF;
                ELSE
                    IF (NEW.provider_tool_name,NEW.provider_arguments_json,NEW.command,NEW.provider_result_content,NEW.status,NEW.stdout,NEW.stderr,NEW.error)
                       IS NOT DISTINCT FROM (OLD.provider_tool_name,OLD.provider_arguments_json,OLD.command,OLD.provider_result_content,OLD.status,OLD.stdout,OLD.stderr,OLD.error)
                    THEN RETURN NEW; END IF;
                END IF;
            END IF;
            -- Cascading scope deletion may remove the parent before source triggers fire.
            -- Do not update its doomed children and recheck an already-removed FK parent.
            -- Two GIN probes joined by UNION ALL: an OR of the containment with a subquery
            -- cannot use either index and scanned every cursor on each source change. MATERIALIZED, so that the
            -- probes come first: by the planner's guess, reading every packet of a scope may look as cheap.
            WITH learned AS MATERIALIZED (
                SELECT open_scope.scope_id FROM skill_learning_scopes open_scope WHERE open_scope.open_sources @> changed
                UNION ALL
                SELECT packet.scope_id FROM skill_learning_jobs packet WHERE packet.state->'Sources' @> changed)
            UPDATE skill_learning_scopes cursor SET unresolved='[]',open_sources='[]'
            WHERE EXISTS(SELECT 1 FROM execution_scopes parent WHERE parent.id=cursor.scope_id AND parent.owner_user_id=OLD.owner_user_id)
              AND scope_id IN (SELECT learned.scope_id FROM learned);
            WITH learned AS MATERIALIZED (
                SELECT packet.id,packet.scope_id FROM skill_learning_jobs packet WHERE packet.state->'Sources' @> changed)
            UPDATE skill_learning_jobs job SET
              stage=CASE WHEN stage IN ('discovery','distill','review','publish') THEN 'stale' ELSE stage END,
              state=state || '{"Candidate":null,"Routines":[],"Unresolved":[],"CandidateEvidence":[],"Reads":[]}'::jsonb,
              failure_category='source_changed',updated_at=clock_timestamp()
            WHERE job.id IN (SELECT learned.id FROM learned
                JOIN execution_scopes parent ON parent.id=learned.scope_id AND parent.owner_user_id=OLD.owner_user_id)
              AND state->'Sources' @> changed;
            IF TG_OP='DELETE' THEN RETURN OLD; END IF;
            RETURN NEW;
        END $$;
        DO $definer$ BEGIN
            EXECUTE format('ALTER FUNCTION invalidate_skill_learning_source() SET search_path = %I, pg_temp', current_schema());
        END $definer$;
        REVOKE ALL ON FUNCTION invalidate_skill_learning_source() FROM PUBLIC;
        DROP TRIGGER IF EXISTS skill_learning_message_changed ON messages;
        CREATE TRIGGER skill_learning_message_changed AFTER UPDATE OF content OR DELETE ON messages
            FOR EACH ROW EXECUTE FUNCTION invalidate_skill_learning_source();
        CREATE INDEX IF NOT EXISTS skill_learning_jobs_cursor ON exec_jobs(originating_run_id,learning_evidence_at,id)
            WHERE learning_evidence IS NOT NULL;
        DROP TRIGGER IF EXISTS skill_learning_job_changed ON exec_jobs;
        CREATE TRIGGER skill_learning_job_changed AFTER UPDATE OF learning_evidence OR DELETE ON exec_jobs
            FOR EACH ROW EXECUTE FUNCTION invalidate_skill_learning_source();
        DROP TRIGGER IF EXISTS skill_learning_tool_changed ON tool_executions;
        -- Only a completed call can be a source (ToolSourceSql), so its start and its end have nothing to look for.
        CREATE TRIGGER skill_learning_tool_changed AFTER UPDATE OR DELETE ON tool_executions
            FOR EACH ROW WHEN (OLD.completed_at IS NOT NULL) EXECUTE FUNCTION invalidate_skill_learning_source();
        """;

    internal async Task<int> RequestHistoryAsync(Guid owner, Guid? agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_learning_scopes(scope_id,after_at,history_before,history_after_at)
            SELECT s.id,'-infinity','-infinity','infinity' FROM execution_scopes s
            JOIN conversations c ON c.id=s.conversation_id AND c.owner_user_id=s.owner_user_id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
            WHERE s.owner_user_id=@owner AND (@agent::uuid IS NULL OR c.agent_id=@agent) AND s.kind<>'legacy_unknown'
            ON CONFLICT(scope_id) DO UPDATE SET history_after_at='-infinity'
            WHERE skill_learning_scopes.history_after_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agent ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(token);
    }

    // A failed job whose evidence changed afterwards is retried too (the source trigger relabels it source_changed). The
    // retry takes the scope's current evidence epoch, which edits, resets and rewinds advance: the frozen sources are
    // still checked by hash and visibility at every stage, and a changed one hands the window to the changed-packet
    // reconciliation (SourceChangedAsync), so a later edit elsewhere cannot leave the retried window stale for good.
    internal async Task<int> RetryAsync(Guid owner, Guid? agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH selected AS MATERIALIZED (
                SELECT j.id,settings.mode,s.evidence_epoch FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                JOIN conversations c ON c.id=s.conversation_id
                JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
                WHERE s.owner_user_id=@owner AND (@agent::uuid IS NULL OR c.agent_id=@agent) AND j.stage='failed'
                  AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs p WHERE p.scope_id=j.scope_id AND p.stage IN ('discovery','distill','review','publish'))
                  AND j.id=(SELECT first.id FROM skill_learning_jobs first WHERE first.scope_id=j.scope_id AND first.stage='failed'
                      ORDER BY first.created_at,first.id LIMIT 1)
                ORDER BY j.created_at,j.id LIMIT 100 FOR UPDATE OF c SKIP LOCKED
            ) UPDATE skill_learning_jobs j SET
                -- A confirmation or usage review asks its own question again (at its distill stage); a window learns again
                -- from discovery, keeping its flag and note (a skill_save request stays requested).
                stage=CASE WHEN jsonb_typeof(j.state->'Usage')='object' OR jsonb_typeof(j.state->'Confirm')='object' THEN 'distill' ELSE 'discovery' END,
                attempts=0,mode=selected.mode,evidence_epoch=selected.evidence_epoch,
                state=jsonb_build_object('Sources',j.state->'Sources','Routines','[]'::jsonb,'RoutineIndex',0,
                    'Candidate',NULL,'CandidateEvidence','[]'::jsonb,'Unresolved','[]'::jsonb,
                    'ExistingSkillId',NULL,'ExpectedRevision',NULL,'Reads','[]'::jsonb,'ReadExpansions',0,
                    'Flag',j.state->'Flag','Note',j.state->'Note','Usage',j.state->'Usage','Confirm',j.state->'Confirm'),
                available_at=clock_timestamp(),updated_at=clock_timestamp(),failure_category=NULL
            FROM selected WHERE j.id=selected.id AND j.stage='failed';
            """, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agent ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(token);
    }

    internal async Task<SkillLearningStatus> GetStatusAsync(Guid owner, Guid? agent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            WITH jobs AS MATERIALIZED (
                SELECT j.id,j.stage,j.failure_category,j.updated_at FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                JOIN conversations c ON c.id=s.conversation_id WHERE s.owner_user_id=@owner AND (@agent::uuid IS NULL OR c.agent_id=@agent)
            ), calls AS (
                SELECT count(*) FILTER(WHERE status<>'deferred') AS calls,COALESCE(sum(prompt_tokens),0) AS prompt,COALESCE(sum(completion_tokens),0) AS completion,
                  count(*) FILTER(WHERE prompt_tokens IS NULL OR completion_tokens IS NULL) AS unknown
                FROM skill_learning_calls WHERE job_id IN (SELECT id FROM jobs)
            ) SELECT (SELECT count(*) FROM jobs WHERE stage IN ('discovery','distill','review','publish')),
                (SELECT count(*) FROM jobs WHERE stage='done'),(SELECT count(*) FROM jobs WHERE stage='failed'),(SELECT count(*) FROM jobs WHERE stage='stale'),
                calls,prompt,completion,unknown,(SELECT failure_category FROM jobs WHERE stage='failed' ORDER BY updated_at DESC,id DESC LIMIT 1),
                (SELECT count(*) FROM skill_learning_scopes cursor JOIN execution_scopes s ON s.id=cursor.scope_id
                    JOIN conversations c ON c.id=s.conversation_id
                    WHERE s.owner_user_id=@owner AND (@agent::uuid IS NULL OR c.agent_id=@agent)
                      -- As the selection: nothing waits to be read while the owner's mode is Disabled.
                      AND EXISTS(SELECT 1 FROM user_skill_settings settings WHERE settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled')
                      AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs j WHERE j.scope_id=s.id AND j.stage IN ('discovery','distill','review','publish'))
                      AND {UnreadEvidenceSql("cursor", "s")}) FROM calls;
            """, connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agent ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8))
        { Waiting = reader.GetInt64(9) };
    }

    private const string ExhaustedAttemptsSql = """
        WITH exhausted AS (
            UPDATE skill_learning_jobs SET stage='failed',
              state=state || '{"Candidate":null,"Routines":[],"Unresolved":[],"Reads":[]}'::jsonb,
              failure_category='attempts_exhausted',updated_at=clock_timestamp()
            WHERE stage IN ('discovery','distill','review') AND attempts>=3
              AND scope_id IN (SELECT id FROM execution_scopes WHERE owner_user_id=@owner)
            RETURNING id
        ) UPDATE skill_learning_calls SET status='unknown',completed_at=clock_timestamp()
          WHERE status='started' AND job_id IN (SELECT id FROM exhausted);
        """;

    // Startup settlement of every account: calls in flight at the crash have an unknown outcome.
    internal async Task RecoverAsync(CancellationToken token)
    {
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, token))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
            await using var command = new NpgsqlCommand(ExhaustedAttemptsSql + """
                UPDATE skill_learning_calls SET status='unknown',completed_at=clock_timestamp()
                WHERE status='started' AND job_id IN (
                    SELECT job.id FROM skill_learning_jobs job JOIN execution_scopes scope ON scope.id=job.scope_id
                    WHERE scope.owner_user_id=@owner);
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await command.ExecuteNonQueryAsync(token);
        }
    }

    internal async Task<SkillLearningJob?> NextAsync(CancellationToken token) => (await SelectAsync(token)).Job;

    private readonly OwnerRotation _rotation = new();
    internal static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(120);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);
    private const int PurgeBatch = 100;
    private const int PurgeBatchesPerOwner = 20;
    private long _purgeDue = long.MinValue;

    // Retention, not model work: it visits every account in any state (spec 8.3), so a disabled account's
    // terminal jobs expire like an active one's. Bounded committed batches per owner; at most hourly.
    internal async Task<int> PurgeTerminalAsync(CancellationToken token)
    {
        var removed = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(connectionString, token))
        {
            for (var batch = 0; batch < PurgeBatchesPerOwner; batch++)
            {
                await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, token);
                await using var purge = new NpgsqlCommand("""
                    DELETE FROM skill_learning_jobs WHERE id IN (
                        SELECT id FROM skill_learning_jobs WHERE stage IN ('done','failed','stale')
                          AND scope_id IN (SELECT id FROM execution_scopes WHERE owner_user_id=@owner)
                          AND updated_at<clock_timestamp()-@retention ORDER BY updated_at,id LIMIT @batch);
                    """, scope.Connection);
                purge.Parameters.AddWithValue("owner", owner);
                purge.Parameters.AddWithValue("retention", TerminalRetention);
                purge.Parameters.AddWithValue("batch", PurgeBatch);
                var count = await purge.ExecuteNonQueryAsync(token);
                removed += count;
                if (count < PurgeBatch) break;
            }
        }
        return removed;
    }

    // Selection starts model work, so it visits active owners only, and returns the first job any yields.
    // An owner `canLearn` declines (no usable learning provider) is passed over whole: nothing is frozen or
    // selected for it, so its evidence and queued history wait behind their cursors instead of failing.
    internal async Task<SkillLearningSelection> SelectAsync(CancellationToken token,
        Func<Guid, CancellationToken, Task<bool>>? canLearn = null)
    {
        if (Environment.TickCount64 >= _purgeDue)
        {
            // Due again in an hour even if this pass fails: the failure reaches the worker once, and a failing
            // purge cannot hold up selection on every later pass.
            _purgeDue = Environment.TickCount64 + (long)PurgeInterval.TotalMilliseconds;
            await PurgeTerminalAsync(token);
        }
        var progressed = false;
        foreach (var owner in _rotation.Order(await AccountDirectory.ActiveOwnersAsync(connectionString, token)))
        {
            if (canLearn is not null && !await canLearn(owner, token)) continue;
            _rotation.Served(owner);
            var selection = await SelectAsync(owner, token);
            if (selection.Job is not null) return selection;
            progressed |= selection.MadeProgress;
        }
        return new(null, progressed);
    }

    private async Task<SkillLearningSelection> SelectAsync(Guid owner, CancellationToken token)
    {
        // Reconciliation is restart-safe and excludes historical scopes until explicitly requested.
        await using (var scope = await OwnerDb.ScopeAsync(connectionString, owner, token))
        await using (var enroll = new NpgsqlCommand(ExhaustedAttemptsSql + """
            INSERT INTO skill_learning_scopes(scope_id,after_at,history_before)
            SELECT s.id,settings.learning_started_at,settings.learning_started_at FROM execution_scopes s
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
                AND settings.mode<>'disabled' AND settings.learning_started_at IS NOT NULL
            WHERE s.owner_user_id=@owner AND s.kind<>'legacy_unknown' AND NOT EXISTS(SELECT 1 FROM skill_learning_scopes cursor WHERE cursor.scope_id=s.id)
            """ + $"  AND NOT {AgentHeartbeat.ConversationSql("s.conversation_id")}" + """

            ORDER BY s.id LIMIT 100
            ON CONFLICT DO NOTHING;
            """, scope.Connection))
        {
            enroll.Parameters.AddWithValue("owner", owner);
            await enroll.ExecuteNonQueryAsync(token);
        }
        var reconciled = await ReconcileChangedPacketAsync(owner, token);
        reconciled |= await PromoteFlaggedWindowsAsync(owner, token) > 0;
        await using (var scope = await OwnerDb.ScopeAsync(connectionString, owner, token))
        await using (var pending = new NpgsqlCommand("""
            SELECT j.id,s.owner_user_id,c.agent_id,s.conversation_id,s.id,j.evidence_epoch,j.stage,j.attempts,j.state::text,j.mode
            FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
            JOIN conversations c ON c.id=s.conversation_id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
            WHERE s.owner_user_id=@owner AND j.stage IN ('discovery','distill','review','publish') AND j.available_at<=clock_timestamp()
            ORDER BY j.available_at,j.id LIMIT 1;
            """, scope.Connection))
        {
            pending.Parameters.AddWithValue("owner", owner);
            await using var reader = await pending.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) return new(ReadJob(reader), true);
        }
        var progressed = reconciled;
        for (var scan = 0; scan < 32; scan++)
        {
            var selected = await FreezeNextAsync(owner, token);
            if (selected.Job is not null) return selected;
            if (!selected.MadeProgress) return new(null, progressed);
            progressed = true;
        }
        return new(null, progressed);
    }

    private async Task<bool> ReconcileChangedPacketAsync(Guid owner, CancellationToken token)
    {
        Guid id, conversation, scope;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var select = new NpgsqlCommand("""
            SELECT j.id,s.conversation_id,s.id
            FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode=j.mode
            WHERE s.owner_user_id=@owner AND j.stage='stale' AND j.failure_category='source_changed'
              AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs pending WHERE pending.scope_id=s.id AND pending.stage IN ('discovery','distill','review','publish'))
            ORDER BY j.updated_at,j.id LIMIT 1;
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("owner", owner);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            id = reader.GetGuid(0); conversation = reader.GetGuid(1); scope = reader.GetGuid(2);
        }
        if (!await FenceAsync(connection, transaction, owner, conversation, token)) return false;
        long epoch;
        SkillLearningState previous;
        await using (var read = new NpgsqlCommand("""
            SELECT s.evidence_epoch,j.state::text FROM skill_learning_jobs j
            JOIN execution_scopes s ON s.id=j.scope_id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode=j.mode
            WHERE j.id=@id AND j.stage='stale' AND j.failure_category='source_changed'
              AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs pending WHERE pending.scope_id=s.id AND pending.stage IN ('discovery','distill','review','publish'))
            FOR UPDATE OF j;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", id);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return false;
            epoch = reader.GetInt64(0); previous = JsonSerializer.Deserialize<SkillLearningState>(reader.GetString(1))!;
        }
        var surviving = new List<SkillLearningSource>();
        foreach (var original in previous.Sources)
        {
            var source = await ReadSourceAsync(connection, transaction, scope, original, token, project: false);
            if (source is not null) surviving.Add(original with { Hash = source.Value.Hash, Length = source.Value.Length });
        }
        // A window learns again from discovery with its flag and note; a confirmation or usage review over changed evidence
        // ends, and the next maintenance pass asks again from current records (as after a mode change).
        var (stage, state) = Restarted(previous with { Sources = surviving.ToArray() });
        await RequeueUsesAsync(connection, transaction, owner, previous.Usage, token);
        if (surviving.Count == 0) stage = "stale";
        await using (var update = new NpgsqlCommand("""
            UPDATE skill_learning_jobs SET stage=@stage,state=@state,evidence_epoch=@epoch,attempts=0,
                failure_category=@failure,available_at=clock_timestamp(),updated_at=clock_timestamp()
            WHERE id=@id AND stage='stale' AND failure_category='source_changed';
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", id); update.Parameters.AddWithValue("epoch", epoch);
            update.Parameters.AddWithValue("stage", stage);
            update.Parameters.AddWithValue("state", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(state));
            update.Parameters.AddWithValue("failure", NpgsqlDbType.Text, surviving.Count == 0 ? "sources_unavailable" : DBNull.Value);
            await update.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    // What makes a row of a scope learning evidence, shared by the descriptor query, the active-work eligibility
    // count and the dormant-scope test of the selection, so the three cannot drift apart. A branch's copies are not.
    private static string MessageSourceSql(string m) =>
        $"{m}.role IN ('user','assistant') AND {m}.copied_from_id IS NULL AND {TranscriptVisibility.MessageSql(m)}";
    private static string ToolSourceSql(string t) =>
        $"{t}.completed_at IS NOT NULL AND {t}.raw_payload_retired_at IS NULL AND {t}.copied_from_id IS NULL AND {TranscriptVisibility.ToolSql(t)} "
        + $"AND COALESCE({t}.provider_tool_name,'exec') NOT IN ('skill_lookup','skill_save','goal_status','goal_update','timer_status','memory_search','memory_get','memory_list','memory_edit','context_status','context_compact','ledger','subagent','team','subagent_create','subagent_status','subagent_cancel','subagent_wait')";
    private static string JobSourceSql(string j) =>
        $"{j}.learning_evidence IS NOT NULL AND {j}.learning_evidence_at IS NOT NULL AND {TranscriptVisibility.ExecJobSql(j)}";

    // Whether learning can still read something of run r (RunSourcesAsync would return a source).
    internal static string RunReadableSql(string r) => $"""
        (EXISTS(SELECT 1 FROM messages m WHERE m.run_id={r}.id AND m.execution_scope_id={r}.execution_scope_id AND {MessageSourceSql("m")})
            OR EXISTS(SELECT 1 FROM tool_executions t WHERE t.run_id={r}.id AND {ToolSourceSql("t")})
            OR EXISTS(SELECT 1 FROM exec_jobs j WHERE j.originating_run_id={r}.id AND {JobSourceSql("j")}))
        """;

    // A scope with something left to read: its history pass is open, or it has a source after its cursor that the
    // descriptor query could return (that query's conditions, less the run-group and history bounds, which only
    // narrow it). Shared by the selection and the status count, so "waiting" means what the worker would visit.
    private static string UnreadEvidenceSql(string cursor, string s) => $"""
        ({cursor}.history_after_at IS NOT NULL AND {cursor}.history_after_at<>'infinity'
                OR EXISTS(SELECT 1 FROM messages m WHERE m.execution_scope_id={s}.id AND {MessageSourceSql("m")}
                  AND COALESCE(m.goal_ledger_changed_at,m.created_at)>={cursor}.after_at
                  AND (COALESCE(m.goal_ledger_changed_at,m.created_at),0,m.id)>({cursor}.after_at,{cursor}.after_kind,{cursor}.after_id))
                OR EXISTS(SELECT 1 FROM runs r JOIN tool_executions t ON t.run_id=r.id
                  WHERE r.execution_scope_id={s}.id AND {ToolSourceSql("t")}
                  AND COALESCE(t.goal_ledger_changed_at,t.completed_at)>={cursor}.after_at
                  AND (COALESCE(t.goal_ledger_changed_at,t.completed_at),1,t.id)>({cursor}.after_at,{cursor}.after_kind,{cursor}.after_id))
                OR EXISTS(SELECT 1 FROM runs r JOIN exec_jobs j ON j.originating_run_id=r.id
                  WHERE r.execution_scope_id={s}.id AND {JobSourceSql("j")}
                  AND j.learning_evidence_at>={cursor}.after_at
                  AND (j.learning_evidence_at,2,j.id)>({cursor}.after_at,{cursor}.after_kind,{cursor}.after_id)))
        """;

    private async Task<SkillLearningSelection> FreezeNextAsync(Guid owner, CancellationToken token)
    {
        Guid scope, agent, conversation, afterId;
        DateTime afterAt;
        int afterKind;
        SkillUnresolved[] unresolved;
        SkillLearningSource[] openSources;
        bool historical;
        DateTime historyBefore;
        string mode;
        string? requestNote = null;
        var requested = false;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // A scope is checked only while it has something left to read (UnreadEvidenceSql). Any other check would
        // find no descriptor and only record the check time, so a
        // dormant scope (a finished cron occurrence or subagent child, an idle conversation) costs this
        // statement's index probes instead of a locked check every minute.
        await using (var select = new NpgsqlCommand($"""
            SELECT s.id,c.agent_id,s.conversation_id
            FROM skill_learning_scopes cursor JOIN execution_scopes s ON s.id=cursor.scope_id
            JOIN conversations c ON c.id=s.conversation_id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
            WHERE s.owner_user_id=@owner AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs j WHERE j.scope_id=s.id AND j.stage IN ('discovery','distill','review','publish'))
              -- A multi-user channel conversation is not mined unless its binding allows memory lookups (the memory rule).
              AND NOT harness_memory_lookups_blocked(s.owner_user_id,s.conversation_id)
              AND (cursor.last_checked_at<clock_timestamp()-interval '1 minute' OR cursor.requested_at>cursor.last_checked_at)
              AND {UnreadEvidenceSql("cursor", "s")}
            ORDER BY cursor.requested_at IS NULL,cursor.last_checked_at,s.id LIMIT 1;
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("owner", owner);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return new(null, false);
            scope = reader.GetGuid(0); agent = reader.GetGuid(1); conversation = reader.GetGuid(2);

        }
        if (!await FenceAsync(connection, transaction, owner, conversation, token)) return new(null, true);
        await using (var pending = new NpgsqlCommand("SELECT 1 FROM skill_learning_jobs WHERE scope_id=@scope AND stage IN ('discovery','distill','review','publish')", connection, transaction))
        {
            pending.Parameters.AddWithValue("scope", scope);
            if (await pending.ExecuteScalarAsync(token) is not null) return new(null, true);
        }
        long epoch;
        // Read mutable cursors and open descriptors only after the source fence.
        // A correction may have cleared them while this scope awaited its lock.
        await using (var current = new NpgsqlCommand("""
            SELECT s.evidence_epoch,COALESCE(NULLIF(cursor.history_after_at,'infinity'::timestamptz),cursor.after_at),
              CASE WHEN cursor.history_after_at IS NOT NULL AND cursor.history_after_at<>'infinity' THEN cursor.history_after_kind ELSE cursor.after_kind END,
              CASE WHEN cursor.history_after_at IS NOT NULL AND cursor.history_after_at<>'infinity' THEN cursor.history_after_id ELSE cursor.after_id END,
              cursor.unresolved::text,cursor.history_after_at IS NOT NULL AND cursor.history_after_at<>'infinity',cursor.history_before,
              cursor.open_sources::text,settings.mode,cursor.requested_at IS NOT NULL,cursor.request_note
            FROM execution_scopes s JOIN skill_learning_scopes cursor ON cursor.scope_id=s.id
            JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
            WHERE s.id=@scope AND settings.mode<>'disabled';
            """, connection, transaction))
        {
            current.Parameters.AddWithValue("scope", scope);
            await using var reader = await current.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return new(null, true);
            epoch = reader.GetInt64(0); afterAt = reader.GetDateTime(1); afterKind = reader.GetInt32(2); afterId = reader.GetGuid(3);
            unresolved = JsonSerializer.Deserialize<SkillUnresolved[]>(reader.GetString(4))!;
            historical = reader.GetBoolean(5); historyBefore = reader.GetDateTime(6);
            openSources = JsonSerializer.Deserialize<SkillLearningSource[]>(reader.GetString(7))!; mode = reader.GetString(8);
            // A pass over past conversations reads older windows first; the request waits for this scope's current one.
            requested = reader.GetBoolean(9) && !historical; requestNote = requested && !reader.IsDBNull(10) ? reader.GetString(10) : null;
        }
        // A completed member of an unfinished group is not yet an iteration boundary.
        // Stop before its first receipt rather than skipping it and losing it behind the cursor.
        var through = DateTime.MaxValue;
        await using (var boundary = new NpgsqlCommand("""
            SELECT min(COALESCE(t.goal_ledger_changed_at,t.completed_at))
            FROM runs r JOIN tool_executions sibling ON sibling.run_id=r.id AND sibling.status IN ('pending','running')
            JOIN tool_executions t ON t.run_id=sibling.run_id AND t.provider_turn_id=sibling.provider_turn_id
              AND t.completed_at IS NOT NULL
            WHERE r.execution_scope_id=@scope;
            """, connection, transaction))
        {
            boundary.Parameters.AddWithValue("scope", scope);
            if (await boundary.ExecuteScalarAsync(token) is DateTime cutoff) through = cutoff;
        }
        // During active work, wait for a useful volume of fully settled tool groups, unless the user asked for a skill
        // (skill_save): then the window freezes at once, up to the first unsettled group.
        // Completed receipts have immutable source proofs; pending siblings cannot certify a group.
        if (!requested)
        {
            await using (var eligibility = new NpgsqlCommand($"""
                SELECT NOT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@conversation AND status IN ('queued','running'))
                  OR 32=(SELECT count(*) FROM (
                    SELECT t.run_id,COALESCE(t.provider_turn_id,t.id) FROM tool_executions t
                    JOIN runs r ON r.id=t.run_id
                    WHERE r.execution_scope_id=@scope AND {ToolSourceSql("t")}
                      AND (COALESCE(t.goal_ledger_changed_at,t.completed_at),1,t.id)>(@at,@kind,@id)
                      AND COALESCE(t.goal_ledger_changed_at,t.completed_at)<@through
                      AND (NOT @historical OR COALESCE(t.goal_ledger_changed_at,t.completed_at)<@before)
                      AND NOT EXISTS(SELECT 1 FROM tool_executions sibling WHERE sibling.run_id=t.run_id
                        AND sibling.provider_turn_id=t.provider_turn_id AND sibling.status IN ('pending','running'))
                    GROUP BY t.run_id,COALESCE(t.provider_turn_id,t.id) LIMIT 32) settled);
                """, connection, transaction))
            {
                eligibility.Parameters.AddWithValue("conversation", conversation); eligibility.Parameters.AddWithValue("scope", scope);
                eligibility.Parameters.AddWithValue("at", afterAt); eligibility.Parameters.AddWithValue("kind", afterKind);
                eligibility.Parameters.AddWithValue("id", afterId); eligibility.Parameters.AddWithValue("historical", historical);
                eligibility.Parameters.AddWithValue("before", historyBefore); eligibility.Parameters.AddWithValue("through", through);
                if (await eligibility.ExecuteScalarAsync(token) is not true)
                {
                    await using var checkedScope = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at=clock_timestamp() WHERE scope_id=@scope", connection, transaction);
                    checkedScope.Parameters.AddWithValue("scope", scope); await checkedScope.ExecuteNonQueryAsync(token);
                    await transaction.CommitAsync(token);
                    return new(null, true);
                }
            }
        }
        // Fetch descriptors first. Hashing and projection happen only after the bounded LIMIT.
        var sources = new List<SkillLearningSource>();
        await using (var source = new NpgsqlCommand($"""
            WITH descriptors AS MATERIALIZED (
                (SELECT m.id,COALESCE(m.goal_ledger_changed_at,m.created_at) AS at,0 AS kind
                FROM messages m WHERE m.execution_scope_id=@scope AND {MessageSourceSql("m")}
                  AND COALESCE(m.goal_ledger_changed_at,m.created_at)<@through
                  AND (NOT @historical OR COALESCE(m.goal_ledger_changed_at,m.created_at)<@before)
                  AND (COALESCE(m.goal_ledger_changed_at,m.created_at),0,m.id)>(@at,@kind,@id)
                ORDER BY COALESCE(m.goal_ledger_changed_at,m.created_at),m.id LIMIT 32)
                UNION ALL
                (SELECT t.id,COALESCE(t.goal_ledger_changed_at,t.completed_at),1
                FROM tool_executions t JOIN runs r ON r.id=t.run_id
                WHERE r.execution_scope_id=@scope AND {ToolSourceSql("t")}
                  AND COALESCE(t.goal_ledger_changed_at,t.completed_at)<@through
                  AND (NOT @historical OR COALESCE(t.goal_ledger_changed_at,t.completed_at)<@before)
                  AND (COALESCE(t.goal_ledger_changed_at,t.completed_at),1,t.id)>(@at,@kind,@id)
                ORDER BY COALESCE(t.goal_ledger_changed_at,t.completed_at),t.id LIMIT 32)
                UNION ALL
                (SELECT j.id,j.learning_evidence_at,2
                FROM exec_jobs j JOIN runs r ON r.id=j.originating_run_id
                WHERE r.execution_scope_id=@scope AND {JobSourceSql("j")}
                  AND j.learning_evidence_at<@through AND (NOT @historical OR j.learning_evidence_at<@before)
                  AND (j.learning_evidence_at,2,j.id)>(@at,@kind,@id)
                ORDER BY j.learning_evidence_at,j.id LIMIT 32)
            ) SELECT id,at,kind FROM descriptors ORDER BY at,kind,id LIMIT 32;
            """, connection, transaction))
        {
            source.Parameters.AddWithValue("scope", scope); source.Parameters.AddWithValue("at", afterAt);
            source.Parameters.AddWithValue("through", through);
            source.Parameters.AddWithValue("historical", historical); source.Parameters.AddWithValue("before", historyBefore);
            source.Parameters.AddWithValue("kind", afterKind); source.Parameters.AddWithValue("id", afterId);
            await using var reader = await source.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                sources.Add(new(reader.GetInt32(2) switch { 0 => "message", 1 => "tool", _ => "job" }, reader.GetGuid(0), reader.GetDateTime(1), ""));
        }
        var descriptors = sources;
        // Nothing new in this scope: no job can be frozen, so the carried sources need not be
        // re-read and re-hashed. Only the check time (and a finished history pass) is recorded.
        if (descriptors.Count == 0)
        {
            await MarkCheckedAsync(connection, transaction, scope, historical && through == DateTime.MaxValue, token);
            await transaction.CommitAsync(token);
            return new(null, true);
        }
        // The nearest preceding user request explains this same-scope work without
        // importing anything newer into historical evidence. It remains original,
        // source-linked evidence and follows the normal typed-provenance projection.
        if (descriptors[0].Kind != "job")
        {
            await using var setup = new NpgsqlCommand($"""
                SELECT id,COALESCE(goal_ledger_changed_at,created_at) FROM messages
                WHERE execution_scope_id=@scope AND role='user' AND copied_from_id IS NULL AND {TranscriptVisibility.MessageSql("messages")}
                  AND NOT EXISTS(SELECT 1 FROM messages included WHERE included.id=ANY(@included) AND included.role='user')
                  AND COALESCE(goal_ledger_changed_at,created_at)<@first
                ORDER BY COALESCE(goal_ledger_changed_at,created_at) DESC,id DESC LIMIT 1;
                """, connection, transaction);
            setup.Parameters.AddWithValue("scope", scope); setup.Parameters.AddWithValue("first", descriptors[0].At);
            setup.Parameters.AddWithValue("included", descriptors.Where(item => item.Kind == "message").Select(item => item.Id).ToArray());
            SkillLearningSource? previousUser = null;
            await using (var reader = await setup.ExecuteReaderAsync(token))
                if (await reader.ReadAsync(token)) previousUser = new("message", reader.GetGuid(0), reader.GetDateTime(1), "");
            if (previousUser is not null && !openSources.Any(item => item.Id == previousUser.Id))
            {
                var original = await ReadSourceAsync(connection, transaction, scope, previousUser, token, project: false);
                if (original is not null)
                    openSources = [.. openSources, previousUser with { Hash = original.Value.Hash, Length = original.Value.Length, RelatedContext = true }];
            }
        }
        sources = [];
        var carried = new List<SkillLearningSource>();
        var carriedBytes = new Dictionary<Guid, int>();
        var usedBytes = 2;
        foreach (var open in openSources)
        {
            var content = await ReadSourceAsync(connection, transaction, scope, open, token, project: false);
            if (content is null || content.Value.Hash != open.Hash) continue;
            carried.Add(open);
            var size = JsonSerializer.SerializeToUtf8Bytes(InitialEvidence(open, content.Value.Content, content.Value.Origin)).Length + 1;
            carriedBytes[open.Id] = size;
            usedBytes += size;
        }
        foreach (var descriptor in descriptors)
        {
            if (sources.Count + carried.Count >= SkillLearningContract.MaxSources
                && !carried.Any(item => item.Id == descriptor.Id)) break;
            var content = await ReadSourceAsync(connection, transaction, scope, descriptor, token, project: false);
            // Raw-payload and learning-evidence retention retire sources without the conversation
            // fence, so a descriptor can vanish between these READ COMMITTED statements. Freeze
            // nothing and let the next pass select a fresh packet (it no longer sees that source);
            // never record progress or a finished history from this partial read.
            if (content is null) return new(null, true);
            var source = descriptor with { Hash = content.Value.Hash, Length = content.Value.Length };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(InitialEvidence(source, content.Value.Content, content.Value.Origin)).Length + 1;
            var increment = bytes - carriedBytes.GetValueOrDefault(source.Id);
            // Leave 32 KiB for bounded source expansion. Stop before, never skip,
            // the first source that belongs to the next frozen packet.
            if (sources.Count > 0 && usedBytes + increment > SkillLearningContract.MaxInputBytes - 32768) break;
            sources.Add(source);
            usedBytes += increment;
            carried.RemoveAll(item => item.Id == source.Id);
        }
        var jobId = Guid.NewGuid();
        var admitted = sources.Concat(carried).ToArray();
        unresolved = unresolved.Where(r => r.EvidenceRefs.All(id => admitted.Any(s => s.Id.ToString("D") == id))).ToArray();
        var state = new SkillLearningState(admitted, [], 0, null, [], unresolved, Flag: requested ? "requested" : null, Note: requestNote);
        if (sources.Count > 0)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state) VALUES(@id,@scope,@epoch,@mode,'discovery',@state);
                UPDATE conversations SET goal_evidence_fence=GREATEST(goal_evidence_fence,@frontier) WHERE id=@conversation;
                UPDATE skill_learning_scopes SET
                  after_at=CASE WHEN @historical THEN after_at ELSE @frontier END,
                  after_kind=CASE WHEN @historical THEN after_kind ELSE @kind END,
                  after_id=CASE WHEN @historical THEN after_id ELSE @source END,
                  history_after_at=CASE WHEN @historical THEN @frontier ELSE history_after_at END,
                  history_after_kind=CASE WHEN @historical THEN @kind ELSE history_after_kind END,
                  history_after_id=CASE WHEN @historical THEN @source ELSE history_after_id END,
                  requested_at=CASE WHEN @requested THEN NULL ELSE requested_at END,
                  request_note=CASE WHEN @requested THEN NULL ELSE request_note END
                WHERE scope_id=@scope;
                """, connection, transaction);
            insert.Parameters.AddWithValue("mode", mode);
            insert.Parameters.AddWithValue("historical", historical); insert.Parameters.AddWithValue("requested", requested);
            insert.Parameters.AddWithValue("id", jobId); insert.Parameters.AddWithValue("scope", scope);
            insert.Parameters.AddWithValue("epoch", epoch); insert.Parameters.AddWithValue("state", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(state));
            insert.Parameters.AddWithValue("frontier", sources[^1].At); insert.Parameters.AddWithValue("conversation", conversation);
            insert.Parameters.AddWithValue("kind", sources[^1].Kind switch { "message" => 0, "tool" => 1, _ => 2 }); insert.Parameters.AddWithValue("source", sources[^1].Id);
            await insert.ExecuteNonQueryAsync(token);
        }
        await MarkCheckedAsync(connection, transaction, scope, historical && sources.Count == 0 && through == DateTime.MaxValue, token);
        await transaction.CommitAsync(token);
        return new(sources.Count == 0 ? null : new(jobId, owner, agent, conversation, scope, epoch, "discovery", 0, state, mode), true);
    }

    private static async Task MarkCheckedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid scope,
        bool historyFinished, CancellationToken token)
    {
        await using var checkedCommand = new NpgsqlCommand("UPDATE skill_learning_scopes SET last_checked_at=clock_timestamp(),history_after_at=CASE WHEN @finished THEN 'infinity'::timestamptz ELSE history_after_at END WHERE scope_id=@scope", connection, transaction);
        checkedCommand.Parameters.AddWithValue("scope", scope);
        checkedCommand.Parameters.AddWithValue("finished", historyFinished);
        await checkedCommand.ExecuteNonQueryAsync(token);
    }

    private static SkillLearningEvidence InitialEvidence(SkillLearningSource source, string content, string origin) =>
        ComposeEvidence(source, content, [], origin);

    internal async Task<IReadOnlyList<SkillLearningEvidence>?> LoadEvidenceAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await FenceAsync(connection, transaction, job.Owner, job.Conversation, token)) return null;
        if (!(await StandingAsync(connection, transaction, job, token)).Current) return null;
        var result = new List<SkillLearningEvidence>();
        var bytes = 2;
        foreach (var source in job.State.Sources)
        {
            var loaded = await ReadSourceAsync(connection, transaction, job.Scope, source, token);
            if (loaded is null || loaded.Value.Hash != source.Hash) return await SourceChangedAsync(connection, transaction, job, token);
            var reads = new List<(int Offset, string Content)>();
            foreach (var read in (job.State.Reads ?? []).Where(r => r.SourceRef == source.Id.ToString("D")).OrderBy(r => r.Offset))
            {
                var extra = await ReadSourceAsync(connection, transaction, job.Scope, source, token, read.Offset);
                if (extra is null || extra.Value.Hash != source.Hash) return await SourceChangedAsync(connection, transaction, job, token);
                reads.Add((read.Offset, extra.Value.Content));
            }
            var evidence = ComposeEvidence(source, loaded.Value.Content, reads, loaded.Value.Origin);
            bytes += JsonSerializer.SerializeToUtf8Bytes(evidence).Length + 1;
            if (bytes > SkillLearningContract.MaxInputBytes)
                throw new SkillLearningCapacityException(EvidenceWindowReason, "Skill evidence window exceeds its byte bound; work remains held.");
            result.Add(evidence);
        }
        await transaction.CommitAsync(token);
        return result;
    }

    // One source as the model sees it: its initial 8,192-character projection followed by any requested reads, each in
    // ascending offset order; Fragment stays true while unread text remains past the contiguous covered prefix.
    internal static SkillLearningEvidence ComposeEvidence(SkillLearningSource source, string initial,
        IReadOnlyList<(int Offset, string Content)> reads, string origin)
    {
        var content = initial;
        var covered = SkillLearningContract.MaxSourceCharacters;
        foreach (var (offset, extra) in reads)
        {
            content += $"\n[Original source fragment at Unicode offset {offset}]\n" + extra;
            if (offset <= covered) covered = Math.Max(covered, offset + SkillLearningContract.MaxSourceCharacters);
        }
        return new(source.Id.ToString("D"), source.Kind,
            (source.RelatedContext ? "[Preceding user context, not new outcome evidence]\n" : "") + $"[Original source: {source.Length} Unicode characters; supplied initial offset 0]\n" + content,
            covered < source.Length, origin);
    }

    // A restarted window keeps why it was mined: the user's request, the audit sample or Dreaming's flag.
    private static bool KeepsFlag(string? flag) =>
        flag is "requested" or "audit" || flag?.StartsWith(DreamFlagPrefix, StringComparison.Ordinal) == true;

    internal const string DreamFlagPrefix = "dreaming:";
    // The flags the evidence gate gives a window it skips: tool work without an error then a fix, or no tool work. Dreaming's
    // skill stage can bring either back; a window without tool work only for a kind a method can show in prose
    // (DreamSkillStage.ProseKinds), which the evaluation then judges on the user's own messages.
    internal const string PassedOverFlag = "gated:no_error_fix";
    internal const string NoToolWorkFlag = "gated:no_tool_execution";

    internal enum DreamSkillStageDecision { Skip, Run, Wait }

    // Dreaming's skill stage (DreamSkillStage) reads a page only while the owner learns skills, the conversation may be
    // learned from (a multi-user channel only when its binding allows memory lookups), and a window holding one of the
    // page's messages was skipped by the evidence gate (with or without tool work): otherwise a flag could change nothing.
    // While skill learning has not finished with the page's messages (one is in no window yet, or its window awaits the
    // gate), the stage waits, when the caller allows it (mayWait: bounded, so a message no window takes cannot hold a page).
    internal async Task<DreamSkillStageDecision> DreamSkillStageAsync(Guid owner, Guid conversation, IReadOnlyCollection<Guid> messages,
        bool mayWait, CancellationToken token)
    {
        if (messages.Count == 0) return DreamSkillStageDecision.Skip;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            WITH windows AS MATERIALIZED (
                SELECT j.stage,j.state->>'Flag' AS flag,
                    ARRAY(SELECT (x->>'Id')::uuid FROM jsonb_array_elements(j.state->'Sources') x
                        WHERE x->>'Kind'='message' AND (x->>'Id')::uuid=ANY(@messages)) AS held
                FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                WHERE s.owner_user_id=@owner AND s.conversation_id=@conversation)
            SELECT EXISTS(SELECT 1 FROM user_skill_settings WHERE owner_user_id=@owner AND mode<>'disabled')
                  AND NOT harness_memory_lookups_blocked(@owner,@conversation),
              EXISTS(SELECT 1 FROM windows WHERE cardinality(held)>0 AND stage='done' AND flag IN ('{PassedOverFlag}','{NoToolWorkFlag}')),
              EXISTS(SELECT 1 FROM windows WHERE cardinality(held)>0 AND stage IN ('discovery','distill','review','publish') AND flag IS NULL)
                OR EXISTS(SELECT 1 FROM unnest(@messages) page(id) WHERE NOT EXISTS(SELECT 1 FROM windows WHERE page.id=ANY(held)));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("messages", messages.ToArray());
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        if (!reader.GetBoolean(0)) return DreamSkillStageDecision.Skip;
        if (mayWait && reader.GetBoolean(2)) return DreamSkillStageDecision.Wait;
        return reader.GetBoolean(1) ? DreamSkillStageDecision.Run : DreamSkillStageDecision.Skip;
    }

    // The tool outline of each run (DreamSkillStage.Outline): its visible completed tool calls in run order, bounded per
    // run. A rewind can hide the end of a run whose earlier reply stays on the page; its hidden calls never reach the model.
    internal Task<IReadOnlyDictionary<Guid, string>> DreamToolOutlinesAsync(Guid owner, IReadOnlyCollection<Guid> runs, CancellationToken token) =>
        ToolOutlinesAsync(connectionString, owner, runs, token);

    // Shared with the curator's change review, whose observed evidence shows the same outline.
    internal static async Task<IReadOnlyDictionary<Guid, string>> ToolOutlinesAsync(string connectionString, Guid owner,
        IReadOnlyCollection<Guid> runs, CancellationToken token)
    {
        var calls = new Dictionary<Guid, List<(string Name, string Status, string Text)>>();
        if (runs.Count == 0) return new Dictionary<Guid, string>();
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using (var command = new NpgsqlCommand($"""
            SELECT run_id,name,status,text FROM (
                SELECT t.run_id,coalesce(t.provider_tool_name,'tool') AS name,t.status,
                    left(trim(coalesce(t.command,'')||' '||coalesce(t.provider_arguments_json,'')),400) AS text,
                    t.run_sequence,t.id,
                    row_number() OVER (PARTITION BY t.run_id ORDER BY t.run_sequence,t.completed_at,t.id) AS position
                FROM tool_executions t
                WHERE t.run_id=ANY(@runs) AND t.owner_user_id=@owner AND t.completed_at IS NOT NULL
                  AND {TranscriptVisibility.ToolSql("t")}) calls
            WHERE position<=@limit
            ORDER BY run_id,position;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("runs", runs.ToArray()); command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("limit", (long)DreamSkillStage.MaxOutlineCalls + 1);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var run = reader.GetGuid(0);
                if (!calls.TryGetValue(run, out var list)) calls[run] = list = [];
                list.Add((reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3)));
            }
        }
        return calls.ToDictionary(item => item.Key, item => DreamSkillStage.Outline(item.Value));
    }

    // Marks for discovery every window the evidence gate skipped that holds any of these messages (a window without tool
    // work only for a kind a method can show in prose), flagged "dreaming:<kind>" with Dreaming's note. A scope evaluates
    // one window at a time (skill_learning_one_pending_scope), so a marked window waits as "queued:dreaming:<kind>" until
    // PromoteFlaggedWindowsAsync queues it; several flags in one conversation are all kept. A window already evaluated, or
    // marked once, is skipped no more, so a flag repeated after a retry changes nothing. Returns how many were marked.
    internal const string QueuedFlagPrefix = "queued:";

    internal async Task<int> FlagWindowsAsync(Guid owner, IReadOnlyCollection<Guid> messages, string kind, string note, CancellationToken token)
    {
        if (messages.Count == 0) return 0;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE skill_learning_jobs j SET
                state=j.state || jsonb_build_object('Flag',@flag,'Note',@note),updated_at=clock_timestamp()
            FROM execution_scopes s
            WHERE s.id=j.scope_id AND s.owner_user_id=@owner AND j.stage='done'
              AND (j.state->>'Flag'='{PassedOverFlag}' OR (@without_tools AND j.state->>'Flag'='{NoToolWorkFlag}'))
              AND NOT harness_memory_lookups_blocked(s.owner_user_id,s.conversation_id)
              AND EXISTS(SELECT 1 FROM jsonb_array_elements(j.state->'Sources') x WHERE x->>'Kind'='message' AND (x->>'Id')::uuid=ANY(@messages));
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("messages", messages.ToArray());
        command.Parameters.AddWithValue("flag", QueuedFlagPrefix + DreamFlagPrefix + kind); command.Parameters.AddWithValue("note", note);
        command.Parameters.AddWithValue("without_tools", DreamSkillStage.ProseKinds.Contains(kind, StringComparer.Ordinal));
        return await command.ExecuteNonQueryAsync(token);
    }

    // Queues for discovery the oldest window Dreaming marked in each scope that has none in progress, under the owner's
    // current mode and the scope's current evidence epoch (as RetryAsync). Runs before each job selection, so a marked
    // window starts as soon as its conversation's previous one finishes.
    private async Task<int> PromoteFlaggedWindowsAsync(Guid owner, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand($"""
            WITH selected AS MATERIALIZED (
                SELECT j.id,settings.mode,s.evidence_epoch FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
                JOIN conversations c ON c.id=s.conversation_id
                JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
                WHERE s.owner_user_id=@owner AND j.stage='done' AND j.state->>'Flag' LIKE '{QueuedFlagPrefix}%'
                  AND NOT harness_memory_lookups_blocked(s.owner_user_id,s.conversation_id)
                  AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs p WHERE p.scope_id=j.scope_id AND p.stage IN ('discovery','distill','review','publish'))
                  AND j.id=(SELECT first.id FROM skill_learning_jobs first WHERE first.scope_id=j.scope_id AND first.stage='done'
                      AND first.state->>'Flag' LIKE '{QueuedFlagPrefix}%' ORDER BY first.created_at,first.id LIMIT 1)
                ORDER BY j.created_at,j.id LIMIT 100 FOR UPDATE OF c SKIP LOCKED
            ) UPDATE skill_learning_jobs j SET stage='discovery',attempts=0,mode=selected.mode,evidence_epoch=selected.evidence_epoch,
                state=jsonb_build_object('Sources',j.state->'Sources','Routines','[]'::jsonb,'RoutineIndex',0,
                    'Candidate',NULL,'CandidateEvidence','[]'::jsonb,'Unresolved','[]'::jsonb,
                    'ExistingSkillId',NULL,'ExpectedRevision',NULL,'Reads','[]'::jsonb,'ReadExpansions',0,
                    'Flag',substr(j.state->>'Flag',{QueuedFlagPrefix.Length + 1}),'Note',j.state->'Note'),
                available_at=clock_timestamp(),updated_at=clock_timestamp(),failure_category=NULL
            FROM selected WHERE j.id=selected.id AND j.stage='done';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteNonQueryAsync(token);
    }

    // Carried into a requested window: the most recent sources of the scope's last finished window, where the procedure
    // the user means was usually done (the request itself usually starts a new run, so a new window).
    internal const int RequestCarriedSources = 24;

    // skill_save: marks the run's conversation scope so its window freezes at once with flag "requested" and the note, and
    // carries the scope's last finished window into it. False when skill learning is disabled for the owner or the
    // conversation is not learned from (a multi-user channel without memory lookups).
    internal static async Task<bool> RequestSkillAsync(string connectionString, Guid owner, Guid run, string note, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        Guid scope;
        await using (var mark = new NpgsqlCommand("""
            INSERT INTO skill_learning_scopes(scope_id,after_at,history_before,requested_at,request_note)
            SELECT s.id,settings.learning_started_at,settings.learning_started_at,clock_timestamp(),@note
            FROM runs r JOIN execution_scopes s ON s.id=r.execution_scope_id AND s.kind<>'legacy_unknown'
            JOIN user_skill_settings settings ON settings.owner_user_id=r.owner_user_id AND settings.mode<>'disabled'
                AND settings.learning_started_at IS NOT NULL
            WHERE r.id=@run AND r.owner_user_id=@owner AND NOT harness_memory_lookups_blocked(r.owner_user_id,r.conversation_id)
            ON CONFLICT(scope_id) DO UPDATE SET requested_at=EXCLUDED.requested_at,request_note=EXCLUDED.request_note
            RETURNING scope_id;
            """, connection, transaction))
        {
            mark.Parameters.AddWithValue("run", run); mark.Parameters.AddWithValue("owner", owner);
            mark.Parameters.AddWithValue("note", TextBounds.BoundDiagnostic(note, SkillSaveTool.MaximumNoteCharacters));
            if (await mark.ExecuteScalarAsync(token) is not Guid marked) return false;
            scope = marked;
        }
        await using (var carry = new NpgsqlCommand("""
            UPDATE skill_learning_scopes cursor SET open_sources=COALESCE((
                SELECT jsonb_agg(item ORDER BY position) FROM (
                    SELECT item,position FROM jsonb_array_elements(cursor.open_sources) WITH ORDINALITY AS o(item,position)
                    UNION ALL
                    SELECT item,1000+position FROM (
                        SELECT item,position FROM jsonb_array_elements((SELECT j.state->'Sources' FROM skill_learning_jobs j
                            WHERE j.scope_id=@scope AND j.stage='done' AND jsonb_typeof(j.state->'Usage') IS DISTINCT FROM 'object'
                              AND jsonb_typeof(j.state->'Confirm') IS DISTINCT FROM 'object'
                            ORDER BY j.created_at DESC,j.id DESC LIMIT 1)) WITH ORDINALITY AS p(item,position)
                        WHERE NOT EXISTS(SELECT 1 FROM jsonb_array_elements(cursor.open_sources) o WHERE o->>'Id'=p.item->>'Id')
                          AND NOT COALESCE((p.item->>'RelatedContext')::boolean,false)
                        ORDER BY position DESC LIMIT @carried) last) carried),'[]'::jsonb)
            WHERE scope_id=@scope;
            """, connection, transaction))
        {
            carry.Parameters.AddWithValue("scope", scope); carry.Parameters.AddWithValue("carried", RequestCarriedSources);
            await carry.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    // The window a learning job's observations refer to (SkillOutcomeStore): keyed by the job, or by its run when every
    // source came from one run (so the evaluation and the post-run pass record one observation per run and skill), at the
    // time of its latest source.
    internal async Task<SkillWindow> ObservationWindowAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN count(DISTINCT run_id)=1 AND count(*)=count(run_id) THEN min(run_id::text)::uuid END FROM (
                SELECT m.run_id FROM messages m WHERE m.id=ANY(@messages) AND m.execution_scope_id=@scope
                UNION ALL SELECT t.run_id FROM tool_executions t WHERE t.id=ANY(@tools)
                UNION ALL SELECT j.originating_run_id FROM exec_jobs j WHERE j.id=ANY(@jobs)) sources;
            """, ownerDb.Connection);
        Guid[] Ids(string kind) => job.State.Sources.Where(source => source.Kind == kind && !source.RelatedContext).Select(source => source.Id).ToArray();
        command.Parameters.AddWithValue("messages", Ids("message")); command.Parameters.AddWithValue("tools", Ids("tool"));
        command.Parameters.AddWithValue("jobs", Ids("job")); command.Parameters.AddWithValue("scope", job.Scope);
        var run = await command.ExecuteScalarAsync(token) as Guid?;
        var at = job.State.Sources.Length == 0 ? DateTime.UtcNow : job.State.Sources.Max(source => source.At);
        return SkillWindow.ForJob(job.Id, job.Conversation, run, new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)));
    }

    // What the window signals read of each frozen source (SkillSignals), in source order.
    internal async Task<IReadOnlyList<SkillWindowSignal>> WindowSignalsAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT s.ord,s.kind,
              CASE s.kind WHEN 'message' THEN (SELECT m.role FROM messages m WHERE m.id=s.id)
                WHEN 'tool' THEN (SELECT t.provider_tool_name FROM tool_executions t WHERE t.id=s.id) END,
              CASE s.kind WHEN 'tool' THEN (SELECT t.status FROM tool_executions t WHERE t.id=s.id) WHEN 'job' THEN 'succeeded' END,
              CASE s.kind WHEN 'message' THEN (SELECT left(m.content,4000) FROM messages m WHERE m.id=s.id AND m.role='user')
                WHEN 'tool' THEN (SELECT left(coalesce(t.command,'')||' '||coalesce(t.provider_arguments_json,''),2000) FROM tool_executions t WHERE t.id=s.id) END
            FROM unnest(@kinds,@ids) WITH ORDINALITY AS s(kind,id,ord) ORDER BY s.ord;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("kinds", job.State.Sources.Select(source => source.Kind).ToArray());
        command.Parameters.AddWithValue("ids", job.State.Sources.Select(source => source.Id).ToArray());
        var result = new List<SkillWindowSignal>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            result.Add(new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? "" : reader.GetString(4)));
        return result;
    }

    // Learned skills used (a qualifying-use receipt, which delivery and skill_lookup record) in a run that produced one of
    // this window's sources, at their current revision, most recent use first.
    internal async Task<IReadOnlyList<SkillInPlay>> InPlayAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        await using var command = new NpgsqlCommand("""
            WITH window_runs AS (
                SELECT m.run_id FROM messages m WHERE m.id=ANY(@messages) AND m.execution_scope_id=@scope AND m.run_id IS NOT NULL
                UNION SELECT t.run_id FROM tool_executions t WHERE t.id=ANY(@tools)
                UNION SELECT j.originating_run_id FROM exec_jobs j WHERE j.id=ANY(@jobs)
            ), used AS (
                SELECT u.skill_id,max(u.created_at) AS used_at FROM skill_use_receipts u
                WHERE u.run_id IN (SELECT run_id FROM window_runs WHERE run_id IN (SELECT id FROM runs WHERE execution_scope_id=@scope))
                GROUP BY u.skill_id)
            SELECT s.id,s.active_revision
            FROM used JOIN skills s ON s.id=used.skill_id
            WHERE s.owner_user_id=@owner AND s.origin='learned' AND s.status<>'retired'
            ORDER BY used.used_at DESC,s.id LIMIT 3;
            """, ownerDb.Connection);
        Guid[] Ids(string kind) => job.State.Sources.Where(source => source.Kind == kind).Select(source => source.Id).ToArray();
        command.Parameters.AddWithValue("messages", Ids("message"));
        command.Parameters.AddWithValue("tools", Ids("tool"));
        command.Parameters.AddWithValue("jobs", Ids("job"));
        command.Parameters.AddWithValue("scope", job.Scope);
        command.Parameters.AddWithValue("owner", job.Owner);
        var result = new List<SkillInPlay>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) result.Add(new(reader.GetGuid(0), reader.GetInt32(1)));
        return result;
    }

    // A usage review of one skill revision over a window of the conversation scope where the uses happened. The sources
    // must be the scope's own (with their current hashes, RunSourcesAsync); the job waits like any other while that scope
    // has a window in progress. Returns the job, or null when one is already in progress.
    internal Task<Guid?> CreateUsageReviewJobAsync(Guid owner, Guid scope, IReadOnlyList<SkillLearningSource> sources, SkillUsageBatch usage,
        CancellationToken token)
    {
        if (sources.Count is 0 or > SkillLearningContract.MaxSources || usage.Uses.Length == 0
            || usage.Uses.Any(use => !SkillUsageReview.UseKinds.Contains(use.Kind, StringComparer.Ordinal)
                || use.EvidenceRefs.Any(reference => sources.All(source => source.Id.ToString("D") != reference))))
            throw new ArgumentException("A usage review needs 1 to 40 sources and uses of known kinds citing them.");
        return CreateReviewJobAsync(owner, scope, new SkillLearningState(sources.ToArray(), [], 0, null, [], [], Usage: usage), token);
    }

    // A confirmation (SkillConfirmation) over the scope's sources (none for a duplicate pair, which compares two skills),
    // unless the same question was already asked: one call per decision, whatever became of the earlier job.
    internal async Task<Guid?> CreateConfirmationJobAsync(Guid owner, Guid scope, IReadOnlyList<SkillLearningSource> sources,
        SkillConfirmation confirm, CancellationToken token)
    {
        if (sources.Count > SkillLearningContract.MaxSources || confirm.Kind == SkillConfirmation.Recurrence && sources.Count == 0)
            throw new ArgumentException("A recurrence confirmation needs 1 to 40 sources.");
        if ((await ConfirmationAskedAsync(owner, confirm, token)).Asked) return null;
        return await CreateReviewJobAsync(owner, scope, new SkillLearningState(sources.ToArray(), [], 0, null, [], [], Confirm: confirm), token);
    }

    // Whether a job already holds this question, and whether that job is still in progress (a finished one, done, failed or
    // stale, keeps its question).
    internal async Task<(bool Asked, bool InProgress)> ConfirmationAskedAsync(Guid owner, SkillConfirmation confirm, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT count(*)>0,COALESCE(bool_or(j.stage IN ('discovery','distill','review','publish')),FALSE)
            FROM skill_learning_jobs j JOIN execution_scopes s ON s.id=j.scope_id
            WHERE s.owner_user_id=@owner AND j.state->'Confirm'->>'Kind'=@kind AND j.state->'Confirm'->>'SkillId'=@skill
              AND (j.state->'Confirm'->>'WindowKey') IS NOT DISTINCT FROM @window
              AND (j.state->'Confirm'->>'OtherSkillId') IS NOT DISTINCT FROM @other;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("kind", confirm.Kind);
        command.Parameters.AddWithValue("skill", confirm.SkillId.ToString("D"));
        command.Parameters.AddWithValue("window", NpgsqlDbType.Text, (object?)confirm.WindowKey ?? DBNull.Value);
        command.Parameters.AddWithValue("other", NpgsqlDbType.Text, (object?)confirm.OtherSkillId?.ToString("D") ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    private async Task<Guid?> CreateReviewJobAsync(Guid owner, Guid scope, SkillLearningState state, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            INSERT INTO skill_learning_jobs(id,scope_id,evidence_epoch,mode,stage,state,attempts,available_at)
            SELECT @id,s.id,s.evidence_epoch,settings.mode,'distill',@state,0,clock_timestamp()
            FROM execution_scopes s JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id AND settings.mode<>'disabled'
            WHERE s.id=@scope AND s.owner_user_id=@owner
              AND NOT EXISTS(SELECT 1 FROM skill_learning_jobs p WHERE p.scope_id=s.id AND p.stage IN ('discovery','distill','review','publish'))
            ON CONFLICT DO NOTHING;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("scope", scope); command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("state", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(state));
        return await command.ExecuteNonQueryAsync(token) == 1 ? id : null;
    }

    // The execution scope of the owner's run, or null when it is gone.
    internal async Task<Guid?> RunScopeAsync(Guid owner, Guid run, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand("SELECT execution_scope_id FROM runs WHERE id=@run AND owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("run", run); command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) as Guid?;
    }

    // A scope one of the skill's current-revision sources came from (a duplicate confirmation runs as that scope's job).
    internal async Task<Guid?> SkillScopeAsync(Guid owner, Guid skill, int revision, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(m.execution_scope_id,r.execution_scope_id,jr.execution_scope_id) FROM skill_revision_sources p
            LEFT JOIN messages m ON p.kind='message' AND m.id=p.source_id
            LEFT JOIN tool_executions t ON p.kind='tool' AND t.id=p.source_id LEFT JOIN runs r ON r.id=t.run_id
            LEFT JOIN exec_jobs j ON p.kind='job' AND j.id=p.source_id LEFT JOIN runs jr ON jr.id=j.originating_run_id
            JOIN skills s ON s.id=p.skill_id AND s.owner_user_id=@owner
            WHERE p.skill_id=@skill AND p.revision=@revision AND COALESCE(m.execution_scope_id,r.execution_scope_id,jr.execution_scope_id) IS NOT NULL
            LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("skill", skill); command.Parameters.AddWithValue("revision", revision);
        return await command.ExecuteScalarAsync(token) as Guid?;
    }

    // The learning sources of these runs of one scope (their messages, tool calls and jobs, in transcript order) plus the
    // given extra messages (a correction after a run), hashed as a frozen window is, at most MaxSources and within the
    // evidence byte bound (32 KiB left for reads). Earlier runs come first; sources past the bound are left out.
    // Each source comes with its run (null for an extra message).
    internal async Task<IReadOnlyList<(SkillLearningSource Source, Guid? Run)>> RunSourcesAsync(Guid owner, Guid scope, IReadOnlyCollection<Guid> runs,
        IReadOnlyCollection<Guid> extraMessages, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, token);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        var descriptors = new List<(SkillLearningSource Source, Guid? Run)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT id,at,kind,CASE WHEN run IS NOT NULL THEN (@runs)[run] END FROM (
                SELECT m.id,COALESCE(m.goal_ledger_changed_at,m.created_at) AS at,0 AS kind,array_position(@runs,m.run_id) AS run
                FROM messages m WHERE m.execution_scope_id=@scope AND {MessageSourceSql("m")} AND (m.run_id=ANY(@runs) OR m.id=ANY(@extra))
                UNION ALL
                SELECT t.id,COALESCE(t.goal_ledger_changed_at,t.completed_at),1,array_position(@runs,t.run_id)
                FROM tool_executions t JOIN runs r ON r.id=t.run_id
                WHERE r.execution_scope_id=@scope AND t.run_id=ANY(@runs) AND {ToolSourceSql("t")}
                UNION ALL
                SELECT j.id,j.learning_evidence_at,2,array_position(@runs,j.originating_run_id)
                FROM exec_jobs j JOIN runs r ON r.id=j.originating_run_id
                WHERE r.execution_scope_id=@scope AND j.originating_run_id=ANY(@runs) AND {JobSourceSql("j")}) sources
            ORDER BY COALESCE(run,2147483647),at,kind,id LIMIT 200;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("scope", scope); command.Parameters.AddWithValue("runs", runs.ToArray());
            command.Parameters.AddWithValue("extra", extraMessages.ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                descriptors.Add((new(reader.GetInt32(2) switch { 0 => "message", 1 => "tool", _ => "job" }, reader.GetGuid(0), reader.GetDateTime(1), ""),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }
        var sources = new List<(SkillLearningSource Source, Guid? Run)>();
        var bytes = 2;
        foreach (var (descriptor, run) in descriptors)
        {
            if (sources.Count >= SkillLearningContract.MaxSources) break;
            var content = await ReadSourceAsync(connection, transaction, scope, descriptor, token, project: false);
            if (content is null) continue;
            var source = descriptor with { Hash = content.Value.Hash, Length = content.Value.Length };
            var size = JsonSerializer.SerializeToUtf8Bytes(InitialEvidence(source, content.Value.Content, content.Value.Origin)).Length + 1;
            if (sources.Count > 0 && bytes + size > SkillLearningContract.MaxInputBytes - 32768) break;
            sources.Add((source, run));
            bytes += size;
        }
        await transaction.CommitAsync(token);
        // The model reads evidence in transcript order.
        return sources.OrderBy(item => item.Source.At).ThenBy(item => item.Source.Kind == "message" ? 0 : item.Source.Kind == "tool" ? 1 : 2).ToArray();
    }

    // A source that changed or left the transcript without the source trigger reaching this job (a retried failure, or a
    // visibility change such as a rewind) makes it stale as the trigger would, so the changed-packet reconciliation reads
    // the window again from its surviving sources instead of the evidence being dropped.
    private static async Task<IReadOnlyList<SkillLearningEvidence>?> SourceChangedAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, SkillLearningJob job, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE skill_learning_jobs SET stage='stale',
              state=state || '{"Candidate":null,"Routines":[],"Unresolved":[],"CandidateEvidence":[],"Reads":[]}'::jsonb,
              failure_category='source_changed',updated_at=clock_timestamp()
            WHERE id=@id AND stage IN ('discovery','distill','review','publish');
            """, connection, transaction);
        command.Parameters.AddWithValue("id", job.Id);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return null;
    }

    internal static async Task<(string Content, string Hash, bool Fragment, int Length, string Origin)?> ReadSourceAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid scope, SkillLearningSource source, CancellationToken token, int offset = 0, bool project = true)
    {
        var sql = source.Kind == "message" ? $"""
            SELECT substring(m.content FROM @offset+1 FOR 8192),encode(sha256(convert_to(m.content,'UTF8')),'hex'),char_length(m.content)>8192,
              COALESCE((SELECT jsonb_agg(jsonb_build_object('start',a.start_offset,'end',a.end_offset,'origin',a.origin))
                FROM (SELECT start_offset,end_offset,origin FROM conversation_input_appends WHERE message_id=m.id ORDER BY start_offset LIMIT 1025) a),'[]'::jsonb)::text,
              CASE
                WHEN m.role='user' AND EXISTS(SELECT 1 FROM subagent_tasks activation WHERE activation.id=m.run_id) THEN 'delegated_instruction'
                WHEN m.role='user' AND EXISTS(SELECT 1 FROM conversation_wakes wake
                    WHERE wake.delivered_run_id=m.run_id AND wake.delivery_kind='turn') THEN 'internal_continuation'
                WHEN m.role='user' AND EXISTS(SELECT 1 FROM cron_job_runs scheduled WHERE scheduled.run_id=m.run_id) THEN 'scheduled_request'
                WHEN m.role='user' AND EXISTS(SELECT 1 FROM runs notice WHERE notice.id=m.run_id
                    AND notice.request_id LIKE 'wake:%') THEN 'internal_continuation'
                WHEN m.role='user' THEN 'user_request'
                WHEN child.id IS NOT NULL THEN 'delegated_assistant_report'
                ELSE 'assistant_report' END,
              char_length(m.content)
            FROM messages m LEFT JOIN team_members child ON child.conversation_id=m.conversation_id
                AND child.owner_user_id=m.owner_user_id
            WHERE m.id=@id AND m.execution_scope_id=@scope AND {TranscriptVisibility.MessageSql("m")}
            """ : source.Kind == "job" ? $"""
            SELECT substring(j.learning_evidence::text FROM @offset+1 FOR 8192),
              encode(sha256(convert_to(j.learning_evidence::text,'UTF8')),'hex'),char_length(j.learning_evidence::text)>8192,
              '[]','execution_job',char_length(j.learning_evidence::text)
            FROM exec_jobs j JOIN runs r ON r.id=j.originating_run_id
            WHERE j.id=@id AND r.execution_scope_id=@scope AND j.learning_evidence IS NOT NULL AND j.learning_evidence_at IS NOT NULL
              AND {TranscriptVisibility.ExecJobSql("j")}
            """ : $$"""
            SELECT substring(({{SkillStore.ToolEvidenceSql}}) FROM @offset+1 FOR 8192),encode(sha256(convert_to(({{SkillStore.ToolEvidenceSql}}),'UTF8')),'hex'),
              char_length(({{SkillStore.ToolEvidenceSql}}))>8192,'[]',
              CASE WHEN t.provider_tool_name IN ('subagent','team','subagent_create','subagent_status','subagent_cancel','subagent_wait')
                THEN 'delegation_control' ELSE 'tool_result' END,char_length(({{SkillStore.ToolEvidenceSql}}))
            FROM tool_executions t WHERE t.id=@id AND t.run_id IN (SELECT id FROM runs WHERE execution_scope_id=@scope) AND t.completed_at IS NOT NULL AND t.raw_payload_retired_at IS NULL
              AND {{TranscriptVisibility.ToolSql("t")}}
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("id", source.Id); command.Parameters.AddWithValue("scope", scope);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var content = reader.GetString(0);
        if (source.Kind == "message")
        {
            if (project)
            {
                var spans = JsonSerializer.Deserialize<MessageInputSpan[]>(reader.GetString(3), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                content = ExcludeInternalAppends(content, spans.Select(span => span with { Start = span.Start - offset, End = span.End - offset }).ToArray());
            }
            content = reader.GetString(4) + ": " + content;
        }
        return (content, reader.GetString(1), reader.GetBoolean(2), reader.GetInt32(5), reader.GetString(4));
    }

    internal static string ExcludeInternalAppends(string content, IReadOnlyList<MessageInputSpan> spans)
    {
        if (spans.Count > 1024) throw new SkillLearningCapacityException("append_provenance_bound", "Skill source append provenance exceeds its bound.");
        var runes = content.EnumerateRunes().ToArray();
        var excluded = new bool[runes.Length];
        foreach (var span in spans)
            if (span.Origin != "user_steering")
                for (var index = Math.Max(0, span.Start); index < Math.Min(runes.Length, span.End); index++) excluded[index] = true;
        var result = new StringBuilder(content.Length);
        for (var index = 0; index < runes.Length; index++)
            if (!excluded[index]) result.Append(runes[index]);
        return result.ToString();
    }

    internal async Task<Guid?> BeginCallAsync(SkillLearningJob job, Guid provider, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Deletion owns the owner's UPDATE lock while checking active work.
        // Register the started receipt under its compatible KEY SHARE gate:
        // deletion either sees this receipt or wins before any provider IO.
        await using (var owner = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR KEY SHARE", connection, transaction))
        {
            owner.Parameters.AddWithValue("owner", job.Owner);
            if (await owner.ExecuteScalarAsync(token) is not Guid) throw new SkillLearningStaleException();
        }
        await using (var selected = new NpgsqlCommand("""
            SELECT id FROM providers WHERE id=@provider AND (owner_user_id IS NULL OR owner_user_id=@owner) AND enabled FOR KEY SHARE;
            """, connection, transaction))
        {
            selected.Parameters.AddWithValue("provider", provider); selected.Parameters.AddWithValue("owner", job.Owner);
            if (await selected.ExecuteScalarAsync(token) is not Guid)
                throw new ProviderUnavailableException("Skill learning provider changed before dispatch; no generation was requested.");
        }
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            UPDATE skill_learning_jobs j SET attempts=j.attempts+1,updated_at=clock_timestamp()
            FROM execution_scopes s JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
            WHERE j.id=@job AND j.stage=@stage AND j.attempts<3 AND j.scope_id=s.id
                AND s.id=@scope AND s.evidence_epoch=@epoch AND settings.mode=@mode AND j.mode=@mode;
            """, connection, transaction);
        command.Parameters.AddWithValue("job", job.Id); command.Parameters.AddWithValue("stage", job.Stage);
        command.Parameters.AddWithValue("scope", job.Scope); command.Parameters.AddWithValue("epoch", job.Epoch);
        command.Parameters.AddWithValue("mode", job.Mode);
        if (await command.ExecuteNonQueryAsync(token) != 1) return null;
        await using var insert = new NpgsqlCommand("INSERT INTO skill_learning_calls(id,job_id,stage,provider_id,status) VALUES(@id,@job,@stage,@provider,'started')", connection, transaction);
        insert.Parameters.AddWithValue("id", id); insert.Parameters.AddWithValue("job", job.Id);
        insert.Parameters.AddWithValue("stage", job.Stage); insert.Parameters.AddWithValue("provider", provider);
        await insert.ExecuteNonQueryAsync(token); await transaction.CommitAsync(token);
        return id;
    }

    // Only call before generation was invoked. Settle/refund once; a stale scope,
    // mode, or stage must never be revived by foreground-pressure deferral.
    internal async Task DeferUndispatchedAsync(SkillLearningJob job, Guid call, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH settled AS (
                UPDATE skill_learning_calls SET status='deferred',prompt_tokens=0,completion_tokens=0,total_tokens=0,
                  completed_at=clock_timestamp()
                WHERE id=@call AND job_id=@job AND stage=@stage AND status='started'
                RETURNING job_id
            ) UPDATE skill_learning_jobs j SET attempts=j.attempts-1,
                available_at=clock_timestamp()+interval '30 seconds',updated_at=clock_timestamp()
              FROM settled,execution_scopes s,user_skill_settings settings
              WHERE j.id=settled.job_id AND j.stage=@stage AND j.attempts>0
                AND s.id=j.scope_id AND s.id=@scope AND s.evidence_epoch=@epoch
                AND settings.owner_user_id=s.owner_user_id AND settings.mode=@mode AND j.mode=@mode;
            """, connection);
        command.Parameters.AddWithValue("call", call); command.Parameters.AddWithValue("job", job.Id);
        command.Parameters.AddWithValue("stage", job.Stage); command.Parameters.AddWithValue("scope", job.Scope);
        command.Parameters.AddWithValue("epoch", job.Epoch); command.Parameters.AddWithValue("mode", job.Mode);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task RecordCallAsync(Guid owner, Guid call, HarnessTextUsage? usage, bool success, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE skill_learning_calls SET status=@status,prompt_tokens=@prompt,completion_tokens=@completion,total_tokens=@total,completed_at=clock_timestamp()
            WHERE id=@id AND status='started';
            """, connection);
        command.Parameters.AddWithValue("id", call); command.Parameters.AddWithValue("status", success ? "completed" : "failed");
        command.Parameters.Add(new("prompt", NpgsqlDbType.Integer) { Value = (object?)usage?.PromptTokens ?? DBNull.Value });
        command.Parameters.Add(new("completion", NpgsqlDbType.Integer) { Value = (object?)usage?.CompletionTokens ?? DBNull.Value });
        command.Parameters.Add(new("total", NpgsqlDbType.Integer) { Value = (object?)usage?.TotalTokens ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task SaveAsync(SkillLearningJob job, string stage, SkillLearningState state, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await FenceAsync(connection, transaction, job.Owner, job.Conversation, token)) return;
        var standing = await StandingAsync(connection, transaction, job, token);
        if (standing.RestartMode is not null)
        {
            await RequeueUsesAsync(connection, transaction, job.Owner, state.Usage, token);
            (stage, state) = Restarted(state);
        }
        else if (!standing.Current) stage = "stale";
        if (stage is "stale" or "failed") state = state with { Candidate = null, Routines = [], Unresolved = [], Reads = [] };
        var openRefs = state.Unresolved.SelectMany(r => r.EvidenceRefs).Distinct().ToHashSet();
        // Discovery validation enforces this bound as a correctable submission error.
        if (openRefs.Count > SkillLearningContract.MaxOpenEvidenceRefs) throw new ProviderProtocolException("Open skill routines exceed the retained source-reference bound.");
        var retainedSources = state.Sources.Where(s => openRefs.Contains(s.Id.ToString("D"))).ToArray();
        await using var command = new NpgsqlCommand("""
            WITH admission AS MATERIALIZED (SELECT octet_length(@state::jsonb::text)<=65536 AS fits),
            updated AS (
                UPDATE skill_learning_jobs SET stage=@next,state=@state,mode=@mode,attempts=0,updated_at=clock_timestamp(),available_at=clock_timestamp()
                WHERE id=@id AND stage=@old AND (SELECT fits FROM admission)
                RETURNING scope_id
            ), progress AS (
                -- A review or confirmation reads no window, so what the scope's last one left open stays. What a skill_save
                -- request made meanwhile carries into the next window stays too.
                UPDATE skill_learning_scopes cursor SET unresolved=@unresolved,open_sources=@open::jsonb || CASE WHEN cursor.requested_at IS NULL
                    THEN '[]'::jsonb ELSE COALESCE((SELECT jsonb_agg(carried.item ORDER BY carried.position)
                        FROM jsonb_array_elements(cursor.open_sources) WITH ORDINALITY AS carried(item,position)
                        WHERE NOT EXISTS(SELECT 1 FROM jsonb_array_elements(@open::jsonb) kept WHERE kept->>'Id'=carried.item->>'Id')),'[]'::jsonb) END
                WHERE @window AND scope_id=@scope AND scope_id IN (SELECT scope_id FROM updated)
                RETURNING scope_id
            ) SELECT fits FROM admission;
            """, connection, transaction);
        command.Parameters.AddWithValue("next", stage); command.Parameters.AddWithValue("state", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(state));
        command.Parameters.AddWithValue("id", job.Id); command.Parameters.AddWithValue("old", job.Stage);
        command.Parameters.AddWithValue("mode", standing.RestartMode ?? job.Mode);
        command.Parameters.AddWithValue("scope", job.Scope); command.Parameters.AddWithValue("unresolved", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(state.Unresolved));
        command.Parameters.AddWithValue("open", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(retainedSources));
        command.Parameters.AddWithValue("window", job.State.Usage is null && job.State.Confirm is null);
        if (await command.ExecuteScalarAsync(token) is not true)
            throw new SkillLearningCapacityException("durable_state_bytes", "Combined skill learning state exceeds its durable capacity; original work was preserved.");
        await transaction.CommitAsync(token);
    }

    // Not the job's failure (a busy provider, or the account's authority ended while it ran): it waits, and the calls this
    // run started are not charged to it, so its attempts return to what they were when it was selected (never higher).
    internal async Task DeferAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE skill_learning_jobs SET attempts=LEAST(attempts,@attempts),available_at=clock_timestamp()+interval '30 seconds'
            WHERE id=@id AND stage=@stage
            """, connection);
        command.Parameters.AddWithValue("id", job.Id); command.Parameters.AddWithValue("stage", job.Stage);
        command.Parameters.AddWithValue("attempts", job.Attempts);
        await command.ExecuteNonQueryAsync(token);
    }

    internal async Task FailAsync(SkillLearningJob job, string category, bool retry, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE skill_learning_jobs SET stage=CASE WHEN @retry AND attempts<3 THEN stage ELSE 'failed' END,
              state=CASE WHEN @retry AND attempts<3 THEN state ELSE state || '{"Candidate":null,"Routines":[],"Unresolved":[],"Reads":[]}'::jsonb END,
              failure_category=@category,available_at=clock_timestamp()+interval '5 minutes',updated_at=clock_timestamp()
            WHERE id=@id AND stage=@stage;
            """, connection);
        command.Parameters.AddWithValue("id", job.Id); command.Parameters.AddWithValue("stage", job.Stage);
        command.Parameters.AddWithValue("category", category); command.Parameters.AddWithValue("retry", retry);
        await command.ExecuteNonQueryAsync(token);
    }

    // Lock order: the conversation fence (FOR UPDATE: it deliberately waits for every evidence
    // writer holding the conversation's key share), then the job, then the evidence rows.
    // Steering and steer wakes lock the run's user message first and take the conversation key
    // share in its BEFORE UPDATE trigger; rewind admission locks the conversation and then
    // updates messages. Waiting on a source row after the fence would form a cycle with the
    // former, and locking sources before the fence a cycle with the latter, so the job and the
    // sources are locked here without waiting: a row held by a writer defers the publication
    // (that writer usually invalidates the job), and nothing is published.
    internal async Task PublishAsync(SkillLearningJob job, CancellationToken token)
    {
        if (!await TryPublishAsync(job, token)) await DeferAsync(job, token);
    }

    // False when a row it needs was held by another writer; nothing was written.
    private async Task<bool> TryPublishAsync(SkillLearningJob job, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, job.Owner, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await FenceAsync(connection, transaction, job.Owner, job.Conversation, token)) return true;
        await using (var lockJob = new NpgsqlCommand("""
            SELECT stage='publish' AND evidence_epoch=@epoch FROM skill_learning_jobs
            WHERE id=@id FOR UPDATE SKIP LOCKED;
            """, connection, transaction))
        {
            lockJob.Parameters.AddWithValue("id", job.Id); lockJob.Parameters.AddWithValue("epoch", job.Epoch);
            switch (await lockJob.ExecuteScalarAsync(token))
            {
                case false: return true; // No longer this publication (made stale or advanced meanwhile).
                case null: return false; // Locked by a writer (or gone: deferring it is then a no-op).
            }
        }
        var (current, restartMode) = await StandingAsync(connection, transaction, job, token);
        StoredSkill? published = null;
        if (current)
        {
            var refs = job.State.CandidateEvidence.ToHashSet(StringComparer.Ordinal);
            var proofs = job.State.Sources.Where(s => refs.Contains(s.Id.ToString("D")))
                .Select(s => new SkillSourceProof(s.Kind, s.Id, s.Hash)).ToArray();
            if (!await SkillStore.TryShareLockSourcesAsync(connection, transaction, proofs, token)) return false;
            // A new skill learned in Active mode incubates (shadow, not delivered) until a later independent window shows the
            // same procedure again or the owner activates it; a refinement keeps its skill's status.
            published = await catalog.PublishAsync(connection, transaction, job.Owner, job.Agent, job.State.Candidate!, proofs, job.Mode == "shadow", token,
                job.State.ExistingSkillId, job.State.ExpectedRevision, incubate: job.State.ExistingSkillId is null && !SkillLearningWorker.UserAsked(job.State.Flag));
        }
        var next = NextRoutine(job.State);
        if (restartMode is not null)
        {
            await RequeueUsesAsync(connection, transaction, job.Owner, job.State.Usage, token);
            next = Restarted(job.State);
        }
        else if (!current) next = ("stale", next.State with { Candidate = null, Routines = [], Unresolved = [], Reads = [], CandidateEvidence = [] });
        await using var update = new NpgsqlCommand("UPDATE skill_learning_jobs SET stage=@stage,state=@state,mode=@mode,attempts=0,published_count=published_count+@published,publication_disposition=COALESCE(@disposition,publication_disposition),available_at=clock_timestamp(),updated_at=clock_timestamp() WHERE id=@id AND stage='publish'", connection, transaction);
        update.Parameters.AddWithValue("published", published is null ? 0 : 1);
        update.Parameters.AddWithValue("disposition", NpgsqlDbType.Text, restartMode is not null ? DBNull.Value : !current ? "stale" : published is null ? "duplicate_or_stale" : (object)"published");
        update.Parameters.AddWithValue("id", job.Id); update.Parameters.AddWithValue("stage", next.Stage);
        update.Parameters.AddWithValue("mode", restartMode ?? job.Mode);
        update.Parameters.AddWithValue("state", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(next.State));
        // The job row is locked at this stage, so anything but one row is a broken invariant:
        // a publication never commits without its job transition.
        if (await update.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("A locked publishing skill-learning job did not advance.");
        await transaction.CommitAsync(token);
        return true;
    }

    internal static (string Stage, SkillLearningState State) NextRoutine(SkillLearningState state)
    {
        var next = state with { RoutineIndex = state.RoutineIndex + 1, Candidate = null, CandidateEvidence = [], ExistingSkillId = null, ExpectedRevision = null };
        return next.RoutineIndex < next.Routines.Length ? ("distill", next) : ("done", next with { Routines = [], Reads = [] });
    }
    // A job is stamped with the owner's mode when its window is frozen, and publishes under that stamp (Shadow:
    // an inert revision; Active: a supplied one). It may not publish under a stamp the owner has since changed,
    // but its evidence is as valid as before and its cursor has already moved past the window, so a mode change
    // alone restarts it from discovery under the new mode, as Retry failed does, instead of ending it as stale
    // (which nothing reads again). Disabled keeps the stamp: the restarted job waits unselected until learning is
    // on again. An advanced evidence epoch or a missing scope is the real staleness and is terminal.
    private static async Task<(bool Current, string? RestartMode)> StandingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SkillLearningJob job, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT settings.mode FROM execution_scopes s JOIN user_skill_settings settings ON settings.owner_user_id=s.owner_user_id
            WHERE s.id=@scope AND s.evidence_epoch=@epoch
            """, connection, transaction);
        command.Parameters.AddWithValue("scope", job.Scope); command.Parameters.AddWithValue("epoch", job.Epoch);
        var mode = await command.ExecuteScalarAsync(token) as string;
        return mode is null ? (false, null) : mode == job.Mode ? (true, null) : (false, mode == "disabled" ? job.Mode : mode);
    }
    // A window learns again from discovery under the new mode; a usage review or confirmation prepared under the old one ends
    // (the next maintenance pass asks again from current records).
    private static (string Stage, SkillLearningState State) Restarted(SkillLearningState state) => state.Usage is null && state.Confirm is null
        ? ("discovery", new(state.Sources, [], 0, null, [], [], Flag: KeepsFlag(state.Flag) ? state.Flag : null, Note: state.Note))
        : ("done", state with { Routines = [], Candidate = null, CandidateEvidence = [], Unresolved = [], Reads = [], Usage = null, Confirm = null });
    // The uses of a review that ends without its answer wait again, so that pass finds them (an unassisted occurrence is found
    // by its job no longer holding the batch).
    private static async Task RequeueUsesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, SkillUsageBatch? usage,
        CancellationToken token)
    {
        if (usage?.Runs is not { Length: > 0 } runs) return;
        await using var command = new NpgsqlCommand("""
            UPDATE skill_usage_reviews review SET status='queued',reviewed_at=NULL FROM skill_uses used
            WHERE used.id=review.use_id AND review.owner_user_id=@owner AND review.skill_id=@skill AND used.run_id=ANY(@runs)
              AND review.status='reviewed';
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("skill", usage.SkillId);
        command.Parameters.AddWithValue("runs", runs);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> FenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation); command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is not null;
    }
    private static SkillLearningJob ReadJob(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
        reader.GetGuid(3), reader.GetGuid(4), reader.GetInt64(5), reader.GetString(6), reader.GetInt32(7),
        JsonSerializer.Deserialize<SkillLearningState>(reader.GetString(8))!, reader.GetString(9));
}

internal sealed record SkillLearningStatus(long Pending, long Completed, long Failed, long Stale, long Calls, long PromptTokens, long CompletionTokens, long UnknownUsageCalls, string? LastFailure)
{
    /// <summary>Whether the owner has a selected, enabled provider the learner can use; set by the status endpoint.</summary>
    public bool? LearningProviderReady { get; init; }
    /// <summary>Enrolled scopes with no job in progress that still have something to read: an open pass over past
    /// conversations, or evidence after their cursor.</summary>
    public long Waiting { get; init; }
}

internal sealed record SkillLearningSelection(SkillLearningJob? Job, bool MadeProgress);

/// <summary>A run of code points of a user message that arrived after it was first written, and who appended it.</summary>
internal sealed record MessageInputSpan(int Start, int End, string Origin);
