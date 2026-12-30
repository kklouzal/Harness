using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>An attached skill a send was refused for: its title, or null when no skill of the owner's has that id.</summary>
internal sealed record UnavailableSkill(Guid Id, string? Title);

internal sealed class SkillStore
{
    private readonly string _connectionString;
    private readonly TimeProvider _timeProvider;
    internal SkillStore(IConfiguration configuration) : this(configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing."))
    { }
    internal SkillStore(string connectionString, TimeProvider? timeProvider = null)
    { _connectionString = connectionString; _timeProvider = timeProvider ?? TimeProvider.System; }
    internal const string ToolEvidenceSql = "jsonb_build_object('name',provider_tool_name,'arguments',provider_arguments_json,'command',command,'result',provider_result_content,'status',status,'stdout',stdout,'stderr',stderr,'error',error)::text";
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS user_skill_settings (
            owner_user_id uuid PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            mode text NOT NULL CHECK(mode IN ('disabled','shadow','active')),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            learning_started_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE TABLE IF NOT EXISTS skills (
            id uuid PRIMARY KEY, owner_user_id uuid NOT NULL, agent_id uuid NOT NULL,
            active_revision integer, status text NOT NULL CHECK(status IN ('active','shadow','retired')),
            CHECK((status='retired')=(active_revision IS NULL)),
            retirement_reason text, source_key text NOT NULL, evidence_key text NOT NULL,
            activated_at timestamptz NOT NULL DEFAULT clock_timestamp(), last_used_at timestamptz,
            FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE,
            UNIQUE(owner_user_id,agent_id,source_key)
        );
        CREATE INDEX IF NOT EXISTS skills_activity_retention_idx ON skills((GREATEST(last_used_at,activated_at)),id);
        CREATE TABLE IF NOT EXISTS skill_source_tombstones (
            owner_user_id uuid NOT NULL,agent_id uuid NOT NULL,evidence_key text NOT NULL,
            PRIMARY KEY(owner_user_id,agent_id,evidence_key),
            FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS skill_revisions (
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            revision integer NOT NULL CHECK(revision > 0), evidence_key text NOT NULL, document jsonb NOT NULL,
            body text NOT NULL CHECK(octet_length(body) BETWEEN 1 AND 8192),
            content_hash text NOT NULL CHECK(content_hash ~ '^[0-9a-f]{64}$'),
            validation text NOT NULL CHECK(validation IN ('evidence_reviewed','execution_tested','transfer_tested')),
            search_vector tsvector NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(skill_id,revision)
        );
        DO $migration$
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skills'::regclass AND conname='skills_active_revision_fk') THEN
                ALTER TABLE skills ADD CONSTRAINT skills_active_revision_fk FOREIGN KEY(id,active_revision)
                    REFERENCES skill_revisions(skill_id,revision) DEFERRABLE INITIALLY DEFERRED;
            END IF;
        END $migration$;
        ALTER TABLE skill_revisions ADD COLUMN IF NOT EXISTS superseded_at timestamptz;
        ALTER TABLE skill_revisions ALTER COLUMN document DROP NOT NULL;
        ALTER TABLE skill_revisions ALTER COLUMN body DROP NOT NULL;
        ALTER TABLE skill_revisions ALTER COLUMN search_vector DROP NOT NULL;
        DO $migration$
        BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_revisions'::regclass AND conname='skill_revisions_payload_check') THEN
                ALTER TABLE skill_revisions ADD CONSTRAINT skill_revisions_payload_check CHECK (
                    (body IS NOT NULL AND document IS NOT NULL AND search_vector IS NOT NULL)
                    OR (body IS NULL AND document IS NULL AND search_vector IS NULL));
            END IF;
        END $migration$;
        CREATE INDEX IF NOT EXISTS skill_revisions_payload_expiry_idx ON skill_revisions(superseded_at,skill_id,revision)
            WHERE superseded_at IS NOT NULL AND body IS NOT NULL;
        CREATE TABLE IF NOT EXISTS skill_revision_tombstones (
            owner_user_id uuid NOT NULL,agent_id uuid NOT NULL,skill_id uuid NOT NULL,revision integer NOT NULL,
            content_hash text NOT NULL,evidence_key text NOT NULL,reason text NOT NULL,retired_at timestamptz NOT NULL,
            PRIMARY KEY(skill_id,revision),
            FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE CASCADE
        );
        -- agent_id is creation provenance, not a library boundary. Learned
        -- methods and retirement proofs belong to the owner after an agent is
        -- removed. A separate owner FK retains deletion of the whole identity.
        DO $global_library$
        DECLARE table_name text;
        BEGIN
            FOREACH table_name IN ARRAY ARRAY['skills','skill_source_tombstones','skill_revision_tombstones'] LOOP
                IF NOT EXISTS (SELECT 1 FROM pg_constraint
                    WHERE conrelid=table_name::regclass AND conname=table_name || '_library_owner_fk') THEN
                    IF table_name='skill_source_tombstones' THEN
                        ALTER TABLE skill_source_tombstones DROP CONSTRAINT skill_source_tombstones_pkey;
                        -- Identical evidence tombstones represent one suppression
                        -- policy. Preserve it across agents; never merge skills,
                        -- revisions, source records or delivery receipts here.
                        DELETE FROM skill_source_tombstones later USING skill_source_tombstones earlier
                        WHERE later.owner_user_id=earlier.owner_user_id AND later.evidence_key=earlier.evidence_key
                          AND later.ctid>earlier.ctid;
                        ALTER TABLE skill_source_tombstones ADD PRIMARY KEY(owner_user_id,evidence_key);
                    END IF;
                    EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I',table_name,table_name || '_agent_id_owner_user_id_fkey');
                    EXECUTE format('ALTER TABLE %I ALTER COLUMN agent_id DROP NOT NULL',table_name);
                    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY(owner_user_id) REFERENCES users(id) ON DELETE CASCADE',
                        table_name,table_name || '_library_owner_fk');
                    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY(agent_id,owner_user_id) REFERENCES agents(id,owner_user_id) ON DELETE SET NULL (agent_id)',
                        table_name,table_name || '_origin_agent_fk');
                END IF;
            END LOOP;
        END $global_library$;
        CREATE INDEX IF NOT EXISTS skills_library_idx ON skills(owner_user_id,id);
        CREATE INDEX IF NOT EXISTS skill_revision_tombstones_library_proof_idx ON skill_revision_tombstones(owner_user_id,evidence_key,content_hash);

        CREATE INDEX IF NOT EXISTS skill_revisions_content_hash_idx ON skill_revisions(content_hash,skill_id);
        CREATE INDEX IF NOT EXISTS skill_revisions_search_idx ON skill_revisions USING gin(search_vector);
        CREATE TABLE IF NOT EXISTS skill_revision_sources (
            skill_id uuid NOT NULL, revision integer NOT NULL,
            kind text NOT NULL CHECK(kind IN ('message','tool','job')), source_id uuid NOT NULL,
            content_hash text NOT NULL CHECK(content_hash ~ '^[0-9a-f]{64}$'), available boolean NOT NULL DEFAULT true,
            PRIMARY KEY(skill_id,revision,kind,source_id),
            FOREIGN KEY(skill_id,revision) REFERENCES skill_revisions(skill_id,revision) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS skill_revision_sources_source_idx ON skill_revision_sources(kind,source_id);
        CREATE TABLE IF NOT EXISTS skill_use_receipts (
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            receipt text NOT NULL CHECK(octet_length(receipt) BETWEEN 1 AND 300),
            PRIMARY KEY(skill_id,receipt)
        );
        ALTER TABLE skill_use_receipts ADD COLUMN IF NOT EXISTS created_at timestamptz NOT NULL DEFAULT clock_timestamp();
        ALTER TABLE skill_use_receipts ADD COLUMN IF NOT EXISTS run_id uuid REFERENCES runs(id) ON DELETE CASCADE;
        CREATE INDEX IF NOT EXISTS skill_use_receipts_age_idx ON skill_use_receipts(created_at,skill_id);
        CREATE OR REPLACE FUNCTION skill_retaining_scopes(p_owner uuid,p_skill uuid)
        RETURNS TABLE(scope_id uuid) LANGUAGE plpgsql STABLE AS $function$
        BEGIN
            -- Match RunWorker's applied-compaction projection: older lookup bodies
            -- are receipts even while their raw audit payload remains archived.
            -- Expiry receipts still prove earlier delivery to an opaque native context;
            -- only a completed compaction establishes that those bytes left its prefix.
            RETURN QUERY
            SELECT d.scope_id FROM skill_context_deliveries d
            JOIN execution_scopes scope ON scope.id=d.scope_id
            JOIN conversations c ON c.id=scope.conversation_id AND c.owner_user_id=scope.owner_user_id
            WHERE d.skill_id=p_skill AND c.owner_user_id=p_owner
            UNION
            SELECT previous.execution_scope_id FROM tool_executions t JOIN runs previous ON previous.id=t.run_id
            JOIN execution_scopes scope ON scope.id=previous.execution_scope_id
            LEFT JOIN conversation_compactions cc ON cc.id=scope.active_compaction_id
                AND cc.owner_user_id=scope.owner_user_id AND cc.conversation_id=scope.conversation_id AND cc.status='succeeded'
            WHERE t.owner_user_id=p_owner AND t.provider_tool_name='skill_lookup'
                AND t.provider_result_content LIKE '%' || p_skill::text || '%'
                AND (cc.completed_at IS NULL OR t.completed_at>cc.completed_at);
        END $function$;
        CREATE OR REPLACE FUNCTION expire_skill_lookup_revisions(payload text, expired jsonb) RETURNS text
        LANGUAGE plpgsql IMMUTABLE AS $function$
        DECLARE document jsonb; entries jsonb;
        BEGIN
            BEGIN document := payload::jsonb; EXCEPTION WHEN invalid_text_representation THEN RETURN payload; END;
            IF jsonb_typeof(document->'skills') IS DISTINCT FROM 'array' THEN RETURN payload; END IF;
            SELECT jsonb_agg(CASE WHEN EXISTS(SELECT 1 FROM jsonb_array_elements(expired) e WHERE e->>'id'=item->>'id' AND e->>'revision'=item->>'revision')
                THEN jsonb_build_object('id',item->'id','revision',item->'revision','delivery','expired','note','Guidance expired under retention.')
                ELSE item END ORDER BY ordinal) INTO entries
            FROM jsonb_array_elements(document->'skills') WITH ORDINALITY AS items(item,ordinal);
            RETURN jsonb_set(document,'{skills}',COALESCE(entries,'[]'::jsonb))::text;
        END $function$;
        CREATE OR REPLACE FUNCTION withdraw_skill_contexts() RETURNS trigger LANGUAGE plpgsql AS $function$
        DECLARE key text; affected_run uuid; cancelled_id uuid; cancelled_conversation uuid; cancelled_started boolean;
            skill_title text; cancel_reason text;
            retention boolean := current_setting('harness.skill_cleanup',true)='retention';
        BEGIN
            -- An owner deletion already cascades every scoped run and receipt.
            -- Cancelling those doomed runs here would enqueue notifications for
            -- the owner row that the outer DELETE has already removed.
            IF NOT EXISTS(SELECT 1 FROM users WHERE id=OLD.owner_user_id) THEN
                IF TG_OP='DELETE' THEN RETURN OLD; ELSE RETURN NEW; END IF;
            END IF;
            FOR key IN SELECT OLD.evidence_key UNION SELECT evidence_key FROM skill_revisions WHERE skill_id=OLD.id ORDER BY 1 LOOP
                PERFORM pg_advisory_xact_lock(hashtextextended(OLD.owner_user_id::text || ':' || key, 0));
            END LOOP;
            -- The diagnostic record of what was sent keeps no copy of a removed or withdrawn procedure.
            -- Ordinary retirement keeps delivered bytes, so it keeps this record of them too.
            IF TG_OP='DELETE' OR NEW.retirement_reason IN ('source_corrected','privacy') THEN
                DELETE FROM context_injections WHERE owner_user_id=OLD.owner_user_id
                    AND kind IN ('skill','guidance','tool_result') AND content LIKE '%' || OLD.id::text || '%';
            END IF;
            INSERT INTO skill_source_tombstones(owner_user_id,agent_id,evidence_key)
                SELECT OLD.owner_user_id,OLD.agent_id,evidence_key FROM (
                    SELECT OLD.evidence_key AS evidence_key UNION SELECT evidence_key FROM skill_revisions WHERE skill_id=OLD.id) evidence
                WHERE EXISTS(SELECT 1 FROM users WHERE id=OLD.owner_user_id)
                ON CONFLICT DO NOTHING;
            IF TG_OP='DELETE' THEN
                INSERT INTO skill_revision_tombstones(owner_user_id,agent_id,skill_id,revision,content_hash,evidence_key,reason,retired_at)
                SELECT OLD.owner_user_id,OLD.agent_id,r.skill_id,r.revision,r.content_hash,r.evidence_key,
                    CASE WHEN retention THEN 'inactivity' ELSE COALESCE(OLD.retirement_reason,'user_delete') END,clock_timestamp()
                FROM skill_revisions r WHERE r.skill_id=OLD.id
                    AND EXISTS(SELECT 1 FROM users WHERE id=OLD.owner_user_id)
                ON CONFLICT DO NOTHING;
                IF retention THEN
                    UPDATE tool_executions SET provider_result_content=expire_skill_lookup_revisions(provider_result_content,
                        (SELECT jsonb_agg(jsonb_build_object('id',r.skill_id,'revision',r.revision)) FROM skill_revisions r WHERE r.skill_id=OLD.id))
                    WHERE owner_user_id=OLD.owner_user_id AND provider_tool_name='skill_lookup'
                        AND provider_result_content LIKE '%' || OLD.id::text || '%';
                    RETURN OLD;
                END IF;
            END IF;
            IF TG_OP='UPDATE' AND (NEW.retirement_reason IS NOT DISTINCT FROM OLD.retirement_reason
                OR NEW.retirement_reason NOT IN ('source_corrected','privacy')) THEN RETURN NEW; END IF;
            -- Nobody asked for these runs to stop, so each says why (runs.error, which Chat shows on the run and a
            -- team lead receives as its member's outcome). A deleted skill is named by the title the Library showed;
            -- the revisions are still there because this runs before the delete cascades.
            SELECT left(r.document->>'title',200) INTO skill_title FROM skill_revisions r
                WHERE r.skill_id=OLD.id AND r.document IS NOT NULL ORDER BY r.revision DESC LIMIT 1;
            cancel_reason := 'Stopped because ' || COALESCE('the learned skill "' || skill_title || '"','a learned skill')
                || ' this run was using was ' || CASE
                    WHEN TG_OP='DELETE' THEN 'deleted from the Skill Library.'
                    WHEN NEW.retirement_reason='source_corrected' THEN 'withdrawn: a conversation it was learned from was changed.'
                    ELSE 'withdrawn.' END || ' Send a message to continue without it.';
            -- Match RunCancellationPersistence: terminalize active runs and tools,
            -- reset continuation, and suppress autonomous wakes in the same commit.
            -- In the order every multi-run cancellation locks runs (created_at, id: route settlement, account
            -- cancellation), so two of them over common runs wait instead of deadlocking.
            FOR affected_run IN
                SELECT r.id FROM runs r WHERE r.owner_user_id=OLD.owner_user_id AND r.status IN ('queued','running')
                  AND r.execution_scope_id IN (SELECT scope_id FROM skill_retaining_scopes(OLD.owner_user_id,OLD.id)) ORDER BY r.created_at,r.id
            LOOP
                WITH cancelled AS (
                    UPDATE runs SET status='cancelled',completed_at=GREATEST(clock_timestamp(),COALESCE(started_at,created_at)),error=cancel_reason
                    WHERE id=affected_run AND owner_user_id=OLD.owner_user_id AND status IN ('queued','running')
                    RETURNING id,owner_user_id,execution_scope_id,conversation_id,started_at
                ), reset_continuation AS (
                    UPDATE execution_scopes s SET provider_continuation_id=NULL,provider_continuation_fingerprint=NULL,
                        autonomous_epoch=s.autonomous_epoch+1 FROM cancelled
                    WHERE s.id=cancelled.execution_scope_id AND s.owner_user_id=cancelled.owner_user_id
                ) SELECT id,conversation_id,started_at IS NOT NULL INTO cancelled_id,cancelled_conversation,cancelled_started FROM cancelled;
                IF cancelled_id IS NOT NULL THEN
                    -- The writer that fired this does not know which runs it cancelled. PostgreSQL delivers the notice at
                    -- its commit (nothing on rollback), and RunCancellationListener then stops the run in process and
                    -- refreshes its conversation, as an explicit cancellation does after its own commit.
                    PERFORM pg_notify('harness_run_cancelled', json_build_object('run',cancelled_id,'owner',OLD.owner_user_id,
                        'conversation',cancelled_conversation,'started',cancelled_started)::text);
                    UPDATE tool_executions SET status='execution_failed',
                        completed_at=GREATEST(clock_timestamp(),COALESCE(started_at,requested_at)),
                        error=CASE status WHEN 'pending' THEN 'Run was cancelled before this tool began.' ELSE 'Run was cancelled while this tool was executing.' END,
                        provider_result_content=CASE WHEN provider_turn_id IS NULL THEN provider_result_content
                            ELSE jsonb_build_object('error',CASE status WHEN 'pending' THEN 'Run was cancelled before this tool began.' ELSE 'Run was cancelled while this tool was executing.' END)::text END
                    WHERE run_id=cancelled_id AND owner_user_id=OLD.owner_user_id AND status IN ('pending','running');
                END IF;
            END LOOP;
            UPDATE execution_scopes SET provider_continuation_id=NULL,provider_continuation_fingerprint=NULL
            WHERE id IN (SELECT scope_id FROM skill_retaining_scopes(OLD.owner_user_id,OLD.id));
            UPDATE tool_executions SET provider_result_content='{"status":"unavailable","skills":[],"truncated":false,"note":"Previously supplied guidance was withdrawn."}'
            WHERE owner_user_id=OLD.owner_user_id AND provider_tool_name='skill_lookup'
                AND provider_result_content LIKE '%' || OLD.id::text || '%';
            IF TG_OP='DELETE' THEN RETURN OLD; END IF;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS skills_withdraw_context ON skills;
        CREATE TRIGGER skills_withdraw_context BEFORE DELETE OR UPDATE OF retirement_reason ON skills
            FOR EACH ROW EXECUTE FUNCTION withdraw_skill_contexts();
        CREATE OR REPLACE FUNCTION invalidate_corrected_skills() RETURNS trigger LANGUAGE plpgsql AS $function$
        DECLARE source_kind text; unavailable boolean;
        BEGIN
            source_kind := CASE TG_TABLE_NAME WHEN 'messages' THEN 'message' WHEN 'exec_jobs' THEN 'job' ELSE 'tool' END;
            unavailable := TG_OP = 'DELETE';
            IF TG_OP = 'UPDATE' THEN
                IF source_kind = 'message' THEN
                    IF NEW.content IS NOT DISTINCT FROM OLD.content THEN RETURN NEW; END IF;
                    -- The message BEFORE trigger records and validates acknowledged
                    -- appends, and clears these spans on a genuine edit. New input
                    -- does not invalidate the unchanged original procedure evidence.
                    IF starts_with(NEW.content,OLD.content) AND char_length(NEW.content)>char_length(OLD.content)
                        AND EXISTS(SELECT 1 FROM conversation_input_appends appended
                            WHERE appended.message_id=NEW.id
                              AND appended.start_offset=char_length(OLD.content)
                              AND appended.end_offset=char_length(NEW.content)
                              AND appended.content_sha256=sha256(convert_to(
                                  substring(NEW.content FROM char_length(OLD.content)+1),'UTF8')))
                    THEN RETURN NEW; END IF;
                ELSIF source_kind='job' THEN
                    IF NEW.learning_evidence IS NOT DISTINCT FROM OLD.learning_evidence THEN RETURN NEW; END IF;
                    unavailable := NEW.learning_evidence IS NULL;
                ELSE
                    IF NEW.raw_payload_retired_at IS DISTINCT FROM OLD.raw_payload_retired_at
                        AND NEW.raw_payload_retired_at IS NOT NULL THEN unavailable := true;
                    ELSIF (NEW.provider_tool_name,NEW.provider_arguments_json,NEW.command,NEW.provider_result_content,
                           NEW.status,NEW.stdout,NEW.stderr,NEW.error) IS NOT DISTINCT FROM
                          (OLD.provider_tool_name,OLD.provider_arguments_json,OLD.command,OLD.provider_result_content,
                           OLD.status,OLD.stdout,OLD.stderr,OLD.error) THEN RETURN NEW;
                    END IF;
                END IF;
            END IF;
            IF unavailable THEN
                UPDATE skill_revision_sources SET available=false WHERE kind=source_kind AND source_id=OLD.id;
            ELSE
                UPDATE skills SET active_revision=NULL,status='retired',retirement_reason='source_corrected'
                WHERE id IN (SELECT skill_id FROM skill_revision_sources WHERE kind=source_kind AND source_id=OLD.id);
            END IF;
            IF TG_OP='DELETE' THEN RETURN OLD; END IF;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS messages_invalidate_skills ON messages;
        CREATE TRIGGER messages_invalidate_skills AFTER UPDATE OR DELETE ON messages
            FOR EACH ROW EXECUTE FUNCTION invalidate_corrected_skills();
        DROP TRIGGER IF EXISTS tools_invalidate_skills ON tool_executions;
        CREATE TRIGGER tools_invalidate_skills AFTER UPDATE OR DELETE ON tool_executions
            FOR EACH ROW EXECUTE FUNCTION invalidate_corrected_skills();
        DROP TRIGGER IF EXISTS jobs_invalidate_skills ON exec_jobs;
        CREATE TRIGGER jobs_invalidate_skills AFTER UPDATE OF learning_evidence OR DELETE ON exec_jobs
            FOR EACH ROW EXECUTE FUNCTION invalidate_corrected_skills();
        """;

    // Schema 27 (docs/skills.md "Your own skills"): a skill the owner writes has origin 'user', no creation
    // agent (the owner wrote it; agent_id stays the provenance of learned skills only) and never a shadow status, and
    // each of its revisions is 'user_authored'. message_skill_attachments binds up to twelve skills to a user message
    // (three per send; steering appended to a turn's message adds its own); a queued or steering request carries its
    // skills in skill_ids until its text reaches a message, where the trigger below attaches them, so every path that
    // delivers a request (boundary, native steering, promotion to the next turn) binds them the same way.
    internal const string UserSkillsSchemaSql = """
        ALTER TABLE skills ADD COLUMN IF NOT EXISTS origin text NOT NULL DEFAULT 'learned';
        DO $user_skills$ BEGIN
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skills'::regclass AND conname='skills_origin_check') THEN
                ALTER TABLE skills ADD CONSTRAINT skills_origin_check CHECK(origin IN ('learned','user')
                    AND (origin='learned' OR (agent_id IS NULL AND status<>'shadow')));
            END IF;
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_revisions'::regclass
                AND conname='skill_revisions_validation_check' AND pg_get_constraintdef(oid) LIKE '%user_authored%') THEN
                ALTER TABLE skill_revisions DROP CONSTRAINT IF EXISTS skill_revisions_validation_check;
                ALTER TABLE skill_revisions ADD CONSTRAINT skill_revisions_validation_check
                    CHECK(validation IN ('evidence_reviewed','execution_tested','transfer_tested','user_authored'));
            END IF;
            -- Schema 63: a skill the owner writes may hold 64 KiB (SkillContract.MaximumUserBodyBytes), a learned one 8 KiB.
            IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='skill_revisions'::regclass
                AND conname='skill_revisions_body_check' AND pg_get_constraintdef(oid) LIKE '%65536%') THEN
                ALTER TABLE skill_revisions DROP CONSTRAINT IF EXISTS skill_revisions_body_check;
                ALTER TABLE skill_revisions ADD CONSTRAINT skill_revisions_body_check
                    CHECK(octet_length(body) BETWEEN 1 AND CASE WHEN validation='user_authored' THEN 65536 ELSE 8192 END);
            END IF;
        END $user_skills$;
        CREATE TABLE IF NOT EXISTS message_skill_attachments (
            message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            skill_id uuid NOT NULL REFERENCES skills(id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK(ordinal BETWEEN 0 AND 11),
            PRIMARY KEY(message_id,skill_id),
            UNIQUE(message_id,ordinal)
        );
        CREATE INDEX IF NOT EXISTS message_skill_attachments_skill_idx ON message_skill_attachments(skill_id);
        ALTER TABLE run_steering_requests ADD COLUMN IF NOT EXISTS skill_ids uuid[] NOT NULL DEFAULT '{}';
        -- Attaches the owner's attachable skills (active or shadow; a retired or deleted one is left out) to a user
        -- message after those it already has, in the order given, up to twelve. Returns how many it attached.
        CREATE OR REPLACE FUNCTION harness_attach_message_skills(p_message uuid, p_skills uuid[]) RETURNS integer
        LANGUAGE plpgsql AS $function$
        DECLARE target_owner uuid; next_ordinal integer; skill uuid; attached integer := 0;
        BEGIN
            SELECT owner_user_id INTO target_owner FROM messages WHERE id=p_message AND role='user';
            IF NOT FOUND THEN RETURN 0; END IF;
            SELECT COALESCE(max(ordinal)+1,0) INTO next_ordinal FROM message_skill_attachments WHERE message_id=p_message;
            FOREACH skill IN ARRAY p_skills LOOP
                EXIT WHEN next_ordinal > 11;
                INSERT INTO message_skill_attachments(message_id,skill_id,owner_user_id,ordinal)
                SELECT p_message,s.id,target_owner,next_ordinal FROM skills s
                WHERE s.id=skill AND s.owner_user_id=target_owner AND s.status IN ('active','shadow')
                ON CONFLICT DO NOTHING;
                IF FOUND THEN next_ordinal := next_ordinal+1; attached := attached+1; END IF;
            END LOOP;
            RETURN attached;
        END $function$;
        CREATE OR REPLACE FUNCTION harness_steering_skills_delivered() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            -- The request's text is now part of its run's input message (boundary or native steering) or of the turn
            -- it was promoted to (next_turn): its skills join that message.
            PERFORM harness_attach_message_skills(m.id,NEW.skill_ids) FROM messages m
            WHERE m.run_id=COALESCE(NEW.promoted_run_id,NEW.run_id) AND m.owner_user_id=NEW.owner_user_id
              AND m.role='user' AND m.run_sequence=0;
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS run_steering_requests_skills_delivered ON run_steering_requests;
        CREATE TRIGGER run_steering_requests_skills_delivered AFTER UPDATE OF delivery_status,disposition ON run_steering_requests
            FOR EACH ROW WHEN (NEW.delivery_status='delivered' AND cardinality(NEW.skill_ids)>0
                AND NEW.disposition IN ('boundary','steer','next_turn')
                AND (OLD.delivery_status<>'delivered' OR OLD.disposition IS DISTINCT FROM NEW.disposition))
            EXECUTE FUNCTION harness_steering_skills_delivered();
        """;

    // Schema 28: the skills a turn's request sent, in order, recorded with it (request_id set) so that a replay of the
    // request is compared with them and not with the message's attachments, which steering adds to and a deleted skill
    // leaves. Null on a run admitted before this step and on a promoted queued message (its entry's skill_ids).
    internal const string RequestSkillsSchemaSql = """
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS request_skill_ids uuid[];
        """;

    internal const int MaximumAttachedSkills = 3;

    // Null when every id names one of the owner's skills that can be attached now (active or shadow). Otherwise the ones
    // that cannot, in the order sent, each with its title when it is one of the owner's (retired) and null when no such
    // skill of theirs exists (deleted, or never theirs); empty when the list itself is refused (more than three, repeated).
    internal static async Task<UnavailableSkill[]?> UnattachableAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid[] skills, CancellationToken cancellationToken)
    {
        if (skills.Length == 0) return null;
        if (skills.Length > MaximumAttachedSkills || skills.Any(id => id == Guid.Empty) || skills.Distinct().Count() != skills.Length)
            return [];
        await using var command = new NpgsqlCommand($"""
            SELECT listed.id, CASE WHEN s.id IS NOT NULL THEN {MessageSkillChips.TitleSql("s")} END
            FROM unnest(@skills::uuid[]) WITH ORDINALITY listed(id, position)
            LEFT JOIN skills s ON s.id=listed.id AND s.owner_user_id=@owner
            WHERE s.id IS NULL OR s.status NOT IN ('active','shadow')
            ORDER BY listed.position
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("skills", skills);
        var unavailable = new List<UnavailableSkill>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            unavailable.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return unavailable.Count == 0 ? null : [.. unavailable];
    }

    // The refusal's words: the skills by title (a deleted one has none left to name), or why the list was refused.
    internal static string UnavailableText(IReadOnlyList<UnavailableSkill>? unavailable)
    {
        if (unavailable is not { Count: > 0 })
            return $"One or more attached skills can no longer be attached (retired or deleted in the Skill Library), there are more than {MaximumAttachedSkills}, or they differ from the original request. Remove them and send again.";
        var names = unavailable.Where(skill => skill.Title is not null).Select(skill => $"“{skill.Title}”").ToList();
        var deleted = unavailable.Count(skill => skill.Title is null);
        if (deleted > 0) names.Add(deleted == 1 ? "a skill that was deleted" : $"{deleted} skills that were deleted");
        var listed = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        return unavailable.Count == 1
            ? $"{listed} can no longer be attached (retired or deleted in the Skill Library). Remove it and send again."
            : $"{listed} can no longer be attached (retired or deleted in the Skill Library). Remove them and send again.";
    }

    internal static async Task<int> AttachAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid message,
        Guid[] skills, CancellationToken cancellationToken)
    {
        if (skills.Length == 0) return 0;
        await using var command = new NpgsqlCommand("SELECT harness_attach_message_skills(@message,@skills)", connection, transaction);
        command.Parameters.AddWithValue("message", message);
        command.Parameters.AddWithValue("skills", skills);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // The skills attached to a message, in order (a replay of a run that recorded no request skills compares them).
    internal static async Task<Guid[]> AttachedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid message,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT skill_id FROM message_skill_attachments WHERE message_id=@message ORDER BY ordinal", connection, transaction);
        command.Parameters.AddWithValue("message", message);
        var result = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetGuid(0));
        return [.. result];
    }

    private const string RevisionInsertSql = """
        INSERT INTO skill_revisions(skill_id,revision,evidence_key,document,body,content_hash,validation,search_vector)
        VALUES(@id,@revision,@evidence,@document,@body,@hash,@validation,
          setweight(to_tsvector('simple',@title),'A') || setweight(to_tsvector('simple',@search),'B'));
        """;

    private static void AddRevision(NpgsqlCommand command, Guid id, int revision, string evidenceKey, SkillDocument document,
        string body, string hash, string validation)
    {
        command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("revision", revision); command.Parameters.AddWithValue("evidence", evidenceKey);
        command.Parameters.AddWithValue("document", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(document, SkillContract.Json));
        command.Parameters.AddWithValue("body", body); command.Parameters.AddWithValue("hash", hash); command.Parameters.AddWithValue("validation", validation);
        command.Parameters.AddWithValue("title", document.Title);
        command.Parameters.AddWithValue("search", string.Join(' ', new[] { document.Summary, document.UseWhen }.Concat(document.Requires).Concat(document.CapabilityRequirements).Concat(document.Procedure)));
    }

    internal const string UserAuthored = "user_authored";

    // A skill the owner wrote: active at once, revision 1. SkillContract.Render validates the document (ArgumentException).
    internal async Task<StoredSkill> CreateUserSkillAsync(Guid owner, SkillDocument document, CancellationToken cancellationToken = default)
    {
        var body = SkillContract.Render(document, userWritten: true);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var stored = await CreateUserSkillAsync(ownerDb.Connection, ownerDb.Transaction, owner, document, body, cancellationToken);
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        return stored;
    }

    private static async Task<StoredSkill> CreateUserSkillAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        SkillDocument document, string body, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var key = $"user:{id:D}";
        var hash = SkillContract.HashContent(body);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key,origin)
            VALUES(@id,@owner,NULL,1,'active',@key,@key,'user');
            """ + RevisionInsertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("owner", owner); insert.Parameters.AddWithValue("key", key);
            AddRevision(insert, id, 1, key, document, body, hash, UserAuthored);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        return new StoredSkill(id, 1, hash, document, body, UserAuthored);
    }

    internal enum UserSkillChange { Changed, Unchanged, NotFound, Conflict }

    // Saves a new revision of one of the owner's own skills; expectedRevision is the revision the editor started from.
    // A retired skill is restored first (RestoreUserSkillAsync).
    internal async Task<(UserSkillChange Outcome, int Revision)> ReviseUserSkillAsync(Guid owner, Guid id, int expectedRevision,
        SkillDocument document, CancellationToken cancellationToken = default)
    {
        var body = SkillContract.Render(document, userWritten: true);
        var hash = SkillContract.HashContent(body);
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        // Locked first, on its own: an edit that waited here must read the revision the other one saved.
        await using (var fence = new NpgsqlCommand("SELECT 1 FROM skills WHERE id=@id AND owner_user_id=@owner FOR UPDATE", connection, transaction))
        {
            fence.Parameters.AddWithValue("id", id); fence.Parameters.AddWithValue("owner", owner);
            await fence.ExecuteNonQueryAsync(cancellationToken);
        }
        string evidenceKey; int current; string currentHash; string status;
        await using (var read = new NpgsqlCommand("""
            SELECT s.evidence_key,r.revision,r.content_hash,s.status FROM skills s
            JOIN LATERAL (SELECT revision,content_hash FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL
                ORDER BY revision DESC LIMIT 1) r ON true
            WHERE s.id=@id AND s.owner_user_id=@owner AND s.origin='user';
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", id); read.Parameters.AddWithValue("owner", owner);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return (UserSkillChange.NotFound, 0);
            (evidenceKey, current, currentHash, status) = (reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3));
        }
        if (current != expectedRevision || status != "active") return (UserSkillChange.Conflict, current);
        if (currentHash == hash) return (UserSkillChange.Unchanged, current);
        var revision = checked(current + 1);
        await using (var insert = new NpgsqlCommand(RevisionInsertSql + """
            UPDATE skill_revisions SET superseded_at=clock_timestamp() WHERE skill_id=@id AND revision=@previous;
            UPDATE skills SET active_revision=@revision WHERE id=@id;
            """, connection, transaction))
        {
            AddRevision(insert, id, revision, evidenceKey, document, body, hash, UserAuthored);
            insert.Parameters.AddWithValue("previous", current);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (UserSkillChange.Changed, revision);
    }

    // A retired skill of the owner's own, or a learned skill the stale tier retired as unused or a confirmed duplicate retired
    // (SkillCurationQueue), becomes active again at its latest revision; restoring renews the unused period.
    internal async Task<bool> RestoreUserSkillAsync(Guid owner, Guid id, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE skills s SET status='active',retirement_reason=NULL,activated_at=clock_timestamp(),
                active_revision=(SELECT max(revision) FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL)
            WHERE s.id=@id AND s.owner_user_id=@owner AND s.status='retired'
              AND (s.origin='user' AND s.retirement_reason='operator' OR s.origin='learned' AND s.retirement_reason IN ('unused','duplicate'))
              AND EXISTS(SELECT 1 FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // Keep: a learned skill's current text becomes one of the owner's own skills (a copy; the learned skill stays as
    // it is). An active skill of the owner's own with the same text already is that copy.
    internal async Task<(Guid Id, bool Created)?> KeepAsync(Guid owner, Guid learnedId, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        string documentJson; string hash;
        await using (var read = new NpgsqlCommand("""
            SELECT r.document::text,r.content_hash FROM skills s
            JOIN LATERAL (SELECT document,content_hash FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL
                ORDER BY revision DESC LIMIT 1) r ON true
            WHERE s.id=@id AND s.owner_user_id=@owner AND s.origin='learned'
              AND s.retirement_reason IS DISTINCT FROM 'source_corrected' AND s.retirement_reason IS DISTINCT FROM 'privacy';
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("id", learnedId); read.Parameters.AddWithValue("owner", owner);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            (documentJson, hash) = (reader.GetString(0), reader.GetString(1));
        }
        // One Keep at a time per text, so two at once make one copy.
        await using (var fence = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))", connection, transaction))
        {
            fence.Parameters.AddWithValue("key", $"skill-keep:{owner:D}:{hash}");
            await fence.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var existing = new NpgsqlCommand("""
            SELECT s.id FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision
            WHERE s.owner_user_id=@owner AND s.origin='user' AND s.status='active' AND r.content_hash=@hash
            ORDER BY s.id LIMIT 1;
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue("owner", owner); existing.Parameters.AddWithValue("hash", hash);
            if (await existing.ExecuteScalarAsync(cancellationToken) is Guid kept) return (kept, false);
        }
        var document = JsonSerializer.Deserialize<SkillDocument>(documentJson, SkillContract.Json)
            ?? throw new InvalidOperationException("Stored skill document is unavailable.");
        var stored = await CreateUserSkillAsync(connection, transaction, owner, document, SkillContract.Render(document), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (stored.Id, true);
    }

    internal async Task<SkillMode> GetModeAsync(Guid owner, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return ParseMode(await command.ExecuteScalarAsync(cancellationToken) as string);
    }

    // The text withdraw_skill_contexts writes for a deleted skill, for the Library's deletion, which cancels the
    // retaining runs itself before the trigger runs (SkillEndpoints). Tests hold the two to the same words.
    internal static string DeletedSkillStopReason(string? title, bool own = false) =>
        $"Stopped because {(title is null ? own ? "a skill of your own" : "a learned skill" : $"{(own ? "your skill" : "the learned skill")} \"{title}\"")} this run was using was deleted from the Skill Library. Send a message to continue without it.";

    internal async Task SetModeAsync(Guid owner, SkillMode mode, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO user_skill_settings(owner_user_id,mode) VALUES(@owner,@mode)
            ON CONFLICT(owner_user_id) DO UPDATE SET mode=excluded.mode,updated_at=clock_timestamp(),
              learning_started_at=CASE WHEN user_skill_settings.mode='disabled' AND excluded.mode<>'disabled'
                THEN clock_timestamp() ELSE user_skill_settings.learning_started_at END;
            """, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("mode", mode.ToString().ToLowerInvariant());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<IReadOnlyList<StoredSkill>> LookupAsync(Guid owner, Guid agent, string query,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await SearchAsync(owner, agent, query, false, deadline.Token); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new TimeoutException("Skill retrieval exceeded its two-second service deadline.", exception); }
    }

    internal Task<IReadOnlyList<StoredSkill>> SearchForLearningAsync(Guid owner, Guid agent, string query,
        CancellationToken cancellationToken = default) => SearchAsync(owner, agent, query, true, cancellationToken);

    private async Task<IReadOnlyList<StoredSkill>> SearchAsync(Guid owner, Guid agent, string query, bool learning, CancellationToken cancellationToken)
    {
        query = SkillContract.NormalizeQuery(query);
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            WITH terms AS MATERIALIZED (
              SELECT DISTINCT term,plainto_tsquery('simple',term) AS token
              FROM regexp_split_to_table(lower(@query),'[^[:alnum:]_]+') term
              WHERE char_length(term)>=2 AND term NOT IN (
                'do','to','of','in','on','at','as','by','an','is','it','be','we','us','my','me','or','if','so','up','no','ok',
                'the','and','for','that','this','with','from','into','our','you','your','are','was','were','have','has','had',
                'will','would','could','should','please','need','want','using','use','make','create','work','task','help',
                'file','files','report','output','input','result','results','step','steps','check','ensure','properly')
              ORDER BY term LIMIT 32
            ), query AS (SELECT string_agg(token::text,' | ')::tsquery AS tokens FROM terms), ranked AS (
              SELECT s.id,r.revision,r.search_vector || COALESCE(al.vector,''::tsvector) AS search_vector,r.document,
                ts_rank_cd(r.search_vector || COALESCE(al.vector,''::tsvector),q.tokens) AS rank,
                row_number() OVER (PARTITION BY CASE WHEN @learning THEN s.id END,r.content_hash,r.body
                    ORDER BY s.id) AS body_order
              FROM skills s JOIN skill_revisions r ON r.skill_id=s.id
                AND r.body IS NOT NULL AND r.revision=COALESCE(s.active_revision,(SELECT max(revision) FROM skill_revisions WHERE skill_id=s.id AND body IS NOT NULL))
              CROSS JOIN query q
              -- Learned aliases (SkillOutcomeStore.AddAliasesAsync) are searched as the skill's own words, below its title.
              LEFT JOIN LATERAL (SELECT setweight(to_tsvector('simple',string_agg(a.term,' ')),'C') AS vector
                  FROM skill_aliases a WHERE a.skill_id=s.id) al ON TRUE
              WHERE s.owner_user_id=@owner
                AND EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner)
                AND s.retirement_reason IS DISTINCT FROM 'source_corrected' AND s.retirement_reason IS DISTINCT FROM 'privacy'
                AND (@learning AND s.origin='learned' OR NOT @learning AND (s.status='active'
                  AND (s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')
                  AND EXISTS(SELECT 1 FROM user_skill_settings WHERE owner_user_id=@owner AND mode='active')))
                AND (r.search_vector || COALESCE(al.vector,''::tsvector)) @@ q.tokens
            ), candidates AS MATERIALIZED (
              -- Legacy per-agent libraries can contain identical current bodies.
              -- Keep their identities/proofs intact, but let each body occupy one
              -- retrieval slot. Learning still sees separate comparison records.
              SELECT id,revision,search_vector,document,rank FROM ranked WHERE body_order=1
              ORDER BY rank DESC,id LIMIT 32
            ), matched AS (
              SELECT c.id,c.revision,c.rank,overlap.matches,overlap.title_matches
              FROM candidates c CROSS JOIN LATERAL (
                SELECT count(*) AS matches,
                  count(*) FILTER(WHERE char_length(t.term)>=2 AND to_tsvector('simple',c.document->>'title') @@ t.token) AS title_matches
                FROM terms t WHERE c.search_vector @@ t.token
              ) overlap
              WHERE overlap.matches>=2 OR overlap.title_matches>=1
              ORDER BY overlap.title_matches DESC,overlap.matches DESC,c.rank DESC,c.id LIMIT 3
            )
            SELECT r.skill_id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason
            FROM matched m JOIN skill_revisions r ON r.skill_id=m.id AND r.revision=m.revision JOIN skills s ON s.id=r.skill_id
            ORDER BY m.title_matches DESC,m.matches DESC,m.rank DESC,m.id;
            """, connection);
        Scope(command, owner, agent);
        command.Parameters.AddWithValue("query", query);
        command.Parameters.AddWithValue("learning", learning);
        return await ReadManyAsync(command, cancellationToken);
    }

    /// <summary>
    /// The skills automatic selection weighs (docs/skills.md "Selection and placement"): every active, unexpired
    /// skill of the owner's while the mode is Active, at its current revision, with its learned aliases, stored
    /// procedure signature (null until the maintenance pass derives it) and whether it was learned. Empty in any other
    /// mode. One identity per identical body, as retrieval keeps.
    /// </summary>
    internal async Task<IReadOnlyList<SkillCandidate>> SelectionCatalogAsync(Guid owner, Guid agent, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON (r.content_hash,r.body) r.skill_id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason,
                (SELECT array_agg(a.term ORDER BY a.added_at,a.term) FROM skill_aliases a WHERE a.skill_id=s.id),
                (SELECT g.signature::text FROM skill_signatures g WHERE g.skill_id=r.skill_id AND g.revision=r.revision AND g.version=@version),
                s.origin='learned'
            FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision AND r.body IS NOT NULL
            WHERE s.owner_user_id=@owner AND s.status='active'
              AND EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner)
              AND (s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')
              AND EXISTS(SELECT 1 FROM user_skill_settings WHERE owner_user_id=@owner AND mode='active')
            ORDER BY r.content_hash,r.body,s.id LIMIT 500;
            """, ownerDb.Connection);
        Scope(command, owner, agent);
        command.Parameters.AddWithValue("version", SkillProcedure.Version);
        var result = new List<SkillCandidate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var skill = new StoredSkill(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2),
                JsonSerializer.Deserialize<SkillDocument>(reader.GetString(3), SkillContract.Json) ?? throw new InvalidOperationException("Invalid stored skill."),
                reader.GetString(4), reader.GetString(5))
            { Status = reader.GetString(6), RetirementReason = reader.IsDBNull(7) ? null : reader.GetString(7) };
            result.Add(new(skill, reader.IsDBNull(8) ? [] : reader.GetFieldValue<string[]>(8),
                reader.IsDBNull(9) ? null : SkillOutcomeStore.Deserialize(reader.GetString(9)), reader.GetBoolean(10)));
        }
        return result;
    }

    // The current revisions of the skills attached to a run's user message, in their order. A skill retired or
    // withdrawn since it was attached is left out.
    internal async Task<IReadOnlyList<StoredSkill>> AttachedForRunAsync(Guid owner, Guid run, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT r.skill_id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason
            FROM messages m JOIN message_skill_attachments a ON a.message_id=m.id
            JOIN skills s ON s.id=a.skill_id AND s.owner_user_id=m.owner_user_id AND s.status IN ('active','shadow')
            JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision AND r.body IS NOT NULL
            WHERE m.run_id=@run AND m.owner_user_id=@owner AND m.role='user'
            ORDER BY m.run_sequence,a.ordinal;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("run", run);
        return await ReadManyAsync(command, cancellationToken);
    }

    // The person attached the skill (s) to a message of the conversation; it is theirs to use in any mode.
    internal const string AttachedInConversationSql = """
        (s.status IN ('active','shadow') AND EXISTS(SELECT 1 FROM message_skill_attachments a JOIN messages m ON m.id=a.message_id
            WHERE a.skill_id=s.id AND m.conversation_id=@conversation AND m.owner_user_id=@owner))
        """;

    // The skill a model names by its id, at its current revision: one that automatic selection may use, or one that the
    // person attached in this conversation. SkillLookupDelivery checks the same again as it delivers.
    internal async Task<StoredSkill?> ReadForLookupAsync(Guid owner, Guid conversation, Guid id, CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT r.skill_id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason
            FROM skills s JOIN skill_revisions r ON r.skill_id=s.id AND r.revision=s.active_revision AND r.body IS NOT NULL
            WHERE s.id=@id AND s.owner_user_id=@owner AND (s.status='active'
                AND (s.origin='user' OR GREATEST(s.last_used_at,s.activated_at)>=clock_timestamp()-interval '120 days')
                AND EXISTS(SELECT 1 FROM user_skill_settings WHERE owner_user_id=@owner AND mode='active')
              OR {AttachedInConversationSql});
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("id", id);
        return (await ReadManyAsync(command, cancellationToken)).SingleOrDefault();
    }

    internal async Task<StoredSkill?> GetRevisionAsync(Guid owner, Guid agent, Guid id, int revision,
        CancellationToken cancellationToken = default)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT r.skill_id,r.revision,r.content_hash,r.document::text,r.body,r.validation,s.status,s.retirement_reason
            FROM skills s JOIN skill_revisions r ON r.skill_id=s.id
            WHERE s.owner_user_id=@owner AND s.id=@id AND r.revision=@revision
              AND EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner) AND r.body IS NOT NULL
              AND s.retirement_reason IS DISTINCT FROM 'source_corrected' AND s.retirement_reason IS DISTINCT FROM 'privacy';
            """, connection);
        Scope(command, owner, agent); command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("revision", revision);
        return (await ReadManyAsync(command, cancellationToken)).SingleOrDefault();
    }

    // Share-locks every existing evidence row without waiting; false when a writer holds one.
    // Missing rows are left to PublishAsync's proof check. Callers that hold the conversation
    // fence use it so that PublishAsync's own FOR SHARE reads never wait (SkillLearningStore).
    internal static async Task<bool> TryShareLockSourcesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IReadOnlyList<SkillSourceProof> sources, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH m AS (SELECT id FROM messages WHERE id=ANY(@messages) FOR SHARE SKIP LOCKED),
                 t AS (SELECT id FROM tool_executions WHERE id=ANY(@tools) FOR SHARE SKIP LOCKED),
                 j AS (SELECT id FROM exec_jobs WHERE id=ANY(@jobs) FOR SHARE SKIP LOCKED)
            SELECT (SELECT count(*) FROM m) + (SELECT count(*) FROM t) + (SELECT count(*) FROM j)
                = (SELECT count(*) FROM messages WHERE id=ANY(@messages))
                  + (SELECT count(*) FROM tool_executions WHERE id=ANY(@tools))
                  + (SELECT count(*) FROM exec_jobs WHERE id=ANY(@jobs));
            """, connection, transaction);
        Guid[] Ids(string kind) => sources.Where(source => source.Kind == kind).Select(source => source.Id).ToArray();
        command.Parameters.AddWithValue("messages", Ids("message"));
        command.Parameters.AddWithValue("tools", Ids("tool"));
        command.Parameters.AddWithValue("jobs", Ids("job"));
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal async Task<StoredSkill?> PublishAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid agent, SkillDocument document, IReadOnlyList<SkillSourceProof> sources, bool shadow,
        CancellationToken cancellationToken = default, Guid? existingSkillId = null, int? expectedRevision = null, bool incubate = false)
    {
        var body = SkillContract.Render(document);
        if (sources.Count is < 1 or > 64 || sources.Select(s => (s.Kind, s.Id)).Distinct().Count() != sources.Count)
            throw new ArgumentException("Publication requires 1 to 64 distinct evidence sources.");
        await using (var mode = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner FOR SHARE", connection, transaction))
        {
            mode.Parameters.AddWithValue("owner", owner);
            var current = ParseMode(await mode.ExecuteScalarAsync(cancellationToken) as string);
            if (current == SkillMode.Disabled || shadow != (current == SkillMode.Shadow)) return null;
        }
        if (sources.Any(source => source.Kind is not ("message" or "tool" or "job")))
            throw new ArgumentException("Unknown skill evidence kind.");
        foreach (var kind in new[] { "message", "tool", "job" })
        {
            var proofs = sources.Where(source => source.Kind == kind).ToDictionary(source => source.Id);
            if (proofs.Count == 0) continue;
            var sql = kind switch
            {
                "message" => "SELECT m.id,encode(sha256(convert_to(m.content,'UTF8')),'hex') FROM messages m JOIN conversations c ON c.id=m.conversation_id WHERE m.id=ANY(@ids) AND c.owner_user_id=@owner AND c.agent_id=@agent ORDER BY m.id FOR SHARE OF m",
                "job" => "SELECT j.id,encode(sha256(convert_to(j.learning_evidence::text,'UTF8')),'hex') FROM exec_jobs j JOIN runs r ON r.id=j.originating_run_id JOIN conversations c ON c.id=r.conversation_id WHERE j.id=ANY(@ids) AND r.owner_user_id=@owner AND c.agent_id=@agent AND j.learning_evidence IS NOT NULL AND j.learning_evidence_at IS NOT NULL ORDER BY j.id FOR SHARE OF j",
                _ => $"SELECT id,encode(sha256(convert_to({ToolEvidenceSql},'UTF8')),'hex') FROM tool_executions WHERE id=ANY(@ids) AND owner_user_id=@owner AND agent_id=@agent AND status NOT IN ('pending','running') AND raw_payload_retired_at IS NULL AND provider_tool_name IS DISTINCT FROM 'skill_lookup' ORDER BY id FOR SHARE"
            };
            await using var check = new NpgsqlCommand(sql, connection, transaction);
            Scope(check, owner, agent); check.Parameters.AddWithValue("ids", proofs.Keys.ToArray());
            var count = 0;
            await using var reader = await check.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!string.Equals(reader.GetString(1), proofs[reader.GetGuid(0)].ContentHash, StringComparison.Ordinal)) return null;
                count++;
            }
            if (count != proofs.Count) return null;
        }
        var hash = SkillContract.HashContent(body);
        var evidenceKey = SkillContract.HashContent(string.Join('\n', sources.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.Id)
            .Select(s => $"{s.Kind}:{s.Id:D}:{s.ContentHash}")));
        var sourceKey = SkillContract.HashContent(evidenceKey + "\n" + hash);
        if (existingSkillId.HasValue != expectedRevision.HasValue || expectedRevision is <= 0)
            throw new ArgumentException("Refinement requires an existing skill and positive expected revision together.");
        var id = existingSkillId ?? Guid.NewGuid();
        var revision = 1;
        if (existingSkillId is not null)
        {
            await using var current = new NpgsqlCommand("""
                SELECT s.active_revision,r.content_hash FROM skills s JOIN skill_revisions r
                  ON r.skill_id=s.id AND r.revision=s.active_revision
                WHERE s.id=@id AND s.owner_user_id=@owner AND s.status=@status AND s.origin='learned' FOR UPDATE OF s;
                """, connection, transaction);
            Scope(current, owner, agent); current.Parameters.AddWithValue("id", id); current.Parameters.AddWithValue("status", shadow ? "shadow" : "active");
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetInt32(0) != expectedRevision || reader.GetString(1) == hash) return null;
            revision = checked(reader.GetInt32(0) + 1);
        }
        // Serialize source-set tombstones with publication, including concurrent operator deletion.
        await using (var fence = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))", connection, transaction))
        {
            fence.Parameters.AddWithValue("key", $"{owner:D}:{evidenceKey}");
            await fence.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var tombstone = new NpgsqlCommand("SELECT 1 FROM skill_source_tombstones WHERE owner_user_id=@owner AND evidence_key=@key", connection, transaction))
        {
            Scope(tombstone, owner, agent); tombstone.Parameters.AddWithValue("key", evidenceKey);
            if (await tombstone.ExecuteScalarAsync(cancellationToken) is not null) return null;
        }
        await using (var retired = new NpgsqlCommand("SELECT 1 FROM skill_revision_tombstones WHERE owner_user_id=@owner AND evidence_key=@key AND content_hash=@hash LIMIT 1", connection, transaction))
        {
            Scope(retired, owner, agent); retired.Parameters.AddWithValue("key", evidenceKey); retired.Parameters.AddWithValue("hash", hash);
            if (await retired.ExecuteScalarAsync(cancellationToken) is not null) return null;
        }
        await using (var bodyFence = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key,0))", connection, transaction))
        {
            bodyFence.Parameters.AddWithValue("key", $"skill-body:{owner:D}:{hash}");
            await bodyFence.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var duplicate = new NpgsqlCommand("""
            SELECT 1 FROM skill_revisions r JOIN skills s ON s.id=r.skill_id
            WHERE s.owner_user_id=@owner AND s.status IN ('active','shadow')
              AND r.revision=s.active_revision AND r.content_hash=@hash AND r.body=@body LIMIT 1;
            """, connection, transaction))
        {
            Scope(duplicate, owner, agent); duplicate.Parameters.AddWithValue("hash", hash); duplicate.Parameters.AddWithValue("body", body);
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is not null) return null;
        }
        if (existingSkillId is null)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO skills(id,owner_user_id,agent_id,active_revision,status,source_key,evidence_key)
                VALUES(@id,@owner,@agent,1,@status,@key,@evidence) ON CONFLICT(owner_user_id,agent_id,source_key) DO NOTHING;
                """, connection, transaction);
            Scope(insert, owner, agent); insert.Parameters.AddWithValue("id", id);
            // An incubating new skill learned in Active mode is stored as shadow until it recurs or the owner activates it.
            insert.Parameters.AddWithValue("status", shadow || incubate ? "shadow" : "active"); insert.Parameters.AddWithValue("key", sourceKey); insert.Parameters.AddWithValue("evidence", evidenceKey);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0) return null;
        }
        await using (var insert = new NpgsqlCommand(RevisionInsertSql, connection, transaction))
        {
            AddRevision(insert, id, revision, evidenceKey, document, body, hash, "evidence_reviewed");
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO skill_revision_sources(skill_id,revision,kind,source_id,content_hash)
            SELECT @id,@revision,source.kind,source.id,source.hash FROM unnest(@kinds::text[],@ids::uuid[],@hashes::text[]) AS source(kind,id,hash);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id); insert.Parameters.AddWithValue("revision", revision);
            insert.Parameters.AddWithValue("kinds", sources.Select(source => source.Kind).ToArray());
            insert.Parameters.AddWithValue("ids", sources.Select(source => source.Id).ToArray());
            insert.Parameters.AddWithValue("hashes", sources.Select(source => source.ContentHash).ToArray());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        if (existingSkillId is not null)
        {
            await using var activate = new NpgsqlCommand("""
                UPDATE skill_revisions SET superseded_at=clock_timestamp() WHERE skill_id=@id AND revision=(SELECT active_revision FROM skills WHERE id=@id);
                UPDATE skills SET active_revision=@revision WHERE id=@id;
                """, connection, transaction);
            activate.Parameters.AddWithValue("id", id); activate.Parameters.AddWithValue("revision", revision);
            await activate.ExecuteNonQueryAsync(cancellationToken);
        }
        return new StoredSkill(id, revision, hash, document, body, "evidence_reviewed") { Status = shadow ? "shadow" : "active" };
    }

    internal async Task<bool> RecordUseAsync(Guid owner, Guid agent, Guid skillId, string receipt, CancellationToken cancellationToken = default, Guid? runId = null)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        return await RecordUseAsync(connection, null, owner, agent, skillId, receipt, cancellationToken, runId);
    }

    // attached: the skill reached the model because the person attached it to their message. That use counts in every
    // mode and for a shadow skill too, and renews a skill whose inactivity date has passed but that is not yet purged.
    internal async Task<bool> RecordUseAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid agent, Guid skillId, string receipt, CancellationToken cancellationToken = default, Guid? runId = null,
        bool attached = false)
    {
        if (string.IsNullOrWhiteSpace(receipt) || System.Text.Encoding.UTF8.GetByteCount(receipt) > 300) throw new ArgumentException("Invalid skill use receipt.");
        await using var command = new NpgsqlCommand("""
            WITH eligible AS (SELECT id FROM skills WHERE id=@id AND owner_user_id=@owner
                AND EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner)
                AND (status='active' OR @attached AND status='shadow')
                AND (@run::uuid IS NULL OR EXISTS(SELECT 1 FROM runs r JOIN conversations c ON c.id=r.conversation_id
                    WHERE r.id=@run AND r.owner_user_id=@owner AND c.agent_id=@agent
                      AND (r.status='running' OR r.completed_at>=clock_timestamp()-interval '120 days')))
                AND (@attached OR origin='user' OR GREATEST(last_used_at,activated_at)>=clock_timestamp()-interval '120 days'
                    OR EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                        WHERE d.skill_id=skills.id AND r.id=@run AND r.status='running' AND r.execution_scope_id=d.scope_id
                          ))
                AND (@attached OR EXISTS(SELECT 1 FROM user_skill_settings WHERE owner_user_id=@owner AND mode='active')) FOR UPDATE),
            receipt AS (INSERT INTO skill_use_receipts(skill_id,receipt,run_id) SELECT id,@receipt,@run FROM eligible
                ON CONFLICT DO NOTHING RETURNING skill_id)
            UPDATE skills SET last_used_at=GREATEST(last_used_at,clock_timestamp()) WHERE id IN (SELECT skill_id FROM receipt);
            """, connection, transaction);
        Scope(command, owner, agent); command.Parameters.AddWithValue("id", skillId); command.Parameters.AddWithValue("receipt", receipt);
        command.Parameters.AddWithValue("run", NpgsqlDbType.Uuid, (object?)runId ?? DBNull.Value);
        command.Parameters.AddWithValue("attached", attached);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    internal async Task<SkillActivationOutcome> ActivateAsync(Guid owner, Guid? agent, Guid skillId, int expectedRevision,
        CancellationToken cancellationToken = default)
    {
        if (expectedRevision <= 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var mode = new NpgsqlCommand("SELECT mode FROM user_skill_settings WHERE owner_user_id=@owner FOR SHARE", connection, transaction);
        mode.Parameters.AddWithValue("owner", owner);
        var activeMode = ParseMode(await mode.ExecuteScalarAsync(cancellationToken) as string) == SkillMode.Active;
        await using var activate = new NpgsqlCommand("""
            -- Activating is the owner's decision: it withdraws an earlier "not helpful" verdict (SkillOutcomeEndpoints).
            UPDATE skills SET status='active',activated_at=clock_timestamp(),
                owner_verdict=NULLIF(owner_verdict,'not_helpful'),
                owner_verdict_at=CASE WHEN owner_verdict='not_helpful' THEN NULL ELSE owner_verdict_at END
            WHERE id=@id AND owner_user_id=@owner AND (@agent::uuid IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner))
              AND @active AND status='shadow' AND active_revision=@revision AND retirement_reason IS NULL
              AND GREATEST(last_used_at,activated_at)>=clock_timestamp()-interval '120 days';
            """, connection, transaction);
        activate.Parameters.AddWithValue("owner", owner);
        activate.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agent ?? DBNull.Value);
        activate.Parameters.AddWithValue("id", skillId);
        activate.Parameters.AddWithValue("revision", expectedRevision);
        activate.Parameters.AddWithValue("active", activeMode);
        if (await activate.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            await transaction.CommitAsync(cancellationToken);
            return SkillActivationOutcome.Activated;
        }
        await using var exists = new NpgsqlCommand("SELECT 1 FROM skills WHERE id=@id AND owner_user_id=@owner AND (@agent::uuid IS NULL OR EXISTS(SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner))", connection, transaction);
        exists.Parameters.AddWithValue("owner", owner);
        exists.Parameters.AddWithValue("agent", NpgsqlDbType.Uuid, (object?)agent ?? DBNull.Value); exists.Parameters.AddWithValue("id", skillId);
        return await exists.ExecuteScalarAsync(cancellationToken) is null ? SkillActivationOutcome.NotFound : SkillActivationOutcome.Conflict;
    }

    // Retention visits every account in any state (spec 8.3), a bounded batch per owner. The owner's own skills
    // (origin 'user') are never removed for inactivity; their superseded revisions' text is, as a learned skill's.
    internal async Task<int> RetireInactiveAsync(CancellationToken cancellationToken = default)
    {
        var sweepTime = _timeProvider.GetUtcNow().UtcDateTime;
        var cutoff = sweepTime - TimeSpan.FromDays(StorageGovernanceStore.MinimumAgeDays);
        var removed = 0;
        foreach (var owner in _retentionRotation.Order(await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken)))
        {
            _retentionRotation.Served(owner);
            removed += await RetireInactiveAsync(owner, cutoff, sweepTime - TimeSpan.FromDays(UnusedRetirementDays), cancellationToken);
        }
        return removed;
    }

    private readonly OwnerRotation _retentionRotation = new();

    // Hermes Agent archives never-used agent-created skills after 30 days; zero use is weak evidence before that.
    internal const int UnusedRetirementDays = 30;

    private async Task<int> RetireInactiveAsync(Guid owner, DateTime cutoff, DateTime unusedCutoff, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var reason = new NpgsqlCommand("SELECT set_config('harness.skill_cleanup','retention',true)", connection, transaction))
            await reason.ExecuteNonQueryAsync(cancellationToken);
        var removed = 0;
        // Stale tier: an active learned skill never used, or an incubating (shadow) one that never recurred, in its first
        // UnusedRetirementDays while the owner's mode was Active is retired (recoverable with Restore or Keep); the
        // inactivity sweep below still removes it at its usual date.
        await using (var unused = new NpgsqlCommand("""
            UPDATE skills s SET active_revision=NULL,status='retired',retirement_reason='unused'
            FROM user_skill_settings settings
            WHERE s.owner_user_id=@owner AND settings.owner_user_id=@owner AND settings.mode='active'
              AND s.origin='learned' AND (s.status='active' AND s.last_used_at IS NULL OR s.status='shadow')
              AND GREATEST(s.activated_at,settings.updated_at)<@unused
              AND NOT EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                  WHERE d.skill_id=s.id AND r.status='running' AND r.execution_scope_id=d.scope_id);
            """, connection, transaction))
        {
            unused.Parameters.AddWithValue("owner", owner);
            unused.Parameters.AddWithValue("unused", unusedCutoff);
            await unused.ExecuteNonQueryAsync(cancellationToken);
        }
        var lockedSkills = new List<Guid>();
        await using (var locks = new NpgsqlCommand("""
            SELECT s.id FROM skills s WHERE s.owner_user_id=@owner AND (
                (s.origin='learned' AND GREATEST(s.last_used_at,s.activated_at)<@cutoff AND NOT EXISTS(
                    SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                    WHERE d.skill_id=s.id AND r.status='running' AND r.execution_scope_id=d.scope_id))
                OR EXISTS(SELECT 1 FROM skill_revisions old WHERE old.skill_id=s.id AND old.superseded_at<@cutoff AND old.body IS NOT NULL
                    AND old.revision IS DISTINCT FROM s.active_revision AND NOT EXISTS(
                        SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                        WHERE d.skill_id=s.id AND d.revision=old.revision
                            AND r.status='running' AND r.execution_scope_id=d.scope_id)))
            ORDER BY s.id LIMIT 100 FOR UPDATE OF s SKIP LOCKED;
            """, connection, transaction))
        {
            locks.Parameters.AddWithValue("owner", owner);
            locks.Parameters.AddWithValue("cutoff", cutoff);
            await using var reader = await locks.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) lockedSkills.Add(reader.GetGuid(0));
        }
        // Recheck delivery protection using a fresh snapshot after acquiring stable-skill locks.
        await using (var expired = new NpgsqlCommand("""
            WITH expired AS (SELECT s.id FROM skills s
              WHERE s.id=ANY(@locked) AND s.origin='learned' AND GREATEST(s.last_used_at,s.activated_at)<@cutoff
                AND NOT EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs r ON r.id=d.needed_run_id
                    WHERE d.skill_id=s.id AND r.status='running' AND r.execution_scope_id=d.scope_id)
              ORDER BY GREATEST(s.last_used_at,s.activated_at),s.id LIMIT 100 FOR UPDATE OF s SKIP LOCKED)
            DELETE FROM skills WHERE id IN (SELECT id FROM expired);
            """, connection, transaction))
        {
            expired.Parameters.AddWithValue("locked", lockedSkills.ToArray());
            expired.Parameters.AddWithValue("cutoff", cutoff);
            removed += await expired.ExecuteNonQueryAsync(cancellationToken);
        }
        // Stable-skill locks precede revision/delivery mutations, as in publication.
        await using (var revisions = new NpgsqlCommand("""
            WITH candidates AS MATERIALIZED (SELECT id FROM skills WHERE id=ANY(@locked)
            ), obsolete AS MATERIALIZED (
                SELECT r.skill_id,r.revision,s.owner_user_id,s.agent_id,r.content_hash,r.evidence_key,r.superseded_at
                FROM skill_revisions r JOIN skills s ON s.id=r.skill_id JOIN candidates c ON c.id=s.id
                WHERE r.superseded_at<@cutoff AND r.body IS NOT NULL AND r.revision IS DISTINCT FROM s.active_revision
                  AND NOT EXISTS(SELECT 1 FROM skill_context_deliveries d JOIN runs current_run ON current_run.id=d.needed_run_id
                    WHERE d.skill_id=r.skill_id AND d.revision=r.revision
                      AND current_run.status='running' AND current_run.execution_scope_id=d.scope_id)
                ORDER BY r.skill_id,r.superseded_at,r.revision LIMIT 100
            ), receipts AS (
                INSERT INTO skill_revision_tombstones(owner_user_id,agent_id,skill_id,revision,content_hash,evidence_key,reason,retired_at)
                SELECT owner_user_id,agent_id,skill_id,revision,content_hash,evidence_key,'superseded',superseded_at FROM obsolete
                ON CONFLICT DO NOTHING
            ), redacted AS (
                UPDATE tool_executions t SET provider_result_content=expire_skill_lookup_revisions(t.provider_result_content,
                    (SELECT jsonb_agg(jsonb_build_object('id',o.skill_id,'revision',o.revision)) FROM obsolete o
                     WHERE o.owner_user_id=t.owner_user_id))
                WHERE t.provider_tool_name='skill_lookup' AND EXISTS(SELECT 1 FROM obsolete o
                    WHERE t.owner_user_id=o.owner_user_id
                      AND t.provider_result_content LIKE '%' || o.skill_id::text || '%')
                RETURNING t.id
            )
            , recorded AS (
                DELETE FROM context_injections c USING obsolete o WHERE c.owner_user_id=o.owner_user_id
                    AND c.kind IN ('skill','guidance','tool_result') AND c.content LIKE '%' || o.skill_id::text || ' revision ' || o.revision::text || ';%'
            )
            UPDATE skill_revisions r SET body=NULL,document=NULL,search_vector=NULL FROM obsolete o WHERE r.skill_id=o.skill_id AND r.revision=o.revision;
            """, connection, transaction))
        {
            revisions.Parameters.AddWithValue("locked", lockedSkills.ToArray());
            revisions.Parameters.AddWithValue("cutoff", cutoff);
            removed += await revisions.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var receipts = new NpgsqlCommand("""
            WITH obsolete AS (SELECT receipt.skill_id,receipt.receipt FROM skill_use_receipts receipt JOIN runs r ON r.id=receipt.run_id
                WHERE r.owner_user_id=@owner AND receipt.created_at<@cutoff AND r.completed_at<@cutoff AND r.status NOT IN ('queued','running')
                ORDER BY receipt.created_at,receipt.skill_id,receipt.receipt LIMIT 100 FOR UPDATE OF receipt SKIP LOCKED)
            DELETE FROM skill_use_receipts receipt USING obsolete o WHERE receipt.skill_id=o.skill_id AND receipt.receipt=o.receipt;
            """, connection, transaction))
        {
            receipts.Parameters.AddWithValue("owner", owner);
            receipts.Parameters.AddWithValue("cutoff", cutoff);
            removed += await receipts.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        // Snapshot retirement never holds skill locks while acquiring source job locks.
        await using var jobScope = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using (var jobs = new NpgsqlCommand("""
            WITH expired AS (SELECT id FROM exec_jobs WHERE owner_user_id=@owner AND learning_evidence_at<@cutoff AND learning_evidence IS NOT NULL
                ORDER BY learning_evidence_at,id LIMIT 100 FOR UPDATE SKIP LOCKED)
            UPDATE exec_jobs j SET learning_evidence=NULL FROM expired WHERE j.id=expired.id;
            """, jobScope.Connection))
        {
            jobs.Parameters.AddWithValue("owner", owner);
            jobs.Parameters.AddWithValue("cutoff", cutoff);
            removed += await jobs.ExecuteNonQueryAsync(cancellationToken);
        }
        return removed;
    }

    internal static SkillMode ParseMode(string? mode) => mode switch
    { "active" => SkillMode.Active, "shadow" => SkillMode.Shadow, null or "disabled" => SkillMode.Disabled, _ => throw new InvalidOperationException("Invalid persisted skill mode.") };
    private static void Scope(NpgsqlCommand command, Guid owner, Guid agent)
    { command.Parameters.AddWithValue("owner", owner); command.Parameters.AddWithValue("agent", agent); }
    private static async Task<IReadOnlyList<StoredSkill>> ReadManyAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var results = new List<StoredSkill>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) results.Add(new StoredSkill(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2),
            JsonSerializer.Deserialize<SkillDocument>(reader.GetString(3), SkillContract.Json) ?? throw new InvalidOperationException("Invalid stored skill."), reader.GetString(4), reader.GetString(5))
        { Status = reader.GetString(6), RetirementReason = reader.IsDBNull(7) ? null : reader.GetString(7) });
        return results;
    }
}

internal enum SkillActivationOutcome { Activated, NotFound, Conflict }
