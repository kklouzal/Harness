namespace Harness.Server.Tests;

// After schema 60's step: takes away what schema 59 added for the task ledger and restores what it removed with the goal ledger, as schema 58 had it, so every older restore chain starts from the
// catalog an existing installation has. Function bodies are schema 58's own, including the wake predicates that older
// restores edit by their text.
public static class LedgerSchemaRollback
{
    internal const string RestoreSchemaFiftyEightSql = ToolResultNotesSchemaRollback.RestoreSchemaFiftyNineSql + """
        DO $restore58$ BEGIN
            IF (SELECT version FROM harness_schema_version) <> 59 THEN RETURN; END IF;
            DROP TABLE task_ledger_revisions;
            ALTER TABLE runtime_settings DROP COLUMN task_ledger_enabled, DROP COLUMN task_ledger_maximum_continuations;
            DELETE FROM conversation_wakes WHERE kind='ledger';
            ALTER TABLE conversation_wakes DROP CONSTRAINT conversation_wakes_kind_check;
            ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
                CHECK (kind IN ('exec_job','timer','runtime','subagent','agent_message','team_wait','team_notice'));
            DROP FUNCTION harness_run_tool_exclusions(uuid, uuid);
            ALTER FUNCTION harness_run_channel_exclusions(uuid, uuid) RENAME TO harness_run_tool_exclusions;
            EXECUTE $goal_ledger$
        ALTER TABLE runtime_settings
            ADD COLUMN goal_ledger_mode text CONSTRAINT runtime_settings_goal_ledger_mode_check
                CHECK (goal_ledger_mode IN ('disabled', 'shadow', 'activeCanary', 'active')),
            ADD COLUMN goal_ledger_enable_thinking boolean NOT NULL DEFAULT FALSE,
            ADD COLUMN goal_ledger_prompt_caching boolean NOT NULL DEFAULT TRUE,
            ADD COLUMN goal_ledger_max_tokens integer NOT NULL DEFAULT 16384
                CONSTRAINT runtime_settings_goal_ledger_max_tokens_check CHECK (goal_ledger_max_tokens BETWEEN 1 AND 131072);
        ALTER TABLE provider_registry_imports ADD COLUMN goal_ledger_imported boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE runs ADD COLUMN goal_ledger_error text
            CHECK (goal_ledger_error IS NULL OR length(goal_ledger_error) BETWEEN 1 AND 1000);
        ALTER TABLE conversations ADD COLUMN goal_ledger_evidence_version bigint NOT NULL DEFAULT 0;
        CREATE INDEX messages_goal_ledger_observation_idx
            ON messages (conversation_id, (COALESCE(goal_ledger_changed_at,created_at)), id) WHERE role IN ('user','assistant');
        CREATE INDEX tool_executions_goal_ledger_changed_observation_idx
            ON tool_executions (conversation_id, (COALESCE(goal_ledger_changed_at,completed_at)), id) WHERE completed_at IS NOT NULL;
        CREATE TABLE conversation_goal_ledger_updates (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            run_id uuid,
            revision bigint NOT NULL CHECK (revision > 0),
            status text NOT NULL CHECK (status IN ('pending', 'succeeded', 'failed')),
            isolated boolean NOT NULL,
            source_message_id uuid NOT NULL,
            source_message_created_at timestamp with time zone NOT NULL,
            provider_id uuid,
            provider_name text,
            provider_type text,
            provider_base_url text,
            provider_model text,
            provider_request_timeout_seconds integer,
            provider_configuration jsonb NOT NULL DEFAULT '{}'::jsonb,
            prompt_version integer NOT NULL CHECK (prompt_version > 0),
            schema_version integer NOT NULL CHECK (schema_version > 0),
            ledger jsonb,
            prompt_tokens integer,
            completion_tokens integer,
            total_tokens integer,
            error text,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone NOT NULL,
            completed_at timestamp with time zone,
            CONSTRAINT conversation_goal_ledger_updates_conversation_fkey
                FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_run_fkey
                FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_source_fkey
                FOREIGN KEY (source_message_id, owner_user_id, conversation_id)
                REFERENCES messages (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_result_check CHECK (
                (status='pending' AND ledger IS NULL AND error IS NULL AND completed_at IS NULL)
                OR
                (status='succeeded' AND ledger IS NOT NULL AND error IS NULL
                 AND completed_at IS NOT NULL)
                OR
                (status='failed' AND ledger IS NULL AND error IS NOT NULL
                 AND completed_at IS NOT NULL)),
            UNIQUE (conversation_id, revision)
        );
        ALTER TABLE conversation_goal_ledger_updates
            ADD COLUMN source_content_sha256 bytea;
        CREATE INDEX conversation_goal_ledger_updates_run_idx
            ON conversation_goal_ledger_updates (run_id);
        ALTER TABLE conversation_goal_ledger_updates
            ADD COLUMN observation_cursor jsonb,
            ADD COLUMN evidence_version bigint NOT NULL DEFAULT 0,
            ADD COLUMN execution_scope_id uuid,
            ADD COLUMN base_progress_revision bigint NOT NULL DEFAULT 0,
            ADD COLUMN operations jsonb,
            ADD COLUMN rejected_proposals jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE conversation_goal_ledger_updates
            ADD COLUMN context_requests jsonb NOT NULL DEFAULT '[]'::jsonb,
            ADD COLUMN summary_requests jsonb NOT NULL DEFAULT '[]'::jsonb,
            ADD CONSTRAINT goal_rejected_proposals_bound_v2_check CHECK (jsonb_typeof(rejected_proposals)='array'
                AND jsonb_array_length(rejected_proposals)<=3 AND octet_length(rejected_proposals::text)<=4739664),
            ADD CONSTRAINT goal_context_requests_bound_check CHECK (jsonb_typeof(context_requests)='array'
                AND jsonb_array_length(context_requests)<=3 AND octet_length(context_requests::text)<=393216),
            ADD CONSTRAINT goal_summary_requests_bound_check CHECK (jsonb_typeof(summary_requests)='array'
                AND jsonb_array_length(summary_requests)<=2 AND octet_length(summary_requests::text)<=524288),
            ADD CONSTRAINT conversation_goal_ledger_updates_usage_check CHECK (
                (prompt_tokens IS NULL AND completion_tokens IS NULL AND total_tokens IS NULL)
                OR (prompt_tokens IS NOT NULL AND completion_tokens IS NOT NULL AND total_tokens IS NOT NULL
                    AND prompt_tokens >= 0 AND completion_tokens >= 0
                    AND total_tokens = prompt_tokens + completion_tokens)),
            ADD CONSTRAINT conversation_goal_ledger_updates_provider_snapshot_check CHECK (
                (provider_id IS NULL AND provider_name IS NULL AND provider_type IS NULL
                    AND provider_base_url IS NULL AND provider_model IS NULL
                    AND provider_request_timeout_seconds IS NULL)
                OR (provider_id IS NOT NULL AND provider_name IS NOT NULL
                    AND provider_type IS NOT NULL AND provider_model IS NOT NULL
                    AND provider_request_timeout_seconds IS NOT NULL
                    AND provider_request_timeout_seconds BETWEEN 1 AND 900));
        CREATE INDEX conversation_goal_ledger_updates_scope_succeeded_idx
            ON conversation_goal_ledger_updates (execution_scope_id, revision DESC) WHERE status='succeeded';
        CREATE TABLE goal_ledgers (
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
        CREATE TABLE goal_nodes (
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
        CREATE INDEX goal_nodes_payload_lookup ON goal_nodes USING gin(payload jsonb_path_ops);
        CREATE INDEX goal_nodes_id_idx ON goal_nodes(id,scope_id);
        CREATE INDEX goal_nodes_outcome_idx ON goal_nodes(scope_id,(payload->>'outcome'),parent_id);
        CREATE INDEX goal_nodes_scope_state ON goal_nodes(scope_id,state,alias);
        CREATE INDEX goal_nodes_scope_parent ON goal_nodes(scope_id,parent_id,alias);
        CREATE TABLE goal_history (
            scope_id uuid NOT NULL,
            goal_id uuid NOT NULL,
            revision bigint NOT NULL,
            observation_id uuid,
            payload jsonb NOT NULL,
            changed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,goal_id,revision),
            FOREIGN KEY(scope_id,goal_id) REFERENCES goal_nodes(scope_id,id) ON DELETE CASCADE
        );
        CREATE INDEX goal_ledgers_dirty_idx ON goal_ledgers(scope_id)
            WHERE dirty_generation>observed_generation AND dirty_generation>failed_generation;
        CREATE TABLE goal_guidance_contexts (
            scope_id uuid PRIMARY KEY REFERENCES execution_scopes(id) ON DELETE CASCADE,
            version bigint NOT NULL CHECK(version > 0),
            payload jsonb NOT NULL CHECK(jsonb_typeof(payload)='object' AND octet_length(payload::text)<=4194304),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE TABLE provider_maintenance_requests (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            -- NULL: the instance defaults or the goal/compaction runtime settings changed (every held ledger is
            -- retried). Otherwise the shared provider whose configuration changed.
            provider_id uuid,
            owner_cursor uuid,
            requested_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT provider_maintenance_requests_target_key UNIQUE NULLS NOT DISTINCT (provider_id)
        );
        DROP TRIGGER provider_defaults_validate ON provider_defaults;
        ALTER TABLE provider_defaults ADD COLUMN default_goal_ledger_provider_id uuid
            CONSTRAINT provider_defaults_goal_ledger_fkey REFERENCES providers (id),
            DROP CONSTRAINT provider_defaults_private_chat_only;
        ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_private_chat_only CHECK (
            owner_user_id IS NULL OR (
                default_chat_provider_id IS NOT NULL AND unavailable_default_roles = '{}'
                AND default_goal_ledger_provider_id IS NULL AND default_skill_learning_provider_id IS NULL
                AND default_compaction_provider_id IS NULL AND default_memory_curator_provider_id IS NULL
                AND default_embedding_provider_id IS NULL AND default_speech_to_text_provider_id IS NULL
                AND default_text_to_speech_provider_id IS NULL AND default_image_generation_provider_id IS NULL));
        CREATE OR REPLACE FUNCTION harness_validate_provider_defaults()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        DECLARE
            selected uuid;
        BEGIN
            FOREACH selected IN ARRAY ARRAY[NEW.default_chat_provider_id, NEW.default_goal_ledger_provider_id,
                NEW.default_skill_learning_provider_id, NEW.default_compaction_provider_id, NEW.default_memory_curator_provider_id,
                NEW.default_embedding_provider_id, NEW.default_speech_to_text_provider_id, NEW.default_text_to_speech_provider_id,
                NEW.default_image_generation_provider_id, NEW.default_music_generation_provider_id,
                NEW.default_sound_effect_generation_provider_id,
                -- Read by name: this function is replaced before schema 8's step adds the column, and the migration writes
                -- provider_defaults in between (and a rolled-back schema-7 database has no such column).
                (to_jsonb(NEW)->>'default_reranking_provider_id')::uuid,
                -- Likewise schema 10's Feedback curation default.
                (to_jsonb(NEW)->>'default_feedback_curation_provider_id')::uuid]
            LOOP
                IF selected IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM providers p WHERE p.id=selected AND p.retiring_at IS NULL
                        AND (p.owner_user_id IS NULL OR (NEW.owner_user_id IS NOT NULL AND p.owner_user_id=NEW.owner_user_id))) THEN
                    PERFORM harness_reject_provider_reference('provider_defaults_scope_reference');
                END IF;
            END LOOP;
            RETURN NEW;
        END $function$;
        CREATE OR REPLACE FUNCTION harness_request_provider_maintenance(provider uuid) RETURNS void
            LANGUAGE sql AS $function$
            INSERT INTO provider_maintenance_requests (provider_id) VALUES (provider)
            ON CONFLICT (provider_id) DO UPDATE SET owner_cursor=NULL, requested_at=clock_timestamp()
            $function$;
        CREATE OR REPLACE FUNCTION harness_retry_goal_configuration_for_owner(owner uuid, provider uuid)
         RETURNS integer
         LANGUAGE sql
        AS $function$
            WITH retried AS (
                UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
                FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                    AND scope.owner_user_id=owner
                    AND (ledger.dirty_generation>ledger.observed_generation
                        OR ledger.failed_generation>=ledger.observed_generation)
                    AND (provider IS NULL
                        OR EXISTS (SELECT 1 FROM provider_defaults defaults
                            WHERE defaults.owner_user_id IS NULL
                              AND (defaults.default_goal_ledger_provider_id=provider
                                OR defaults.effective_compaction_provider_id=provider))
                        OR EXISTS (SELECT 1 FROM conversations conversation
                            WHERE conversation.id=scope.conversation_id
                              AND conversation.owner_user_id=owner
                              AND conversation.provider_id=provider))
                RETURNING 1)
            SELECT count(*)::integer FROM retried
            $function$;
        CREATE OR REPLACE FUNCTION harness_mark_goal_evidence_dirty()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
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
        END $function$;
        CREATE OR REPLACE FUNCTION harness_invalidate_goal_guidance()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF NEW.evidence_epoch IS DISTINCT FROM OLD.evidence_epoch THEN
                DELETE FROM goal_guidance_contexts WHERE scope_id=NEW.id;
            END IF;
            RETURN NEW;
        END $function$;
        CREATE OR REPLACE FUNCTION harness_retry_goal_configuration()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            -- A global change has no single owner: it records one durable request and
            -- ProviderMaintenanceWorker visits each owner in that owner's transaction (spec 8.3).
            IF TG_TABLE_NAME='providers' AND NEW.owner_user_id IS NULL THEN
                PERFORM harness_request_provider_maintenance(NEW.id);
                RETURN NEW;
            END IF;
            IF TG_TABLE_NAME='provider_defaults' THEN
                IF NEW.owner_user_id IS NULL THEN PERFORM harness_request_provider_maintenance(NULL); END IF;
                RETURN NEW;
            END IF;
            -- A native provider is only ever selected by its own owner's conversations.
            UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
            FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                AND scope.owner_user_id=NEW.owner_user_id
                AND (ledger.dirty_generation>ledger.observed_generation
                    OR ledger.failed_generation>=ledger.observed_generation)
                AND EXISTS (SELECT 1 FROM conversations conversation
                    WHERE conversation.id=scope.conversation_id
                      AND conversation.owner_user_id=NEW.owner_user_id
                      AND conversation.provider_id=NEW.id);
            RETURN NEW;
        END $function$;
        CREATE OR REPLACE FUNCTION harness_retry_goal_conversation_configuration()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
            FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                AND scope.owner_user_id=NEW.owner_user_id AND scope.conversation_id=NEW.id
                AND (ledger.dirty_generation>ledger.observed_generation
                    OR ledger.failed_generation>=ledger.observed_generation);
            RETURN NEW;
        END $function$;
        CREATE OR REPLACE FUNCTION harness_retry_goal_runtime_configuration() RETURNS trigger LANGUAGE plpgsql AS $retry$
        BEGIN
            PERFORM harness_request_provider_maintenance(NULL);
            RETURN NEW;
        END $retry$;
        CREATE OR REPLACE FUNCTION invalidate_edited_goal_ledger_evidence()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        DECLARE
            origin text := current_setting('harness.input_origin',true);
            receipt text := current_setting('harness.input_receipt',true);
            changed_count integer;
        BEGIN
            NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                NEW.owner_user_id,NEW.conversation_id,clock_timestamp());
            PERFORM set_config('harness.input_origin','',true);
            PERFORM set_config('harness.input_receipt','',true);
            IF origin IN ('user_steering','internal_wake') AND length(receipt)>0
                AND starts_with(NEW.content,OLD.content) AND length(NEW.content)>length(OLD.content) THEN
                INSERT INTO conversation_input_appends(message_id,origin,receipt,start_offset,end_offset,content_sha256)
                VALUES(NEW.id,origin,receipt,char_length(OLD.content),char_length(NEW.content),
                    sha256(convert_to(substring(NEW.content FROM char_length(OLD.content)+1),'UTF8')));
            ELSE
                DELETE FROM conversation_input_appends WHERE message_id=NEW.id;
                UPDATE execution_scopes
                SET evidence_epoch=evidence_epoch+1,provider_continuation_id=NULL,
                    provider_continuation_fingerprint=NULL,active_compaction_id=NULL
                WHERE id=NEW.execution_scope_id AND owner_user_id=NEW.owner_user_id;
                WITH affected AS (
                    SELECT scope_id,id,jsonb_set(jsonb_set(payload,'{supportPending}','true'::jsonb),'{details}',
                        COALESCE((SELECT jsonb_agg(CASE
                            WHEN NOT COALESCE((detail->>'retracted')::boolean,FALSE)
                                AND NOT COALESCE((detail->>'supportPending')::boolean,FALSE)
                                AND detail @> jsonb_build_object('evidenceRefs',jsonb_build_array(NEW.id::text))
                            THEN jsonb_set(jsonb_set(detail,'{supportPending}','true'::jsonb),
                                '{revision}',to_jsonb((detail->>'revision')::bigint+1))
                            ELSE detail END ORDER BY ordinal)
                            FROM jsonb_array_elements(payload->'details') WITH ORDINALITY AS d(detail,ordinal)),
                            '[]'::jsonb)) AS corrected
                    FROM goal_nodes WHERE scope_id=NEW.execution_scope_id
                        AND (payload->>'origin'='imported'
                            OR payload @> jsonb_build_object('evidenceRefs',jsonb_build_array(NEW.id::text))
                            OR payload @> jsonb_build_object('intentEvidenceRefs',jsonb_build_array(NEW.id::text))
                            OR payload @> jsonb_build_object('details',jsonb_build_array(
                                jsonb_build_object('retracted',FALSE,'evidenceRefs',jsonb_build_array(NEW.id::text)))))
                ), changed AS (
                    UPDATE goal_nodes node SET payload=jsonb_set(affected.corrected,
                        '{revision}',to_jsonb((node.payload->>'revision')::bigint+1))
                    FROM affected WHERE node.scope_id=affected.scope_id AND node.id=affected.id
                        AND node.payload IS DISTINCT FROM affected.corrected
                    RETURNING node.scope_id,node.id,node.payload
                ) INSERT INTO goal_history(scope_id,goal_id,revision,payload)
                    SELECT scope_id,id,(payload->>'revision')::bigint,payload FROM changed;
                GET DIAGNOSTICS changed_count=ROW_COUNT;
                IF changed_count>0 THEN
                    UPDATE goal_ledgers SET semantic_revision=semantic_revision+1 WHERE scope_id=NEW.execution_scope_id;
                END IF;
            END IF;
            RETURN NEW;
        END;
        $function$;
        CREATE OR REPLACE FUNCTION harness_owners_with_goal_evidence()
         RETURNS SETOF uuid
         LANGUAGE sql
         STABLE SECURITY DEFINER
        AS $function$
            SELECT account.id FROM users account
            WHERE account.state='active' AND account.id IN (
                SELECT scope.owner_user_id FROM goal_ledgers ledger JOIN execution_scopes scope ON scope.id=ledger.scope_id
                WHERE scope.kind<>'legacy_unknown'
            AND NOT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=scope.conversation_id)
            AND ledger.dirty_generation>ledger.observed_generation
            AND ledger.failed_generation<ledger.dirty_generation
            AND NOT EXISTS (SELECT 1 FROM cron_jobs j
                WHERE j.conversation_id=scope.conversation_id
                    AND j.owner_user_id=scope.owner_user_id
                    AND j.one_shot_run_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM runs terminal_run
                    WHERE terminal_run.id=j.one_shot_run_id
                      AND terminal_run.status IN ('succeeded','failed','cancelled'))
                   AND NOT EXISTS (
                       SELECT 1 FROM cron_job_runs continuation
                       INNER JOIN runs active_run ON active_run.id=continuation.run_id
                       WHERE continuation.cron_job_id=j.id
                         AND active_run.status IN ('queued','running'))
                   AND NOT EXISTS (
                       SELECT 1 FROM pending_user_questions question
                       WHERE question.conversation_id=j.conversation_id
                         AND question.owner_user_id=j.owner_user_id)
                   AND NOT EXISTS (
                       SELECT 1 FROM exec_jobs execution
                       WHERE execution.conversation_id=j.conversation_id
                         AND execution.owner_user_id=j.owner_user_id
                         AND (execution.status IN ('queued','running')
                             OR (execution.started_at IS NOT NULL AND execution.process_settled_at IS NULL)))
                   AND NOT EXISTS (WITH RECURSIVE subtree(conversation_id, shared, depth) AS (
            SELECT m.conversation_id, m.isolation = 'shared', 1 FROM team_members m WHERE m.parent_conversation_id = j.conversation_id
            UNION ALL
            SELECT m.conversation_id, subtree.shared AND m.isolation = 'shared', subtree.depth + 1
            FROM team_members m JOIN subtree ON m.parent_conversation_id = subtree.conversation_id
            WHERE subtree.depth < 8)
            SELECT 1 FROM subtree WHERE EXISTS (SELECT 1 FROM subagent_tasks task
                    WHERE task.child_conversation_id=subtree.conversation_id
                        AND (task.settled_at IS NULL OR task.reported_at IS NULL))
                OR EXISTS (SELECT 1 FROM exec_jobs execution WHERE execution.conversation_id=subtree.conversation_id
                    AND (execution.status IN ('queued','running')
                        OR (execution.started_at IS NOT NULL AND execution.process_settled_at IS NULL))))
                   AND NOT EXISTS (
                       SELECT 1 FROM conversation_wakes wake
                       WHERE wake.conversation_id=j.conversation_id
                         AND wake.owner_user_id=j.owner_user_id
                         AND wake.delivered_at IS NULL
                         AND ((EXISTS (
            SELECT 1 FROM execution_scopes wake_scope
            WHERE wake_scope.id=wake.execution_scope_id
              AND wake_scope.owner_user_id=wake.owner_user_id
              AND wake_scope.conversation_id=wake.conversation_id
              AND wake_scope.kind <> 'legacy_unknown'
              AND (EXISTS (
                  SELECT 1 FROM runs wake_origin
                  WHERE wake_origin.execution_scope_id=wake_scope.id
                    AND wake_origin.autonomous_epoch=wake_scope.autonomous_epoch
                    AND wake_origin.id = CASE wake.kind
                        WHEN 'timer' THEN (SELECT run_id FROM tool_executions WHERE id=wake.source_id)
                        WHEN 'exec_job' THEN (SELECT job.originating_run_id FROM exec_jobs job
                            WHERE job.id=wake.source_id AND job.owner_user_id=wake.owner_user_id
                              AND job.conversation_id=wake.conversation_id)
                        WHEN 'runtime' THEN wake.source_id
                        WHEN 'subagent' THEN (SELECT task.parent_run_id FROM subagent_tasks task
                            WHERE task.id=wake.source_id AND task.owner_user_id=wake.owner_user_id
                              AND task.parent_conversation_id=wake.conversation_id
                              AND task.parent_execution_scope_id=wake.execution_scope_id)
                        WHEN 'team_wait' THEN (SELECT run_id FROM tool_executions WHERE id=wake.source_id)
                        WHEN 'team_notice' THEN (SELECT authority_run_id FROM team_notices WHERE id=wake.source_id)
                    END
                    -- A member's job notice stands while the activation that started the job does (a Stop of the root
                    -- revokes the whole team); true for any other conversation's run.
                    AND (wake.kind <> 'exec_job' OR harness_activation_live(wake_origin.id)))
                  OR (wake.kind='runtime' AND wake_scope.kind='ordinary'
                      AND NOT EXISTS (SELECT 1 FROM runs WHERE id=wake.source_id))
                  -- An agent message stands while the parent-side run that authorized it is in its scope's current
                  -- epoch: a Stop of that scope revokes undelivered messages in both directions. Below the first level
                  -- that run is itself an activation, which stands while the runs above it do (a Stop of the root
                  -- revokes the whole team).
                  OR (wake.kind='agent_message' AND EXISTS (
                      SELECT 1 FROM team_message_deliveries wake_delivery
                      JOIN runs wake_authority ON wake_authority.id=wake_delivery.authority_run_id
                      JOIN execution_scopes wake_authority_scope ON wake_authority_scope.id=wake_authority.execution_scope_id
                      WHERE wake_delivery.id=wake.source_id
                        AND wake_authority.autonomous_epoch=wake_authority_scope.autonomous_epoch
                        AND harness_activation_live(wake_authority.id))))
              -- Likewise a report to a member (a nested parent).
              AND (wake.kind <> 'subagent' OR harness_activation_live((SELECT report_task.parent_run_id FROM subagent_tasks report_task
                  WHERE report_task.id=wake.source_id))))
        AND NOT EXISTS (
            SELECT 1 FROM runs voice_origin WHERE voice_origin.id=harness_esphome_wake_origin(wake.kind, wake.source_id, wake.owner_user_id)
              AND (voice_origin.status='cancelled' OR NOT harness_esphome_voice_current(voice_origin.owner_user_id,
                  voice_origin.esphome_voice_device_id, voice_origin.esphome_voice_revision))) AND (NOT EXISTS (SELECT 1 FROM team_members wake_member
            WHERE wake_member.conversation_id=wake.conversation_id
              AND wake_member.owner_user_id=wake.owner_user_id)
         OR EXISTS (SELECT 1 FROM runs active_child
            WHERE active_child.conversation_id=wake.conversation_id
              AND active_child.owner_user_id=wake.owner_user_id AND active_child.status='running')
         OR (wake.kind IN ('agent_message','team_wait','subagent','team_notice','exec_job') AND EXISTS (SELECT 1 FROM team_members slot_self
            WHERE slot_self.conversation_id=wake.conversation_id AND slot_self.owner_user_id=wake.owner_user_id
              AND slot_self.retired_at IS NULL
              AND (wake.kind <> 'exec_job' OR (slot_self.retire_requested_at IS NULL AND slot_self.retire_deferred_at IS NULL))
              AND (SELECT count(*) FROM team_members slot_member
                  WHERE slot_member.parent_conversation_id=slot_self.parent_conversation_id AND slot_member.owner_user_id=slot_self.owner_user_id
                    AND slot_member.retired_at IS NULL
                    AND EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
                        WHERE slot_task.member_id=slot_member.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL)))
                < (SELECT active_children_per_agent FROM subagent_settings WHERE singleton)
              AND (SELECT count(*) FROM team_members slot_member
                  WHERE slot_member.team_conversation_id=slot_self.team_conversation_id AND slot_member.owner_user_id=slot_self.owner_user_id
                    AND slot_member.retired_at IS NULL
                    AND EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
                        WHERE slot_task.member_id=slot_member.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL)))
                < (SELECT active_members_per_team FROM subagent_settings WHERE singleton))))
        AND (wake.kind = 'timer'
         OR (wake.kind = 'subagent' AND NOT EXISTS (
             SELECT 1 FROM team_waits held_wait WHERE held_wait.conversation_id=wake.conversation_id
               AND (held_wait.mode='all' OR (held_wait.members IS NOT NULL AND NOT EXISTS (SELECT 1 FROM subagent_tasks held_source
                   WHERE held_source.id=wake.source_id AND held_source.member_id=ANY(held_wait.members))))
               AND EXISTS (SELECT 1 FROM team_members held_child
                   WHERE held_child.parent_conversation_id=wake.conversation_id AND held_child.retired_at IS NULL
                     AND (held_wait.members IS NULL OR held_child.id=ANY(held_wait.members))
                     AND (EXISTS (SELECT 1 FROM subagent_tasks held_task
                              WHERE held_task.member_id=held_child.id AND held_task.reported_at IS NULL)
                          OR EXISTS (SELECT 1 FROM conversation_wakes held_message
                              JOIN team_message_deliveries held_delivery ON held_delivery.id=held_message.source_id
                              WHERE held_message.conversation_id=held_child.conversation_id
                                AND held_message.kind='agent_message' AND held_message.delivered_at IS NULL
                                AND held_delivery.wake)
                          OR EXISTS (SELECT 1 FROM team_waits held_grandchildren
                              WHERE held_grandchildren.conversation_id=held_child.conversation_id AND held_grandchildren.on_children)))))
         OR (wake.kind = 'agent_message' AND EXISTS (
             SELECT 1 FROM team_message_deliveries waking WHERE waking.id=wake.source_id AND waking.wake))
         OR (wake.kind = 'team_wait' AND EXISTS (
             SELECT 1 FROM team_waits live_wait WHERE live_wait.tool_execution_id=wake.source_id))
         OR (wake.kind = 'team_notice' AND EXISTS (
             SELECT 1 FROM team_notices waking_notice WHERE waking_notice.id=wake.source_id AND waking_notice.wake)
             AND NOT EXISTS (SELECT 1 FROM team_waits notice_wait WHERE notice_wait.conversation_id=wake.conversation_id))
         OR (wake.kind = 'exec_job' AND NOT EXISTS (
             SELECT 1 FROM exec_jobs wake_job WHERE wake_job.id=wake.source_id
               AND wake_job.status = 'interrupted'))
         OR (wake.kind = 'runtime' AND EXISTS (
             SELECT 1 FROM runs wake_run WHERE wake_run.id=wake.source_id
               AND wake_run.status='failed')))) OR wake.execution_scope_id IS NULL
         OR EXISTS (SELECT 1 FROM execution_scopes held_scope
                    WHERE held_scope.id=wake.execution_scope_id AND held_scope.kind='legacy_unknown')))
                   -- Its results reach their origin first: every ended run's delivery is decided (CronDelivery), and a
                   -- channel message it queued has left the outbox (the message goes with the run it names).
                   AND NOT ((j.deliver_to_origin OR j.delivery_binding_id IS NOT NULL) AND EXISTS (
                       SELECT 1 FROM cron_job_runs undelivered WHERE undelivered.cron_job_id=j.id AND undelivered.delivery IS NULL))
                   AND NOT EXISTS (
                       SELECT 1 FROM cron_job_runs sent JOIN channel_outbox message ON message.source_cron_run_id=sent.run_id
                       WHERE sent.cron_job_id=j.id AND message.status IN ('queued','sending'))))
            ORDER BY account.id
            $function$;
        CREATE TRIGGER provider_defaults_validate BEFORE INSERT OR UPDATE ON provider_defaults
            FOR EACH ROW EXECUTE FUNCTION harness_validate_provider_defaults();
        CREATE TRIGGER harness_goal_message_dirty AFTER INSERT OR UPDATE OF content ON messages
            FOR EACH ROW WHEN(NEW.role IN ('user','assistant')) EXECUTE FUNCTION harness_mark_goal_evidence_dirty();
        CREATE TRIGGER harness_goal_tool_dirty AFTER INSERT OR UPDATE OF completed_at ON tool_executions
            FOR EACH ROW WHEN(NEW.completed_at IS NOT NULL) EXECUTE FUNCTION harness_mark_goal_evidence_dirty();
        CREATE TRIGGER harness_goal_default_retry AFTER UPDATE OF default_goal_ledger_provider_id,
            default_compaction_provider_id, default_chat_provider_id ON provider_defaults
            FOR EACH ROW WHEN((OLD.default_goal_ledger_provider_id,OLD.default_compaction_provider_id,OLD.default_chat_provider_id)
                IS DISTINCT FROM (NEW.default_goal_ledger_provider_id,NEW.default_compaction_provider_id,NEW.default_chat_provider_id))
            EXECUTE FUNCTION harness_retry_goal_configuration();
        CREATE TRIGGER harness_goal_provider_retry AFTER UPDATE OF type,base_url,model,request_timeout_seconds,enabled,configuration ON providers
            FOR EACH ROW WHEN((OLD.type,OLD.base_url,OLD.model,OLD.request_timeout_seconds,OLD.enabled,OLD.configuration)
                IS DISTINCT FROM (NEW.type,NEW.base_url,NEW.model,NEW.request_timeout_seconds,NEW.enabled,NEW.configuration))
            EXECUTE FUNCTION harness_retry_goal_configuration();
        CREATE TRIGGER harness_goal_conversation_retry AFTER UPDATE OF provider_id,selected_model,reasoning_effort ON conversations
            FOR EACH ROW WHEN((OLD.provider_id,OLD.selected_model,OLD.reasoning_effort)
                IS DISTINCT FROM (NEW.provider_id,NEW.selected_model,NEW.reasoning_effort))
            EXECUTE FUNCTION harness_retry_goal_conversation_configuration();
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
        CREATE TRIGGER harness_goal_guidance_epoch AFTER UPDATE OF evidence_epoch ON execution_scopes
            FOR EACH ROW EXECUTE FUNCTION harness_invalidate_goal_guidance();
        REVOKE ALL ON FUNCTION harness_owners_with_goal_evidence() FROM PUBLIC;
        $goal_ledger$;
            EXECUTE format('ALTER FUNCTION harness_owners_with_goal_evidence() SET search_path = %I, pg_temp', current_schema());
            UPDATE harness_schema_version SET version=58;
        END $restore58$;
        """;
}
